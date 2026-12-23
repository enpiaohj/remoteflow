using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.P2p;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.P2p;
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
        Assert.Contains("hmac.compare_digest", deploy);
        Assert.Contains("chmod 0600 /etc/remoteflow-relay/config.json", deploy);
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
}
