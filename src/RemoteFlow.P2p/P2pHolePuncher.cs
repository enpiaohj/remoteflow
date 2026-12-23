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
    private readonly byte[]? _relayTokenBytes;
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
        RemoteEndPoint = remoteEndPoint;
        Diagnostics = diagnostics;
        _relayTokenBytes = relayTokenBytes;
    }

    public Socket Socket { get; }
    public P2pPacketCipher Cipher { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public P2pConnectionDiagnostics Diagnostics { get; }
    public bool UsesRelay => _relayTokenBytes is not null;

    public async ValueTask SendEncryptedAsync(ReadOnlyMemory<byte> plaintext, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var encrypted = Cipher.Encrypt(plaintext.Span);
        var wire = _relayTokenBytes is not null
            ? P2pPacketCipher.WrapRelayPacket(Cipher.SessionId, _relayTokenBytes, encrypted)
            : encrypted;
        await Socket.SendToAsync(wire, SocketFlags.None, RemoteEndPoint, ct).ConfigureAwait(false);
    }

    public bool TryDecodeIncoming(ReadOnlySpan<byte> datagram, out byte[] plaintext)
    {
        if (_relayTokenBytes is not null)
        {
            if (P2pPacketCipher.TryUnwrapRelayPacket(datagram, Cipher.SessionId, out var inner))
                return Cipher.TryDecrypt(inner, out plaintext);
        }
        return Cipher.TryDecrypt(datagram, out plaintext);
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
/// 支持单边对称 NAT 生日碰撞与用户自有中继（BYO Relay）回落。
/// </summary>
public static class P2pHolePuncher
{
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
        CancellationToken ct = default)
    {
        var directBudget = directTimeout ?? TimeSpan.FromMilliseconds(2800);
        var overallBudget = totalTimeout ?? TimeSpan.FromMilliseconds(relayOffer is not null ? 5500 : 3200);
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

        var confirmed = new ConcurrentDictionary<string, (IPEndPoint Ep, P2pCandidateType Type, int Priority, int RttMs, bool ViaRelay)>();
        var probeSentAt = new ConcurrentDictionary<uint, (long Ticks, P2pCandidateType Type, int Priority, bool ViaRelay)>();
        var firstConfirmedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var usedBirthday = false;
        var candidatesTried = targets.Count;

        using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        punchCts.CancelAfter(overallBudget);

        // 后台接收循环：处理对方的 0x10 探针（立刻回发 0x11 ACK）与对方回传的 0x11 ACK（确认双向互通）。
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

                if (res.RemoteEndPoint is not IPEndPoint fromEp) continue;
                var span = buf.AsSpan(0, res.ReceivedBytes);
                bool viaRelay = false;
                byte[] plain;

                if (relayTokenBytes is not null && P2pPacketCipher.TryUnwrapRelayPacket(span, cipher.SessionId, out var inner))
                {
                    if (!cipher.TryDecrypt(inner, out plain)) continue;
                    viaRelay = true;
                }
                else if (!cipher.TryDecrypt(span, out plain))
                {
                    continue;
                }

                if (plain.Length < 13) continue;
                var pktType = (P2pPacketType)plain[0];
                var probeId = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(1, 4));
                var sentTicks = BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(5, 8));

                if (pktType == P2pPacketType.PunchProbe)
                {
                    // 收到对方探针：立刻沿同一来源地址回发 0x11 ACK，并顺手反探一次加速双向确认。
                    var ack = BuildProbeOrAck(P2pPacketType.PunchAck, probeId, sentTicks);
                    await SendRawAsync(udpSocket, cipher, fromEp, ack, viaRelay ? relayTokenBytes : null, punchCts.Token).ConfigureAwait(false);

                    // 若来源地址是 NAT 分配的新公网端口（例如对称 NAT 碰撞命中），主动回发一条探针触发双向确认。
                    var replyProbeId = NextProbeId();
                    var now = Stopwatch.GetTimestamp();
                    var inferredType = viaRelay ? P2pCandidateType.Relay : InferCandidateType(fromEp.Address);
                    var inferredPrio = viaRelay ? P2pCandidateGatherer.PriorityRelay : PriorityFor(inferredType);
                    probeSentAt[replyProbeId] = (now, inferredType, inferredPrio, viaRelay);
                    var replyProbe = BuildProbeOrAck(P2pPacketType.PunchProbe, replyProbeId, now);
                    await SendRawAsync(udpSocket, cipher, fromEp, replyProbe, viaRelay ? relayTokenBytes : null, punchCts.Token).ConfigureAwait(false);
                }
                else if (pktType == P2pPacketType.PunchAck)
                {
                    var rttMs = (int)Math.Clamp(Stopwatch.GetElapsedTime(sentTicks).TotalMilliseconds, 0, 9999);
                    var fallbackType = viaRelay ? P2pCandidateType.Relay : InferCandidateType(fromEp.Address);
                    var fallbackPrio = viaRelay ? P2pCandidateGatherer.PriorityRelay : PriorityFor(fallbackType);
                    var (metaType, metaPrio) = probeSentAt.TryGetValue(probeId, out var meta)
                        ? (meta.Type, meta.Priority)
                        : (fallbackType, fallbackPrio);

                    var key = $"{(viaRelay ? "R:" : "D:")}{fromEp}";
                    confirmed.AddOrUpdate(
                        key,
                        (fromEp, metaType, metaPrio, rttMs, viaRelay),
                        (_, prev) => rttMs < prev.RttMs ? (fromEp, metaType, metaPrio, rttMs, viaRelay) : prev);
                    firstConfirmedTcs.TrySetResult(true);
                }
            }
        }, CancellationToken.None);

        // 并发发送探针：前 600ms 高频探测直连候选；若为 Cone↔Symmetric 且尚未打通，启动单边生日碰撞；超时后启用自有中继。
        var sw = Stopwatch.StartNew();
        var sendTask = Task.Run(async () =>
        {
            var relayStarted = false;
            var birthdayStarted = false;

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

                // 单边对称 NAT 生日碰撞：仅当一端 Symmetric 另一端非 Symmetric，且 550ms 常规探测未成功时触发。
                if (!birthdayStarted && !firstConfirmedTcs.Task.IsCompleted && sw.ElapsedMilliseconds >= 550)
                {
                    var isOneSidedSymmetric = (localNatType == P2pNatType.Symmetric) ^ (remoteNatType == P2pNatType.Symmetric);
                    if (isOneSidedSymmetric && remoteNatType == P2pNatType.Symmetric)
                    {
                        var srflx = targets.FirstOrDefault(t => t.Type == P2pCandidateType.ServerReflexive);
                        if (srflx.Endpoint is not null)
                        {
                            birthdayStarted = true;
                            usedBirthday = true;
                            var sprayPorts = BuildBirthdaySprayPorts(srflx.Endpoint.Port, count: 160);
                            candidatesTried += sprayPorts.Count;
                            foreach (var port in sprayPorts)
                            {
                                if (punchCts.IsCancellationRequested || firstConfirmedTcs.Task.IsCompleted) break;
                                var ep = new IPEndPoint(srflx.Endpoint.Address, port);
                                var pid = NextProbeId();
                                var now = Stopwatch.GetTimestamp();
                                probeSentAt[pid] = (now, P2pCandidateType.ServerReflexive, P2pCandidateGatherer.PrioritySrflx, false);
                                var pkt = BuildProbeOrAck(P2pPacketType.PunchProbe, pid, now);
                                await SendRawAsync(udpSocket, cipher, ep, pkt, null, punchCts.Token).ConfigureAwait(false);
                            }
                        }
                    }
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
            // 等待首个路径打通；首个打通后短暂再等 120ms 允许更高优先级候选（如 LAN / IPv6）竞争胜出。
            var waitAny = Task.WhenAny(firstConfirmedTcs.Task, Task.Delay(overallBudget, ct));
            await waitAny.ConfigureAwait(false);

            if (firstConfirmedTcs.Task.IsCompleted)
            {
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            punchCts.Cancel();
            try { await Task.WhenAll(recvTask, sendTask).ConfigureAwait(false); } catch { }
        }

        if (confirmed.IsEmpty)
        {
            throw new TimeoutException(BuildDiagnosticFailureMessage(localNatType, remoteNatType, relayOffer is not null));
        }

        // 优先直连候选（按 Priority 降序，同级按 RTT 升序）。
        var best = confirmed.Values
            .OrderBy(v => v.ViaRelay ? 1 : 0)
            .ThenByDescending(v => v.Priority)
            .ThenBy(v => v.RttMs)
            .First();

        var mode = best.ViaRelay ? P2pTransportMode.UserRelay
            : best.Type == P2pCandidateType.Lan ? P2pTransportMode.LanDirect
            : best.Type == P2pCandidateType.Ipv6 ? P2pTransportMode.Ipv6Direct
            : P2pTransportMode.P2pUdp;

        var diag = new P2pConnectionDiagnostics(
            Mode: mode,
            LocalNatType: localNatType,
            RemoteNatType: remoteNatType,
            RemoteEndpoint: FormatEndpoint(best.Ep),
            RttMs: best.RttMs,
            UsedBirthdayAttack: usedBirthday,
            CandidatesTried: candidatesTried);

        logger?.LogInformation(
            "P2P 打洞成功：模式={Mode} 目标={Endpoint} RTT={Rtt}ms 本地NAT={LocalNat} 远端NAT={RemoteNat} 尝试候选={Count}",
            mode, diag.RemoteEndpoint, diag.RttMs, localNatType, remoteNatType, candidatesTried);

        return new P2pPunchedLink(
            udpSocket,
            cipher,
            best.Ep,
            diag,
            best.ViaRelay ? relayTokenBytes : null);
    }

    internal static IReadOnlyList<int> BuildBirthdaySprayPorts(int basePort, int count)
    {
        var set = new HashSet<int>();
        // 先覆盖连续步长邻域（适配顺序分配端口的对称型路由器）。
        for (int delta = -24; delta <= 40 && set.Count < count; delta++)
        {
            var p = basePort + delta;
            if (p is >= 1024 and <= 65535) set.Add(p);
        }
        // 其余随机分布于高端口区（生日碰撞）。
        Span<byte> r = stackalloc byte[2];
        while (set.Count < count)
        {
            RandomNumberGenerator.Fill(r);
            var p = 1024 + (BinaryPrimitives.ReadUInt16LittleEndian(r) % (65535 - 1024));
            set.Add(p);
        }
        return [.. set];
    }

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

    private static IPEndPoint NormalizeForSocket(Socket socket, IPAddress ip, int port)
    {
        if (socket.AddressFamily == AddressFamily.InterNetworkV6 && ip.AddressFamily == AddressFamily.InterNetwork)
            return new IPEndPoint(ip.MapToIPv6(), port);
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

    private static string BuildDiagnosticFailureMessage(P2pNatType localNat, P2pNatType remoteNat, bool hasRelay)
    {
        if (localNat == P2pNatType.Symmetric && remoteNat == P2pNatType.Symmetric)
        {
            return hasRelay
                ? "双方均为对称型 NAT 且自有中继连接超时，请检查中继服务器 UDP 端口与密钥配置。"
                : "双方均为对称型 NAT（Hard NAT），无法直接完成 IPv4 UDP 打洞。建议开启宽带 IPv6 / 路由器 UPnP，或在“设置 → P2P 与中继”配置一台自有中继服务器。";
        }
        return hasRelay
            ? $"P2P 直连与自有中继均未打通（本机 NAT：{localNat}，对端 NAT：{remoteNat}）。请检查防火墙是否拦截 UDP。"
            : $"P2P 直连超时（本机 NAT：{localNat}，对端 NAT：{remoteNat}）。建议检查防火墙 UDP 放行状态，或配置自有中继服务器。";
    }
}
