using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>独立的有界发送队列；采集线程不等待 UDP，也不在线程上自旋做发送限速。</summary>
internal sealed class WinStreamVideoSender(
    Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send,
    ILogger logger)
{
    private static readonly TimeSpan MaxDeltaQueueAge = TimeSpan.FromMilliseconds(180);
    private readonly record struct PendingFrame(uint Id, EncodedVideoFrame Frame, uint TimestampMs, bool CursorHidden, int BitrateKbps, bool IsHevc, long EnqueuedAt);

    // 4 槽有界队列：吸收关键帧突发与短暂网络抖动，不轻易触发队列满回退 IDR 造成顿挫，同时保持极低延迟上限。
    private readonly Channel<PendingFrame> _queue = Channel.CreateBounded<PendingFrame>(new BoundedChannelOptions(4)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    // 仅采集线程写入。发送线程通过 _sendFailed 提醒采集端中断预测链。
    private uint _nextFrameId = 1;
    private bool _waitingForKey = true;
    private int _sendFailed;
    private long _sent;
    private long _bytes;
    private long _elapsedTicks;
    private long _dropped;
    private long _lastLossRecoveryMs = -30_000;
    private int _dynamicFecGroupSize = 8;

    public bool NeedsKeyFrame => _waitingForKey || Volatile.Read(ref _sendFailed) != 0;

    /// <summary>记录一次丢包/关键帧恢复事件：随后 15 秒内对全部帧（含小 P 帧）开启全量 XOR FEC 保护。</summary>
    public void NotifyLossOrRecovery() => Volatile.Write(ref _lastLossRecoveryMs, Environment.TickCount64);

    /// <summary>根据主控端 500ms 网络遥测动态调节交错 XOR FEC 冗余组大小（0=零丢包省流、8=12.5%、4=25%、3=33%）。</summary>
    public void SetDynamicFecGroupSize(int groupSize)
        => Volatile.Write(ref _dynamicFecGroupSize, groupSize <= 0 ? 0 : Math.Clamp(groupSize, 2, 16));

    internal static bool ShouldAddXorParity(bool isKeyFrame, int payloadBytes, bool recentLossActive) =>
        isKeyFrame
        || recentLossActive
        || payloadBytes > WinStreamWireCodec.MaxVideoChunkPayload * 8;

    public void MarkDiscontinuity() => _waitingForKey = true;

    public bool TryEnqueue(EncodedVideoFrame frame, uint timestampMs, bool cursorHidden, int bitrateKbps, bool isHevc = false)
    {
        var id = _nextFrameId++;
        if (Interlocked.Exchange(ref _sendFailed, 0) != 0) _waitingForKey = true;

        if ((!_waitingForKey || frame.IsKeyFrame)
            && frame.AnnexBData.Length <= WinStreamWireCodec.MaxVideoChunks * WinStreamWireCodec.MaxVideoChunkPayload
            && _queue.Writer.TryWrite(new PendingFrame(id, frame, timestampMs, cursorHidden, bitrateKbps, isHevc, Stopwatch.GetTimestamp())))
        {
            _waitingForKey = false;
            return true;
        }

        // 队满/大帧不可发送后，不让后续帧引用接收端没有的参考帧。
        _waitingForKey = true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public (long Sent, long Bytes, long Dropped, double AverageMs) TakeStats()
    {
        var sent = Interlocked.Exchange(ref _sent, 0);
        var bytes = Interlocked.Exchange(ref _bytes, 0);
        var ticks = Interlocked.Exchange(ref _elapsedTicks, 0);
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        return (sent, bytes, dropped, sent == 0 ? 0 : 1000.0 * ticks / Stopwatch.Frequency / sent);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var waitForKey = true;
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!pending.Frame.IsKeyFrame && (waitForKey || Stopwatch.GetElapsedTime(pending.EnqueuedAt) > MaxDeltaQueueAge))
                {
                    waitForKey = true;
                    Interlocked.Exchange(ref _sendFailed, 1);
                    Interlocked.Increment(ref _dropped);
                    continue;
                }

                try
                {
                    var start = Stopwatch.GetTimestamp();
                    var recentLoss = Environment.TickCount64 - Volatile.Read(ref _lastLossRecoveryMs) < 15_000;
                    var dynGroup = Volatile.Read(ref _dynamicFecGroupSize);
                    var useFec = dynGroup > 0 && (dynGroup <= 4 || ShouldAddXorParity(pending.Frame.IsKeyFrame, pending.Frame.AnnexBData.Length, recentLoss));
                    var chunks = WinStreamWireCodec.FragmentVideoFrame(
                        pending.Id, pending.Frame.AnnexBData, pending.Frame.IsKeyFrame, pending.IsHevc,
                        pending.CursorHidden, pending.TimestampMs, addXorParity: useFec, fecGroupSize: Math.Max(3, dynGroup));
                    var bytesPerMs = Math.Max(3000.0, pending.BitrateKbps * 0.125 * 8.0);
                    var paceStart = Stopwatch.GetTimestamp();
                    var wireBytes = 0;
                    for (var i = 0; i < chunks.Count; i++)
                    {
                        // 按 16 片批次平滑节流：Windows 默认定时器粒度约 15ms，仅在明显超速（>=3ms）时让出时间片，
                        // 避免 Task.Delay(1ms) 实际睡 10~15ms 导致单帧发送耗时暴涨。
                        if (i > 0 && i % 16 == 0)
                        {
                            var due = wireBytes / bytesPerMs - Stopwatch.GetElapsedTime(paceStart).TotalMilliseconds;
                            if (due >= 3.0)
                                await Task.Delay(TimeSpan.FromMilliseconds(Math.Floor(due)), ct).ConfigureAwait(false);
                            else if (due >= 0.5)
                                Thread.Yield();
                        }
                        await send(chunks[i], ct).ConfigureAwait(false);
                        wireBytes += chunks[i].Length;
                    }
                    Interlocked.Add(ref _bytes, pending.Frame.AnnexBData.Length);
                    Interlocked.Add(ref _elapsedTicks, Stopwatch.GetTimestamp() - start);
                    Interlocked.Increment(ref _sent);
                    waitForKey = false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
                {
                    logger.LogDebug(ex, "WinStream 发送帧失败，等待下一关键帧");
                    waitForKey = true;
                    Interlocked.Exchange(ref _sendFailed, 1);
                    Interlocked.Increment(ref _dropped);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { _queue.Writer.TryComplete(); }
    }
}
