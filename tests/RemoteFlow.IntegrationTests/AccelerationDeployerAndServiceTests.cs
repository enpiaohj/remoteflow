using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Settings;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class AccelerationDeployerAndServiceTests
{
    [Fact]
    public void ParseStatus_detects_optimized_linux_bbr_and_active_service()
    {
        const string output = """
            ===RF_STATUS_BEGIN===
            os=Ubuntu 24.04.1 LTS
            arch=x86_64
            kernel=6.8.0-45-generic
            cc=bbr
            qdisc=fq
            ssai=0
            mtu=1
            rmem=16777216
            wmem=16777216
            installed=1
            active=1
            port=8443
            udp443=1
            ===RF_STATUS_END===
            """;

        var status = SshAccelerationDeployer.ParseStatus(output);

        Assert.Equal("Ubuntu 24.04.1 LTS", status.OsPrettyName);
        Assert.Equal("x86_64", status.Architecture);
        Assert.True(status.IsBbrActive);
        Assert.True(status.IsFqActive);
        Assert.True(status.IsOptimized);
        Assert.True(status.ServiceInstalled);
        Assert.True(status.ServiceActive);
        Assert.Equal(8443, status.ServicePort);
        Assert.True(status.Udp443Free);
        Assert.Contains("UDP 443 空闲", status.Summary);
    }

    [Fact]
    public void BuildDeployScript_writes_isolated_bbr_sysctl_and_0600_config()
    {
        var opts = new AccelerationDeployOptions(ListenPort: 9443, EnableBbr: true, UseSalamanderObfs: true, UpMbps: 50, DownMbps: 200);
        var json = SshAccelerationDeployer.BuildServerConfigJson(opts, "secret-pass", "obfs-pass");
        var script = SshAccelerationDeployer.BuildDeployScript(opts, "vpn.example.com", "DNS:vpn.example.com", json);

        Assert.Contains("PORT=\"9443\"", script);
        Assert.Contains("/etc/sysctl.d/99-remoteflow-bbr.conf", script);
        Assert.Contains("net.core.default_qdisc = fq", script);
        Assert.Contains("net.ipv4.tcp_congestion_control = bbr", script);
        Assert.Contains("net.ipv4.tcp_slow_start_after_idle = 0", script);
        Assert.Contains("net.core.rmem_max = 16777216", script);
        Assert.Contains("net.core.wmem_max = 16777216", script);
        Assert.Contains("install -m 0600 \"$TMP_CFG\" \"$CONF_DIR/config.json\"", script);
        Assert.Contains("$SUDO \"$BIN\" check -c \"$CONF_DIR/config.json\"", script);
        Assert.Contains("$SUDO cat \"$CONF_DIR/cert.pem\"", script);
        Assert.Contains("salamander", json);
        Assert.Contains("\"up_mbps\":50", json);
        Assert.Contains("\"down_mbps\":200", json);
        Assert.DoesNotContain('\r', SshAccelerationDeployer.BuildProbeScript());
        Assert.DoesNotContain('\r', script);
        Assert.DoesNotContain('\r', SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: true));
    }

    [Fact]
    public void DescribeRemoteFailure_identifies_windows_openssh_host_clearly()
    {
        var msg = SshAccelerationDeployer.DescribeRemoteFailure(
            "远端部署失败",
            1,
            "'sh' is not recognized as an internal or external command,\r\noperable program or batch file.");

        Assert.Contains("Windows", msg);
        Assert.Contains("Linux", msg);
    }

    [Fact]
    public void BuildUninstallScript_removes_bbr_file_only_when_requested()
    {
        Assert.DoesNotContain("99-remoteflow-bbr.conf", SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: false));
        Assert.Contains("99-remoteflow-bbr.conf", SshAccelerationDeployer.BuildUninstallScript(removeBbrSysctl: true));
    }

    [Fact]
    public async Task AccelerationService_deploy_saves_secret_outside_settings_and_start_stop_rolls_back()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var settings = new AppSettings();
            var store = new JsonSettingsStore(settingsPath, NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var engine = new FakeEngine();
            var proxy = new FakeSystemProxy();
            var configBuilder = new FakeConfigBuilder();
            var certPem = CreateSelfSignedPem();
            var sshProfile = new ConnectionProfile { Name = "HK-VPS", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, certPem);
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                configBuilder, engine, proxy, secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(true, 42, "ok")));

            var cred = new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "ssh-password" };
            var deployed = await service.DeployRemoteAsync(sshProfile, new AccelerationDeployOptions(ListenPort: 8443), cred);

            // 密钥不在 settings.json 中明文出现。
            var rawSettings = await File.ReadAllTextAsync(settingsPath);
            Assert.DoesNotContain(deployed.Secret.Password, rawSettings);
            Assert.Equal(deployed.Secret.Password, (await secretStore.LoadAsync(deployed.Node.Id))?.Password);
            Assert.Single(settings.Acceleration.Nodes);

            await service.StartAsync(deployed.Node.Id);
            Assert.Equal(AccelerationState.Active, service.State);
            Assert.True(engine.IsRunning);
            Assert.True(proxy.IsProxySet);
            Assert.True(proxy.LastSyncCliEnv);

            var probe = await service.TestConnectivityAsync();
            Assert.True(probe.Success);
            Assert.Contains("203.0.113.10:8443 (UDP)", probe.Message);
            Assert.Contains("127.0.0.1:10808", probe.Message);
            Assert.Contains("BBR", probe.Message);
            Assert.Contains("42 ms", probe.Message);
            Assert.Contains("TLS 指纹", probe.Message);

            // 模拟代理应用失败：引擎应被自动停止并回到 Error。
            await service.StopAsync();
            Assert.Equal(AccelerationState.Idle, service.State);
            Assert.False(engine.IsRunning);
            Assert.False(proxy.IsProxySet);

            proxy.ThrowOnApply = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(deployed.Node.Id));
            Assert.Equal(AccelerationState.Error, service.State);
            Assert.False(engine.IsRunning);
            Assert.False(proxy.IsProxySet);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AccelerationService_probe_failure_rolls_back_before_touching_system_proxy()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rf-acc-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings();
            var store = new JsonSettingsStore(Path.Combine(tempDir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretStore = new FakeSecretStore();
            var engine = new FakeEngine { LastErrorSummary = "QUIC 握手超时（请检查远程 UDP 端口、网络安全组或防火墙）" };
            var proxy = new FakeSystemProxy();
            var sshProfile = new ConnectionProfile { Name = "HK-VPS", Host = "203.0.113.10", Port = 22, Protocol = ProtocolType.Ssh };
            var deployer = new FakeDeployer(sshProfile, CreateSelfSignedPem());
            var creds = new CredentialService(new FakeCredentialRepo(), new FakeVault(), NullLogger<CredentialService>.Instance);

            await using var service = new AccelerationService(
                new FakeConfigBuilder(), engine, proxy, secretStore, deployer, creds, settings, store,
                NullLogger<AccelerationService>.Instance,
                (_, _, _) => Task.FromResult(new AccelerationProbeResult(false, 5000, "timeout")));

            var deployed = await service.DeployRemoteAsync(
                sshProfile, new AccelerationDeployOptions(ListenPort: 8443),
                new ResolvedCredential { Type = CredentialType.SshPassword, Username = "root", Password = "p" });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(deployed.Node.Id));
            Assert.Contains("UDP", ex.Message);
            Assert.False(proxy.IsProxySet);
            Assert.False(engine.IsRunning);
            Assert.Equal(AccelerationState.Error, service.State);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string CreateSelfSignedPem()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=remoteflow.internal", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        return cert.ExportCertificatePem();
    }

    private sealed class FakeSecretStore : IAccelerationSecretStore
    {
        private readonly Dictionary<Guid, AccelerationSecret> _items = [];
        public Task SaveAsync(Guid nodeId, AccelerationSecret secret, CancellationToken ct = default)
        {
            _items[nodeId] = secret;
            return Task.CompletedTask;
        }
        public Task<AccelerationSecret?> LoadAsync(Guid nodeId, CancellationToken ct = default)
            => Task.FromResult(_items.GetValueOrDefault(nodeId));
        public Task DeleteAsync(Guid nodeId, CancellationToken ct = default)
        {
            _items.Remove(nodeId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConfigBuilder : IAccelerationConfigBuilder
    {
        public string BuildClientConfig(AccelerationNode node, AccelerationSecret secret, AccelerationMode mode, int localMixedPort, string bypassRules, IReadOnlyList<IPAddress> pinnedServerAddresses)
            => JsonSerializer.Serialize(new { port = localMixedPort, mode = mode.ToString() });
    }

    private sealed class FakeEngine : IAccelerationEngine
    {
        public bool IsRunning { get; private set; }
        public string? LastErrorSummary { get; set; }
        public void EnsureAvailable(AccelerationMode mode) { }
        public Task StartAsync(string configJson, AccelerationMode mode, int localMixedPort, IReadOnlyList<IPAddress> pinnedServerAddresses, CancellationToken ct = default)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSystemProxy : IAccelerationSystemProxy
    {
        public bool ThrowOnApply { get; set; }
        public bool IsProxySet { get; private set; }
        public bool IsEffective => IsProxySet;
        public bool LastSyncCliEnv { get; private set; }
        public string? DescribeExistingProxy() => null;
        public void Apply(int mixedPort, string bypassRules, bool syncCommandLineEnv = false)
        {
            if (ThrowOnApply) throw new InvalidOperationException("模拟代理写入失败");
            LastSyncCliEnv = syncCommandLineEnv;
            IsProxySet = true;
        }
        public void Restore() => IsProxySet = false;
    }

    private sealed class FakeDeployer(ConnectionProfile profile, string certPem) : IAccelerationDeployer
    {
        public Task<RemoteBbrStatus> ProbeAsync(ConnectionProfile sshProfile, ResolvedCredential credential, CancellationToken ct = default)
            => Task.FromResult(new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, 8443));

        public Task<AccelerationDeployResult> DeployAsync(ConnectionProfile sshProfile, ResolvedCredential credential, AccelerationDeployOptions options, CancellationToken ct = default)
        {
            var node = new AccelerationNode
            {
                Id = Guid.NewGuid(),
                Name = profile.Name + " · Hy2",
                ServerHost = profile.Host,
                ServerPort = options.ListenPort,
                CertificatePem = certPem,
                TlsFingerprintSha256 = SshAccelerationDeployer.ComputeCertFingerprintSha256(certPem),
                LinkedSshProfileId = profile.Id,
            };
            var status = new RemoteBbrStatus("Ubuntu", "x86_64", "6.8", "bbr", "fq", 0, 1, 16777216, 16777216, true, true, options.ListenPort);
            return Task.FromResult(new AccelerationDeployResult(node, new AccelerationSecret("hy2-super-secret-password"), status, null));
        }

        public Task UninstallAsync(ConnectionProfile sshProfile, ResolvedCredential credential, bool removeBbrSysctl, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeCredentialRepo : RemoteFlow.Core.Abstractions.ICredentialRepository
    {
        public Task<IReadOnlyList<Credential>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Credential>>([]);
        public Task<Credential?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Credential?>(null);
        public Task AddAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(Credential credential, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetSecretReferencesAsync(Guid id, string? passwordReference, string? privateKeyReference, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeVault : RemoteFlow.Core.Abstractions.ICredentialVault
    {
        public Task<string> StoreSecretAsync(string reference, string secret, CancellationToken ct = default) => Task.FromResult(reference);
        public Task<string?> RetrieveSecretAsync(string reference, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task DeleteSecretAsync(string reference, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ResolvedCredential> ResolveAsync(Credential credential, CancellationToken ct = default)
            => Task.FromResult(new ResolvedCredential { Type = credential.Type, Username = credential.Username });
    }
}
