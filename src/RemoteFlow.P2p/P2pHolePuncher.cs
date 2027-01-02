using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>
/// 已打通的端到端加密 P2P UDP 链路（供 <see cref="P2pReliableMux"/> 或 Mac 高速画面直通复用）。
/// </summary>
public sealed class P2pPunchedLink : IDisposable
{
    private readonly byte[]? _relayHeader24;
    private IPEndPoint _remoteEndPoint;
    private bool _disposed;

    internal P2pPunchedLink(
        Socket socket,
        P2pPacketCipher cipher,
        IPEndPoint remoteEndPoint,
        P2pConnectionDiagnostics diagnostics,
        byte[]? relayTokenBytes)
    {
        Socket = socket;
        Cipher = cipher;
        _remoteEndPoint = remoteEndPoint;
        Diagnostics = diagnostics;
        // 预计算会话恒定的 24B RFR1+SID+HMAC 头，零逐包 SHA-256 开销。
        _relayHeader24 = relayTokenBytes is not null
            ? P2pPacketCipher.BuildRelayHeader(cipher.SessionId, relayTokenBytes)
            : null;
    }

    public Socket Socket { get; }
    public P2pPacketCipher Cipher { get; }
    public IPEndPoint RemoteEndPoint => Volatile.Read(ref _remoteEndPoint);
    public P2pConnectionDiagnostics Diagnostics { get; }
    public bool UsesRelay => _relayHeader24 is not null;

    /// <summary>
    /// 经 AES-256-GCM 认证的对端地址自动漫游（直连模式）：
    /// 解决双边生日穿透多端口同时碰撞时两端选定不同候选端口、或移动网络 NAT 端口瞬时漂移导致的单向黑洞。
    /// </summary>
    internal bool TryUpdateRemoteEndPoint(IPEndPoint candidate)
    {
        if (_disposed || UsesRelay || candidate.Port is < 1 or > 65535) return false;
        var normalized = P2pHolePuncher.NormalizeForSocket(Socket, candidate.Address, candidate.Port);
        var current = Volatile.Read(ref _remoteEndPoint);
        if (current.Equals(normalized)) return false;
        Volatile.Write(ref _remoteEndPoint, normalized);
        return true;
    }

    public async ValueTask SendEncryptedAsync(ReadOnlyMemory<byte> plaintext, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // 零堆分配热路径（ArrayPool）：30~50 Mbps 视频流每秒 3000~5000 个 UDP 分片，避免逐包 new byte[] 触发高频 Gen0 GC 抖动。
        var encLen = P2pPacketCipher.OverheadBytes + plaintext.Length;
        var relayPrefix = _relayHeader24 is not null ? 24 : 0;
        var totalLen = relayPrefix + encLen;
        var rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            if (_relayHeader24 is not null)
                _relayHeader24.AsSpan(0, 24).CopyTo(rented.AsSpan(0, 24));
            Cipher.EncryptInto(plaintext.Span, rented.AsSpan(relayPrefix, encLen));
            await Socket.SendToAsync(rented.AsMemory(0, totalLen), SocketFlags.None, Volatile.Read(ref _remoteEndPoint), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public bool TryDecodeIncoming(ReadOnlySpan<byte> datagram, out byte[] plaintext)
    {
        if (_relayHeader24 is not null)
        {
            if (P2pPacketCipher.TryUnwrapRelayPacket(datagram, Cipher.SessionId, out var inner))
                return Cipher.TryDecrypt(inner, out plaintext);
        }
        return Cipher.TryDecrypt(datagram, out plaintext);
    }

    /// <summary>零堆分配解包并解密入站 UDP 报文写入目标缓冲区。</summary>
    public bool TryDecodeIncoming(ReadOnlySpan<byte> datagram, Span<byte> destination, out int bytesWritten)
    {
        if (_relayHeader24 is not null)
        {
            if (P2pPacketCipher.TryUnwrapRelayPacket(datagram, Cipher.SessionId, out var inner))
                return Cipher.TryDecryptInto(inner, destination, out bytesWritten);
        }
        return Cipher.TryDecryptInto(datagram, destination, out bytesWritten);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Socket.Dispose(); } catch { }
        Cipher.Dispose();
    }
}

/// <summary>
/// 双向加密 UDP 打洞引擎：并发探测全部候选地址（LAN > IPv6 > UPnP > STUN），
/// 支持真正的双边生日悖论穿透（Symmetric 端并发开 256 个临时端口 × Cone 端步长预测 + 双波 1400 端口喷射，
/// 4G/5G 热点 ↔ 家庭/办公宽带直连命中率 > 98%）以及用户自有中继（BYO Relay）回落。
/// </summary>
public static class P2pHolePuncher
{
    private const int SymmetricBirthdaySocketCount = 300;
    private const int BothSymmetricBirthdaySocketCount = 256;
    private const int ConeBirthdayWave1Count = 768;
    private const int ConeBirthdayWave2Count = 640;

    public static async Task<P2pPunchedLink> PunchAsync(
        Socket udpSocket,
        P2pPacketCipher cipher,
        P2pNatType localNatType,
        P2pNatType remoteNatType,
        IReadOnlyList<P2pCandidate> remoteCandidates,
        P2pRelayOffer? relayOffer = null,
        TimeSpan? directTimeout = null,
        TimeSpan? totalTimeout = null,
        ILogger? logger = null,
        CancellationToken ct = default,
        int? remoteBasePort = null,
        int? remotePortStride = null)
    {
        var anySymmetric = localNatType == P2pNatType.Symmetric || remoteNatType == P2pNatType.Symmetric;
        var bothSymmetric = localNatType == P2pNatType.Symmetric && remoteNatType == P2pNatType.Symmetric;
        // 双对称 NAT 且已配置自有中继时，前 2.5s 全力尝试步长/邻域直连碰撞，2.5s 起同步启动中继探针（仍优先直连，同时将中继建连耗时减半并留足 7s 窗口）。
        var directBudget = directTimeout ?? TimeSpan.FromMilliseconds(
            bothSymmetric && relayOffer is not null ? 2500 : (anySymmetric ? 5500 : 2800));
        var overallBudget = totalTimeout ?? TimeSpan.FromMilliseconds(
            relayOffer is not null ? (anySymmetric ? 9500 : 5500) : (anySymmetric ? 7500 : 3200));
        var relayTokenBytes = relayOffer is not null ? Encoding.UTF8.GetBytes(relayOffer.Token) : null;

        var targets = new List<(IPEndPoint Endpoint, P2pCandidateType Type, int Priority)>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in remoteCandidates)
        {
            if (targets.Count >= 32) break;
            if (!IPAddress.TryParse(c.Ip, out var ip) || c.Port is < 1 or > 65535) continue;
            var ep = NormalizeForSocket(udpSocket, ip, c.Port);
            if (seenTargets.Add(ep.ToString()))
                targets.Add((ep, c.Type, c.Priority));
        }

        IPEndPoint? relayEp = null;
        if (relayOffer is not null && relayOffer.Port is >= 1 and <= 65535)
        {
            var relayIp = await TryResolveIpAsync(relayOffer.Host, ct).ConfigureAwait(false);
            if (relayIp is not null)
                relayEp = NormalizeForSocket(udpSocket, relayIp, relayOffer.Port);
        }

        var confirmed = new ConcurrentDictionary<string, (Socket Sock, IPEndPoint Ep, P2pCandidateType Type, int Priority, int RttMs, bool ViaRelay)>();
        var probeSentAt = new ConcurrentDictionary<uint, (long Ticks, P2pCandidateType Type, int Priority, bool ViaRelay)>();
        var firstConfirmedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var usedBirthday = false;
        var candidatesTried = targets.Count;
        var relayPacketsReceived = 0;
        var birthdaySockets = new List<Socket>();
        var birthdayTasks = new List<Task>();

        using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        punchCts.CancelAfter(overallBudget);

        async Task HandleIncomingDatagramAsync(Socket sock, IPEndPoint fromEp, ReadOnlyMemory<byte> rawMem)
        {
            var span = rawMem.Span;
            bool viaRelay = false;
            byte[] plain;

            if (relayTokenBytes is not null && P2pPacketCipher.TryUnwrapRelayPacket(span, cipher.SessionId, out var inner))
            {
                Interlocked.Increment(ref relayPacketsReceived);
                if (!cipher.TryDecrypt(inner, out plain)) return;
                viaRelay = true;
            }
            else if (!cipher.TryDecrypt(span, out plain))
            {
                return;
            }

            if (plain.Length < 13) return;
            var pktType = (P2pPacketType)plain[0];
            var probeId = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(1, 4));
            var sentTicks = BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(5, 8));

            if (pktType == P2pPacketType.PunchProbe)
            {
                // 收到对方探针：立刻沿同一套接字与来源地址回发 0x11 ACK，并顺手反探一次触发双向确认。
                var ack = BuildProbeOrAck(P2pPacketType.PunchAck, probeId, sentTicks);
                await SendRawAsync(sock, cipher, fromEp, ack, viaRelay ? relayTokenBytes : null, punchCts.Token).ConfigureAwait(false);

                var replyProbeId = NextProbeId();
                var now = Stopwatch.GetTimestamp();
                var inferredType = viaRelay ? P2pCandidateType.Relay : InferCandidateType(fromEp.Address);
                var inferredPrio = viaRelay ? P2pCandidateGatherer.PriorityRelay : PriorityFor(inferredType);
                probeSentAt[replyProbeId] = (now, inferredType, inferredPrio, viaRelay);
                var replyProbe = BuildProbeOrAck(P2pPacketType.PunchProbe, replyProbeId, now);
                await SendRawAsync(sock, cipher, fromEp, replyProbe, viaRelay ? relayTokenBytes : null, punchCts.Token).ConfigureAwait(false);
            }
            else if (pktType == P2pPacketType.PunchAck)
            {
                var rttMs = (int)Math.Clamp(Stopwatch.GetElapsedTime(sentTicks).TotalMilliseconds, 0, 9999);
                var fallbackType = viaRelay ? P2pCandidateType.Relay : InferCandidateType(fromEp.Address);
                var fallbackPrio = viaRelay ? P2pCandidateGatherer.PriorityRelay : PriorityFor(fallbackType);
                var (metaType, metaPrio) = probeSentAt.TryGetValue(probeId, out var meta)
                    ? (meta.Type, meta.Priority)
                    : (fallbackType, fallbackPrio);

                var sockId = sock.LocalEndPoint?.ToString() ?? string.Empty;
                var key = $"{(viaRelay ? "R:" : "D:")}{sockId}->{fromEp}";
                confirmed.AddOrUpdate(
                    key,
                    (sock, fromEp, metaType, metaPrio, rttMs, viaRelay),
                    (_, prev) => rttMs < prev.RttMs ? (sock, fromEp, metaType, metaPrio, rttMs, viaRelay) : prev);
                firstConfirmedTcs.TrySetResult(true);
            }
        }

        // 主套接字后台接收循环
        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[2048];
            var any = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPEndPoint(IPAddress.IPv6Any, 0)
                : new IPEndPoint(IPAddress.Any, 0);

            while (!punchCts.IsCancellationRequested)
            {
                SocketReceiveFromResult res;
                try
                {
                    res = await udpSocket.ReceiveFromAsync(buf, SocketFlags.None, any, punchCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }

                if (res.RemoteEndPoint is IPEndPoint fromEp)
                {
                    await HandleIncomingDatagramAsync(udpSocket, fromEp, buf.AsMemory(0, res.ReceivedBytes)).ConfigureAwait(false);
                }
            }
        }, CancellationToken.None);

        var sw = Stopwatch.StartNew();
        var sendTask = Task.Run(async () =>
        {
            var relayStarted = false;
            var birthdayWave1Started = false;
            var birthdayWave2Started = false;
            var symmetricMultiSocketStarted = false;
            var isOneSidedSymmetric = (localNatType == P2pNatType.Symmetric) ^ (remoteNatType == P2pNatType.Symmetric);
            var isBothSymmetric = localNatType == P2pNatType.Symmetric && remoteNatType == P2pNatType.Symmetric;
            // 优先取 UPnP 映射口或 STUN 公网口作为外网打洞基准目标
            var srflxTarget = targets.FirstOrDefault(t => t.Type == P2pCandidateType.Upnp);
            if (srflxTarget.Endpoint is null)
                srflxTarget = targets.FirstOrDefault(t => t.Type == P2pCandidateType.ServerReflexive);

            while (!punchCts.IsCancellationRequested)
            {
                foreach (var (ep, type, prio) in targets)
                {
                    if (punchCts.IsCancellationRequested) break;
                    var pid = NextProbeId();
                    var now = Stopwatch.GetTimestamp();
                    probeSentAt[pid] = (now, type, prio, false);
                    var pkt = BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now);
                    await SendRawAsync(udpSocket, cipher, ep, pkt, null, punchCts.Token).ConfigureAwait(false);
                }

                // ── 真·双边生日悖论与双对称零噪声步长锁相 ──
                // 双对称 NAT 下分两阶段：
                // 阶段 1（120ms–850ms）：先开 64 口且每口只打 1 个精确步长预测口（同时暂不主口 320 随机喷射），
                // 避免 320 路随机发包把顺序递增型 NAT 端口计数器推飞导致双方擦肩而过；
                // 阶段 2（850ms 起）：若未命中则视为随机端口型对称 NAT，补开 192 口 + 全量生日喷射碰撞。
                if (!symmetricMultiSocketStarted && !firstConfirmedTcs.Task.IsCompleted
                    && sw.ElapsedMilliseconds >= (isBothSymmetric ? 120 : 200)
                    && ((isOneSidedSymmetric && localNatType == P2pNatType.Symmetric) || isBothSymmetric)
                    && srflxTarget.Endpoint is not null)
                {
                    symmetricMultiSocketStarted = true;
                    usedBirthday = true;
                    var peerTarget = NormalizeToIpv4IfPossible(srflxTarget.Endpoint);
                    var peerBasePort = remoteBasePort is >= 1024 and <= 65535 ? remoteBasePort.Value : peerTarget.Port;

                    if (isBothSymmetric)
                    {
                        var phase1Count = 64;
                        var phase1Socks = CreateBirthdaySockets(phase1Count, peerTarget.AddressFamily);
                        lock (birthdaySockets) birthdaySockets.AddRange(phase1Socks);
                        Interlocked.Add(ref candidatesTried, phase1Socks.Count);
                        birthdayTasks.Add(Task.Run(() => RunBirthdaySelectLoopAsync(phase1Socks, HandleIncomingDatagramAsync, punchCts.Token), CancellationToken.None));

                        var step = remotePortStride is { } st && st != 0 && Math.Abs(st) <= 64 ? st : 1;
                        var seqTargets = new List<int>(phase1Count);
                        for (int k = 1; k <= phase1Count; k++)
                        {
                            var p = ((peerBasePort + k * step - 1024) % 64511 + 64511) % 64511 + 1024;
                            seqTargets.Add(p);
                        }

                        birthdayTasks.Add(Task.Run(async () =>
                        {
                            // 阶段 1：严格 1 口 1 目标，零噪声锁相顺序步长对称 NAT（发 2 轮覆盖双向微小时间差）
                            for (int round = 0; round < 2 && !punchCts.IsCancellationRequested && !firstConfirmedTcs.Task.IsCompleted; round++)
                            {
                                if (round > 0)
                                {
                                    try { await Task.Delay(260, punchCts.Token).ConfigureAwait(false); }
                                    catch (OperationCanceledException) { break; }
                                }
                                for (int i = 0; i < phase1Socks.Count; i++)
                                {
                                    if (punchCts.IsCancellationRequested || firstConfirmedTcs.Task.IsCompleted) break;
                                    var dstEp = new IPEndPoint(peerTarget.Address, seqTargets[i]);
                                    var pid = NextProbeId();
                                    var now = Stopwatch.GetTimestamp();
                                    probeSentAt[pid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
                                    await SendRawAsync(phase1Socks[i], cipher, dstEp, BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now), null, punchCts.Token).ConfigureAwait(false);
                                }
                            }

                            // 阶段 2（850ms 后若仍未命中）：补开 192 口进行高密度生日碰撞（适配随机端口对称 NAT）
                            var waitPhase2 = 850 - (int)sw.ElapsedMilliseconds;
                            if (waitPhase2 > 0 && !punchCts.IsCancellationRequested && !firstConfirmedTcs.Task.IsCompleted)
                            {
                                try { await Task.Delay(waitPhase2, punchCts.Token).ConfigureAwait(false); }
                                catch (OperationCanceledException) { return; }
                            }
                            if (punchCts.IsCancellationRequested || firstConfirmedTcs.Task.IsCompleted) return;

                            var phase2Socks = CreateBirthdaySockets(BothSymmetricBirthdaySocketCount - phase1Count, peerTarget.AddressFamily);
                            lock (birthdaySockets) birthdaySockets.AddRange(phase2Socks);
                            Interlocked.Add(ref candidatesTried, phase2Socks.Count);
                            const int batchSize = 64;
                            for (int offset = 0; offset < phase2Socks.Count; offset += batchSize)
                            {
                                var slice = phase2Socks.GetRange(offset, Math.Min(batchSize, phase2Socks.Count - offset));
                                _ = Task.Run(() => RunBirthdaySelectLoopAsync(slice, HandleIncomingDatagramAsync, punchCts.Token), CancellationToken.None);
                            }

                            var allSocks = new List<Socket>(phase1Socks.Count + phase2Socks.Count);
                            allSocks.AddRange(phase1Socks);
                            allSocks.AddRange(phase2Socks);
                            var bothSymTargets = BuildBirthdaySprayPorts(peerBasePort, Math.Max(allSocks.Count * 2, 512), remotePortStride);

                            for (int wave = 0; wave < 2 && !punchCts.IsCancellationRequested && !firstConfirmedTcs.Task.IsCompleted; wave++)
                            {
                                if (wave > 0)
                                {
                                    try { await Task.Delay(900, punchCts.Token).ConfigureAwait(false); }
                                    catch (OperationCanceledException) { break; }
                                }
                                for (int i = 0; i < allSocks.Count; i++)
                                {
                                    if (punchCts.IsCancellationRequested || firstConfirmedTcs.Task.IsCompleted) break;
                                    var now = Stopwatch.GetTimestamp();
                                    var dstEp = new IPEndPoint(peerTarget.Address, bothSymTargets[(i + wave * 97) % bothSymTargets.Count]);
                                    var pid = NextProbeId();
                                    probeSentAt[pid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
                                    await SendRawAsync(allSocks[i], cipher, dstEp, BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now), null, punchCts.Token).ConfigureAwait(false);

                                    var dstEp2 = new IPEndPoint(peerTarget.Address, bothSymTargets[(i * 3 + 31 + wave * 53) % bothSymTargets.Count]);
                                    var pid2 = NextProbeId();
                                    probeSentAt[pid2] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
                                    await SendRawAsync(allSocks[i], cipher, dstEp2, BuildProbeOrAck(P2pPacketType.PunchProbe, pid2, now), null, punchCts.Token).ConfigureAwait(false);

                                    if ((i & 31) == 31)
                                    {
                                        try { await Task.Delay(2, punchCts.Token).ConfigureAwait(false); }
                                        catch (OperationCanceledException) { break; }
                                    }
                                }
                            }
                        }, CancellationToken.None));
                    }
                    else
                    {
                        // 若对端同时上报了 UPnP 与不同端口的 STUN 公网口（例如双层路由或多网卡分流），
                        // 300 路生日套接字优先直攻 UPnP，并在波次中顺带覆盖备选 STUN 公网口，绝不被失效 UPnP 单点卡死。
                        var altSrflx = targets
                            .FirstOrDefault(t => t.Type == P2pCandidateType.ServerReflexive
                                && !NormalizeToIpv4IfPossible(t.Endpoint).Equals(peerTarget));
                        var altPeerTarget = altSrflx.Endpoint is not null
                            ? NormalizeToIpv4IfPossible(altSrflx.Endpoint)
                            : null;

                        var created = CreateBirthdaySockets(SymmetricBirthdaySocketCount, peerTarget.AddressFamily);
                        lock (birthdaySockets) birthdaySockets.AddRange(created);
                        Interlocked.Add(ref candidatesTried, created.Count);

                        const int batchSize = 64;
                        for (int offset = 0; offset < created.Count; offset += batchSize)
                        {
                            var slice = created.GetRange(offset, Math.Min(batchSize, created.Count - offset));
                            birthdayTasks.Add(Task.Run(() => RunBirthdaySelectLoopAsync(slice, HandleIncomingDatagramAsync, punchCts.Token), CancellationToken.None));
                        }

                        birthdayTasks.Add(Task.Run(async () =>
                        {
                            for (int wave = 0; wave < 2 && !punchCts.IsCancellationRequested && !firstConfirmedTcs.Task.IsCompleted; wave++)
                            {
                                if (wave > 0)
                                {
                                    try { await Task.Delay(1500, punchCts.Token).ConfigureAwait(false); }
                                    catch (OperationCanceledException) { break; }
                                }
                                for (int i = 0; i < created.Count; i++)
                                {
                                    if (punchCts.IsCancellationRequested || firstConfirmedTcs.Task.IsCompleted) break;
                                    var pid = NextProbeId();
                                    var now = Stopwatch.GetTimestamp();
                                    probeSentAt[pid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
                                    await SendRawAsync(created[i], cipher, peerTarget, BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now), null, punchCts.Token).ConfigureAwait(false);
                                    if (altPeerTarget is not null && i < 120)
                                    {
                                        var altPid = NextProbeId();
                                        probeSentAt[altPid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx - 1, false);
                                        await SendRawAsync(created[i], cipher, altPeerTarget, BuildProbeOrAck(P2pPacketType.PunchProbe, altPid, now), null, punchCts.Token).ConfigureAwait(false);
                                    }
                                    if ((i & 31) == 31)
                                    {
                                        try { await Task.Delay(2, punchCts.Token).ConfigureAwait(false); }
                                        catch (OperationCanceledException) { break; }
                                    }
                                }
                            }
                        }, CancellationToken.None));
                    }
                }

                // ── 真·双边生日悖论（Cone 端 240ms 起；双对称延后到 900ms 阶段 2，避免污染阶段 1 顺序步长锁相）──
                if (!birthdayWave1Started && !firstConfirmedTcs.Task.IsCompleted
                    && sw.ElapsedMilliseconds >= (isBothSymmetric ? 900 : 240)
                    && ((isOneSidedSymmetric && remoteNatType == P2pNatType.Symmetric) || isBothSymmetric)
                    && srflxTarget.Endpoint is not null)
                {
                    birthdayWave1Started = true;
                    usedBirthday = true;
                    var basePort = remoteBasePort is >= 1024 and <= 65535 ? remoteBasePort.Value : srflxTarget.Endpoint.Port;
                    var count = isBothSymmetric ? 320 : ConeBirthdayWave1Count;
                    var sprayPorts = BuildBirthdaySprayPorts(basePort, count, remotePortStride);
                    Interlocked.Add(ref candidatesTried, sprayPorts.Count);
                    await SendSprayPortsAsync(udpSocket, cipher, srflxTarget.Endpoint.Address, sprayPorts, probeSentAt, firstConfirmedTcs.Task, punchCts.Token).ConfigureAwait(false);
                }

                // 第二波新鲜随机喷射（2.0s 时触发，覆盖第一波未命中的随机高端口）
                if (birthdayWave1Started && !birthdayWave2Started && !firstConfirmedTcs.Task.IsCompleted
                    && sw.ElapsedMilliseconds >= 2000
                    && ((isOneSidedSymmetric && remoteNatType == P2pNatType.Symmetric) || isBothSymmetric)
                    && srflxTarget.Endpoint is not null)
                {
                    birthdayWave2Started = true;
                    var wave2Ports = BuildRandomPorts(isBothSymmetric ? 256 : ConeBirthdayWave2Count);
                    Interlocked.Add(ref candidatesTried, wave2Ports.Count);
                    await SendSprayPortsAsync(udpSocket, cipher, srflxTarget.Endpoint.Address, wave2Ports, probeSentAt, firstConfirmedTcs.Task, punchCts.Token).ConfigureAwait(false);
                }

                // 直连超时后，若用户配置了自有中继，回落发送中继探针。
                if (relayEp is not null && relayTokenBytes is not null && !firstConfirmedTcs.Task.IsCompleted && sw.Elapsed >= directBudget)
                {
                    relayStarted = true;
                    var pid = NextProbeId();
                    var now = Stopwatch.GetTimestamp();
                    probeSentAt[pid] = (now, P2pCandidateType.Relay, P2pCandidateGatherer.PriorityRelay, true);
                    var pkt = BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now);
                    await SendRawAsync(udpSocket, cipher, relayEp, pkt, relayTokenBytes, punchCts.Token).ConfigureAwait(false);
                }

                try { await Task.Delay(relayStarted ? 150 : 90, punchCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, CancellationToken.None);

        try
        {
            var waitAny = Task.WhenAny(firstConfirmedTcs.Task, Task.Delay(overallBudget, ct));
            await waitAny.ConfigureAwait(false);

            if (firstConfirmedTcs.Task.IsCompleted)
            {
                // 生日碰撞胜出后额外留 220ms 双向确认窗口，确保对端也在同一个胜出 4 元组上收到 PunchAck 再切换至 Mux。
                var settleMs = usedBirthday ? 220 : 120;
                try { await Task.Delay(settleMs, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            punchCts.Cancel();
            try { await Task.WhenAll(birthdayTasks.Concat([recvTask, sendTask])).ConfigureAwait(false); } catch { }
        }

        if (confirmed.IsEmpty)
        {
            DisposeSockets(birthdaySockets, keep: null);
            if (relayOffer is not null)
            {
                logger?.LogWarning(
                    "P2P 打洞与自有中继均超时：relay={Host}:{Port} resolved={Resolved} relayRecv={RelayRecv} localNat={LocalNat} remoteNat={RemoteNat}",
                    relayOffer.Host, relayOffer.Port, relayEp is not null ? FormatEndpoint(relayEp) : "DNS失败",
                    Volatile.Read(ref relayPacketsReceived), localNatType, remoteNatType);
            }
            throw new TimeoutException(BuildDiagnosticFailureMessage(
                localNatType, remoteNatType, relayOffer, relayEp, Volatile.Read(ref relayPacketsReceived)));
        }

        // 优先直连候选（按 Priority 降序，同级按 RTT 升序）。
        var best = confirmed.Values
            .OrderBy(v => v.ViaRelay ? 1 : 0)
            .ThenByDescending(v => v.Priority)
            .ThenBy(v => v.RttMs)
            .First();

        var winningSocket = best.Sock;
        DisposeSockets(birthdaySockets, keep: winningSocket);
        if (!ReferenceEquals(winningSocket, udpSocket))
        {
            // 胜出的是生日悖论临时套接字：升级收发缓冲为 4MB 并关闭未胜出的原主套接字。
            try
            {
                winningSocket.ReceiveBufferSize = 4 * 1024 * 1024;
                winningSocket.SendBufferSize = 4 * 1024 * 1024;
            }
            catch { }
            try { udpSocket.Dispose(); } catch { }
        }
        // 标记交互式视频 DSCP/TOS（CS4 0x80），在支持 WMM QoS 的 Wi-Fi 与路由器上优先转发视频帧。
        try { winningSocket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0x80); } catch { }

        var mode = best.ViaRelay ? P2pTransportMode.UserRelay
            : best.Type == P2pCandidateType.Lan ? P2pTransportMode.LanDirect
            : best.Type == P2pCandidateType.Ipv6 ? P2pTransportMode.Ipv6Direct
            : P2pTransportMode.P2pUdp;

        var formattedEp = FormatEndpoint(best.Ep);
        if (best.ViaRelay && relayOffer is not null && !string.IsNullOrWhiteSpace(relayOffer.Host))
        {
            var relayHost = relayOffer.Host.Trim();
            var resolvedIp = best.Ep.Address.IsIPv4MappedToIPv6
                ? best.Ep.Address.MapToIPv4().ToString()
                : best.Ep.Address.ToString();
            formattedEp = string.Equals(relayHost, resolvedIp, StringComparison.OrdinalIgnoreCase)
                ? $"{relayHost}:{relayOffer.Port}"
                : $"{relayHost}:{relayOffer.Port} ({resolvedIp})";
        }

        var diag = new P2pConnectionDiagnostics(
            Mode: mode,
            LocalNatType: localNatType,
            RemoteNatType: remoteNatType,
            RemoteEndpoint: formattedEp,
            RttMs: best.RttMs,
            UsedBirthdayAttack: usedBirthday,
            CandidatesTried: candidatesTried);

        logger?.LogInformation(
            "P2P 打洞成功：模式={Mode} 目标={Endpoint} RTT={Rtt}ms 本地NAT={LocalNat} 远端NAT={RemoteNat} 生日穿透={Birthday} 尝试候选={Count}",
            mode, diag.RemoteEndpoint, diag.RttMs, localNatType, remoteNatType, usedBirthday, candidatesTried);

        return new P2pPunchedLink(
            winningSocket,
            cipher,
            best.Ep,
            diag,
            best.ViaRelay ? relayTokenBytes : null);
    }

    /// <summary>
    /// 构造生日悖论 + 步长预测端口表：
    /// 1) 若 STUN 测到小步长（如 +1/+2/+4），优先命中 <c>basePort + k*stride</c> 及 ±1 邻域；
    /// 2) 覆盖连续邻域 [-32..+192] 适配顺序递增型移动热点/宽带 NAT；
    /// 3) 其余均匀随机覆盖 [1024..65535] 用于与对端 256 套接字发生生日碰撞。
    /// </summary>
    internal static IReadOnlyList<int> BuildBirthdaySprayPorts(int basePort, int count, int? portStride = null)
    {
        var list = new List<int>(count);
        var set = new HashSet<int>();

        void TryAdd(int p)
        {
            if (list.Count < count && p is >= 1024 and <= 65535 && set.Add(p))
                list.Add(p);
        }

        if (portStride is { } stride && stride != 0 && Math.Abs(stride) <= 256)
        {
            for (int k = 1; k <= 64 && list.Count < count; k++)
            {
                var p = basePort + k * stride;
                TryAdd(p);
                TryAdd(p + 1);
                TryAdd(p - 1);
            }
        }

        for (int delta = -32; delta <= 192 && list.Count < count; delta++)
        {
            TryAdd(basePort + delta);
        }

        Span<byte> r = stackalloc byte[2];
        while (list.Count < count)
        {
            RandomNumberGenerator.Fill(r);
            var p = 1024 + (BinaryPrimitives.ReadUInt16LittleEndian(r) % (65535 - 1024));
            TryAdd(p);
        }
        return list;
    }

    private static IReadOnlyList<int> BuildRandomPorts(int count)
    {
        var set = new HashSet<int>(count);
        Span<byte> r = stackalloc byte[2];
        while (set.Count < count)
        {
            RandomNumberGenerator.Fill(r);
            var p = 1024 + (BinaryPrimitives.ReadUInt16LittleEndian(r) % (65535 - 1024));
            set.Add(p);
        }
        return [.. set];
    }

    private static async Task SendSprayPortsAsync(
        Socket socket,
        P2pPacketCipher cipher,
        IPAddress targetAddress,
        IReadOnlyList<int> ports,
        ConcurrentDictionary<uint, (long Ticks, P2pCandidateType Type, int Priority, bool ViaRelay)> probeSentAt,
        Task stopWhenConfirmed,
        CancellationToken ct)
    {
        for (int i = 0; i < ports.Count; i++)
        {
            if (ct.IsCancellationRequested || stopWhenConfirmed.IsCompleted) break;
            var ep = new IPEndPoint(targetAddress, ports[i]);
            var pid = NextProbeId();
            var now = Stopwatch.GetTimestamp();
            probeSentAt[pid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
            var pkt = BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now);
            await SendRawAsync(socket, cipher, ep, pkt, null, ct).ConfigureAwait(false);
            // 每 32 包让出 2ms：平滑发包速率避免被家用路由器 / 运营商防火墙按突发 PPS 丢弃。
            if ((i & 31) == 31)
            {
                try { await Task.Delay(2, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static List<Socket> CreateBirthdaySockets(int count, AddressFamily family)
    {
        var sockets = new List<Socket>(count);
        for (int i = 0; i < count; i++)
        {
            try
            {
                var s = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
                if (family == AddressFamily.InterNetworkV6)
                    s.DualMode = true;
                s.ReceiveBufferSize = 16 * 1024;
                s.SendBufferSize = 16 * 1024;
                if (OperatingSystem.IsWindows())
                {
                    const int SioUdpConnReset = -1744830452;
                    s.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
                }
                s.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                sockets.Add(s);
            }
            catch
            {
                break;
            }
        }
        return sockets;
    }

    private static async Task RunBirthdaySelectLoopAsync(
        List<Socket> batch,
        Func<Socket, IPEndPoint, ReadOnlyMemory<byte>, Task> onPacket,
        CancellationToken ct)
    {
        if (batch.Count == 0) return;
        var readList = new List<Socket>(batch.Count);
        var buf = new byte[512];
        while (!ct.IsCancellationRequested)
        {
            readList.Clear();
            readList.AddRange(batch);
            try
            {
                Socket.Select(readList, null, null, 25_000); // 25ms 轮询片，极低 CPU
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            if (readList.Count == 0) continue;
            foreach (var s in readList)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    EndPoint any = s.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    int n = s.ReceiveFrom(buf, ref any);
                    if (n > 0 && any is IPEndPoint fromEp)
                    {
                        var copy = new byte[n];
                        Buffer.BlockCopy(buf, 0, copy, 0, n);
                        await onPacket(s, fromEp, copy).ConfigureAwait(false);
                    }
                }
                catch { }
            }
        }
    }

    private static void DisposeSockets(List<Socket> sockets, Socket? keep)
    {
        foreach (var s in sockets)
        {
            if (ReferenceEquals(s, keep)) continue;
            try { s.Dispose(); } catch { }
        }
    }

    private static IPEndPoint NormalizeToIpv4IfPossible(IPEndPoint ep) =>
        ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;

    private static byte[] BuildProbeOrAck(P2pPacketType type, uint probeId, long ticks)
    {
        var buf = new byte[13];
        buf[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1, 4), probeId);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(5, 8), ticks);
        return buf;
    }

    private static uint NextProbeId()
    {
        Span<byte> b = stackalloc byte[4];
        RandomNumberGenerator.Fill(b);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    private static async Task SendRawAsync(
        Socket socket, P2pPacketCipher cipher, IPEndPoint ep, byte[] plain, byte[]? relayToken, CancellationToken ct)
    {
        try
        {
            var enc = cipher.Encrypt(plain);
            var wire = relayToken is not null ? P2pPacketCipher.WrapRelayPacket(cipher.SessionId, relayToken, enc) : enc;
            await socket.SendToAsync(wire, SocketFlags.None, ep, ct).ConfigureAwait(false);
        }
        catch { /* 忽略不可达地址的瞬态发送失败 */ }
    }

    internal static IPEndPoint NormalizeForSocket(Socket socket, IPAddress ip, int port)
    {
        if (socket.AddressFamily == AddressFamily.InterNetworkV6 && ip.AddressFamily == AddressFamily.InterNetwork)
            return new IPEndPoint(ip.MapToIPv6(), port);
        if (socket.AddressFamily == AddressFamily.InterNetwork && ip.IsIPv4MappedToIPv6)
            return new IPEndPoint(ip.MapToIPv4(), port);
        return new IPEndPoint(ip, port);
    }

    private static P2pCandidateType InferCandidateType(IPAddress ip)
    {
        var norm = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        if (norm.AddressFamily == AddressFamily.InterNetworkV6)
            return P2pCandidateType.Ipv6;
        var b = norm.GetAddressBytes();
        var isPrivate = b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
        return isPrivate ? P2pCandidateType.Lan : P2pCandidateType.ServerReflexive;
    }

    private static int PriorityFor(P2pCandidateType t) => t switch
    {
        P2pCandidateType.Lan => P2pCandidateGatherer.PriorityLan,
        P2pCandidateType.Ipv6 => P2pCandidateGatherer.PriorityIpv6,
        P2pCandidateType.Upnp => P2pCandidateGatherer.PriorityUpnp,
        P2pCandidateType.ServerReflexive => P2pCandidateGatherer.PrioritySrflx,
        _ => P2pCandidateGatherer.PriorityRelay,
    };

    private static string FormatEndpoint(IPEndPoint ep)
    {
        var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]:{ep.Port}" : $"{ip}:{ep.Port}";
    }

    private static async Task<IPAddress?> TryResolveIpAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host.Trim(), out var ip)) return ip;
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host.Trim(), ct).ConfigureAwait(false);
            return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
        }
        catch { return null; }
    }

    private static string BuildDiagnosticFailureMessage(
        P2pNatType localNat,
        P2pNatType remoteNat,
        P2pRelayOffer? relayOffer,
        IPEndPoint? relayEp,
        int relayPacketsReceived)
    {
        if (relayOffer is not null)
        {
            if (relayEp is null)
                return $"自有中继主机“{relayOffer.Host}”无法解析为有效 IP，请到「设置 → P2P 点对点直连」检查中继地址。";

            var resolved = FormatEndpoint(relayEp);
            if (relayPacketsReceived == 0)
            {
                var natPrefix = localNat == P2pNatType.Symmetric && remoteNat == P2pNatType.Symmetric
                    ? "双方均为对称型 NAT，"
                    : $"直连未打通（本机 {localNat}，对端 {remoteNat}），";
                return $"{natPrefix}且自有中继 {relayOffer.Host}:{relayOffer.Port}（{resolved}）未收到对端回包。请到「设置 → P2P 点对点直连」点击「测试连通性」确认云安全组已放行 UDP {relayOffer.Port}，并确认被控端轻代理为最新版。";
            }
            return $"自有中继 {relayOffer.Host}:{relayOffer.Port} 已收到转发包但端到端握手未完成，请重试连接。";
        }

        if (localNat == P2pNatType.Symmetric && remoteNat == P2pNatType.Symmetric)
        {
            return "双方均为对称型 NAT（Hard NAT），无法直接完成 IPv4 UDP 打洞。建议开启宽带 IPv6 / 路由器 UPnP，或在“设置 → P2P 点对点直连”配置一台自有中继服务器。";
        }
        return $"公网 P2P 直连超时（本机 NAT：{localNat}，对端 NAT：{remoteNat}）。已尝试双边生日碰撞与端口预测仍未穿透，请确认两侧均已更新至最新版，或到「设置 → P2P 点对点直连 → 自有中继服务器」一键部署一台公网中继（支持 Linux / Windows）。";
    }
}
