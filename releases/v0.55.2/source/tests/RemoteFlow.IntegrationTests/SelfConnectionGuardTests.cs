using System.Net;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class SelfConnectionGuardTests
{
    private sealed class FakeConnections(params ConnectionProfile[] items) : IConnectionRepository
    {
        private readonly Dictionary<Guid, ConnectionProfile> _map = items.ToDictionary(p => p.Id);
        public Task<ConnectionProfile?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(_map.TryGetValue(id, out var p) ? p : null);
        public Task<IReadOnlyList<ConnectionProfile>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectionProfile>>(_map.Values.ToList());
        public Task<IReadOnlyList<ConnectionProfile>> GetByGroupAsync(Guid groupId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectionProfile>>([]);
        public Task<IReadOnlyList<ConnectionProfile>> GetFavoritesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ConnectionProfile>>([]);
        public Task AddAsync(ConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(ConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(_map.Count);
        public Task<int> CountByCredentialAsync(Guid credentialId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> CountByGroupAsync(Guid groupId, CancellationToken ct = default) => Task.FromResult(0);
        public Task TouchLastConnectedAsync(Guid id, DateTimeOffset timestamp, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeTunnelStore(params TunnelDefinition[] tunnels) : ITunnelStore
    {
        public Task<IReadOnlyList<TunnelDefinition>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TunnelDefinition>>(tunnels);
        public Task SaveAsync(TunnelDefinition tunnel, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeP2pFactory(Guid currentDeviceId) : IP2pRouteFactory
    {
        public Guid CurrentDeviceId => currentDeviceId;
        public Task<ISessionRoute> CreateP2pRouteAsync(Guid targetDeviceId, string targetDeviceName, string serviceName, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static SelfConnectionGuard CreateGuard(
        ConnectionProfile[]? connections = null,
        TunnelDefinition[]? tunnels = null,
        Guid? myP2pDeviceId = null,
        Dictionary<string, IPAddress[]>? dns = null)
    {
        IReadOnlySet<IPAddress> localIps = new HashSet<IPAddress>
        {
            IPAddress.Parse("10.0.0.50"),
            IPAddress.Parse("2001:db8::50"),
        };
        IReadOnlySet<string> localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WORKSTATION-A",
            "WORKSTATION-A.local",
            "workstation-a.corp.example",
        };
        return new SelfConnectionGuard(
            new FakeConnections(connections ?? []),
            tunnels is not null ? new FakeTunnelStore(tunnels) : null,
            myP2pDeviceId is { } id ? new FakeP2pFactory(id) : null,
            () => localIps,
            () => localNames,
            (host, _) => Task.FromResult(dns is not null && dns.TryGetValue(host, out var addrs) ? addrs : []));
    }

    [Fact]
    public async Task Blocks_jump_host_targeting_own_lan_ip_or_hostname_or_dns()
    {
        var jump = new ConnectionProfile { Name = "JumpVPS", Protocol = ProtocolType.Ssh, Host = "jump.example.com", Port = 22 };
        var guard = CreateGuard(
            connections: [jump],
            dns: new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["my-alias.internal"] = [IPAddress.Parse("10.0.0.50")],
                ["other.internal"] = [IPAddress.Parse("10.0.0.99")],
            });

        var rdpByIp = new ConnectionProfile
        {
            Name = "MyPC-IP", Protocol = ProtocolType.Rdp, Host = "10.0.0.50", Port = 3389,
            Network = new NetworkOptions { JumpConnectionId = jump.Id },
        };
        var rdpByName = new ConnectionProfile
        {
            Name = "MyPC-Name", Protocol = ProtocolType.Rdp, Host = "workstation-a", Port = 3389,
            Network = new NetworkOptions { JumpConnectionId = jump.Id },
        };
        var vncByDns = new ConnectionProfile
        {
            Name = "MyMac-DNS", Protocol = ProtocolType.Vnc, Host = "my-alias.internal", Port = 5900,
            Network = new NetworkOptions { JumpConnectionId = jump.Id },
        };
        var otherPc = new ConnectionProfile
        {
            Name = "OtherPC", Protocol = ProtocolType.Rdp, Host = "other.internal", Port = 3389,
            Network = new NetworkOptions { JumpConnectionId = jump.Id },
        };

        Assert.NotNull(await guard.CheckAsync(rdpByIp));
        Assert.NotNull(await guard.CheckAsync(rdpByName));
        Assert.NotNull(await guard.CheckAsync(vncByDns));
        Assert.Null(await guard.CheckAsync(otherPc));
    }

    [Fact]
    public async Task Blocks_jump_host_looping_back_through_own_installed_reverse_tunnel()
    {
        var jump1 = new ConnectionProfile { Name = "Relay-A", Protocol = ProtocolType.Ssh, Host = "relay.example.com", Port = 22 };
        var jump2SameHost = new ConnectionProfile { Name = "Relay-A-Copy", Protocol = ProtocolType.Ssh, Host = "relay.example.com", Port = 22 };
        var tunnel = new TunnelDefinition
        {
            Name = "本机桌面隧道",
            RelayConnectionId = jump1.Id,
            InstalledAt = DateTimeOffset.UtcNow,
            Forwards =
            [
                new TunnelForward { ListenPort = 13389, TargetHost = "127.0.0.1", TargetPort = 3389 },
                new TunnelForward { ListenPort = 13390, TargetHost = "10.0.0.99", TargetPort = 3389 },
            ],
        };

        var guard = CreateGuard(connections: [jump1, jump2SameHost], tunnels: [tunnel]);

        var loopSameRelay = new ConnectionProfile
        {
            Name = "经中转连自己", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 13389,
            Network = new NetworkOptions { JumpConnectionId = jump1.Id },
        };
        var loopCopyRelay = new ConnectionProfile
        {
            Name = "经副本中转连自己", Protocol = ProtocolType.Rdp, Host = "localhost", Port = 13389,
            Network = new NetworkOptions { JumpConnectionId = jump2SameHost.Id },
        };
        var forwardToOtherMachine = new ConnectionProfile
        {
            Name = "经中转连同网段其他主机", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 13390,
            Network = new NetworkOptions { JumpConnectionId = jump1.Id },
        };

        Assert.NotNull(await guard.CheckAsync(loopSameRelay));
        Assert.NotNull(await guard.CheckAsync(loopCopyRelay));
        Assert.Null(await guard.CheckAsync(forwardToOtherMachine));
    }

    [Fact]
    public async Task Blocks_p2p_targeting_self_and_allows_other_peer()
    {
        var selfId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var guard = CreateGuard(myP2pDeviceId: selfId);

        var toSelf = new ConnectionProfile
        {
            Name = "Self-P2P", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 3389,
            Network = new NetworkOptions { P2pTargetDeviceId = selfId, P2pTargetDeviceName = "WORKSTATION-A" },
        };
        var toOther = new ConnectionProfile
        {
            Name = "Peer-P2P", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 3389,
            Network = new NetworkOptions { P2pTargetDeviceId = otherId, P2pTargetDeviceName = "MacBookAir" },
        };

        Assert.NotNull(await guard.CheckAsync(toSelf));
        Assert.Null(await guard.CheckAsync(toOther));
    }

    [Fact]
    public async Task Direct_loopback_blocks_default_desktop_ports_but_allows_ssh_vmware_and_custom_forward_ports()
    {
        var guard = CreateGuard();

        var directRdpLoopback = new ConnectionProfile { Name = "LocalRDP", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 3389 };
        var directVncLoopback = new ConnectionProfile { Name = "LocalVNC", Protocol = ProtocolType.Vnc, Host = "localhost", Port = 5900 };
        var directRdpSelfIp = new ConnectionProfile { Name = "SelfIpRDP", Protocol = ProtocolType.Rdp, Host = "10.0.0.50", Port = 3389 };
        var externalManualForward = new ConnectionProfile { Name = "ManualSSH-L", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 13389 };
        var localSsh = new ConnectionProfile { Name = "LocalSSH", Protocol = ProtocolType.Ssh, Host = "127.0.0.1", Port = 22 };
        var vmwareConsole = new ConnectionProfile
        {
            Name = "LocalVM", Protocol = ProtocolType.Vnc, Host = "127.0.0.1", Port = 5900,
            Vmware = new VmwareOptions { Enabled = true },
        };

        Assert.NotNull(await guard.CheckAsync(directRdpLoopback));
        Assert.NotNull(await guard.CheckAsync(directVncLoopback));
        Assert.NotNull(await guard.CheckAsync(directRdpSelfIp));
        Assert.Null(await guard.CheckAsync(externalManualForward));
        Assert.Null(await guard.CheckAsync(localSsh));
        Assert.Null(await guard.CheckAsync(vmwareConsole));
    }
}
