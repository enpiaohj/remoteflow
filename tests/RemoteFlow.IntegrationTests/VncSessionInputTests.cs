using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MarcusW.VncClient;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Protocol.Vnc;
using Xunit;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.IntegrationTests;

/// <summary>VNC 会话的新增输入能力在未连接时必须安全：不抛、不发送、不假装成功。</summary>
public sealed class VncSessionInputTests
{
    private static VncSession CreateSession()
        => new(new SessionRequest { Profile = new ConnectionProfile { Name = "t", Host = "h", Port = 5900, Protocol = ProtocolType.Vnc } },
            NullLoggerFactory.Instance);

    [Fact]
    public async Task 未连接时不能请求VMware分辨率()
    {
        await using var session = CreateSession();

        Assert.False(session.CanRequestVmwareResolution);
        Assert.False(await session.RequestVmwareResolutionAsync(1280, 720));
    }

    [Fact]
    public async Task 普通VNC连接永远不请求VMware分辨率()
    {
        // 即使凭据和连接器都齐全，没有启用 Vmware 的普通 VNC 连接也不能走 API 改分辨率。
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 5900, Protocol = ProtocolType.Vnc };
        await using var session = new VncSession(new SessionRequest { Profile = profile }, NullLoggerFactory.Instance,
            new FakeVmwareConnector());

        Assert.False(session.CanRequestVmwareResolution);
        Assert.False(await session.RequestVmwareResolutionAsync(1280, 720));
    }

    [Fact]
    public async Task 未连接时发送CtrlAltDel不抛异常()
    {
        await using var session = CreateSession();

        var error = Record.Exception(session.SendCtrlAltDelete);

        Assert.Null(error);
    }

    [Fact]
    public async Task 只读连接不发送CtrlAltDel()
    {
        var profile = new ConnectionProfile { Name = "t", Host = "h", Port = 5900, Protocol = ProtocolType.Vnc };
        profile.Vnc.ViewOnly = true;
        await using var session = new VncSession(new SessionRequest { Profile = profile }, NullLoggerFactory.Instance);

        var error = Record.Exception(session.SendCtrlAltDelete);

        Assert.Null(error);
    }

    [Fact]
    public async Task 普通TCP会话协商压缩等级并按顺序发送键鼠和剪贴板()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var profile = new ConnectionProfile
        {
            Name = "VNC loopback",
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Protocol = ProtocolType.Vnc,
            Vnc = new VncOptions { ClipboardFromLocal = true, ClipboardToLocal = true }
        };
        await using var session = new VncSession(new SessionRequest { Profile = profile }, NullLoggerFactory.Instance);
        var clipboard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ClipboardTextReceived += (_, text) => clipboard.TrySetResult(text);

        var connect = session.ConnectAsync(token);
        using var server = await listener.AcceptTcpClientAsync(token);
        var stream = server.GetStream();

        Task<byte[]> ReadAsync(int length) => ReadBytesAsync(stream, length, token);
        var advertisedEncodings = await InitializeRfbAsync(stream, 2048, 4, token);
        Assert.Contains(-255, advertisedEncodings); // 压缩等级 1
        Assert.Contains(-239, advertisedEncodings); // 本地光标
        Assert.Contains(0, advertisedEncodings); // 保留 Raw 兼容回退
        Assert.Equal(3, (await ReadAsync(10))[0]); // FramebufferUpdateRequest
        await connect;
        Assert.Equal(ConnectionState.Connected, session.State);

        var cursor = new TaskCompletionSource<VncCursorShape?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.CursorChanged += shape => cursor.TrySetResult(shape);
        await stream.WriteAsync(new byte[]
        {
            // 服务端可在第一条画面更新里只发送光标，再紧接着发剪贴板。
            0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0xFF, 0xFF, 0xFF, 0x11, 0x31, 0x22, 0x14, 0, 0x80,
            3, 0, 0, 0, 0, 0, 0, 4, (byte)'c', (byte)'a', (byte)'f', 0xE9
        }, token);
        var shape = Assert.IsType<VncCursorShape>(await cursor.Task.WaitAsync(token));
        Assert.Equal(new byte[] { 0x14, 0x22, 0x31, 0xFF }, shape.Rgba);
        Assert.Equal(3, (await ReadAsync(10))[0]);
        Assert.Equal("café", await clipboard.Task.WaitAsync(token));
        Assert.Equal(VncClipboardResult.Skipped, session.SendLocalClipboard("café"));

        for (var x = 0; x < 256; x++)
        {
            session.SendPointerMove(new Position(x, 1), MouseButtons.None);
        }

        session.SendPointerEvent(new Position(256, 1), MouseButtons.Left);
        session.SendPointerMove(new Position(257, 2), MouseButtons.Left);
        session.SendPointerEvent(new Position(258, 3), MouseButtons.None);
        var observedMoves = new List<int>();
        while (true)
        {
            var message = await ReadAsync(6);
            Assert.Equal(5, message[0]);
            if (message[1] != 0)
            {
                Assert.Equal(new byte[] { 5, 1, 1, 0, 0, 1 }, message);
                break;
            }

            observedMoves.Add(BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(2)));
        }

        Assert.InRange(observedMoves.Count, 2, 63);
        Assert.Equal(0, observedMoves[0]);
        Assert.Equal(255, observedMoves[^1]);
        Assert.Equal(new byte[] { 5, 1, 1, 1, 0, 2 }, await ReadAsync(6));
        Assert.Equal(new byte[] { 5, 0, 1, 2, 0, 3 }, await ReadAsync(6));

        // 即使没有后续点击，停在最后一个位置也会发送。
        session.SendPointerMove(new Position(259, 3), MouseButtons.None);
        Assert.Equal(new byte[] { 5, 0, 1, 3, 0, 3 }, await ReadAsync(6));

        session.SendKeyEvent(KeySymbol.Control_L, true);
        Assert.Equal(VncClipboardResult.Sent, session.SendLocalClipboard("new\r\ntext"));
        session.SendKeyStroke((KeySymbol)'v');
        session.SendKeyEvent(KeySymbol.Control_L, false);

        Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0xFF, 0xE3 }, await ReadAsync(8));
        Assert.Equal(new byte[] { 6, 0, 0, 0, 0, 0, 0, 8 }, await ReadAsync(8));
        Assert.Equal("new\ntext"u8.ToArray(), await ReadAsync(8));
        Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0, (byte)'v' }, await ReadAsync(8));
        Assert.Equal(new byte[] { 4, 0, 0, 0, 0, 0, 0, (byte)'v' }, await ReadAsync(8));
        Assert.Equal(new byte[] { 4, 0, 0, 0, 0, 0, 0xFF, 0xE3 }, await ReadAsync(8));

        // 第一个矩形建立完整位图，之后连续两次更新延迟到同一次 UI 绘制。
        await SendRawPixelAsync(10, 0, 0x11);
        var pixels = new byte[2048 * 4 * 4];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            Assert.True(CopyFrame());
            Assert.Equal(0x11, pixels[10 * 4]);

            await SendRawPixelAsync(15, 1, 0x22);
            await SendRawPixelAsync(20, 2, 0x33);
            Assert.True(CopyFrame());
            Assert.Equal(0x22, pixels[(2048 + 15) * 4]);
            Assert.Equal(0x33, pixels[(2 * 2048 + 20) * 4]);
            Assert.Equal(0x11, pixels[10 * 4]);

            // CopyRect 的变化范围是目的区域，源区域应保持原样。
            await stream.WriteAsync(new byte[]
            {
                0, 0, 0, 1, 0, 25, 0, 3, 0, 1, 0, 1, 0, 0, 0, 1, 0, 10, 0, 0
            }, token);
            Assert.Equal(3, (await ReadAsync(10))[0]);
            Assert.True(CopyFrame());
            Assert.Equal(0x11, pixels[(3 * 2048 + 25) * 4]);
            Assert.Equal(0x11, pixels[10 * 4]);

            var stats = session.RenderTarget.GetStatistics();
            Assert.Equal(4, stats.ReceivedFrames);
            Assert.Equal(3, stats.CopiedFrames);
            Assert.Equal(pixels.Length * 3, stats.CopiedBytes);
            Assert.Equal(pixels.Length * 3, stats.FullCopyEquivalentBytes);
        }
        finally
        {
            pinned.Free();
        }

        bool CopyFrame() => session.RenderTarget.TryCopyLatestFrame(
            pinned.AddrOfPinnedObject(), pixels.Length, 2048 * 4, 2048, 4);

        async Task SendRawPixelAsync(byte x, byte y, byte blue)
        {
            await stream.WriteAsync(new byte[]
            {
                0, 0, 0, 1, 0, x, 0, y, 0, 1, 0, 1, 0, 0, 0, 0, blue, 0, 0, 255
            }, token);
            // 下一次增量请求在上一帧解码完成后发送。
            Assert.Equal(3, (await ReadAsync(10))[0]);
        }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task 兼容服务端可预发大矩形请求_Apple屏幕共享保持常规节奏(
        bool requestUpdatesEarly, bool appleScreenSharing, bool expectEarlyRequest)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var profile = new ConnectionProfile
        {
            Name = "VNC loopback",
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Protocol = ProtocolType.Vnc,
            Vnc = new VncOptions { RequestUpdatesEarly = requestUpdatesEarly, ClipboardToLocal = true }
        };

        var request = new SessionRequest
        {
            Profile = profile,
            Credential = appleScreenSharing
                ? new ResolvedCredential { Type = CredentialType.LocalPassword, Password = "fixture" }
                : null
        };
        await using var session = new VncSession(request, NullLoggerFactory.Instance);
        var clipboard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ClipboardTextReceived += (_, text) => clipboard.TrySetResult(text);

        var connect = session.ConnectAsync(token);
        using var server = await listener.AcceptTcpClientAsync(token);
        var stream = server.GetStream();
        await InitializeRfbAsync(stream, 1024, 1024, token, appleScreenSharing);
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0, 0, 4, 0, 4, 0 }, await ReadBytesAsync(stream, 10, token));
        await connect;

        await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 4, 0, 4, 0, 0, 0, 0, 0 }, token);
        if (appleScreenSharing)
        {
            // Apple 兼容路径在首帧像素尚未送完时仍可发送键鼠。
            session.SendPointerEvent(new Position(12, 14), MouseButtons.Left);
            Assert.Equal(new byte[] { 5, 1, 0, 12, 0, 14 }, await ReadBytesAsync(stream, 6, token));
            session.SendKeyEvent((KeySymbol)'x', true);
            Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0, (byte)'x' }, await ReadBytesAsync(stream, 8, token));
        }

        var incremental = ReadBytesAsync(stream, 10, token);
        if (expectEarlyRequest)
        {
            Assert.Equal(new byte[] { 3, 1, 0, 0, 0, 0, 4, 0, 4, 0 }, await incremental);
        }
        else
        {
            // 对端先等一小段时间再补像素，兼容模式需要收完当前帧。
            await Task.Delay(150, token);
            Assert.False(incremental.IsCompleted);
        }

        Assert.False(session.RenderTarget.HasPendingFrame);
        await stream.WriteAsync(new byte[1024 * 1024 * 4], token);
        Assert.Equal(new byte[] { 3, 1, 0, 0, 0, 0, 4, 0, 4, 0 }, await incremental);

        // 此消息在同一接收线程上紧随画面，以此确认协议库已跑完该帧的收尾逻辑。
        await stream.WriteAsync(new byte[] { 3, 0, 0, 0, 0, 0, 0, 1, (byte)'a' }, token);
        Assert.Equal("a", await clipboard.Task.WaitAsync(token));
        Assert.True(session.RenderTarget.HasPendingFrame);
        session.SendKeyEvent((KeySymbol)'y', true);
        Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0, (byte)'y' }, await ReadBytesAsync(stream, 8, token));

        // 小更新继续使用常规节奏，避免在空闲画面上积累请求。
        await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 }, token);
        Assert.Equal(new byte[] { 3, 1, 0, 0, 0, 0, 4, 0, 4, 0 }, await ReadBytesAsync(stream, 10, token));
    }

    private static async Task<int[]> InitializeRfbAsync(NetworkStream stream, ushort width, ushort height, CancellationToken token,
        bool appleScreenSharing = false)
    {
        if (appleScreenSharing)
        {
            await stream.WriteAsync("RFB 003."u8.ToArray(), token);
            await Task.Delay(25, token);
            await stream.WriteAsync("889\n"u8.ToArray(), token);
        }
        else
        {
            await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), token);
        }

        Assert.Equal("RFB 003.008\n"u8.ToArray(), await ReadBytesAsync(stream, 12, token));
        var securityType = appleScreenSharing ? (byte)2 : (byte)1;
        await stream.WriteAsync(new byte[] { 1, securityType }, token);
        Assert.Equal(new[] { securityType }, await ReadBytesAsync(stream, 1, token));
        if (appleScreenSharing)
        {
            // 模拟实机的 VncAuth 协商，验证正确的往返长度。
            await stream.WriteAsync(new byte[16], token);
            await ReadBytesAsync(stream, 16, token);
        }

        await stream.WriteAsync(new byte[4], token);
        Assert.Equal(new byte[] { 1 }, await ReadBytesAsync(stream, 1, token)); // ClientInit：共享连接
        var serverInit = new byte[]
        {
            0, 0, 0, 0,
            32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0,
            0, 0, 0, 1, (byte)'t'
        };
        BinaryPrimitives.WriteUInt16BigEndian(serverInit, width);
        BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(2), height);
        await stream.WriteAsync(serverInit, token);

        Assert.Equal(0, (await ReadBytesAsync(stream, 20, token))[0]); // SetPixelFormat
        var encodings = await ReadBytesAsync(stream, 4, token);
        Assert.Equal(2, encodings[0]);
        var bytes = await ReadBytesAsync(stream, BinaryPrimitives.ReadUInt16BigEndian(encodings.AsSpan(2)) * 4, token);
        return bytes.Chunk(sizeof(int)).Select(bytes => BinaryPrimitives.ReadInt32BigEndian(bytes)).ToArray();
    }

    private static async Task<byte[]> ReadBytesAsync(NetworkStream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
