using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// 局域网加密 UDP 视频接收器（AES-256-GCM + XOR 奇偶校验 FEC）：
/// • 仅在未走 SSH 跳转主机且目标为局域网 IP 时启用，通过 TLS 控制面下发一次性 256-bit 会话密钥；
/// • 每帧支持 1 个 XOR 冗余分片，Wi-Fi 偶发单包丢失 0 重传毫秒级恢复；
/// • 若防火墙拦截或未收到回包，主会话自动留在 TLS TCP，零风险无感回退。
/// </summary>
internal sealed class MacStreamLanUdpReceiver : IAsyncDisposable
{
    private static readonly byte[] ClientDirTag = "CDV1"u8.ToArray();

    private readonly IPEndPoint _remoteEndpoint;
    private readonly uint _sessionId;
    private readonly byte[] _key;
    private readonly Action _onUdpActivated;
    private readonly Action<bool, bool, long, byte[]> _onVideoFrame;
    private readonly Action _onFrameLost;

    private readonly UdpClient _udp;
    private readonly AesGcm _sendAes;
    private readonly object _sendLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly MacStreamUdpFrameAssembler _assembler = new();

    private Task? _recvLoop;
    private Task? _keepaliveLoop;
    private long _sendSeq = 1;
    private int _activated;
    private volatile bool _disposed;

    public MacStreamLanUdpReceiver(
        IPAddress remoteIpv4,
        int remotePort,
        uint sessionId,
        byte[] aes256Key,
        Action onUdpActivated,
        Action<bool, bool, long, byte[]> onVideoFrame,
        Action onFrameLost)
    {
        _remoteEndpoint = new IPEndPoint(remoteIpv4, remotePort);
        _sessionId = sessionId;
        _key = (byte[])aes256Key.Clone();
        _sendAes = new AesGcm(_key, 16);
        _onUdpActivated = onUdpActivated;
        _onVideoFrame = onVideoFrame;
        _onFrameLost = onFrameLost;

        // 必须显式绑定本地临时端口（IPAddress.Any:0），否则 Windows 上 ReceiveAsync 抢在 SendAsync 之前调用会触发 WSAEINVAL。
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _udp.Client.ReceiveBufferSize = 4 * 1024 * 1024;
        _udp.Client.SendBufferSize = 512 * 1024;
        // 忽略 Windows UDP ICMP Port Unreachable 引发的 ConnectionReset 异常。
        if (OperatingSystem.IsWindows())
        {
            const int SioUdpConnReset = -1744830452;
            try { _udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); } catch { }
        }
    }

    public bool IsActivated => Volatile.Read(ref _activated) == 1;
    public long FecRecoveredCount => _assembler.FecRecoveredCount;
    public long LostFrameCount => _assembler.LostFrameCount;

    /// <summary>通过已认证的内网加密 UDP 通道发送低延迟控制报文（如高频鼠标移动），绕过 TCP 队头阻塞。</summary>
    public bool TrySendControlMove(string json)
    {
        if (!IsActivated || _disposed || string.IsNullOrEmpty(json)) return false;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(json);
        if (utf8.Length > 1024) return false;
        var plain = ArrayPool<byte>.Shared.Rent(1 + utf8.Length);
        try
        {
            plain[0] = 0x30;
            utf8.CopyTo(plain.AsSpan(1));
            var datagram = new byte[16 + 1 + utf8.Length + 16];
            BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(0, 4), _sessionId);
            ClientDirTag.AsSpan(0, 4).CopyTo(datagram.AsSpan(4, 4));
            var seq = (ulong)Interlocked.Increment(ref _sendSeq);
            BinaryPrimitives.WriteUInt64BigEndian(datagram.AsSpan(8, 8), seq);
            lock (_sendLock)
            {
                if (_disposed) return false;
                _sendAes.Encrypt(
                    nonce: datagram.AsSpan(4, 12),
                    plaintext: plain.AsSpan(0, 1 + utf8.Length),
                    ciphertext: datagram.AsSpan(16, 1 + utf8.Length),
                    tag: datagram.AsSpan(16 + 1 + utf8.Length, 16),
                    associatedData: datagram.AsSpan(0, 4));
            }
            _ = _udp.SendAsync(datagram, datagram.Length, _remoteEndpoint);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plain);
        }
    }

    public void Start()
    {
        _recvLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _keepaliveLoop = Task.Run(() => ProbeAndKeepaliveLoopAsync(_cts.Token));
    }

    private async Task ProbeAndKeepaliveLoopAsync(CancellationToken ct)
    {
        try
        {
            // 启动时发 3 次快速探测包（0ms / 60ms / 150ms），迅速完成内网 UDP 升级。
            await SendProbeAsync(ct).ConfigureAwait(false);
            await Task.Delay(60, ct).ConfigureAwait(false);
            if (!IsActivated) await SendProbeAsync(ct).ConfigureAwait(false);
            await Task.Delay(90, ct).ConfigureAwait(false);
            if (!IsActivated) await SendProbeAsync(ct).ConfigureAwait(false);

            // 若 500ms 内成功升级为内网 UDP，则每 3 秒发保活；否则停止探测保持 TLS TCP。
            await Task.Delay(350, ct).ConfigureAwait(false);
            if (!IsActivated) return;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await SendProbeAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* 忽略网络异常，主控制面仍走 TLS TCP */ }
    }

    private async Task SendProbeAsync(CancellationToken ct)
    {
        var datagram = EncryptDatagram(_sessionId, _key, ClientDirTag, (ulong)Interlocked.Increment(ref _sendSeq), [0x10]);
        await _udp.SendAsync(datagram, _remoteEndpoint, ct).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        using var aes = new AesGcm(_key, 16);
        var recvBuf = ArrayPool<byte>.Shared.Rent(4096);
        var plainBuf = ArrayPool<byte>.Shared.Rent(2048);
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                int recvLen = await _udp.Client.ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (recvLen < 33) continue; // 4 sid + 12 nonce + >=1 ct + 16 tag

                var buf = recvBuf.AsSpan(0, recvLen);
                uint sid = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(0, 4));
                if (sid != _sessionId) continue;

                int ctLen = recvLen - 32;
                if (ctLen <= 0 || ctLen > plainBuf.Length) continue;

                try
                {
                    aes.Decrypt(
                        nonce: buf.Slice(4, 12),
                        ciphertext: buf.Slice(16, ctLen),
                        tag: buf.Slice(recvLen - 16, 16),
                        plaintext: plainBuf.AsSpan(0, ctLen),
                        associatedData: buf.Slice(0, 4));
                }
                catch (CryptographicException)
                {
                    continue;
                }

                byte msgType = plainBuf[0];
                if (msgType == 0x11)
                {
                    MarkActivated();
                    continue;
                }

                if (msgType is 0x20 or 0x21 or 0x22 && ctLen >= 20)
                {
                    MarkActivated();
                    var outcome = _assembler.Ingest(plainBuf.AsSpan(0, ctLen));
                    if (outcome.CompletedFrame is { } frame)
                    {
                        _onVideoFrame(frame.IsKey, frame.IsHevc, frame.TimestampUs, frame.Payload);
                    }
                    else if (outcome.UnrecoverableLoss)
                    {
                        _onFrameLost();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch { /* 忽略套接字关闭异常 */ }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuf);
            ArrayPool<byte>.Shared.Return(plainBuf);
        }
    }

    private void MarkActivated()
    {
        if (Interlocked.Exchange(ref _activated, 1) == 0)
            _onUdpActivated();
    }

    internal static byte[] EncryptDatagram(uint sessionId, byte[] key, ReadOnlySpan<byte> dirTag, ulong seq, ReadOnlySpan<byte> plaintext)
    {
        var outBuf = new byte[16 + plaintext.Length + 16];
        BinaryPrimitives.WriteUInt32BigEndian(outBuf.AsSpan(0, 4), sessionId);
        dirTag[..4].CopyTo(outBuf.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(outBuf.AsSpan(8, 8), seq);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(
            nonce: outBuf.AsSpan(4, 12),
            plaintext: plaintext,
            ciphertext: outBuf.AsSpan(16, plaintext.Length),
            tag: outBuf.AsSpan(16 + plaintext.Length, 16),
            associatedData: outBuf.AsSpan(0, 4));
        return outBuf;
    }

    /// <summary>判断目标 IP 是否属于局域网/私有网段（RFC1918 / Link-Local / Loopback / ULA）。</summary>
    internal static bool IsLanAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] is >= 16 and <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 ULA
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _udp.Dispose(); } catch { }
        if (_recvLoop is not null) { try { await _recvLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { } }
        if (_keepaliveLoop is not null) { try { await _keepaliveLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { } }
        lock (_sendLock) { _sendAes.Dispose(); }
        CryptographicOperations.ZeroMemory(_key);
        _cts.Dispose();
    }
}

internal readonly record struct AssembledVideoFrame(bool IsKey, bool IsHevc, long TimestampUs, byte[] Payload);
internal readonly record struct UdpIngestResult(AssembledVideoFrame? CompletedFrame, bool UnrecoverableLoss);

/// <summary>
/// 无锁单消费者 UDP 视频帧重组器 + XOR 奇偶校验单分片丢包恢复器。
/// </summary>
internal sealed class MacStreamUdpFrameAssembler
{
    private sealed class FrameBucket
    {
        public uint FrameId;
        public bool IsKey;
        public bool IsHevc;
        public long TimestampUs;
        public int DataCount;
        public int ReceivedData;
        public byte[]?[] Shards = [];
        public byte[]? FecPayload;
        public ushort FecXorLen;
        public int GroupParityCount;
        public byte[]?[]? GroupFecPayloads;
        public ushort[]? GroupFecXorLens;
        public bool Completed;
    }

    private readonly Dictionary<uint, FrameBucket> _buckets = new();
    private uint _lastDeliveredFrameId;
    private bool _hasDelivered;
    private bool _dropUntilKey;

    public long FecRecoveredCount { get; private set; }
    public long LostFrameCount { get; private set; }

    public UdpIngestResult Ingest(ReadOnlySpan<byte> plain)
    {
        if (plain.Length < 20) return default;
        byte msgType = plain[0];
        byte flags = plain[1];
        uint frameId = BinaryPrimitives.ReadUInt32BigEndian(plain.Slice(2, 4));
        ushort shardIdx = BinaryPrimitives.ReadUInt16BigEndian(plain.Slice(6, 2));
        ushort dataCount = BinaryPrimitives.ReadUInt16BigEndian(plain.Slice(8, 2));
        long tsUs = BinaryPrimitives.ReadInt64BigEndian(plain.Slice(10, 8));
        ushort origOrXorLen = BinaryPrimitives.ReadUInt16BigEndian(plain.Slice(18, 2));
        var body = plain[20..];

        if (dataCount == 0 || dataCount > 1024) return default;
        if (_hasDelivered && IsOlder(frameId, _lastDeliveredFrameId)) return default;

        if (!_buckets.TryGetValue(frameId, out var bucket))
        {
            bucket = new FrameBucket
            {
                FrameId = frameId,
                IsKey = (flags & 1) != 0,
                IsHevc = (flags & 2) != 0,
                TimestampUs = tsUs,
                DataCount = dataCount,
                Shards = new byte[]?[dataCount],
            };
            _buckets[frameId] = bucket;
        }
        if (bucket.Completed || bucket.DataCount != dataCount) return default;

        if (msgType == 0x20)
        {
            if (shardIdx >= dataCount || body.Length != origOrXorLen) return default;
            if (bucket.Shards[shardIdx] is null)
            {
                bucket.Shards[shardIdx] = body.ToArray();
                bucket.ReceivedData++;
            }
        }
        else if (msgType == 0x21)
        {
            if (bucket.FecPayload is null)
            {
                bucket.FecPayload = body.ToArray();
                bucket.FecXorLen = origOrXorLen;
            }
        }
        else if (msgType == 0x22)
        {
            // 0x22 交错分组 XOR FEC：原 shardIdx 2 字节承载 [groupIdx:1][parityCount:1]
            int groupIdx = plain[6];
            int parityCount = plain[7];
            if (parityCount is >= 2 and <= 64 && groupIdx < parityCount)
            {
                if (bucket.GroupFecPayloads is null || bucket.GroupParityCount != parityCount)
                {
                    bucket.GroupParityCount = parityCount;
                    bucket.GroupFecPayloads = new byte[]?[parityCount];
                    bucket.GroupFecXorLens = new ushort[parityCount];
                }
                if (bucket.GroupFecPayloads[groupIdx] is null)
                {
                    bucket.GroupFecPayloads[groupIdx] = body.ToArray();
                    bucket.GroupFecXorLens![groupIdx] = origOrXorLen;
                }
            }
        }

        // 完整收到所有数据分片，或通过单片/交错分组 XOR 校验 0ms 瞬时恢复 -> 立即完成！
        if (bucket.ReceivedData == bucket.DataCount)
        {
            return CompleteBucket(bucket);
        }
        if (bucket.ReceivedData == bucket.DataCount - 1 && bucket.FecPayload is not null)
        {
            if (TryRecoverSingleMissingShard(bucket))
            {
                FecRecoveredCount++;
                return CompleteBucket(bucket);
            }
        }
        if (bucket.GroupFecPayloads is not null && bucket.GroupParityCount >= 2
            && bucket.ReceivedData >= bucket.DataCount - bucket.GroupParityCount)
        {
            int recoveredNow = TryRecoverInterleavedGroups(bucket);
            if (recoveredNow > 0)
            {
                FecRecoveredCount += recoveredNow;
                if (bucket.ReceivedData == bucket.DataCount)
                    return CompleteBucket(bucket);
            }
        }

        // 若已有更新帧滞留超过 4 帧仍未拼齐，立即清理最老残帧并进入等待关键帧状态。
        bool lost = false;
        if (_buckets.Count > 4)
        {
            uint oldest = frameId;
            foreach (var k in _buckets.Keys)
            {
                if (IsOlder(k, oldest)) oldest = k;
            }
            if (oldest != frameId && _buckets.Remove(oldest))
            {
                lost = true;
                LostFrameCount++;
                _dropUntilKey = true;
            }
        }
        return new UdpIngestResult(null, lost);
    }

    private UdpIngestResult CompleteBucket(FrameBucket bucket)
    {
        bucket.Completed = true;

        bool droppedOlder = false;
        if (_hasDelivered && bucket.FrameId - _lastDeliveredFrameId > 1 && !bucket.IsKey)
            droppedOlder = true;

        _lastDeliveredFrameId = bucket.FrameId;
        _hasDelivered = true;

        var toRemove = new List<uint>();
        foreach (var k in _buckets.Keys)
        {
            if (k == bucket.FrameId || IsOlder(k, bucket.FrameId))
                toRemove.Add(k);
        }
        foreach (var k in toRemove) _buckets.Remove(k);

        if (bucket.IsKey)
        {
            _dropUntilKey = false;
        }
        else if (droppedOlder || _dropUntilKey)
        {
            // 丢帧后绝不向硬件解码器投递缺参考帧的孤立 P 帧，避免花屏或触发解码器重置卡顿。
            _dropUntilKey = true;
            if (droppedOlder) LostFrameCount++;
            return new UdpIngestResult(null, droppedOlder);
        }

        int totalLen = 0;
        for (int i = 0; i < bucket.DataCount; i++) totalLen += bucket.Shards[i]!.Length;

        var full = new byte[totalLen];
        int offset = 0;
        for (int i = 0; i < bucket.DataCount; i++)
        {
            var s = bucket.Shards[i]!;
            s.CopyTo(full.AsSpan(offset));
            offset += s.Length;
        }

        return new UdpIngestResult(
            new AssembledVideoFrame(bucket.IsKey, bucket.IsHevc, bucket.TimestampUs, full),
            false);
    }

    private static bool TryRecoverSingleMissingShard(FrameBucket bucket)
    {
        int missingIdx = -1;
        ushort recoveredLen = bucket.FecXorLen;
        for (int i = 0; i < bucket.DataCount; i++)
        {
            if (bucket.Shards[i] is { } s)
                recoveredLen ^= (ushort)s.Length;
            else
                missingIdx = i;
        }
        if (missingIdx < 0 || recoveredLen == 0 || recoveredLen > bucket.FecPayload!.Length)
            return false;

        var recovered = new byte[recoveredLen];
        bucket.FecPayload.AsSpan(0, recoveredLen).CopyTo(recovered);
        for (int i = 0; i < bucket.DataCount; i++)
        {
            if (i == missingIdx) continue;
            RemoteFlow.P2p.WinStreamWireCodec.XorInto(recovered, bucket.Shards[i]!);
        }
        bucket.Shards[missingIdx] = recovered;
        bucket.ReceivedData++;
        return true;
    }

    private static int TryRecoverInterleavedGroups(FrameBucket bucket)
    {
        var payloads = bucket.GroupFecPayloads!;
        var xorLens = bucket.GroupFecXorLens!;
        int pCount = bucket.GroupParityCount;
        int recoveredTotal = 0;

        for (int g = 0; g < pCount; g++)
        {
            var fec = payloads[g];
            if (fec is null) continue;

            int missingIdx = -1;
            int missingCount = 0;
            ushort recoveredLen = xorLens[g];
            for (int i = g; i < bucket.DataCount; i += pCount)
            {
                if (bucket.Shards[i] is { } s)
                {
                    recoveredLen ^= (ushort)s.Length;
                }
                else
                {
                    missingIdx = i;
                    missingCount++;
                    if (missingCount > 1) break;
                }
            }
            if (missingCount != 1 || missingIdx < 0 || recoveredLen == 0 || recoveredLen > fec.Length)
                continue;

            var recovered = new byte[recoveredLen];
            fec.AsSpan(0, recoveredLen).CopyTo(recovered);
            for (int i = g; i < bucket.DataCount; i += pCount)
            {
                if (i == missingIdx) continue;
                RemoteFlow.P2p.WinStreamWireCodec.XorInto(recovered, bucket.Shards[i]!);
            }
            bucket.Shards[missingIdx] = recovered;
            bucket.ReceivedData++;
            recoveredTotal++;
        }
        return recoveredTotal;
    }

    private static bool IsOlder(uint a, uint b) => (int)(a - b) < 0;
}
