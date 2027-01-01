using System.Net;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Acceleration;

/// <summary>敏感加速密钥的平台安全存储（Windows DPAPI / 后续 macOS Keychain）。</summary>
public interface IAccelerationSecretStore
{
    Task SaveAsync(Guid nodeId, AccelerationSecret secret, CancellationToken ct = default);
    Task<AccelerationSecret?> LoadAsync(Guid nodeId, CancellationToken ct = default);
    Task DeleteAsync(Guid nodeId, CancellationToken ct = default);
}

/// <summary>纯函数构造本地 Hysteria2 客户端配置。</summary>
public interface IAccelerationConfigBuilder
{
    string BuildClientConfig(
        AccelerationNode node,
        AccelerationSecret secret,
        AccelerationMode mode,
        int localMixedPort,
        string bypassRules,
        IReadOnlyList<IPAddress> pinnedServerAddresses);
}

/// <summary>本机加速引擎生命周期（独立进程 + 私有工作目录 + kill-on-close 作业）。</summary>
public interface IAccelerationEngine : IAsyncDisposable
{
    bool IsRunning { get; }
    string? LastErrorSummary { get; }
    void EnsureAvailable(AccelerationMode mode);
    Task StartAsync(
        string configJson,
        AccelerationMode mode,
        int localMixedPort,
        IReadOnlyList<IPAddress> pinnedServerAddresses,
        CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

/// <summary>接管与恢复系统代理及当前用户命令行代理。</summary>
public interface IAccelerationSystemProxy
{
    string? DescribeExistingProxy();
    bool IsProxySet { get; }
    bool IsEffective { get; }
    void Apply(int mixedPort, string bypassRules, bool syncCommandLineEnv = false);
    void Restore();
}

/// <summary>通过 SSH 控制面对远端 Linux 主机进行只读探测、Hysteria2 部署、BBR 调优与卸载。</summary>
public interface IAccelerationDeployer
{
    Task<RemoteBbrStatus> ProbeAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default);

    Task<AccelerationDeployResult> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        AccelerationDeployOptions options,
        CancellationToken ct = default);

    Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        bool removeBbrSysctl,
        CancellationToken ct = default);

    /// <summary>无损读取远程已部署的 Hysteria2 服务配置与证书并接入本机（不重置密钥、不重启远端服务）。</summary>
    Task<AccelerationDeployResult> AdoptExistingAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string? preferredUserName = null,
        CancellationToken ct = default);

    /// <summary>只读查询远程已部署服务的用户清单与证书指纹。</summary>
    Task<RemoteServerUsersSnapshot> ListUsersAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default);

    /// <summary>在远程服务端新增一名独立密钥用户并平滑重载服务（不影响其他既有用户）。</summary>
    Task<RemoteServerUsersSnapshot> AddUserAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string userName,
        CancellationToken ct = default);

    /// <summary>从远程服务端移除指定用户并平滑重载服务（至少保留一名用户）。</summary>
    Task<RemoteServerUsersSnapshot> RemoveUserAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string userName,
        CancellationToken ct = default);

    /// <summary>为远程已部署的旧服务启用仅本机回环（127.0.0.1）的在线状态监控接口，不重置任何用户密钥。</summary>
    Task<RemoteServerUsersSnapshot> EnableOnlineMonitoringAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default);

    /// <summary>
    /// 通过 root / 免密码 sudo SSH 权限将当前设备提升为服务端管理员（移动或插入到 <c>users[0]</c>），
    /// 原管理员保留为普通授权设备且所有既有用户密钥不变、不断线。
    /// </summary>
    Task<(AccelerationDeployResult DeployResult, RemoteServerUsersSnapshot Snapshot)> PromoteToAdminAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string? existingAccountName = null,
        CancellationToken ct = default);
}

/// <summary>独立的高性能加速通道应用服务（完全不依赖 SSH 动态端口转发）。</summary>
public interface IAccelerationService : IAsyncDisposable
{
    AccelerationState State { get; }
    AccelerationMode Mode { get; }
    AccelerationNode? ActiveNode { get; }
    int? LocalMixedPort { get; }
    string? LastError { get; }
    string? ProgressMessage { get; }
    Guid? LastErrorNodeId { get; }
    event EventHandler<AccelerationStateChangedEventArgs>? StateChanged;

    string? DescribeSystemProxyConflict();
    AccelerationStatusSnapshot GetSnapshot();
    AccelerationNode? FindNodeForSshProfile(Guid sshProfileId);
    Task<AccelerationProbeResult> TestConnectivityAsync(CancellationToken ct = default);

    Task<RemoteBbrStatus> ProbeRemoteAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    Task<AccelerationDeployResult> DeployRemoteAsync(
        ConnectionProfile sshProfile,
        AccelerationDeployOptions options,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    Task UninstallRemoteAsync(
        ConnectionProfile sshProfile,
        bool removeBbrSysctl = false,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    Task StartAsync(Guid nodeId, AccelerationMode? modeOverride = null, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task DeleteNodeAsync(Guid nodeId, CancellationToken ct = default);
    Task RefreshAsync(CancellationToken ct = default);

    /// <summary>通过 SSH 无损接入远程已部署的代理服务，不重置远端密钥、不影响其他已连设备。</summary>
    Task<AccelerationDeployResult> AdoptRemoteAsync(
        ConnectionProfile sshProfile,
        string? preferredUserName = null,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>通过标准 hysteria2:// 分享链接免 SSH 导入代理节点（密钥加密存入 DPAPI）。</summary>
    Task<AccelerationNode> ImportShareUriAsync(string shareUri, CancellationToken ct = default);

    /// <summary>为本机已有节点导出标准 hysteria2:// 分享链接。</summary>
    Task<string> ExportShareUriAsync(Guid nodeId, CancellationToken ct = default);

    /// <summary>校验指定本地节点的已存密钥是否与给定密文/密码匹配（仅返回布尔值，不向视图层暴露明文密钥）。</summary>
    Task<bool> MatchesLocalNodePasswordAsync(Guid nodeId, string candidatePassword, CancellationToken ct = default);

    /// <summary>查询远程已部署代理服务器的用户列表。</summary>
    Task<RemoteServerUsersSnapshot> ListRemoteUsersAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>在远程代理服务器上新增一名独立密钥用户。</summary>
    Task<RemoteServerUsersSnapshot> AddRemoteUserAsync(
        ConnectionProfile sshProfile,
        string userName,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>从远程代理服务器上移除指定用户。</summary>
    Task<RemoteServerUsersSnapshot> RemoveRemoteUserAsync(
        ConnectionProfile sshProfile,
        string userName,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>
    /// 普通设备移除自身授权并清理本地节点（幂等）：
    /// 若远程服务已被管理员卸载或当前设备已不在远程用户列表中，仍安全停止本地代理并删除本地节点。
    /// 返回值表示远程服务当时是否仍存在并执行了远程移除。
    /// </summary>
    Task<bool> RemoveSelfDeviceAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>为已部署的旧服务开启仅本机回环的在线用户监控（不重置用户密钥）。</summary>
    Task<RemoteServerUsersSnapshot> EnableRemoteOnlineMonitoringAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>
    /// 接管远程代理服务管理员权限（适用于改本机计算机名、换机或重装后通过 SSH 恢复管理权）：
    /// 将当前设备提升为 <c>users[0]</c> 并更新本地节点为管理员，不重置任何既有用户密钥。
    /// </summary>
    Task<RemoteServerUsersSnapshot> ClaimRemoteAdminAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>
    /// 编辑 SSH 连接的名称或主机地址后，同步更新本地关联代理节点的展示名与服务器地址。
    /// </summary>
    Task SyncNodeForEditedProfileAsync(
        ConnectionProfile editedProfile,
        string? previousName = null,
        CancellationToken ct = default);

    /// <summary>当任意管理员主机的远程在线用户快照更新时触发。</summary>
    event EventHandler? OnlineSummariesChanged;

    /// <summary>获取指定 SSH 主机的最新远程在线用户汇总（仅管理员主机有值）。</summary>
    RemoteProxyOnlineSummary? GetRemoteOnlineSummary(Guid sshProfileId);

    /// <summary>获取所有已缓存的管理员主机远程在线用户汇总。</summary>
    IReadOnlyList<RemoteProxyOnlineSummary> GetAllRemoteOnlineSummaries();

    /// <summary>后台并行探测所有已保存凭据的管理员主机在线用户状态（不弹出密码提示、不探测普通用户主机）。</summary>
    Task RefreshAdminOnlineSummariesAsync(
        IReadOnlyList<ConnectionProfile> sshProfiles,
        CancellationToken ct = default);

    /// <summary>
    /// 同步所有已部署 SSH 主机的远程代理状态：
    /// • 管理员主机：查询实时在线用户；若远程服务已卸载（退出码 20），自动清理本地失效节点。
    /// • 普通设备主机（仅当 includeNonAdminPresenceCheck = true 时）：只读检查 systemd 服务是否仍在安装，
    ///   若管理员已卸载则自动清理本地失效节点（绝不读取或暴露其他用户在线状态）。
    /// </summary>
    Task RefreshRemoteStatesAsync(
        IReadOnlyList<ConnectionProfile> sshProfiles,
        bool includeNonAdminPresenceCheck = false,
        CancellationToken ct = default);
}
