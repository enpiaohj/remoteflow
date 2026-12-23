using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>候选采集结果：候选地址列表 + STUN/NAT 诊断结果 + 是否具备公网 IPv6。</summary>
public sealed record P2pGatherResult(
    IReadOnlyList<P2pCandidate> Candidates,
    P2pStunResult Stun,
    bool HasGlobalIpv6);

/// <summary>
/// 在共享双栈 UDP 套接字上并行采集 LAN IPv4、公网 IPv6 与 STUN 公网映射候选地址。
/// </summary>
public static class P2pCandidateGatherer
{
    public const int PriorityLan = 100;
    public const int PriorityIpv6 = 90;
    public const int PriorityUpnp = 80;
    public const int PrioritySrflx = 70;
    public const int PriorityRelay = 10;

    /// <summary>创建支持 IPv4/IPv6 双栈的本地 UDP 套接字（供 STUN 探测与后续打洞/传输复用）。</summary>
    public static Socket CreateDualStackUdpSocket(int bindPort = 0)
    {
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        socket.DualMode = true;
        socket.ReceiveBufferSize = 2 * 1024 * 1024;
        socket.SendBufferSize = 2 * 1024 * 1024;
        // 屏蔽 Windows UDP ICMP Port Unreachable 触发的 WSAECONNRESET（10054）异常，避免打洞时误断接收循环。
        if (OperatingSystem.IsWindows())
        {
            const int SioUdpConnReset = -1744830452;
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        socket.Bind(new IPEndPoint(IPAddress.IPv6Any, bindPort));
        return socket;
    }

    public static async Task<P2pGatherResult> GatherAsync(
        Socket udpSocket,
        IReadOnlyList<IPEndPoint>? stunEndpoints = null,
        bool skipStun = false,
        CancellationToken ct = default)
    {
        var localPort = (udpSocket.LocalEndPoint as IPEndPoint)?.Port ?? 0;
        var candidates = new List<P2pCandidate>();
        var localIps = new HashSet<IPAddress>();
        var hasGlobalIpv6 = false;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }

            foreach (var uni in props.UnicastAddresses)
            {
                var ip = uni.Address;
                if (IPAddress.IsLoopback(ip)) continue;

                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    // 跳过 169.254.x.x APIPA 链路本地地址。
                    if (b[0] == 169 && b[1] == 254) continue;
                    localIps.Add(ip);
                    candidates.Add(new P2pCandidate(P2pCandidateType.Lan, ip.ToString(), localPort, PriorityLan));
                }
                else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobalUnicastIpv6(ip))
                {
                    hasGlobalIpv6 = true;
                    localIps.Add(ip);
                    // 去掉 ScopeId 以供远端直连。
                    var clean = new IPAddress(ip.GetAddressBytes());
                    candidates.Add(new P2pCandidate(P2pCandidateType.Ipv6, clean.ToString(), localPort, PriorityIpv6));
                }
            }
        }

        P2pStunResult stun;
        if (skipStun)
        {
            stun = new P2pStunResult(P2pNatType.Unknown, null, 0, null, null, null);
        }
        else
        {
            var servers = stunEndpoints ?? await StunClient.ResolveServersAsync(StunClient.DefaultServers, ct).ConfigureAwait(false);
            // 双栈套接字发 IPv4 需使用 IPv4-mapped IPv6 地址。
            var mappedServers = servers.Select(ep =>
                udpSocket.AddressFamily == AddressFamily.InterNetworkV6 && ep.AddressFamily == AddressFamily.InterNetwork
                    ? new IPEndPoint(ep.Address.MapToIPv6(), ep.Port)
                    : ep).ToList();

            stun = await StunClient.ProbeNatAsync(udpSocket, mappedServers, localIps, ct: ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stun.MappedAddress) && stun.MappedPort > 0)
            {
                candidates.Add(new P2pCandidate(P2pCandidateType.ServerReflexive, stun.MappedAddress, stun.MappedPort, PrioritySrflx));
            }
        }

        // 按优先级降序去重（同 IP+Port 仅留最高优先级）。
        var deduped = candidates
            .OrderByDescending(c => c.Priority)
            .GroupBy(c => $"{c.Ip}:{c.Port}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        return new P2pGatherResult(deduped, stun, hasGlobalIpv6);
    }

    /// <summary>判断是否为可跨公网路由的全局单播 IPv6 地址（排除链路本地 fe80:: 与私网 fc00::/7）。</summary>
    public static bool IsGlobalUnicastIpv6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv4MappedToIPv6)
            return false;
        var b = address.GetAddressBytes();
        // 排除 ULA (fc00::/7) 与未指定地址 (::)
        if ((b[0] & 0xFE) == 0xFC) return false;
        return (b[0] & 0xE0) == 0x20; // 2000::/3 全球单播段
    }
}
