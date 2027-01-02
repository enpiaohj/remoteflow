using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.FileTransfer;

namespace RemoteFlow.P2p;

/// <summary>
/// P2P 独立文件传输服务端处理器（服务名 <c>p2p-file</c>）：
/// • 运行在已认证的加密 <c>P2pReliableMux</c> 上，免 SSH / 免 SMB / 零远程桌面画面开销；
/// • 每条入站流由首帧 JSON <c>op</c> 决定角色：
///   - 控制流：<c>hello</c> / <c>list</c> / <c>stat</c> / <c>mkdir</c> / <c>rename</c> / <c>delete</c> / <c>probe_partial</c>；
///   - 独立数据流：<c>download</c>（支持 <c>offset</c> 断点续传）/ <c>upload</c>（支持 <c>offset</c> 断点续传）；
/// • Windows 虚拟路径 <c>/</c> 列出所有就绪盘符（<c>/C:</c>、<c>/D:</c>），子路径 <c>/C:/Users/...</c> 映射真实磁盘；
///   macOS/Linux 直接映射 POSIX 路径。严格按当前登录用户权限访问，拦截路径穿越。
/// </summary>
public sealed class P2pFileHostHandler
{
    private readonly string? _sandboxRoot;
    private readonly bool _useWindowsDriveModel;
    private readonly ILogger? _logger;

    /// <param name="sandboxRoot">可选：仅供自动化测试限定根目录；生产环境为 null（按系统真实目录与当前用户权限）。</param>
    /// <param name="useWindowsDriveModel">可选：测试强制切换路径模型；默认跟随当前操作系统。</param>
    public P2pFileHostHandler(ILogger? logger = null, string? sandboxRoot = null, bool? useWindowsDriveModel = null)
    {
        _logger = logger;
        _sandboxRoot = string.IsNullOrWhiteSpace(sandboxRoot) ? null : Path.GetFullPath(sandboxRoot);
        _useWindowsDriveModel = useWindowsDriveModel ?? (OperatingSystem.IsWindows() && _sandboxRoot is null);
    }

    public async Task HandleStreamAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await P2pFileProtocol.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame is null) break;
                var (frameType, payload) = frame.Value;
                if (frameType != P2pFileProtocol.FrameJson || payload.Length == 0)
                    continue;

                P2pFileRpcRequest? req;
                try { req = JsonSerializer.Deserialize<P2pFileRpcRequest>(payload, P2pFileProtocol.JsonOptions); }
                catch { break; }
                if (req is null) break;

                switch (req.Op)
                {
                    case "download":
                        await HandleDownloadStreamAsync(stream, req, ct).ConfigureAwait(false);
                        return; // 单次数据流结束
                    case "upload":
                        await HandleUploadStreamAsync(stream, req, ct).ConfigureAwait(false);
                        return; // 单次数据流结束
                    default:
                        var resp = HandleControlRpc(req);
                        await P2pFileProtocol.WriteJsonAsync(stream, resp, writeLock: null, ct).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "P2P 独立文件流处理结束");
        }
        finally
        {
            try { stream.Dispose(); } catch { }
        }
    }

    private P2pFileRpcResponse HandleControlRpc(P2pFileRpcRequest req)
    {
        try
        {
            return req.Op switch
            {
                "hello" => new P2pFileRpcResponse
                {
                    Id = req.Id,
                    Ok = true,
                    InitialPath = ResolveInitialVirtualPath(),
                    Platform = _useWindowsDriveModel ? "windows" : (OperatingSystem.IsMacOS() ? "macos" : "linux"),
                },
                "list" => HandleList(req),
                "stat" => HandleStat(req),
                "mkdir" => HandleMkdir(req),
                "rename" => HandleRename(req),
                "delete" => HandleDelete(req),
                "probe_partial" => HandleProbePartial(req),
                _ => ErrorResp(req.Id, FileTransferErrorCode.NotSupported, $"不支持的文件操作：{req.Op}"),
            };
        }
        catch (FileTransferException fex)
        {
            return ErrorResp(req.Id, fex.Code, fex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            return ErrorResp(req.Id, FileTransferErrorCode.PermissionDenied, "权限不足，无法访问目标路径。");
        }
        catch (DirectoryNotFoundException)
        {
            return ErrorResp(req.Id, FileTransferErrorCode.NotFound, "目录不存在。");
        }
        catch (FileNotFoundException)
        {
            return ErrorResp(req.Id, FileTransferErrorCode.NotFound, "文件不存在。");
        }
        catch (IOException ioex)
        {
            return ErrorResp(req.Id, ClassifyIoError(ioex), ioex.Message);
        }
        catch (Exception ex)
        {
            return ErrorResp(req.Id, FileTransferErrorCode.Unknown, ex.Message);
        }
    }

    private P2pFileRpcResponse HandleList(P2pFileRpcRequest req)
    {
        var vPath = RemotePath.Normalize(req.Path);
        if (_useWindowsDriveModel && vPath == "/")
        {
            var drives = new List<P2pFileEntryDto>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    var name = d.Name.TrimEnd('\\', '/');
                    drives.Add(new P2pFileEntryDto
                    {
                        Name = name,
                        FullPath = "/" + name,
                        IsDir = true,
                        Size = 0,
                    });
                }
                catch { }
            }
            return new P2pFileRpcResponse { Id = req.Id, Ok = true, Entries = drives };
        }

        var localDir = MapToLocalPath(vPath);
        if (!Directory.Exists(localDir))
            throw new FileTransferException(FileTransferErrorCode.NotFound, "远端目录不存在。");

        var list = new List<P2pFileEntryDto>();
        foreach (var entryPath in Directory.EnumerateFileSystemEntries(localDir))
        {
            try
            {
                var attrs = File.GetAttributes(entryPath);
                var isDir = (attrs & FileAttributes.Directory) != 0;
                var isLink = (attrs & FileAttributes.ReparsePoint) != 0;
                var name = Path.GetFileName(entryPath);
                if (string.IsNullOrEmpty(name)) continue;
                long size = 0;
                DateTimeOffset? mtime = null;
                if (isDir)
                {
                    var di = new DirectoryInfo(entryPath);
                    mtime = di.LastWriteTimeUtc;
                }
                else
                {
                    var fi = new FileInfo(entryPath);
                    size = fi.Length;
                    mtime = fi.LastWriteTimeUtc;
                }
                list.Add(new P2pFileEntryDto
                {
                    Name = name,
                    FullPath = RemotePath.Combine(vPath, name),
                    IsDir = isDir,
                    IsLink = isLink,
                    Size = size,
                    ModifiedUnixMs = mtime?.ToUnixTimeMilliseconds() ?? 0,
                });
            }
            catch { }
        }
        return new P2pFileRpcResponse { Id = req.Id, Ok = true, Entries = list };
    }

    private P2pFileRpcResponse HandleStat(P2pFileRpcRequest req)
    {
        var vPath = RemotePath.Normalize(req.Path);
        if (_useWindowsDriveModel && vPath == "/")
        {
            return new P2pFileRpcResponse
            {
                Id = req.Id,
                Ok = true,
                Entry = new P2pFileEntryDto { Name = "/", FullPath = "/", IsDir = true },
            };
        }

        var local = MapToLocalPath(vPath);
        if (File.Exists(local))
        {
            var fi = new FileInfo(local);
            var attrs = fi.Attributes;
            return new P2pFileRpcResponse
            {
                Id = req.Id,
                Ok = true,
                Entry = new P2pFileEntryDto
                {
                    Name = fi.Name,
                    FullPath = vPath,
                    IsDir = false,
                    IsLink = (attrs & FileAttributes.ReparsePoint) != 0,
                    Size = fi.Length,
                    ModifiedUnixMs = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                },
            };
        }
        if (Directory.Exists(local))
        {
            var di = new DirectoryInfo(local);
            var attrs = di.Attributes;
            return new P2pFileRpcResponse
            {
                Id = req.Id,
                Ok = true,
                Entry = new P2pFileEntryDto
                {
                    Name = string.IsNullOrEmpty(di.Name) ? vPath.TrimStart('/') : di.Name,
                    FullPath = vPath,
                    IsDir = true,
                    IsLink = (attrs & FileAttributes.ReparsePoint) != 0,
                    Size = 0,
                    ModifiedUnixMs = new DateTimeOffset(di.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                },
            };
        }
        return new P2pFileRpcResponse { Id = req.Id, Ok = true, Entry = null };
    }

    private P2pFileRpcResponse HandleMkdir(P2pFileRpcRequest req)
    {
        var local = MapToLocalPath(RemotePath.Normalize(req.Path));
        Directory.CreateDirectory(local);
        return new P2pFileRpcResponse { Id = req.Id, Ok = true };
    }

    private P2pFileRpcResponse HandleRename(P2pFileRpcRequest req)
    {
        var src = MapToLocalPath(RemotePath.Normalize(req.Path));
        var dst = MapToLocalPath(RemotePath.Normalize(req.NewPath));
        if (File.Exists(src))
        {
            if (File.Exists(dst) || Directory.Exists(dst))
            {
                if (!req.Overwrite)
                    throw new FileTransferException(FileTransferErrorCode.AlreadyExists, "目标文件已存在。");
                if (File.Exists(dst)) File.Delete(dst);
            }
            File.Move(src, dst, overwrite: req.Overwrite);
            return new P2pFileRpcResponse { Id = req.Id, Ok = true };
        }
        if (Directory.Exists(src))
        {
            if (Directory.Exists(dst) || File.Exists(dst))
                throw new FileTransferException(FileTransferErrorCode.AlreadyExists, "目标目录已存在。");
            Directory.Move(src, dst);
            return new P2pFileRpcResponse { Id = req.Id, Ok = true };
        }
        throw new FileTransferException(FileTransferErrorCode.NotFound, "源路径不存在。");
    }

    private P2pFileRpcResponse HandleDelete(P2pFileRpcRequest req)
    {
        var local = MapToLocalPath(RemotePath.Normalize(req.Path));
        if (req.IsDir)
        {
            if (Directory.Exists(local))
                Directory.Delete(local, recursive: false);
        }
        else
        {
            if (File.Exists(local))
                File.Delete(local);
        }
        return new P2pFileRpcResponse { Id = req.Id, Ok = true };
    }

    private P2pFileRpcResponse HandleProbePartial(P2pFileRpcRequest req)
    {
        var local = MapToLocalPath(RemotePath.Normalize(req.Path));
        if (!File.Exists(local))
            return new P2pFileRpcResponse { Id = req.Id, Ok = true, Length = -1 };
        using var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var len = fs.Length;
        var tail = P2pFileProtocol.ComputeTailSha256(fs, len);
        return new P2pFileRpcResponse { Id = req.Id, Ok = true, Length = len, TailSha256 = tail };
    }

    private async Task HandleDownloadStreamAsync(Stream stream, P2pFileRpcRequest req, CancellationToken ct)
    {
        FileStream? fs = null;
        try
        {
            var local = MapToLocalPath(RemotePath.Normalize(req.Path));
            if (!File.Exists(local))
            {
                await P2pFileProtocol.WriteJsonAsync(stream, ErrorResp(req.Id, FileTransferErrorCode.NotFound, "远端文件不存在。"), null, ct).ConfigureAwait(false);
                return;
            }
            fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, useAsync: true);
            var totalLen = fs.Length;
            var offset = Math.Clamp(req.Offset, 0, totalLen);
            if (offset > 0) fs.Seek(offset, SeekOrigin.Begin);

            await P2pFileProtocol.WriteJsonAsync(stream, new P2pFileRpcResponse
            {
                Id = req.Id,
                Ok = true,
                Length = totalLen,
            }, null, ct).ConfigureAwait(false);

            var buf = ArrayPool<byte>.Shared.Rent(P2pFileProtocol.ChunkBytes);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var n = await fs.ReadAsync(buf.AsMemory(0, P2pFileProtocol.ChunkBytes), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    await P2pFileProtocol.WriteRawChunkAsync(stream, buf.AsMemory(0, n), null, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            await P2pFileProtocol.WriteEofAsync(stream, ok: true, error: null, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                if (fs is null)
                    await P2pFileProtocol.WriteJsonAsync(stream, ErrorResp(req.Id, ClassifyException(ex), ex.Message), null, ct).ConfigureAwait(false);
                else
                    await P2pFileProtocol.WriteEofAsync(stream, ok: false, ex.Message, null, ct).ConfigureAwait(false);
            }
            catch { }
        }
        finally
        {
            if (fs is not null) await fs.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleUploadStreamAsync(Stream stream, P2pFileRpcRequest req, CancellationToken ct)
    {
        FileStream? fs = null;
        try
        {
            var local = MapToLocalPath(RemotePath.Normalize(req.Path));
            var parent = Path.GetDirectoryName(local);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            var offset = Math.Max(0, req.Offset);
            if (offset > 0 && File.Exists(local))
            {
                fs = new FileStream(local, FileMode.Open, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                if (offset > fs.Length) offset = fs.Length;
                fs.SetLength(offset);
                fs.Seek(offset, SeekOrigin.Begin);
            }
            else
            {
                offset = 0;
                fs = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
            }

            await P2pFileProtocol.WriteJsonAsync(stream, new P2pFileRpcResponse
            {
                Id = req.Id,
                Ok = true,
                Length = offset,
            }, null, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var frame = await P2pFileProtocol.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame is null)
                    throw new IOException("上传数据流意外断开。");
                var (ft, payload) = frame.Value;
                if (ft == P2pFileProtocol.FrameRawChunk)
                {
                    if (payload.Length > 0)
                        await fs.WriteAsync(payload, ct).ConfigureAwait(false);
                }
                else if (ft == P2pFileProtocol.FrameEof)
                {
                    var (ok, err) = P2pFileProtocol.ParseEofPayload(payload);
                    if (!ok)
                        throw new IOException(string.IsNullOrWhiteSpace(err) ? "客户端中止上传。" : err);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                    await P2pFileProtocol.WriteEofAsync(stream, ok: true, error: null, null, ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                if (fs is null)
                    await P2pFileProtocol.WriteJsonAsync(stream, ErrorResp(req.Id, ClassifyException(ex), ex.Message), null, ct).ConfigureAwait(false);
                else
                    await P2pFileProtocol.WriteEofAsync(stream, ok: false, ex.Message, null, ct).ConfigureAwait(false);
            }
            catch { }
        }
        finally
        {
            if (fs is not null) await fs.DisposeAsync().ConfigureAwait(false);
        }
    }

    private string ResolveInitialVirtualPath()
    {
        if (_sandboxRoot is not null) return "/";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_useWindowsDriveModel)
        {
            if (!string.IsNullOrWhiteSpace(home) && home.Length >= 2 && home[1] == ':' && Directory.Exists(home))
                return "/" + home.Replace('\\', '/');
            return "/";
        }
        return !string.IsNullOrWhiteSpace(home) && Directory.Exists(home) ? RemotePath.Normalize(home) : "/";
    }

    internal string MapToLocalPath(string normalizedVirtualPath)
    {
        if (_sandboxRoot is not null)
        {
            var rel = normalizedVirtualPath.TrimStart('/');
            var combined = string.IsNullOrEmpty(rel)
                ? _sandboxRoot
                : Path.GetFullPath(Path.Combine(_sandboxRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            var rootWithSep = _sandboxRoot.EndsWith(Path.DirectorySeparatorChar)
                ? _sandboxRoot
                : _sandboxRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(combined, _sandboxRoot, StringComparison.OrdinalIgnoreCase)
                && !combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new FileTransferException(FileTransferErrorCode.InvalidName, "路径越界，已拒绝访问。");
            }
            return combined;
        }

        if (_useWindowsDriveModel)
        {
            var trimmed = normalizedVirtualPath.TrimStart('/');
            if (trimmed.Length < 2 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':')
                throw new FileTransferException(FileTransferErrorCode.InvalidName, "无效的 Windows 盘符路径。");
            if (trimmed.Length == 2) return trimmed + "\\";
            if (trimmed[2] != '/')
                throw new FileTransferException(FileTransferErrorCode.InvalidName, "无效的 Windows 路径格式。");
            return trimmed.Replace('/', '\\');
        }

        return normalizedVirtualPath;
    }

    private static P2pFileRpcResponse ErrorResp(int id, FileTransferErrorCode code, string message) => new()
    {
        Id = id,
        Ok = false,
        ErrorCode = code.ToString(),
        Error = message,
    };

    private static FileTransferErrorCode ClassifyException(Exception ex) => ex switch
    {
        FileTransferException fex => fex.Code,
        UnauthorizedAccessException => FileTransferErrorCode.PermissionDenied,
        FileNotFoundException or DirectoryNotFoundException => FileTransferErrorCode.NotFound,
        IOException ioex => ClassifyIoError(ioex),
        _ => FileTransferErrorCode.Unknown,
    };

    private static FileTransferErrorCode ClassifyIoError(IOException ioex)
    {
        var hr = ioex.HResult & 0xFFFF;
        if (hr is 0x70 or 0x27) return FileTransferErrorCode.DiskFull;
        if (hr is 0x50 or 0xB7) return FileTransferErrorCode.AlreadyExists;
        return FileTransferErrorCode.Unknown;
    }
}
