using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Infrastructure.Acceleration;
using RemoteFlow.Infrastructure.Proxy;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

public sealed class AccelerationConfigAndEngineTests
{
    [Fact]
    public void BuildClientConfig_system_proxy_generates_hy2_schema_with_pinned_cert_and_bypass()
    {
        var builder = new AccelerationConfigBuilder();
        var (certPem, fp) = CreateSelfSignedPemAndFingerprint();
        var node = new AccelerationNode
        {
            Name = "Test",
            ServerHost = "203.0.113.10",
            ServerPort = 8443,
            Sni = "remoteflow.internal",
            CertificatePem = certPem,
            TlsFingerprintSha256 = fp,
            UseSalamanderObfs = true,
            UpMbps = 40,
            DownMbps = 150,
        };
        var secret = new AccelerationSecret("hy2-password", "obfs-password");

        var json = builder.BuildClientConfig(node, secret, AccelerationMode.SystemProxy, 10808, "localhost;127.*;*.cn;<local>", [IPAddress.Parse("203.0.113.10")]);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("127.0.0.1:10808", root.GetProperty("listen").GetString());
        Assert.Equal("203.0.113.10:8443", root.GetProperty("server").GetString());
        Assert.Equal("remoteflow.internal", root.GetProperty("sni").GetString());
        Assert.Equal("hy2-password", root.GetProperty("auth").GetString());
        Assert.Equal(fp, root.GetProperty("cert_sha256").GetString());
        Assert.Equal("salamander", root.GetProperty("obfs_type").GetString());
        Assert.Equal("obfs-password", root.GetProperty("obfs_password").GetString());
        Assert.Equal(40, root.GetProperty("up_mbps").GetInt32());
        Assert.Equal(150, root.GetProperty("down_mbps").GetInt32());

        var bypass = root.GetProperty("bypass");
        Assert.True(bypass.GetProperty("local_hostnames").GetBoolean());
        Assert.Contains("127.0.0.0/8", bypass.GetProperty("ip_cidrs").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("localhost", bypass.GetProperty("domains").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(".cn", bypass.GetProperty("domain_suffixes").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 40, 200)]
    public void Embedded_hy2_engine_validates_generated_config(bool useObfs, int upMbps, int downMbps)
    {
        var builder = new AccelerationConfigBuilder();
        var (certPem, fp) = CreateSelfSignedPemAndFingerprint();
        var node = new AccelerationNode
        {
            Name = "SchemaCheck",
            ServerHost = "203.0.113.10",
            ServerPort = 8443,
            Sni = "remoteflow.internal",
            CertificatePem = certPem,
            TlsFingerprintSha256 = fp,
            UseSalamanderObfs = useObfs,
            UpMbps = upMbps,
            DownMbps = downMbps,
        };
        var json = builder.BuildClientConfig(
            node,
            new AccelerationSecret("pass-123", useObfs ? "obfs-456" : null),
            AccelerationMode.SystemProxy,
            10808,
            "localhost;127.*;192.168.*;*.internal;<local>",
            [IPAddress.Parse("203.0.113.10")]);

        var workspace = Hy2EngineInstallation.MaterializeForUser(allowCache: false);
        try
        {
            var exe = Path.Combine(workspace, Hy2EngineInstallation.ImageName);
            using var process = Process.Start(new ProcessStartInfo(exe, "check -c stdin")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            process.StandardInput.Write(json);
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(10000), "remoteflow-hy2 check 超时");
            Assert.True(process.ExitCode == 0, $"remoteflow-hy2 check 失败：{stderr}");
        }
        finally
        {
            Hy2EngineInstallation.CleanupUserWorkspace(workspace);
        }
    }

    [Fact]
    public void Embedded_hy2_engine_validates_imported_uri_node_with_sha256_pin_only()
    {
        var (_, fp) = CreateSelfSignedPemAndFingerprint();
        var uri = Hysteria2Uri.BuildShareUri("203.0.113.10", 8443, "shared-pass", "remoteflow.internal", fp, true, "obfs-pass", 50, 200, "Shared");
        Assert.True(Hysteria2Uri.TryParse(uri, out var node, out var secret, out var err), err);
        Assert.Equal(string.Empty, node!.CertificatePem);

        var builder = new AccelerationConfigBuilder();
        var json = builder.BuildClientConfig(node, secret!, AccelerationMode.SystemProxy, 10808, "localhost;127.*;<local>", [IPAddress.Parse("203.0.113.10")]);

        var workspace = Hy2EngineInstallation.MaterializeForUser(allowCache: false);
        try
        {
            var exe = Path.Combine(workspace, Hy2EngineInstallation.ImageName);
            using var process = Process.Start(new ProcessStartInfo(exe, "check -c stdin")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            process.StandardInput.Write(json);
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(10000), "remoteflow-hy2 check 超时");
            Assert.True(process.ExitCode == 0, $"仅 pinSHA256 的导入节点校验失败：{stderr}");
        }
        finally
        {
            Hy2EngineInstallation.CleanupUserWorkspace(workspace);
        }
    }

    [Fact]
    public async Task Embedded_hy2_engine_starts_proxies_bypassed_connect_and_stops_cleanly()
    {
        // 启动一个本地 TCP echo 服务用于验证代理端口与旁路直连完整链路。
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        var echoTask = Task.Run(async () =>
        {
            using var c = await echo.AcceptTcpClientAsync();
            using var s = c.GetStream();
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            if (n > 0) await s.WriteAsync(buf.AsMemory(0, n));
        });

        var proxyPort = ReserveFreeLoopbackPort();
        var builder = new AccelerationConfigBuilder();
        var (certPem, fp) = CreateSelfSignedPemAndFingerprint();
        var node = new AccelerationNode
        {
            Name = "LiveStartStop",
            ServerHost = "203.0.113.10",
            ServerPort = 8443,
            Sni = "remoteflow.internal",
            CertificatePem = certPem,
            TlsFingerprintSha256 = fp,
        };
        var json = builder.BuildClientConfig(
            node,
            new AccelerationSecret("pass-123"),
            AccelerationMode.SystemProxy,
            proxyPort,
            "localhost;127.*;<local>",
            [IPAddress.Parse("203.0.113.10")]);

        await using var engine = new WindowsAccelerationEngine();
        await engine.StartAsync(json, AccelerationMode.SystemProxy, proxyPort, [IPAddress.Parse("203.0.113.10")]);
        Assert.True(engine.IsRunning);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, proxyPort);
            using var stream = client.GetStream();
            var req = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{echoPort} HTTP/1.1\r\nHost: 127.0.0.1:{echoPort}\r\n\r\n");
            await stream.WriteAsync(req);

            var respBuf = new byte[128];
            int n = await stream.ReadAsync(respBuf);
            Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(respBuf, 0, n), StringComparison.Ordinal);

            var payload = "rf-hy2-ok"u8.ToArray();
            await stream.WriteAsync(payload);
            var echoed = new byte[payload.Length];
            await stream.ReadExactlyAsync(echoed);
            Assert.Equal("rf-hy2-ok", Encoding.ASCII.GetString(echoed));
        }

        await echoTask.WaitAsync(TimeSpan.FromSeconds(3));
        await engine.StopAsync();
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task DpapiAccelerationSecretStore_encrypts_and_deletes_secrets()
    {
        var path = Path.Combine(Path.GetTempPath(), "rf-dpapi-test-" + Guid.NewGuid().ToString("N"), "secrets.dat");
        var store = new DpapiAccelerationSecretStore(path);
        var id = Guid.NewGuid();
        try
        {
            await store.SaveAsync(id, new AccelerationSecret("super-secret-value", "obfs-secret"));
            var raw = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("super-secret-value", raw);
            Assert.DoesNotContain("obfs-secret", raw);

            var loaded = await store.LoadAsync(id);
            Assert.Equal("super-secret-value", loaded?.Password);
            Assert.Equal("obfs-secret", loaded?.ObfsPassword);

            await store.DeleteAsync(id);
            Assert.Null(await store.LoadAsync(id));
            Assert.False(File.Exists(path));
        }
        finally
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Hy2EngineProcess_ClassifyEngineError_sanitizes_and_masks_sensitive_data()
    {
        var classified = Hy2EngineProcess.ClassifyEngineError(
            "ERROR quic handshake timeout https://secret.internal.example:8443 token=abc123");
        Assert.Equal("QUIC 握手超时（请检查远程 UDP 端口、网络安全组或防火墙）", classified);
        Assert.DoesNotContain("secret.internal.example", classified!);
        Assert.DoesNotContain("abc123", classified);

        Assert.Null(Hy2EngineProcess.ClassifyEngineError("INFO remoteflow-hy2 started"));
        Assert.Equal("TLS 证书校验失败（请重新部署以同步指纹）",
            Hy2EngineProcess.ClassifyEngineError("ERROR tls certificate verification failed"));
    }

    [Fact]
    public void WindowsAccelerationSystemProxy_defaults_to_lan_only_and_syncs_cli_when_enabled()
    {
        var lan = new FakeLan();
        var env = new FakeEnv();
        var controller = new WindowsAccelerationSystemProxy(lan, env);

        // 默认不写入命令行环境变量，避免已打开的 PowerShell 窗口在停止后残留失效端口。
        controller.Apply(10808, "localhost");
        Assert.Equal("http=127.0.0.1:10808;https=127.0.0.1:10808", lan.Applied);
        Assert.Null(env.AppliedPort);
        Assert.False(env.IsProxySet);
        Assert.True(controller.IsEffective);

        controller.Restore();
        Assert.False(controller.IsProxySet);

        // 显式开启同步命令行环境变量时，同时应用与回滚。
        controller.Apply(10808, "localhost", syncCommandLineEnv: true);
        Assert.Equal(10808, env.AppliedPort);
        Assert.True(env.IsProxySet);
        Assert.True(controller.IsEffective);

        controller.Restore();
        Assert.False(controller.IsProxySet);
        Assert.False(env.IsProxySet);

        lan.ThrowOnSet = true;
        Assert.Throws<InvalidOperationException>(() => controller.Apply(10808, "localhost", syncCommandLineEnv: true));
        Assert.False(env.IsProxySet);
        Assert.False(lan.IsProxySet);
    }

    private static int ReserveFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static (string Pem, string Fingerprint) CreateSelfSignedPemAndFingerprint()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=remoteflow.internal", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        return (cert.ExportCertificatePem(), Convert.ToHexString(SHA256.HashData(cert.RawData)));
    }

    private sealed class FakeLan : ISystemProxyController
    {
        public bool ThrowOnSet { get; set; }
        public string? Applied { get; private set; }
        public bool IsProxySet { get; private set; }
        public bool IsEffective => IsProxySet;
        public string? DescribeExistingProxy() => null;
        public void SetProxy(string proxyAddress, string noProxyRules)
        {
            if (ThrowOnSet) throw new InvalidOperationException("模拟 LAN 写入失败");
            Applied = proxyAddress;
            IsProxySet = true;
        }
        public void Restore() => IsProxySet = false;
    }

    private sealed class FakeEnv : ICommandLineProxySettings
    {
        public int? AppliedPort { get; private set; }
        public bool HasExistingProxy => false;
        public bool IsProxySet { get; private set; }
        public bool IsEffective => IsProxySet;
        public void Apply(int port, string noProxyRules)
        {
            AppliedPort = port;
            IsProxySet = true;
        }
        public void Restore() => IsProxySet = false;
    }
}
