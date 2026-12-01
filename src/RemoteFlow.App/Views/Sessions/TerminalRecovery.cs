namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 保留最近一段终端输出，终端页面因组件进程崩溃而重建后用它回填画面。
/// 只在内存里保存，不落盘、不写日志。
/// </summary>
internal sealed class TerminalReplayBuffer(int capacityBytes = TerminalReplayBuffer.DefaultCapacityBytes)
{
    internal const int DefaultCapacityBytes = 256 * 1024;

    private readonly LinkedList<byte[]> _chunks = new();
    private readonly Lock _lock = new();
    private int _size;
    private bool _trimmed;

    public void Append(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            _chunks.AddLast(data);
            _size += data.Length;
            while (_size > capacityBytes && _chunks.Count > 1)
            {
                _size -= _chunks.First!.Value.Length;
                _chunks.RemoveFirst();
                _trimmed = true;
            }
        }
    }

    /// <summary>
    /// 取回填内容。前面丢弃过数据时从第一个换行之后开始，避免开头是半个转义序列或半个字符。
    /// </summary>
    public byte[] Snapshot()
    {
        lock (_lock)
        {
            var all = new byte[_size];
            var offset = 0;
            foreach (var chunk in _chunks)
            {
                chunk.CopyTo(all, offset);
                offset += chunk.Length;
            }

            var start = Math.Max(all.Length - capacityBytes, 0);
            if (_trimmed || start > 0)
            {
                var newline = Array.IndexOf(all, (byte)'\n', start);
                start = newline < 0 ? start : newline + 1;
            }

            return start == 0 ? all : all[start..];
        }
    }
}

/// <summary>
/// 限制终端组件的自动恢复次数：短时间内反复崩溃说明重启解决不了问题，应停下来告诉用户。
/// </summary>
internal sealed class RecoveryThrottle(Func<long>? milliseconds = null)
{
    internal const int MaxAttempts = 3;
    internal const int WindowMs = 60_000;

    private readonly Func<long> _now = milliseconds ?? (() => Environment.TickCount64);
    private readonly Queue<long> _attempts = new();

    public bool TryAcquire()
    {
        var now = _now();
        while (_attempts.Count > 0 && now - _attempts.Peek() > WindowMs)
        {
            _attempts.Dequeue();
        }

        if (_attempts.Count >= MaxAttempts)
        {
            return false;
        }

        _attempts.Enqueue(now);
        return true;
    }
}
