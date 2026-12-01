using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Presentation.Services;

/// <summary>
/// SSH / VNC 会话意外中断后是否、以及何时自动重新连接。
/// <para>
/// 只在「<b>已经连上之后</b>链路中断」时开始；远端正常注销（状态为已断开）和用户主动关闭都不算。
/// 重试期间只有网络类失败会继续下一次——认证、主机密钥、凭据一类的失败立即停止，避免反复尝试把账户锁定。
/// 重新连接只重建会话，不重发任何输入。RDP 由系统控件自行重连，不在此处理。
/// </para>
/// </summary>
public static class AutoReconnectPolicy
{
    private static readonly int[] DelaySeconds = [2, 5, 10, 20, 30];

    public static int MaxAttempts => DelaySeconds.Length;

    /// <summary>连接稳定这么久之后再次中断，重新从第 1 次算起；更短就沿用原计数，避免「连上即掉」无限循环。</summary>
    public static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 返回下一次自动重连的序号（从 1 开始）；0 表示不自动重连。
    /// </summary>
    /// <param name="previousAttempt">本标签是第几次自动重连建出来的；手动打开的为 0。</param>
    /// <param name="connectedFor">失败前已连接的时长；从未连上为 null。</param>
    public static int NextAttempt(
        ProtocolType protocol, SessionKind kind, ConnectionState newState, ConnectionErrorCode error,
        int previousAttempt, TimeSpan? connectedFor)
    {
        if (newState != ConnectionState.Failed
            || kind != SessionKind.Default
            || protocol is not (ProtocolType.Ssh or ProtocolType.Vnc))
        {
            return 0;
        }

        if (connectedFor is { } duration)
        {
            if (error != ConnectionErrorCode.RemoteClosed)
            {
                return 0;
            }

            return Within(duration >= StableConnection ? 1 : previousAttempt + 1);
        }

        // 从未连上：只有重试序列中的网络类失败才继续。
        return previousAttempt > 0 && IsTransient(error) ? Within(previousAttempt + 1) : 0;
    }

    public static TimeSpan DelayFor(int attempt)
        => TimeSpan.FromSeconds(DelaySeconds[Math.Clamp(attempt, 1, MaxAttempts) - 1]);

    private static int Within(int attempt) => attempt <= MaxAttempts ? attempt : 0;

    private static bool IsTransient(ConnectionErrorCode error) => error
        is ConnectionErrorCode.RemoteClosed
        or ConnectionErrorCode.NetworkUnreachable
        or ConnectionErrorCode.Timeout
        or ConnectionErrorCode.HostNotFound;
}
