using System.Diagnostics;
using MarcusW.VncClient.Protocol.EncodingTypes;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Protocol.Vnc;

public sealed partial class VncSession
{
    private static readonly TimeSpan PerformanceSampleInterval = TimeSpan.FromSeconds(5);

    private LowLatencyVncImplementation? _tcpImplementation;
    private long _frameConnectStarted;
    private long? _lastFrameSampleAt;
    private VncFrameStatistics _lastFrameSample;
    private long? _lastReceivedBytes;
    private long _lastEarlyRequests;

    /// <summary>由可见的会话视图采样，记录更新到达、解码和位图提交情况。</summary>
    public void ReportDisplayStatistics()
    {
        var connection = _connection;
        if (connection is null || !_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_lastFrameSampleAt is not { } last)
        {
            var first = RenderTarget.GetStatistics();
            if (first.CopiedFrames > 0)
            {
                _lastFrameSample = first;
                _lastFrameSampleAt = now;
                _lastReceivedBytes = _tcpImplementation?.ReceivedBytes;
                _lastEarlyRequests = _tcpImplementation?.EarlyRequests ?? 0;
                _logger.LogInformation("VNC 会话 {SessionId} 首帧提交 {Milliseconds:F1} ms，路径 {Route}，画面编码 {Encodings}，提前请求下一帧={EarlyUpdates}，首帧前已提前请求 {EarlyRequests} 次",
                    SessionId, Stopwatch.GetElapsedTime(_frameConnectStarted, now).TotalMilliseconds,
                    _request.Route is null ? "直连" : "SSH 跳转", FrameEncodings(),
                    _tcpImplementation?.EarlyUpdatesEnabled == true, _lastEarlyRequests);
            }

            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(last, now);
        if (elapsed < PerformanceSampleInterval)
        {
            return;
        }

        var statistics = RenderTarget.GetStatistics();
        var receivedBytes = _tcpImplementation?.ReceivedBytes;
        var earlyRequests = _tcpImplementation?.EarlyRequests ?? 0;
        var received = statistics.ReceivedFrames - _lastFrameSample.ReceivedFrames;
        var copied = statistics.CopiedFrames - _lastFrameSample.CopiedFrames;
        if (received > 0 || copied > 0)
        {
            _logger.LogInformation(
                "VNC 会话 {SessionId} 画面采样 {Encodings}，收帧 {ReceivedFps:F1}/s，提交 {CopiedFps:F1}/s，流入 {ReceivedBytes} 字节/采样，接收与解码合计 {ReceiveMs:F1} ms/帧，发布 {PublishMs:F2} ms/帧，位图复制 {CopyMs:F2} ms/帧，发布 {BytesPublished} 字节，复制 {BytesCopied} 字节，同次数整帧复制需 {FullBytes} 字节，提前请求 {EarlyRequests} 次",
                SessionId, FrameEncodings(), received / elapsed.TotalSeconds, copied / elapsed.TotalSeconds,
                receivedBytes - _lastReceivedBytes,
                Stopwatch.GetElapsedTime(0, statistics.ReceiveAndDecodeTicks - _lastFrameSample.ReceiveAndDecodeTicks).TotalMilliseconds
                    / Math.Max(1, received),
                Stopwatch.GetElapsedTime(0, statistics.PublishTicks - _lastFrameSample.PublishTicks).TotalMilliseconds
                    / Math.Max(1, received),
                Stopwatch.GetElapsedTime(0, statistics.CopyTicks - _lastFrameSample.CopyTicks).TotalMilliseconds
                    / Math.Max(1, copied),
                statistics.PublishedBytes - _lastFrameSample.PublishedBytes,
                statistics.CopiedBytes - _lastFrameSample.CopiedBytes,
                statistics.FullCopyEquivalentBytes - _lastFrameSample.FullCopyEquivalentBytes,
                earlyRequests - _lastEarlyRequests);
        }

        _lastFrameSample = statistics;
        _lastReceivedBytes = receivedBytes;
        _lastEarlyRequests = earlyRequests;
        _lastFrameSampleAt = now;

        string FrameEncodings() => string.Join("、", connection.UsedEncodingTypes.OfType<IFrameEncodingType>().Select(e => e.Name));
    }
}
