using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Diagnostics;

namespace RemoteFlow.Presentation.Services;

/// <summary>连接的在线探测状态。</summary>
public enum PresenceState
{
    /// <summary>尚未探测。</summary>
    Unknown,

    /// <summary>探测进行中。</summary>
    Probing,

    /// <summary>TCP 可达。</summary>
    Online,

    /// <summary>连接被拒 / 超时 / 不可达。</summary>
    Offline
}

/// <summary>
/// 轻量在线探测：对「主机：端口」做一次 TCP 连接尝试，能建立 = 在线。
/// <para>
/// 与 <see cref="ConnectionTestService"/> 的分工：那是用户主动发起的深度诊断
/// （DNS → Ping → TCP 三步，带报告）；这是列表批量探测的快路径——只做 TCP 单步，
/// 超时短（默认约 1.5s）、调用方控制并发与取消。纯逻辑、无 UI 依赖；
/// <see cref="TcpClient"/> 用完即 Dispose，无后台残留。
/// </para>
/// </summary>
public sealed class PresenceProbeService
{
    /// <summary>单次探测的默认超时。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>超时后再宽限这么久仍未返回就强制按离线处理。</summary>
    private static readonly TimeSpan HardTimeoutGrace = TimeSpan.FromSeconds(1);

    private readonly ILogger<PresenceProbeService>? _logger;
    private readonly Func<string, int, CancellationToken, Task>? _connect;

    public PresenceProbeService(ILogger<PresenceProbeService>? logger = null)
        : this(logger, null)
    {
    }

    /// <summary>测试用：替换实际的连接动作。</summary>
    internal PresenceProbeService(
        ILogger<PresenceProbeService>? logger, Func<string, int, CancellationToken, Task>? connect)
    {
        _logger = logger;
        _connect = connect;
    }

    /// <summary>
    /// 探测一次。<paramref name="ct"/> 是批量探测的总取消令牌：请求取消时抛出
    /// <see cref="OperationCanceledException"/>；自身超时返回 <see cref="PresenceState.Offline"/>。
    /// </summary>
    public async Task<PresenceState> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        Task? connecting = null;
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            connecting = _connect is null
                ? client.ConnectAsync(host, port, timeoutCts.Token).AsTask()
                : _connect(host, port, timeoutCts.Token);

            // 名字解析阶段未必响应取消令牌（系统解析器可能阻塞到它自己的超时），再加一层硬超时，
            // 否则这一项会长时间停在「探测中」并占着批量探测的并发名额。
            await connecting.WaitAsync(timeout + HardTimeoutGrace, ct);
            return PresenceState.Online;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 只是自己超时（总令牌未取消）→ 按离线处理。
            return PresenceState.Offline;
        }
        catch (Exception ex)
        {
            // 连接拒绝 / 主机不可达 / DNS 解析失败等都按离线；总取消从下面重新抛出。
            if (ct.IsCancellationRequested)
            {
                _logger?.LogDebug(ex, "探测被取消：{Host}:{Port}", host, port);
                throw;
            }

            return PresenceState.Offline;
        }
        finally
        {
            // 超时 / 取消后放弃的连接任务会在 TcpClient 释放时以 995 出错，必须有人接收，
            // 否则终结器会把它报成「未观察的后台任务异常」（v0.36.0 真实日志里出现过）。
            if (connecting is { IsCompletedSuccessfully: false })
            {
                connecting.ObserveFault();
            }
        }
    }
}
