using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.P2p;

/// <summary>
/// 基于已打通加密 P2P UDP 链路的通用 <see cref="ISessionRoute"/> 实现：
/// 在控制端本机监听派生的回环地址 <c>127.x.y.z</c>，将上层 RDP / SSH / VNC / SFTP TCP 流量
/// 透明复用至 <see cref="P2pReliableMux"/>，无需虚拟网卡驱动或管理员权限。
/// </summary>
public sealed class P2pSessionRoute : ISessionRoute
{
    private readonly P2pReliableMux _mux;
    private readonly string _serviceName;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptLoops = [];
    private readonly object _gate = new();
    private bool _disposed;

    public P2pSessionRoute(P2pReliableMux mux, string serviceName, string description, ILogger? logger = null)
    {
        _mux = mux;
        _serviceName = serviceName;
        Description = description;
        _logger = logger;
    }

    public string Description { get; }
    public string JumpName => Description;
    public P2pReliableMux Mux => _mux;

    public Task<RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var loopback = LoopbackAddressFor(targetHost, targetPort);
        TcpListener? listener = null;
        string boundHost = loopback;

        foreach (var addr in new[] { loopback, "127.0.0.1" })
        {
            try
            {
                var l = new TcpListener(IPAddress.Parse(addr), 0);
                l.Start();
                listener = l;
                boundHost = addr;
                break;
            }
            catch (SocketException) when (addr != "127.0.0.1")
            {
                // 某些系统配置不支持 127.x.y.z 时回退 127.0.0.1。
            }
        }

        if (listener is null)
            throw new InvalidOperationException("无法在本地回环接口启动 P2P 转发监听。");

        var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        lock (_gate)
        {
            _listeners.Add(listener);
            _acceptLoops.Add(Task.Run(() => AcceptLoopAsync(listener)));
        }

        _logger?.LogInformation("P2P 路由已监听 {LocalHost}:{LocalPort} -> 远端服务 {Service}", boundHost, boundPort, _serviceName);
        return Task.FromResult(new RouteEndpoint(boundHost, boundPort));
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            tcp.NoDelay = true;
            _ = Task.Run(() => BridgeTcpToMuxAsync(tcp));
        }
    }

    private async Task BridgeTcpToMuxAsync(TcpClient tcp)
    {
        using (tcp)
        {
            P2pReliableMux.P2pMuxStream? muxStream = null;
            try
            {
                muxStream = await _mux.OpenStreamAsync(_serviceName, _cts.Token).ConfigureAwait(false);
                using var tcpStream = tcp.GetStream();

                var up = PumpAsync(tcpStream, muxStream, closeDestOnEof: true, _cts.Token);
                var down = PumpAsync(muxStream, tcpStream, closeDestOnEof: false, _cts.Token);
                await Task.WhenAll(up, down).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // 正常关闭或断线。
            }
            finally
            {
                muxStream?.Dispose();
            }
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, bool closeDestOnEof, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (closeDestOnEof && destination is P2pReliableMux.P2pMuxStream muxStream)
            {
                await muxStream.CloseGracefullyAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    internal static string LoopbackAddressFor(string targetHost, int targetPort)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"p2p:{targetHost.Trim().ToLowerInvariant()}:{targetPort}"));
        return $"127.{hash[0]}.{hash[1]}.{2 + (hash[2] % 253)}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();

        lock (_gate)
        {
            foreach (var l in _listeners)
            {
                try { l.Stop(); } catch { }
            }
            _listeners.Clear();
        }

        try { await Task.WhenAll(_acceptLoops).ConfigureAwait(false); } catch { }
        await _mux.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
