using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.WinStream;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面（WinStream）本机 TCP 监听器（默认端口 <c>15910</c>）：
/// <list type="bullet">
///   <item>供局域网直连或经一台公网 SSH 跳转主机转发入站（例如 <c>公网 SSH 跳板机 → 内网 10.0.0.x:15910</c>）；</item>
///   <item>所有入站连接均须通过同一云端保险库上下文（<see cref="IP2pVaultContextProvider"/>）完成双向 E2EE 握手，未授权连接秒级拒绝；</item>
///   <item>优先运行在 24/7 <c>RemoteFlowHostService</c> 中，未安装服务时由主界面进程作为回退监听（若端口已被系统服务占用则静默跳过）。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinStreamTcpListener : IAsyncDisposable
{
    private const int MaxConcurrentSessions = 4;

    private readonly IP2pVaultContextProvider _vaultProvider;
    private readonly IWinStreamHostSessionFactory _hostFactory;
    private readonly ILogger _logger;
    private readonly int _port;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private readonly ConcurrentDictionary<Guid, IAsyncDisposable> _activeSessions = new();
    private volatile bool _disposed;

    public WinStreamTcpListener(
        IP2pVaultContextProvider vaultProvider,
        IWinStreamHostSessionFactory hostFactory,
        ILogger logger,
        int port = WinStreamTcpChannel.DefaultTcpPort)
    {
        _vaultProvider = vaultProvider;
        _hostFactory = hostFactory;
        _logger = logger;
        _port = port;
    }

    public bool IsListening => _listener is not null && _cts is { IsCancellationRequested: false };
    public int ActiveSessionCount => _activeSessions.Count;

    /// <summary>启动监听（幂等；若端口已被系统服务占用则静默返回 false）。</summary>
    public bool TryStart()
    {
        if (_disposed || IsListening) return IsListening;

        var listener = new TcpListener(IPAddress.Any, _port);
        try
        {
            listener.Start(backlog: 8);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            _logger.LogDebug("WinStream TCP 端口 {Port} 已被其他 RemoteFlow 实例/系统服务监听，跳过重复绑定", _port);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动 WinStream TCP 监听（端口 {Port}）失败", _port);
            return false;
        }

        _listener = listener;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);
        _logger.LogInformation("WinStream TCP 隧道监听已就绪（0.0.0.0:{Port}，支持 SSH 跳转高速画面与局域网直连）", _port);
        return true;
    }

    /// <summary>停止监听并断开所有活跃 TCP 高速画面会话。</summary>
    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener is not null)
        {
            try { listener.Stop(); } catch { }
        }

        var loop = Interlocked.Exchange(ref _acceptLoop, null);
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }

        foreach (var (id, sess) in _activeSessions.ToArray())
        {
            if (_activeSessions.TryRemove(id, out _))
            {
                try { await sess.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WinStream TCP 接收连接异常");
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var remoteEp = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        if (_activeSessions.Count >= MaxConcurrentSessions)
        {
            _logger.LogWarning("WinStream TCP 拒绝来自 {Remote} 的连接：已达并发上限 {Max}", remoteEp, MaxConcurrentSessions);
            client.Dispose();
            return;
        }

        if (!_vaultProvider.TryGetVaultContext(out var vault))
        {
            _logger.LogDebug("WinStream TCP 拒绝来自 {Remote} 的连接：本机保险库未解锁", remoteEp);
            client.Dispose();
            return;
        }

        client.NoDelay = true;
        WinStreamTcpChannel? channel = null;
        IAsyncDisposable? hostSession = null;
        var sessionId = Guid.NewGuid();
        try
        {
            var stream = client.GetStream();
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(TimeSpan.FromSeconds(8));
            channel = await WinStreamTcpChannel.AuthenticateAsServerAsync(stream, vault, authCts.Token, client)
                .ConfigureAwait(false);

            _logger.LogInformation("WinStream TCP 隧道客户端已通过 E2EE 鉴权（来源={Remote}，会话={SessionId}）", remoteEp, sessionId);

            hostSession = _hostFactory.AttachHostSession(
                sessionId,
                sendRawDatagramAsync: (data, token) => channel.SendRawDatagramAsync(data, token),
                subscribeRawDatagrams: handler => channel.RawDatagramReceived += handler,
                onHostNotice: null,
                subscribeControlStreams: attach => attach(channel.ControlStream));

            _activeSessions[sessionId] = hostSession;
            channel.Start();
            await channel.WaitForClosedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinStream TCP 隧道会话结束或鉴权失败（来源={Remote}）", remoteEp);
        }
        finally
        {
            _activeSessions.TryRemove(sessionId, out _);
            if (hostSession is not null)
            {
                try { await hostSession.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (channel is not null)
            {
                try { await channel.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            else
            {
                try { client.Dispose(); } catch { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
