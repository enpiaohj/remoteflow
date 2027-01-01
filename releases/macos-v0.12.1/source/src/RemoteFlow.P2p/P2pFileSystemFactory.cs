using Microsoft.Extensions.Logging;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.P2p;

/// <summary>
/// P2P 独立加密文件传输工厂（通道 <see cref="FileTransferChannel.P2pFile"/>）：
/// 经 <see cref="IP2pRouteFactory"/> 直接与对端建立 <c>p2p-file</c> 端到端加密隧道，
/// 免配置 SSH/SMB、免开远程桌面画面，支持 Windows ↔ macOS 跨网直连与断点续传。
/// </summary>
public sealed class P2pFileSystemFactory(
    IP2pRouteFactory? routeFactory,
    ILoggerFactory loggerFactory) : IRemoteFileSystemFactory
{
    private readonly ILogger<P2pFileSystemFactory> _logger = loggerFactory.CreateLogger<P2pFileSystemFactory>();

    public FileTransferChannel Channel => FileTransferChannel.P2pFile;

    public bool IsAvailable(out string? unavailableReason)
    {
        if (routeFactory is null)
        {
            unavailableReason = "当前环境未启用 P2P 点对点服务。";
            return false;
        }
        unavailableReason = null;
        return true;
    }

    public async Task<IRemoteFileSystem> OpenAsync(FileSystemOpenRequest request, CancellationToken cancellationToken)
    {
        if (routeFactory is null)
            throw new ConnectionException(ConnectionErrorCode.ComponentUnavailable, "当前环境未启用 P2P 点对点服务。");

        if (request.Profile.Network.P2pTargetDeviceId is not { } targetDeviceId || targetDeviceId == Guid.Empty)
            throw new ConnectionException(ConnectionErrorCode.ComponentUnavailable, "此连接未绑定 P2P 目标设备，无法使用 P2P 独立文件通道。");

        var targetName = string.IsNullOrWhiteSpace(request.Profile.Network.P2pTargetDeviceName)
            ? request.Profile.Name
            : request.Profile.Network.P2pTargetDeviceName;

        ISessionRoute rawRoute;
        try
        {
            rawRoute = await routeFactory.CreateP2pRouteAsync(
                targetDeviceId,
                targetName,
                P2pServiceWhitelist.P2pFile,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectionException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ConnectionException(ConnectionErrorCode.NetworkUnreachable, $"建立 P2P 独立文件通道失败：{ex.Message}", ex);
        }

        P2pSessionRoute? p2pRoute = null;
        try
        {
            if (rawRoute is P2pSessionRoute direct)
            {
                p2pRoute = direct;
            }
            else if (rawRoute is LazyP2pSessionRoute lazy)
            {
                var resolved = await lazy.ResolveAsync(cancellationToken).ConfigureAwait(false);
                p2pRoute = resolved as P2pSessionRoute;
            }

            if (p2pRoute is null)
                throw new ConnectionException(ConnectionErrorCode.NetworkUnreachable, "未能打通对端 P2P 独立文件隧道（请确认对端在线且已升级至支持独立文件传输的版本）。");

            var mux = p2pRoute.Mux;
            _logger.LogInformation("P2P 独立文件通道已打通（目标={Target}，模式={Mode}，RTT={Rtt}ms）",
                targetName, mux.Link.Diagnostics.Mode, mux.Link.Diagnostics.RttMs);

            return await P2pFileSystem.ConnectAsync(
                async ct => await mux.OpenStreamAsync(P2pServiceWhitelist.P2pFile, ct).ConfigureAwait(false),
                ownedRoute: rawRoute,
                logger: _logger,
                ct: cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectionException)
        {
            try { await rawRoute.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }
        catch (FileTransferException fex)
        {
            try { await rawRoute.DisposeAsync().ConfigureAwait(false); } catch { }
            throw new ConnectionException(ConnectionErrorCode.ProtocolNegotiationFailed, fex.Message, fex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { await rawRoute.DisposeAsync().ConfigureAwait(false); } catch { }
            throw new ConnectionException(ConnectionErrorCode.NetworkUnreachable, $"打开 P2P 独立文件通道失败：{ex.Message}", ex);
        }
    }
}
