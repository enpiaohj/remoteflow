using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Application.Tunnels;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Tunnels;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>反向隧道：校验、中转服务器脚本、存储、部署流程与编辑器。</summary>
public sealed class TunnelTests : IDisposable
{
    private const string PublicKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl";

    private readonly TempWorkspace _workspace = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    private static TunnelDefinition Sample() => new()
    {
        Name = "办公室",
        RelayConnectionId = Guid.NewGuid(),
        Forwards =
        [
            new TunnelForward { ListenPort = 13389, TargetHost = "pc01.corp.example", TargetPort = 3389 },
            new TunnelForward { ListenPort = 10022, TargetHost = "127.0.0.1", TargetPort = 22 },
        ],
    };

    // ── 校验：这些值会以管理员身份写进服务定义 ────────────────────

    [Theory]
    [InlineData("pc01.corp.example", true)]
    [InlineData("203.0.113.7", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("localhost", true)]
    [InlineData("-oProxyCommand=calc", false)]
    [InlineData("a b", false)]
    [InlineData("a;rm -rf /", false)]
    [InlineData("a'b", false)]
    [InlineData("a\"b", false)]
    [InlineData("a\nb", false)]
    [InlineData("$(id)", false)]
    [InlineData("", false)]
    [InlineData("::::", false)]
    public void 主机名只接受白名单字符(string host, bool valid)
        => Assert.Equal(valid, TunnelValidation.IsValidHost(host));

    [Theory]
    [InlineData("rftunnel", true)]
    [InlineData("svc.tunnel@corp", true)]
    [InlineData("-l", false)]
    [InlineData("a b", false)]
    [InlineData("a'b", false)]
    [InlineData("", false)]
    public void 用户名只接受白名单字符(string user, bool valid)
        => Assert.Equal(valid, TunnelValidation.IsValidUserName(user));

    [Fact]
    public void 定义校验拒绝低端口_重复端口与空清单()
    {
        Assert.Null(TunnelValidation.Validate(Sample()));

        var low = Sample();
        low.Forwards[0].ListenPort = 80;
        Assert.Contains("1024", TunnelValidation.Validate(low), StringComparison.Ordinal);

        var duplicated = Sample();
        duplicated.Forwards[1].ListenPort = 13389;
        Assert.Contains("重复", TunnelValidation.Validate(duplicated), StringComparison.Ordinal);

        var empty = Sample();
        empty.Forwards.Clear();
        Assert.Contains("至少", TunnelValidation.Validate(empty), StringComparison.Ordinal);

        var newline = Sample();
        newline.Name = "a\nb";
        Assert.NotNull(TunnelValidation.Validate(newline));
    }

    [Fact]
    public void 摘要只随决定服务内容的字段变化()
    {
        var tunnel = Sample();
        var original = tunnel.ComputeFingerprint();

        tunnel.Name = "改名";
        tunnel.Forwards[0].Description = "说明";
        Assert.Equal(original, tunnel.ComputeFingerprint());

        tunnel.Forwards[0].TargetPort = 3390;
        Assert.NotEqual(original, tunnel.ComputeFingerprint());
    }

    // ── 中转服务器脚本 ─────────────────────────────────────────

    [Fact]
    public void 授权行只放开指定端口的反向转发_并挡住命令执行()
    {
        var tunnel = Sample();

        var line = RelayScripts.BuildAuthorizedKeyLine(tunnel, PublicKey);

        Assert.StartsWith(
            "restrict,port-forwarding,command=\"/bin/false\",permitopen=\"127.0.0.1:9\"," +
            "permitlisten=\"127.0.0.1:13389\",permitlisten=\"127.0.0.1:10022\" ssh-ed25519 ",
            line, StringComparison.Ordinal);
        Assert.EndsWith(" remoteflow-tunnel:" + tunnel.ShortId, line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ssh-ed25519 AAAA' ; id ; '")]
    [InlineData("ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQC7vbqajDRfQ8DGkmQ0000000000")]
    [InlineData("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl\nx")]
    public void 授权行拒绝格式不对的公钥(string key)
        => Assert.Throws<ArgumentException>(() => RelayScripts.BuildAuthorizedKeyLine(Sample(), key));

    [Fact]
    public void 脚本用LF换行且不接受异常标识()
    {
        Assert.DoesNotContain('\r', RelayScripts.BuildAuthorizeScript(Sample(), PublicKey));
        Assert.Throws<ArgumentException>(() => RelayScripts.BuildRevokeScript("abc'; id; '"));
    }

    [Fact]
    public void 授权脚本在真实shell里可重复执行_只改动自己的那一行()
    {
        // Windows 上用 Git 自带的 sh；没有可用的 sh 时无法运行本测试。
        var shell = FindShell();
        Assert.True(shell is not null, "运行本测试需要 sh（Windows 上使用 Git 自带的 sh.exe）。");
        var home = Path.Combine(_workspace.Root, "home");
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        var file = Path.Combine(home, ".ssh", "authorized_keys");
        var tunnel = Sample();
        var other = $"ssh-ed25519 AAAAother user@host\nssh-ed25519 AAAAold remoteflow-tunnel:{tunnel.ShortId}x\n";
        // 末行故意不带换行
        File.WriteAllText(file, other + "ssh-ed25519 AAAAlast no-newline");

        Run(shell!, home, RelayScripts.BuildAuthorizeScript(tunnel, PublicKey));
        Run(shell!, home, RelayScripts.BuildAuthorizeScript(tunnel, PublicKey));
        var authorized = File.ReadAllLines(file);

        Assert.Equal(4, authorized.Length);
        Assert.Equal(RelayScripts.BuildAuthorizedKeyLine(tunnel, PublicKey), authorized[^1]);
        Assert.Contains("ssh-ed25519 AAAAlast no-newline", authorized);

        Run(shell!, home, RelayScripts.BuildRevokeScript(tunnel.ShortId));

        Assert.Equal(
            ["ssh-ed25519 AAAAother user@host", $"ssh-ed25519 AAAAold remoteflow-tunnel:{tunnel.ShortId}x", "ssh-ed25519 AAAAlast no-newline"],
            File.ReadAllLines(file));
    }

    private static string? FindShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "/bin/sh";
        }

        var git = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "sh.exe");
        return File.Exists(git) ? git : null;
    }

    private static void Run(string shell, string home, string script)
    {
        var start = new ProcessStartInfo(shell, "-s")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        start.Environment["HOME"] = home.Replace('\\', '/');
        if (OperatingSystem.IsWindows())
        {
            start.Environment["PATH"] = Path.GetDirectoryName(shell) + ";" + start.Environment["PATH"];
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void 从ss与netstat输出解析回环监听端口()
    {
        const string output = """
            State  Recv-Q Send-Q Local Address:Port  Peer Address:Port
            LISTEN 0      128        127.0.0.1:13389      0.0.0.0:*
            LISTEN 0      128          0.0.0.0:22         0.0.0.0:*
            LISTEN 0      4096     192.0.2.10:8080       0.0.0.0:*
            LISTEN 0      128            [::1]:631          [::]:*
            tcp        0      0 127.0.0.1:10022         0.0.0.0:*               LISTEN
            """;

        Assert.Equal([22, 10022, 13389], RelayScripts.ParseLoopbackListeningPorts(output).Order());
    }

    // ── 经跳转主机访问回环地址时的身份记录 ─────────────────────

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("::1", true)]
    [InlineData("pc01.corp.example", false)]
    [InlineData("203.0.113.7", false)]
    public void 只有回环目标按跳转主机区分身份记录(string target, bool scoped)
    {
        var first = SshJumpRoute.TrustHostFor(target, "relay-a.example.com", 22);
        var second = SshJumpRoute.TrustHostFor(target, "relay-b.example.com", 22);

        Assert.Equal(scoped, first != second);
        Assert.Equal(!scoped, first == target);
    }

    // ── 存储 ───────────────────────────────────────────────────

    [Fact]
    public async Task 存储按Id覆盖_损坏时报错而不是当成空列表()
    {
        var path = Path.Combine(_workspace.Root, "tunnels.json");
        var store = new JsonTunnelStore(path);
        var tunnel = Sample();
        await store.SaveAsync(tunnel);
        tunnel.Name = "新名称";
        await store.SaveAsync(tunnel);

        Assert.Equal("新名称", Assert.Single(await store.GetAllAsync()).Name);
        await store.DeleteAsync(tunnel.Id);
        Assert.Empty(await store.GetAllAsync());

        await File.WriteAllTextAsync(path, "{ broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAllAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(Sample()));
        Assert.Equal("{ broken", await File.ReadAllTextAsync(path));
    }

    // ── 部署流程 ───────────────────────────────────────────────

    [Fact]
    public async Task 安装按顺序写公钥再装服务_取消时撤回公钥且不记为已安装()
    {
        var fixture = await Deployment.CreateAsync(_workspace);
        var tunnel = fixture.Tunnel();
        fixture.Host.Outcome = LocalTunnelOutcome.Declined;

        var result = await fixture.Service.InstallAsync(tunnel, null, default);

        Assert.True(result.Cancelled);
        Assert.Equal(2, fixture.Shell.Scripts.Count);
        Assert.Contains(PublicKey, fixture.Shell.Scripts[0], StringComparison.Ordinal);
        Assert.DoesNotContain(PublicKey, fixture.Shell.Scripts[1], StringComparison.Ordinal);
        Assert.Null(tunnel.InstalledAt);
        Assert.DoesNotContain("test-secret", string.Concat(fixture.Shell.Scripts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 端口已被占用时不写公钥也不安装()
    {
        var fixture = await Deployment.CreateAsync(_workspace);
        fixture.Shell.Listening = "LISTEN 0 128 127.0.0.1:13389 0.0.0.0:*\n";

        var result = await fixture.Service.InstallAsync(fixture.Tunnel(), null, default);

        Assert.False(result.Succeeded);
        Assert.Contains("13389", result.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Shell.Scripts);
        Assert.Null(fixture.Host.Installed);
    }

    [Fact]
    public async Task 安装成功后记录状态_固定中转服务器公钥_卸载时撤回授权()
    {
        var fixture = await Deployment.CreateAsync(_workspace);
        var tunnel = fixture.Tunnel();
        fixture.Host.OnInstall = () => fixture.Shell.Listening =
            "LISTEN 0 128 127.0.0.1:13389 0.0.0.0:*\nLISTEN 0 128 127.0.0.1:10022 0.0.0.0:*\n";

        var installed = await fixture.Service.InstallAsync(tunnel, null, default);

        Assert.True(installed.Succeeded, installed.Message);
        Assert.Equal("ssh-ed25519 AAAAhostkey", fixture.Host.Installed!.RelayHostKey);
        Assert.Equal("rftunnel", fixture.Host.Installed.RelayUser);
        Assert.Equal(tunnel.ComputeFingerprint(), Assert.Single(await fixture.Store.GetAllAsync()).InstalledFingerprint);

        var removed = await fixture.Service.UninstallAsync(tunnel, null, default);

        Assert.True(removed.Succeeded, removed.Message);
        Assert.Null(Assert.Single(await fixture.Store.GetAllAsync()).InstalledAt);
        Assert.DoesNotContain(PublicKey, fixture.Shell.Scripts[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task 卸载时服务器连不上_本机照常卸载并说明授权还在()
    {
        var fixture = await Deployment.CreateAsync(_workspace);
        var tunnel = fixture.Tunnel();
        fixture.Shells.Fail = true;

        var removed = await fixture.Service.UninstallAsync(tunnel, null, default);

        Assert.False(removed.Succeeded);
        Assert.True(fixture.Host.Uninstalled);
        Assert.Contains("remoteflow-tunnel:" + tunnel.ShortId, removed.Message, StringComparison.Ordinal);
    }

    // ── 编辑器与访问连接 ───────────────────────────────────────

    [Fact]
    public void 编辑器只列直接连接的SSH_建议端口不重复()
    {
        var relay = new ConnectionProfile { Name = "relay", Host = "relay.example.com", Port = 22, Protocol = ProtocolType.Ssh };
        var jumped = new ConnectionProfile { Name = "jumped", Host = "x", Protocol = ProtocolType.Ssh };
        jumped.Network.JumpConnectionId = relay.Id;
        var rdp = new ConnectionProfile { Name = "rdp", Host = "y", Protocol = ProtocolType.Rdp };
        var editor = new TunnelEditorViewModel(null, [relay, jumped, rdp]);

        Assert.Equal([relay.Id], editor.RelayOptions.Select(o => o.Id));

        editor.AddForwardCommand.Execute(TunnelEditorViewModel.Presets[0]);
        editor.AddForwardCommand.Execute(TunnelEditorViewModel.Presets[0]);
        Assert.Equal(["13389", "13390"], editor.Forwards.Select(f => f.ListenPortText));

        Assert.Null(editor.Build());
        Assert.NotEmpty(editor.ValidationMessage);

        editor.Name = " 办公室 ";
        editor.SelectedRelay = editor.RelayOptions[0];
        editor.Forwards[0].TargetHost = " pc01 ";
        editor.Forwards[1].TargetHost = "pc02";
        var built = editor.Build();
        Assert.Equal("办公室", built!.Name);
        Assert.Equal("pc01", built.Forwards[0].TargetHost);
    }

    [Fact]
    public void 访问连接按默认端口推断协议_经中转服务器跳转_已有的跳过()
    {
        var tunnel = Sample();
        tunnel.Forwards.Add(new TunnelForward { ListenPort = 10443, TargetHost = "web", TargetPort = 443 });
        var existing = new ConnectionProfile { Host = "127.0.0.1", Port = 10022, Protocol = ProtocolType.Ssh };
        existing.Network.JumpConnectionId = tunnel.RelayConnectionId;

        var (created, skipped) = TunnelsPageViewModel.BuildAccessConnections(tunnel, [existing]);

        var profile = Assert.Single(created);
        Assert.Equal((ProtocolType.Rdp, "127.0.0.1", 13389), (profile.Protocol, profile.Host, profile.Port));
        Assert.Equal(tunnel.RelayConnectionId, profile.Network.JumpConnectionId);
        Assert.Equal("pc01.corp.example:3389", profile.Name);
        Assert.Equal(2, skipped.Count);
    }

    // ── 替身 ───────────────────────────────────────────────────

    private sealed class Deployment
    {
        public required TunnelDeploymentService Service { get; init; }
        public required JsonTunnelStore Store { get; init; }
        public required FakeShell Shell { get; init; }
        public required FakeShellFactory Shells { get; init; }
        public required FakeHost Host { get; init; }
        public required Guid RelayId { get; init; }

        public TunnelDefinition Tunnel()
        {
            var tunnel = Sample();
            tunnel.RelayConnectionId = RelayId;
            return tunnel;
        }

        public static async Task<Deployment> CreateAsync(TempWorkspace workspace)
        {
            var database = new RemoteFlowDatabase(workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);
            database.Initialize();
            var connections = new SqliteConnectionRepository(database);
            var credentials = new CredentialService(
                new SqliteCredentialRepository(database), new InMemoryCredentialVault(), NullLogger<CredentialService>.Instance);
            var credential = await credentials.CreateAsync(
                new Credential { Name = "relay", Type = CredentialType.SshPassword, Username = "rftunnel" }, "test-secret", null);
            var relay = new ConnectionProfile
            {
                Name = "relay", Host = "relay.example.com", Port = 22, Protocol = ProtocolType.Ssh, CredentialId = credential.Id,
            };
            await connections.AddAsync(relay, default);

            var shell = new FakeShell();
            var shells = new FakeShellFactory(shell);
            var host = new FakeHost();
            var store = new JsonTunnelStore(Path.Combine(workspace.Root, "tunnels.json"));
            return new Deployment
            {
                Store = store, Shell = shell, Shells = shells, Host = host, RelayId = relay.Id,
                Service = new TunnelDeploymentService(store, connections, credentials, shells, host)
                {
                    VerifyTimeout = TimeSpan.FromMilliseconds(200), VerifyInterval = TimeSpan.FromMilliseconds(10),
                },
            };
        }
    }

    private sealed class FakeShell : IRemoteShell
    {
        public string Listening { get; set; } = string.Empty;
        public List<string> Scripts { get; } = [];
        public string HostKey => "ssh-ed25519 AAAAhostkey";

        public Task<RemoteCommandResult> RunAsync(string command, string? standardInput, CancellationToken cancellationToken)
        {
            if (standardInput is not null)
            {
                Scripts.Add(standardInput);
                return Task.FromResult(new RemoteCommandResult(0, string.Empty, string.Empty));
            }

            return Task.FromResult(new RemoteCommandResult(0, Listening, string.Empty));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeShellFactory(FakeShell shell) : IRemoteShellFactory
    {
        public bool Fail { get; set; }

        public Task<IRemoteShell> ConnectAsync(
            ConnectionProfile profile, ResolvedCredential credential, ISshHostKeyPolicy? hostKeyPolicy,
            ISshInteractiveAuthPrompt? authPrompt, CancellationToken cancellationToken)
            => Fail
                ? throw ConnectionException.FromCode(ConnectionErrorCode.NetworkUnreachable)
                : Task.FromResult<IRemoteShell>(shell);
    }

    private sealed class FakeHost : ILocalTunnelHost
    {
        public LocalTunnelOutcome Outcome { get; set; } = LocalTunnelOutcome.Done;
        public LocalTunnelSpec? Installed { get; private set; }
        public bool Uninstalled { get; private set; }
        public Action? OnInstall { get; set; }

        public string? CheckAvailability() => null;

        public Task<ITunnelKey> CreateKeyAsync(CancellationToken cancellationToken)
            => Task.FromResult<ITunnelKey>(new Key());

        public Task<LocalTunnelResult> InstallAsync(LocalTunnelSpec spec, ITunnelKey key, CancellationToken cancellationToken)
        {
            if (Outcome == LocalTunnelOutcome.Done)
            {
                Installed = spec;
                OnInstall?.Invoke();
            }

            return Task.FromResult(new LocalTunnelResult(Outcome));
        }

        public Task<LocalTunnelResult> UninstallAsync(string shortId, CancellationToken cancellationToken)
        {
            Uninstalled = true;
            return Task.FromResult(LocalTunnelResult.Done);
        }

        public Task<LocalTunnelResult> SetRunningAsync(string shortId, bool running, CancellationToken cancellationToken)
            => Task.FromResult(LocalTunnelResult.Done);

        public Task<LocalTunnelStatus> GetStatusAsync(string shortId, CancellationToken cancellationToken)
            => Task.FromResult(new LocalTunnelStatus(LocalTunnelState.Running));

        private sealed class Key : ITunnelKey
        {
            public string PublicKey => TunnelTests.PublicKey;
            public string PrivateKeyPath => string.Empty;
            public void Dispose() { }
        }
    }
}
