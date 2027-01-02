using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RemoteFlow.P2p;

/// <summary>
/// P2P 加密 UDP 报文包类型（位于 AES-256-GCM 解密后明文第 0 字节）。
/// </summary>
public enum P2pPacketType : byte
{
    PunchProbe = 0x10,
    PunchAck = 0x11,
    KeepAlive = 0x12,
    SessionClose = 0x13,
    StreamData = 0x40,
    StreamAck = 0x41,
    StreamOpen = 0x42,
    StreamClose = 0x43,
    MediaVideoChunk = 0x50,
    MediaAudioChunk = 0x51,
    InputFastControl = 0x52,
    MediaControl = 0x53,
    MediaMicAudioChunk = 0x54,
}

/// <summary>
/// P2P UDP 数据报端到端加密器（AES-256-GCM + 64 包滑动防重放窗口）。
/// <para>
/// 线缆格式：<c>[4B udpSessionId (BE)][12B nonce (4B dirPrefix + 8B seq)][N B ciphertext][16B gcmTag]</c>，
/// AAD 固定绑定 4B <c>udpSessionId</c>；控制端方向前缀 <c>"P2PC"</c>，被控端方向前缀 <c>"P2PS"</c>。
/// </para>
/// </summary>
public sealed class P2pPacketCipher : IDisposable
{
    public const int HeaderBytes = 16;
    public const int TagBytes = 16;
    public const int OverheadBytes = HeaderBytes + TagBytes;

    public static ReadOnlySpan<byte> ControllerPrefix => "P2PC"u8;
    public static ReadOnlySpan<byte> HostPrefix => "P2PS"u8;
    public static ReadOnlySpan<byte> RelayMagic => "RFR1"u8;

    private readonly uint _sessionId;
    private readonly byte[] _sendPrefix;
    private readonly byte[] _expectedRecvPrefix;
    private readonly AesGcm _aes;
    private readonly object _replayLock = new();

    private const int ReplayWindowBits = 2048;
    private long _sendSeq;
    private ulong _maxRecvSeq;
    private readonly ulong[] _recvWindowWords = new ulong[ReplayWindowBits / 64];
    private bool _hasRecvPacket;
    private bool _disposed;

    public P2pPacketCipher(uint sessionId, ReadOnlySpan<byte> sessionKey, bool isController)
    {
        if (sessionKey.Length != 32)
            throw new ArgumentException("P2P 会话密钥必须为 32 字节（256-bit）。", nameof(sessionKey));

        _sessionId = sessionId;
        _sendPrefix = (isController ? ControllerPrefix : HostPrefix).ToArray();
        _expectedRecvPrefix = (isController ? HostPrefix : ControllerPrefix).ToArray();
        _aes = new AesGcm(sessionKey, TagBytes);
    }

    public uint SessionId => _sessionId;

    /// <summary>加密单条明文载荷并返回完整 UDP 数据报。</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var seq = (ulong)Interlocked.Increment(ref _sendSeq);
        var datagram = new byte[OverheadBytes + plaintext.Length];
        EncryptInto(plaintext, seq, datagram);
        return datagram;
    }

    /// <summary>零分配写入目标缓冲区，返回写入总字节数。</summary>
    public int EncryptInto(ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var seq = (ulong)Interlocked.Increment(ref _sendSeq);
        return EncryptInto(plaintext, seq, destination);
    }

    private int EncryptInto(ReadOnlySpan<byte> plaintext, ulong seq, Span<byte> destination)
    {
        var total = OverheadBytes + plaintext.Length;
        if (destination.Length < total)
            throw new ArgumentException("目标缓冲区长度不足。", nameof(destination));

        var aad = destination[..4];
        BinaryPrimitives.WriteUInt32BigEndian(aad, _sessionId);

        var nonce = destination.Slice(4, 12);
        _sendPrefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4, 8), seq);

        var ciphertext = destination.Slice(HeaderBytes, plaintext.Length);
        var tag = destination.Slice(HeaderBytes + plaintext.Length, TagBytes);

        _aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return total;
    }

    /// <summary>
    /// 校验 SessionId、方向前缀、AES-GCM 认证标签与防重放窗口，零堆分配解密写入目标缓冲区。
    /// </summary>
    public bool TryDecryptInto(ReadOnlySpan<byte> datagram, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (_disposed || datagram.Length < OverheadBytes) return false;

        var plainLen = datagram.Length - OverheadBytes;
        if (destination.Length < plainLen) return false;

        var aad = datagram[..4];
        if (BinaryPrimitives.ReadUInt32BigEndian(aad) != _sessionId) return false;

        var nonce = datagram.Slice(4, 12);
        if (!nonce[..4].SequenceEqual(_expectedRecvPrefix)) return false;

        var seq = BinaryPrimitives.ReadUInt64BigEndian(nonce.Slice(4, 8));
        if (seq == 0) return false;

        // 先做快速防重放预检（不推进状态），通过 GCM 认证后再提交窗口，避免伪造包污染窗口。
        if (!IsReplayAcceptable(seq)) return false;

        var ciphertext = datagram.Slice(HeaderBytes, plainLen);
        var tag = datagram.Slice(HeaderBytes + plainLen, TagBytes);

        try
        {
            _aes.Decrypt(nonce, ciphertext, tag, destination[..plainLen], aad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        if (!CommitReplayWindow(seq)) return false;

        bytesWritten = plainLen;
        return true;
    }

    /// <summary>
    /// 校验 SessionId、方向前缀、AES-GCM 认证标签与防重放窗口，成功时输出明文。
    /// </summary>
    public bool TryDecrypt(ReadOnlySpan<byte> datagram, out byte[] plaintext)
    {
        plaintext = [];
        if (_disposed || datagram.Length < OverheadBytes) return false;

        var plainLen = datagram.Length - OverheadBytes;
        var buffer = new byte[plainLen];
        if (!TryDecryptInto(datagram, buffer, out _)) return false;
        plaintext = buffer;
        return true;
    }

    private bool IsReplayAcceptable(ulong seq)
    {
        lock (_replayLock)
        {
            if (!_hasRecvPacket) return true;
            if (seq > _maxRecvSeq) return true;
            var diff = _maxRecvSeq - seq;
            if (diff >= ReplayWindowBits) return false;
            var wordIdx = (int)(diff >> 6);
            var bitIdx = (int)(diff & 63);
            return (_recvWindowWords[wordIdx] & (1UL << bitIdx)) == 0;
        }
    }

    private bool CommitReplayWindow(ulong seq)
    {
        lock (_replayLock)
        {
            if (!_hasRecvPacket)
            {
                _hasRecvPacket = true;
                _maxRecvSeq = seq;
                Array.Clear(_recvWindowWords);
                _recvWindowWords[0] = 1UL;
                return true;
            }
            if (seq > _maxRecvSeq)
            {
                var shift = seq - _maxRecvSeq;
                if (shift >= ReplayWindowBits)
                {
                    Array.Clear(_recvWindowWords);
                }
                else
                {
                    var wordShift = (int)(shift >> 6);
                    var bitShift = (int)(shift & 63);
                    for (int i = _recvWindowWords.Length - 1; i >= 0; i--)
                    {
                        var src = i - wordShift;
                        if (src < 0)
                        {
                            _recvWindowWords[i] = 0;
                        }
                        else if (bitShift == 0)
                        {
                            _recvWindowWords[i] = _recvWindowWords[src];
                        }
                        else
                        {
                            ulong high = _recvWindowWords[src] << bitShift;
                            ulong low = src > 0 ? (_recvWindowWords[src - 1] >> (64 - bitShift)) : 0;
                            _recvWindowWords[i] = high | low;
                        }
                    }
                }
                _recvWindowWords[0] |= 1UL;
                _maxRecvSeq = seq;
                return true;
            }
            var diff = _maxRecvSeq - seq;
            if (diff >= ReplayWindowBits) return false;
            var w = (int)(diff >> 6);
            var b = (int)(diff & 63);
            var mask = 1UL << b;
            if ((_recvWindowWords[w] & mask) != 0) return false;
            _recvWindowWords[w] |= mask;
            return true;
        }
    }

    /// <summary>预计算会话恒定的 24 字节自有中继盲转发头，避免逐包重复计算 HMAC-SHA256。</summary>
    public static byte[] BuildRelayHeader(uint sessionId, ReadOnlySpan<byte> relayTokenBytes)
    {
        var header = new byte[24];
        RelayMagic.CopyTo(header.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), sessionId);

        Span<byte> fullMac = stackalloc byte[32];
        HMACSHA256.HashData(relayTokenBytes, header.AsSpan(0, 8), fullMac);
        fullMac[..16].CopyTo(header.AsSpan(8, 16));
        return header;
    }

    /// <summary>使用预计算的 24 字节中继头快速封包。</summary>
    public static byte[] WrapRelayPacketWithHeader(ReadOnlySpan<byte> relayHeader24, ReadOnlySpan<byte> encryptedPayload)
    {
        var result = new byte[24 + encryptedPayload.Length];
        relayHeader24[..24].CopyTo(result.AsSpan(0, 24));
        encryptedPayload.CopyTo(result.AsSpan(24));
        return result;
    }

    /// <summary>为用户自有中继（BYO Relay）加封装盲转发外层头（中继仅验 HMAC，不接触明文）。</summary>
    public static byte[] WrapRelayPacket(uint sessionId, ReadOnlySpan<byte> relayTokenBytes, ReadOnlySpan<byte> encryptedPayload)
    {
        // 格式：[4B "RFR1"][4B sessionId][16B HMAC-SHA256 截断标签][EncryptedPayload]
        var header = BuildRelayHeader(sessionId, relayTokenBytes);
        return WrapRelayPacketWithHeader(header, encryptedPayload);
    }

    /// <summary>解封装用户自有中继报文，返回内层加密载荷切片。</summary>
    public static bool TryUnwrapRelayPacket(
        ReadOnlySpan<byte> packet,
        uint expectedSessionId,
        out ReadOnlySpan<byte> encryptedPayload)
    {
        encryptedPayload = default;
        if (packet.Length < 24 + OverheadBytes) return false;
        if (!packet[..4].SequenceEqual(RelayMagic)) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)) != expectedSessionId) return false;
        encryptedPayload = packet[24..];
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _aes.Dispose();
    }
}
