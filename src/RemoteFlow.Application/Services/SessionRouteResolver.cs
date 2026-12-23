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
        CancellationToken cancellationToken)
    {
        if (profile.Network.P2pTargetDeviceId is { } p2pTargetId)
        {
            if (p2pFactory is null)
                throw Unavailable("本平台版本暂不支持 P2P 点对点直连。");
            var service = profile.Protocol switch
            {
                ProtocolType.Rdp => P2pServiceWhitelist.Rdp,
                ProtocolType.Ssh => P2pServiceWhitelist.Ssh,
                ProtocolType.Vnc when profile.Vnc.MacStream is { Enabled: true, IsDeployed: true } => P2pServiceWhitelist.MacStream,
                ProtocolType.Vnc => P2pServiceWhitelist.Vnc,
                _ => throw Unavailable($"协议 {profile.Protocol} 暂不支持 P2P 直连。"),
            };
            var peerName = string.IsNullOrWhiteSpace(profile.Network.P2pTargetDeviceName)
                ? profile.Name
                : profile.Network.P2pTargetDeviceName;
            return await p2pFactory.CreateP2pRouteAsync(p2pTargetId, peerName, service, cancellationToken);
        }

        if (profile.Network.JumpConnectionId is not { } jumpId)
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
