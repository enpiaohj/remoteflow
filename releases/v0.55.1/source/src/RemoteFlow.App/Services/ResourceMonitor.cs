using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;

namespace RemoteFlow.App.Services;

/// <summary>
/// 定时把进程资源占用写进日志：每 10 分钟一次，另在会话关闭几秒后补一次。
/// <para>
/// 只读、不改变任何行为。长时间运行后内存偏高时，用它区分是哪类会话占用、关闭后是否归还、
/// 托管堆还是原生内存在增长。单次采样约在 1 ms 量级。
/// </para>
/// </summary>
internal sealed partial class ResourceMonitor : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>会话关闭后等这么久再采样：让释放、回收先走完。连续关闭只采一次。</summary>
    private static readonly TimeSpan AfterCloseDelay = TimeSpan.FromSeconds(5);

    private readonly SessionManager _sessions;
    private readonly ILogger _logger;
    private readonly Timer _periodic;
    private readonly Timer _afterClose;
    private int _disposed;

    public ResourceMonitor(SessionManager sessions, ILogger logger)
    {
        _sessions = sessions;
        _logger = logger;
        // 首次在启动 1 分钟后，作为本次运行的基线。
        _periodic = new Timer(_ => Sample("定时"), null, TimeSpan.FromMinutes(1), Interval);
        _afterClose = new Timer(_ => Sample("会话关闭后"), null, Timeout.Infinite, Timeout.Infinite);
        _sessions.SessionClosed += OnSessionClosed;
    }

    private void OnSessionClosed(object? sender, Guid sessionId)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            // 重新计时：一批连续关闭只在最后一个之后采样一次。
            _afterClose.Change(AfterCloseDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Sample(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            var largeObjectHeap = gc.GenerationInfo.Length > 3 ? gc.GenerationInfo[3].SizeAfterBytes : 0;
            var sessions = _sessions.ActiveSessions
                .GroupBy(s => s.Protocol)
                .OrderBy(g => g.Key)
                .Select(g => $"{g.Key} {g.Count()}")
                .ToList();

            _logger.LogInformation(
                "资源占用（{Reason}）：私有内存 {Private} MB，工作集 {WorkingSet} MB，托管堆 {Heap} MB"
                + "（大对象堆 {Loh} MB，碎片 {Fragmented} MB），完整回收 {Gen2} 次，线程 {Threads}，句柄 {Handles}，"
                + "GDI {Gdi}，USER {User}；会话 {Sessions}",
                reason,
                ToMb(process.PrivateMemorySize64),
                ToMb(process.WorkingSet64),
                ToMb(gc.HeapSizeBytes),
                ToMb(largeObjectHeap),
                ToMb(gc.FragmentedBytes),
                GC.CollectionCount(2),
                process.Threads.Count,
                process.HandleCount,
                GetGuiResources(process.Handle, 0),
                GetGuiResources(process.Handle, 1),
                sessions.Count == 0 ? "无" : string.Join("，", sessions));
        }
        catch (Exception ex)
        {
            // 诊断本身失败不能影响程序；只记一条调试日志。
            _logger.LogDebug(ex, "资源占用采样失败");
        }
    }

    private static long ToMb(long bytes) => bytes / (1024 * 1024);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _sessions.SessionClosed -= OnSessionClosed;
        _periodic.Dispose();
        _afterClose.Dispose();
    }

    // flags：0 = GDI 对象，1 = USER 对象。
    [LibraryImport("user32.dll")]
    private static partial uint GetGuiResources(IntPtr process, uint flags);
}
