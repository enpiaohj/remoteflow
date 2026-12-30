using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// 注册 <see cref="SessionKind.WinStream"/> 会话种类：
/// 面向已绑定 P2P 目标的 Windows 托管设备提供 60 FPS 硬编硬解与游戏鼠标模式（并支持失败自动回落 SSH 隧道）。
/// </summary>
public sealed class WinStreamSessionProvider(
    ILoggerFactory loggerFactory,
    IP2pVaultContextProvider? vaultProvider = null) : ISessionKindProvider
{
    public SessionKind Kind => SessionKind.WinStream;

    public bool CanOpen(ConnectionProfile profile) =>
        profile.Network.P2pTargetDeviceId is not null
        && profile.Protocol == ProtocolType.Rdp
        && !profile.Vmware.Enabled;

    public bool IsAvailable(out string? unavailableReason)
    {
        unavailableReason = null;
        return true;
    }

    public IRemoteSession CreateSession(SessionRequest request)
        => new WinStreamSession(request, loggerFactory, vaultProvider);
}

/// <summary>
/// 注册 <see cref="SessionKind.WinStreamTunnel"/> 会话种类：
/// 经局域网直连或单一 SSH 跳转主机转发至目标 Windows 的 <c>TCP 15910</c>（云端保险库 E2EE 双向认证），
/// 无需为每台内网机器单独暴露公网端口，即可享受 60 FPS HEVC + 无损补丁 + 游戏鼠标。
/// </summary>
public sealed class WinStreamTunnelSessionProvider(
    ILoggerFactory loggerFactory,
    IP2pVaultContextProvider? vaultProvider = null) : ISessionKindProvider
{
    public SessionKind Kind => SessionKind.WinStreamTunnel;

    public bool CanOpen(ConnectionProfile profile) =>
        profile.Protocol == ProtocolType.Rdp
        && !profile.Vmware.Enabled
        && !IsLoopbackHost(profile.Host);

    public bool IsAvailable(out string? unavailableReason)
    {
        unavailableReason = null;
        return true;
    }

    public IRemoteSession CreateSession(SessionRequest request)
        => new WinStreamSession(request, loggerFactory, vaultProvider);

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim();
        return h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || h.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }
}
