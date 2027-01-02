using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Protocol.Rdp.Mac;

/// <summary>
/// RDP 帧缓冲：C 侧（FreeRDP 线程）经回调把 BGRX32 帧写入这里，UI 线程按显示帧率取走。
/// 与 <c>VncRenderTarget</c> 同职责，实现 <see cref="IFrameSource"/>。
/// </summary>
internal sealed class RdpFrameBuffer : IFrameSource, IDisposable
{
    private readonly Lock _sync = new();
    private byte[] _buffer = [];
    private int _width;
    private int _height;
    private bool _dirty;
    private bool _disposed;

    public FrameSize FrameSize
    {
        get
        {
            lock (_sync)
            {
                return new FrameSize(_width, _height);
            }
        }
    }

    public event EventHandler<FrameSize>? FrameSizeChanged;

    /// <summary>
    /// C 回调：<paramref name="src"/> 是整块 primary_buffer（stride 可能 &gt; width*4），
    /// <c>(dirtyX,dirtyY,dirtyW,dirtyH)</c> 是本帧的变化矩形——只回写这一块，不全拷。
    /// 在 FreeRDP 线程上调用。
    /// </summary>
    private const int MaxDimension = 16384;

    public void Ingest(nint src, int width, int height, int stride,
        int dirtyX, int dirtyY, int dirtyW, int dirtyH)
    {
        if (src == nint.Zero || width <= 0 || height <= 0
            || width > MaxDimension || height > MaxDimension
            || stride < (long)width * 4)
        {
            return;
        }

        var sizeChanged = false;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (width != _width || height != _height)
            {
                _width = width;
                _height = height;
                _buffer = new byte[(long)width * height * 4];
                sizeChanged = true;
                // 新缓冲全是 0，脏区必须覆盖整幅，否则边缘留黑。
                dirtyX = 0;
                dirtyY = 0;
                dirtyW = width;
                dirtyH = height;
            }

            // 用 long 夹到画面范围，防止极端脏区坐标相加溢出。
            long x0 = Math.Max(0, (long)dirtyX);
            long y0 = Math.Max(0, (long)dirtyY);
            long x1 = Math.Min(width, (long)dirtyX + dirtyW);
            long y1 = Math.Min(height, (long)dirtyY + dirtyH);
            if (x1 <= x0 || y1 <= y0)
            {
                return;
            }

            var rowBytes = (long)width * 4;
            var colOffset = x0 * 4;
            var copyBytes = (x1 - x0) * 4;
            var rows = y1 - y0;
            unsafe
            {
                var s = (byte*)src;
                fixed (byte* d = _buffer)
                {
                    if (x0 == 0 && (x1 - x0) == width && stride == rowBytes)
                    {
                        var totalBytes = rows * rowBytes;
                        var offset = y0 * rowBytes;
                        Buffer.MemoryCopy(s + offset, d + offset, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (var y = y0; y < y1; y++)
                        {
                            Buffer.MemoryCopy(
                                s + y * stride + colOffset,
                                d + y * rowBytes + colOffset,
                                copyBytes, copyBytes);
                        }
                    }
                }
            }

            _dirty = true;
        }

        if (sizeChanged)
        {
            FrameSizeChanged?.Invoke(this, new FrameSize(width, height));
        }
    }

    public bool TryCopyLatestFrame(
        nint destination, long destinationCapacityBytes, int destinationStride,
        int expectedWidth, int expectedHeight)
    {
        lock (_sync)
        {
            if (_disposed || !_dirty || _buffer.Length == 0
                || expectedWidth != _width || expectedHeight != _height)
            {
                return false;
            }

            var srcStride = _width * 4;
            if (destinationStride < srcStride
                || destinationCapacityBytes < (long)destinationStride * _height)
            {
                return false;
            }

            unsafe
            {
                var d = (byte*)destination;
                fixed (byte* s = _buffer)
                {
                    if (destinationStride == srcStride)
                    {
                        var totalBytes = (long)srcStride * _height;
                        Buffer.MemoryCopy(s, d, destinationCapacityBytes, totalBytes);
                    }
                    else
                    {
                        for (var y = 0; y < _height; y++)
                        {
                            Buffer.MemoryCopy(
                                s + (long)y * srcStride,
                                d + (long)y * destinationStride,
                                destinationCapacityBytes - (long)y * destinationStride,
                                srcStride);
                        }
                    }
                }
            }

            _dirty = false;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _buffer = [];
        }
    }
}
