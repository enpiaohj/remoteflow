using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading.Channels;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>
/// Windows 高速画面（WinStream）经 TCP / SSH 跳转隧道的端到端加密传输通道：
/// <list type="bullet">
///   <item>双方使用同一云端保险库上下文（<see cref="P2pVaultContext"/>）执行双向挑战认证，协商一次性 256-bit 会话密钥，全程不暴露 VMK、不依赖 Windows 账密；</item>
///   <item>握手后全部报文经 <see cref="P2pPacketCipher"/>（AES-256-GCM + 防重放序列号）加密分帧传输，在同一 TCP 流内复用原始视频/输入数据报与有序控制流；</item>
///   <item>对外暴露与 <see cref="P2pReliableMux"/> 相同的事件/流语义，被控端 <c>WinStreamHostSessionFactory</c> 与主控端 <c>WinStreamSession</c> 100% 复用既有抓屏、硬编、无损补丁与游戏鼠标管线。</item>
/// </list>
/// </summary>
public sealed class WinStreamTcpChannel : IAsyncDisposable
{
    /// <summary>Windows 高速画面本机 TCP 监听端口（供局域网直连或 SSH 跳转端口转发）。</summary>
    public const int DefaultTcpPort = 15910;

    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private const byte KindRawDatagram = 0x01;
    private const byte KindControlStream = 0x02;
    private const byte KindAuthConfirm = 0x03;

    private static ReadOnlySpan<byte> HandshakeMagic => "RFWT"u8;
    private static ReadOnlySpan<byte> ConfirmMagic => "RFWT_OK"u8;

    private readonly Stream _transport;
    private readonly IDisposable? _ownerResource;
    private readonly P2pPacketCipher _cipher;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[]> _controlIncoming = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
    private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task? _readLoop;
    private int _started;
    private volatile bool _disposed;

    private WinStreamTcpChannel(Stream transport, P2pPacketCipher cipher, IDisposable? ownerResource)
    {
        _transport = transport;
        _cipher = cipher;
        _ownerResource = ownerResource;
        ControlStream = new FramedControlStream(this, _controlIncoming.Reader);
    }

    /// <summary>双向可靠控制流（逐行 UTF-8 JSON，与 P2P 控制流语义完全一致）。</summary>
    public Stream ControlStream { get; }

    /// <summary>收到原始媒体/输入数据报（packetType = payload[0]）。</summary>
    public event Action<byte, ReadOnlyMemory<byte>>? RawDatagramReceived;

    /// <summary>启动后台收包循环（应在订阅 <see cref="RawDatagramReceived"/> 并接管 <see cref="ControlStream"/> 后调用）。</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0 && !_disposed)
        {
            _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
        }
    }

    /// <summary>等待通道关闭（对端断开或本地释放）。</summary>
    public Task WaitForClosedAsync(CancellationToken ct = default)
        => _closedTcs.Task.WaitAsync(ct);

    /// <summary>主控端发起 E2EE 握手并建立加密 WinStream TCP 通道。</summary>
    public static async Task<WinStreamTcpChannel> AuthenticateAsClientAsync(
        Stream transport,
        P2pVaultContext vault,
        CancellationToken ct = default,
        IDisposable? ownerResource = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(vault);

        // 1. 读取服务端挑战：[4B "RFWT"][16B serverNonce]
        var challenge = new byte[20];
        await ReadExactAsync(transport, challenge, ct).ConfigureAwait(false);
        if (!challenge.AsSpan(0, 4).SequenceEqual(HandshakeMagic))
            throw new InvalidOperationException("远端端口不是 RemoteFlow Windows 高速画面服务。");

        var serverNonce = challenge[4..20];
        var sessionKey = RandomNumberGenerator.GetBytes(32);
        uint udpSessionId = 0;
        while (udpSessionId == 0)
            udpSessionId = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));

        try
        {
            // 2. 用共享云端保险库密钥加密 [16B serverNonce][32B sessionKey][4B udpSessionId]
            var authPlain = new byte[52];
            serverNonce.CopyTo(authPlain.AsSpan(0, 16));
            sessionKey.CopyTo(authPlain.AsSpan(16, 32));
            BinaryPrimitives.WriteUInt32BigEndian(authPlain.AsSpan(48, 4), udpSessionId);

            EncryptedPayload encrypted;
            try
            {
                var ctx = new PayloadContext(
                    vault.UserId,
                    vault.AppId,
                    "winstream-tcp",
                    Convert.ToHexString(serverNonce),
                    SchemaVersion: 1,
                    KeyVersion: vault.KeyVersion);
                encrypted = vault.Session.Encrypt(ctx, authPlain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(authPlain);
            }

            // 发送：[4B keyVersion][4B schemaVersion][2B nonceLen][nonce][2B cipherLen][cipher]
            var msg = new byte[12 + encrypted.Nonce.Length + encrypted.Ciphertext.Length];
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(0, 4), encrypted.KeyVersion);
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4, 4), encrypted.SchemaVersion);
            BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), (ushort)encrypted.Nonce.Length);
            encrypted.Nonce.CopyTo(msg.AsSpan(10));
            var cOff = 10 + encrypted.Nonce.Length;
            BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(cOff, 2), (ushort)encrypted.Ciphertext.Length);
            encrypted.Ciphertext.CopyTo(msg.AsSpan(cOff + 2));

            await transport.WriteAsync(msg, ct).ConfigureAwait(false);
            await transport.FlushAsync(ct).ConfigureAwait(false);

            var cipher = new P2pPacketCipher(udpSessionId, sessionKey, isController: true);
            try
            {
                // 3. 验证服务端用同一会话密钥加密返回的确认帧
                var confirm = await ReadEncryptedFrameAsync(transport, cipher, ct).ConfigureAwait(false);
                if (confirm is null
                    || confirm.Length != 1 + ConfirmMagic.Length + serverNonce.Length
                    || confirm[0] != KindAuthConfirm
                    || !confirm.AsSpan(1, ConfirmMagic.Length).SequenceEqual(ConfirmMagic)
                    || !confirm.AsSpan(1 + ConfirmMagic.Length).SequenceEqual(serverNonce))
                {
                    throw new CryptographicException("远端 Windows 高速画面身份校验失败（两端可能未登录同一云账号或保险库未解锁）。");
                }

                return new WinStreamTcpChannel(transport, cipher, ownerResource);
            }
            catch
            {
                cipher.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sessionKey);
        }
    }

    /// <summary>被控端接受入站 TCP 连接并执行双向 E2EE 鉴权。</summary>
    public static async Task<WinStreamTcpChannel> AuthenticateAsServerAsync(
        Stream transport,
        P2pVaultContext vault,
        CancellationToken ct = default,
        IDisposable? ownerResource = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(vault);

        // 1. 下发随机 16 字节挑战
        var serverNonce = RandomNumberGenerator.GetBytes(16);
        var challenge = new byte[20];
        HandshakeMagic.CopyTo(challenge.AsSpan(0, 4));
        serverNonce.CopyTo(challenge.AsSpan(4, 16));
        await transport.WriteAsync(challenge, ct).ConfigureAwait(false);
        await transport.FlushAsync(ct).ConfigureAwait(false);

        // 2. 读取主控端加密鉴权载荷
        var head = new byte[10];
        await ReadExactAsync(transport, head, ct).ConfigureAwait(false);
        var keyVersion = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(0, 4));
        var schemaVersion = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4, 4));
        var nonceLen = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(8, 2));
        if (nonceLen is 0 or > 64)
            throw new CryptographicException("WinStream TCP 握手 Nonce 长度非法。");

        var nonce = new byte[nonceLen];
        await ReadExactAsync(transport, nonce, ct).ConfigureAwait(false);

        var lenBuf = new byte[2];
        await ReadExactAsync(transport, lenBuf, ct).ConfigureAwait(false);
        var cipherLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
        if (cipherLen is < 32 or > 1024)
            throw new CryptographicException("WinStream TCP 握手密文长度非法。");

        var ciphertext = new byte[cipherLen];
        await ReadExactAsync(transport, ciphertext, ct).ConfigureAwait(false);

        var ctx = new PayloadContext(
            vault.UserId,
            vault.AppId,
            "winstream-tcp",
            Convert.ToHexString(serverNonce),
            SchemaVersion: schemaVersion,
            KeyVersion: keyVersion);
        var authPlain = vault.Session.Decrypt(ctx, new EncryptedPayload(ciphertext, nonce, keyVersion, schemaVersion));
        try
        {
            if (authPlain.Length != 52 || !authPlain.AsSpan(0, 16).SequenceEqual(serverNonce))
                throw new CryptographicException("WinStream TCP 握手挑战不匹配。");

            var sessionKey = authPlain.AsSpan(16, 32);
            var udpSessionId = BinaryPrimitives.ReadUInt32BigEndian(authPlain.AsSpan(48, 4));
            if (udpSessionId == 0)
                throw new CryptographicException("WinStream TCP 会话标识无效。");

            var cipher = new P2pPacketCipher(udpSessionId, sessionKey, isController: false);
            try
            {
                // 3. 回传服务端加密确认帧
                var confirmPlain = new byte[1 + ConfirmMagic.Length + serverNonce.Length];
                confirmPlain[0] = KindAuthConfirm;
                ConfirmMagic.CopyTo(confirmPlain.AsSpan(1));
                serverNonce.CopyTo(confirmPlain.AsSpan(1 + ConfirmMagic.Length));

                var enc = cipher.Encrypt(confirmPlain);
                var frame = new byte[4 + enc.Length];
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), enc.Length);
                enc.CopyTo(frame.AsSpan(4));
                await transport.WriteAsync(frame, ct).ConfigureAwait(false);
                await transport.FlushAsync(ct).ConfigureAwait(false);

                return new WinStreamTcpChannel(transport, cipher, ownerResource);
            }
            catch
            {
                cipher.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(authPlain);
        }
    }

    /// <summary>加密发送原始媒体/输入数据报（如 0x50 视频分片、0x52 鼠标报文）。</summary>
    public ValueTask SendRawDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        => SendFrameAsync(KindRawDatagram, payload, ct);

    private async ValueTask SendFrameAsync(byte kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (_disposed || payload.IsEmpty) return;
        var plainLen = 1 + payload.Length;
        var encLen = P2pPacketCipher.OverheadBytes + plainLen;
        var wireLen = 4 + encLen;
        var plainRented = System.Buffers.ArrayPool<byte>.Shared.Rent(plainLen);
        var wireRented = System.Buffers.ArrayPool<byte>.Shared.Rent(wireLen);
        try
        {
            plainRented[0] = kind;
            payload.Span.CopyTo(plainRented.AsSpan(1, payload.Length));
            var written = _cipher.EncryptInto(plainRented.AsSpan(0, plainLen), wireRented.AsSpan(4, encLen));
            BinaryPrimitives.WriteInt32BigEndian(wireRented.AsSpan(0, 4), written);

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                await _transport.WriteAsync(wireRented.AsMemory(0, 4 + written), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(plainRented);
            System.Buffers.ArrayPool<byte>.Shared.Return(wireRented);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        var encBuf = new byte[4096];
        var plainBuf = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                var gotHeader = await TryReadExactAsync(_transport, lenBuf.AsMemory(0, 4), ct).ConfigureAwait(false);
                if (!gotHeader) break;

                var frameLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                if (frameLen < P2pPacketCipher.OverheadBytes || frameLen > MaxFrameBytes)
                    throw new CryptographicException($"WinStream TCP 报文帧长越界：{frameLen}");

                if (encBuf.Length < frameLen)
                    encBuf = new byte[Math.Max(frameLen, encBuf.Length * 2)];
                await ReadExactAsync(_transport, encBuf.AsMemory(0, frameLen), ct).ConfigureAwait(false);

                var plainCapacity = frameLen - P2pPacketCipher.OverheadBytes;
                if (plainBuf.Length < plainCapacity)
                    plainBuf = new byte[Math.Max(plainCapacity, plainBuf.Length * 2)];
                if (!_cipher.TryDecryptInto(encBuf.AsSpan(0, frameLen), plainBuf, out var plainLen))
                    throw new CryptographicException("WinStream TCP 报文 AES-GCM 解密或防重放校验失败。");

                if (plainLen < 2) continue;

                var kind = plainBuf[0];
                if (kind == KindRawDatagram)
                {
                    try
                    {
                        RawDatagramReceived?.Invoke(plainBuf[1], plainBuf.AsMemory(1, plainLen - 1));
                    }
                    catch { }
                }
                else if (kind == KindControlStream)
                {
                    var chunk = new byte[plainLen - 1];
                    Buffer.BlockCopy(plainBuf, 1, chunk, 0, chunk.Length);
                    await _controlIncoming.Writer.WriteAsync(chunk, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (CryptographicException) { }
        finally
        {
            _controlIncoming.Writer.TryComplete();
            _closedTcs.TrySetResult();
        }
    }

    private static async Task<byte[]?> ReadEncryptedFrameAsync(Stream transport, P2pPacketCipher cipher, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        var gotHeader = await TryReadExactAsync(transport, lenBuf.AsMemory(0, 4), ct).ConfigureAwait(false);
        if (!gotHeader) return null;

        var frameLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (frameLen < P2pPacketCipher.OverheadBytes || frameLen > MaxFrameBytes)
            throw new CryptographicException($"WinStream TCP 报文帧长越界：{frameLen}");

        var enc = new byte[frameLen];
        await ReadExactAsync(transport, enc.AsMemory(0, frameLen), ct).ConfigureAwait(false);
        if (!cipher.TryDecrypt(enc, out var plain))
            throw new CryptographicException("WinStream TCP 报文 AES-GCM 解密或防重放校验失败。");
        return plain;
    }

    private static async Task ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        if (!await TryReadExactAsync(stream, buffer, ct).ConfigureAwait(false))
            throw new EndOfStreamException("WinStream TCP 通道已由对端关闭。");
    }

    private static async Task<bool> TryReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return offset == 0 ? false : throw new EndOfStreamException("WinStream TCP 流在报文中间意外中断。");
            }
            offset += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        _controlIncoming.Writer.TryComplete();
        try { _transport.Dispose(); } catch { }
        try { _ownerResource?.Dispose(); } catch { }

        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch { }
        }
        _closedTcs.TrySetResult();
        _cipher.Dispose();
        _writeLock.Dispose();
        _cts.Dispose();
    }

    /// <summary>在加密 TCP 通道内承载有序控制消息字节流，供 WinStream 双方逐行读写 JSON。</summary>
    private sealed class FramedControlStream(WinStreamTcpChannel owner, ChannelReader<byte[]> reader) : Stream
    {
        private byte[]? _pending;
        private int _pendingOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;

            while (true)
            {
                if (_pending is not null && _pendingOffset < _pending.Length)
                {
                    var take = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
                    _pending.AsSpan(_pendingOffset, take).CopyTo(buffer.Span);
                    _pendingOffset += take;
                    if (_pendingOffset >= _pending.Length)
                    {
                        _pending = null;
                        _pendingOffset = 0;
                    }
                    return take;
                }

                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;

                if (reader.TryRead(out var next) && next.Length > 0)
                {
                    _pending = next;
                    _pendingOffset = 0;
                }
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => owner.SendFrameAsync(KindControlStream, buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
