using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Core.MacStream;

/// <summary>Mac 高速画面会话向 Presentation / UI 暴露的协议无关控制与状态接口。</summary>
public interface IMacStreamSessionControl
{
    MacStreamQuality CurrentQuality { get; }
    string TransportMode { get; }
    string ActiveCodec { get; }
    string AgentVersion { get; }
    string AgentBuild { get; }
    bool ScreenRecordingGranted { get; }
    bool AccessibilityGranted { get; }
    long UdpFecRecovered { get; }
    long UdpLostFrames { get; }

    Task SetQualityAsync(MacStreamQuality quality);
    Task RestartRemoteAgentAsync();
}

/// <summary>Mac 轻代理认证令牌的平台安全存储（Windows DPAPI）。</summary>
public interface IMacStreamSecretStore
{
    Task SaveAsync(Guid connectionId, MacStreamSecret secret, CancellationToken ct = default);
    Task<MacStreamSecret?> LoadAsync(Guid connectionId, CancellationToken ct = default);
    Task DeleteAsync(Guid connectionId, CancellationToken ct = default);
}

/// <summary>通过 SSH 控制面在远程 Mac 上检测、部署、更新与卸载纯 Swift H.264 轻代理。</summary>
public interface IMacStreamDeployer
{
    Task<MacStreamProbeStatus> ProbeAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default);

    Task<MacStreamDeployResult> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        int listenPort,
        ISessionRoute? route = null,
        CancellationToken ct = default);

    /// <summary>无损接入远端 Mac 上已安装的轻代理（读取已有端口、证书与令牌，不重编译、不轮换密钥、不影响其他设备）。</summary>
    Task<MacStreamDeployResult> AdoptAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default);

    Task<MacStreamProbeStatus> RestartAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default);

    Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default);
}

/// <summary>Mac 高速画面（H.264 轻代理）应用服务：协调 SSH 部署（支持经跳转主机）与 DPAPI 凭据保存。</summary>
public interface IMacStreamService
{
    Task<MacStreamProbeStatus> ProbeRemoteAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    Task<MacStreamDeployResult> DeployForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        int listenPort = 15900,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default);

    /// <summary>通过 SSH 无损接入远端 Mac 上已安装的轻代理，绑定到本地 VNC 连接并保存安全令牌。</summary>
    Task<MacStreamDeployResult> AdoptForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default);

    Task<MacStreamProbeStatus> RestartForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default);

    Task UninstallForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default);

    /// <summary>检查本机安全存储（DPAPI）是否已保存该 VNC 连接的 Mac 轻代理认证令牌。</summary>
    Task<bool> HasLocalSecretAsync(Guid connectionId, CancellationToken ct = default);

    /// <summary>在本机安全存储内部复制令牌（用于同主机第二条 VNC 连接免密复用，明文不离开应用层）。</summary>
    Task<bool> TryCopyLocalSecretAsync(Guid sourceConnectionId, Guid targetConnectionId, CancellationToken ct = default);
}
