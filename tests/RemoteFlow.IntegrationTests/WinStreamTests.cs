using System.Net;
using System.Security.Cryptography;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.P2p;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class WinStreamTests
{
    [Fact]
    public void WinStreamWireCodec_mouse_packet_roundtrips_relative_and_absolute_modes()
    {
        var rel = new WinStreamMousePacket(
            IsRelative: true,
            HasButtons: true,
            HasWheel: true,
            IsMouseMove: true,
            XOrDx: -327,
            YOrDy: 145,
            WheelDelta: -120,
            ButtonMask: 0x05,
            ButtonEdge: 0x01,
            Sequence: 4242);

        var bytes = WinStreamWireCodec.EncodeMousePacket(rel);
        Assert.Equal(WinStreamWireCodec.MousePacketSize, bytes.Length);
        Assert.Equal((byte)P2pPacketType.InputFastControl, bytes[0]);

        Assert.True(WinStreamWireCodec.TryDecodeMousePacket(bytes, out var decoded));
        Assert.Equal(rel, decoded);

        var abs = new WinStreamMousePacket(
            IsRelative: false,
            HasButtons: false,
            HasWheel: false,
            IsMouseMove: true,
            XOrDx: 16384,
            YOrDy: 24576,
            WheelDelta: 0,
            ButtonMask: 0,
            ButtonEdge: 0,
            Sequence: 7);
        var absBytes = WinStreamWireCodec.EncodeMousePacket(abs);
        Assert.True(WinStreamWireCodec.TryDecodeMousePacket(absBytes, out var decodedAbs));
        Assert.Equal(abs, decodedAbs);
    }

    [Fact]
    public void WinStreamWireCodec_assembler_counts_fully_missing_frames_as_lost()
    {
        var assembler = new WinStreamWireCodec.VideoFrameAssembler();
        foreach (var chunk in WinStreamWireCodec.FragmentVideoFrame(1, new byte[200], isKeyFrame: true, isHevc: false, cursorHiddenHint: false, timestampMs: 20, addXorParity: false))
            assembler.TryPushChunk(chunk, out _);
        var lostBefore = assembler.LostFrameCount;

        // 帧 2 的全部数据片都丢失（从未出现）：直接送入帧 3 时必须计入 1 帧丢失，宿主才会请求新关键帧。
        foreach (var chunk in WinStreamWireCodec.FragmentVideoFrame(3, new byte[200], isKeyFrame: false, isHevc: false, cursorHiddenHint: false, timestampMs: 60, addXorParity: false))
            assembler.TryPushChunk(chunk, out _);

        Assert.Equal(lostBefore + 1, assembler.LostFrameCount);
    }

    [Fact]
    public void WinStreamWireCodec_does_not_count_a_reordered_first_chunk_as_loss()
    {
        var assembler = new WinStreamWireCodec.VideoFrameAssembler();
        List<byte[]> Split(uint id) => WinStreamWireCodec.FragmentVideoFrame(
            id, new byte[2 * WinStreamWireCodec.MaxVideoChunkPayload], id == uint.MaxValue - 1,
            false, false, 0, addXorParity: false);

        var first = Split(uint.MaxValue - 1);
        assembler.TryPushChunk(first[0], out _);
        Assert.True(assembler.TryPushChunk(first[1], out _));
        var reordered = Split(0);
        var sequential = Split(uint.MaxValue);
        Assert.False(assembler.TryPushChunk(reordered[0], out _));
        Assert.False(assembler.TryPushChunk(sequential[0], out _));
        Assert.True(assembler.TryPushChunk(sequential[1], out _));
        Assert.True(assembler.TryPushChunk(reordered[1], out var frame));
        Assert.Equal(0u, frame.FrameId);
        Assert.Equal(0, assembler.LostFrameCount);
    }

    [Fact]
    public void WinStreamWireCodec_mouse_packet_roundtrips_horizontal_wheel_flag()
    {
        var hwheel = new WinStreamMousePacket(
            IsRelative: false,
            HasButtons: false,
            HasWheel: true,
            IsMouseMove: false,
            XOrDx: 0,
            YOrDy: 0,
            WheelDelta: -240,
            ButtonMask: 0,
            ButtonEdge: 0,
            Sequence: 99,
            IsWheelHorizontal: true);

        var bytes = WinStreamWireCodec.EncodeMousePacket(hwheel);
        Assert.Equal(WinStreamWireCodec.MousePacketSize, bytes.Length);
        Assert.True(WinStreamWireCodec.TryDecodeMousePacket(bytes, out var decoded));
        Assert.Equal(hwheel, decoded);
        Assert.True(decoded.IsWheelHorizontal);

        // 不带水平标志的默认包解码后 IsWheelHorizontal 必须为 false（默认参数向后兼容既有调用方）。
        var vwheelBytes = WinStreamWireCodec.EncodeMousePacket(hwheel with { IsWheelHorizontal = false });
        Assert.True(WinStreamWireCodec.TryDecodeMousePacket(vwheelBytes, out var decodedV));
        Assert.False(decodedV.IsWheelHorizontal);
    }

    [Fact]
    public void WinStreamWireCodec_video_fec_recovers_any_single_dropped_chunk_including_last_chunk()
    {
        // 非整数倍分片长度，专门覆盖末片变长还原逻辑。
        var original = RandomNumberGenerator.GetBytes(WinStreamWireCodec.MaxVideoChunkPayload * 4 + 317);

        var chunks = WinStreamWireCodec.FragmentVideoFrame(
            frameId: 10,
            original,
            isKeyFrame: true,
            isHevc: false,
            cursorHiddenHint: true,
            timestampMs: 98765,
            addXorParity: true);

        Assert.Equal(6, chunks.Count); // 5 数据片 + 1 XOR 校验片

        // 1) 丢弃中间第 2 片，校验 0ms XOR 恢复逐字节一致
        var asm1 = new WinStreamWireCodec.VideoFrameAssembler();
        WinStreamAssembledFrame frame1 = default;
        var completed1 = false;
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i == 2) continue;
            if (asm1.TryPushChunk(chunks[i], out frame1)) completed1 = true;
        }
        Assert.True(completed1);
        Assert.True(frame1.RecoveredByFec);
        Assert.True(frame1.IsKeyFrame);
        Assert.True(frame1.CursorHiddenHint);
        Assert.Equal(98765u, frame1.TimestampMs);
        Assert.Equal(original, frame1.Payload);
        Assert.Equal(1, asm1.FecRecoveredCount);

        // 2) 丢弃末尾第 4 片（短片），校验末片真实长度被完美还原
        var asm2 = new WinStreamWireCodec.VideoFrameAssembler();
        WinStreamAssembledFrame frame2 = default;
        var completed2 = false;
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i == 4) continue;
            if (asm2.TryPushChunk(chunks[i], out frame2)) completed2 = true;
        }
        Assert.True(completed2);
        Assert.True(frame2.RecoveredByFec);
        Assert.Equal(original, frame2.Payload);
    }

    [Fact]
    public async Task P2pReliableMux_raw_datagram_passthrough_delivers_video_and_mouse_over_loopback_p2p()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sessionKey = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x55AA1234u;

        var sockCtrl = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var sockHost = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var ctrlPort = ((IPEndPoint)sockCtrl.LocalEndPoint!).Port;
        var hostPort = ((IPEndPoint)sockHost.LocalEndPoint!).Port;

        var cipherCtrl = new P2pPacketCipher(sid, sessionKey, isController: true);
        var cipherHost = new P2pPacketCipher(sid, sessionKey, isController: false);

        var tCtrl = P2pHolePuncher.PunchAsync(
            sockCtrl, cipherCtrl, P2pNatType.FullCone, P2pNatType.FullCone,
            [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", hostPort, 100)], ct: cts.Token);
        var tHost = P2pHolePuncher.PunchAsync(
            sockHost, cipherHost, P2pNatType.FullCone, P2pNatType.FullCone,
            [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", ctrlPort, 100)], ct: cts.Token);
        var links = await Task.WhenAll(tCtrl, tHost);

        await using var ctrlMux = new P2pReliableMux(links[0], isController: true);
        await using var hostMux = new P2pReliableMux(links[1], isController: false);

        var mouseTcs = new TaskCompletionSource<WinStreamMousePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        hostMux.RawDatagramReceived += (type, data) =>
        {
            if (type == (byte)P2pPacketType.InputFastControl && WinStreamWireCodec.TryDecodeMousePacket(data.Span, out var p))
                mouseTcs.TrySetResult(p);
        };

        var videoTcs = new TaskCompletionSource<WinStreamAssembledFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assembler = new WinStreamWireCodec.VideoFrameAssembler();
        ctrlMux.RawDatagramReceived += (type, data) =>
        {
            if (type == (byte)P2pPacketType.MediaVideoChunk && assembler.TryPushChunk(data.Span, out var f))
                videoTcs.TrySetResult(f);
        };

        // 主控 → 被控：发游戏相对鼠标二进制包
        var mouseSent = new WinStreamMousePacket(true, true, false, true, -88, 64, 0, 0x01, 0x01, 1);
        await ctrlMux.SendRawDatagramAsync(WinStreamWireCodec.EncodeMousePacket(mouseSent), cts.Token);
        var mouseGot = await mouseTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
        Assert.Equal(mouseSent, mouseGot);

        // 被控 → 主控：发模拟 8 KB 硬件编码帧经 XOR FEC 分片直通
        var rawVideo = RandomNumberGenerator.GetBytes(8 * 1024);
        var videoChunks = WinStreamWireCodec.FragmentVideoFrame(1, rawVideo, isKeyFrame: true, isHevc: false, cursorHiddenHint: false, timestampMs: 100, addXorParity: true);
        foreach (var c in videoChunks)
            await hostMux.SendRawDatagramAsync(c, cts.Token);

        var videoGot = await videoTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
        Assert.Equal(rawVideo, videoGot.Payload);
    }

    [Fact]
    public void SelfConnectionGuard_recognizes_winstream_as_graphical_desktop()
    {
        var profile = new ConnectionProfile { Name = "WinPC", Protocol = ProtocolType.Rdp, Host = "10.0.0.50", Port = 3389 };
        Assert.True(SelfConnectionGuard.IsGraphicalDesktopSession(profile, SessionKind.WinStream));
    }

    [Fact]
    public async Task WinStreamSession_connects_on_initial_unready_hello_ack_and_updates_when_encoder_ready()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x88CC5678u;
        var hostSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var ctrlSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var hostPort = ((IPEndPoint)hostSock.LocalEndPoint!).Port;
        var ctrlPort = ((IPEndPoint)ctrlSock.LocalEndPoint!).Port;

        var hostCipher = new P2pPacketCipher(sid, key, isController: false);
        var ctrlCipher = new P2pPacketCipher(sid, key, isController: true);
        var diag = new P2pConnectionDiagnostics(P2pTransportMode.P2pUdp, P2pNatType.Symmetric, P2pNatType.PortRestrictedCone, "127.0.0.1", 15, true, 12);

        var hostLink = new P2pPunchedLink(hostSock, hostCipher, P2pHolePuncher.NormalizeForSocket(hostSock, IPAddress.Loopback, ctrlPort), diag, null);
        var ctrlLink = new P2pPunchedLink(ctrlSock, ctrlCipher, P2pHolePuncher.NormalizeForSocket(ctrlSock, IPAddress.Loopback, hostPort), diag, null);

        var encoderUpgradedTcs = new TaskCompletionSource<(int W, int H)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hostMux = new P2pReliableMux(hostLink, isController: false, onIncomingStream: async (_, service, stream) =>
        {
            if (service != P2pServiceWhitelist.WinStreamControl) return;
            var buf = new byte[512];
            var n = await stream.ReadAsync(buf);
            if (n <= 0) return;
            // 1. 模拟锁屏/休眠唤醒期：立刻回 ready=false 的 hello_ack，确保主控端秒连不报 7 秒超时
            await stream.WriteAsync("{\"t\":\"hello_ack\",\"ready\":false,\"w\":1920,\"h\":1080,\"codec\":\"h264\",\"hw\":false,\"enc\":\"正在准备采集…\",\"displays\":1,\"activeDisplay\":0}\n"u8.ToArray());
            await Task.Delay(80);
            // 2. 模拟显示器唤醒、编码器初始化完成：补发 ready=true 的正式 hello_ack
            await stream.WriteAsync("{\"t\":\"hello_ack\",\"ready\":true,\"w\":2560,\"h\":1440,\"codec\":\"hevc\",\"hw\":true,\"enc\":\"NVIDIA HEVC\",\"displays\":2,\"activeDisplay\":0}\n"u8.ToArray());
        });

        var ctrlMux = new P2pReliableMux(ctrlLink, isController: true);
        var route = new P2pSessionRoute(ctrlMux, "MockWinHost", P2pServiceWhitelist.WinStream);
        var profile = new ConnectionProfile { Name = "HDPC", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 3389 };
        await using var session = new RemoteFlow.Protocol.Vnc.WinStreamSession(
            new SessionRequest { Profile = profile, Route = route },
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        session.VideoSizeChanged += (w, h) =>
        {
            if (w == 2560 && h == 1440)
                encoderUpgradedTcs.TrySetResult((w, h));
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.ConnectAsync(cts.Token);

        Assert.Equal(ConnectionState.Connected, session.State);
        var upgraded = await encoderUpgradedTcs.Task.WaitAsync(cts.Token);
        Assert.Equal((2560, 1440), upgraded);
        Assert.Equal("hevc", session.ActiveCodec);
        Assert.True(session.IsHardwareEncode);
        Assert.Equal("NVIDIA HEVC", session.EncoderName);
        Assert.Equal(2, session.DisplayCount);
    }

    [Fact]
    public void WinStreamAudioCodec_mono_mic_frame_roundtrips_491_bytes_accurately()
    {
        var pcm = new short[WinStreamAudioCodec.FrameSamplesPerChannel];
        for (int i = 0; i < pcm.Length; i++)
        {
            // 1 kHz 语音幅度正弦波（48 kHz 采样率）
            pcm[i] = (short)Math.Round(12000.0 * Math.Sin(2.0 * Math.PI * 1000.0 * i / WinStreamAudioCodec.SampleRate));
        }

        int stepIdx = 0;
        var packet = WinStreamAudioCodec.EncodeMonoMicFrame(pcm, sequence: 0x1234, timestampMs: 987654, ref stepIdx);
        Assert.Equal(WinStreamAudioCodec.MicEncodedPacketBytes, packet.Length);
        Assert.Equal(491, packet.Length);
        Assert.Equal((byte)P2pPacketType.MediaMicAudioChunk, packet[0]);
        Assert.Equal(WinStreamAudioCodec.FlagsMono48k, packet[7]);

        var decoded = new short[WinStreamAudioCodec.FrameSamplesPerChannel];
        Assert.True(WinStreamAudioCodec.TryDecodeMonoMicFrame(packet, decoded, out var seq, out var tsMs));
        Assert.Equal((ushort)0x1234, seq);
        Assert.Equal(987654u, tsMs);
        Assert.Equal(pcm[0], decoded[0]);

        double sqErr = 0;
        for (int i = 0; i < pcm.Length; i++)
        {
            double diff = pcm[i] - decoded[i];
            sqErr += diff * diff;
        }
        var rmse = Math.Sqrt(sqErr / pcm.Length);
        Assert.True(rmse < 600.0, $"IMA-ADPCM mono mic RMSE too high: {rmse:F1}");
    }

    [Fact]
    public async Task WinStreamSession_forwards_mic_control_status_and_0x54_audio_datagram()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x77AA1234u;
        var hostSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var ctrlSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var hostPort = ((IPEndPoint)hostSock.LocalEndPoint!).Port;
        var ctrlPort = ((IPEndPoint)ctrlSock.LocalEndPoint!).Port;

        var hostCipher = new P2pPacketCipher(sid, key, isController: false);
        var ctrlCipher = new P2pPacketCipher(sid, key, isController: true);
        var diag = new P2pConnectionDiagnostics(P2pTransportMode.P2pUdp, P2pNatType.PortRestrictedCone, P2pNatType.PortRestrictedCone, "127.0.0.1", 5, false, 1);

        var hostLink = new P2pPunchedLink(hostSock, hostCipher, P2pHolePuncher.NormalizeForSocket(hostSock, IPAddress.Loopback, ctrlPort), diag, null);
        var ctrlLink = new P2pPunchedLink(ctrlSock, ctrlCipher, P2pHolePuncher.NormalizeForSocket(ctrlSock, IPAddress.Loopback, hostPort), diag, null);

        var micDatagramTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var micStatusTcs = new TaskCompletionSource<(bool Ready, bool CanInstall, string Dev)>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hostMux = new P2pReliableMux(hostLink, isController: false, onIncomingStream: async (_, service, stream) =>
        {
            if (service != P2pServiceWhitelist.WinStreamControl) return;
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Contains("\"t\":\"hello\"", StringComparison.Ordinal))
                {
                    await stream.WriteAsync("{\"t\":\"hello_ack\",\"ready\":true,\"w\":1920,\"h\":1080,\"codec\":\"h264\",\"hw\":true,\"enc\":\"Mock\",\"displays\":1,\"activeDisplay\":0}\n"u8.ToArray());
                }
                else if (line.Contains("\"t\":\"mic\"", StringComparison.Ordinal))
                {
                    await stream.WriteAsync("{\"t\":\"mic_status\",\"ready\":true,\"canInstall\":false,\"device\":\"CABLE Output (VB-Audio Virtual Cable)\",\"msg\":\"\"}\n"u8.ToArray());
                }
            }
        });
        hostMux.RawDatagramReceived += (ptype, data) =>
        {
            if (ptype == (byte)P2pPacketType.MediaMicAudioChunk)
                micDatagramTcs.TrySetResult(data.ToArray());
        };

        var ctrlMux = new P2pReliableMux(ctrlLink, isController: true);
        var route = new P2pSessionRoute(ctrlMux, "MockWinHost", P2pServiceWhitelist.WinStream);
        var profile = new ConnectionProfile { Name = "WinMicHost", Protocol = ProtocolType.Rdp, Host = "127.0.0.1", Port = 3389 };
        await using var session = new RemoteFlow.Protocol.Vnc.WinStreamSession(
            new SessionRequest { Profile = profile, Route = route },
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        session.MicStatusChanged += (ready, canInstall, dev, _) => micStatusTcs.TrySetResult((ready, canInstall, dev));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.ConnectAsync(cts.Token);

        await session.SetMicEnabledAsync(true, cts.Token);
        var status = await micStatusTcs.Task.WaitAsync(cts.Token);
        Assert.True(status.Ready);
        Assert.False(status.CanInstall);
        Assert.Contains("CABLE Output", status.Dev);

        int stepIdx = 0;
        var pkt = WinStreamAudioCodec.EncodeMonoMicFrame(new short[WinStreamAudioCodec.FrameSamplesPerChannel], 7, 1234, ref stepIdx);
        await session.SendMicAudioPacketAsync(pkt, cts.Token);
        var received = await micDatagramTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(WinStreamAudioCodec.MicEncodedPacketBytes, received.Length);
        Assert.Equal((byte)P2pPacketType.MediaMicAudioChunk, received[0]);
    }
}
