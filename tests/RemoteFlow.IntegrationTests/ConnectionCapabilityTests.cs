using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Import;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Network;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>跳转主机、网络唤醒、RD 网关与外部配置导入。</summary>
public sealed class ConnectionCapabilityTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly SqliteConnectionRepository _connections;
    private readonly SqliteCredentialRepository _credentialRepository;
    private readonly CredentialService _credentials;
    private readonly RemoteFlowDatabase _database;
    private readonly RecordingRouteFactory _routes = new();

    public ConnectionCapabilityTests()
    {
        _database = new RemoteFlowDatabase(_workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);
        _database.Initialize();
        _connections = new SqliteConnectionRepository(_database);
        _credentialRepository = new SqliteCredentialRepository(_database);
        _credentials = new CredentialService(
            _credentialRepository, new InMemoryCredentialVault(), NullLogger<CredentialService>.Instance);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    // ── 保存与兼容 ─────────────────────────────────────────────

    [Fact]
    public async Task 网络与网关设置能保存读回_数据库结构版本不变()
    {
        var jump = await AddAsync("jump", ProtocolType.Ssh);
        var profile = new ConnectionProfile { Name = "内网服务器", Host = "srv", Port = 3389, Protocol = ProtocolType.Rdp };
        profile.Network.JumpConnectionId = jump.Id;
        profile.Network.MacAddress = "3C:52:82:1A:2B:3C";
        profile.Rdp.AdminSession = true;
        profile.Rdp.GatewayHost = "gw.example.com";
        profile.Rdp.GatewayUsage = RdGatewayUsage.BypassLocal;
        await _connections.AddAsync(profile, default);

        var loaded = await _connections.GetByIdAsync(profile.Id);

        Assert.Equal(jump.Id, loaded!.Network.JumpConnectionId);
        Assert.Equal("3C:52:82:1A:2B:3C", loaded.Network.MacAddress);
        Assert.True(loaded.Rdp.AdminSession);
        Assert.Equal(RdGatewayUsage.BypassLocal, loaded.Rdp.GatewayUsage);
        Assert.Equal("gw.example.com", loaded.Rdp.GatewayHost);
        Assert.Equal(8, RemoteFlowDatabase.CurrentSchemaVersion);
    }

    [Fact]
    public async Task 旧版本写入的连接读出时为直接连接()
    {
        var profile = await AddAsync("old", ProtocolType.Rdp);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """UPDATE connections SET options_json = '{"Rdp":{"Domain":"d"},"Ssh":{},"Vnc":{}}';""";
            command.ExecuteNonQuery();
        }

        var loaded = await _connections.GetByIdAsync(profile.Id);

        Assert.Null(loaded!.Network.JumpConnectionId);
        Assert.False(loaded.Rdp.UsesGateway);
        Assert.False(loaded.Rdp.AdminSession);
        Assert.True(loaded.IsDirectlyReachable);
    }

    // ── 跳转主机：绝不退回直连 ────────────────────────────────────

    [Fact]
    public async Task 没设跳转主机时不建路由()
        => Assert.Null(await Resolver().CreateAsync(await AddAsync("a", ProtocolType.Ssh), null, null, default));

    [Theory]
    [InlineData("deleted", "已不存在")]
    [InlineData("self", "自身")]
    [InlineData("notssh", "不是 SSH")]
    [InlineData("nested", "只支持一级")]
    [InlineData("nocredential", "指定已保存的凭据")]
    [InlineData("accountonly", "没有保存密码或私钥")]
    [InlineData("gateway", "不能同时使用")]
    [InlineData("nofactory", "暂不支持")]
    public async Task 条件不满足时抛出说明原因的异常(string scenario, string expected)
    {
        var jump = await AddJumpAsync(
            scenario == "notssh" ? ProtocolType.Rdp : ProtocolType.Ssh,
            password: scenario == "accountonly" ? null : "secret",
            withCredential: scenario != "nocredential");
        if (scenario == "nested")
        {
            jump.Network.JumpConnectionId = Guid.NewGuid();
            await _connections.UpdateAsync(jump, default);
        }

        var target = new ConnectionProfile { Name = "t", Host = "t", Port = 3389, Protocol = ProtocolType.Rdp };
        target.Network.JumpConnectionId = scenario switch
        {
            "deleted" => Guid.NewGuid(),
            "self" => target.Id,
            _ => jump.Id,
        };
        if (scenario == "gateway")
        {
            target.Rdp.GatewayHost = "gw";
            target.Rdp.GatewayUsage = RdGatewayUsage.Always;
        }

        var resolver = scenario == "nofactory"
            ? new SessionRouteResolver(_connections, _credentials)
            : Resolver();

        var error = await Assert.ThrowsAsync<ConnectionException>(() => resolver.CreateAsync(target, null, null, default));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Empty(_routes.Created);
    }

    [Fact]
    public async Task 条件满足时用跳转主机自己的凭据建路由()
    {
        var jump = await AddJumpAsync(ProtocolType.Ssh, password: "secret");
        var target = new ConnectionProfile { Name = "t", Host = "t", Port = 22, Protocol = ProtocolType.Ssh };
        target.Network.JumpConnectionId = jump.Id;

        var route = await Resolver().CreateAsync(target, null, null, default);

        Assert.NotNull(route);
        var created = Assert.Single(_routes.Created);
        Assert.Equal(jump.Id, created.Jump);
        Assert.Equal("jumper", created.User);
    }

    [Fact]
    public void 回环地址按目标派生_稳定且不用127_0_0_1()
    {
        var first = SshJumpRouteAddress("Server-A", 3389);

        Assert.Equal(first, SshJumpRouteAddress("server-a", 3389));
        Assert.NotEqual(first, SshJumpRouteAddress("server-b", 3389));
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(first)));
        Assert.NotEqual("127.0.0.1", first);
        Assert.All(Enumerable.Range(0, 2000), i =>
        {
            var last = int.Parse(SshJumpRouteAddress($"h{i}", 22).Split('.')[3], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(last, 2, 254);
        });
    }

    private static string SshJumpRouteAddress(string host, int port) => SshJumpRoute.LoopbackAddressFor(host, port);

    [Fact]
    public void 经路由的失败提示指出应检查跳转主机到目标()
    {
        var route = new RecordingRouteFactory.FakeRoute("办公室跳转主机");

        var hinted = RouteHint.Append("协议协商失败。", null, ConnectionErrorCode.ProtocolNegotiationFailed, route, "db", 22);
        var auth = RouteHint.Append("认证失败。", null, ConnectionErrorCode.AuthenticationFailed, route, "db", 22);
        var direct = RouteHint.Append("协议协商失败。", null, ConnectionErrorCode.ProtocolNegotiationFailed, null, "db", 22);

        Assert.Contains("办公室跳转主机", hinted, StringComparison.Ordinal);
        Assert.Contains("db:22", hinted, StringComparison.Ordinal);
        Assert.Equal("认证失败。", auth);
        Assert.Equal("协议协商失败。", direct);
    }

    // ── 编辑器 ─────────────────────────────────────────────────

    [Fact]
    public void 跳转主机已失效时保存被拦下_不会悄悄改成直接连接()
    {
        var missing = Guid.NewGuid();
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 22, Protocol = ProtocolType.Ssh };
        profile.Network.JumpConnectionId = missing;

        var editor = new ConnectionEditorViewModel(profile, [], [], [], new AppSettings(), jumpCandidates: []);

        Assert.Equal(missing, editor.SelectedJump!.Id);
        Assert.Null(editor.Build());
        Assert.Contains("跳转主机", editor.ValidationMessage, StringComparison.Ordinal);

        editor.SelectedJump = editor.JumpOptions[0];
        Assert.Null(editor.Build()!.Network.JumpConnectionId);
    }

    [Fact]
    public void 不提供跳转主机清单的平台保存时原样保留设置()
    {
        var jumpId = Guid.NewGuid();
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 22, Protocol = ProtocolType.Ssh };
        profile.Network.JumpConnectionId = jumpId;

        var editor = new ConnectionEditorViewModel(profile, [], [], [], new AppSettings());

        Assert.Equal(jumpId, editor.Build()!.Network.JumpConnectionId);
    }

    [Fact]
    public void 跳转主机候选排除自身_非SSH与自身经跳转主机的连接()
    {
        var self = new ConnectionProfile { Name = "self", Host = "h", Protocol = ProtocolType.Ssh };
        var usable = new ConnectionProfile { Name = "usable", Host = "u", Protocol = ProtocolType.Ssh };
        var rdp = new ConnectionProfile { Name = "rdp", Host = "r", Protocol = ProtocolType.Rdp };
        var chained = new ConnectionProfile { Name = "chained", Host = "c", Protocol = ProtocolType.Ssh };
        chained.Network.JumpConnectionId = usable.Id;

        var editor = new ConnectionEditorViewModel(
            self, [], [], [], new AppSettings(), jumpCandidates: [self, usable, rdp, chained]);

        Assert.Equal([null, usable.Id], editor.JumpOptions.Select(o => o.Id));
    }

    [Fact]
    public void 物理地址与网关在保存时校验()
    {
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 3389, Protocol = ProtocolType.Rdp };
        var editor = new ConnectionEditorViewModel(profile, [], [], [], new AppSettings(), jumpCandidates: []);

        editor.MacAddress = "12-34";
        Assert.Null(editor.Build());

        editor.MacAddress = "3c-52-82-1a-2b-3c";
        editor.SelectedGatewayUsage = editor.GatewayUsageOptions.Single(o => o.Value == RdGatewayUsage.Always);
        Assert.Null(editor.Build());

        editor.GatewayHost = " gw.example.com ";
        var built = editor.Build();
        Assert.Equal("3C:52:82:1A:2B:3C", built!.Network.MacAddress);
        Assert.Equal("gw.example.com", built.Rdp.GatewayHost);
        Assert.False(built.IsDirectlyReachable);
    }

    // ── 网络唤醒 ───────────────────────────────────────────────

    [Theory]
    [InlineData("3c:52:82:1a:2b:3c", "3C:52:82:1A:2B:3C")]
    [InlineData("3C52.821A.2B3C", "3C:52:82:1A:2B:3C")]
    [InlineData(" 3c-52-82-1a-2b-3c ", "3C:52:82:1A:2B:3C")]
    [InlineData("3c52821a2b", null)]
    [InlineData("00:00:00:00:00:00", null)]
    [InlineData("ff:ff:ff:ff:ff:ff", null)]
    [InlineData("01:00:5e:00:00:01", null)]
    [InlineData("zz:52:82:1a:2b:3c", null)]
    public void 物理地址归一化(string input, string? expected)
        => Assert.Equal(expected, WakeOnLan.TryNormalizeMac(input, out var mac) ? mac : null);

    [Fact]
    public void 唤醒数据包为6个FF加16次地址_定向广播地址按掩码计算()
    {
        var packet = WakeOnLan.BuildMagicPacket("3C:52:82:1A:2B:3C");

        Assert.Equal(102, packet.Length);
        Assert.All(packet.Take(6), b => Assert.Equal(0xFF, b));
        Assert.Equal([0x3C, 0x52, 0x82, 0x1A, 0x2B, 0x3C], packet.Skip(96));
        Assert.Equal(
            IPAddress.Parse("203.0.127.255"),
            WakeOnLanSender.DirectedBroadcast(IPAddress.Parse("203.0.113.7"), IPAddress.Parse("255.255.240.0")));
    }

    // ── 导入 ───────────────────────────────────────────────────

    [Fact]
    public void SSH配置按首个匹配值取值_Host星号提供默认值()
    {
        var source = SshConfigParser.Parse("""
            # 注释
            Host bastion
              HostName bastion.example.com
              User ops
              Port 2222

            Host web db-*
              User ignored-for-wildcard

            Host web
              HostName=%h.internal.example.com
              ProxyJump bastion

            Host chain
              ProxyJump a,b
              IdentityFile "~/.ssh/id ed25519"

            Match host something
              User from-match

            Host *
              User fallback
              Port 22
            """);

        var byName = source.Candidates.ToDictionary(c => c.Name);
        Assert.Equal(["bastion", "web", "chain"], source.Candidates.Select(c => c.Name));
        Assert.Equal(("bastion.example.com", 2222, "ops"), (byName["bastion"].Host, byName["bastion"].Port, byName["bastion"].UserName));
        Assert.Equal("web.internal.example.com", byName["web"].Host);
        Assert.Equal("ignored-for-wildcard", byName["web"].UserName);
        Assert.Equal("bastion", byName["web"].JumpName);
        Assert.Null(byName["chain"].JumpName);
        Assert.Contains(byName["chain"].Notes, n => n.Contains("多级跳转", StringComparison.Ordinal));
        Assert.Contains(byName["chain"].Notes, n => n.Contains("~/.ssh/id ed25519", StringComparison.Ordinal));
        Assert.Equal("fallback", byName["chain"].UserName);
        Assert.Contains(source.Warnings, w => w.Contains("Match", StringComparison.Ordinal));
    }

    [Fact]
    public void RDP文件读出地址网关与选项_忽略密码()
    {
        var source = RdpFileParser.Parse("生产", string.Join("\r\n",
            "full address:s:srv.example.com:3390",
            "username:s:CONTOSO\\admin",
            "administrative session:i:1",
            "redirectclipboard:i:0",
            "audiomode:i:0",
            "use multimon:i:1",
            "gatewayhostname:s:gw.example.com",
            "gatewayusagemethod:i:2",
            "password 51:b:0100000FFFF"));

        var candidate = Assert.Single(source.Candidates);
        Assert.Equal(("srv.example.com", 3390), (candidate.Host, candidate.Port));
        Assert.True(candidate.Rdp!.AdminSession);
        Assert.False(candidate.Rdp.RedirectClipboard);
        Assert.True(candidate.Rdp.RedirectAudio);
        Assert.True(candidate.Rdp.UseMultimon);
        Assert.Equal(RdGatewayUsage.BypassLocal, candidate.Rdp.GatewayUsage);
        Assert.DoesNotContain(candidate.Notes, n => n.Contains("0100000", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("host", "host", 3389)]
    [InlineData("host:4000", "host", 4000)]
    [InlineData("[fd00::1]:4000", "fd00::1", 4000)]
    [InlineData("fd00::1", "fd00::1", 3389)]
    [InlineData("host:99999", null, 0)]
    [InlineData("bad host", null, 0)]
    public void 远程桌面地址拆分(string address, string? host, int port)
    {
        var ok = Core.Import.RdpAddress.TrySplit(address, out var actualHost, out var actualPort);

        Assert.Equal(host is not null, ok);
        if (ok)
        {
            Assert.Equal((host, port), (actualHost, actualPort));
        }
    }

    [Fact]
    public async Task 导入时关联唯一匹配的凭据与跳转主机_已存在的跳过()
    {
        var credential = await _credentials.CreateAsync(
            new Credential { Name = "ops", Type = CredentialType.SshPassword, Username = "ops" }, "p", null);
        var existing = new ConnectionProfile { Name = "old", Host = "old.example.com", Port = 22, Protocol = ProtocolType.Ssh };
        await _connections.AddAsync(existing, default);
        var service = new ConnectionImportService(
            _connections, _credentialRepository, NullLogger<ConnectionImportService>.Instance);

        // web 排在它的跳转主机 bastion 之前：对应关系不能依赖先后顺序。
        var plan = await service.PlanAsync(SshConfigParser.Parse("""
            Host web
              ProxyJump bastion
              User nobody
            Host bastion
              User ops
            Host deeper
              ProxyJump web
            Host lost
              ProxyJump nowhere
            Host old
              HostName old.example.com
            """));
        var outcome = await service.ApplyAsync(plan);

        Assert.Equal(4, outcome.Imported);
        Assert.Single(plan.Skipped);
        var all = (await _connections.GetAllAsync()).ToDictionary(c => c.Name);
        Assert.Equal(all["bastion"].Id, all["web"].Network.JumpConnectionId);
        Assert.Equal(credential.Id, all["bastion"].CredentialId);
        Assert.Null(all["web"].CredentialId);
        Assert.Contains("nobody", all["web"].Notes, StringComparison.Ordinal);
        Assert.Null(all["deeper"].Network.JumpConnectionId);
        Assert.Contains("只支持一级", all["deeper"].Notes, StringComparison.Ordinal);
        Assert.Null(all["lost"].Network.JumpConnectionId);
        Assert.Contains("nowhere", all["lost"].Notes, StringComparison.Ordinal);
    }

    // ── 连接路径的显示与在线探测目标 ──────────────────────────────

    [Fact]
    public void 经跳转主机的连接探测跳转主机_悬停说明状态属于跳转主机()
    {
        var jump = new ConnectionProfile { Name = "bastion", Host = "bastion.example.com", Port = 2222, Protocol = ProtocolType.Ssh };
        var target = new ConnectionProfile { Name = "web", Host = "web.internal.example", Port = 22, Protocol = ProtocolType.Ssh };
        target.Network.JumpConnectionId = jump.Id;
        var item = new ConnectionItemViewModel(target);

        item.ApplyRoute(new Dictionary<Guid, ConnectionProfile> { [jump.Id] = jump, [target.Id] = target });
        item.SetProbeResult(true);

        Assert.True(item.HasRoute);
        Assert.False(item.IsRouteBroken);
        Assert.Equal(("bastion.example.com", 2222), item.ProbeTarget);
        Assert.Equal("跳转", item.RouteBadge);
        Assert.Equal("Id.RouteJump", item.RouteIconKey);
        Assert.Equal("在线", item.ConnectionStatusDisplay);
        Assert.Contains("bastion", item.RouteSummary, StringComparison.Ordinal);
        Assert.Contains("web.internal.example:22", item.RouteToolTip, StringComparison.Ordinal);
        Assert.Contains("无法从本机直接检测", item.ConnectionStatusTooltip, StringComparison.Ordinal);

        item.SetProbeResult(false);
        Assert.Equal("离线", item.ConnectionStatusDisplay);
    }

    [Fact]
    public void 直接连接选项只对设置了跳转主机且目标不是回环地址的连接提供()
    {
        var plain = new ConnectionItemViewModel(new ConnectionProfile { Name = "p", Host = "p.example", Protocol = ProtocolType.Ssh });
        Assert.False(plain.CanConnectDirect);

        var viaJump = new ConnectionProfile { Name = "j", Host = "web.internal.example", Protocol = ProtocolType.Rdp };
        viaJump.Network.JumpConnectionId = Guid.NewGuid();
        Assert.True(new ConnectionItemViewModel(viaJump).CanConnectDirect); // 跳转主机已不可用时同样可以直连

        foreach (var loopback in new[] { "127.0.0.1", "localhost", "::1", " 127.0.0.5 " })
        {
            var tunneled = new ConnectionProfile { Name = "t", Host = loopback, Protocol = ProtocolType.Rdp };
            tunneled.Network.JumpConnectionId = Guid.NewGuid();
            Assert.False(new ConnectionItemViewModel(tunneled).CanConnectDirect, loopback);
        }
    }

    [Fact]
    public void 直连副本保留原连接标识与设置_只去掉跳转主机()
    {
        var original = new ConnectionProfile
        {
            Name = "web", Host = "web.internal.example", Port = 2200, Protocol = ProtocolType.Ssh,
            CredentialId = Guid.NewGuid(), Favorite = true, Notes = "备注",
        };
        original.Network.JumpConnectionId = Guid.NewGuid();
        var jumpId = original.Network.JumpConnectionId;

        var direct = original.WithoutJumpHost();

        Assert.Equal(original.Id, direct.Id);
        Assert.Equal("web", direct.Name);
        Assert.Equal(2200, direct.Port);
        Assert.Equal(original.CredentialId, direct.CredentialId);
        Assert.True(direct.Favorite);
        Assert.Null(direct.Network.JumpConnectionId);
        Assert.Equal(jumpId, original.Network.JumpConnectionId); // 原连接不受影响
        Assert.NotSame(original.Network, direct.Network);
    }

    [Fact]
    public void 跳转主机不可用或经RD网关时没有可探测地址()
    {
        var orphan = new ConnectionProfile { Name = "o", Host = "o", Port = 22, Protocol = ProtocolType.Ssh };
        orphan.Network.JumpConnectionId = Guid.NewGuid();
        var broken = new ConnectionItemViewModel(orphan);
        broken.ApplyRoute(new Dictionary<Guid, ConnectionProfile> { [orphan.Id] = orphan });

        Assert.Null(broken.ProbeTarget);
        Assert.True(broken.IsRouteBroken);
        Assert.Equal("跳转不可用", broken.RouteBadge);
        Assert.Equal("Id.RouteBroken", broken.RouteIconKey);

        var viaGateway = new ConnectionProfile { Name = "g", Host = "g", Port = 3389, Protocol = ProtocolType.Rdp };
        viaGateway.Rdp.GatewayUsage = RdGatewayUsage.Always;
        viaGateway.Rdp.GatewayHost = "gw.example.com";
        var gateway = new ConnectionItemViewModel(viaGateway);
        gateway.ApplyRoute(new Dictionary<Guid, ConnectionProfile>());

        Assert.Null(gateway.ProbeTarget);
        Assert.False(gateway.IsRouteBroken);
        Assert.Equal("网关", gateway.RouteBadge);
        Assert.Equal("Id.RouteGateway", gateway.RouteIconKey);
        Assert.Contains("gw.example.com", gateway.RouteSummary, StringComparison.Ordinal);

        var direct = new ConnectionItemViewModel(new ConnectionProfile { Host = "d", Port = 22, Protocol = ProtocolType.Ssh });
        Assert.False(direct.HasRoute);
        Assert.Equal(("d", 22), direct.ProbeTarget);
    }

    [Fact]
    public void 编辑器校验出错时切到对应页签_改协议后离开RDP专有页签()
    {
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 3389, Protocol = ProtocolType.Rdp };
        var editor = new ConnectionEditorViewModel(profile, [], [], [], new AppSettings(), jumpCandidates: []);
        Assert.Equal(ConnectionEditorSection.General, editor.SelectedSection);
        Assert.False(editor.HasNetworkSettings);

        editor.MacAddress = "12-34";
        editor.SelectedSection = ConnectionEditorSection.Advanced;
        Assert.Null(editor.Build());
        Assert.Equal(ConnectionEditorSection.Network, editor.SelectedSection);

        editor.MacAddress = string.Empty;
        editor.Name = string.Empty;
        Assert.Null(editor.Build());
        Assert.Equal(ConnectionEditorSection.General, editor.SelectedSection);

        editor.SelectedGatewayUsage = editor.GatewayUsageOptions[1];
        Assert.True(editor.HasNetworkSettings);

        editor.SelectedSection = ConnectionEditorSection.Display;
        editor.Protocol = ProtocolType.Ssh;
        Assert.Equal(ConnectionEditorSection.General, editor.SelectedSection);
        Assert.False(editor.HasNetworkSettings);
    }

    [Fact]
    public async Task HybridMacStream_inherits_auto_matched_ssh_jump_for_tunnel_and_p2p_fallback()
    {
        var jump = await AddJumpAsync(ProtocolType.Ssh, "jump-pass");

        var macSsh = new ConnectionProfile
        {
            Name = "MacbookAir-SSH",
            Host = "198.51.100.17",
            Port = 22,
            Protocol = ProtocolType.Ssh,
        };
        macSsh.Network.JumpConnectionId = jump.Id;
        await _connections.AddAsync(macSsh, default);

        // LinkedSshProfileId 为 null（自动按主机地址匹配），且绑定了 P2P 目标 ID
        var macVnc = new ConnectionProfile
        {
            Name = "MacbookAir",
            Host = "198.51.100.17",
            Port = 5900,
            Protocol = ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        macVnc.Network.P2pTargetDeviceId = Guid.NewGuid();
        macVnc.Vnc.MacStream.Enabled = true;
        macVnc.Vnc.MacStream.TlsFingerprintSha256 = "deadbeef";
        await _connections.AddAsync(macVnc, default);

        var p2pFactory = new StubP2pRouteFactory();
        var resolver = new SessionRouteResolver(_connections, _credentials, _routes, p2pFactory);

        // 1. 显式 SSH 高速隧道模式：跳过 P2P，自动按 Host 继承同主机 SSH 连接的跳转主机
        await using var tunnelRoute = await resolver.CreateAsync(macVnc, null, null, default, SessionKind.MacStreamTunnel);
        Assert.NotNull(tunnelRoute);
        Assert.Equal(jump.Name, tunnelRoute.JumpName);
        Assert.Single(_routes.Created);

        // 2. 默认模式：返回带经典回退工厂的 LazyP2pSessionRoute，回退时同样能打开继承的 SSH 跳转主机
        await using var defaultRoute = await resolver.CreateAsync(macVnc, null, null, default, SessionKind.Default);
        var lazy = Assert.IsType<RemoteFlow.Core.P2p.LazyP2pSessionRoute>(defaultRoute);
        Assert.True(lazy.HasClassicFallback);
        var fallback = await lazy.OpenClassicFallbackRouteAsync(default);
        Assert.NotNull(fallback);
        Assert.Equal(jump.Name, fallback.JumpName);
        Assert.Equal(2, _routes.Created.Count);

        // 3. 显式选择「无（不关联）」Mac SSH：不从同主机 SSH 自动继承跳转主机
        macVnc.Vnc.MacStream.LinkedSshProfileId = RemoteFlow.Core.MacStream.MacStreamOptions.UnlinkedSshId;
        await using var unlinkedTunnel = await resolver.CreateAsync(macVnc, null, null, default, SessionKind.MacStreamTunnel);
        Assert.Null(unlinkedTunnel);
    }

    private sealed class StubP2pRouteFactory : RemoteFlow.Core.P2p.IP2pRouteFactory
    {
        public Task<ISessionRoute> CreateP2pRouteAsync(
            Guid targetDeviceId, string targetDeviceName, string serviceName, CancellationToken ct = default)
            => throw new InvalidOperationException("stub");
    }

    // ── 辅助 ───────────────────────────────────────────────────

    private SessionRouteResolver Resolver() => new(_connections, _credentials, _routes);

    private async Task<ConnectionProfile> AddAsync(string name, ProtocolType protocol)
    {
        var profile = new ConnectionProfile
        {
            Name = name, Host = name, Port = ConnectionProfile.GetDefaultPort(protocol), Protocol = protocol
        };
        await _connections.AddAsync(profile, default);
        return profile;
    }

    private async Task<ConnectionProfile> AddJumpAsync(ProtocolType protocol, string? password, bool withCredential = true)
    {
        var jump = new ConnectionProfile { Name = "跳转主机", Host = "jump", Port = 22, Protocol = protocol };
        if (withCredential)
        {
            var credential = await _credentials.CreateAsync(
                new Credential { Name = "jump-cred", Type = CredentialType.SshPassword, Username = "jumper" }, password, null);
            jump.CredentialId = credential.Id;
        }

        await _connections.AddAsync(jump, default);
        return jump;
    }

    private sealed class RecordingRouteFactory : ISessionRouteFactory
    {
        public List<(Guid Jump, string User)> Created { get; } = [];

        public ISessionRoute Create(
            ConnectionProfile jump, ResolvedCredential credential,
            ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt)
        {
            Created.Add((jump.Id, credential.Username));
            credential.Dispose();
            return new FakeRoute(jump.Name);
        }

        public sealed class FakeRoute(string name) : ISessionRoute
        {
            public string JumpName => name;

            public Task<RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken)
                => Task.FromResult(new RouteEndpoint("127.0.0.2", 1));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
