using System.Collections.Immutable;
using System.Runtime.InteropServices;
using MarcusW.VncClient;
using RemoteFlow.Protocol.Vnc;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class VncRenderTargetTests
{
    private static readonly ImmutableHashSet<Screen> NoScreens = ImmutableHashSet<Screen>.Empty;

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public void 新帧复制保留目标行填充且清除待显示状态(int stride)
    {
        using var target = new VncRenderTarget();
        var pixels = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        using (var frame = Grab(target, new Size(2, 2)))
        {
            Assert.False(target.HasPendingFrame);
            Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
        }

        Assert.True(target.HasPendingFrame);
        var destination = new byte[stride * 2];
        var pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            Assert.True(target.TryCopyLatestFrame(pinned.AddrOfPinnedObject(), destination.Length, stride, 2, 2));
            Assert.Equal(pixels[..8], destination[..8]);
            Assert.Equal(new byte[stride - 8], destination[8..stride]);
            Assert.Equal(pixels[8..], destination[stride..(stride + 8)]);
            Assert.False(target.HasPendingFrame);
        }
        finally
        {
            pinned.Free();
        }
    }

    [Fact]
    public void 解码期间界面仍可复制上一次已发布的完整画面_释放引用后才看到新内容()
    {
        using var target = new VncRenderTarget();
        var size = new Size(2, 2);
        using (var first = Grab(target, size))
        {
            Marshal.WriteByte(first.Address, 7);
        }

        var destination = new byte[16];
        var pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            using (var next = Grab(target, size))
            {
                Marshal.WriteByte(next.Address, 42);

                // 新一条消息还在写：界面不会被挡住，也读不到写了一半的内容。
                Assert.True(target.HasPendingFrame);
                Assert.True(target.TryCopyLatestFrame(pinned.AddrOfPinnedObject(), 16, 8, 2, 2));
                Assert.Equal(7, destination[0]);
                Assert.False(target.HasPendingFrame);
            }

            Assert.True(target.HasPendingFrame);
            Assert.True(target.TryCopyLatestFrame(pinned.AddrOfPinnedObject(), 16, 8, 2, 2));
            Assert.Equal(42, destination[0]);
        }
        finally
        {
            pinned.Free();
        }
    }

    [Fact]
    public void 登记矩形后只发布并拷贝变化区域()
    {
        using var target = new VncRenderTarget { TracksRegions = true };
        var size = new Size(4, 4);
        const int stride = 16;
        var destination = new byte[stride * 4];
        var regions = new FrameRegion[VncRenderTarget.MaxRegions];
        var pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            using (var frame = Grab(target, size))
            {
                Fill(frame.Address, 1, 64);
                frame.RecordRegion(new Rectangle(Position.Origin, size));
            }

            Assert.Equal(1, Copy(forceFull: true));
            Assert.Equal(new FrameRegion(0, 0, 4, 4), regions[0]);
            Assert.All(destination, b => Assert.Equal(1, b));

            using (var frame = Grab(target, size))
            {
                // (2,1) 登记过会发布；(0,0) 写了却没登记，不应出现在界面。
                Marshal.WriteByte(frame.Address, 1 * stride + 2 * 4, 9);
                Marshal.WriteByte(frame.Address, 0, 77);
                frame.RecordRegion(new Rectangle(new Position(2, 1), new Size(1, 1)));
            }

            Assert.Equal(1, Copy(forceFull: false));
            Assert.Equal(new FrameRegion(2, 1, 1, 1), regions[0]);
            Assert.Equal(9, destination[1 * stride + 2 * 4]);
            Assert.Equal(1, destination[0]);

            var stats = target.GetStatistics();
            Assert.Equal(64 + 4, stats.PublishedBytes);
            Assert.Equal(64 + 4, stats.CopiedBytes);
            Assert.Equal(128, stats.FullCopyEquivalentBytes);
        }
        finally
        {
            pinned.Free();
        }

        int Copy(bool forceFull) => target.TryCopyChanges(
            pinned.AddrOfPinnedObject(), destination.Length, stride, 4, 4, forceFull, regions);
    }

    [Fact]
    public void 登记矩形超过上限时合并为外接矩形_覆盖整帧时按整帧()
    {
        using var target = new VncRenderTarget { TracksRegions = true };
        var size = new Size(64, 8);
        var destination = new byte[64 * 4 * 8];
        var regions = new FrameRegion[VncRenderTarget.MaxRegions];
        var pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            using (var frame = Grab(target, size))
            {
                for (var i = 0; i <= VncRenderTarget.MaxRegions; i++)
                {
                    frame.RecordRegion(new Rectangle(new Position(i * 2, i % 2), new Size(1, 1)));
                }
            }

            var count = target.TryCopyChanges(pinned.AddrOfPinnedObject(), destination.Length, 64 * 4, 64, 8,
                forceFull: false, regions);
            Assert.Equal(1, count);
            Assert.Equal(new FrameRegion(0, 0, 33, 2), regions[0]);

            using (var frame = Grab(target, size))
            {
                frame.RecordRegion(new Rectangle(Position.Origin, size));
            }

            count = target.TryCopyChanges(pinned.AddrOfPinnedObject(), destination.Length, 64 * 4, 64, 8,
                forceFull: false, regions);
            Assert.Equal(1, count);
            Assert.Equal(new FrameRegion(0, 0, 64, 8), regions[0]);
        }
        finally
        {
            pinned.Free();
        }
    }

    [Fact]
    public void 登记的矩形超出画面时被裁剪()
    {
        using var target = new VncRenderTarget { TracksRegions = true };
        var size = new Size(4, 4);
        var destination = new byte[64];
        var regions = new FrameRegion[VncRenderTarget.MaxRegions];
        var pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
        try
        {
            using (var frame = Grab(target, size))
            {
                frame.RecordRegion(new Rectangle(new Position(3, 3), new Size(10, 10)));
            }

            Assert.Equal(1, target.TryCopyChanges(pinned.AddrOfPinnedObject(), 64, 16, 4, 4, false, regions));
            Assert.Equal(new FrameRegion(3, 3, 1, 1), regions[0]);
        }
        finally
        {
            pinned.Free();
        }
    }

    [Fact]
    public void 登记跟踪开启时没有矩形的消息不产生待显示画面()
    {
        using var target = new VncRenderTarget { TracksRegions = true };
        using (Grab(target, new Size(2, 2))) { }

        Assert.False(target.HasPendingFrame);
    }

    private static VncRenderTarget.FramebufferReference Grab(VncRenderTarget target, Size size)
        => (VncRenderTarget.FramebufferReference)target.GrabFramebufferReference(size, NoScreens);

    private static void Fill(nint address, byte value, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Marshal.WriteByte(address, i, value);
        }
    }
}
