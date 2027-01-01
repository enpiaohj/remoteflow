using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.Protocol.Vnc;
using Xunit;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.IntegrationTests;

public sealed class MacStreamTests
{
    [Fact]
    public void EmbeddedSwiftAgent_and_ssh_scripts_are_valid_unix_lf()
    {
        var swift = SshMacStreamDeployer.LoadEmbeddedSwiftSource();
        Assert.Contains("ScreenCaptureKit", swift);
        Assert.Contains("VTCompressionSessionCreate", swift);
        Assert.Contains("CGPreflightScreenCaptureAccess", swift);
        Assert.Contains("CGRequestScreenCaptureAccess", swift);
        Assert.Contains("AXIsProcessTrustedWithOptions", swift);
        Assert.Contains("NSApplication.shared", swift);
        Assert.Contains("NSStatusBar.system", swift);
        Assert.Contains("case \"restart\":", swift);
        Assert.Contains("showsCursor = false", swift);
        Assert.Contains("CGSCurrentCursorSeed", swift);
        Assert.Contains("drainCoalescedMove", swift);
        Assert.Contains("LanUdpVideoTransport", swift);
        Assert.Contains("EnableLowLatencyRateControl", swift);
        Assert.Contains("kCMVideoCodecType_HEVC", swift);
        Assert.Contains("kCVImageBufferColorPrimaries_ITU_R_709_2", swift);
        Assert.Contains("viewportMaxW", swift);
        Assert.Contains(MacStreamProtocol.CurrentAgentBuild, swift);
        Assert.Contains("查看运行日志", swift);
        Assert.Contains("停止并退出轻代理", swift);
        Assert.Contains("notifyTakenOverAndStop", swift);
        Assert.Contains("taken_over", swift);
        Assert.Contains("reconcileModifiers", swift);
        Assert.Contains("mods_reset", swift);
        Assert.Contains("NWListener", swift);
        Assert.Contains("MacAgentSelfUpdater", swift);
        Assert.Contains("检查更新…", swift);
        Assert.Contains("mac-p2p.json", swift);

        var p2pSwift = SshMacStreamDeployer.LoadEmbeddedP2pSwiftSource();
        Assert.Contains("kDarwinIpv6BoundIf", p2pSwift);
        Assert.Contains("createBoundDualStackSocket", p2pSwift);
        Assert.Contains("162.159.207.0", p2pSwift);

        var iconB64 = SshMacStreamDeployer.LoadEmbeddedIconBase64();
        Assert.False(string.IsNullOrWhiteSpace(iconB64));

        var probe = SshMacStreamDeployer.BuildProbeScript();
        var deploy = SshMacStreamDeployer.BuildDeployScript(15900, "token-secret", "p12-pass", "mac.local", "DNS:mac.local", swift, iconB64);
        var standalone = SshMacStreamDeployer.BuildStandaloneInstallerCommandScript();
        var adopt = SshMacStreamDeployer.BuildAdoptScript();
        var restart = SshMacStreamDeployer.BuildRestartScript();
        var uninstall = SshMacStreamDeployer.BuildUninstallScript();

        Assert.DoesNotContain('\r', probe);
        Assert.DoesNotContain('\r', deploy);
        Assert.DoesNotContain('\r', standalone);
        Assert.DoesNotContain('\r', adopt);
        Assert.DoesNotContain('\r', restart);
        Assert.DoesNotContain('\r', uninstall);
        Assert.StartsWith("#!/bin/sh\n", standalone, StringComparison.Ordinal);
        Assert.Contains("--non-interactive", standalone);
        Assert.Contains(MacStreamProtocol.CurrentAgentBuild, standalone);
        Assert.Contains("RemoteFlowMacP2pHost.swift", standalone);
        Assert.Contains("mac-p2p.json", standalone);
        Assert.Contains("openssl rand -hex 24", standalone);
        Assert.Contains("EXISTING_PORT=", standalone);
        Assert.Contains("RF_MAC_CFG_BEGIN", deploy);
        Assert.Contains("RF_MAC_CFG_BEGIN", adopt);
        Assert.Contains("RF_MAC_CERT_BEGIN", adopt);
        Assert.Contains("grep -q '\"authToken\"' \"$CFG_PATH\"", deploy);
        Assert.Contains("/Applications/RemoteFlowAgent.app", deploy);
        Assert.Contains("CFBundleIconFile", deploy);
        Assert.Contains("AppIcon.icns", deploy);
        Assert.Contains("chmod 0755 \"$APP_DIR\" \"$APP_DIR/Contents\" \"$MACOS_DIR\" \"$RES_DIR\" \"$BIN_PATH\"", deploy);
        Assert.Contains("chmod 0644 \"$APP_DIR/Contents/Info.plist\"", deploy);
        Assert.Contains("LSMinimumSystemVersion", deploy);
        Assert.Contains("lsregister", deploy);
        Assert.Contains("launchctl kickstart -k", restart);
        Assert.Contains("chmod 0600 \"$CFG_PATH\"", deploy);
        Assert.Contains("<key>LimitLoadToSessionType</key><string>Aqua</string>", deploy);
        Assert.Contains("cn.remoteflow.mac-agent", deploy);
        Assert.Contains("cn.remoteflow.mac-agent", uninstall);
    }

    [Fact]
    public void ParseStatus_parses_macos_apple_silicon_and_tcc_permissions()
    {
        const string output = """
            ===RF_MAC_STATUS_BEGIN===
            os=macOS 15.3.1
            arch=arm64
            swiftc=1
            installed=1
            running=1
            port=15900
            screen=0
            access=1
            ===RF_MAC_STATUS_END===
            """;

        var status = SshMacStreamDeployer.ParseStatus(output);

        Assert.Equal("macOS 15.3.1", status.OsVersion);
        Assert.True(status.IsAppleSilicon);
        Assert.True(status.HasSwiftCompiler);
        Assert.True(status.AgentInstalled);
        Assert.True(status.AgentRunning);
        Assert.Equal(15900, status.ListenPort);
        Assert.False(status.ScreenRecordingGranted);
        Assert.True(status.AccessibilityGranted);
        Assert.Contains("待授权屏幕录制", status.Summary);
        Assert.Contains("辅助功能已授权", status.Summary);
    }

    [Fact]
    public async Task MacStreamSession_framing_and_pinned_certificate_validation()
    {
        var payload = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x4D, 0x00, 0x2A };
        var frame = new byte[13 + payload.Length];
        frame[0] = 0x02;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(5, 8), 123456789L);
        payload.CopyTo(frame.AsSpan(13));

        using var ms = new MemoryStream(frame);
        var (type, tsUs, readPayload) = await MacStreamSession.ReadPacketAsync(ms, CancellationToken.None);
        Assert.Equal((byte)0x02, type);
        Assert.Equal(123456789L, tsUs);
        Assert.Equal(payload, readPayload);

        using var ecdsa1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert1 = new CertificateRequest("CN=remoteflow-mac.internal", ecdsa1, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        using var ecdsa2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert2 = new CertificateRequest("CN=other.internal", ecdsa2, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

        var fp1 = SshMacStreamDeployer.ComputeCertFingerprintSha256(cert1.ExportCertificatePem());
        Assert.True(MacStreamSession.ValidatePinnedCertificate(cert1, fp1));
        Assert.False(MacStreamSession.ValidatePinnedCertificate(cert2, fp1));
        Assert.False(MacStreamSession.ValidatePinnedCertificate(null, fp1));
    }

    [Fact]
    public void VncConnectionProvider_dispatches_mac_stream_vs_standard_vnc()
    {
        var secrets = new StubMacStreamSecretStore();
        var provider = new VncConnectionProvider(NullLoggerFactory.Instance, vmware: null, macStreamSecrets: secrets);

        var profile = new ConnectionProfile
        {
            Name = "MacBook Air",
            Host = "10.0.0.50",
            Port = 5900,
            Protocol = ProtocolType.Vnc,
        };
        profile.Vnc.MacStream.Enabled = true;
        profile.Vnc.MacStream.StreamPort = 15900;
        profile.Vnc.MacStream.TlsFingerprintSha256 = new string('A', 64);

        var fast = provider.CreateSession(new SessionRequest { Profile = profile, Kind = SessionKind.Default });
        Assert.IsType<MacStreamSession>(fast);

        var fallback = provider.CreateSession(new SessionRequest { Profile = profile, Kind = SessionKind.StandardVnc });
        Assert.IsType<VncSession>(fallback);

        profile.Vnc.MacStream.Enabled = false;
        var paused = provider.CreateSession(new SessionRequest { Profile = profile, Kind = SessionKind.Default });
        Assert.IsType<VncSession>(paused);
    }

    [Fact]
    public async Task MacStream_client_fps_cap_preserves_profile_and_auto_mode()
    {
        var profile = new ConnectionProfile { Name = "Mac", Host = "localhost", Protocol = ProtocolType.Vnc };
        await using var session = new MacStreamSession(
            new SessionRequest { Profile = profile, Kind = SessionKind.Default }, null, NullLoggerFactory.Instance);

        Assert.Equal(0, session.RequestedFps);
        session.ClientMaxFps = 60;
        Assert.Equal(60, session.RequestedFps);
        Assert.Equal(0, profile.Vnc.MacStream.TargetFps);
        await session.SetRefreshRateAsync(120);
        Assert.Equal(60, session.RequestedFps);
        Assert.Equal(120, profile.Vnc.MacStream.TargetFps);
        session.ClientMaxFps = 0;
        Assert.Equal(120, session.RequestedFps);
    }

    [Fact]
    public async Task MacStreamLoopbackBridge_forwards_binary_frame_and_rejects_bad_nonce()
    {
        await using var bridge = new MacStreamLoopbackBridge();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedCtrl = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Start(
            onClientConnected: () => connected.TrySetResult(),
            onControlText: json => { receivedCtrl.TrySetResult(json); return Task.CompletedTask; });

        // 错误 nonce 路径应被拒绝。
        using (var badWs = new ClientWebSocket())
        {
            await Assert.ThrowsAsync<WebSocketException>(() =>
                badWs.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.Port}/wrong-nonce"), CancellationToken.None));
        }

        // 正确 nonce 路径应能零拷贝收到带 9 字节头的 H.264 帧，并支持低延迟双向键鼠控制文本帧。
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(bridge.WebSocketUrl), CancellationToken.None);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var nalu = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
        bridge.EnqueueVideoFrame(isKeyFrame: true, timestampUs: 987654321L, nalu);

        var recv = new byte[64];
        var res = await ws.ReceiveAsync(recv, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(WebSocketMessageType.Binary, res.MessageType);
        Assert.Equal(9 + nalu.Length, res.Count);
        Assert.Equal((byte)1, recv[0]);
        Assert.Equal(987654321L, BinaryPrimitives.ReadInt64BigEndian(recv.AsSpan(1, 8)));
        Assert.Equal(nalu, recv.AsSpan(9, nalu.Length).ToArray());

        var ctrlBytes = System.Text.Encoding.UTF8.GetBytes("{\"t\":\"mouse\",\"a\":\"move\",\"x\":0.5,\"y\":0.5}");
        await ws.SendAsync(ctrlBytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        var gotCtrl = await receivedCtrl.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("{\"t\":\"mouse\",\"a\":\"move\",\"x\":0.5,\"y\":0.5}", gotCtrl);
    }

    [Fact]
    public void LanAddressDetection_and_UdpFecFrameAssembler_recover_single_dropped_shard()
    {
        Assert.True(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("192.168.1.50")));
        Assert.True(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("10.0.0.5")));
        Assert.True(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("172.16.1.2")));
        Assert.True(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("127.0.0.1")));
        Assert.False(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(MacStreamLanUdpReceiver.IsLanAddress(IPAddress.Parse("1.1.1.1")));

        // 构造 3 个分片（最后一个分片较短）+ 1 个 XOR 奇偶校验分片；模拟丢弃第 3 个短分片，验证 XOR 完整恢复。
        var original = new byte[1280 * 2 + 373];
        RandomNumberGenerator.Fill(original);

        static byte[] BuildShard(byte type, byte flags, uint fid, ushort idx, ushort cnt, long ts, ushort origOrXorLen, ReadOnlySpan<byte> body)
        {
            var buf = new byte[20 + body.Length];
            buf[0] = type;
            buf[1] = flags;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2, 4), fid);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), idx);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), cnt);
            BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(10, 8), ts);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), origOrXorLen);
            body.CopyTo(buf.AsSpan(20));
            return buf;
        }

        var s0 = original.AsSpan(0, 1280);
        var s1 = original.AsSpan(1280, 1280);
        var s2 = original.AsSpan(2560, 373);
        var parity = new byte[1280];
        for (int i = 0; i < 1280; i++) parity[i] = (byte)(s0[i] ^ s1[i]);
        for (int i = 0; i < 373; i++) parity[i] ^= s2[i];
        ushort xorLen = (ushort)(1280 ^ 1280 ^ 373);

        var assembler = new MacStreamUdpFrameAssembler();
        var r0 = assembler.Ingest(BuildShard(0x20, 0x03, 42, 0, 3, 111222L, 1280, s0));
        Assert.Null(r0.CompletedFrame);
        var r1 = assembler.Ingest(BuildShard(0x20, 0x03, 42, 1, 3, 111222L, 1280, s1));
        Assert.Null(r1.CompletedFrame);
        // 跳过 s2（模拟 Wi-Fi 丢包），直接投递 XOR FEC 分片！
        var rFec = assembler.Ingest(BuildShard(0x21, 0x03, 42, 3, 3, 111222L, xorLen, parity));
        Assert.NotNull(rFec.CompletedFrame);
        Assert.True(rFec.CompletedFrame!.Value.IsKey);
        Assert.True(rFec.CompletedFrame!.Value.IsHevc);
        Assert.Equal(111222L, rFec.CompletedFrame!.Value.TimestampUs);
        Assert.Equal(original, rFec.CompletedFrame!.Value.Payload);
    }

    [Fact]
    public void MacStreamUdpFrameAssembler_recovers_multi_packet_burst_loss_via_interleaved_group_fec_0x22()
    {
        var assembler = new MacStreamUdpFrameAssembler();
        // 16 片大帧（模拟 M6 / Retina HEVC 关键帧），按 4 组交错 XOR FEC（0x22），连续丢 2 片（分属不同组）也能 0ms 瞬时恢复。
        const int dataCount = 16;
        const int parityCount = 4;
        var shards = new byte[dataCount][];
        for (int i = 0; i < dataCount; i++)
        {
            shards[i] = new byte[i == dataCount - 1 ? 17 : 32];
            for (int b = 0; b < shards[i].Length; b++)
                shards[i][b] = (byte)((i * 37 + b * 13 + 7) & 0xFF);
        }
        var expected = shards.SelectMany(x => x).ToArray();

        static byte[] BuildDataShard(uint fid, ushort idx, ushort cnt, long ts, byte[] body)
        {
            var buf = new byte[20 + body.Length];
            buf[0] = 0x20;
            buf[1] = 0x03; // key + hevc
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2, 4), fid);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), idx);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), cnt);
            BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(10, 8), ts);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), (ushort)body.Length);
            body.CopyTo(buf.AsSpan(20));
            return buf;
        }

        static byte[] BuildInterleavedFec(uint fid, byte groupIdx, byte pCount, ushort cnt, long ts, ushort xorLen, byte[] parity)
        {
            var buf = new byte[20 + parity.Length];
            buf[0] = 0x22;
            buf[1] = 0x03;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2, 4), fid);
            buf[6] = groupIdx;
            buf[7] = pCount;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), cnt);
            BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(10, 8), ts);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), xorLen);
            parity.CopyTo(buf.AsSpan(20));
            return buf;
        }

        // 故意连续丢弃 idx=5 (group 1) 和 idx=15 (group 3，末片且短于满片)
        for (int i = 0; i < dataCount; i++)
        {
            if (i is 5 or 15) continue;
            var r = assembler.Ingest(BuildDataShard(99, (ushort)i, dataCount, 888999L, shards[i]));
            Assert.Null(r.CompletedFrame);
        }

        UdpIngestResult lastRes = default;
        for (int g = 0; g < parityCount; g++)
        {
            int maxLen = 0;
            ushort xorLen = 0;
            for (int i = g; i < dataCount; i += parityCount)
            {
                if (shards[i].Length > maxLen) maxLen = shards[i].Length;
                xorLen ^= (ushort)shards[i].Length;
            }
            var parity = new byte[maxLen];
            for (int i = g; i < dataCount; i += parityCount)
                for (int b = 0; b < shards[i].Length; b++)
                    parity[b] ^= shards[i][b];

            lastRes = assembler.Ingest(BuildInterleavedFec(99, (byte)g, parityCount, dataCount, 888999L, xorLen, parity));
        }

        Assert.NotNull(lastRes.CompletedFrame);
        Assert.True(lastRes.CompletedFrame!.Value.IsKey);
        Assert.True(lastRes.CompletedFrame!.Value.IsHevc);
        Assert.Equal(expected, lastRes.CompletedFrame!.Value.Payload);
        Assert.Equal(2, assembler.FecRecoveredCount);
    }

    [Fact]
    public async Task MacStreamLanUdpReceiver_completes_encrypted_probe_and_delivers_video_frame()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x11223344u;
        using var mockServer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int serverPort = ((IPEndPoint)mockServer.Client.LocalEndPoint!).Port;

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var receiver = new MacStreamLanUdpReceiver(
            IPAddress.Loopback,
            serverPort,
            sid,
            key,
            onUdpActivated: () => activated.TrySetResult(),
            onVideoFrame: (isKey, isHevc, ts, data) => frameTcs.TrySetResult(data),
            onFrameLost: () => { });
        receiver.Start();

        // 模拟 Mac 端收到 0x10 探测包并回发 0x11 ACK + 一帧加密视频分片
        var probe = await mockServer.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(probe.Buffer.Length >= 33);

        var ackDatagram = MacStreamLanUdpReceiver.EncryptDatagram(sid, key, "SDV1"u8, 1, [0x11]);
        await mockServer.SendAsync(ackDatagram, probe.RemoteEndPoint);
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var nalu = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x40, 0x01, 0x0C };
        var shardPlain = new byte[20 + nalu.Length];
        shardPlain[0] = 0x20;
        shardPlain[1] = 0x03; // key + hevc
        BinaryPrimitives.WriteUInt32BigEndian(shardPlain.AsSpan(2, 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(shardPlain.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(shardPlain.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteInt64BigEndian(shardPlain.AsSpan(10, 8), 555666L);
        BinaryPrimitives.WriteUInt16BigEndian(shardPlain.AsSpan(18, 2), (ushort)nalu.Length);
        nalu.CopyTo(shardPlain.AsSpan(20));

        var videoDatagram = MacStreamLanUdpReceiver.EncryptDatagram(sid, key, "SDV1"u8, 2, shardPlain);
        await mockServer.SendAsync(videoDatagram, probe.RemoteEndPoint);

        var received = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(nalu, received);

        // 验证内网加密 UDP 控制快通道（0x30 + mouse move JSON）可端到端加密送达并解密。
        Assert.True(receiver.TrySendControlMove("{\"t\":\"mouse\",\"a\":\"move\",\"x\":0.25,\"y\":0.75}"));
        var ctrlDatagram = await mockServer.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ctrlDatagram.Buffer.Length > 33);
        Assert.Equal(sid, BinaryPrimitives.ReadUInt32BigEndian(ctrlDatagram.Buffer.AsSpan(0, 4)));
        var ctLen = ctrlDatagram.Buffer.Length - 32;
        var plain = new byte[ctLen];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(
                ctrlDatagram.Buffer.AsSpan(4, 12),
                ctrlDatagram.Buffer.AsSpan(16, ctLen),
                ctrlDatagram.Buffer.AsSpan(ctrlDatagram.Buffer.Length - 16, 16),
                plain,
                ctrlDatagram.Buffer.AsSpan(0, 4));
        }
        Assert.Equal((byte)0x30, plain[0]);
        Assert.Equal("{\"t\":\"mouse\",\"a\":\"move\",\"x\":0.25,\"y\":0.75}", System.Text.Encoding.UTF8.GetString(plain, 1, ctLen - 1));
    }

    [Fact]
    public void ParseConfigBlock_extracts_existing_port_and_token_for_adopt()
    {
        const string output = """
            ===RF_MAC_CFG_BEGIN===
            {"listenPort":16900,"authToken":"existing-secret-token-xyz","pkcs12Path":"/tmp/a.p12","pkcs12Password":"pw"}
            ===RF_MAC_CFG_END===
            """;

        var (port, token) = SshMacStreamDeployer.ParseConfigBlock(output, 15900, "fallback");
        Assert.Equal(16900, port);
        Assert.Equal("existing-secret-token-xyz", token);

        var (fbPort, fbToken) = SshMacStreamDeployer.ParseConfigBlock("no config block", 15900, "fallback");
        Assert.Equal(15900, fbPort);
        Assert.Equal("fallback", fbToken);
    }

    [Fact]
    public async Task MacStreamSecretSyncSource_roundtrips_and_zeroes_plaintext()
    {
        var macProfile = new ConnectionProfile
        {
            Name = "MacBook Air",
            Host = "10.0.0.50",
            Port = 5900,
            Protocol = ProtocolType.Vnc,
        };
        macProfile.Vnc.MacStream.StreamPort = 15900;
        macProfile.Vnc.MacStream.TlsFingerprintSha256 = new string('B', 64);

        var otherProfile = new ConnectionProfile
        {
            Name = "Linux VNC",
            Host = "10.0.0.51",
            Port = 5900,
            Protocol = ProtocolType.Vnc,
        };

        var repo = new InMemoryConnectionRepo([macProfile, otherProfile]);
        var storeA = new InMemoryMacStreamSecretStore();
        await storeA.SaveAsync(macProfile.Id, new MacStreamSecret("shared-mac-token-42"));

        var sourceA = new MacStreamSecretSyncSource(repo, storeA);
        var ids = await sourceA.ListEntityIdsAsync(SyncEntityTypes.MacStreamSecret);
        Assert.Equal([macProfile.Id.ToString()], ids);

        var plain = await sourceA.GetPlaintextAsync(SyncEntityTypes.MacStreamSecret, macProfile.Id.ToString());
        Assert.NotNull(plain);

        // 模拟另一台电脑拉取并应用密文解密后的 payload。
        var storeB = new InMemoryMacStreamSecretStore();
        var sourceB = new MacStreamSecretSyncSource(repo, storeB);
        var plainCopy = (byte[])plain!.Clone();
        await sourceB.ApplyAsync(SyncEntityTypes.MacStreamSecret, macProfile.Id.ToString(), plainCopy, deleted: false, schemaVersion: 1);

        var loaded = await storeB.LoadAsync(macProfile.Id);
        Assert.Equal("shared-mac-token-42", loaded?.AuthToken);
        Assert.All(plainCopy, b => Assert.Equal((byte)0, b));

        // 删除同步应清除本机令牌。
        await sourceB.ApplyAsync(SyncEntityTypes.MacStreamSecret, macProfile.Id.ToString(), null, deleted: true, schemaVersion: 1);
        Assert.Null(await storeB.LoadAsync(macProfile.Id));
    }

    [Fact]
    public void ClipboardFileBatchReceiver_roundtrips_multi_file_batch_and_sanitizes_paths()
    {
        var staging = Path.Combine(Path.GetTempPath(), "rf-clip-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var receiver = new ClipboardFileBatchReceiver(staging);
            Assert.True(receiver.Begin("batch1", "f0", "../../evil/report.txt", 5, batchCount: 2));
            Assert.True(receiver.AppendChunk("f0", Convert.ToBase64String("hello"u8.ToArray())));
            Assert.Null(receiver.End("batch1", "f0"));

            Assert.True(receiver.Begin("batch1", "f1", "notes.md", 5, batchCount: 2));
            Assert.True(receiver.AppendChunk("f1", Convert.ToBase64String("world"u8.ToArray())));
            var done = receiver.End("batch1", "f1");

            Assert.NotNull(done);
            Assert.Equal(2, done!.Count);
            Assert.Equal("report.txt", Path.GetFileName(done[0]));
            Assert.StartsWith(Path.GetFullPath(staging), Path.GetFullPath(done[0]), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("hello", File.ReadAllText(done[0]));
            Assert.Equal("world", File.ReadAllText(done[1]));
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClipboardFileBatchReceiver_rejects_truncated_file_on_size_mismatch()
    {
        var staging = Path.Combine(Path.GetTempPath(), "rf-clip-trunc-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var receiver = new ClipboardFileBatchReceiver(staging);
            Assert.True(receiver.Begin("batch-bad", "f0", "demo.bin", expectedSize: 10, batchCount: 1));
            Assert.True(receiver.AppendChunk("f0", Convert.ToBase64String("12345"u8.ToArray())));
            var notices = new List<string>();
            receiver.ProgressChanged += notices.Add;
            var done = receiver.End("batch-bad", "f0");

            Assert.Null(done);
            Assert.Contains(notices, m => m.Contains("不完整", StringComparison.Ordinal));
            var batchDir = Path.Combine(staging, "batch-bad");
            Assert.Empty(Directory.GetFiles(batchDir));
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClipboardFile_filters_out_third_party_remote_placeholder_files()
    {
        var staging = Path.Combine(Path.GetTempPath(), "rf-clip-uu-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(ClipboardFileSender.IsIgnoredClipboardPlaceholderName(".uuremote_aeaww246591946631779", 0));
            Assert.True(ClipboardFileSender.IsIgnoredClipboardPlaceholderPath(
                "/Users/demo/Library/Application Support/com.netease.uuremote.server/Clipboard/.uuremote_aeaww246591946631779", 0));
            Assert.False(ClipboardFileSender.IsIgnoredClipboardPlaceholderPath("/Users/demo/Desktop/RemoteFlow.exe", 221_000_000));

            using var receiver = new ClipboardFileBatchReceiver(staging);
            Assert.False(receiver.Begin("batch-uu", "f0", ".uuremote_aeaww246591946631779", expectedSize: 0, batchCount: 1));
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClipboardFileStreamCodec_roundtrips_binary_file_without_base64()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "rf-clip-bin-" + Guid.NewGuid().ToString("N"));
        var stagingDir = Path.Combine(workDir, "recv");
        Directory.CreateDirectory(workDir);
        try
        {
            var srcPath = Path.Combine(workDir, "sample-large.bin");
            var payload = new byte[150 * 1024 + 137];
            new Random(42).NextBytes(payload);
            await File.WriteAllBytesAsync(srcPath, payload);

            using var pipe = new MemoryStream();
            using var writeLock = new SemaphoreSlim(1, 1);
            var notices = new List<string>();
            await ClipboardFileStreamCodec.SendFilesBinaryAsync([srcPath], pipe, writeLock, notices.Add);

            Assert.Contains(notices, m => m.Contains("sample-large.bin", StringComparison.Ordinal));
            pipe.Position = 0;

            using var receiver = new ClipboardFileBatchReceiver(stagingDir);
            IReadOnlyList<string>? completed = null;
            int rawFrames = 0;
            while (true)
            {
                var frame = await ClipboardFileStreamCodec.ReadFrameAsync(pipe, CancellationToken.None);
                if (frame is null) break;
                var (frameType, framePayload) = frame.Value;
                if (frameType == ClipboardFileStreamCodec.FrameRawChunk)
                {
                    rawFrames++;
                    Assert.True(ClipboardFileStreamCodec.TryParseRawChunkPayload(framePayload, out var fid, out var data));
                    Assert.True(receiver.AppendRawChunk(fid, data));
                }
                else if (frameType == ClipboardFileStreamCodec.FrameJson)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(framePayload);
                    var root = doc.RootElement;
                    var t = root.GetProperty("t").GetString();
                    if (t == "clip_file_begin")
                    {
                        Assert.True(receiver.Begin(
                            root.GetProperty("batch").GetString()!,
                            root.GetProperty("id").GetString()!,
                            root.GetProperty("name").GetString()!,
                            root.GetProperty("size").GetInt64(),
                            root.GetProperty("count").GetInt32()));
                    }
                    else if (t == "clip_file_end")
                    {
                        completed = receiver.End(root.GetProperty("batch").GetString()!, root.GetProperty("id").GetString()!);
                    }
                }
            }

            Assert.True(rawFrames >= 3);
            Assert.NotNull(completed);
            Assert.Single(completed!);
            Assert.Equal(payload, await File.ReadAllBytesAsync(completed![0]));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClipboardFile_detects_remoteflow_staging_paths_and_decoder_mode_defaults()
    {
        Assert.True(ClipboardFileSender.IsRemoteFlowStagingPath(@"C:\Users\Demo\AppData\Local\Temp\RemoteFlowClipboard\abc123\installer.exe"));
        Assert.True(ClipboardFileSender.IsRemoteFlowStagingPath("/var/folders/xx/T/RemoteFlowClipboard/abc123/installer.exe"));
        Assert.False(ClipboardFileSender.IsRemoteFlowStagingPath(@"C:\Users\Demo\Desktop\installer.exe"));

        Assert.Equal("auto", StreamDecoderRuntime.ToWireMode(StreamDecoderMode.Auto));
        Assert.Equal("compatible", StreamDecoderRuntime.ToWireMode(StreamDecoderMode.Compatible));
        Assert.Equal("software", StreamDecoderRuntime.ToWireMode(StreamDecoderMode.ForceSoftware));
        Assert.Equal(StreamDecoderMode.Auto, new AppSettings().StreamDecoderMode);
    }

    [Fact]
    public void Video_decoder_and_mac_host_include_gpu_compatibility_and_binary_file_stream()
    {
        var root = FindRepoRoot();
        var workerJs = File.ReadAllText(Path.Combine(root, "src", "RemoteFlow.App", "Assets", "MacStream", "decoder-worker.js"));
        Assert.Contains("hardwareAcceleration: 'prefer-software'", workerJs, StringComparison.Ordinal);
        Assert.Contains("webglcontextlost", workerJs, StringComparison.Ordinal);
        Assert.Contains("webglcontextrestored", workerJs, StringComparison.Ordinal);

        var playerJs = File.ReadAllText(Path.Combine(root, "src", "RemoteFlow.App", "Assets", "MacStream", "player.js"));
        Assert.Contains("webglcontextlost", playerJs, StringComparison.Ordinal);
        Assert.Contains("decoderMode", playerJs, StringComparison.Ordinal);
        Assert.DoesNotContain("edgeCov", playerJs, StringComparison.Ordinal);
        Assert.Contains("setTimeout(flushPatchBatchAtomically, 180)", playerJs, StringComparison.Ordinal);

        var mfEncoder = File.ReadAllText(Path.Combine(root, "src", "RemoteFlow.Infrastructure.Windows", "WinStream", "MediaFoundationH264Encoder.cs"));
        var d3dMsgIdx = mfEncoder.IndexOf("MftMessageSetD3dManager", mfEncoder.IndexOf("ConfigureMft(", StringComparison.Ordinal), StringComparison.Ordinal);
        var setOutIdx = mfEncoder.IndexOf("IMFTransform::SetOutputType", mfEncoder.IndexOf("ConfigureMft(", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(d3dMsgIdx > 0 && setOutIdx > d3dMsgIdx, "MFT_MESSAGE_SET_D3D_MANAGER 必须在 SetOutputType 之前设置以兼容 Intel QSV / AMD AMF");
        Assert.Contains("OrderMftCandidateIndices", mfEncoder, StringComparison.Ordinal);
        Assert.Contains("ComputeVendorQualityVsSpeed", mfEncoder, StringComparison.Ordinal);

        var swiftHost = File.ReadAllText(Path.Combine(root, "native", "mac-stream", "RemoteFlowMacP2pHost.swift"));
        Assert.Contains("macstream-file", swiftHost, StringComparison.Ordinal);
        Assert.Contains("appendRawChunk", swiftHost, StringComparison.Ordinal);
        Assert.Contains("12_000_000_000", swiftHost, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RemoteFlow.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("未找到 RemoteFlow.slnx 仓库根目录。");
    }

    private sealed class StubMacStreamSecretStore : IMacStreamSecretStore
    {
        public Task SaveAsync(Guid connectionId, MacStreamSecret secret, CancellationToken ct = default) => Task.CompletedTask;
        public Task<MacStreamSecret?> LoadAsync(Guid connectionId, CancellationToken ct = default) => Task.FromResult<MacStreamSecret?>(new("tok"));
        public Task DeleteAsync(Guid connectionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class InMemoryMacStreamSecretStore : IMacStreamSecretStore
    {
        private readonly Dictionary<Guid, MacStreamSecret> _map = [];
        public Task SaveAsync(Guid connectionId, MacStreamSecret secret, CancellationToken ct = default) { _map[connectionId] = secret; return Task.CompletedTask; }
        public Task<MacStreamSecret?> LoadAsync(Guid connectionId, CancellationToken ct = default) => Task.FromResult(_map.GetValueOrDefault(connectionId));
        public Task DeleteAsync(Guid connectionId, CancellationToken ct = default) { _map.Remove(connectionId); return Task.CompletedTask; }
    }

    private sealed class InMemoryConnectionRepo(IReadOnlyList<ConnectionProfile> items) : IConnectionRepository
    {
        public Task<IReadOnlyList<ConnectionProfile>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(items);
        public Task<ConnectionProfile?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(items.FirstOrDefault(x => x.Id == id));
        public Task AddAsync(ConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(ConnectionProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateLastConnectedAtAsync(Guid id, DateTimeOffset timestamp, CancellationToken ct = default) => Task.CompletedTask;
        public Task TouchLastConnectedAsync(Guid id, DateTimeOffset timestamp, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(items.Count);
        public Task<int> CountByGroupAsync(Guid groupId, CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyList<ConnectionProfile>> GetByGroupAsync(Guid? groupId, CancellationToken ct = default) => Task.FromResult(items);
        public Task<IReadOnlyList<ConnectionProfile>> GetFavoritesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ConnectionProfile>>([]);
        public Task<IReadOnlyList<ConnectionProfile>> GetRecentAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ConnectionProfile>>([]);
        public Task<IReadOnlyList<ConnectionProfile>> SearchAsync(string query, CancellationToken ct = default) => Task.FromResult(items);
        public Task<int> CountByCredentialAsync(Guid credentialId, CancellationToken ct = default) => Task.FromResult(0);
    }
}
