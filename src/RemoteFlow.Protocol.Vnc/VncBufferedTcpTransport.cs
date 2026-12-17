using System.Net.Sockets;
using MarcusW.VncClient.Protocol;

namespace RemoteFlow.Protocol.Vnc;

internal sealed class VncBufferedTcpTransport(ITransport transport, NetworkStream stream) : ITransport
{
    private readonly DuplexStream _stream = new(stream);

    public Stream Stream => _stream;
    public bool IsEncrypted => transport.IsEncrypted;
    public long ReceivedBytes => _stream.ReceivedBytes;
    public bool IsAppleScreenSharing => _stream.IsAppleScreenSharing;

    public void Dispose()
    {
        // 关闭套接字，唤醒可能还在等待数据的接收线程。
        _stream.Dispose();
        transport.Dispose();
    }

    private sealed class DuplexStream(NetworkStream stream) : Stream
    {
        private static ReadOnlySpan<byte> AppleScreenSharingBanner => "RFB 003.889\n"u8;

        // RFB 会反复读消息类型、矩形头和小块像素。预读已到达的数据，不等待缓冲区填满。
        // 写入直接走套接字，接收大帧期间仍可立即发送按键、鼠标和下一帧请求。
        private readonly byte[] _receiveBuffer = new byte[16 * 1024];
        private int _remaining;
        private int _offset;
        private long _receivedBytes;
        private int _matchingBannerBytes;
        private volatile bool _disposed;

        public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);
        public bool IsAppleScreenSharing => _matchingBannerBytes == AppleScreenSharingBanner.Length;

        public override bool CanRead => stream.CanRead;
        public override bool CanWrite => stream.CanWrite;
        public override bool CanSeek => false;
        public override bool CanTimeout => stream.CanTimeout;
        public override int ReadTimeout { get => stream.ReadTimeout; set => stream.ReadTimeout = value; }
        public override int WriteTimeout { get => stream.WriteTimeout; set => stream.WriteTimeout = value; }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (_remaining == 0)
            {
                if (buffer.Length >= _receiveBuffer.Length)
                {
                    var count = stream.Read(buffer);
                    return RecordReceive(buffer, count);
                }

                _remaining = RecordReceive(_receiveBuffer, stream.Read(_receiveBuffer));
                _offset = 0;
            }

            return ReadBuffered(buffer);
        }

        public override int ReadByte()
        {
            Span<byte> value = stackalloc byte[1];
            return Read(value) == 0 ? -1 : value[0];
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                // SslStream 会用零长度异步读取等待套接字可读。
                return _remaining == 0 ? await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) : 0;
            }

            if (_remaining == 0)
            {
                if (buffer.Length >= _receiveBuffer.Length)
                {
                    var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    return RecordReceive(buffer.Span, count);
                }

                var received = await stream.ReadAsync(_receiveBuffer, cancellationToken).ConfigureAwait(false);
                _remaining = RecordReceive(_receiveBuffer, received);
                _offset = 0;
            }

            return ReadBuffered(buffer.Span);
        }

        private int ReadBuffered(Span<byte> target)
        {
            // 如果已有数据，允许短读。握手等交互不能等对端继续发数据才返回这一批。
            var count = Math.Min(target.Length, _remaining);
            _receiveBuffer.AsSpan(_offset, count).CopyTo(target);
            _offset += count;
            _remaining -= count;
            return count;
        }

        private int RecordReceive(ReadOnlySpan<byte> buffer, int count)
        {
            Interlocked.Add(ref _receivedBytes, count);
            // 握手完成后协议库只保留协商版本。观察已收到的前缀，兼容分段送达的服务端版本行。
            var banner = AppleScreenSharingBanner;
            if (_matchingBannerBytes >= 0 && _matchingBannerBytes < banner.Length)
            {
                var length = Math.Min(count, banner.Length - _matchingBannerBytes);
                _matchingBannerBytes = buffer[..length].SequenceEqual(banner.Slice(_matchingBannerBytes, length))
                    ? _matchingBannerBytes + length
                    : -1;
            }

            return count;
        }

        public override void Write(byte[] buffer, int offset, int count) => stream.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => stream.Write(buffer);
        public override void WriteByte(byte value) => stream.WriteByte(value);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => stream.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => stream.WriteAsync(buffer, cancellationToken);

        public override void Flush() => stream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => stream.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // 也支持安全层在断开时先释放此流。
                _disposed = true;
                stream.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
