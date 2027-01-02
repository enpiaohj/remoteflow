using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Core.Tunnels;

/// <summary>隧道定义的存储。内容不含秘密。</summary>
public interface ITunnelStore
{
    Task<IReadOnlyList<TunnelDefinition>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>按 Id 新增或覆盖。</summary>
    Task SaveAsync(TunnelDefinition tunnel, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed record RemoteCommandResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>在远程计算机上执行命令的一条 SSH 连接。</summary>
public interface IRemoteShell : IAsyncDisposable
{
    /// <summary>
    /// 本次连接校验通过的服务器主机密钥，格式为 known_hosts 中的“类型 Base64”两段。
    /// </summary>
    string HostKey { get; }

    /// <summary>
    /// 执行一条命令并等待结束。<paramref name="standardInput"/> 写入标准输入后关闭。
    /// 密码等秘密只能经标准输入传递，不得拼进 <paramref name="command"/>。
    /// </summary>
    Task<RemoteCommandResult> RunAsync(string command, string? standardInput, CancellationToken cancellationToken);
}

public interface IRemoteShellFactory
{
    /// <param name="credential">由调用方释放。</param>
    Task<IRemoteShell> ConnectAsync(
        ConnectionProfile profile, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        CancellationToken cancellationToken);

    /// <summary>可选经 SSH 跳转主机建立远程执行连接（未实现路由的平台默认退回直连）。</summary>
    Task<IRemoteShell> ConnectAsync(
        ConnectionProfile profile, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt,
        ISessionRoute? route, CancellationToken cancellationToken)
        => ConnectAsync(profile, credential, hostKeyPolicy, authPrompt, cancellationToken);
}

/// <summary>安装本机隧道服务需要的全部信息。秘密只有磁盘上的私钥文件，不在对象里。</summary>
public sealed record LocalTunnelSpec(
    string ShortId,
    string DisplayName,
    string RelayHost,
    int RelayPort,
    string RelayUser,
    string RelayHostKey,
    IReadOnlyList<TunnelForward> Forwards);

/// <summary>暂存目录里新生成的一对密钥。释放时删除暂存文件。</summary>
public interface ITunnelKey : IDisposable
{
    /// <summary>OpenSSH 公钥的“类型 Base64”两段。</summary>
    string PublicKey { get; }

    string PrivateKeyPath { get; }
}

public enum LocalTunnelOutcome
{
    Done,

    /// <summary>用户在管理员确认框中取消。</summary>
    Declined,

    Failed
}

public sealed record LocalTunnelResult(LocalTunnelOutcome Outcome, string Message = "")
{
    public static LocalTunnelResult Done { get; } = new(LocalTunnelOutcome.Done);
}

public enum LocalTunnelState
{
    NotInstalled,
    Running,

    /// <summary>已安装、当前没有在运行（刚断开，等待下一次自动启动）。</summary>
    Waiting,

    /// <summary>已安装但被停止。</summary>
    Stopped,

    /// <summary>早期开发版用计划任务安装的，需要重新安装为系统服务。</summary>
    LegacyTask,

    Unknown
}

/// <param name="RecentLog">服务日志的最后几行；没有时为空。</param>
public sealed record LocalTunnelStatus(LocalTunnelState State, string RecentLog = "");

/// <summary>在本机安装、控制和查询隧道服务。安装、卸载、启停需要管理员确认。</summary>
public interface ILocalTunnelHost
{
    /// <summary>本机是否具备条件；不具备时返回说明原因，具备返回 null。</summary>
    string? CheckAvailability();

    Task<ITunnelKey> CreateKeyAsync(CancellationToken cancellationToken);

    Task<LocalTunnelResult> InstallAsync(LocalTunnelSpec spec, ITunnelKey key, CancellationToken cancellationToken);

    Task<LocalTunnelResult> UninstallAsync(string shortId, CancellationToken cancellationToken);

    Task<LocalTunnelResult> SetRunningAsync(string shortId, bool running, CancellationToken cancellationToken);

    Task<LocalTunnelStatus> GetStatusAsync(string shortId, CancellationToken cancellationToken);
}
