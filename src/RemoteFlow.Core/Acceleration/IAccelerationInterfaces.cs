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
}
