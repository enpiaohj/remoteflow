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

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite,
    });

    private Task? _acceptLoop;
    private volatile bool _clientConnected;
    private volatile bool _dropUntilKey;
    private Action? _onClientConnected;
    private Func<string, Task>? _onControlText;
    private Action? _onFrameDropped;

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

    public void EnqueueVideoFrame(bool isKeyFrame, long timestampUs, ReadOnlySpan<byte> annexB, bool isHevc = false)
    {
        if (!_clientConnected || annexB.Length == 0) return;

        if (isKeyFrame)
        {
            _dropUntilKey = false;
        }
        else if (_dropUntilKey)
        {
            return;
        }

        var buf = new byte[9 + annexB.Length];
        buf[0] = (byte)((isKeyFrame ? 1 : 0) | (isHevc ? 2 : 0));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(1, 8), timestampUs);
        annexB.CopyTo(buf.AsSpan(9));
        if (!_outbound.Writer.TryWrite(buf))
        {
            // 队列满时绝不丢弃单个 P 帧后继续送后续孤立 P 帧，直接请求新关键帧以保护硬件解码器。
            if (!isKeyFrame) _dropUntilKey = true;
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
                await HandleClientAsync(client, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* 单次前端重连异常忽略 */ }
            finally
            {
                _clientConnected = false;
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
                _clientConnected = true;
                _onClientConnected?.Invoke();

                // 边发送视频帧边直接消费来自 Web Worker 的低延迟控制帧（绕过 WPF UI 线程）。
                using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var readTask = ReadIncomingControlAsync(ws, link.Token);
                try
                {
                    await foreach (var frame in _outbound.Reader.ReadAllAsync(link.Token).ConfigureAwait(false))
                    {
                        if (ws.State != WebSocketState.Open) break;
                        await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, link.Token).ConfigureAwait(false);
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
            var res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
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
        _clientConnected = false;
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
