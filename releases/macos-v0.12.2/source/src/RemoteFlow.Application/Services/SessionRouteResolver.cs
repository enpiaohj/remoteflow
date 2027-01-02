using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 按连接的网络设置决定走哪条路径。终端会话与文件传输共用。
/// <para>
/// 设置了跳转主机的连接<b>绝不退回直接连接</b>：任何一项条件不满足都抛异常说明原因——
/// 悄悄直连可能把凭据发给网络上同名的另一台机器。
/// </para>
/// </summary>
public sealed class SessionRouteResolver(
    IConnectionRepository connections,
    CredentialService credentials,
    ISessionRouteFactory? factory = null,
    IP2pRouteFactory? p2pFactory = null)
{
    /// <returns>直接连接返回 null。返回的路由由调用方接管释放。</returns>
    public async Task<ISessionRoute?> CreateAsync(
        ConnectionProfile profile, ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        CancellationToken cancellationToken, SessionKind kind = SessionKind.Default)
    {
        var hasClassicMacFallback = profile.Protocol == ProtocolType.Vnc
            && !profile.Vmware.Enabled
            && profile.Vnc.MacStream is { Enabled: true, IsDeployed: true }
            && !IsLoopbackHost(profile.Host);

        // 显式要求走局域网 / SSH 跳转高速隧道（Mac 轻代理或 Windows WinStream）：绕过 P2P 打洞，直接解析经典路由。
        if (kind is SessionKind.MacStreamTunnel or SessionKind.WinStreamTunnel)
        {
            return await CreateClassicJumpRouteAsync(profile, hostKeyPolicy, authPrompt, cancellationToken).ConfigureAwait(false);
        }

        if (profile.Network.P2pTargetDeviceId is { } p2pTargetId)
        {
            var isHybridMac = hasClassicMacFallback && kind != SessionKind.StandardVnc;
            var isHybridWin = kind == SessionKind.WinStream
                && profile.Protocol == ProtocolType.Rdp
                && !profile.Vmware.Enabled
                && !IsLoopbackHost(profile.Host)
                && profile.Network.JumpConnectionId is not null;
            var isStandardVncWithRealHost = kind == SessionKind.StandardVnc
                && profile.Protocol == ProtocolType.Vnc
                && !profile.Vmware.Enabled
                && !IsLoopbackHost(profile.Host);

            // 标准 VNC 显式回退且已配置真实 IP 与跳转主机（含继承自关联 Mac SSH 的跳转主机）：
            // 直接经跳转主机/内网直连 TCP 5900，不等待公网 P2P 打洞超时，保证标准 VNC 始终可靠可达。
            if (isStandardVncWithRealHost && profile.Network.JumpConnectionId is not null)
            {
                return await CreateClassicJumpRouteAsync(profile, hostKeyPolicy, authPrompt, cancellationToken).ConfigureAwait(false);
            }

            // 若未登录云账号 / 未解锁保险库（或无 P2P 工厂），但具备真实主机局域网/SSH 隧道能力：
            // 0ms 跳过 P2P 鉴权报错，直接切入局域网 / SSH 跳转通道（Mac 离线同样无缝可用）。
            if (isHybridMac || isStandardVncWithRealHost)
            {
                if (p2pFactory is null || (p2pFactory is IP2pService p2pSvc && !p2pSvc.GetDiagnostics().VaultReady))
                {
                    return await CreateClassicJumpRouteAsync(profile, hostKeyPolicy, authPrompt, cancellationToken).ConfigureAwait(false);
                }
            }

            if (p2pFactory is null)
                throw Unavailable("本平台版本暂不支持 P2P 点对点直连。");
            var service = kind == SessionKind.WinStream
                ? P2pServiceWhitelist.WinStream
                : profile.Protocol switch
                {
                    ProtocolType.Rdp => P2pServiceWhitelist.Rdp,
                    ProtocolType.Ssh => P2pServiceWhitelist.Ssh,
                    ProtocolType.Vnc when kind != SessionKind.StandardVnc && profile.Vnc.MacStream.Enabled => P2pServiceWhitelist.MacStream,
                    ProtocolType.Vnc => P2pServiceWhitelist.Vnc,
                    _ => throw Unavailable($"协议 {profile.Protocol} 暂不支持 P2P 直连。"),
                };
            var peerName = string.IsNullOrWhiteSpace(profile.Network.P2pTargetDeviceName)
                ? profile.Name
                : profile.Network.P2pTargetDeviceName;
            Func<CancellationToken, Task<ISessionRoute?>>? fallbackFactory = (isHybridMac || isHybridWin || isStandardVncWithRealHost)
                ? ct => CreateClassicJumpRouteAsync(profile, hostKeyPolicy, authPrompt, ct)
                : null;
            // 返回延迟打洞路由（0ms 同步返回），让会话标签页像 RDP 一样立即打开并展示统一的「正在连接」进度层；
            // 对混合托管 Mac / Windows 同时挂接 SSH 隧道自动回退工厂。
            return new LazyP2pSessionRoute(p2pFactory, p2pTargetId, peerName, service, fallbackFactory);
        }

        return await CreateClassicJumpRouteAsync(profile, hostKeyPolicy, authPrompt, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim();
        return h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || h.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ISessionRoute?> CreateClassicJumpRouteAsync(
        ConnectionProfile profile, ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        CancellationToken cancellationToken)
    {

        var resolvedJumpId = profile.Network.JumpConnectionId;
        // 若 Mac 高速画面 VNC 连接本身未配跳转主机，自动继承对应 Mac SSH 连接的跳转主机（优先显式关联，否则按同主机地址自动匹配，
        // 与 ConnectionsPageViewModel.FindSshProfileForMac 及 MacStreamService 部署行为完全一致），
        // 避免外网/热点回落 SSH 高速隧道时错误直连内网 IP 超时。
        if (resolvedJumpId is null
            && profile.Protocol == ProtocolType.Vnc
            && !profile.Vmware.Enabled
            && (profile.Vnc.MacStream.Enabled || profile.Network.P2pTargetDeviceId is not null)
            && !profile.Vnc.MacStream.IsSshExplicitlyUnlinked)
        {
            if (profile.Vnc.MacStream.LinkedSshProfileId is { } linkedSshId)
            {
                var linkedSsh = await connections.GetByIdAsync(linkedSshId, cancellationToken);
                if (linkedSsh?.Network.JumpConnectionId is { } inheritedJumpId)
                {
                    resolvedJumpId = inheritedJumpId;
                }
            }
            else if (!IsLoopbackHost(profile.Host))
            {
                var targetHost = profile.Host.Trim();
                var all = await connections.GetAllAsync(cancellationToken);
                var matchedSsh = all.FirstOrDefault(c =>
                    c.Protocol == ProtocolType.Ssh
                    && !c.Vmware.Enabled
                    && c.Network.JumpConnectionId is not null
                    && string.Equals(c.Host.Trim(), targetHost, StringComparison.OrdinalIgnoreCase));
                if (matchedSsh?.Network.JumpConnectionId is { } matchedJumpId)
                {
                    resolvedJumpId = matchedJumpId;
                }
            }
        }

        if (resolvedJumpId is not { } jumpId)
        {
            return null;
        }

        if (factory is null)
        {
            throw Unavailable("本平台版本暂不支持经跳转主机连接。");
        }

        if (profile.Vmware.Enabled)
        {
            throw Unavailable("虚拟机控制台暂不支持经跳转主机连接。");
        }

        if (profile.Protocol == ProtocolType.Rdp && profile.Rdp.UsesGateway)
        {
            throw Unavailable("不能同时使用 RD 网关和 SSH 跳转主机，请在连接编辑器中只保留一种。");
        }

        if (jumpId == profile.Id)
        {
            throw Unavailable("跳转主机不能是这条连接自身。");
        }

        var jump = await connections.GetByIdAsync(jumpId, cancellationToken)
            ?? throw Unavailable("作为跳转主机的连接已不存在，请在连接编辑器中重新选择。");

        if (jump.Protocol != ProtocolType.Ssh)
        {
            throw Unavailable($"跳转主机连接“{jump.Name}”不是 SSH 连接。");
        }

        if (jump.Network.JumpConnectionId is not null)
        {
            throw Unavailable($"只支持一级跳转：跳转主机连接“{jump.Name}”自身还设置了跳转主机。");
        }

        if (jump.CredentialId is not { } credentialId)
        {
            throw new ConnectionException(
                ConnectionErrorCode.CredentialMissing, $"请先为跳转主机连接“{jump.Name}”指定已保存的凭据。");
        }

        var credential = await credentials.ResolveAsync(credentialId, cancellationToken)
            ?? throw new ConnectionException(
                ConnectionErrorCode.CredentialMissing, $"跳转主机连接“{jump.Name}”引用的凭据已不存在。");

        if (credential.SecretMissing
            || (string.IsNullOrEmpty(credential.Password) && string.IsNullOrEmpty(credential.PrivateKey)))
        {
            credential.Dispose();
            throw new ConnectionException(
                ConnectionErrorCode.CredentialSecretMissing,
                $"跳转主机连接“{jump.Name}”的凭据没有保存密码或私钥。");
        }

        try
        {
            return factory.Create(jump, credential, hostKeyPolicy, authPrompt);
        }
        catch
        {
            // 只有成功创建的路由才接管凭据。
            credential.Dispose();
            throw;
        }
    }

    private static ConnectionException Unavailable(string message)
        => new(ConnectionErrorCode.ComponentUnavailable, message);
}
