using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 防止远程桌面（RDP / VNC / Mac 高速画面）最终连接到当前本机的循环守卫。
/// <para>
/// 覆盖五类自环场景：
/// 1) P2P 目标设备即当前本机；
/// 2) 经 SSH 跳转主机访问本机已安装的反向隧道端口（最终回环到本机）；
/// 3) 经 SSH 跳转主机连接到本机网卡 IP / 主机名 / 解析为本机的域名，或以本机为跳转主机连回环；
/// 4) 直连本机真实网卡 IP / 主机名 / 解析为本机的域名；
/// 5) 直连本机回环地址的默认桌面端口（RDP 3389、VNC 5900–5909），同时保留外部手动端口转发（如 <c>127.0.0.1:13389</c>）。
/// </para>
/// SSH / PowerShell / VMware 控制台不会触发桌面递归死循环，不拦截。
/// </summary>
public sealed class SelfConnectionGuard
{
    private static readonly TimeSpan DnsProbeTimeout = TimeSpan.FromMilliseconds(350);

    private readonly IConnectionRepository _connections;
    private readonly ITunnelStore? _tunnelStore;
    private readonly IP2pRouteFactory? _p2pRouteFactory;
    private readonly Func<IReadOnlySet<IPAddress>> _getLocalIps;
    private readonly Func<IReadOnlySet<string>> _getLocalHostNames;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveDnsAsync;

    public SelfConnectionGuard(
        IConnectionRepository connections,
        ITunnelStore? tunnelStore = null,
        IP2pRouteFactory? p2pRouteFactory = null,
        Func<IReadOnlySet<IPAddress>>? getLocalIps = null,
        Func<IReadOnlySet<string>>? getLocalHostNames = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveDnsAsync = null)
    {
        _connections = connections;
        _tunnelStore = tunnelStore;
        _p2pRouteFactory = p2pRouteFactory;
        _getLocalIps = getLocalIps ?? CollectLocalNicAddresses;
        _getLocalHostNames = getLocalHostNames ?? CollectLocalHostNames;
        _resolveDnsAsync = resolveDnsAsync ?? ResolveHostAddressesBoundedAsync;
    }

    /// <summary>
    /// 检测连接最终目标是否为当前本机。若应拦截，返回面向用户的中文说明；允许连接则返回 <see langword="null"/>。
    /// </summary>
    public async Task<string?> CheckAsync(
        ConnectionProfile profile,
        SessionKind kind = SessionKind.Default,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // 仅拦截图形桌面协议（RDP / VNC / Mac 高速画面）；SSH / PowerShell / VMware 虚拟机控制台不产生桌面递归循环。
        if (!IsGraphicalDesktopSession(profile, kind))
        {
            return null;
        }

        // 1) P2P 直连：目标设备即当前本机。
        if (profile.Network.P2pTargetDeviceId is { } p2pTargetId)
        {
            var myDeviceId = _p2pRouteFactory?.CurrentDeviceId ?? Guid.Empty;
            if (myDeviceId != Guid.Empty && p2pTargetId == myDeviceId)
            {
                return $"连接“{profile.Name}”的 P2P 目标设备是当前本机，继续连接会导致远程桌面循环嵌套，已自动取消本次连接。";
            }

            return null;
        }

        var localIps = _getLocalIps();
        var localNames = _getLocalHostNames();
        var targetHost = (profile.Host ?? string.Empty).Trim();

        // 2) 经 SSH 跳转主机 / 反向隧道连接。
        if (profile.Network.JumpConnectionId is { } jumpId)
        {
            var jump = await _connections.GetByIdAsync(jumpId, ct).ConfigureAwait(false);

            // 2a) 目标为跳转主机侧的回环地址（127.0.0.1 / localhost / ::1）：
            //     检查是否命中「跳转主机即本机」或「本机已安装到该中转服务器的反向隧道」。
            if (IsLoopbackLiteral(targetHost))
            {
                if (jump is not null && await IsSelfHostAsync(jump.Host, localIps, localNames, includeLoopback: true, ct).ConfigureAwait(false))
                {
                    return $"连接“{profile.Name}”以当前本机（{jump.Host}）作为跳转主机并连回本机回环地址，继续连接会导致远程桌面循环嵌套或锁定当前会话，已自动取消本次连接。";
                }

                var tunnelHit = await FindSelfReverseTunnelAsync(jumpId, jump, profile.Port, localIps, localNames, ct)
                    .ConfigureAwait(false);
                if (tunnelHit is not null)
                {
                    var jumpLabel = jump?.Name ?? "跳转主机";
                    return $"连接“{profile.Name}”经“{jumpLabel}”访问的反向隧道端口（{profile.Port}）最终指向当前本机（{tunnelHit.TargetHost}:{tunnelHit.TargetPort}），继续连接会导致远程桌面循环嵌套或锁定当前会话，已自动取消本次连接。";
                }

                return null;
            }

            // 2b) 目标为非回环地址：经跳转主机访问本机网卡 IP / 本机主机名 / 解析指向本机的域名。
            if (await IsSelfHostAsync(targetHost, localIps, localNames, includeLoopback: false, ct).ConfigureAwait(false))
            {
                var jumpLabel = jump?.Name ?? "跳转主机";
                return $"连接“{profile.Name}”经“{jumpLabel}”最终指向当前本机（{targetHost}），继续连接会导致远程桌面循环嵌套或锁定当前会话，已自动取消本次连接。";
            }

            return null;
        }

        // 3) 直接连接（无跳转主机、无 P2P）。
        if (IsLoopbackLiteral(targetHost))
        {
            // 直连回环地址的默认桌面端口（RDP 3389 / VNC 5900–5909）拦截；
            // 非默认端口（如用户手工 ssh -L 13389:remote-pc:3389）允许放行。
            if (IsDefaultLocalDesktopPort(profile.Protocol, profile.Port))
            {
                return $"连接“{profile.Name}”的目标地址（{targetHost}:{profile.Port}）指向当前本机的远程桌面端口，继续连接会导致循环嵌套或锁定当前会话，已自动取消本次连接。";
            }

            return null;
        }

        if (await IsSelfHostAsync(targetHost, localIps, localNames, includeLoopback: false, ct).ConfigureAwait(false))
        {
            return $"连接“{profile.Name}”的目标地址“{targetHost}”指向当前本机，无法对本机发起远程桌面连接，已自动取消本次连接。";
        }

        return null;
    }

    private async Task<TunnelForward?> FindSelfReverseTunnelAsync(
        Guid jumpId,
        ConnectionProfile? jump,
        int targetPort,
        IReadOnlySet<IPAddress> localIps,
        IReadOnlySet<string> localNames,
        CancellationToken ct)
    {
        if (_tunnelStore is null) return null;

        IReadOnlyList<TunnelDefinition> tunnels;
        try
        {
            tunnels = await _tunnelStore.GetAllAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        foreach (var tunnel in tunnels)
        {
            if (tunnel.InstalledAt is null || tunnel.Forwards.Count == 0) continue;

            var matchesRelay = tunnel.RelayConnectionId == jumpId;
            if (!matchesRelay && jump is not null)
            {
                var relay = await _connections.GetByIdAsync(tunnel.RelayConnectionId, ct).ConfigureAwait(false);
                if (relay is not null
                    && string.Equals(relay.Host?.Trim(), jump.Host?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && relay.Port == jump.Port)
                {
                    matchesRelay = true;
                }
            }

            if (!matchesRelay) continue;

            foreach (var forward in tunnel.Forwards)
            {
                if (forward.ListenPort != targetPort) continue;
                if (await IsSelfHostAsync(forward.TargetHost, localIps, localNames, includeLoopback: true, ct).ConfigureAwait(false))
                {
                    return forward;
                }
            }
        }

        return null;
    }

    private async Task<bool> IsSelfHostAsync(
        string? rawHost,
        IReadOnlySet<IPAddress> localIps,
        IReadOnlySet<string> localNames,
        bool includeLoopback,
        CancellationToken ct)
    {
        var host = UnwrapBrackets((rawHost ?? string.Empty).Trim());
        if (string.IsNullOrEmpty(host)) return false;

        if (IsLoopbackLiteral(host))
        {
            return includeLoopback;
        }

        if (IPAddress.TryParse(host, out var parsed))
        {
            var normalized = NormalizeIp(parsed);
            if (IPAddress.IsLoopback(normalized) || normalized.Equals(IPAddress.Any) || normalized.Equals(IPAddress.IPv6Any))
                return includeLoopback;
            return localIps.Contains(normalized);
        }

        if (localNames.Contains(host))
        {
            return true;
        }

        // 快速 DNS 校验：仅当解析出的全部地址都属于本机（网卡 IP 或回环）时判定为本机。
        try
        {
            var resolved = await _resolveDnsAsync(host, ct).ConfigureAwait(false);
            if (resolved.Length == 0) return false;

            foreach (var ip in resolved)
            {
                var normalized = NormalizeIp(ip);
                var isSelfIp = localIps.Contains(normalized)
                    || (includeLoopback && IPAddress.IsLoopback(normalized));
                if (!isSelfIp)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsGraphicalDesktopSession(ConnectionProfile profile, SessionKind kind)
    {
        if (profile.Vmware.Enabled) return false;
        if (kind is SessionKind.WinStream or SessionKind.WinStreamTunnel) return true;
        if (kind is not (SessionKind.Default or SessionKind.StandardVnc or SessionKind.MacStreamTunnel)) return false;
        return profile.Protocol is ProtocolType.Rdp or ProtocolType.Vnc;
    }

    internal static bool IsDefaultLocalDesktopPort(ProtocolType protocol, int port) => protocol switch
    {
        ProtocolType.Rdp => port == 3389,
        ProtocolType.Vnc => port is >= 5900 and <= 5909,
        _ => false,
    };

    internal static bool IsLoopbackLiteral(string? rawHost)
    {
        var host = UnwrapBrackets((rawHost ?? string.Empty).Trim());
        if (string.IsNullOrEmpty(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            var normalized = NormalizeIp(ip);
            return IPAddress.IsLoopback(normalized)
                || normalized.Equals(IPAddress.Any)
                || normalized.Equals(IPAddress.IPv6Any);
        }

        return false;
    }

    private static string UnwrapBrackets(string host)
        => host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

    private static IPAddress NormalizeIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0)
            return new IPAddress(ip.GetAddressBytes());
        return ip;
    }

    private static IReadOnlySet<IPAddress> CollectLocalNicAddresses()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                foreach (var uni in props.UnicastAddresses)
                {
                    var normalized = NormalizeIp(uni.Address);
                    if (!IPAddress.IsLoopback(normalized))
                    {
                        set.Add(normalized);
                    }
                }
            }
        }
        catch
        {
            // 网卡枚举失败时不阻塞连接。
        }

        return set;
    }

    private static IReadOnlySet<string> CollectLocalHostNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddName(Environment.MachineName);
        try { AddName(Dns.GetHostName()); } catch { }
        try
        {
            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            if (!string.IsNullOrWhiteSpace(domain))
            {
                AddName($"{Environment.MachineName}.{domain.Trim('.')}");
            }
        }
        catch { }

        return names;

        void AddName(string? value)
        {
            var trimmed = value?.Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(trimmed)) return;
            names.Add(trimmed);
            if (!trimmed.Contains('.', StringComparison.Ordinal))
            {
                names.Add($"{trimmed}.local");
            }
        }
    }

    private static async Task<IPAddress[]> ResolveHostAddressesBoundedAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DnsProbeTimeout);
        return await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
    }
}
