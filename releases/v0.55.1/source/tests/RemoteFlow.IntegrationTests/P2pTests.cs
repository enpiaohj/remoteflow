using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.P2p;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.P2p;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class P2pTests
{
    [Fact]
    public void StunClient_parses_xor_mapped_ipv4_and_ipv6_responses()
    {
        var req = StunClient.BuildBindingRequest(out var txId);
        Assert.Equal(20, req.Length);

        // 构造 IPv4 XOR-MAPPED-ADDRESS 响应（203.0.113.42:44812）
        var respV4 = BuildMockStunXorResponse(txId, IPAddress.Parse("203.0.113.42"), 44812);
        Assert.True(StunClient.TryParseBindingResponse(respV4, txId, out var epV4));
        Assert.Equal(IPAddress.Parse("203.0.113.42"), epV4!.Address);
        Assert.Equal(44812, epV4.Port);

        // 篡改 Transaction ID 必须被拒绝
        var wrongTx = (byte[])txId.Clone();
        wrongTx[0] ^= 0xFF;
        Assert.False(StunClient.TryParseBindingResponse(respV4, wrongTx, out _));

        // 构造 IPv6 XOR-MAPPED-ADDRESS 响应
        var v6 = IPAddress.Parse("2001:db8::1234");
        var respV6 = BuildMockStunXorResponse(txId, v6, 51234);
        Assert.True(StunClient.TryParseBindingResponse(respV6, txId, out var epV6));
        Assert.Equal(v6, epV6!.Address);
        Assert.Equal(51234, epV6.Port);
    }

    [Fact]
    public async Task StunClient_ProbeNatAsync_distinguishes_cone_and_symmetric_nat()
    {
        // 用两台本机模拟 STUN 服务器：返回不同端口 → Symmetric（并计算精确步长），返回相同端口 → Cone。
        using var stun1 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var stun2 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ep1 = (IPEndPoint)stun1.Client.LocalEndPoint!;
        var ep2 = (IPEndPoint)stun2.Client.LocalEndPoint!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        static Task RunMockStun(UdpClient server, IPAddress fakeIp, int fakePort, CancellationToken ct) =>
            Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    UdpReceiveResult recv;
                    try { recv = await server.ReceiveAsync(ct); }
                    catch { break; }
                    if (recv.Buffer.Length < 20) continue;
                    var txId = recv.Buffer.AsSpan(8, 12).ToArray();
                    var resp = BuildMockStunXorResponse(txId, fakeIp, fakePort);
                    await server.SendAsync(resp, recv.RemoteEndPoint, ct);
                }
            }, ct);

        var t1 = RunMockStun(stun1, IPAddress.Parse("198.51.100.10"), 41000, cts.Token);
        var t2 = RunMockStun(stun2, IPAddress.Parse("198.51.100.10"), 41004, cts.Token);

        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var sym = await StunClient.ProbeNatAsync(sock, [ep1, ep2], perServerTimeout: TimeSpan.FromSeconds(2), ct: cts.Token);
        Assert.Equal(P2pNatType.Symmetric, sym.NatType);
        Assert.Equal("198.51.100.10", sym.MappedAddress);
        Assert.Equal(41000, sym.MappedPort);
        Assert.Equal(41004, sym.AlternatePort);
        Assert.Equal(4, sym.PortStride);

        // 回归验证：DualMode IPv6 套接字 + IPv4-mapped IPv6 STUN 端点不得触发 IPAddress.Parse 异常。
        using var dualSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var mappedEp1 = new IPEndPoint(ep1.Address.MapToIPv6(), ep1.Port);
        var mappedEp2 = new IPEndPoint(ep2.Address.MapToIPv6(), ep2.Port);
        var dualSym = await StunClient.ProbeNatAsync(dualSock, [mappedEp1, mappedEp2], perServerTimeout: TimeSpan.FromSeconds(2), ct: cts.Token);
        Assert.Equal(P2pNatType.Symmetric, dualSym.NatType);
        Assert.Equal("198.51.100.10", dualSym.MappedAddress);
        Assert.Equal(4, dualSym.PortStride);

        cts.Cancel();
        try { await Task.WhenAll(t1, t2); } catch { }
    }

    [Fact]
    public void P2pPacketCipher_enforces_aead_anti_replay_and_relay_wrapping()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0xCAFEBABEu;
        using var ctrl = new P2pPacketCipher(sid, key, isController: true);
        using var host = new P2pPacketCipher(sid, key, isController: false);

        var pkt1 = ctrl.Encrypt("hello-1"u8);
        var pkt2 = ctrl.Encrypt("hello-2"u8);
        var pkt3 = ctrl.Encrypt("hello-3"u8);

        // 乱序收包允许通过
        Assert.True(host.TryDecrypt(pkt3, out var p3));
        Assert.Equal("hello-3"u8.ToArray(), p3);
        Assert.True(host.TryDecrypt(pkt1, out var p1));
        Assert.Equal("hello-1"u8.ToArray(), p1);

        // 重放同一包必须被拒绝
        Assert.False(host.TryDecrypt(pkt1, out _));
        Assert.False(host.TryDecrypt(pkt3, out _));

        // 篡改密文必须被拒绝
        var tampered = (byte[])pkt2.Clone();
        tampered[^1] ^= 0x01;
        Assert.False(host.TryDecrypt(tampered, out _));

        // 原包未污染窗口，仍可正常解密
        Assert.True(host.TryDecrypt(pkt2, out var p2));
        Assert.Equal("hello-2"u8.ToArray(), p2);

        // 自有中继外层封包解包校验
        var wrapped = P2pPacketCipher.WrapRelayPacket(sid, "relay-secret"u8, pkt2);
        Assert.True(P2pPacketCipher.TryUnwrapRelayPacket(wrapped, sid, out var inner));
        Assert.Equal(pkt2, inner.ToArray());
        Assert.False(P2pPacketCipher.TryUnwrapRelayPacket(wrapped, sid + 1, out _));
    }

    [Fact]
    public void P2pSignalCipher_encrypts_with_vault_e2ee_and_rejects_aad_mismatch()
    {
        var userId = Guid.NewGuid();
        var fromDev = Guid.NewGuid();
        var toDev = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        using var vault = new VaultSession(RandomNumberGenerator.GetBytes(32));

        var payload = new P2pSignalPayload(
            Service: P2pServiceWhitelist.Rdp,
            UdpSessionId: 123456u,
            SessionKeyBase64: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            NatType: P2pNatType.PortRestrictedCone,
            Candidates: [new P2pCandidate(P2pCandidateType.Lan, "10.0.0.10", 55000, 100)],
            Relay: new P2pRelayOffer("relay.example.com", 15910, "tok-1"));

        var (nonce, ct) = P2pSignalCipher.Encrypt(
            vault, userId, "remoteflow", keyVersion: 1,
            fromDev, toDev, sessionId, P2pSignalKind.Offer, payload);

        var signal = new P2pEncryptedSignal(
            "s_1", fromDev, toDev, sessionId, P2pSignalKind.Offer, 1, nonce, ct, DateTimeOffset.UtcNow);

        var decrypted = P2pSignalCipher.Decrypt(vault, userId, "remoteflow", signal);
        Assert.Equal(payload.Service, decrypted.Service);
        Assert.Equal(payload.UdpSessionId, decrypted.UdpSessionId);
        Assert.Equal(payload.SessionKeyBase64, decrypted.SessionKeyBase64);
        Assert.Single(decrypted.Candidates);
        Assert.Equal("relay.example.com", decrypted.Relay?.Host);

        // 篡改信令方向/会话类型（AAD 绑定）必须解密失败
        var forged = signal with { Kind = P2pSignalKind.Answer };
        Assert.ThrowsAny<CryptographicException>(() =>
        {
            _ = P2pSignalCipher.Decrypt(vault, userId, "remoteflow", forged);
        });
    }

    [Fact]
    public async Task P2pEndToEnd_hole_punch_and_reliable_session_route_transfer_256kb_and_enforce_whitelist()
    {
        // 1. 启动被控端本地模拟 TCP Echo 服务（代替 RDP/SSH 本地端口）
        var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var echoTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await echoListener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var s = client.GetStream())
                    {
                        var buf = new byte[16 * 1024];
                        int n;
                        while ((n = await s.ReadAsync(buf, cts.Token)) > 0)
                            await s.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    }
                });
            }
        });

        try
        {
            // 2. 创建控制端与被控端的双栈 UDP 套接字并并发完成加密打洞
            var sockCtrl = P2pCandidateGatherer.CreateDualStackUdpSocket();
            var sockHost = P2pCandidateGatherer.CreateDualStackUdpSocket();
            var portCtrl = ((IPEndPoint)sockCtrl.LocalEndPoint!).Port;
            var portHost = ((IPEndPoint)sockHost.LocalEndPoint!).Port;

            var sessionKey = RandomNumberGenerator.GetBytes(32);
            const uint udpSid = 0x55AA1234u;
            var cipherCtrl = new P2pPacketCipher(udpSid, sessionKey, isController: true);
            var cipherHost = new P2pPacketCipher(udpSid, sessionKey, isController: false);

            var punchCtrlTask = P2pHolePuncher.PunchAsync(
                sockCtrl, cipherCtrl, P2pNatType.PortRestrictedCone, P2pNatType.FullCone,
                [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", portHost, 100)],
                logger: NullLogger.Instance, ct: cts.Token);

            var punchHostTask = P2pHolePuncher.PunchAsync(
                sockHost, cipherHost, P2pNatType.FullCone, P2pNatType.PortRestrictedCone,
                [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", portCtrl, 100)],
                logger: NullLogger.Instance, ct: cts.Token);

            var links = await Task.WhenAll(punchCtrlTask, punchHostTask);
            var linkCtrl = links[0];
            var linkHost = links[1];

            Assert.Equal(P2pTransportMode.LanDirect, linkCtrl.Diagnostics.Mode);
            Assert.Equal(P2pTransportMode.LanDirect, linkHost.Diagnostics.Mode);

            // 3. 在打通的加密 UDP 链路上搭建用户态可靠流复用 + 白名单桥接 + P2pSessionRoute
            var hostBridge = new P2pHostBridge(
                allowedServices: new HashSet<string> { P2pServiceWhitelist.Rdp },
                portOverrides: new Dictionary<string, int> { [P2pServiceWhitelist.Rdp] = echoPort });

            var hostClosedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var hostMux = new P2pReliableMux(
                linkHost, isController: false,
                onIncomingStream: hostBridge.HandleIncomingStreamAsync,
                onClosed: () => hostClosedTcs.TrySetResult(true));

            var ctrlMux = new P2pReliableMux(linkCtrl, isController: true);
            await using var route = new P2pSessionRoute(ctrlMux, P2pServiceWhitelist.Rdp, "P2P 直连测试");

            // 4. 通过 P2pSessionRoute 打开本地回环转发，传输 256 KB 随机数据校验逐字节一致
            var localEp = await route.OpenAsync("remote-win-pc", 3389, cts.Token);
            using var clientTcp = new TcpClient { NoDelay = true };
            await clientTcp.ConnectAsync(localEp.Host, localEp.Port, cts.Token);
            using var netStream = clientTcp.GetStream();

            var sent = RandomNumberGenerator.GetBytes(256 * 1024);
            var received = new byte[sent.Length];

            var writeTask = Task.Run(async () => await netStream.WriteAsync(sent, cts.Token));
            var readTask = Task.Run(async () => await netStream.ReadExactlyAsync(received, cts.Token));
            await Task.WhenAll(writeTask, readTask);

            Assert.Equal(sent, received);

            // 5. 未授权服务（防 SSRF 白名单拦截）应立即被被控端关闭（读到 0 字节 EOF）
            using var forbiddenStream = await ctrlMux.OpenStreamAsync("forbidden-internal", cts.Token);
            var probeBuf = new byte[16];
            var nRead = await forbiddenStream.ReadAsync(probeBuf, cts.Token);
            Assert.Equal(0, nRead);

            // 6. 控制端主动释放路由后，被控端应通过加密 SessionClose 帧立即触发回收回调（无需等 60s 超时）
            await route.DisposeAsync();
            var closed = await hostClosedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2), cts.Token);
            Assert.True(closed);
        }
        finally
        {
            cts.Cancel();
            echoListener.Stop();
            try { await echoTask; } catch { }
        }
    }

    [Fact]
    public void SshP2pRelayDeployer_generates_unix_lf_blind_relay_script()
    {
        var deploy = SshP2pRelayDeployer.BuildDeployScript(15910, "relay-secret-abc");
        var uninstall = SshP2pRelayDeployer.BuildUninstallScript();

        Assert.DoesNotContain('\r', deploy);
        Assert.DoesNotContain('\r', uninstall);
        Assert.Contains("remoteflow-p2p-relay.service", deploy);
        Assert.Contains("remoteflow-p2p-relay.service", uninstall);
        Assert.Contains("MAGIC = b\"RFR1\"", deploy);
        Assert.Contains("MAX_SESSIONS = 1024", deploy);
        Assert.Contains("MAX_PACKET_BYTES = 2048", deploy);
        Assert.Contains("SOCK_BUF_BYTES = 8 * 1024 * 1024", deploy);
        Assert.Contains("99-remoteflow-relay.conf", deploy);
        Assert.Contains("hmac.compare_digest", deploy);
        Assert.Contains("chmod 0600 /etc/remoteflow-relay/config.json", deploy);

        // Windows OpenSSH 服务器自动识别与原生 C# 编译脚本校验
        Assert.True(SshP2pRelayDeployer.LooksLikeWindowsShellFailure(new RemoteCommandResult(1, "", "'sh' is not recognized")));
        Assert.True(SshP2pRelayDeployer.LooksLikeWindowsShellFailure(new RemoteCommandResult(1, "", "'sh' ڲⲿ")));
        Assert.True(SshP2pRelayDeployer.LooksLikeWindowsShellFailure(new RemoteCommandResult(11, "", "目标系统为 MINGW64_NT-10.0")));
        Assert.False(SshP2pRelayDeployer.LooksLikeWindowsShellFailure(new RemoteCommandResult(12, "", "未安装 python3")));

        var winDeploy = SshP2pRelayDeployer.BuildWindowsDeployScript(15910, "relay-secret-abc");
        var winUninstall = SshP2pRelayDeployer.BuildWindowsUninstallScript();
        Assert.Contains("RemoteFlowRelay.exe", winDeploy, StringComparison.Ordinal);
        Assert.Contains("RemoteFlowP2pRelay", winDeploy, StringComparison.Ordinal);
        Assert.Contains("\n'@\n", winDeploy.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("RemoteFlowP2pRelay", winUninstall, StringComparison.Ordinal);

        // 下拉框展示名必须包含连接名与真实主机地址，避免 SettingsPage.xaml DisplayMemberPath="Display" 绑定失效呈空白。
        var ubuntuProfile = new ConnectionProfile { Name = "Ubuntu Relay", Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh, Host = "ubuntu.example.com", Port = 22 };
        var customPortProfile = new ConnectionProfile { Name = "Custom Relay", Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh, Host = "relay2.example.com", Port = 2222 };
        Assert.Equal("Ubuntu Relay（ubuntu.example.com）", new SshDeployTargetItem(ubuntuProfile).Display);
        Assert.Equal("Custom Relay（relay2.example.com:2222）", new SshDeployTargetItem(customPortProfile).Display);

        // 传输路径语义色区分：直连 UDP（绿）vs 自有 UDP 中继（品牌蓝/琥珀）vs SSH TCP 隧道（中性灰/琥珀）
        Assert.Equal("Status.Success", SessionTabViewModel.ResolveTransportBrushKey("P2P UDP", 22));
        Assert.Equal("Status.Success", SessionTabViewModel.ResolveTransportBrushKey("IPv6 UDP", 22));
        Assert.Equal("Brand.Default", SessionTabViewModel.ResolveTransportBrushKey("自有中继", 28));
        Assert.Equal("Status.Warning", SessionTabViewModel.ResolveTransportBrushKey("自有中继", 60));
        Assert.Equal("Text.Secondary", SessionTabViewModel.ResolveTransportBrushKey("SSH 隧道", 28));
        Assert.Equal("Status.Warning", SessionTabViewModel.ResolveTransportBrushKey("SSH 隧道", 75));
    }

    [Fact]
    public async Task P2pRelayProbe_verifies_live_rfr1_relay_and_detects_secret_mismatch()
    {
        const string secret = "test-relay-secret-42";
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayPort = ((IPEndPoint)relay.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            var sessions = new Dictionary<uint, List<IPEndPoint>>();
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult recv;
                try { recv = await relay.ReceiveAsync(cts.Token); }
                catch { break; }
                var data = recv.Buffer;
                if (data.Length < 40 || data[0] != (byte)'R' || data[1] != (byte)'F' || data[2] != (byte)'R' || data[3] != (byte)'1')
                    continue;
                var mac = HMACSHA256.HashData(secretBytes, data.AsSpan(0, 8));
                if (!data.AsSpan(8, 16).SequenceEqual(mac.AsSpan(0, 16))) continue;

                var sid = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
                if (!sessions.TryGetValue(sid, out var peers))
                    sessions[sid] = peers = [];
                if (!peers.Any(p => p.Equals(recv.RemoteEndPoint)))
                    peers.Add(recv.RemoteEndPoint);
                foreach (var peer in peers)
                {
                    if (!peer.Equals(recv.RemoteEndPoint))
                        await relay.SendAsync(data, peer, cts.Token);
                }
            }
        });

        try
        {
            var ok = await P2pRelayProbe.ProbeAsync("127.0.0.1", relayPort, secret, TimeSpan.FromSeconds(2), cts.Token);
            Assert.True(ok.Reachable, ok.Message);
            Assert.Equal("127.0.0.1", ok.ResolvedIp);
            Assert.InRange(ok.RttMs, 1, 2000);

            var bad = await P2pRelayProbe.ProbeAsync("127.0.0.1", relayPort, "wrong-secret", TimeSpan.FromMilliseconds(550), cts.Token);
            Assert.False(bad.Reachable);
            Assert.Contains("安全组", bad.Message, StringComparison.Ordinal);
        }
        finally
        {
            cts.Cancel();
            relay.Dispose();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task P2pRelaySyncSource_roundtrips_config_and_zeroes_plaintext()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "rf-p2p-sync-a-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "rf-p2p-sync-b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        try
        {
            var settingsA = new AppSettings();
            settingsA.P2p.Relay = new P2pRelayConfig { Enabled = true, Host = "relay.example.com", Port = 15910 };
            var storeA = new JsonSettingsStore(Path.Combine(dirA, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretA = new InMemoryRelaySecretStore();
            await secretA.SaveAsync(P2pRelaySyncSource.DefaultEntityId, "my-relay-secret-42");

            var srcA = new P2pRelaySyncSource(settingsA, storeA, secretA);
            var ids = await srcA.ListEntityIdsAsync(SyncEntityTypes.P2pRelay);
            Assert.Equal([P2pRelaySyncSource.DefaultEntityId], ids);

            var plain = await srcA.GetPlaintextAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId);
            Assert.NotNull(plain);

            var settingsB = new AppSettings();
            var storeB = new JsonSettingsStore(Path.Combine(dirB, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
            var secretB = new InMemoryRelaySecretStore();
            var srcB = new P2pRelaySyncSource(settingsB, storeB, secretB);
            var copy = (byte[])plain!.Clone();
            await srcB.ApplyAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, copy, deleted: false, schemaVersion: 1);

            Assert.True(settingsB.P2p.Relay.Enabled);
            Assert.Equal("relay.example.com", settingsB.P2p.Relay.Host);
            Assert.Equal(15910, settingsB.P2p.Relay.Port);
            Assert.Equal("my-relay-secret-42", await secretB.LoadAsync(P2pRelaySyncSource.DefaultEntityId));
            Assert.All(copy, b => Assert.Equal((byte)0, b));

            // 关闭开关（Enabled = false）后同步到另一台设备：立即停用中继（IsConfigured == false）但保留主机与密钥，方便随时重新开启。
            settingsA.P2p.Relay.Enabled = false;
            var disabledPlain = await srcA.GetPlaintextAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId);
            Assert.NotNull(disabledPlain);
            await srcB.ApplyAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, disabledPlain, deleted: false, schemaVersion: 1);
            Assert.False(settingsB.P2p.Relay.Enabled);
            Assert.False(settingsB.P2p.Relay.IsConfigured);
            Assert.Equal("relay.example.com", settingsB.P2p.Relay.Host);
            Assert.Equal("my-relay-secret-42", await secretB.LoadAsync(P2pRelaySyncSource.DefaultEntityId));
        }
        finally
        {
            try { Directory.Delete(dirA, true); } catch { }
            try { Directory.Delete(dirB, true); } catch { }
        }
    }

    [Fact]
    public async Task P2pCoordinatorService_end_to_end_signaling_and_session_route_works()
    {
        var dirHost = Path.Combine(Path.GetTempPath(), "rf-p2p-host-" + Guid.NewGuid().ToString("N"));
        var dirCtrl = Path.Combine(Path.GetTempPath(), "rf-p2p-ctrl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirHost);
        Directory.CreateDirectory(dirCtrl);

        var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var echoTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await echoListener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var s = client.GetStream())
                    {
                        var buf = new byte[16 * 1024];
                        int n;
                        while ((n = await s.ReadAsync(buf, cts.Token)) > 0)
                            await s.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    }
                });
            }
        });

        try
        {
            var userId = Guid.NewGuid();
            var hostDevId = Guid.NewGuid();
            var ctrlDevId = Guid.NewGuid();
            using var vault = new VaultSession(RandomNumberGenerator.GetBytes(32));
            var vaultProvider = new StubVaultProvider(new P2pVaultContext(userId, "com.appscloud.remoteflow", 1, vault));

            var hub = new InMemorySignalingHub();
            var hostSettings = new AppSettings { CloudDeviceId = hostDevId.ToString() };
            hostSettings.P2p.HostModeEnabled = true;
            hostSettings.P2p.AllowRdp = true;
            hostSettings.P2p.AllowSsh = true;

            var ctrlSettings = new AppSettings { CloudDeviceId = ctrlDevId.ToString() };

            await using var hostCoord = new P2pCoordinatorService(
                hub.ClientFor(hostDevId),
                vaultProvider,
                new InMemoryRelaySecretStore(),
                hostSettings,
                new JsonSettingsStore(Path.Combine(dirHost, "settings.json"), NullLogger<JsonSettingsStore>.Instance),
                logger: NullLogger<P2pCoordinatorService>.Instance)
            {
                SkipStunForTesting = true,
            };
            hostCoord.SetLocalPortOverride(P2pServiceWhitelist.Ssh, echoPort);

            await using var ctrlCoord = new P2pCoordinatorService(
                hub.ClientFor(ctrlDevId),
                vaultProvider,
                new InMemoryRelaySecretStore(),
                ctrlSettings,
                new JsonSettingsStore(Path.Combine(dirCtrl, "settings.json"), NullLogger<JsonSettingsStore>.Instance),
                logger: NullLogger<P2pCoordinatorService>.Instance)
            {
                SkipStunForTesting = true,
            };

            // 1. 被控端上线并监听模拟协调服 SSE
            await hostCoord.SyncHostModeAsync(cts.Token);
            await Task.Delay(150, cts.Token);

            // 2. 控制端发现同账号在线被控设备
            var peers = await ctrlCoord.GetOnlinePeersAsync(cts.Token);
            Assert.Contains(peers, p => p.DeviceId == hostDevId);

            // 3. 控制端经协调服完成 E2EE Offer/Answer + 加密打洞，拿到 P2pSessionRoute 并传输 128 KB
            await using var route = await ctrlCoord.CreateP2pRouteAsync(hostDevId, "MockHost", P2pServiceWhitelist.Ssh, cts.Token);
            var localEp = await route.OpenAsync("MockHost", 22, cts.Token);

            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(localEp.Host, localEp.Port, cts.Token);
            using var net = tcp.GetStream();

            var sent = RandomNumberGenerator.GetBytes(128 * 1024);
            var recv = new byte[sent.Length];
            await Task.WhenAll(
                Task.Run(async () => await net.WriteAsync(sent, cts.Token)),
                Task.Run(async () => await net.ReadExactlyAsync(recv, cts.Token)));

            Assert.Equal(sent, recv);
        }
        finally
        {
            cts.Cancel();
            echoListener.Stop();
            try { await echoTask; } catch { }
            try { Directory.Delete(dirHost, true); } catch { }
            try { Directory.Delete(dirCtrl, true); } catch { }
        }
    }

    private sealed class InMemoryRelaySecretStore : IP2pRelaySecretStore
    {
        private readonly ConcurrentDictionary<string, string> _map = new();
        public Task SaveAsync(string relayKey, string secret, CancellationToken ct = default) { _map[relayKey] = secret; return Task.CompletedTask; }
        public Task<string?> LoadAsync(string relayKey, CancellationToken ct = default) => Task.FromResult(_map.GetValueOrDefault(relayKey));
        public Task DeleteAsync(string relayKey, CancellationToken ct = default) { _map.TryRemove(relayKey, out _); return Task.CompletedTask; }
    }

    private sealed class StubVaultProvider(P2pVaultContext ctx) : IP2pVaultContextProvider
    {
        public bool TryGetVaultContext(out P2pVaultContext context) { context = ctx; return true; }
    }

    private sealed class InMemorySignalingHub
    {
        private readonly ConcurrentDictionary<Guid, P2pPeerInfo> _peers = new();
        private readonly ConcurrentDictionary<Guid, Channel<P2pEncryptedSignal>> _streams = new();

        public IP2pSignalingClient ClientFor(Guid deviceId) => new HubClient(this, deviceId);

        private Channel<P2pEncryptedSignal> ChannelFor(Guid deviceId) =>
            _streams.GetOrAdd(deviceId, _ => Channel.CreateUnbounded<P2pEncryptedSignal>());

        private sealed class HubClient(InMemorySignalingHub hub, Guid myId) : IP2pSignalingClient
        {
            public Task<P2pPresenceAck> UpdatePresenceAsync(P2pPresenceUpdate update, CancellationToken ct = default)
            {
                hub._peers[myId] = new P2pPeerInfo(
                    myId, update.DeviceName, update.Platform, update.AppVersion, update.AgentMode,
                    update.Capabilities, update.NatType, update.HasIpv6, update.ProtocolVersion, DateTimeOffset.UtcNow);
                return Task.FromResult(new P2pPresenceAck(myId, DateTimeOffset.UtcNow, 90, "127.0.0.1"));
            }

            public Task RemovePresenceAsync(CancellationToken ct = default)
            {
                hub._peers.TryRemove(myId, out _);
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<P2pPeerInfo>> GetPeersAsync(CancellationToken ct = default)
            {
                IReadOnlyList<P2pPeerInfo> list = [.. hub._peers.Values.Where(p => p.DeviceId != myId)];
                return Task.FromResult(list);
            }

            public Task<string> SendSignalAsync(
                Guid targetDeviceId, Guid sessionId, P2pSignalKind kind, int keyVersion,
                string nonceBase64, string ciphertextBase64, CancellationToken ct = default)
            {
                var sigId = Guid.NewGuid().ToString("N")[..12];
                var sig = new P2pEncryptedSignal(sigId, myId, targetDeviceId, sessionId, kind, keyVersion, nonceBase64, ciphertextBase64, DateTimeOffset.UtcNow);
                hub.ChannelFor(targetDeviceId).Writer.TryWrite(sig);
                return Task.FromResult(sigId);
            }

            public async IAsyncEnumerable<P2pEncryptedSignal> StreamSignalsAsync([EnumeratorCancellation] CancellationToken ct = default)
            {
                var reader = hub.ChannelFor(myId).Reader;
                while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var item))
                        yield return item;
                }
            }
        }
    }

    [Fact]
    public void PeerDeduplicator_collapses_duplicate_device_names_and_excludes_self()
    {
        var selfId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        var macId = Guid.NewGuid();
        var baseTime = DateTimeOffset.UtcNow;

        var raw = new List<P2pPeerInfo>
        {
            new(selfId, "MY-PC", "windows", "0.51.0", "app", ["winstream"], P2pNatType.FullCone, false, 1, baseTime),
            new(oldId, "OFFICE-PC (P2P)", "windows", "0.51.0", "app", ["rdp"], P2pNatType.FullCone, false, 1, baseTime.AddSeconds(-30)),
            new(newId, "OFFICE-PC", "windows", "0.51.0", "app", ["winstream", "rdp"], P2pNatType.FullCone, false, 1, baseTime),
            new(macId, "MacBookAir", "macos", "0.51.0", "app", ["macstream"], P2pNatType.FullCone, false, 1, baseTime.AddSeconds(-5)),
        };

        var dedup = P2pPeerDeduplicator.Deduplicate(raw, selfId);

        Assert.Equal(2, dedup.Count);
        Assert.DoesNotContain(dedup, p => p.DeviceId == selfId);
        var winPeer = Assert.Single(dedup, p => p.Platform == "windows");
        Assert.Equal(newId, winPeer.DeviceId);
        Assert.Contains("winstream", winPeer.Capabilities);

        // 模拟本机崩溃/重置 ID 后协调服仍残留旧 ID（同设备名+同平台）：按 excludeDeviceName 彻底过滤幽灵残影
        var ghostId = Guid.NewGuid();
        var withGhost = new List<P2pPeerInfo>(raw)
        {
            new(ghostId, "MY-PC", "windows", "0.51.0", "app", ["winstream"], P2pNatType.FullCone, false, 1, baseTime.AddSeconds(-10)),
        };
        var dedupNoGhost = P2pPeerDeduplicator.Deduplicate(withGhost, selfId, excludeDeviceName: "MY-PC", excludePlatform: "windows");
        Assert.Equal(2, dedupNoGhost.Count);
        Assert.DoesNotContain(dedupNoGhost, p => p.DeviceId == ghostId);
        Assert.True(P2pPeerDeduplicator.IsSameDevice("OFFICE-PC (P2P)", "", "office-pc", "windows"));
        Assert.False(P2pPeerDeduplicator.IsSameDevice("OFFICE-PC", "macos", "OFFICE-PC", "windows"));

        // 新鲜度过滤：超过 55 秒未续期的失联设备自动摘除，新鲜设备保留
        var staleId = Guid.NewGuid();
        var freshId = Guid.NewGuid();
        var staleList = new List<P2pPeerInfo>
        {
            new(staleId, "CRASHED-PC", "windows", "0.51.0", "app", ["winstream"], P2pNatType.FullCone, false, 1, baseTime.AddSeconds(-65)),
            new(freshId, "ALIVE-PC", "windows", "0.51.0", "app", ["winstream"], P2pNatType.FullCone, false, 1, baseTime.AddSeconds(-15)),
        };
        var freshOnly = P2pPeerDeduplicator.Deduplicate(
            staleList,
            maxStaleAge: TimeSpan.FromSeconds(55),
            referenceUtc: baseTime);
        var alive = Assert.Single(freshOnly);
        Assert.Equal(freshId, alive.DeviceId);
    }

    [Fact]
    public void HardwareDeviceIdentity_is_deterministic_globally_unique_and_formats_9_digit_code()
    {
        var idA1 = HardwareDeviceIdentity.DeriveStableUuid("windows", "11111111-2222-3333-4444-555555555555");
        var idA2 = HardwareDeviceIdentity.DeriveStableUuid("windows", "  11111111-2222-3333-4444-555555555555  ");
        var idB = HardwareDeviceIdentity.DeriveStableUuid("windows", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var idMac = HardwareDeviceIdentity.DeriveStableUuid("macos", "11111111-2222-3333-4444-555555555555");

        Assert.Equal(idA1, idA2);
        Assert.True(Guid.TryParseExact(idA1, "N", out var gA));
        Assert.NotEqual(idA1, idB);
        Assert.NotEqual(idA1, idMac);

        var codeA = HardwareDeviceIdentity.FormatDeviceCode(gA);
        var codeB = HardwareDeviceIdentity.FormatDeviceCode(idB);
        Assert.Matches(@"^[1-9]\d{2} \d{3} \d{3}$", codeA);
        Assert.Equal(codeA, HardwareDeviceIdentity.FormatDeviceCode(idA1));
        Assert.NotEqual(codeA, codeB);

        // 本机真实硬件 ID 应可读取且两次调用完全一致
        Assert.True(HardwareDeviceIdentity.TryGetStableDeviceId(out var local1));
        Assert.True(HardwareDeviceIdentity.TryGetStableDeviceId(out var local2));
        Assert.Equal(local1, local2);
        Assert.True(Guid.TryParseExact(local1, "N", out _));
    }

    [Fact]
    public void BuildBirthdaySprayPorts_prioritizes_stride_predictions_and_fills_unique_ports()
    {
        var ports = P2pHolePuncher.BuildBirthdaySprayPorts(basePort: 40000, count: 768, portStride: 4);
        Assert.Equal(768, ports.Count);
        Assert.Equal(768, ports.Distinct().Count());
        // 步长预测端口（40004, 40008, 40012）必须优先排在最前面
        Assert.Equal(40004, ports[0]);
        Assert.Contains(40008, ports.Take(12));
        Assert.Contains(40012, ports.Take(16));
        Assert.All(ports, p => Assert.InRange(p, 1024, 65535));
    }

    [Fact]
    public async Task HolePuncher_two_sided_birthday_paradox_punches_symmetric_to_cone()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x55AA1234u;
        var coneSocket = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var symSocket = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var conePort = ((IPEndPoint)coneSocket.LocalEndPoint!).Port;
        var symPort = ((IPEndPoint)symSocket.LocalEndPoint!).Port;

        using var coneCipher = new P2pPacketCipher(sid, key, isController: false);
        using var symCipher = new P2pPacketCipher(sid, key, isController: true);

        // 验证：Cone 端初始候选端口完全不可达（dummyPort），强制触发 260ms 步长+邻域+随机喷射；
        // Symmetric 端延迟 320ms 启动并并发打开 256 临时套接字，随后双向打通并完成真实 AES-GCM 密文通信。
        var dummyPort = symPort < 55000 ? symPort + 6000 : symPort - 6000;
        var coneTask = P2pHolePuncher.PunchAsync(
            coneSocket, coneCipher,
            localNatType: P2pNatType.PortRestrictedCone,
            remoteNatType: P2pNatType.Symmetric,
            remoteCandidates: [new P2pCandidate(P2pCandidateType.ServerReflexive, "127.0.0.1", dummyPort, P2pCandidateGatherer.PrioritySrflx)],
            totalTimeout: TimeSpan.FromSeconds(6),
            remoteBasePort: symPort,
            remotePortStride: 1);

        await Task.Delay(320);
        var symTask = P2pHolePuncher.PunchAsync(
            symSocket, symCipher,
            localNatType: P2pNatType.Symmetric,
            remoteNatType: P2pNatType.PortRestrictedCone,
            remoteCandidates: [new P2pCandidate(P2pCandidateType.ServerReflexive, "127.0.0.1", conePort, P2pCandidateGatherer.PrioritySrflx)],
            totalTimeout: TimeSpan.FromSeconds(6));

        var results = await Task.WhenAll(coneTask, symTask);
        using var coneLink = results[0];
        using var symLink = results[1];

        Assert.True(coneLink.Diagnostics.UsedBirthdayAttack);
        Assert.False(symLink.UsesRelay);
        Assert.False(coneLink.UsesRelay);

        // 验证打通后的链路可双向加密通信
        await symLink.SendEncryptedAsync("hello-p2p"u8.ToArray());
        var recvBuf = new byte[256];
        var any = coneLink.Socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        var received = await coneLink.Socket.ReceiveFromAsync(recvBuf, SocketFlags.None, any);
        Assert.True(coneLink.TryDecodeIncoming(recvBuf.AsSpan(0, received.ReceivedBytes), out var plain));
        Assert.Equal("hello-p2p", System.Text.Encoding.UTF8.GetString(plain));
    }

    [Fact]
    public async Task ReliableMux_roams_remote_endpoint_on_authenticated_packet_from_new_port()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x77BB4321u;
        var hostSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var ctrlSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var hostPort = ((IPEndPoint)hostSock.LocalEndPoint!).Port;
        var ctrlPort = ((IPEndPoint)ctrlSock.LocalEndPoint!).Port;
        var staleDeadPort = ctrlPort < 55000 ? ctrlPort + 333 : ctrlPort - 333;

        var hostCipher = new P2pPacketCipher(sid, key, isController: false);
        var ctrlCipher = new P2pPacketCipher(sid, key, isController: true);
        var diag = new P2pConnectionDiagnostics(P2pTransportMode.P2pUdp, P2pNatType.PortRestrictedCone, P2pNatType.Symmetric, "127.0.0.1", 10, true, 10);

        // 模拟双边生日打洞多端口同时碰撞：被控端初始 RemoteEndPoint 指向了一个已被控制端释放的旧端口（staleDeadPort）。
        var hostLink = new P2pPunchedLink(hostSock, hostCipher, P2pHolePuncher.NormalizeForSocket(hostSock, IPAddress.Loopback, staleDeadPort), diag, null);
        var ctrlLink = new P2pPunchedLink(ctrlSock, ctrlCipher, P2pHolePuncher.NormalizeForSocket(ctrlSock, IPAddress.Loopback, hostPort), diag, null);

        var echoTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hostMux = new P2pReliableMux(hostLink, isController: false, onIncomingStream: async (_, service, stream) =>
        {
            if (service != P2pServiceWhitelist.WinStreamControl) return;
            var buf = new byte[64];
            var n = await stream.ReadAsync(buf);
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            echoTcs.TrySetResult(text);
            await stream.WriteAsync("{\"t\":\"hello_ack\",\"ready\":true}\n"u8.ToArray());
        });
        await using var ctrlMux = new P2pReliableMux(ctrlLink, isController: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stream = await ctrlMux.OpenStreamAsync(P2pServiceWhitelist.WinStreamControl, cts.Token);
        await stream.WriteAsync("{\"t\":\"hello\"}\n"u8.ToArray(), cts.Token);

        var buf = new byte[128];
        var read = await stream.ReadAsync(buf, cts.Token);
        var reply = System.Text.Encoding.UTF8.GetString(buf, 0, read);

        Assert.Equal("{\"t\":\"hello\"}\n", await echoTcs.Task.WaitAsync(cts.Token));
        Assert.Contains("hello_ack", reply);
        Assert.Equal(ctrlPort, hostLink.RemoteEndPoint.Port);

        // 模拟生日打洞遗留的迟到 PunchProbe（使用合法递增序号通过 AES-GCM 与防重放校验）从已废弃临时端口到达：不得把回包端口拉偏！
        using var stragglerSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var probeFrame = ctrlCipher.Encrypt([(byte)P2pPacketType.PunchProbe, 1, 2, 3, 4, 5, 6, 7, 8]);
        await stragglerSock.SendToAsync(
            probeFrame,
            SocketFlags.None,
            P2pHolePuncher.NormalizeForSocket(stragglerSock, IPAddress.Loopback, hostPort),
            cts.Token);
        await Task.Delay(80, cts.Token);
        Assert.Equal(ctrlPort, hostLink.RemoteEndPoint.Port);
    }

    [Fact]
    public async Task ResetLocalDeviceIdAsync_removes_presence_and_locks_to_hardware_id()
    {
        var removeCount = 0;
        var sig = new CountingPresenceSignalingClient(() => removeCount++);
        var settings = new AppSettings { CloudDeviceId = Guid.NewGuid().ToString("N") };
        var settingsDir = Path.Combine(Path.GetTempPath(), $"rf-p2p-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(settingsDir);
        try
        {
            var store = new JsonSettingsStore(
                Path.Combine(settingsDir, "settings.json"),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<JsonSettingsStore>.Instance);
            await using var svc = new P2pCoordinatorService(
                sig,
                new StubVaultContextProvider(),
                new InMemoryRelaySecretStore(),
                settings,
                store);

            await svc.ResetLocalDeviceIdAsync();

            Assert.Equal(1, removeCount);
            Assert.True(HardwareDeviceIdentity.TryGetStableDeviceId(out var expectedHwId));
            Assert.Equal(expectedHwId, settings.CloudDeviceId);
        }
        finally
        {
            try { Directory.Delete(settingsDir, true); } catch { }
        }
    }

    private sealed class CountingPresenceSignalingClient(Action onRemove) : IP2pSignalingClient
    {
        public Task<P2pPresenceAck> UpdatePresenceAsync(P2pPresenceUpdate update, CancellationToken ct = default)
            => Task.FromResult(new P2pPresenceAck(Guid.NewGuid(), DateTimeOffset.UtcNow, 90, null));
        public Task RemovePresenceAsync(CancellationToken ct = default)
        {
            onRemove();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<P2pPeerInfo>> GetPeersAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<P2pPeerInfo>>([]);
        public Task<string> SendSignalAsync(Guid targetDeviceId, Guid sessionId, P2pSignalKind kind, int keyVersion,
            string nonceBase64, string ciphertextBase64, CancellationToken ct = default)
            => Task.FromResult("sig");
        public async IAsyncEnumerable<P2pEncryptedSignal> StreamSignalsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class StubVaultContextProvider : IP2pVaultContextProvider
    {
        public bool TryGetVaultContext(out P2pVaultContext context)
        {
            context = default!;
            return false;
        }
    }

    [Fact]
    public void PresenceDelta_detects_online_offline_and_ignores_same_device_id_rebind()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var idARebound = Guid.NewGuid();
        var peerA = new P2pOnlinePeerItem(idA, "HPC", "windows", ["winstream", "rdp"], P2pNatType.PortRestrictedCone, false);
        var peerB = new P2pOnlinePeerItem(idB, "MacBook", "macos", ["macstream"], P2pNatType.FullCone, true);
        var peerARebound = new P2pOnlinePeerItem(idARebound, "HPC (P2P)", "windows", ["winstream", "rdp"], P2pNatType.PortRestrictedCone, false);

        // 上线检测
        var (on1, off1) = ConnectionsPageViewModel.ComputePresenceDelta([peerA], [peerA, peerB]);
        Assert.Single(on1);
        Assert.Empty(off1);
        var n1 = ConnectionsPageViewModel.BuildPresenceNotice(on1, off1);
        Assert.NotNull(n1);
        Assert.True(n1!.IsOnline);
        Assert.Contains("MacBook", n1.Message);

        // 下线检测
        var (on2, off2) = ConnectionsPageViewModel.ComputePresenceDelta([peerA, peerB], [peerA]);
        Assert.Empty(on2);
        Assert.Single(off2);
        var n2 = ConnectionsPageViewModel.BuildPresenceNotice(on2, off2);
        Assert.NotNull(n2);
        Assert.False(n2!.IsOnline);
        Assert.Contains("MacBook", n2.Message);

        // 同设备 ID 重绑不误报上下线
        var (on3, off3) = ConnectionsPageViewModel.ComputePresenceDelta([peerA], [peerARebound]);
        Assert.Empty(on3);
        Assert.Empty(off3);
        Assert.Null(ConnectionsPageViewModel.BuildPresenceNotice(on3, off3));
    }

    [Fact]
    public void DirectDevice_domain_boundary_badges_and_unified_status_follow_spec()
    {
        // 1. P2P Windows 直连设备：归属「直连设备」、协议独立显示为「直连」（不再误标 RDP）、无标准 RDP 回退、状态列直出 P2P 在线态
        var winDirect = new ConnectionProfile
        {
            Name = "HPC (P2P)",
            Host = "127.0.0.1",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
            DeviceType = DeviceType.WindowsPc,
        };
        var targetId = Guid.NewGuid();
        winDirect.Network.P2pTargetDeviceId = targetId;
        winDirect.Rdp.PreferWinStream = false; // 即使历史保存项为 false，也必须归属纯高速直连，永不回退 RDP
        var winVm = new ConnectionItemViewModel(winDirect) { IsP2pOnline = true, IsP2pWinStreamReady = true };

        Assert.True(ConnectionsPageViewModel.IsDirectFastItem(winVm));
        Assert.True(winVm.IsWindowsDirectConnection);
        Assert.Equal("HPC", winVm.Name);
        Assert.Equal("托管", winVm.ProtocolName);
        Assert.True(winVm.IsHighSpeedStream);
        Assert.False(winVm.CanFallbackStandardRdp);
        Assert.True(winVm.SupportsFileTransfer);
        Assert.True(winVm.ShowStandaloneFileTransferAction);
        Assert.Equal("在线", winVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Success", winVm.ConnectionStatusBrushKey);
        Assert.True(winVm.ShowAvatarPresenceDot);
        Assert.Equal(HardwareDeviceIdentity.FormatDeviceCode(targetId), winVm.HostDisplay);
        Assert.Equal(HardwareDeviceIdentity.FormatDeviceCode(targetId), winVm.CopyableAddress);

        winVm.IsP2pOnline = false;
        Assert.Equal("离线", winVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Idle", winVm.ConnectionStatusBrushKey);
        Assert.False(winVm.ShowAvatarPresenceDot);

        // 2. 局域网/跳转 IP 的 Mac VNC（部署并启用 MacStream）：统一归入「托管设备」，保留高速标志、标准 VNC 回退与原始地址
        var lanMac = new ConnectionProfile
        {
            Name = "MacStudio",
            Host = "198.51.100.50",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        lanMac.Vnc.MacStream.TlsFingerprintSha256 = "deadbeef";
        lanMac.Vnc.MacStream.Enabled = true;
        var macVm = new ConnectionItemViewModel(lanMac);

        Assert.True(ConnectionsPageViewModel.IsDirectFastItem(macVm));
        Assert.True(macVm.IsMacManagedConnection);
        Assert.Equal("托管", macVm.ProtocolName);
        Assert.True(macVm.IsHighSpeedStream);
        Assert.True(macVm.CanFallbackStandardVnc);
        Assert.Equal("198.51.100.50", macVm.CopyableAddress);

        // 2b. 同时绑定 P2P 与局域网/SSH 隧道的混合 Mac 托管设备：P2P 离线时仍提示 SSH 隧道可用，并提供显式隧道入口
        var macP2pId = Guid.NewGuid();
        lanMac.Network.P2pTargetDeviceId = macP2pId;
        var hybridMacVm = new ConnectionItemViewModel(lanMac) { IsP2pOnline = false };
        Assert.True(ConnectionsPageViewModel.IsDirectFastItem(hybridMacVm));
        Assert.True(hybridMacVm.CanConnectMacStreamTunnel);
        Assert.Equal("SSH 隧道可用", hybridMacVm.DirectStatusLabel);
        Assert.Contains("SSH 隧道", hybridMacVm.DirectSummaryText);

        // 2c. 未启用 Mac 高速画面的普通 VNC 连接继续留在「所有设备」，不进入「托管设备」
        var plainVnc = new ConnectionProfile
        {
            Name = "PlainVnc",
            Host = "198.51.100.51",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        var plainVncVm = new ConnectionItemViewModel(plainVnc);
        Assert.False(ConnectionsPageViewModel.IsDirectFastItem(plainVncVm));
        Assert.Equal("VNC", plainVncVm.ProtocolName);
    }

    [Fact]
    public void LocalSelfDirectDevice_maps_status_and_blocks_regular_actions_while_opening_gives_0ms_feedback()
    {
        var selfId = Guid.NewGuid();
        var selfProfile = new ConnectionProfile
        {
            Name = "MY-WORKSTATION",
            Host = "127.0.0.1",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
            DeviceType = DeviceType.WindowsPc,
        };
        var selfVm = new ConnectionItemViewModel(selfProfile) { IsLocalSelfDevice = true };

        // 1. 在线且开启高速画面
        selfVm.ApplyLocalSelfDiagnostics(new P2pDiagnosticSnapshot(
            HostModeEnabled: true,
            IsHostModeRunning: true,
            VaultReady: true,
            DeviceId: selfId.ToString("N"),
            DeviceName: "MY-WORKSTATION",
            NatType: P2pNatType.PortRestrictedCone,
            HasIpv6: false,
            AllowedServices: ["winstream"],
            LastHeartbeatUtc: DateTimeOffset.UtcNow,
            LastError: null,
            StatusSummary: "在线"));

        Assert.True(ConnectionsPageViewModel.IsDirectFastItem(selfVm));
        Assert.True(selfVm.IsLocalSelfDevice);
        Assert.False(selfVm.IsWindowsDirectConnection);
        Assert.True(selfVm.HideRegularConnectionActions);
        Assert.False(selfVm.CanFavorite);
        Assert.False(selfVm.CanSaveTransientP2p);
        Assert.Equal("在线", selfVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Success", selfVm.ConnectionStatusBrushKey);
        Assert.Equal("诊断", selfVm.QuickActionText);
        Assert.Equal("查看本机托管诊断", selfVm.DetailPrimaryActionText);
        Assert.True(selfVm.IsHighSpeedStream);
        Assert.True(selfVm.ShowAvatarPresenceDot);
        Assert.Equal(HardwareDeviceIdentity.FormatDeviceCode(selfId), selfVm.HostDisplay);

        // 2. 仅主控模式
        selfVm.ApplyLocalSelfDiagnostics(new P2pDiagnosticSnapshot(
            HostModeEnabled: false, IsHostModeRunning: false, VaultReady: true,
            DeviceId: selfId.ToString("N"), DeviceName: "MY-WORKSTATION",
            NatType: P2pNatType.FullCone, HasIpv6: false, AllowedServices: [],
            LastHeartbeatUtc: null, LastError: null, StatusSummary: "仅主控"));
        Assert.Equal("仅主控", selfVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Idle", selfVm.ConnectionStatusBrushKey);
        Assert.False(selfVm.IsHighSpeedStream);

        // 3. 上报异常 → 醒目红色强调胶囊
        selfVm.ApplyLocalSelfDiagnostics(new P2pDiagnosticSnapshot(
            HostModeEnabled: true, IsHostModeRunning: false, VaultReady: true,
            DeviceId: selfId.ToString("N"), DeviceName: "MY-WORKSTATION",
            NatType: P2pNatType.Unknown, HasIpv6: false, AllowedServices: ["winstream"],
            LastHeartbeatUtc: null, LastError: "协调服不可达", StatusSummary: "异常"));
        Assert.Equal("异常", selfVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Danger", selfVm.ConnectionStatusBrushKey);
        Assert.True(selfVm.IsStatusEmphasized);

        // 4. 远端直连设备双击发起建连（0ms 过渡反馈）：状态列立即进入「连接中」胶囊，快捷按钮保持简洁不重复「正在连接…」
        var remoteProfile = new ConnectionProfile
        {
            Name = "HPC",
            Host = "127.0.0.1",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
            DeviceType = DeviceType.WindowsPc,
        };
        remoteProfile.Network.P2pTargetDeviceId = Guid.NewGuid();
        var remoteVm = new ConnectionItemViewModel(remoteProfile) { IsP2pOnline = true, IsP2pWinStreamReady = true };

        Assert.Equal("在线", remoteVm.ConnectionStatusDisplay);
        Assert.Equal("连接", remoteVm.QuickActionText);

        remoteVm.IsOpeningConnection = true;
        Assert.Equal("连接中", remoteVm.ConnectionStatusDisplay);
        Assert.Equal("Status.Warning", remoteVm.ConnectionStatusBrushKey);
        Assert.True(remoteVm.IsStatusEmphasized);
        Assert.Equal("连接", remoteVm.QuickActionText);
        Assert.Equal("Status.Warning", remoteVm.AvatarPresenceBrushKey);

        remoteVm.IsOpeningConnection = false;
        Assert.Equal("在线", remoteVm.ConnectionStatusDisplay);
        Assert.Equal("连接", remoteVm.QuickActionText);
    }

    [Fact]
    public async Task LazyP2pSessionRoute_defers_hole_punch_until_connect_and_disposes_cleanly()
    {
        var calls = 0;
        var disposed = false;
        var fakeInner = new FakeInnerRoute(() => disposed = true);
        var fakeFactory = new FakeP2pRouteFactory((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<RemoteFlow.Core.Sessions.ISessionRoute>(fakeInner);
        });

        var lazy = new LazyP2pSessionRoute(fakeFactory, Guid.NewGuid(), "HPC", P2pServiceWhitelist.WinStream);
        // 构造路由不触发打洞（0ms 秒开会话标签页）
        Assert.Equal(0, calls);
        Assert.Contains("HPC", lazy.JumpName);

        // 首次 OpenAsync / ResolveAsync 才执行一次打洞，后续复用同一路由
        var ep = await lazy.OpenAsync("127.0.0.1", 3389, CancellationToken.None);
        var resolved2 = await lazy.ResolveAsync(CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Same(fakeInner, resolved2);

        await lazy.DisposeAsync();
        Assert.True(disposed);
    }

    [Fact]
    public void WinStreamSessionTab_hides_rdp_and_loopback_in_quality_flyout_and_tooltip()
    {
        var devId = Guid.NewGuid();
        var profile = new ConnectionProfile
        {
            Name = "HPC (P2P)",
            Host = "127.0.0.1",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
            DeviceType = DeviceType.WindowsPc,
        };
        profile.Network.P2pTargetDeviceId = devId;
        var expectedCode = HardwareDeviceIdentity.FormatDeviceCode(devId);

        var session = new FakeWinStreamSession(profile);
        using var tab = new SessionTabViewModel(
            session,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            new InlineUiDispatcher(),
            new NoopUiTimerFactory());

        Assert.True(tab.IsWinStream);
        Assert.Equal("HPC", tab.Title);
        Assert.Equal("点对点高速直连", tab.ProtocolName);
        Assert.Equal("设备识别码", tab.HostLabelText);
        Assert.Equal(expectedCode, tab.HostPortLine);
        Assert.Equal(expectedCode, tab.TargetAddressDisplay);
        Assert.Equal("ResourceIcon.Direct", tab.KindIconKey);
        Assert.DoesNotContain("RDP", tab.ProtocolName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1", tab.HostPortLine, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", tab.TabToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("RDP", tab.TabToolTip, StringComparison.OrdinalIgnoreCase);

        tab.UpdateWinStreamTelemetry(new RemoteFlow.Core.WinStream.WinStreamStats(
            1920, 1080, 60, 12000, RttMs: 18, EncodeMs: 4.2, IsHevc: true, IsHardwareEncode: true,
            EncoderName: "NVENC", TransportMode: "P2P UDP", FecRecovered: 2, LostFrames: 0, CursorHiddenHint: false));

        Assert.Equal("18 ms", tab.Quality.LatencyText);
        Assert.Equal("优秀", tab.Quality.GradeText);
        Assert.Contains("P2P UDP", tab.Quality.NoteText);
        Assert.DoesNotContain("127.0.0.1", tab.WinStreamTitleToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void MacStreamSessionTab_aligns_with_WinStream_for_p2p_and_lan_telemetry_and_scale()
    {
        // 1. P2P Mac 直连：协议名「点对点高速直连」、9 位识别码、默认等比适应、保留标准 VNC 回退、质量走真实遥测
        var macDevId = Guid.NewGuid();
        var p2pMac = new ConnectionProfile
        {
            Name = "MacBookPro (P2P)",
            Host = "127.0.0.1",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        p2pMac.Network.P2pTargetDeviceId = macDevId;
        p2pMac.Vnc.MacStream.TlsFingerprintSha256 = "abcd1234";
        p2pMac.Vnc.MacStream.Enabled = true;

        var macRowVm = new ConnectionItemViewModel(p2pMac) { IsP2pOnline = true };
        Assert.True(macRowVm.IsMacDirectConnection);
        Assert.Equal("托管", macRowVm.ProtocolName);
        Assert.True(macRowVm.IsHighSpeedStream);
        Assert.True(macRowVm.CanFallbackStandardVnc);

        var expectedCode = HardwareDeviceIdentity.FormatDeviceCode(macDevId);
        var macSession = new FakeMacStreamSession(p2pMac);
        using var macTab = new SessionTabViewModel(
            macSession,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            new InlineUiDispatcher(),
            new NoopUiTimerFactory());

        Assert.True(macTab.IsMacStream);
        Assert.Equal("MacBookPro", macTab.Title);
        Assert.Equal("点对点高速直连", macTab.ProtocolName);
        Assert.Equal("ResourceIcon.Direct", macTab.KindIconKey);
        Assert.Equal("设备识别码", macTab.HostLabelText);
        Assert.Equal(expectedCode, macTab.HostPortLine);
        Assert.True(macTab.StreamAdaptResolution);
        Assert.Equal(VncScaleMode.Original, macTab.VncScale);
        macTab.ToggleStreamAdaptResolution();
        Assert.False(macTab.StreamAdaptResolution);
        Assert.Equal(VncScaleMode.FitToWindow, macTab.VncScale);
        macTab.ToggleStreamAdaptResolution();
        Assert.True(macTab.StreamAdaptResolution);
        Assert.Equal(VncScaleMode.Original, macTab.VncScale);
        Assert.DoesNotContain("127.0.0.1", macTab.TabToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("未提供账号", macTab.TabToolTip, StringComparison.Ordinal);

        macTab.UpdateMacTelemetry(
            transportMode: "P2P 加密",
            isHevc: true,
            isHardwareDecode: true,
            rendererName: "WebGL2",
            width: 2560,
            height: 1600,
            fps: 60,
            encodeMs: 4.5,
            decodeMs: 2.1,
            rttMs: 22,
            bitrateKbps: 14000,
            droppedFrames: 0,
            udpFecRecovered: 0,
            udpLostFrames: 0,
            agentVersion: "1.6",
            agentBuild: "1.6.0");

        Assert.Equal("Status.Success", macTab.MacTransportBrushKey);
        Assert.Equal("22 ms", macTab.Quality.LatencyText);
        Assert.Equal("优秀", macTab.Quality.GradeText);
        Assert.Contains("P2P 加密", macTab.Quality.NoteText);
        Assert.DoesNotContain("127.0.0.1", macTab.MacTitleToolTip, StringComparison.Ordinal);
    }

    private sealed class FakeMacStreamSession(ConnectionProfile profile)
        : RemoteFlow.Core.Sessions.IRemoteSession, RemoteFlow.Core.MacStream.IMacStreamSessionControl
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public RemoteFlow.Core.Models.ProtocolType Protocol => RemoteFlow.Core.Models.ProtocolType.Vnc;
        public ConnectionProfile Profile => profile;
        public RemoteFlow.Core.Sessions.SessionKind Kind => RemoteFlow.Core.Sessions.SessionKind.Default;
        public RemoteFlow.Core.Models.ConnectionState State => RemoteFlow.Core.Models.ConnectionState.Connected;
        public RemoteFlow.Core.Models.ConnectionErrorCode ErrorCode => RemoteFlow.Core.Models.ConnectionErrorCode.None;
        public string? ErrorMessage => null;
        public event EventHandler<RemoteFlow.Core.Sessions.SessionStateChangedEventArgs>? StateChanged { add { } remove { } }
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public RemoteFlow.Core.MacStream.MacStreamQuality CurrentQuality => RemoteFlow.Core.MacStream.MacStreamQuality.Balanced;
        public string TransportMode => "P2P 加密";
        public string ActiveCodec => "hevc";
        public string AgentVersion => "1.6";
        public string AgentBuild => "1.6.0";
        public bool ScreenRecordingGranted => true;
        public bool AccessibilityGranted => true;
        public long UdpFecRecovered => 0;
        public long UdpLostFrames => 0;
        public Task SetQualityAsync(RemoteFlow.Core.MacStream.MacStreamQuality quality) => Task.CompletedTask;
        public Task RestartRemoteAgentAsync() => Task.CompletedTask;
        public Task RequestKeyframeAsync(bool force = false) => Task.CompletedTask;
    }

    private sealed class FakeWinStreamSession(ConnectionProfile profile)
        : RemoteFlow.Core.Sessions.IRemoteSession, RemoteFlow.Core.WinStream.IWinStreamSessionControl
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public RemoteFlow.Core.Models.ProtocolType Protocol => profile.Protocol;
        public ConnectionProfile Profile => profile;
        public RemoteFlow.Core.Sessions.SessionKind Kind => RemoteFlow.Core.Sessions.SessionKind.WinStream;
        public RemoteFlow.Core.Models.ConnectionState State => RemoteFlow.Core.Models.ConnectionState.Connected;
        public RemoteFlow.Core.Models.ConnectionErrorCode ErrorCode => RemoteFlow.Core.Models.ConnectionErrorCode.None;
        public string? ErrorMessage => null;
        public event EventHandler<RemoteFlow.Core.Sessions.SessionStateChangedEventArgs>? StateChanged { add { } remove { } }
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public RemoteFlow.Core.WinStream.WinStreamQuality CurrentQuality => RemoteFlow.Core.WinStream.WinStreamQuality.Balanced;
        public RemoteFlow.Core.WinStream.WinStreamMouseMode MouseMode => RemoteFlow.Core.WinStream.WinStreamMouseMode.DesktopAbsolute;
        public string TransportMode => "P2P UDP";
        public string ActiveCodec => "hevc";
        public string EncoderName => "NVENC";
        public bool IsHardwareEncode => true;
        public int RemoteWidth => 1920;
        public int RemoteHeight => 1080;
        public int DisplayCount => 1;
        public int ActiveDisplay => 0;
        public long UdpFecRecovered => 0;
        public long UdpLostFrames => 0;
        public event Action<RemoteFlow.Core.WinStream.WinStreamStats>? StatsUpdated { add { } remove { } }
        public event Action<RemoteFlow.Core.WinStream.WinStreamMouseMode>? MouseModeChanged { add { } remove { } }
        public event Action<bool>? RemoteCursorHiddenHintChanged { add { } remove { } }
        public event Action<string>? NoticeRaised { add { } remove { } }
        public event Action<int, int>? VideoSizeChanged { add { } remove { } }
        public Task SetQualityAsync(RemoteFlow.Core.WinStream.WinStreamQuality quality, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetViewportLimitAsync(int maxWidth, int maxHeight, CancellationToken ct = default) => Task.CompletedTask;
        public void SetMouseMode(RemoteFlow.Core.WinStream.WinStreamMouseMode mode) { }
        public Task RequestKeyFrameAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SwitchDisplayAsync(int displayIndex, CancellationToken ct = default) => Task.CompletedTask;
        public void SendRelativeMouseDelta(short dx, short dy, byte buttonMask = 0, byte buttonEdge = 0, short wheelDelta = 0) { }
        public void SendAbsoluteMouse(double normX, double normY, byte buttonMask, byte buttonEdge, short wheelDelta = 0) { }
        public void SendKeyboardEvent(ushort scanCode, bool isExtended, bool isKeyUp) { }
        public void ReleaseAllInputs() { }
        public Task SendCtrlAltDelAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class InlineUiDispatcher : RemoteFlow.Presentation.Host.IUiDispatcher
    {
        public bool IsOnUiThread => true;
        public void Post(Action action) => action();
    }

    private sealed class NoopUiTimerFactory : RemoteFlow.Presentation.Host.IUiTimerFactory
    {
        public RemoteFlow.Presentation.Host.IUiTimer Create(TimeSpan interval) => new NoopTimer { Interval = interval };
        private sealed class NoopTimer : RemoteFlow.Presentation.Host.IUiTimer
        {
            public TimeSpan Interval { get; set; }
            public event EventHandler? Tick { add { } remove { } }
            public void Start() { }
            public void Stop() { }
            public void Dispose() { }
        }
    }

    private sealed class FakeP2pRouteFactory(Func<Guid, string, string, CancellationToken, Task<RemoteFlow.Core.Sessions.ISessionRoute>> create) : IP2pRouteFactory
    {
        public Guid CurrentDeviceId => Guid.Empty;
        public Task<RemoteFlow.Core.Sessions.ISessionRoute> CreateP2pRouteAsync(Guid targetDeviceId, string targetDeviceName, string serviceName, CancellationToken ct = default)
            => create(targetDeviceId, targetDeviceName, serviceName, ct);
    }

    private sealed class FakeInnerRoute(Action onDispose) : RemoteFlow.Core.Sessions.ISessionRoute
    {
        public string JumpName => "Fake";
        public Task<RemoteFlow.Core.Sessions.RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteFlow.Core.Sessions.RouteEndpoint("127.0.0.1", 12345));
        public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
    }

    private static byte[] BuildMockStunXorResponse(byte[] txId, IPAddress address, int port)
    {
        const uint cookie = 0x2112A442;
        var isV4 = address.AddressFamily == AddressFamily.InterNetwork;
        var attrLen = isV4 ? 8 : 20;
        var resp = new byte[20 + 4 + attrLen];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), (ushort)(4 + attrLen));
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(4, 4), cookie);
        txId.CopyTo(resp.AsSpan(8, 12));

        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(20, 2), 0x0020); // XOR-MAPPED-ADDRESS
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(22, 2), (ushort)attrLen);
        resp[24] = 0;
        resp[25] = isV4 ? (byte)0x01 : (byte)0x02;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(26, 2), (ushort)(port ^ (cookie >> 16)));

        var rawIp = address.GetAddressBytes();
        if (isV4)
        {
            Span<byte> c = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(c, cookie);
            for (int i = 0; i < 4; i++) resp[28 + i] = (byte)(rawIp[i] ^ c[i]);
        }
        else
        {
            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask[..4], cookie);
            txId.CopyTo(mask[4..16]);
            for (int i = 0; i < 16; i++) resp[28 + i] = (byte)(rawIp[i] ^ mask[i]);
        }
        return resp;
    }

    [Fact]
    public void SshMacStreamDeployer_embeds_p2p_swift_module_parses_hw_identity_and_builds_secure_p2p_script()
    {
        var mainSwift = SshMacStreamDeployer.LoadEmbeddedSwiftSource();
        var p2pSwift = SshMacStreamDeployer.LoadEmbeddedP2pSwiftSource();
        Assert.Contains("import ApplicationServices", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("import Security", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("import IOKit.pwr_mgt", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacP2pHostCoordinator", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacLosslessPatchEncoder", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacWinStreamWireCodec", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacP2pSignalCipher", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("macstream-ctl", p2pSwift, StringComparison.Ordinal);

        var deployScript = SshMacStreamDeployer.BuildDeployScript(
            listenPort: 15900,
            authToken: "tok",
            p12Password: "p12",
            sni: "mac.local",
            san: "DNS:mac.local",
            swiftSource: "// main",
            iconPngBase64: string.Empty,
            p2pSwiftSource: "// p2p");
        Assert.Contains("main.swift", deployScript, StringComparison.Ordinal);
        Assert.Contains("RemoteFlowMacP2pHost.swift", deployScript, StringComparison.Ordinal);
        Assert.Contains("-framework Accelerate", deployScript, StringComparison.Ordinal);
        Assert.Contains("-framework CoreAudio", deployScript, StringComparison.Ordinal);
        Assert.Contains("-framework ImageIO -framework UniformTypeIdentifiers", deployScript, StringComparison.Ordinal);
        Assert.Contains(RemoteFlow.Core.MacStream.MacStreamProtocol.CurrentAgentBuild, deployScript, StringComparison.Ordinal);
        Assert.Contains("effectiveTargetBitrateKbps", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("min(120, fps)", mainSwift, StringComparison.Ordinal);
        Assert.Contains("90_000_000", mainSwift, StringComparison.Ordinal);
        Assert.Contains("singleLayerHighRefresh", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("resolveTargetFps", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("patch_show", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("\"wipe\": false", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("AbandonProcessGroup", deployScript, StringComparison.Ordinal);
        Assert.Contains("pgrep -x RemoteFlowAgent", deployScript, StringComparison.Ordinal);
        Assert.Contains("ev.type = .flagsChanged", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("CGEventSource(stateID: .combinedSessionState)", mainSwift, StringComparison.Ordinal);
        Assert.Contains("CGEventSource(stateID: .combinedSessionState)", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("maskNonCoalesced", mainSwift, StringComparison.Ordinal);
        Assert.Contains("deviceFlags(for:", mainSwift, StringComparison.Ordinal);
        Assert.Contains("MacUnicodeTextInjector", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("launchctl enable", deployScript, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/open -n -g", deployScript, StringComparison.Ordinal);
        Assert.Contains("subjectKeyIdentifier = hash", deployScript, StringComparison.Ordinal);
        Assert.Contains("performMacAgentSelfRestart", mainSwift, StringComparison.Ordinal);
        Assert.Contains("performMacAgentSelfRestart", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacClipboardFileBatchReceiver", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacClipboardFileSendCoordinator", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("private let sendLock = NSLock()", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("private let windowCond = NSCondition()", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("while !localClosed && unacked.count >= Self.maxInFlight", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("entry.written == entry.expectedSize", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("macIsIgnoredClipboardPlaceholderName", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("macPasteboardHasFileEntries", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("lastClipboardDigest", mainSwift, StringComparison.Ordinal);
        Assert.Contains("sendEventThrottled", mainSwift, StringComparison.Ordinal);
        Assert.Contains("macPasteboardExtractFilePaths", p2pSwift, StringComparison.Ordinal);
        Assert.Equal(1, p2pSwift.Split("func registerExtraSocket(").Length - 1);
        Assert.DoesNotContain("RLIM_INFINITY", mainSwift, StringComparison.Ordinal);
        Assert.Contains("RLIMIT_NOFILE", mainSwift, StringComparison.Ordinal);
        Assert.Contains("registerExtraSocket", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacP2pCloudLoginManager", mainSwift, StringComparison.Ordinal);
        Assert.Contains("CCKeyDerivationPBKDF", mainSwift, StringComparison.Ordinal);
        Assert.Contains("let upnpWaitMs = responses.isEmpty ? 750 : 250", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("createBoundDualStackSocket", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality", mainSwift, StringComparison.Ordinal);
        Assert.Contains("kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange", mainSwift, StringComparison.Ordinal);
        Assert.Contains("kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("captureStaticRgbScreenshot", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("scheduleTrailingKickOnVideoQueue", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("isCompleteScreenSampleBuffer", mainSwift, StringComparison.Ordinal);
        Assert.Contains("isCompleteScreenSampleBuffer", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("macAccurateComputerName", mainSwift, StringComparison.Ordinal);
        Assert.Contains("macAccurateComputerName", p2pSwift, StringComparison.Ordinal);
        Assert.DoesNotContain("scheduleTrailingKickOnVideoQueue(delayMs: 18)", mainSwift, StringComparison.Ordinal);
        Assert.DoesNotContain("scheduleTrailingKickOnVideoQueue(delayMs: 18)", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("claimInputSeq", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("198.18.", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("codesign.keychain-db", deployScript, StringComparison.Ordinal);
        Assert.Contains("certificate leaf", deployScript, StringComparison.Ordinal);
        Assert.Contains("\nEOF_RF_CS_CNF\n", deployScript, StringComparison.Ordinal);
        Assert.Contains("inFlightPatchPackets", mainSwift, StringComparison.Ordinal);
        Assert.Contains("droppedWhileBacklogged", mainSwift, StringComparison.Ordinal);
        Assert.Contains("flushTailFrameIfNeeded", mainSwift, StringComparison.Ordinal);
        Assert.Contains("maxEncodeAttempts", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("IP_MULTICAST_IF", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("findPhysicalGatewayViaNetstat", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("httpSyncDirect", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("kDarwinIpBoundIf", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("createBoundIpv4Socket", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("openOptimalPunchSocketAndGather", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("kDarwinSoNetServiceType", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("handleNackJson", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("dynamicFpsCap", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("classifyTileForLosslessPatch", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("Darwin.poll", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("startBatchedRecvLoop", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("buildRelayHeader", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("pendingSendFrames", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("initialHelloReplied", mainSwift, StringComparison.Ordinal);
        Assert.Contains("initialHelloReplied", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacUpnpNatPmpMapper", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("lastUserInputNs", mainSwift, StringComparison.Ordinal);
        Assert.Contains("lastUserInputNs", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("convertBgraToNv12Bt709", mainSwift, StringComparison.Ordinal);
        Assert.Contains("kVTCompressionPropertyKey_AllowOpenGOP", mainSwift, StringComparison.Ordinal);
        Assert.Contains("scheduleIdleFlushIfNeeded", mainSwift, StringComparison.Ordinal);
        Assert.Contains("hasIdrNalu", mainSwift, StringComparison.Ordinal);
        Assert.DoesNotContain("CGWarpMouseCursorPosition(", mainSwift, StringComparison.Ordinal);
        Assert.DoesNotContain("CGWarpMouseCursorPosition(", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacHostFileReceiver", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("MacImaAdpcmEncoder", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("capturesAudio", mainSwift, StringComparison.Ordinal);
        Assert.Contains("capturesAudio", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("applyNetworkFeedback", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("handleFastRawControl", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("refreshLock", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("authRevoked", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("rateLimitedUntil", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("sprayPaced", p2pSwift, StringComparison.Ordinal);
        Assert.Contains("birthdayWave2Started", p2pSwift, StringComparison.Ordinal);

        var id = SshMacStreamDeployer.ParseDeviceIdentity(
            "===RF_MAC_ID_BEGIN===\nrawUuid=A1B2C3D4-E5F6-7890-ABCD-1234567890EF\nhostName=MacBook-Pro\n===RF_MAC_ID_END===",
            "fallback");
        var expectedUuid = HardwareDeviceIdentity.DeriveStableUuid("macos", "A1B2C3D4-E5F6-7890-ABCD-1234567890EF");
        Assert.Equal(expectedUuid, id.ClientDeviceId);
        Assert.Equal(HardwareDeviceIdentity.FormatDeviceCode(expectedUuid), id.DeviceCode);
        Assert.Equal("MacBook-Pro", id.HostName);

        var cfg = new RemoteFlow.Core.MacStream.MacStreamP2pDeployConfig(
            BaseUrl: "https://appscloud.cn/appscloud/",
            UserId: Guid.NewGuid(),
            AppId: "com.appscloud.remoteflow",
            KeyVersion: 1,
            ClientDeviceId: expectedUuid,
            RefreshToken: "rt_dummy",
            VmkBase64: Convert.ToBase64String(new byte[32]));
        var cfgScript = SshMacStreamDeployer.BuildConfigureP2pScript(cfg);
        Assert.Contains("umask 077", cfgScript, StringComparison.Ordinal);
        Assert.Contains("chmod 0600", cfgScript, StringComparison.Ordinal);
        Assert.Contains("mac-p2p.json", cfgScript, StringComparison.Ordinal);

        var disableScript = SshMacStreamDeployer.BuildDisableP2pScript();
        Assert.Contains("rm -f \"$P2P_CFG\"", disableScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MacStreamSession_connects_over_native_p2p_raw_udp_recovers_fec_and_delivers_lossless_patch()
    {
        var sessionKey = RandomNumberGenerator.GetBytes(32);
        const uint udpSid = 0x55AA1234;
        using var controllerSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        using var hostSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var controllerPort = ((IPEndPoint)controllerSock.LocalEndPoint!).Port;
        var hostPort = ((IPEndPoint)hostSock.LocalEndPoint!).Port;

        using var controllerCipher = new P2pPacketCipher(udpSid, sessionKey, isController: true);
        using var hostCipher = new P2pPacketCipher(udpSid, sessionKey, isController: false);

        var controllerTask = P2pHolePuncher.PunchAsync(
            controllerSock, controllerCipher, P2pNatType.PortRestrictedCone, P2pNatType.PortRestrictedCone,
            [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", hostPort, 1000)]);
        var hostTask = P2pHolePuncher.PunchAsync(
            hostSock, hostCipher, P2pNatType.PortRestrictedCone, P2pNatType.PortRestrictedCone,
            [new P2pCandidate(P2pCandidateType.Lan, "127.0.0.1", controllerPort, 1000)]);
        var links = await Task.WhenAll(controllerTask, hostTask);

        P2pReliableMux? hostMux = null;
        var hostCtlReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        hostMux = new P2pReliableMux(links[1], isController: false, onIncomingStream: async (_, service, stream) =>
        {
            if (service != P2pServiceWhitelist.MacStreamControl) return;
            var buf = new byte[4096];
            var n = await stream.ReadAsync(buf);
            if (n > 0)
            {
                hostCtlReceived.TrySetResult(true);
                var ack = "{\"t\":\"hello_ack\",\"ok\":true,\"agentVersion\":\"0.2.0\",\"agentBuild\":\"0.2.0-r27\",\"width\":1440,\"height\":900,\"pixelWidth\":2880,\"pixelHeight\":1800,\"displayCount\":1,\"activeDisplay\":0,\"screenRecording\":true,\"accessibility\":true,\"codec\":\"hevc\"}\n";
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(ack));

                // 发送一帧分片视频并故意丢弃第 0 个数据片，验证 XOR FEC 0ms 无重传恢复
                var fakeHevc = new byte[3500];
                fakeHevc[0] = 0; fakeHevc[1] = 0; fakeHevc[2] = 0; fakeHevc[3] = 1; fakeHevc[4] = 0x26;
                var chunks = WinStreamWireCodec.FragmentVideoFrame(1, fakeHevc, isKeyFrame: true, isHevc: true, cursorHiddenHint: false, timestampMs: 100, addXorParity: true);
                for (int i = 1; i < chunks.Count; i++)
                {
                    await hostMux!.SendRawDatagramAsync(chunks[i]);
                }

                // 推送 256×256 无损静态补丁控制消息
                var patch = "{\"t\":\"patch\",\"seq\":1,\"fw\":2880,\"fh\":1800,\"x\":0,\"y\":0,\"w\":256,\"h\":256,\"d\":\"AAAA\"}\n";
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(patch));
            }
        });

        await using var controllerMux = new P2pReliableMux(links[0], isController: true);
        await using var route = new P2pSessionRoute(controllerMux, P2pServiceWhitelist.MacStream, "P2P 直连 · MacBook");

        var profile = new ConnectionProfile
        {
            Name = "MacBook Pro",
            Host = "127.0.0.1",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        profile.Network.P2pTargetDeviceId = Guid.NewGuid();
        profile.Vnc.MacStream.Enabled = true;

        var patchReceivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new RemoteFlow.Protocol.Vnc.MacStreamSession(
            new RemoteFlow.Core.Sessions.SessionRequest { Profile = profile, Route = route },
            secretStore: null,
            loggerFactory: NullLoggerFactory.Instance);
        session.PatchMessageReceived += raw => patchReceivedTcs.TrySetResult(raw);

        await session.ConnectAsync();

        Assert.Equal(ConnectionState.Connected, session.State);
        Assert.Equal("hevc", session.ActiveCodec);
        Assert.Equal(2880, session.PixelWidth);
        Assert.Equal(1800, session.PixelHeight);
        Assert.Equal("0.2.0-r27", session.AgentBuild);
        Assert.True(RemoteFlow.Protocol.Vnc.MacStreamSession.IsAgentBuildAtLeast("0.2.0-r26", 26));
        Assert.False(RemoteFlow.Protocol.Vnc.MacStreamSession.IsAgentBuildAtLeast("0.2.0-r25", 26));
        Assert.Equal("{\"t\":\"mouse\",\"a\":\"down\",\"_s\":7}", RemoteFlow.Protocol.Vnc.MacStreamSession.InjectInputSeq("{\"t\":\"mouse\",\"a\":\"down\"}", 7));
        Assert.True(await hostCtlReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        var patchMsg = await patchReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("\"t\":\"patch\"", patchMsg, StringComparison.Ordinal);

        // 等待 FEC 重组完成
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (session.UdpFecRecovered == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(session.UdpFecRecovered >= 1, "原生 P2P MacStream 必须通过交错 XOR FEC 恢复丢包分片");

        await hostMux.DisposeAsync();
    }

    [Fact]
    public void P2pMacDirectRow_enables_macstream_badge_and_vnc_fallback_without_requiring_ssh_cert()
    {
        var macId = Guid.NewGuid();
        var profile = new ConnectionProfile
        {
            Name = "MacBook Air",
            Host = "127.0.0.1",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        profile.Network.P2pTargetDeviceId = macId;
        profile.Vnc.MacStream.Enabled = true;

        var row = new ConnectionItemViewModel(profile) { IsP2pOnline = true };
        Assert.True(ConnectionsPageViewModel.IsDirectFastItem(row));
        Assert.True(row.IsMacStreamEnabled);
        Assert.True(row.IsHighSpeedStream);
        Assert.True(row.CanFallbackStandardVnc);
        Assert.Equal(HardwareDeviceIdentity.FormatDeviceCode(macId), row.HostDisplay);
    }

    [Fact]
    public async Task WinStreamTcpChannel_authenticates_with_same_vault_rejects_wrong_vault_and_transfers_media_and_control()
    {
        var userId = Guid.NewGuid();
        var vmk = RandomNumberGenerator.GetBytes(32);
        var wrongVmk = RandomNumberGenerator.GetBytes(32);
        using var goodSessionA = new RemoteFlow.Infrastructure.Security.VaultSession(vmk);
        using var goodSessionB = new RemoteFlow.Infrastructure.Security.VaultSession(vmk);
        using var badSession = new RemoteFlow.Infrastructure.Security.VaultSession(wrongVmk);
        var ctxA = new P2pVaultContext(userId, "com.appscloud.remoteflow", 1, goodSessionA);
        var ctxB = new P2pVaultContext(userId, "com.appscloud.remoteflow", 1, goodSessionB);
        var ctxBad = new P2pVaultContext(userId, "com.appscloud.remoteflow", 1, badSession);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            // 1. 同一云端保险库密钥：双向认证成功并验证数据报 + 控制流收发
            var serverTask = Task.Run(async () =>
            {
                var srvClient = await listener.AcceptTcpClientAsync();
                return await WinStreamTcpChannel.AuthenticateAsServerAsync(srvClient.GetStream(), ctxB, default, srvClient);
            });
            var cliClient = new TcpClient { NoDelay = true };
            await cliClient.ConnectAsync(IPAddress.Loopback, port);
            await using var clientChannel = await WinStreamTcpChannel.AuthenticateAsClientAsync(cliClient.GetStream(), ctxA, default, cliClient);
            await using var serverChannel = await serverTask;

            var datagramTcs = new TaskCompletionSource<(byte Type, byte[] Data)>(TaskCreationOptions.RunContinuationsAsynchronously);
            clientChannel.RawDatagramReceived += (t, data) => datagramTcs.TrySetResult((t, data.ToArray()));
            clientChannel.Start();
            serverChannel.Start();

            // 控制流：客户端发 hello -> 服务端回 hello_ack
            var helloBytes = System.Text.Encoding.UTF8.GetBytes("{\"t\":\"hello\"}\n");
            await clientChannel.ControlStream.WriteAsync(helloBytes);
            var srvBuf = new byte[128];
            var srvN = await serverChannel.ControlStream.ReadAsync(srvBuf);
            Assert.Equal("{\"t\":\"hello\"}\n", System.Text.Encoding.UTF8.GetString(srvBuf, 0, srvN));

            // 原始数据报：服务端发 0x50 媒体块 -> 客户端收到原样负载
            var mediaPkt = new byte[] { (byte)P2pPacketType.MediaVideoChunk, 1, 2, 3, 4, 5 };
            await serverChannel.SendRawDatagramAsync(mediaPkt);
            var got = await datagramTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)P2pPacketType.MediaVideoChunk, got.Type);
            Assert.Equal(mediaPkt, got.Data);

            // 2. 错误保险库密钥：必须拒绝认证并抛出 CryptographicException
            var badServerTask = Task.Run(async () =>
            {
                using var srv2 = await listener.AcceptTcpClientAsync();
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    WinStreamTcpChannel.AuthenticateAsServerAsync(srv2.GetStream(), ctxB, default, srv2));
            });
            using var cli2 = new TcpClient { NoDelay = true };
            await cli2.ConnectAsync(IPAddress.Loopback, port);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                WinStreamTcpChannel.AuthenticateAsClientAsync(cli2.GetStream(), ctxBad, default, cli2));
            await badServerTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void WinStreamTunnel_provider_and_item_flags_match_lan_and_jump_profiles()
    {
        var provider = new RemoteFlow.Protocol.Vnc.WinStreamTunnelSessionProvider(NullLoggerFactory.Instance);
        Assert.Equal(RemoteFlow.Core.Sessions.SessionKind.WinStreamTunnel, provider.Kind);

        var loopbackManaged = new ConnectionProfile
        {
            Name = "WinP2pOnly",
            Host = "127.0.0.1",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
        };
        loopbackManaged.Network.P2pTargetDeviceId = Guid.NewGuid();
        Assert.False(provider.CanOpen(loopbackManaged));
        var rowLoopback = new ConnectionItemViewModel(loopbackManaged);
        Assert.False(rowLoopback.CanConnectWinStreamTunnel);
        Assert.False(rowLoopback.HasWinStreamJumpFallback);

        var hybridWin = new ConnectionProfile
        {
            Name = "WinHybrid",
            Host = "10.0.0.100",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
        };
        hybridWin.Network.P2pTargetDeviceId = Guid.NewGuid();
        hybridWin.Network.JumpConnectionId = Guid.NewGuid();
        Assert.True(provider.CanOpen(hybridWin));
        var rowHybrid = new ConnectionItemViewModel(hybridWin) { IsP2pOnline = false };
        Assert.True(rowHybrid.CanConnectWinStreamTunnel);
        Assert.True(rowHybrid.HasWinStreamJumpFallback);
        Assert.Equal("SSH 隧道可用", rowHybrid.DirectStatusLabel);
    }

    [Fact]
    public void WinStreamAudioCodec_roundtrips_48k_stereo_and_detects_silence_dtx()
    {
        var silence = new short[WinStreamAudioCodec.FrameInterleavedShorts];
        Assert.True(WinStreamAudioCodec.IsSilent(silence));

        // 构造 440 Hz（左）+ 880 Hz（右）20 ms 立体声正弦波验证 ADPCM 编解码保真度
        var pcm = new short[WinStreamAudioCodec.FrameInterleavedShorts];
        for (int i = 0; i < WinStreamAudioCodec.FrameSamplesPerChannel; i++)
        {
            double t = i / (double)WinStreamAudioCodec.SampleRate;
            pcm[i * 2] = (short)(Math.Sin(2 * Math.PI * 440.0 * t) * 18000);
            pcm[i * 2 + 1] = (short)(Math.Sin(2 * Math.PI * 880.0 * t) * 14000);
        }
        Assert.False(WinStreamAudioCodec.IsSilent(pcm));

        int lIdx = 0, rIdx = 0;
        var pkt = WinStreamAudioCodec.EncodeStereoFrame(pcm, sequence: 42, timestampMs: 12345, ref lIdx, ref rIdx);
        Assert.Equal(WinStreamAudioCodec.EncodedPacketBytes, pkt.Length);
        Assert.Equal((byte)P2pPacketType.MediaAudioChunk, pkt[0]);

        var decoded = new short[WinStreamAudioCodec.FrameInterleavedShorts];
        Assert.True(WinStreamAudioCodec.TryDecodeStereoFrame(pkt, decoded, out var seq, out var tsMs));
        Assert.Equal((ushort)42, seq);
        Assert.Equal(12345u, tsMs);

        // 验证信噪比（SNR > 20 dB）确保左/右声道均无相位反转或错位
        double signalPow = 0, noisePow = 0;
        for (int i = 0; i < pcm.Length; i++)
        {
            signalPow += (double)pcm[i] * pcm[i];
            double err = pcm[i] - decoded[i];
            noisePow += err * err;
        }
        double snrDb = 10.0 * Math.Log10(signalPow / Math.Max(1.0, noisePow));
        Assert.True(snrDb > 20.0, $"IMA-ADPCM 48kHz 立体声往返 SNR 过低：{snrDb:0.0} dB");
    }

    [Fact]
    public void WinStreamWireCodec_dynamic_fec_group_sizes_and_pre_fec_loss_window_stats()
    {
        var payload = new byte[12_000]; // 约 10 个分片
        RandomNumberGenerator.Fill(payload);

        // 动态 FEC 组大小 3（高丢包模式）：每 3 个数据片 1 个 XOR 校验片 → 共 4 个校验片
        var chunks3 = WinStreamWireCodec.FragmentVideoFrame(
            frameId: 10, payload, isKeyFrame: true, isHevc: true,
            cursorHiddenHint: false, timestampMs: 200, addXorParity: true, fecGroupSize: 3);
        int dataCount = chunks3[0][8];
        int parityCount = chunks3[0][9];
        Assert.Equal((dataCount + 2) / 3, parityCount);

        // 模拟每组丢 1 个数据包（共丢 2 个），验证强 FEC 模式仍可 0ms 完整恢复，并由 ConsumeWindowStats 上报真实丢包率
        var assembler = new WinStreamWireCodec.VideoFrameAssembler();
        byte[]? assembledPayload = null;
        for (int i = 0; i < chunks3.Count; i++)
        {
            if (i == 0 || i == 3) continue; // 分别丢弃第 0 组和第 1 组的 1 个数据包
            if (assembler.TryPushChunk(chunks3[i], out var f))
                assembledPayload = f.Payload;
        }
        Assert.NotNull(assembledPayload);
        Assert.Equal(payload, assembledPayload);
        Assert.Equal(2, assembler.FecRecoveredCount);

        var (lossRate, bytes) = assembler.ConsumeWindowStats();
        Assert.True(lossRate > 0.10, $"丢 2 个包后窗口前置丢包率应 >10%，实际={lossRate:P1}");
        Assert.Equal(payload.Length, bytes);

        // 零丢包关闭 FEC（fecGroupSize=0 / addXorParity=false）不产生任何校验片
        var chunks0 = WinStreamWireCodec.FragmentVideoFrame(
            frameId: 11, payload, isKeyFrame: false, isHevc: true,
            cursorHiddenHint: false, timestampMs: 216, addXorParity: false, fecGroupSize: 0);
        Assert.Equal(0, chunks0[0][9]);
    }

    [Fact]
    public async Task UpnpNatPmpMapper_parses_igd_xml_and_HolePuncher_cracks_dual_symmetric_loopback()
    {
        const string igdXml = """
            <root><device><serviceList>
              <service>
                <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>
                <controlURL>/ctl/IPConn</controlURL>
              </service>
            </serviceList></device></root>
            """;
        var (st, ctrl) = UpnpNatPmpMapper.ParseWanIpConnectionService(igdXml);
        Assert.Equal("urn:schemas-upnp-org:service:WANIPConnection:1", st);
        Assert.Equal("/ctl/IPConn", ctrl);

        Assert.True(UpnpNatPmpMapper.IsPrivateOrLoopbackIpv4(IPAddress.Parse("100.64.1.2")));
        Assert.True(UpnpNatPmpMapper.IsPrivateOrLoopbackIpv4(IPAddress.Parse("192.168.1.1")));
        Assert.False(UpnpNatPmpMapper.IsPrivateOrLoopbackIpv4(IPAddress.Parse("1.1.1.1")));

        // 双边 Symmetric ↔ Symmetric 打洞链路回归：故意给对端偏移 2 个端口模拟对称 NAT 换口，
        // 验证双边生日+步长预测在 200ms 触发并精准命中真实端口，成功建立端到端加密直连。
        var key = RandomNumberGenerator.GetBytes(32);
        const uint sid = 0x77BB4411;
        using var aSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        using var bSock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var aPort = ((IPEndPoint)aSock.LocalEndPoint!).Port;
        var bPort = ((IPEndPoint)bSock.LocalEndPoint!).Port;
        var aFakeBase = aPort > 2000 ? aPort - 2 : aPort + 2;
        var bFakeBase = bPort > 2000 ? bPort - 2 : bPort + 2;

        using var aCipher = new P2pPacketCipher(sid, key, isController: true);
        using var bCipher = new P2pPacketCipher(sid, key, isController: false);

        var tA = P2pHolePuncher.PunchAsync(
            aSock, aCipher, P2pNatType.Symmetric, P2pNatType.Symmetric,
            [new P2pCandidate(P2pCandidateType.ServerReflexive, "127.0.0.1", bFakeBase, 500)],
            directTimeout: TimeSpan.FromSeconds(4), totalTimeout: TimeSpan.FromSeconds(5),
            remoteBasePort: bFakeBase, remotePortStride: 1);
        var tB = P2pHolePuncher.PunchAsync(
            bSock, bCipher, P2pNatType.Symmetric, P2pNatType.Symmetric,
            [new P2pCandidate(P2pCandidateType.ServerReflexive, "127.0.0.1", aFakeBase, 500)],
            directTimeout: TimeSpan.FromSeconds(4), totalTimeout: TimeSpan.FromSeconds(5),
            remoteBasePort: aFakeBase, remotePortStride: 1);

        var links = await Task.WhenAll(tA, tB);
        Assert.True(links[0].Diagnostics.UsedBirthdayAttack || links[1].Diagnostics.UsedBirthdayAttack);
        links[0].Dispose();
        links[1].Dispose();
    }

    [Fact]
    public void AppsCloudP2pSignalingClient_parses_peer_changed_sse_event_and_rejects_malformed()
    {
        var devId = Guid.NewGuid();
        var json = $$"""
            {
              "action": "online",
              "deviceId": "{{devId}}",
              "clientDeviceId": "hw-win-001",
              "deviceName": "HPC",
              "platform": "windows",
              "appVersion": "0.51.0",
              "agentMode": "service",
              "capabilities": ["winstream", "rdp"],
              "natType": "PortRestrictedCone",
              "hasIpv6": true,
              "protocolVersion": 1,
              "lastSeenUtc": "2026-12-26T12:00:00Z"
            }
            """;

        Assert.True(AppsCloudP2pSignalingClient.TryParsePeerChangeEvent(json, out var evt));
        Assert.NotNull(evt);
        Assert.Equal("online", evt!.Action);
        Assert.Equal(devId, evt.DeviceId);
        Assert.Equal("hw-win-001", evt.ClientDeviceId);
        Assert.Equal("HPC", evt.DeviceName);
        Assert.Equal(P2pNatType.PortRestrictedCone, evt.NatType);
        Assert.True(evt.HasIpv6);
        Assert.Equal(["winstream", "rdp"], evt.Capabilities);

        Assert.False(AppsCloudP2pSignalingClient.TryParsePeerChangeEvent("{}", out _));
        Assert.False(AppsCloudP2pSignalingClient.TryParsePeerChangeEvent("not-json", out _));
    }

    [Fact]
    public async Task AppsCloudClient_refresh_sends_idempotency_key_and_retries_transient_error_with_same_key()
    {
        var capturedKeys = new List<string>();
        var refreshAttempts = 0;

        using var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/auth/refresh", StringComparison.Ordinal))
            {
                var attempt = Interlocked.Increment(ref refreshAttempts);
                Assert.True(req.Headers.TryGetValues("X-Idempotency-Key", out var vals));
                var key = Assert.Single(vals);
                Assert.False(string.IsNullOrWhiteSpace(key));
                capturedKeys.Add(key);

                if (attempt == 1)
                {
                    throw new HttpRequestException("Simulated transient network timeout after server commit");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"accessToken":"acc-2","refreshToken":"ref-2","expiresAt":"2099-01-01T00:00:00Z"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/vault/status", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"exists":true,"currentKeyVersion":1,"hasPasswordEnvelope":true,"hasRecoveryEnvelope":true,"requireDeviceApproval":false,"thisDeviceApproved":true}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var tokenStore = new InMemoryCloudTokenStore(new CloudSession("user@example.com", Guid.NewGuid(), "ref-1", "dev-1"));
        var endpoint = new CloudEndpoint { BaseUrl = "https://sync.appscloud.cn" };
        var client = new AppsCloudClient(http, endpoint, tokenStore, NullLogger<AppsCloudClient>.Instance);

        var status = await client.GetVaultStatusAsync();
        Assert.True(status.Exists);
        Assert.Equal(2, refreshAttempts);
        Assert.Equal(2, capturedKeys.Count);
        Assert.Equal(capturedKeys[0], capturedKeys[1]);
        var updatedSession = await tokenStore.GetAsync();
        Assert.Equal("ref-2", updatedSession!.RefreshToken);
    }

    [Fact]
    public async Task AppsCloudClient_refresh_survives_caller_cancel_and_reuses_seeded_access_token()
    {
        var refreshHits = 0;
        var refreshEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRefreshReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new AsyncFakeHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/auth/refresh", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref refreshHits);
                refreshEntered.TrySetResult(true);
                await allowRefreshReply.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"accessToken":"acc-new","refreshToken":"ref-rotated-2","expiresAt":"2099-01-01T00:00:00Z"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/vault/status", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"exists":true,"currentKeyVersion":1,"hasPasswordEnvelope":true,"hasRecoveryEnvelope":true,"requireDeviceApproval":false,"thisDeviceApproved":true}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var tokenStore = new InMemoryCloudTokenStore(new CloudSession("ref-1", Guid.NewGuid(), "remoteflow", "dev-1"));
        var endpoint = new CloudEndpoint { BaseUrl = "https://sync.appscloud.cn" };
        var client = new AppsCloudClient(http, endpoint, tokenStore, NullLogger<AppsCloudClient>.Instance);

        // 1. 模拟后台服务正在刷新的中途，主界面触发 PauseSignalingKeepSessionsAsync 取消了调用方 ct：
        //    /api/v1/auth/refresh 不得被中断，必须完整落盘 ref-rotated-2，且 WaitPendingRefreshAsync 必须等到落盘后再放行。
        using var callerCts = new CancellationTokenSource();
        var inflightCall = client.GetVaultStatusAsync(callerCts.Token);
        await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        callerCts.Cancel();

        var waitTask = client.WaitPendingRefreshAsync();
        Assert.False(waitTask.IsCompleted);
        allowRefreshReply.TrySetResult(true);
        await waitTask.WaitAsync(TimeSpan.FromSeconds(3));

        try { await inflightCall; } catch (OperationCanceledException) { }
        Assert.Equal("ref-rotated-2", (await tokenStore.GetAsync())!.RefreshToken);
        var (cachedAccess, cachedExp) = client.TryGetCachedAccessToken();
        Assert.Equal("acc-new", cachedAccess);
        Assert.True(cachedExp > DateTimeOffset.UtcNow.AddYears(1));

        // 2. 新客户端通过 SeedAccessToken 承接已缓存 AccessToken 后，不应再次触发 /api/v1/auth/refresh。
        var client2 = new AppsCloudClient(http, endpoint, tokenStore, NullLogger<AppsCloudClient>.Instance);
        client2.SeedAccessToken(cachedAccess, cachedExp);
        var status = await client2.GetVaultStatusAsync();
        Assert.True(status.Exists);
        Assert.Equal(1, refreshHits);
    }

    [Fact]
    public void VideoFrameAssembler_emits_selective_nack_for_burst_loss_and_completes_on_resend()
    {
        var payload = new byte[1260 * 10 + 300];
        RandomNumberGenerator.Fill(payload);
        var chunks = WinStreamWireCodec.FragmentVideoFrame(
            frameId: 42,
            encodedFrame: payload,
            isKeyFrame: true,
            isHevc: true,
            cursorHiddenHint: false,
            timestampMs: 1234,
            addXorParity: false);

        var assembler = new WinStreamWireCodec.VideoFrameAssembler();
        // 模拟突发丢失第 2、5 两个分片，其余分片全部到达
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i is 2 or 5) continue;
            Assert.False(assembler.TryPushChunk(chunks[i], out _));
        }

        Assert.True(assembler.TryDequeuePendingNack(out var nackFid, out var missing));
        Assert.Equal(42u, nackFid);
        Assert.Contains((ushort)2, missing);
        Assert.Contains((ushort)5, missing);
        Assert.False(assembler.TryDequeuePendingNack(out _, out _));

        // 仅定点补发丢失的 2 个分片后整帧无损重组完成（零 IDR 风暴）
        Assert.False(assembler.TryPushChunk(chunks[2], out _));
        Assert.True(assembler.TryPushChunk(chunks[5], out var frame));
        Assert.Equal(42u, frame.FrameId);
        Assert.True(frame.IsKeyFrame);
        Assert.Equal(payload, frame.Payload);

        // 验证超清原画档位未被削弱
        var ultra = RemoteFlow.Core.WinStream.WinStreamProtocol.GetQualityProfile(RemoteFlow.Core.WinStream.WinStreamQuality.Ultra);
        Assert.Equal((3840, 2160, 60, 50_000), ultra);
    }

    [Fact]
    public void ConnectionItemViewModel_P2pMacAndWindows_ExposeManagementDeviceNameAndType()
    {
        var macProfile = new ConnectionProfile
        {
            Name = "Mac Mini",
            Host = "127.0.0.1",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        macProfile.Network.P2pTargetDeviceId = Guid.NewGuid();
        macProfile.Network.P2pTargetDeviceName = "Piaohj的Mac mini";

        var transientMac = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(macProfile)
        {
            IsTransientP2pPeer = true,
            IsP2pOnline = true,
            P2pPlatform = "macos",
            P2pAgentMode = "agent",
            P2pAgentVersion = "0.2.0-r44",
            P2pReportedDeviceName = "Piaohj的Mac mini",
        };
        Assert.True(transientMac.IsMacDirectConnection);
        Assert.True(transientMac.HasMacStreamManagement);
        Assert.True(transientMac.IsMacStreamEnabled);
        Assert.False(transientMac.CanUnbindP2pTarget);
        Assert.Equal("Piaohj的Mac mini", transientMac.DetailDeviceName);
        Assert.Contains("macOS", transientMac.DeviceTypeDisplay, StringComparison.Ordinal);
        Assert.Contains("轻代理", transientMac.DeviceTypeDisplay, StringComparison.Ordinal);
        Assert.Contains("设备名称：Piaohj的Mac mini", transientMac.NameColumnToolTip, StringComparison.Ordinal);
        Assert.Contains("设备类型：", transientMac.NameColumnToolTip, StringComparison.Ordinal);

        var savedMac = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(macProfile)
        {
            IsTransientP2pPeer = false,
            IsP2pOnline = true,
            P2pPlatform = "macos",
            P2pAgentMode = "agent",
            P2pReportedDeviceName = "Piaohj的Mac mini",
        };
        Assert.True(savedMac.HasMacStreamManagement);
        Assert.True(savedMac.CanUnbindP2pTarget);
    }

    [Fact]
    public void SshMacStreamDeployer_DescribeFailure_DetectsWindowsCmdShError()
    {
        var winSsh = new ConnectionProfile
        {
            Name = "WinJump",
            Host = "win-jump.example.local",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            DeviceType = DeviceType.WindowsPc,
        };

        var msg = SshMacStreamDeployer.DescribeFailure(
            "部署 Mac 高速画面轻代理失败",
            exitCode: 1,
            stderr: "'sh' is not recognized as an internal or external command",
            sshProfile: winSsh);

        Assert.Contains("Windows", msg, StringComparison.Ordinal);
        Assert.Contains("WinJump", msg, StringComparison.Ordinal);
        Assert.Contains("win-jump.example.local", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionEditor_MacSshOptions_ExcludesWindowsAndPreservesUnlinkedSentinel()
    {
        var winSsh = new ConnectionProfile
        {
            Name = "Win Jump",
            Host = "jump.example.local",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            DeviceType = DeviceType.WindowsPc,
        };
        var linuxSsh = new ConnectionProfile
        {
            Name = "Alpha Linux",
            Host = "linux.example.local",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            DeviceType = DeviceType.Linux,
        };
        var macSsh = new ConnectionProfile
        {
            Name = "Zeta Mac Mini",
            Host = "mac.example.local",
            Port = 22,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Ssh,
            DeviceType = DeviceType.Mac,
        };
        var vnc = new ConnectionProfile
        {
            Name = "Mac Mini VNC",
            Host = "mac.example.local",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Mac,
        };
        var unlinkedId = RemoteFlow.Core.MacStream.MacStreamOptions.UnlinkedSshId;
        vnc.Vnc.MacStream.LinkedSshProfileId = unlinkedId;

        var editor = new RemoteFlow.Presentation.ViewModels.ConnectionEditorViewModel(
            existing: vnc,
            credentials: [],
            groups: [],
            tags: [],
            defaults: new AppSettings(),
            jumpCandidates: [winSsh, linuxSsh, macSsh]);

        Assert.Equal(unlinkedId, editor.MacSshOptions[0].Id);
        Assert.Equal("无", editor.MacSshOptions[0].Name);
        Assert.Equal(unlinkedId, editor.SelectedMacSsh?.Id);
        Assert.DoesNotContain(editor.MacSshOptions, o => o.Id == winSsh.Id);
        // Mac SSH 应排在 Linux SSH 前面（紧跟在「无」「自动匹配」之后）
        Assert.Equal(macSsh.Id, editor.MacSshOptions[2].Id);

        var built = editor.Build();
        Assert.NotNull(built);
        Assert.True(built!.Vnc.MacStream.IsSshExplicitlyUnlinked);
        Assert.Equal(unlinkedId, built.Vnc.MacStream.LinkedSshProfileId);
    }

    [Fact]
    public void ConnectionItemViewModel_MacP2pOrMacStream_AlwaysResolvesAppleIcon()
    {
        var unknownMacVnc = new ConnectionProfile
        {
            Name = "MacBook Air",
            Host = "macbook.example.local",
            Port = 5900,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Vnc,
            DeviceType = DeviceType.Unknown,
        };
        var item = new RemoteFlow.Presentation.ViewModels.ConnectionItemViewModel(unknownMacVnc);
        // 未绑定 P2P 且未部署 MacStream 前为普通 VNC 图标
        Assert.NotEqual("DeviceIcon.Mac", item.DeviceIconKey);

        // 一旦识别为 macOS 托管设备，动态切为 Apple 图标（避免两台 Mac 一个苹果图标一个 VNC 图标）
        unknownMacVnc.Network.P2pTargetDeviceId = Guid.NewGuid();
        item.P2pPlatform = "macos";
        item.P2pAgentMode = "agent";
        Assert.Equal("DeviceIcon.Mac", item.DeviceIconKey);
    }

    [Fact]
    public async Task LazyP2pSessionRoute_OpenAsync_FallsBackToClassicDirectEndpointOnP2pFailure()
    {
        var failingFactory = new FailingP2pRouteFactory();
        await using var route = new LazyP2pSessionRoute(
            failingFactory,
            Guid.NewGuid(),
            "MacBook Air",
            P2pServiceWhitelist.Vnc,
            fallbackRouteFactory: _ => Task.FromResult<RemoteFlow.Core.Sessions.ISessionRoute?>(null));

        var ep = await route.OpenAsync("macbook.example.local", 5900, CancellationToken.None);
        Assert.Equal("macbook.example.local", ep.Host);
        Assert.Equal(5900, ep.Port);
    }

    private sealed class FailingP2pRouteFactory : IP2pRouteFactory
    {
        public Guid CurrentDeviceId => Guid.NewGuid();
        public Task<RemoteFlow.Core.Sessions.ISessionRoute> CreateP2pRouteAsync(
            Guid targetDeviceId,
            string targetDeviceName,
            string serviceName,
            CancellationToken cancellationToken = default)
            => Task.FromException<RemoteFlow.Core.Sessions.ISessionRoute>(new InvalidOperationException("Symmetric NAT timeout"));
    }

    private sealed class AsyncFakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class InMemoryCloudTokenStore(CloudSession? initial) : ICloudTokenStore
    {
        private CloudSession? _current = initial;
        public Task<CloudSession?> GetAsync(CancellationToken ct = default) => Task.FromResult(_current);
        public Task SetAsync(CloudSession session, CancellationToken ct = default) { _current = session; return Task.CompletedTask; }
        public Task ClearAsync(CancellationToken ct = default) { _current = null; return Task.CompletedTask; }
    }
}
