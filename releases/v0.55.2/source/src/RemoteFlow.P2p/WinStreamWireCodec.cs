using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RemoteFlow.P2p;

/// <summary>12 字节极速二进制鼠标输入包（<see cref="P2pPacketType.InputFastControl"/> = 0x52）。</summary>
public readonly record struct WinStreamMousePacket(
    bool IsRelative,
    bool HasButtons,
    bool HasWheel,
    bool IsMouseMove,
    short XOrDx,
    short YOrDy,
    short WheelDelta,
    byte ButtonMask,
    byte ButtonEdge,
    ushort Sequence,
    bool IsWheelHorizontal = false);

/// <summary>已重组完成的单帧硬件编码视频数据（Annex-B H.264 / HEVC）。</summary>
public readonly record struct WinStreamAssembledFrame(
    uint FrameId,
    bool IsKeyFrame,
    bool IsHevc,
    bool CursorHiddenHint,
    uint TimestampMs,
    byte[] Payload,
    bool RecoveredByFec);

/// <summary>
/// Windows 高速画面二进制线缆编解码器（纯托管平台无关，零 JSON 分配）：
/// • <c>0x52</c> 12 字节二进制鼠标控制包（桌面绝对 + 游戏相对位移）；
/// • <c>0x50</c> 视频分片 + XOR 前向纠错（FEC）分包与重组（单包丢失 0ms 瞬时无重传恢复）。
/// </summary>
public static class WinStreamWireCodec
{
    public const int MousePacketSize = 12;
    public const int VideoHeaderSize = 15;
    public const int MaxVideoChunkPayload = 1260;
    public const int MaxVideoChunks = 4096;

    private const byte MouseFlagRelative = 0x01;
    private const byte MouseFlagButtons = 0x02;
    private const byte MouseFlagWheel = 0x04;
    private const byte MouseFlagMove = 0x08;
    private const byte MouseFlagWheelHorizontal = 0x10;

    private const byte VideoFlagKeyFrame = 0x01;
    private const byte VideoFlagHevc = 0x02;
    private const byte VideoFlagCursorHidden = 0x04;

    public static byte[] EncodeMousePacket(in WinStreamMousePacket p)
    {
        var buf = new byte[MousePacketSize];
        buf[0] = (byte)P2pPacketType.InputFastControl;
        byte flags = 0;
        if (p.IsRelative) flags |= MouseFlagRelative;
        if (p.HasButtons) flags |= MouseFlagButtons;
        if (p.HasWheel) flags |= MouseFlagWheel;
        if (p.IsMouseMove) flags |= MouseFlagMove;
        if (p.IsWheelHorizontal) flags |= MouseFlagWheelHorizontal;
        buf[1] = flags;
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), p.XOrDx);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(4, 2), p.YOrDy);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), p.WheelDelta);
        buf[8] = p.ButtonMask;
        buf[9] = p.ButtonEdge;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), p.Sequence);
        return buf;
    }

    public static bool TryDecodeMousePacket(ReadOnlySpan<byte> datagram, out WinStreamMousePacket packet)
    {
        packet = default;
        if (datagram.Length < MousePacketSize || datagram[0] != (byte)P2pPacketType.InputFastControl)
            return false;

        var flags = datagram[1];
        packet = new WinStreamMousePacket(
            IsRelative: (flags & MouseFlagRelative) != 0,
            HasButtons: (flags & MouseFlagButtons) != 0,
            HasWheel: (flags & MouseFlagWheel) != 0,
            IsMouseMove: (flags & MouseFlagMove) != 0,
            XOrDx: BinaryPrimitives.ReadInt16BigEndian(datagram.Slice(2, 2)),
            YOrDy: BinaryPrimitives.ReadInt16BigEndian(datagram.Slice(4, 2)),
            WheelDelta: BinaryPrimitives.ReadInt16BigEndian(datagram.Slice(6, 2)),
            ButtonMask: datagram[8],
            ButtonEdge: datagram[9],
            Sequence: BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(10, 2)),
            IsWheelHorizontal: (flags & MouseFlagWheelHorizontal) != 0);
        return true;
    }

    /// <summary>
    /// 将一帧编码后的视频切分为不超过 <see cref="MaxVideoChunkPayload"/> 的 UDP 数据报，
    /// 并按 <paramref name="addXorParity"/> 生成 1 个整帧 XOR 校验片（可 0ms 恢复任意 1 个丢失数据片）。
    /// </summary>
    public static List<byte[]> FragmentVideoFrame(
        uint frameId,
        ReadOnlySpan<byte> encodedFrame,
        bool isKeyFrame,
        bool isHevc,
        bool cursorHiddenHint,
        uint timestampMs,
        bool addXorParity = true,
        int fecGroupSize = 8)
    {
        if (encodedFrame.Length == 0) return [];

        var dataCount = (encodedFrame.Length + MaxVideoChunkPayload - 1) / MaxVideoChunkPayload;
        if (dataCount > MaxVideoChunks) throw new ArgumentOutOfRangeException(nameof(encodedFrame), "单帧视频过大，超出分片上限。");

        // 单分片帧无需额外校验片；多分片帧按「交错分组」动态调节 XOR 校验比例：
        // fecGroupSize = 0（零丢包内网省流）/ 8（默认 ~12.5%）/ 4（中弱网 ~25%）/ 3（强弱网 ~33%）。
        // 末片真实长度写进其所在组的校验片头 2 字节，接收端直接按报文头 parityCount 还原，100% 向后兼容。
        var clampedGroup = fecGroupSize <= 0 ? 0 : Math.Clamp(fecGroupSize, 2, 16);
        var parityCount = addXorParity && clampedGroup > 0 && dataCount >= 2
            ? Math.Min(255, (dataCount + clampedGroup - 1) / clampedGroup)
            : 0;
        byte flags = 0;
        if (isKeyFrame) flags |= VideoFlagKeyFrame;
        if (isHevc) flags |= VideoFlagHevc;
        if (cursorHiddenHint) flags |= VideoFlagCursorHidden;

        var packets = new List<byte[]>(dataCount + parityCount);
        byte[][]? parityPkts = null;
        if (parityCount > 0)
        {
            // 直接分配最终校验片缓冲并在载荷区就地异或，消除额外 xorBufs 分配与全量拷贝。
            parityPkts = new byte[parityCount][];
            for (int g = 0; g < parityCount; g++)
                parityPkts[g] = new byte[VideoHeaderSize + 2 + MaxVideoChunkPayload];
        }
        ushort lastLen = 0;

        for (int i = 0; i < dataCount; i++)
        {
            var offset = i * MaxVideoChunkPayload;
            var len = Math.Min(MaxVideoChunkPayload, encodedFrame.Length - offset);
            if (i == dataCount - 1) lastLen = (ushort)len;

            var slice = encodedFrame.Slice(offset, len);
            var pkt = new byte[VideoHeaderSize + len];
            WriteVideoHeader(pkt, frameId, (ushort)i, (ushort)dataCount, (byte)parityCount, flags, timestampMs);
            slice.CopyTo(pkt.AsSpan(VideoHeaderSize));
            packets.Add(pkt);

            if (parityPkts is not null)
            {
                XorInto(parityPkts[i % parityCount].AsSpan(VideoHeaderSize + 2), slice);
            }
        }

        if (parityPkts is not null)
        {
            // 校验片负载格式：[2B 本组内「全帧末片」真实长度（不含末片则为满片长度）][MaxVideoChunkPayload 字节 XOR 校验]
            var lastGroup = (dataCount - 1) % parityCount;
            for (int g = 0; g < parityCount; g++)
            {
                var parityPkt = parityPkts[g];
                WriteVideoHeader(parityPkt, frameId, (ushort)(dataCount + g), (ushort)dataCount, (byte)parityCount, flags, timestampMs);
                BinaryPrimitives.WriteUInt16BigEndian(
                    parityPkt.AsSpan(VideoHeaderSize, 2),
                    g == lastGroup ? lastLen : (ushort)MaxVideoChunkPayload);
                packets.Add(parityPkt);
            }
        }

        return packets;
    }

    public static void XorInto(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int b = 0;
        int len = Math.Min(dst.Length, src.Length);
        ref byte dstRef = ref MemoryMarshal.GetReference(dst);
        ref byte srcRef = ref MemoryMarshal.GetReference(src);
        if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
        {
            for (; b + 32 <= len; b += 32)
            {
                var d = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref dstRef, (nuint)b);
                var s = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref srcRef, (nuint)b);
                System.Runtime.Intrinsics.Vector256.StoreUnsafe(d ^ s, ref dstRef, (nuint)b);
            }
        }
        else if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            for (; b + 16 <= len; b += 16)
            {
                var d = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref dstRef, (nuint)b);
                var s = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref srcRef, (nuint)b);
                System.Runtime.Intrinsics.Vector128.StoreUnsafe(d ^ s, ref dstRef, (nuint)b);
            }
        }
        for (; b + 8 <= len; b += 8)
        {
            var d = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dstRef, b));
            var s = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, b));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, b), d ^ s);
        }
        for (; b < len; b++)
        {
            Unsafe.Add(ref dstRef, b) ^= Unsafe.Add(ref srcRef, b);
        }
    }

    private static void WriteVideoHeader(
        Span<byte> dst,
        uint frameId,
        ushort chunkIdx,
        ushort dataCount,
        byte parityCount,
        byte flags,
        uint timestampMs)
    {
        dst[0] = (byte)P2pPacketType.MediaVideoChunk;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(1, 4), frameId);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(5, 2), chunkIdx);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(7, 2), dataCount);
        dst[9] = parityCount;
        dst[10] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(11, 4), timestampMs);
    }

    /// <summary>接收端视频分片重组器（有界窗口 + 单包 XOR FEC 无重传恢复 + 自动淘汰旧残缺帧）。</summary>
    public sealed class VideoFrameAssembler
    {
        private sealed class FrameBucket(uint frameId, int dataCount, int parityCount, byte flags, uint timestampMs)
        {
            public uint FrameId { get; } = frameId;
            public int DataCount { get; } = dataCount;
            public int ParityCount { get; } = parityCount;
            public byte Flags { get; } = flags;
            public uint TimestampMs { get; } = timestampMs;
            public byte[]?[] DataChunks { get; } = new byte[]?[dataCount];
            public int ReceivedDataCount { get; set; }
            public int HighestDataChunkIdx { get; set; } = -1;
            public int FecRecoveredChunks { get; set; }
            public byte[]?[] ParityPayloads { get; } = new byte[]?[Math.Max(1, parityCount)];
            public ushort[] ParityLastLens { get; } = new ushort[Math.Max(1, parityCount)];
            public HashSet<ushort>? NackedChunks { get; set; }
        }

        private readonly Dictionary<uint, FrameBucket> _buckets = new();
        private readonly List<uint> _evictScratch = new(8);
        private uint _highestCompletedFrameId;
        private bool _hasCompleted;
        private long _winExpectedChunks;
        private long _winLostChunks;
        private long _winBytes;
        private uint _pendingNackFrameId;
        private List<ushort>? _pendingNackIndices;

        public long FecRecoveredCount { get; private set; }
        public long LostFrameCount { get; private set; }
        public long NackRequestedCount { get; private set; }

        /// <summary>提取最近一次检测到的单帧缺片 NACK 请求（仅 1~8 片小范围丢包，毫秒级定点补包避免整帧重传 IDR 风暴）。</summary>
        public bool TryDequeuePendingNack(out uint frameId, out ushort[] missingIndices)
        {
            var list = _pendingNackIndices;
            if (list is null || list.Count == 0)
            {
                frameId = 0;
                missingIndices = [];
                return false;
            }
            frameId = _pendingNackFrameId;
            missingIndices = list.ToArray();
            _pendingNackIndices = null;
            NackRequestedCount += missingIndices.Length;
            return true;
        }

        /// <summary>读取并清零最近采样窗口（500ms）内的 FEC 前真实丢包率与接收字节数，供弱网自适应码控使用。</summary>
        public (double LossRate, long Bytes) ConsumeWindowStats()
        {
            var expected = Interlocked.Exchange(ref _winExpectedChunks, 0);
            var lost = Interlocked.Exchange(ref _winLostChunks, 0);
            var bytes = Interlocked.Exchange(ref _winBytes, 0);
            var rate = expected > 0 ? Math.Clamp((double)lost / expected, 0.0, 1.0) : 0.0;
            return (rate, bytes);
        }

        public bool TryPushChunk(ReadOnlySpan<byte> datagram, out WinStreamAssembledFrame frame)
        {
            frame = default;
            if (datagram.Length <= VideoHeaderSize || datagram[0] != (byte)P2pPacketType.MediaVideoChunk)
                return false;

            var frameId = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(1, 4));
            var chunkIdx = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(5, 2));
            var dataCount = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(7, 2));
            var parityCount = datagram[9];
            var flags = datagram[10];
            var timestampMs = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(11, 4));
            if (dataCount == 0 || dataCount > MaxVideoChunks || chunkIdx >= dataCount + parityCount)
                return false;

            if (_hasCompleted && !IsNewerFrame(frameId, _highestCompletedFrameId))
                return false;

            if (!_buckets.TryGetValue(frameId, out var bucket))
            {
                // 乱序到达的首片不是丢帧。只限制在途桶，等确认推进到下一个完整帧时再统计缺口。
                if (_buckets.Count >= 6)
                {
                    var oldest = _buckets.Keys.First();
                    foreach (var id in _buckets.Keys)
                        if (IsNewerFrame(oldest, id)) oldest = id;
                    if (!IsNewerFrame(frameId, oldest)) return false;
                    if (_buckets.TryGetValue(oldest, out var evicted))
                    {
                        Interlocked.Add(ref _winExpectedChunks, evicted.DataCount);
                        Interlocked.Add(ref _winLostChunks, Math.Max(1, evicted.DataCount - evicted.ReceivedDataCount));
                    }
                    _buckets.Remove(oldest);
                }
                bucket = new FrameBucket(frameId, dataCount, parityCount, flags, timestampMs);
                _buckets[frameId] = bucket;
            }
            else if (bucket.DataCount != dataCount)
            {
                return false;
            }

            if (chunkIdx < dataCount)
            {
                if (bucket.DataChunks[chunkIdx] is null)
                {
                    bucket.DataChunks[chunkIdx] = datagram[VideoHeaderSize..].ToArray();
                    bucket.ReceivedDataCount++;
                    if (chunkIdx > bucket.HighestDataChunkIdx)
                        bucket.HighestDataChunkIdx = chunkIdx;
                }
            }
            else if (chunkIdx >= dataCount && datagram.Length >= VideoHeaderSize + 2 + MaxVideoChunkPayload)
            {
                var g = chunkIdx - dataCount;
                if (g < bucket.ParityPayloads.Length && bucket.ParityCount > 0)
                {
                    bucket.ParityLastLens[g] = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(VideoHeaderSize, 2));
                    bucket.ParityPayloads[g] = datagram.Slice(VideoHeaderSize + 2, MaxVideoChunkPayload).ToArray();
                }
            }

            // 全部数据片到齐：直接拼装。
            if (bucket.ReceivedDataCount == bucket.DataCount)
            {
                frame = FinalizeBucket(bucket, recoveredByFec: false);
                return true;
            }

            // 交错分组 XOR 恢复：每个校验组仅缺 1 个数据片时 0ms 异或还原（可连续恢复多组，抗突发丢包）。
            if (bucket.ParityCount > 0 && bucket.ReceivedDataCount >= bucket.DataCount - bucket.ParityCount)
            {
                var recoveredAny = false;
                for (int g = 0; g < bucket.ParityCount; g++)
                {
                    var parity = bucket.ParityPayloads[g];
                    if (parity is null) continue;

                    var missingIdx = -1;
                    var missingCount = 0;
                    for (int i = g; i < bucket.DataCount; i += bucket.ParityCount)
                    {
                        if (bucket.DataChunks[i] is null)
                        {
                            missingCount++;
                            missingIdx = i;
                            if (missingCount > 1) break;
                        }
                    }

                    if (missingCount != 1) continue;

                    var recoveredLen = missingIdx == bucket.DataCount - 1
                        ? Math.Clamp((int)bucket.ParityLastLens[g], 1, MaxVideoChunkPayload)
                        : MaxVideoChunkPayload;
                    var recovered = new byte[recoveredLen];
                    Buffer.BlockCopy(parity, 0, recovered, 0, recoveredLen);

                    for (int i = g; i < bucket.DataCount; i += bucket.ParityCount)
                    {
                        if (i == missingIdx) continue;
                        var chunk = bucket.DataChunks[i]!;
                        XorInto(recovered, chunk);
                    }

                    bucket.DataChunks[missingIdx] = recovered;
                    bucket.ReceivedDataCount++;
                    bucket.FecRecoveredChunks++;
                    FecRecoveredCount++;
                    recoveredAny = true;
                }

                if (recoveredAny && bucket.ReceivedDataCount == bucket.DataCount)
                {
                    frame = FinalizeBucket(bucket, recoveredByFec: true);
                    return true;
                }
            }

            // 毫秒级选择性 NACK 缺口探测（对标网易 UU / WebRTC）：
            // 当已收到较后序号的数据片或校验片，且前方出现 <= 8 个缺片（超出单组 XOR 立即恢复能力或未开 FEC）时，
            // 立即触发定点补包请求（仅重传 1~8 KB），避免整帧丢弃触发 300~500 KB 的 IDR 关键帧风暴！
            var reachedTail = chunkIdx >= dataCount || bucket.HighestDataChunkIdx >= bucket.DataCount - 1;
            var gapSpan = bucket.HighestDataChunkIdx + 1 - bucket.ReceivedDataCount;
            if ((reachedTail && bucket.ReceivedDataCount < bucket.DataCount)
                || (bucket.ReceivedDataCount >= 2 && gapSpan >= 2 && (bucket.ParityCount == 0 || gapSpan > bucket.ParityCount)))
            {
                var scanEnd = reachedTail ? bucket.DataCount : bucket.HighestDataChunkIdx;
                List<ushort>? toNack = null;
                for (int i = 0; i < scanEnd; i++)
                {
                    if (bucket.DataChunks[i] is not null) continue;
                    var idx = (ushort)i;
                    if (bucket.NackedChunks is not null && bucket.NackedChunks.Contains(idx)) continue;
                    toNack ??= new List<ushort>(8);
                    toNack.Add(idx);
                    if (toNack.Count >= 8) break;
                }
                if (toNack is { Count: > 0 })
                {
                    bucket.NackedChunks ??= new HashSet<ushort>();
                    foreach (var idx in toNack) bucket.NackedChunks.Add(idx);
                    _pendingNackFrameId = bucket.FrameId;
                    _pendingNackIndices = toNack;
                }
            }

            return false;
        }

        private WinStreamAssembledFrame FinalizeBucket(FrameBucket bucket, bool recoveredByFec)
        {
            var total = 0;
            for (int i = 0; i < bucket.DataCount; i++)
                total += bucket.DataChunks[i]!.Length;

            var assembled = new byte[total];
            var offset = 0;
            for (int i = 0; i < bucket.DataCount; i++)
            {
                var c = bucket.DataChunks[i]!;
                Buffer.BlockCopy(c, 0, assembled, offset, c.Length);
                offset += c.Length;
            }

            Interlocked.Add(ref _winExpectedChunks, bucket.DataCount);
            if (bucket.FecRecoveredChunks > 0)
                Interlocked.Add(ref _winLostChunks, bucket.FecRecoveredChunks);
            Interlocked.Add(ref _winBytes, total);

            _buckets.Remove(bucket.FrameId);
            // 交付新帧后不会再交付旧帧；这里统一统计整帧丢失和残片淘汰，避免重复和乱序误报。
            if (_hasCompleted)
                LostFrameCount += unchecked(bucket.FrameId - _highestCompletedFrameId) - 1;
            if (_buckets.Count > 0)
            {
                _evictScratch.Clear();
                foreach (var id in _buckets.Keys)
                {
                    if (IsNewerFrame(bucket.FrameId, id))
                        _evictScratch.Add(id);
                }
                for (int i = 0; i < _evictScratch.Count; i++)
                    _buckets.Remove(_evictScratch[i]);
            }

            _highestCompletedFrameId = bucket.FrameId;
            _hasCompleted = true;

            return new WinStreamAssembledFrame(
                bucket.FrameId,
                IsKeyFrame: (bucket.Flags & VideoFlagKeyFrame) != 0,
                IsHevc: (bucket.Flags & VideoFlagHevc) != 0,
                CursorHiddenHint: (bucket.Flags & VideoFlagCursorHidden) != 0,
                bucket.TimestampMs,
                assembled,
                recoveredByFec);
        }

        private static bool IsNewerFrame(uint incoming, uint current)
            => unchecked((int)(incoming - current)) > 0;
    }
}
