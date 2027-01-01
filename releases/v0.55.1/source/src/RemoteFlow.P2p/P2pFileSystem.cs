using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.Models;

namespace RemoteFlow.P2p;

/// <summary>
/// 原生 P2P 端到端加密独立文件系统客户端（实现 <see cref="IResumableRemoteFileSystem"/>）：
/// • 控制操作（list / stat / mkdir / rename / delete / probe_partial）走长连接控制流，毫秒级响应；
/// • 每次上传 / 下载在已打通的 <see cref="P2pReliableMux"/> 上按需开一条独立二进制数据流（免 Base64 膨胀、不阻塞目录浏览与远控画面）；
/// • 支持 <c>offset</c> 断点续传与末尾 4 KB SHA-256 校验。
/// </summary>
public sealed class P2pFileSystem : IResumableRemoteFileSystem
{
    private readonly Func<CancellationToken, Task<Stream>> _openStreamAsync;
    private readonly IAsyncDisposable? _ownedRoute;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _rpcLock = new(1, 1);

    private Stream? _ctlStream;
    private int _nextId;
    private int _disposed;

    private P2pFileSystem(
        Func<CancellationToken, Task<Stream>> openStreamAsync,
        IAsyncDisposable? ownedRoute,
        ILogger? logger)
    {
        _openStreamAsync = openStreamAsync;
        _ownedRoute = ownedRoute;
        _logger = logger;
    }

    public FileTransferChannel Channel => FileTransferChannel.P2pFile;
    public string InitialPath { get; private set; } = "/";

    public static async Task<P2pFileSystem> ConnectAsync(
        Func<CancellationToken, Task<Stream>> openStreamAsync,
        IAsyncDisposable? ownedRoute,
        ILogger? logger,
        CancellationToken ct)
    {
        var fs = new P2pFileSystem(openStreamAsync, ownedRoute, logger);
        try
        {
            fs._ctlStream = await openStreamAsync(ct).ConfigureAwait(false);
            var resp = await fs.SendRpcAsync(new P2pFileRpcRequest { Op = "hello" }, ct).ConfigureAwait(false);
            fs.InitialPath = string.IsNullOrWhiteSpace(resp.InitialPath)
                ? "/"
                : RemotePath.Normalize(resp.InitialPath);
            return fs;
        }
        catch
        {
            await fs.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var resp = await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "list",
            Path = RemotePath.Normalize(path),
        }, cancellationToken).ConfigureAwait(false);
        return resp.Entries is { Count: > 0 }
            ? resp.Entries.Select(e => e.ToModel()).ToList()
            : [];
    }

    public async Task<RemoteFileEntry?> StatAsync(string path, CancellationToken cancellationToken)
    {
        var resp = await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "stat",
            Path = RemotePath.Normalize(path),
        }, cancellationToken).ConfigureAwait(false);
        return resp.Entry?.ToModel();
    }

    public async Task<PartialFileProbe?> ProbePartialAsync(string remotePath, CancellationToken cancellationToken)
    {
        var resp = await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "probe_partial",
            Path = RemotePath.Normalize(remotePath),
        }, cancellationToken).ConfigureAwait(false);
        return resp.Length >= 0 ? new PartialFileProbe(resp.Length, resp.TailSha256) : null;
    }

    public Task DownloadAsync(string remotePath, Stream destination, IProgress<long>? progress, CancellationToken cancellationToken)
        => DownloadFromOffsetAsync(remotePath, 0, destination, progress, cancellationToken);

    public async Task DownloadFromOffsetAsync(
        string remotePath,
        long offset,
        Stream destination,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        Stream? dataStream = null;
        try
        {
            dataStream = await _openStreamAsync(cancellationToken).ConfigureAwait(false);
            var req = new P2pFileRpcRequest
            {
                Id = Interlocked.Increment(ref _nextId),
                Op = "download",
                Path = RemotePath.Normalize(remotePath),
                Offset = Math.Max(0, offset),
            };
            await P2pFileProtocol.WriteJsonAsync(dataStream, req, writeLock: null, cancellationToken).ConfigureAwait(false);

            var ackFrame = await P2pFileProtocol.ReadFrameAsync(dataStream, cancellationToken).ConfigureAwait(false)
                ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "下载数据流连接已断开。");
            if (ackFrame.FrameType != P2pFileProtocol.FrameJson)
                throw new FileTransferException(FileTransferErrorCode.Unknown, "下载响应帧协议异常。");
            var ack = JsonSerializer.Deserialize<P2pFileRpcResponse>(ackFrame.Payload, P2pFileProtocol.JsonOptions)
                ?? throw new FileTransferException(FileTransferErrorCode.Unknown, "无法解析下载响应。");
            if (!ack.Ok)
                throw new FileTransferException(P2pFileProtocol.ParseErrorCode(ack.ErrorCode), ack.Error ?? "远端拒绝下载。");

            long transferred = Math.Max(0, offset);
            if (transferred > 0) progress?.Report(transferred);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = await P2pFileProtocol.ReadFrameAsync(dataStream, cancellationToken).ConfigureAwait(false)
                    ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "下载中途连接中断。");
                if (frame.FrameType == P2pFileProtocol.FrameRawChunk)
                {
                    if (frame.Payload.Length > 0)
                    {
                        await destination.WriteAsync(frame.Payload, cancellationToken).ConfigureAwait(false);
                        transferred += frame.Payload.Length;
                        progress?.Report(transferred);
                    }
                }
                else if (frame.FrameType == P2pFileProtocol.FrameEof)
                {
                    var (ok, err) = P2pFileProtocol.ParseEofPayload(frame.Payload);
                    if (!ok)
                        throw new FileTransferException(FileTransferErrorCode.Unknown, string.IsNullOrWhiteSpace(err) ? "远端读取文件失败。" : err);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (FileTransferException) { throw; }
        catch (IOException ex)
        {
            throw new FileTransferException(FileTransferErrorCode.ConnectionLost, $"P2P 文件下载中断：{ex.Message}", ex);
        }
        finally
        {
            if (dataStream is not null)
            {
                try { dataStream.Dispose(); } catch { }
            }
        }
    }

    public Task UploadAsync(Stream source, string remotePath, IProgress<long>? progress, CancellationToken cancellationToken)
        => UploadFromOffsetAsync(source, remotePath, 0, progress, cancellationToken);

    public async Task UploadFromOffsetAsync(
        Stream source,
        string remotePath,
        long offset,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        Stream? dataStream = null;
        try
        {
            dataStream = await _openStreamAsync(cancellationToken).ConfigureAwait(false);
            var req = new P2pFileRpcRequest
            {
                Id = Interlocked.Increment(ref _nextId),
                Op = "upload",
                Path = RemotePath.Normalize(remotePath),
                Offset = Math.Max(0, offset),
            };
            await P2pFileProtocol.WriteJsonAsync(dataStream, req, writeLock: null, cancellationToken).ConfigureAwait(false);

            var ackFrame = await P2pFileProtocol.ReadFrameAsync(dataStream, cancellationToken).ConfigureAwait(false)
                ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "上传数据流连接已断开。");
            if (ackFrame.FrameType != P2pFileProtocol.FrameJson)
                throw new FileTransferException(FileTransferErrorCode.Unknown, "上传响应帧协议异常。");
            var ack = JsonSerializer.Deserialize<P2pFileRpcResponse>(ackFrame.Payload, P2pFileProtocol.JsonOptions)
                ?? throw new FileTransferException(FileTransferErrorCode.Unknown, "无法解析上传响应。");
            if (!ack.Ok)
                throw new FileTransferException(P2pFileProtocol.ParseErrorCode(ack.ErrorCode), ack.Error ?? "远端拒绝上传。");

            var actualOffset = Math.Max(0, ack.Length);
            if (actualOffset > 0 && source.CanSeek)
                source.Seek(actualOffset, SeekOrigin.Begin);
            else if (actualOffset == 0 && source.CanSeek && source.Position != 0)
                source.Seek(0, SeekOrigin.Begin);

            long sent = actualOffset;
            if (sent > 0) progress?.Report(sent);

            var buf = ArrayPool<byte>.Shared.Rent(P2pFileProtocol.ChunkBytes);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var n = await source.ReadAsync(buf.AsMemory(0, P2pFileProtocol.ChunkBytes), cancellationToken).ConfigureAwait(false);
                    if (n <= 0) break;
                    await P2pFileProtocol.WriteRawChunkAsync(dataStream, buf.AsMemory(0, n), writeLock: null, cancellationToken).ConfigureAwait(false);
                    sent += n;
                    progress?.Report(sent);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            await P2pFileProtocol.WriteEofAsync(dataStream, ok: true, error: null, writeLock: null, cancellationToken).ConfigureAwait(false);

            var doneFrame = await P2pFileProtocol.ReadFrameAsync(dataStream, cancellationToken).ConfigureAwait(false)
                ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "上传完成确认超时或链路中断。");
            if (doneFrame.FrameType == P2pFileProtocol.FrameEof)
            {
                var (ok, err) = P2pFileProtocol.ParseEofPayload(doneFrame.Payload);
                if (!ok)
                    throw new FileTransferException(FileTransferErrorCode.Unknown, string.IsNullOrWhiteSpace(err) ? "远端落盘失败。" : err);
            }
        }
        catch (OperationCanceledException)
        {
            if (dataStream is not null)
            {
                try { await P2pFileProtocol.WriteEofAsync(dataStream, ok: false, "已取消", null, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            throw;
        }
        catch (FileTransferException) { throw; }
        catch (IOException ex)
        {
            throw new FileTransferException(FileTransferErrorCode.ConnectionLost, $"P2P 文件上传中断：{ex.Message}", ex);
        }
        finally
        {
            if (dataStream is not null)
            {
                try { dataStream.Dispose(); } catch { }
            }
        }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "mkdir",
            Path = RemotePath.Normalize(path),
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameAsync(string path, string newPath, bool overwrite, CancellationToken cancellationToken)
    {
        await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "rename",
            Path = RemotePath.Normalize(path),
            NewPath = RemotePath.Normalize(newPath),
            Overwrite = overwrite,
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken)
    {
        await SendRpcAsync(new P2pFileRpcRequest
        {
            Op = "delete",
            Path = RemotePath.Normalize(path),
            IsDir = isDirectory,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<P2pFileRpcResponse> SendRpcAsync(P2pFileRpcRequest req, CancellationToken ct)
    {
        ThrowIfDisposed();
        req.Id = Interlocked.Increment(ref _nextId);
        await _rpcLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stream = _ctlStream
                ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "P2P 文件通道未连接。");
            await P2pFileProtocol.WriteJsonAsync(stream, req, writeLock: null, ct).ConfigureAwait(false);
            var frame = await P2pFileProtocol.ReadFrameAsync(stream, ct).ConfigureAwait(false)
                ?? throw new FileTransferException(FileTransferErrorCode.ConnectionLost, "P2P 文件控制流已断开。");
            if (frame.FrameType != P2pFileProtocol.FrameJson)
                throw new FileTransferException(FileTransferErrorCode.Unknown, "收到非预期的控制帧类型。");
            var resp = JsonSerializer.Deserialize<P2pFileRpcResponse>(frame.Payload, P2pFileProtocol.JsonOptions)
                ?? throw new FileTransferException(FileTransferErrorCode.Unknown, "无法解析 P2P 文件响应。");
            if (!resp.Ok)
                throw new FileTransferException(P2pFileProtocol.ParseErrorCode(resp.ErrorCode), resp.Error ?? "远端文件操作失败。");
            return resp;
        }
        catch (OperationCanceledException) { throw; }
        catch (FileTransferException) { throw; }
        catch (IOException ex)
        {
            throw new FileTransferException(FileTransferErrorCode.ConnectionLost, $"P2P 文件通道连接已断开：{ex.Message}", ex);
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var ctl = Interlocked.Exchange(ref _ctlStream, null);
        if (ctl is not null)
        {
            try { ctl.Dispose(); } catch { }
        }
        if (_ownedRoute is not null)
        {
            try { await _ownedRoute.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger?.LogDebug(ex, "释放 P2P 独立文件路由时忽略异常"); }
        }
        _rpcLock.Dispose();
    }
}
