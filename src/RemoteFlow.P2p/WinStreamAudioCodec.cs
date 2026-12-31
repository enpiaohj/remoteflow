using System.Buffers.Binary;

namespace RemoteFlow.P2p;

/// <summary>
/// 高速画面低延迟实时桌面音频编解码器（48 kHz 立体声 IMA-ADPCM，每帧 20 ms）：
/// • 每帧 960 对立体声采样（1920 个 Int16），压缩后固定 973 字节（14B 帧头 + 959B 双声道 4-bit 差分），
///   天然落入单包 MTU（≤1260B），零分片重组延迟；
/// • 每包自带初始预测值与步长索引（自包含帧），即使 UDP 丢包下一帧 20 ms 立即无损恢复、零爆音漂移；
/// • 内置 DTX 静音检测（<see cref="IsSilent"/>），桌面无声时自动停发（0 bps 零带宽占用）。
/// </summary>
public static class WinStreamAudioCodec
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameSamplesPerChannel = 960; // 20 ms @ 48 kHz
    public const int FrameInterleavedShorts = FrameSamplesPerChannel * Channels; // 1920
    public const int HeaderBytes = 14;
    public const int EncodedPacketBytes = HeaderBytes + (FrameSamplesPerChannel - 1); // 973 bytes
    public const byte FlagsStereo48k = 0x03;

    // ── 上行麦克风（48 kHz 单声道 20ms IMA-ADPCM，单包 491 字节，极低带宽且任意丢包自愈）──
    public const int MicHeaderBytes = 11;
    public const int MicEncodedPacketBytes = MicHeaderBytes + ((FrameSamplesPerChannel - 1 + 1) / 2); // 11 + 480 = 491 bytes
    public const byte FlagsMono48k = 0x01;

    private static readonly int[] IndexTable =
    [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8,
    ];

    private static readonly int[] StepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ];

    /// <summary>快速检测 20 ms PCM 帧是否接近静音（RMS 低于阈值）。</summary>
    public static bool IsSilent(ReadOnlySpan<short> interleavedPcm, int peakThreshold = 48)
    {
        for (int i = 0; i < interleavedPcm.Length; i++)
        {
            int v = interleavedPcm[i];
            if (v > peakThreshold || v < -peakThreshold) return false;
        }
        return true;
    }

    /// <summary>
    /// 编码 20 ms 48 kHz 立体声交错 PCM（1920 shorts）为单个 <see cref="P2pPacketType.MediaAudioChunk"/> 数据报（973 字节）。
    /// 编码器索引跨帧演进以提高音质，但包头携带本帧起点预测值与索引保证任意丢包自愈。
    /// </summary>
    public static byte[] EncodeStereoFrame(
        ReadOnlySpan<short> interleavedPcm,
        ushort sequence,
        uint timestampMs,
        ref int leftIndex,
        ref int rightIndex)
    {
        if (interleavedPcm.Length < FrameInterleavedShorts)
            throw new ArgumentException($"Expected at least {FrameInterleavedShorts} interleaved PCM samples.", nameof(interleavedPcm));

        var packet = new byte[EncodedPacketBytes];
        packet[0] = (byte)P2pPacketType.MediaAudioChunk;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1, 2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(3, 4), timestampMs);
        packet[7] = FlagsStereo48k;

        int leftPred = interleavedPcm[0];
        int rightPred = interleavedPcm[1];
        leftIndex = Math.Clamp(leftIndex, 0, 88);
        rightIndex = Math.Clamp(rightIndex, 0, 88);

        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(8, 2), (short)leftPred);
        packet[10] = (byte)leftIndex;
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(11, 2), (short)rightPred);
        packet[13] = (byte)rightIndex;

        for (int i = 1; i < FrameSamplesPerChannel; i++)
        {
            int lNib = EncodeSample(interleavedPcm[i * 2], ref leftPred, ref leftIndex);
            int rNib = EncodeSample(interleavedPcm[i * 2 + 1], ref rightPred, ref rightIndex);
            packet[HeaderBytes + (i - 1)] = (byte)((lNib & 0x0F) | ((rNib & 0x0F) << 4));
        }

        return packet;
    }

    /// <summary>解码 <see cref="P2pPacketType.MediaAudioChunk"/> 数据报为 48 kHz 立体声交错 PCM（1920 shorts）。</summary>
    public static bool TryDecodeStereoFrame(
        ReadOnlySpan<byte> packet,
        Span<short> outInterleavedPcm,
        out ushort sequence,
        out uint timestampMs)
    {
        sequence = 0;
        timestampMs = 0;
        if (packet.Length < HeaderBytes + 1 || packet[0] != (byte)P2pPacketType.MediaAudioChunk)
            return false;

        int nibCount = packet.Length - HeaderBytes;
        int totalSamplesPerChannel = nibCount + 1;
        if (outInterleavedPcm.Length < totalSamplesPerChannel * Channels)
            return false;

        sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(1, 2));
        timestampMs = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(3, 4));

        int leftPred = BinaryPrimitives.ReadInt16LittleEndian(packet.Slice(8, 2));
        int leftIdx = Math.Clamp((int)packet[10], 0, 88);
        int rightPred = BinaryPrimitives.ReadInt16LittleEndian(packet.Slice(11, 2));
        int rightIdx = Math.Clamp((int)packet[13], 0, 88);

        outInterleavedPcm[0] = (short)leftPred;
        outInterleavedPcm[1] = (short)rightPred;

        for (int i = 0; i < nibCount; i++)
        {
            byte packed = packet[HeaderBytes + i];
            int lNib = packed & 0x0F;
            int rNib = (packed >> 4) & 0x0F;
            outInterleavedPcm[(i + 1) * 2] = (short)DecodeSample(lNib, ref leftPred, ref leftIdx);
            outInterleavedPcm[(i + 1) * 2 + 1] = (short)DecodeSample(rNib, ref rightPred, ref rightIdx);
        }

        return true;
    }

    private static int EncodeSample(int sample, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int diff = sample - predictor;
        int nibble = 0;
        if (diff < 0)
        {
            nibble = 8;
            diff = -diff;
        }

        int delta = step >> 3;
        if (diff >= step) { nibble |= 4; diff -= step; delta += step; }
        step >>= 1;
        if (diff >= step) { nibble |= 2; diff -= step; delta += step; }
        step >>= 1;
        if (diff >= step) { nibble |= 1; delta += step; }

        predictor += (nibble & 8) != 0 ? -delta : delta;
        predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);

        index = Math.Clamp(index + IndexTable[nibble], 0, 88);
        return nibble;
    }

    private static int DecodeSample(int nibble, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int delta = step >> 3;
        if ((nibble & 4) != 0) delta += step;
        if ((nibble & 2) != 0) delta += step >> 1;
        if ((nibble & 1) != 0) delta += step >> 2;

        predictor += (nibble & 8) != 0 ? -delta : delta;
        predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);

        index = Math.Clamp(index + IndexTable[nibble & 0x0F], 0, 88);
        return predictor;
    }

    /// <summary>
    /// 编码 20 ms 48 kHz 单声道麦克风 PCM（960 shorts）为单个 <see cref="P2pPacketType.MediaMicAudioChunk"/> 数据报（491 字节）。
    /// 包头携带首采样预测值与步长索引，任意丢包下一帧 20ms 自动恢复。
    /// </summary>
    public static byte[] EncodeMonoMicFrame(
        ReadOnlySpan<short> monoPcm,
        ushort sequence,
        uint timestampMs,
        ref int stepIndex)
    {
        if (monoPcm.Length < FrameSamplesPerChannel)
            throw new ArgumentException($"Expected at least {FrameSamplesPerChannel} mono PCM samples.", nameof(monoPcm));

        var packet = new byte[MicEncodedPacketBytes];
        packet[0] = (byte)P2pPacketType.MediaMicAudioChunk;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1, 2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(3, 4), timestampMs);
        packet[7] = FlagsMono48k;

        int pred = monoPcm[0];
        stepIndex = Math.Clamp(stepIndex, 0, 88);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(8, 2), (short)pred);
        packet[10] = (byte)stepIndex;

        int outIdx = MicHeaderBytes;
        int i = 1;
        while (i < FrameSamplesPerChannel)
        {
            int nib0 = EncodeSample(monoPcm[i++], ref pred, ref stepIndex);
            int nib1 = i < FrameSamplesPerChannel ? EncodeSample(monoPcm[i++], ref pred, ref stepIndex) : 0;
            packet[outIdx++] = (byte)((nib0 & 0x0F) | ((nib1 & 0x0F) << 4));
        }
        return packet;
    }

    /// <summary>解码 <see cref="P2pPacketType.MediaMicAudioChunk"/> 数据报为 48 kHz 单声道 PCM（960 shorts）。</summary>
    public static bool TryDecodeMonoMicFrame(
        ReadOnlySpan<byte> packet,
        Span<short> outMonoPcm,
        out ushort sequence,
        out uint timestampMs)
    {
        sequence = 0;
        timestampMs = 0;
        if (packet.Length < MicEncodedPacketBytes || packet[0] != (byte)P2pPacketType.MediaMicAudioChunk)
            return false;
        if (outMonoPcm.Length < FrameSamplesPerChannel)
            return false;

        sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(1, 2));
        timestampMs = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(3, 4));

        int pred = BinaryPrimitives.ReadInt16LittleEndian(packet.Slice(8, 2));
        int idx = Math.Clamp((int)packet[10], 0, 88);
        outMonoPcm[0] = (short)pred;

        int outPos = 1;
        for (int b = MicHeaderBytes; b < MicEncodedPacketBytes && outPos < FrameSamplesPerChannel; b++)
        {
            byte packed = packet[b];
            outMonoPcm[outPos++] = (short)DecodeSample(packed & 0x0F, ref pred, ref idx);
            if (outPos < FrameSamplesPerChannel)
                outMonoPcm[outPos++] = (short)DecodeSample((packed >> 4) & 0x0F, ref pred, ref idx);
        }
        return true;
    }
}
