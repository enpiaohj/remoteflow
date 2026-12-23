using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.P2p;

/// <summary>
/// 被控端本地白名单服务桥接器：
/// 将远端经 P2P 加密复用流请求的服务名严格映射到本机 <c>127.0.0.1:&lt;port&gt;</c>（绝不允许访问非本机 IP，防 SSRF），
/// 并内置 5 秒本地连接超时与双向干净关闭防止半开套接字泄漏。
/// </summary>
public sealed class P2pHostBridge(
    IReadOnlySet<string> allowedServices,
    IReadOnlyDictionary<string, int>? portOverrides = null,
    ILogger? logger = null)
{
    private static readonly TimeSpan LocalConnectTimeout = TimeSpan.FromSeconds(5);

    public async Task HandleIncomingStreamAsync(uint streamId, string serviceName, P2pReliableMux.P2pMuxStream muxStream)
    {
        var normalized = (serviceName ?? string.Empty).Trim().ToLowerInvariant();
        if (!allowedServices.Contains(normalized)
            || P2pServiceWhitelist.ResolveLocalPort(normalized, portOverrides) is not { } localPort)
        {
            logger?.LogWarning("拒绝未授权的 P2P 服务请求：流 {StreamId} 请求服务 {Service}", streamId, serviceName);
            await muxStream.CloseGracefullyAsync().ConfigureAwait(false);
            muxStream.Dispose();
            return;
        }

        using var tcp = new TcpClient { NoDelay = true };
        using var bridgeCts = new CancellationTokenSource();
        try
        {
            using var connectCts = new CancellationTokenSource(LocalConnectTimeout);
            await tcp.ConnectAsync(IPAddress.Loopback, localPort, connectCts.Token).ConfigureAwait(false);
            using var net = tcp.GetStream();

            var up = PumpAsync(muxStream, net, onEof: () =>
            {
                try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
            }, bridgeCts.Token);

            var down = PumpAsync(net, muxStream, onEof: () =>
            {
                _ = muxStream.CloseGracefullyAsync();
            }, bridgeCts.Token);

            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            logger?.LogDebug(ex, "P2P 被控端本地桥接结束（服务 {Service}，端口 {Port}）", normalized, localPort);
        }
        finally
        {
            try { bridgeCts.Cancel(); } catch { }
            await muxStream.CloseGracefullyAsync().ConfigureAwait(false);
            muxStream.Dispose();
        }
    }

    private static async Task PumpAsync(Stream src, Stream dst, Action onEof, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            onEof();
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
