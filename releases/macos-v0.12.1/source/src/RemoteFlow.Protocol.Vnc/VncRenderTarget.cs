using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MarcusW.VncClient;
using MarcusW.VncClient.Rendering;
using RemoteFlow.Core.Sessions;
using VncSize = MarcusW.VncClient.Size;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// VNC 帧缓冲渲染目标。同时是协议库的 <see cref="IRenderTarget"/> 与
/// RemoteFlow 的 <see cref="IFrameSource"/>。
/// <para>
/// <b>线程模型（这是 VNC 内嵌最关键的一点）：</b>
/// RFB 协议在后台线程解码并写入画面，而 UI 框架的位图只能在 UI 线程访问。
/// 因此这里用两块非托管缓冲区中转：协议库写<b>后台缓冲</b>（保存完整的远端画面，
/// CopyRect 也从它读取）；每条更新消息收完后，协议线程只把本次变化的矩形
/// 发布到<b>前台缓冲</b>；UI 线程按显示帧率从前台缓冲把变化区域拷贝进自己的位图。
/// 前台缓冲始终是完整一致的画面：UI 既不会读到半帧，也不必因为协议线程正在
/// 收大块数据而跳过绘制。两侧的锁只在拷贝变化矩形期间持有。
/// </para>
/// <para>
/// 本类<b>不引用任何 UI 框架</b>：具体位图类型由各 UI 工程通过
/// <see cref="IFrameSource.TryCopyLatestFrame"/>（整帧）或 <see cref="TryCopyChanges"/>
/// （只拷变化区域）自行承接（技术方案 §6.5）。
/// </para>
/// </summary>
public sealed class VncRenderTarget : IRenderTarget, IFrameSource, IDisposable
{
    /// <summary>
    /// 帧缓冲像素格式：内存中依次为 B、G、R、A，在小端平台上等价于 0xAARRGGBB。
    /// 与 WPF 的 <c>PixelFormats.Bgra32</c>、Avalonia 的 <c>PixelFormat.Bgra8888</c> 逐字节对应，
    /// 直接用目标格式接收，避免每帧再做一次像素转换。
    /// </summary>
    public static readonly PixelFormat FramebufferFormat = new(
        name: "BGRA32",
        bitsPerPixel: 32,
        depth: 32,
        bigEndian: false,
        trueColor: true,
        hasAlpha: true,
        redMax: 255, greenMax: 255, blueMax: 255, alphaMax: 255,
        redShift: 16, greenShift: 8, blueShift: 0, alphaShift: 24);

    /// <summary>一次拷贝最多返回的变化矩形数；超出时合并为外接矩形。</summary>
    public const int MaxRegions = 16;

    private readonly Lock _sync = new();

    private nint _buffer;   // 后台缓冲：协议库写入
    private nint _front;    // 前台缓冲：已发布的完整画面，UI 读取
    private int _bufferByteCount;
    private VncSize _size = VncSize.Zero;
    private volatile bool _dirty;
    private volatile bool _writing;
    private bool _disposed;
    private VncFrameStatistics _statistics;

    // _incoming 只由协议线程在一次写入期间使用；_pending 受 _sync 保护。
    private readonly RegionSet _incoming = new();
    private readonly RegionSet _pending = new();

    /// <summary>远端桌面尺寸发生变化。UI 需要据此重建自己的位图。</summary>
    public event EventHandler<FrameSize>? FrameSizeChanged;

    /// <summary>
    /// 协议层是否会逐个登记写入的矩形（由解码包装调用帧缓冲引用的 <c>RecordRegion</c>）。
    /// 为 false（默认）时每条更新消息按整帧发布，兼容没有包装解码的协议实现。
    /// </summary>
    public bool TracksRegions { get; set; }

    /// <summary>是否有已发布的画面变化待显示。</summary>
    public bool HasPendingFrame => _dirty;

    public VncFrameStatistics GetStatistics()
    {
        lock (_sync)
        {
            return _statistics;
        }
    }

    /// <summary>当前帧缓冲尺寸。</summary>
    public VncSize Size
    {
        get
        {
            lock (_sync)
            {
                return _size;
            }
        }
    }

    /// <inheritdoc />
    public FrameSize FrameSize
    {
        get
        {
            lock (_sync)
            {
                return new FrameSize(_size.Width, _size.Height);
            }
        }
    }

    /// <summary>
    /// 由协议线程调用，取得可写的帧缓冲引用。
    /// 尺寸变化时重新分配缓冲区，并通知 UI 重建位图。
    /// </summary>
    public IFramebufferReference GrabFramebufferReference(VncSize size, IImmutableSet<Screen> layout)
    {
        var sizeChanged = false;
        FramebufferReference reference;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_writing)
            {
                throw new InvalidOperationException("VNC 帧缓冲已有写入者。");
            }

            if (size != _size || _buffer == nint.Zero)
            {
                var required = checked(size.Width * size.Height * FramebufferFormat.BytesPerPixel);
                var back = Marshal.AllocHGlobal(required);
                nint front;
                try
                {
                    front = Marshal.AllocHGlobal(required);
                }
                catch
                {
                    Marshal.FreeHGlobal(back);
                    throw;
                }

                FreeBuffers();
                _buffer = back;
                _front = front;
                _bufferByteCount = required;
                _size = size;
                _dirty = false;
                _pending.Clear();
                sizeChanged = true;

                unsafe
                {
                    new Span<byte>((void*)_buffer, required).Clear();
                    new Span<byte>((void*)_front, required).Clear();
                }
            }

            _incoming.Clear();
            reference = new FramebufferReference(this, _buffer, size);
            _writing = true;
        }

        try
        {
            if (sizeChanged)
            {
                FrameSizeChanged?.Invoke(this, new FrameSize(size.Width, size.Height));
            }

            return reference;
        }
        catch
        {
            reference.Abort();
            reference.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public bool TryCopyLatestFrame(
        nint destination,
        long destinationCapacityBytes,
        int destinationStride,
        int expectedWidth,
        int expectedHeight)
    {
        Span<FrameRegion> one = stackalloc FrameRegion[1];
        return TryCopyChanges(destination, destinationCapacityBytes, destinationStride,
            expectedWidth, expectedHeight, forceFull: true, one) > 0;
    }

    /// <summary>
    /// 把自上次拷贝以来变化的区域从前台缓冲拷到目标缓冲，并返回实际拷贝的矩形。
    /// 目标缓冲必须在两次调用之间保持内容（如 WPF 位图的 BackBuffer）；
    /// 新建 / 重建目标后的第一次调用须传 <paramref name="forceFull"/>。
    /// </summary>
    /// <param name="regions">接收矩形的缓冲区，建议长度为 <see cref="MaxRegions"/>；放不下时按整帧返回。</param>
    /// <returns>写入 <paramref name="regions"/> 的矩形数；0 表示无变化、尺寸不匹配或目标放不下。</returns>
    public int TryCopyChanges(
        nint destination,
        long destinationCapacityBytes,
        int destinationStride,
        int expectedWidth,
        int expectedHeight,
        bool forceFull,
        Span<FrameRegion> regions)
    {
        if (!_dirty || regions.IsEmpty || !_sync.TryEnter())
        {
            return 0;
        }

        try
        {
            if (_disposed || !_dirty || destination == nint.Zero
                || expectedWidth != _size.Width || expectedHeight != _size.Height)
            {
                return 0;
            }

            var width = _size.Width;
            var height = _size.Height;
            var sourceStride = width * FramebufferFormat.BytesPerPixel;
            if (destinationStride < sourceStride || destinationCapacityBytes < (long)destinationStride * height)
            {
                // 目标缓冲区放不下，拷贝会越界——宁可丢一帧也不能写坏内存。
                return 0;
            }

            var start = Stopwatch.GetTimestamp();
            var count = 0;
            if (forceFull || _pending.IsFull || _pending.Count > regions.Length)
            {
                regions[count++] = new FrameRegion(0, 0, width, height);
            }
            else
            {
                for (var i = 0; i < _pending.Count; i++)
                {
                    regions[count++] = _pending[i];
                }
            }

            long bytes = 0;
            for (var i = 0; i < count; i++)
            {
                bytes += CopyRegion(_front, sourceStride, destination, destinationStride, regions[i]);
            }

            _pending.Clear();
            _dirty = false;
            _statistics = _statistics with
            {
                CopiedFrames = _statistics.CopiedFrames + 1,
                CopiedBytes = _statistics.CopiedBytes + bytes,
                FullCopyEquivalentBytes = _statistics.FullCopyEquivalentBytes + _bufferByteCount,
                CopyTicks = _statistics.CopyTicks + Stopwatch.GetTimestamp() - start
            };
            return count;
        }
        finally
        {
            _sync.Exit();
        }
    }

    /// <summary>逐行拷贝一个矩形，遵循两侧 stride。返回拷贝的字节数。</summary>
    private static unsafe long CopyRegion(nint source, int sourceStride, nint destination, int destinationStride, FrameRegion region)
    {
        var rowBytes = region.Width * FramebufferFormat.BytesPerPixel;
        var x = region.X * FramebufferFormat.BytesPerPixel;
        var from = (byte*)source + (long)region.Y * sourceStride + x;
        var to = (byte*)destination + (long)region.Y * destinationStride + x;
        if (rowBytes == sourceStride && destinationStride == sourceStride)
        {
            var total = (long)rowBytes * region.Height;
            Buffer.MemoryCopy(from, to, total, total);
            return total;
        }

        for (var y = 0; y < region.Height; y++)
        {
            Buffer.MemoryCopy(from + (long)y * sourceStride, to + (long)y * destinationStride, rowBytes, rowBytes);
        }

        return (long)rowBytes * region.Height;
    }

    /// <summary>协议线程登记本条消息写入的一个矩形（超出画面的部分裁掉）。</summary>
    private void RecordWritten(Rectangle rectangle)
    {
        var width = _size.Width;
        var height = _size.Height;
        var left = Math.Max(0, rectangle.Position.X);
        var top = Math.Max(0, rectangle.Position.Y);
        var right = Math.Min(width, rectangle.Position.X + rectangle.Size.Width);
        var bottom = Math.Min(height, rectangle.Position.Y + rectangle.Size.Height);
        if (right > left && bottom > top)
        {
            _incoming.Add(new FrameRegion(left, top, right - left, bottom - top), width, height);
        }
    }

    /// <summary>一条更新消息写完：把变化的矩形从后台缓冲发布到前台缓冲。</summary>
    private void FinishWrite(bool failed, long start)
    {
        lock (_sync)
        {
            _writing = false;
            if (_disposed)
            {
                FreeBuffers();
                return;
            }

            if (failed)
            {
                // 解码中途失败：后台缓冲可能只写了一半，不发布。
                _incoming.Clear();
                return;
            }

            var publishStart = Stopwatch.GetTimestamp();
            if (!TracksRegions)
            {
                _incoming.SetFull();
            }

            if (_incoming.IsEmpty)
            {
                return;
            }

            var stride = _size.Width * FramebufferFormat.BytesPerPixel;
            long bytes = 0;
            if (_incoming.IsFull)
            {
                bytes = CopyRegion(_buffer, stride, _front, stride, new FrameRegion(0, 0, _size.Width, _size.Height));
            }
            else
            {
                for (var i = 0; i < _incoming.Count; i++)
                {
                    bytes += CopyRegion(_buffer, stride, _front, stride, _incoming[i]);
                }
            }

            _pending.Merge(_incoming, _size.Width, _size.Height);
            _incoming.Clear();
            _dirty = true;
            _statistics = _statistics with
            {
                ReceivedFrames = _statistics.ReceivedFrames + 1,
                ReceiveAndDecodeTicks = _statistics.ReceiveAndDecodeTicks + publishStart - start,
                PublishedBytes = _statistics.PublishedBytes + bytes,
                PublishTicks = _statistics.PublishTicks + Stopwatch.GetTimestamp() - publishStart
            };
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dirty = false;
            if (!_writing)
            {
                FreeBuffers();
            }
        }
    }

    private void FreeBuffers()
    {
        if (_buffer != nint.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = nint.Zero;
        }

        if (_front != nint.Zero)
        {
            Marshal.FreeHGlobal(_front);
            _front = nint.Zero;
        }

        _bufferByteCount = 0;
    }

    /// <summary>
    /// 帧缓冲引用。协议层在其生命周期内直接向 <see cref="Address"/> 写像素，
    /// 释放时把登记的矩形发布给 UI。
    /// </summary>
    internal sealed class FramebufferReference(VncRenderTarget target, nint address, VncSize size) : IFramebufferReference
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private bool _failed;
        private bool _released;

        public nint Address => address;

        public VncSize Size => size;

        public PixelFormat Format => FramebufferFormat;

        public double HorizontalDpi => 96.0;

        public double VerticalDpi => 96.0;

        public void RecordRegion(Rectangle rectangle) => target.RecordWritten(rectangle);

        public void Abort() => _failed = true;

        public void Dispose()
        {
            if (!_released)
            {
                _released = true;
                target.FinishWrite(_failed, _start);
            }
        }
    }

    /// <summary>变化矩形集合：最多 <see cref="MaxRegions"/> 个，再多就合并为外接矩形；覆盖整帧时记为整帧。</summary>
    private sealed class RegionSet
    {
        private readonly FrameRegion[] _items = new FrameRegion[MaxRegions];

        public int Count { get; private set; }

        public bool IsFull { get; private set; }

        public bool IsEmpty => !IsFull && Count == 0;

        public FrameRegion this[int index] => _items[index];

        public void Clear()
        {
            Count = 0;
            IsFull = false;
        }

        public void SetFull()
        {
            Count = 0;
            IsFull = true;
        }

        public void Add(FrameRegion region, int frameWidth, int frameHeight)
        {
            if (IsFull)
            {
                return;
            }

            if (region.Width >= frameWidth && region.Height >= frameHeight)
            {
                SetFull();
                return;
            }

            if (Count < MaxRegions)
            {
                _items[Count++] = region;
                return;
            }

            // 放不下：合并为外接矩形。
            var left = region.X;
            var top = region.Y;
            var right = region.X + region.Width;
            var bottom = region.Y + region.Height;
            for (var i = 0; i < Count; i++)
            {
                left = Math.Min(left, _items[i].X);
                top = Math.Min(top, _items[i].Y);
                right = Math.Max(right, _items[i].X + _items[i].Width);
                bottom = Math.Max(bottom, _items[i].Y + _items[i].Height);
            }

            var bounds = new FrameRegion(left, top, right - left, bottom - top);
            Count = 0;
            if (bounds.Width >= frameWidth && bounds.Height >= frameHeight)
            {
                SetFull();
            }
            else
            {
                _items[Count++] = bounds;
            }
        }

        public void Merge(RegionSet other, int frameWidth, int frameHeight)
        {
            if (other.IsFull)
            {
                SetFull();
                return;
            }

            for (var i = 0; i < other.Count; i++)
            {
                Add(other._items[i], frameWidth, frameHeight);
            }
        }
    }
}

/// <summary>帧缓冲中的一个矩形，单位为像素。</summary>
public readonly record struct FrameRegion(int X, int Y, int Width, int Height);

/// <summary>
/// 会话累计的画面收取、发布与复制指标。计时使用 Stopwatch 时钟。
/// 发布 = 协议线程把变化矩形从后台缓冲拷到前台缓冲；复制 = UI 线程拷进自己的位图。
/// </summary>
public readonly record struct VncFrameStatistics(long ReceivedFrames, long CopiedFrames, long CopiedBytes,
    long FullCopyEquivalentBytes, long ReceiveAndDecodeTicks, long CopyTicks, long PublishedBytes = 0, long PublishTicks = 0);
