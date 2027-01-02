using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// 仅绑定本机回环（127.0.0.1:0）的一次性二进制 WebSocket 桥：
/// 把 <see cref="MacStreamSession"/> 经 TLS + 钉扎证书解密后的 H.264 Annex-B 帧零 Base64 转发给 WebView2 Web Worker，
/// 避免 WebView2 直接接触自签证书或认证令牌。
/// </summary>
internal sealed class MacStreamLoopbackBridge : IAsyncDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly record struct PooledFrame(byte[] Buffer, int Length);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource _cts = new();
    // 注意：必须用 Wait 模式配合 TryWrite——DropWrite 模式下队满时 TryWrite 仍返回 true，下方丢帧检测会失效。
    // 8 槽配合前端最新帧优先（Zero-Queue Latest-Frame-Wins），既能吸收 WebView2 短暂 GC/排版抖动防 IDR 风暴，又不积压延迟。
    private readonly Channel<PooledFrame> _outbound = Channel.CreateBounded<PooledFrame>(new BoundedChannelOptions(8)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private Task? _acceptLoop;
    private readonly object _stateLock = new();
    private bool _clientConnected;
    private bool _dropUntilKey = true;
    private Action? _onClientConnected;
    private Func<string, Task>? _onControlText;
    private Action? _onFrameDropped;
    private byte[]? _cachedKeyFrame;

    private void DrainOutboundLocked()
    {
        while (_outbound.Reader.TryRead(out var stale))
            ArrayPool<byte>.Shared.Return(stale.Buffer);
    }

    public int Port { get; private set; }
    public string WebSocketUrl => $"ws://127.0.0.1:{Port}/{_nonce}";

    public void Start(
        Action? onClientConnected = null,
        Func<string, Task>? onControlText = null,
        Action? onFrameDropped = null)
    {
        _onClientConnected = onClientConnected;
        _onControlText = onControlText;
        _onFrameDropped = onFrameDropped;
        _listener.Start(backlog: 2);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    /// <summary>切换传输链路（如 TLS TCP → 内网 UDP）前强制进入等关键帧态并清空在途旧 P 帧，杜绝跨链路参考帧错位花屏。</summary>
    public void ResetForKeyframe()
    {
        lock (_stateLock)
        {
            _dropUntilKey = true;
            DrainOutboundLocked();
        }
    }

    public void EnqueueVideoFrame(bool isKeyFrame, long timestampUs, ReadOnlySpan<byte> annexB, bool isHevc = false)
    {
        if (annexB.Length == 0) return;

        var totalLen = 9 + annexB.Length;
        var flags = (byte)((isKeyFrame ? 1 : 0) | (isHevc ? 2 : 0));
        var dropped = false;

        lock (_stateLock)
        {
            if (isKeyFrame)
            {
                // 缓存最近关键帧（独立拥有的数组，不与池化缓冲混用）：连接建立时立即重放，实现秒开首帧。
                var cached = new byte[totalLen];
                cached[0] = flags;
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(cached.AsSpan(1, 8), timestampUs);
                annexB.CopyTo(cached.AsSpan(9));
                _cachedKeyFrame = cached;
            }

            if (!_clientConnected)
            {
                // 客户端尚未接通时绝不把孤立 P 帧留到连接之后：始终保持 _dropUntilKey=true，直到连接后收到新 IDR。
                _dropUntilKey = true;
                return;
            }

            if (!isKeyFrame && _dropUntilKey)
                return;

            var rented = ArrayPool<byte>.Shared.Rent(totalLen);
            rented[0] = flags;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(1, 8), timestampUs);
            annexB.CopyTo(rented.AsSpan(9));
            var pooled = new PooledFrame(rented, totalLen);

            if (isKeyFrame)
            {
                // 新关键帧到达时先排空所有陈旧待发帧，避免发送即将作废的旧 P 帧并确保新 IDR 必能入队。
                DrainOutboundLocked();
                if (!_outbound.Writer.TryWrite(pooled))
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    _dropUntilKey = true;
                    dropped = true;
                }
                else
                {
                    _dropUntilKey = false;
                }
            }
            else
            {
                if (!_outbound.Writer.TryWrite(pooled))
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    // 队列满：进入等关键帧状态并请求新关键帧，绝不让解码器收到依赖缺失参考帧的后续 P 帧。
                    _dropUntilKey = true;
                    dropped = true;
                }
            }
        }

        if (dropped)
        {
            _onFrameDropped?.Invoke();
        }
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                client.SendBufferSize = 1024 * 1024;
                client.ReceiveBufferSize = 256 * 1024;
                await HandleClientAsync(client, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* 单次前端重连异常忽略 */ }
            finally
            {
                lock (_stateLock)
                {
                    _clientConnected = false;
                    _dropUntilKey = true;
                    DrainOutboundLocked();
                }
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var stream = client.GetStream();
        var headerBuf = new byte[4096];
        int total = 0;
        while (total < headerBuf.Length)
        {
            int n = await stream.ReadAsync(headerBuf.AsMemory(total), ct).ConfigureAwait(false);
            if (n <= 0) return;
            total += n;
            var text = Encoding.ASCII.GetString(headerBuf, 0, total);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0 || !lines[0].Contains($"/{_nonce} ", StringComparison.Ordinal))
                {
                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                    return;
                }

                string? wsKey = null;
                foreach (var line in lines)
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    {
                        wsKey = line["Sec-WebSocket-Key:".Length..].Trim();
                        break;
                    }
                }
                if (string.IsNullOrEmpty(wsKey)) return;

                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WebSocketGuid)));
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                await stream.WriteAsync(response, ct).ConfigureAwait(false);

                using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
                byte[]? cachedKey;
                lock (_stateLock)
                {
                    // 先清空历史残留并锁定 _dropUntilKey=true，杜绝“先发缓存关键帧、后混入缺失中间帧的孤立 P 帧”引发首连花屏！
                    DrainOutboundLocked();
                    _dropUntilKey = true;
                    cachedKey = _cachedKeyFrame;
                }
                if (cachedKey is not null)
                {
                    await ws.SendAsync(cachedKey.AsMemory(), WebSocketMessageType.Binary, WebSocketMessageFlags.EndOfMessage, ct).ConfigureAwait(false);
                }
                lock (_stateLock)
                {
                    _clientConnected = true;
                }
                _onClientConnected?.Invoke();

                // 边发送视频帧边直接消费来自 Web Worker 的低延迟控制帧（绕过 WPF UI 线程）。
                using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var readTask = ReadIncomingControlAsync(ws, link.Token);
                try
                {
                    await foreach (var frame in _outbound.Reader.ReadAllAsync(link.Token).ConfigureAwait(false))
                    {
                        try
                        {
                            if (ws.State != WebSocketState.Open) break;
                            await ws.SendAsync(frame.Buffer.AsMemory(0, frame.Length), WebSocketMessageType.Binary, WebSocketMessageFlags.EndOfMessage, link.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(frame.Buffer);
                        }
                    }
                }
                finally
                {
                    link.Cancel();
                    try { await readTask.ConfigureAwait(false); } catch { }
                }
                return;
            }
        }
    }

    private async Task ReadIncomingControlAsync(WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var res = await ws.ReceiveAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close) break;
            if (res.MessageType != WebSocketMessageType.Text) continue;

            if (res.EndOfMessage && ms.Length == 0)
            {
                var json = Encoding.UTF8.GetString(buf, 0, res.Count);
                if (_onControlText is not null && !string.IsNullOrEmpty(json))
                    await _onControlText(json).ConfigureAwait(false);
            }
            else
            {
                ms.Write(buf, 0, res.Count);
                if (res.EndOfMessage)
                {
                    var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    ms.SetLength(0);
                    if (_onControlText is not null && !string.IsNullOrEmpty(json))
                        await _onControlText(json).ConfigureAwait(false);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            _clientConnected = false;
            _dropUntilKey = true;
            DrainOutboundLocked();
        }
        _outbound.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
