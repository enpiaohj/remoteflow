using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>
/// 纯托管 RFC 5389 STUN 客户端：在已有 UDP 套接字上执行 Binding 探测并判定本机 NAT 类型（Cone vs Symmetric）。
/// 复用同一本地套接字发包，确保探测到的外网映射端口与随后 UDP 打洞使用的端口完全一致。
/// </summary>
public static class StunClient
{
    private const ushort BindingRequestType = 0x0001;
    private const ushort BindingSuccessResponseType = 0x0101;
    private const uint MagicCookie = 0x2112A442;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    /// <summary>默认内置的多路公共 STUN 服务器（国内低延迟节点优先，零自建成本，支持用户在设置中覆盖）。</summary>
    public static readonly IReadOnlyList<(string Host, int Port)> DefaultServers =
    [
        ("stun.miwifi.com", 3478),
        ("stun.qq.com", 3478),
        ("stun.chat.bilibili.com", 3478),
        ("stun.cloudflare.com", 3478),
        ("stun.syncthing.net", 3478),
        ("stun.hot-chilli.net", 3478),
        ("stun.l.google.com", 19302),
    ];

    /// <summary>构造标准 20 字节 RFC 5389 STUN Binding Request。</summary>
    public static byte[] BuildBindingRequest(out byte[] transactionId)
    {
        transactionId = RandomNumberGenerator.GetBytes(12);
        var buf = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), BindingRequestType);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(buf.AsSpan(8, 12));
        return buf;
    }

    /// <summary>解析 RFC 5389 Binding Success Response，提取 XOR-MAPPED-ADDRESS（优先）或 MAPPED-ADDRESS。</summary>
    public static bool TryParseBindingResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> expectedTransactionId,
        out IPEndPoint? mappedEndpoint)
    {
        mappedEndpoint = null;
        if (packet.Length < 20) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(packet[..2]) != BindingSuccessResponseType) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)) != MagicCookie) return false;
        if (!packet.Slice(8, 12).SequenceEqual(expectedTransactionId)) return false;

        var msgLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        var limit = Math.Min(packet.Length, 20 + msgLen);
        var offset = 20;

        IPEndPoint? fallbackMapped = null;
        while (offset + 4 <= limit)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
            offset += 4;
            if (offset + attrLen > limit) break;

            var value = packet.Slice(offset, attrLen);
            if (attrType == AttrXorMappedAddress && TryDecodeAddress(value, xor: true, expectedTransactionId, out var xorEp))
            {
                mappedEndpoint = xorEp;
                return true;
            }
            if (attrType == AttrMappedAddress && TryDecodeAddress(value, xor: false, expectedTransactionId, out var plainEp))
            {
                fallbackMapped ??= plainEp;
            }

            // RFC 5389 属性 4 字节对齐填充。
            var padded = (attrLen + 3) & ~3;
            offset += padded;
        }

        if (fallbackMapped is not null)
        {
            mappedEndpoint = fallbackMapped;
            return true;
        }
        return false;
    }

    private static bool TryDecodeAddress(
        ReadOnlySpan<byte> value,
        bool xor,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (value.Length < 8) return false;
        var family = value[1];
        var rawPort = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2, 2));
        var port = xor ? (ushort)(rawPort ^ (MagicCookie >> 16)) : rawPort;

        if (family == 0x01 && value.Length >= 8) // IPv4
        {
            Span<byte> ipBytes = stackalloc byte[4];
            value.Slice(4, 4).CopyTo(ipBytes);
            if (xor)
            {
                Span<byte> cookie = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(cookie, MagicCookie);
                for (int i = 0; i < 4; i++) ipBytes[i] ^= cookie[i];
            }
            endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
            return true;
        }
        if (family == 0x02 && value.Length >= 20) // IPv6
        {
            Span<byte> ipBytes = stackalloc byte[16];
            value.Slice(4, 16).CopyTo(ipBytes);
            if (xor)
            {
                Span<byte> mask = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(mask[..4], MagicCookie);
                transactionId[..12].CopyTo(mask[4..16]);
                for (int i = 0; i < 16; i++) ipBytes[i] ^= mask[i];
            }
            endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
            return true;
        }
        return false;
    }

    /// <summary>向单个 STUN 端点发送探测包（含 1 次重传），返回 NAT 映射后的外网地址与端口。</summary>
    public static async Task<IPEndPoint?> QueryEndpointAsync(
        Socket udpSocket,
        IPEndPoint serverEndpoint,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var req = BuildBindingRequest(out var txId);
        var recvBuf = new byte[512];
        var targetEndpoint = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
            && serverEndpoint.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(serverEndpoint.Address.MapToIPv6(), serverEndpoint.Port)
            : serverEndpoint;
        var anyRemote = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await udpSocket.SendToAsync(req, SocketFlags.None, targetEndpoint, cts.Token).ConfigureAwait(false);
                var sliceDeadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(Math.Max(200, timeout.TotalMilliseconds / 2));

                while (!cts.IsCancellationRequested && DateTimeOffset.UtcNow < sliceDeadline)
                {
                    using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    var remaining = sliceDeadline - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    recvCts.CancelAfter(remaining);

                    var res = await udpSocket.ReceiveFromAsync(recvBuf, SocketFlags.None, anyRemote, recvCts.Token)
                        .ConfigureAwait(false);
                    if (TryParseBindingResponse(recvBuf.AsSpan(0, res.ReceivedBytes), txId, out var mapped))
                        return mapped;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 单次重试超时，继续下一次尝试或返回 null。
            }
            catch (SocketException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// 在同一本地 UDP 套接字上向两个不同 STUN 服务器探测外网映射口，判定本机 NAT 类型与端口步长。
    /// </summary>
    public static async Task<P2pStunResult> ProbeNatAsync(
        Socket udpSocket,
        IReadOnlyList<IPEndPoint> stunEndpoints,
        IReadOnlySet<IPAddress>? localAddresses = null,
        TimeSpan? perServerTimeout = null,
        CancellationToken ct = default)
    {
        // 单次并发发包给全部 STUN 节点（各自独立 TransactionId），同一 Socket 收齐 2 个不同服务器回包即刻返回，
        // 将 STUN 探测耗时从串行 ~1200ms 压缩到 ~100ms，并避免单个失效节点拖慢打洞。
        var timeout = perServerTimeout ?? TimeSpan.FromMilliseconds(900);
        var distinct = stunEndpoints.Take(5).ToList();
        if (distinct.Count == 0)
            return new P2pStunResult(P2pNatType.UdpBlocked, null, 0, null, null, null);

        var pending = new List<(byte[] TxId, IPEndPoint Server, IPAddress NormIp)>(distinct.Count);
        foreach (var ep in distinct)
        {
            var req = BuildBindingRequest(out var txId);
            var target = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
                && ep.AddressFamily == AddressFamily.InterNetwork
                ? new IPEndPoint(ep.Address.MapToIPv6(), ep.Port)
                : ep;
            var normIp = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            pending.Add((txId, target, normIp));
            try { await udpSocket.SendToAsync(req, SocketFlags.None, target, ct).ConfigureAwait(false); }
            catch { }
        }

        var responses = new IPEndPoint?[pending.Count];
        var receivedCount = 0;

        bool HasTwoEnough()
        {
            if (receivedCount < 2) return false;
            IPAddress? firstIp = null;
            for (int i = 0; i < responses.Length; i++)
            {
                if (responses[i] is null) continue;
                if (firstIp is null) firstIp = pending[i].NormIp;
                else if (!pending[i].NormIp.Equals(firstIp)) return true;
            }
            // 所有候选来自同一 IP（如单机回环测试双端口模拟）时，收到 2 个不同索引响应即满足条件
            return pending.Select(p => p.NormIp).Distinct().Count() <= 1;
        }

        var recvBuf = new byte[512];
        var anyRemote = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        totalCts.CancelAfter(timeout);
        var retried = false;
        var retryAt = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(Math.Max(180, timeout.TotalMilliseconds / 2));

        while (!totalCts.IsCancellationRequested && !HasTwoEnough())
        {
            if (!retried && DateTimeOffset.UtcNow >= retryAt)
            {
                retried = true;
                for (int i = 0; i < pending.Count; i++)
                {
                    if (responses[i] is not null) continue;
                    var (txId, server, _) = pending[i];
                    var req = new byte[20];
                    BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), BindingRequestType);
                    BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0);
                    BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), MagicCookie);
                    txId.CopyTo(req.AsSpan(8, 12));
                    try { await udpSocket.SendToAsync(req, SocketFlags.None, server, totalCts.Token).ConfigureAwait(false); }
                    catch { }
                }
            }

            SocketReceiveFromResult res;
            try
            {
                using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                sliceCts.CancelAfter(TimeSpan.FromMilliseconds(220));
                res = await udpSocket.ReceiveFromAsync(recvBuf, SocketFlags.None, anyRemote, sliceCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!totalCts.IsCancellationRequested) { continue; }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }

            var span = recvBuf.AsSpan(0, res.ReceivedBytes);
            for (int i = 0; i < pending.Count; i++)
            {
                if (responses[i] is not null) continue;
                if (!TryParseBindingResponse(span, pending[i].TxId, out var mapped) || mapped is null) continue;
                responses[i] = mapped;
                receivedCount++;
                break;
            }
        }

        // 按出口公网 IP 分组后再比较端口：
        // 若本机开启了代理分流（国内直连 + 海外走代理）或双线出口，不同 STUN 服务器可能返回不同的外网 IP；
        // 优先选择命中最多的（同数时按国内优先顺序取首个）外网 IP，且仅在同一外网 IP 下比较端口是否漂移，
        // 杜绝把原本可直连穿透的 Cone NAT 误判成 Symmetric！
        var collected = new List<(IPEndPoint Mapped, IPAddress NormMappedIp, IPAddress ServerIp, string ServerLabel)>();
        for (int i = 0; i < responses.Length; i++)
        {
            var mapped = responses[i];
            if (mapped is null) continue;
            var normMappedIp = mapped.Address.IsIPv4MappedToIPv6 ? mapped.Address.MapToIPv4() : mapped.Address;
            var serverLabel = new IPEndPoint(pending[i].NormIp, pending[i].Server.Port).ToString();
            collected.Add((mapped, normMappedIp, pending[i].NormIp, serverLabel));
        }

        if (collected.Count == 0)
            return new P2pStunResult(P2pNatType.UdpBlocked, null, 0, null, null, null);

        var primaryGroup = collected
            .GroupBy(x => x.NormMappedIp)
            .OrderByDescending(g => g.Count())
            .First()
            .ToList();

        var firstEntry = primaryGroup[0];
        var first = firstEntry.Mapped;
        var firstServerAddress = firstEntry.ServerIp;
        var firstServer = firstEntry.ServerLabel;
        IPEndPoint? second = primaryGroup.Skip(1).FirstOrDefault(x => !x.ServerIp.Equals(firstServerAddress)).Mapped
            ?? (primaryGroup.Count >= 2 ? primaryGroup[1].Mapped : null);

        var localPort = (udpSocket.LocalEndPoint as IPEndPoint)?.Port ?? 0;
        var normalizedFirstIp = firstEntry.NormMappedIp;
        var isDirectPublic = localAddresses is not null
            && localAddresses.Contains(normalizedFirstIp)
            && first.Port == localPort;

        if (isDirectPublic)
        {
            return new P2pStunResult(P2pNatType.OpenInternet, normalizedFirstIp.ToString(), first.Port, second?.Port, 0, firstServer);
        }

        if (second is not null)
        {
            if (second.Port != first.Port)
            {
                var stride = second.Port - first.Port;
                return new P2pStunResult(P2pNatType.Symmetric, normalizedFirstIp.ToString(), first.Port, second.Port, stride, firstServer);
            }
            return new P2pStunResult(P2pNatType.PortRestrictedCone, normalizedFirstIp.ToString(), first.Port, second.Port, 0, firstServer);
        }

        return new P2pStunResult(P2pNatType.PortRestrictedCone, normalizedFirstIp.ToString(), first.Port, null, null, firstServer);
    }

    /// <summary>将主机名+端口列表并发解析为 IPv4 STUN 端点（按原始优先级保序，避免单个不可达域名拖慢 1~2 秒）。</summary>
    public static async Task<IReadOnlyList<IPEndPoint>> ResolveServersAsync(
        IEnumerable<(string Host, int Port)> servers,
        CancellationToken ct = default)
    {
        var list = servers.ToList();
        if (list.Count == 0) return [];

        var tasks = list.Select(async item =>
        {
            var (host, port) = item;
            try
            {
                if (IPAddress.TryParse(host, out var direct))
                    return new IPEndPoint(direct, port);
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(TimeSpan.FromMilliseconds(800));
                var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, dnsCts.Token)
                    .ConfigureAwait(false);
                return addrs.Length > 0 ? new IPEndPoint(addrs[0], port) : null;
            }
            catch
            {
                return null;
            }
        }).ToArray();

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.Where(ep => ep is not null).Select(ep => ep!).ToList();
    }
}
