using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteFlow.Core.FileTransfer;

/// <summary>
/// 独立 P2P 文件传输通道（<c>p2p-file</c>）二进制帧协议：
/// <list type="bullet">
///   <item>统一帧头：<c>[1B FrameType][4B BE PayloadLength][Payload]</c>；</item>
///   <item><c>0x01</c> JSON RPC 控制帧（hello / list / stat / mkdir / rename / delete / probe_partial / download / upload / resp）；</item>
///   <item><c>0x02</c> 原始二进制文件数据块（64 KB 默认，零 Base64 膨胀）；</item>
///   <item><c>0x03</c> 流结束确认帧（<c>[1B ok][可选 UTF-8 错误信息]</c>）。</item>
/// </list>
/// 控制操作复用一条长连接流，每个并发上传/下载任务在同一已打通的 <c>P2pReliableMux</c> 上各开一条独立数据流，
/// 实现目录浏览毫秒响应、多文件并行与单任务独立取消。
/// </summary>
public static class P2pFileProtocol
{
    public const byte FrameJson = 0x01;
    public const byte FrameRawChunk = 0x02;
    public const byte FrameEof = 0x03;

    public const int ChunkBytes = 64 * 1024;
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    public const int TailHashWindowBytes = 4096;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteJsonAsync<T>(Stream stream, T message, SemaphoreSlim? writeLock, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxFrameBytes)
            throw new InvalidOperationException("P2P 文件协议 JSON 帧超过长度上限。");
        await WriteFrameAsync(stream, FrameJson, payload, writeLock, ct).ConfigureAwait(false);
    }

    public static async Task WriteRawChunkAsync(Stream stream, ReadOnlyMemory<byte> chunk, SemaphoreSlim? writeLock, CancellationToken ct)
    {
        if (chunk.Length == 0 || chunk.Length > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(chunk));
        await WriteFrameAsync(stream, FrameRawChunk, chunk, writeLock, ct).ConfigureAwait(false);
    }

    public static async Task WriteEofAsync(Stream stream, bool ok, string? error, SemaphoreSlim? writeLock, CancellationToken ct)
    {
        var errBytes = string.IsNullOrEmpty(error) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(error);
        var payload = new byte[1 + errBytes.Length];
        payload[0] = ok ? (byte)1 : (byte)0;
        if (errBytes.Length > 0) errBytes.CopyTo(payload.AsSpan(1));
        await WriteFrameAsync(stream, FrameEof, payload, writeLock, ct).ConfigureAwait(false);
    }

    public static async Task WriteFrameAsync(Stream stream, byte frameType, ReadOnlyMemory<byte> payload, SemaphoreSlim? writeLock, CancellationToken ct)
    {
        var total = 5 + payload.Length;
        var rented = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            rented[0] = frameType;
            BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(1, 4), payload.Length);
            if (!payload.IsEmpty)
                payload.Span.CopyTo(rented.AsSpan(5));

            if (writeLock is not null)
            {
                await writeLock.WaitAsync(ct).ConfigureAwait(false);
                try { await stream.WriteAsync(rented.AsMemory(0, total), ct).ConfigureAwait(false); }
                finally { writeLock.Release(); }
            }
            else
            {
                await stream.WriteAsync(rented.AsMemory(0, total), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static async Task<(byte FrameType, byte[] Payload)?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;
        var type = header[0];
        var len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        if (len < 0 || len > MaxFrameBytes)
            return null;
        var payload = len == 0 ? Array.Empty<byte>() : new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;
        return (type, payload);
    }

    public static (bool Ok, string? Error) ParseEofPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return (false, "传输意外结束。");
        var ok = payload[0] != 0;
        var err = payload.Length > 1 ? Encoding.UTF8.GetString(payload.Slice(1)) : null;
        return (ok, err);
    }

    /// <summary>计算文件流前 <paramref name="length"/> 字节末尾最多 4 KB 的 SHA-256（断点续传一致性核对）。</summary>
    public static string? ComputeTailSha256(Stream stream, long length)
    {
        if (length <= 0 || !stream.CanSeek) return null;
        var window = (int)Math.Min(TailHashWindowBytes, length);
        var buf = new byte[window];
        var prevPos = stream.Position;
        try
        {
            stream.Seek(length - window, SeekOrigin.Begin);
            int total = 0;
            while (total < window)
            {
                var n = stream.Read(buf, total, window - total);
                if (n <= 0) break;
                total += n;
            }
            return total == window ? Convert.ToHexString(SHA256.HashData(buf)) : null;
        }
        finally
        {
            try { stream.Seek(prevPos, SeekOrigin.Begin); } catch { }
        }
    }

    public static FileTransferErrorCode ParseErrorCode(string? code) => code switch
    {
        "NotFound" => FileTransferErrorCode.NotFound,
        "PermissionDenied" or "AccessDenied" => FileTransferErrorCode.PermissionDenied,
        "AlreadyExists" => FileTransferErrorCode.AlreadyExists,
        "InvalidName" => FileTransferErrorCode.InvalidName,
        "InvalidOperation" => FileTransferErrorCode.InvalidOperation,
        "DiskFull" => FileTransferErrorCode.DiskFull,
        "ConnectionLost" or "Disconnected" => FileTransferErrorCode.ConnectionLost,
        "NotSupported" or "Unsupported" => FileTransferErrorCode.NotSupported,
        _ => FileTransferErrorCode.Unknown,
    };

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n;
            try { n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            catch (ObjectDisposedException) { return false; }
            catch (IOException) { return false; }
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}

public sealed class P2pFileRpcRequest
{
    public string Op { get; set; } = string.Empty;
    public int Id { get; set; }
    public string? Path { get; set; }
    public string? NewPath { get; set; }
    public bool Overwrite { get; set; }
    public bool IsDir { get; set; }
    public long Offset { get; set; }
}

public sealed class P2pFileRpcResponse
{
    public int Id { get; set; }
    public bool Ok { get; set; }
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
    public string? InitialPath { get; set; }
    public string? Platform { get; set; }
    public long Length { get; set; }
    public string? TailSha256 { get; set; }
    public P2pFileEntryDto? Entry { get; set; }
    public List<P2pFileEntryDto>? Entries { get; set; }
}

public sealed class P2pFileEntryDto
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDir { get; set; }
    public bool IsLink { get; set; }
    public long Size { get; set; }
    public long ModifiedUnixMs { get; set; }

    public RemoteFileEntry ToModel() => new(
        Name,
        FullPath,
        IsDir,
        IsLink,
        Size,
        ModifiedUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ModifiedUnixMs) : null);

    public static P2pFileEntryDto FromModel(RemoteFileEntry entry) => new()
    {
        Name = entry.Name,
        FullPath = entry.FullPath,
        IsDir = entry.IsDirectory,
        IsLink = entry.IsSymlink,
        Size = entry.Size,
        ModifiedUnixMs = entry.Modified?.ToUnixTimeMilliseconds() ?? 0,
    };
}
