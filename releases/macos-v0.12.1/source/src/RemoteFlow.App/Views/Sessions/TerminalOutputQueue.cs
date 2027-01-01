using System.IO;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 发往终端页面的输出缓冲与限流。
/// <para>
/// 远端刷屏（例如 cat 一个大日志）比页面渲染快得多。一次性把积压全部塞给页面会拖慢界面，
/// 而 xterm.js 自身的待写缓冲超过约 50 MB 时会直接丢弃数据。因此按批发送，并等页面确认渲染完成：
/// 在途数据达到上限时暂缓，积压留在宿主侧，<b>不丢弃任何字节</b>。
/// </para>
/// </summary>
internal sealed class TerminalOutputQueue(Func<long>? milliseconds = null)
{
    internal const int MaxBatchBytes = 256 * 1024;
    internal const int MaxInFlightBytes = 1024 * 1024;

    /// <summary>这么久收不到任何确认（页面脚本出错等）就清零在途计数，避免终端永远停住。</summary>
    internal const int AcknowledgeTimeoutMs = 5000;

    private readonly Func<long> _now = milliseconds ?? (() => Environment.TickCount64);
    private readonly Queue<byte[]> _chunks = new();
    private readonly Lock _lock = new();
    private int _headOffset;
    private int _inFlight;
    private long _lastProgress;
    private bool _awake;

    /// <summary>
    /// 入队远端数据。由协议线程调用。返回 true 表示消费方此前在休眠，调用方需要唤醒它（启动刷新定时器）。
    /// </summary>
    public bool Enqueue(byte[] data)
    {
        if (data.Length == 0)
        {
            return false;
        }

        lock (_lock)
        {
            _chunks.Enqueue(data);
            var wake = !_awake;
            _awake = true;
            return wake;
        }
    }

    /// <summary>
    /// 没有积压时让消费方休眠并返回 true；还有数据（例如等页面确认）时返回 false。
    /// 与 <see cref="Enqueue"/> 在同一把锁下判断，不会出现「数据刚入队、消费方恰好睡下」。
    /// </summary>
    public bool TrySleep()
    {
        lock (_lock)
        {
            if (_chunks.Count > 0)
            {
                return false;
            }

            _awake = false;
            return true;
        }
    }

    /// <summary>取下一批要发给页面的数据；没有数据或在途数据已达上限时返回 null。</summary>
    public byte[]? TakeBatch()
    {
        lock (_lock)
        {
            if (_chunks.Count == 0)
            {
                return null;
            }

            if (_inFlight >= MaxInFlightBytes)
            {
                if (_now() - _lastProgress < AcknowledgeTimeoutMs)
                {
                    return null;
                }

                _inFlight = 0;
            }

            // 按字节切分是安全的：页面按字节流解码，被切开的多字节字符会在下一批接上。
            using var batch = new MemoryStream();
            while (_chunks.Count > 0 && batch.Length < MaxBatchBytes)
            {
                var head = _chunks.Peek();
                var count = Math.Min(head.Length - _headOffset, MaxBatchBytes - (int)batch.Length);
                batch.Write(head, _headOffset, count);
                _headOffset += count;

                if (_headOffset == head.Length)
                {
                    _chunks.Dequeue();
                    _headOffset = 0;
                }
            }

            if (_inFlight == 0)
            {
                _lastProgress = _now();
            }

            _inFlight += (int)batch.Length;
            return batch.ToArray();
        }
    }

    /// <summary>丢弃积压与在途计数（终端页面重建时用）。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _chunks.Clear();
            _headOffset = 0;
            _inFlight = 0;
            _awake = false;
        }
    }

    /// <summary>页面已渲染完指定字节数。</summary>
    public void Acknowledge(int bytes)
    {
        lock (_lock)
        {
            _inFlight = Math.Max(0, _inFlight - Math.Max(bytes, 0));
            _lastProgress = _now();
        }
    }
}
