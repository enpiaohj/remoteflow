using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteFlow.Core.Sessions;

/// <summary>
/// 高速画面（WinStream / MacStream）共用的剪贴板文件分块接收器与发送器。
/// 支持单次剪贴板最多 50 个常规文件、总计 2 GB，严格净化文件名（禁止路径穿越）并自动清理历史暂存批。
/// </summary>
public sealed class ClipboardFileBatchReceiver : IDisposable
{
    public const int MaxFilesPerBatch = 50;
    public const long MaxBatchTotalBytes = 2L * 1024 * 1024 * 1024;
    public const int ChunkBytes = 64 * 1024;

    private readonly string _stagingRoot;
    private readonly object _lock = new();
    private readonly Dictionary<string, BatchState> _batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveFile> _activeFiles = new(StringComparer.Ordinal);
    private bool _cleanedOnce;
    private bool _disposed;

    /// <summary>大文件（≥2 MB）接收进度或失败提示回调，供会话层通过 Toast 实时反馈给用户。</summary>
    public event Action<string>? ProgressChanged;

    private sealed class BatchState(string dirPath, int expectedCount)
    {
        public string DirPath { get; } = dirPath;
        public int ExpectedCount { get; } = expectedCount;
        public long TotalBytes { get; set; }
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
        public List<string> CompletedPaths { get; } = new(expectedCount);
    }

    private sealed class ActiveFile(string batchId, string fileName, string tempPath, string finalPath, long expectedSize, FileStream stream)
    {
        public string BatchId { get; } = batchId;
        public string FileName { get; } = fileName;
        public string TempPath { get; } = tempPath;
        public string FinalPath { get; } = finalPath;
        public long ExpectedSize { get; } = expectedSize;
        public FileStream Stream { get; } = stream;
        public long WrittenBytes { get; set; }
        public int LastReportedPct { get; set; } = -1;
    }

    public ClipboardFileBatchReceiver(string? stagingRoot = null)
    {
        _stagingRoot = string.IsNullOrWhiteSpace(stagingRoot)
            ? Path.Combine(Path.GetTempPath(), "RemoteFlowClipboard")
            : stagingRoot;
    }

    public bool Begin(string batchId, string fileId, string rawFileName, long expectedSize, int batchCount)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(batchId) || batchId.Length > 64
            || string.IsNullOrWhiteSpace(fileId) || fileId.Length > 64
            || expectedSize < 0 || expectedSize > MaxBatchTotalBytes
            || batchCount is < 1 or > MaxFilesPerBatch)
        {
            return false;
        }

        var safeName = SanitizeFileName(rawFileName);
        if (string.IsNullOrEmpty(safeName) || ClipboardFileSender.IsIgnoredClipboardPlaceholderName(safeName, expectedSize))
            return false;

        lock (_lock)
        {
            if (!_cleanedOnce)
            {
                _cleanedOnce = true;
                TryCleanupOldBatches();
            }

            if (!_batches.TryGetValue(batchId, out var batch))
            {
                EvictStaleBatchesLocked(forceOneIfFull: _batches.Count >= 4);
                if (_batches.Count >= 4) return false;
                var safeBatch = SanitizeToken(batchId);
                var batchDir = Path.Combine(_stagingRoot, safeBatch);
                Directory.CreateDirectory(batchDir);
                batch = new BatchState(batchDir, batchCount);
                _batches[batchId] = batch;
            }
            batch.LastActivityUtc = DateTime.UtcNow;

            if (batch.CompletedPaths.Count + 1 > batch.ExpectedCount) return false;
            if (batch.TotalBytes + expectedSize > MaxBatchTotalBytes) return false;

            var finalPath = ResolveUniquePath(batch.DirPath, safeName);
            var tempPath = finalPath + ".rfpart";
            try
            {
                var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                _activeFiles[fileId] = new ActiveFile(batchId, safeName, tempPath, finalPath, expectedSize, fs);
                batch.TotalBytes += expectedSize;
            }
            catch
            {
                return false;
            }
        }
        if (expectedSize >= 2 * 1024 * 1024)
            ProgressChanged?.Invoke($"正在从远端接收剪贴板文件“{safeName}”（{FormatByteSize(expectedSize)}）…");
        return true;
    }

    public bool AppendChunk(string fileId, string base64Data)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fileId) || string.IsNullOrEmpty(base64Data)) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64Data); }
        catch { return false; }
        return AppendRawChunk(fileId, bytes);
    }

    /// <summary>直接写入原始二进制分片（供独立文件流使用，零 Base64 解码与托管大对象分配）。</summary>
    public bool AppendRawChunk(string fileId, ReadOnlySpan<byte> bytes)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fileId) || bytes.IsEmpty) return false;

        string? progressMsg = null;
        lock (_lock)
        {
            if (!_activeFiles.TryGetValue(fileId, out var af)) return false;
            if (af.WrittenBytes + bytes.Length > MaxBatchTotalBytes)
            {
                AbortFileLocked(fileId);
                return false;
            }
            try
            {
                af.Stream.Write(bytes);
                af.WrittenBytes += bytes.Length;
                if (_batches.TryGetValue(af.BatchId, out var b))
                    b.LastActivityUtc = DateTime.UtcNow;
                if (af.ExpectedSize >= 2 * 1024 * 1024)
                {
                    var pct = (int)Math.Min(99, af.WrittenBytes * 100 / Math.Max(1, af.ExpectedSize));
                    if (pct >= af.LastReportedPct + 10)
                    {
                        af.LastReportedPct = pct;
                        progressMsg = $"正在从远端接收剪贴板文件“{af.FileName}”：{pct}%（{FormatByteSize(af.WrittenBytes)} / {FormatByteSize(af.ExpectedSize)}）";
                    }
                }
            }
            catch
            {
                AbortFileLocked(fileId);
                return false;
            }
        }
        if (progressMsg is not null)
            ProgressChanged?.Invoke(progressMsg);
        return true;
    }

    /// <summary>完成单个文件；当该批次全部文件均已接收完毕时返回最终落盘路径列表，否则返回 null。</summary>
    public IReadOnlyList<string>? End(string batchId, string fileId)
    {
        string? mismatchMsg = null;
        IReadOnlyList<string>? completedBatch = null;
        lock (_lock)
        {
            if (!_activeFiles.Remove(fileId, out var af)) return null;
            var completeSizeOk = af.WrittenBytes == af.ExpectedSize;
            try
            {
                af.Stream.Flush();
                af.Stream.Dispose();
                if (!completeSizeOk)
                {
                    try { File.Delete(af.TempPath); } catch { }
                    mismatchMsg = $"接收剪贴板文件“{af.FileName}”不完整，请重新复制。";
                }
                else
                {
                    if (File.Exists(af.FinalPath)) File.Delete(af.FinalPath);
                    File.Move(af.TempPath, af.FinalPath);
                    var bid = string.IsNullOrWhiteSpace(batchId) ? af.BatchId : batchId;
                    if (_batches.TryGetValue(bid, out var batch))
                    {
                        batch.CompletedPaths.Add(af.FinalPath);
                        if (batch.CompletedPaths.Count >= batch.ExpectedCount)
                        {
                            _batches.Remove(bid);
                            completedBatch = batch.CompletedPaths.ToList();
                        }
                    }
                }
            }
            catch
            {
                try { File.Delete(af.TempPath); } catch { }
                return null;
            }
        }
        if (mismatchMsg is not null)
            ProgressChanged?.Invoke(mismatchMsg);
        return completedBatch;
    }

    internal static string FormatByteSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024):0.#} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes} B";
    }

    private void AbortFileLocked(string fileId)
    {
        if (_activeFiles.Remove(fileId, out var af))
        {
            try { af.Stream.Dispose(); } catch { }
            try { File.Delete(af.TempPath); } catch { }
        }
    }

    private void EvictStaleBatchesLocked(bool forceOneIfFull)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-60);
        var staleIds = _batches
            .Where(kv => kv.Value.LastActivityUtc < cutoff)
            .Select(kv => kv.Key)
            .ToList();
        if (staleIds.Count == 0 && forceOneIfFull && _batches.Count >= 4)
        {
            var oldest = _batches.OrderBy(kv => kv.Value.LastActivityUtc).First().Key;
            staleIds.Add(oldest);
        }
        foreach (var bid in staleIds)
        {
            var fileIds = _activeFiles.Where(kv => string.Equals(kv.Value.BatchId, bid, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var fid in fileIds) AbortFileLocked(fid);
            _batches.Remove(bid);
        }
    }

    private void TryCleanupOldBatches()
    {
        try
        {
            if (!Directory.Exists(_stagingRoot)) return;
            var cutoff = DateTime.UtcNow.AddHours(-2);
            foreach (var dir in Directory.EnumerateDirectories(_stagingRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    public static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var name = Path.GetFileName(raw.Replace('\\', '/').Trim());
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (!char.IsControl(ch) && Array.IndexOf(invalid, ch) < 0)
                sb.Append(ch);
        }
        var clean = sb.ToString().Trim().TrimEnd('.');
        return clean.Length > 180 ? clean[..180] : clean;
    }

    private static string SanitizeToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : Guid.NewGuid().ToString("N")[..12];
    }

    private static string ResolveUniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i <= 999; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid().ToString("N")[..6]}{ext}");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var af in _activeFiles.Values)
            {
                try { af.Stream.Dispose(); } catch { }
                try { File.Delete(af.TempPath); } catch { }
            }
            _activeFiles.Clear();
            _batches.Clear();
        }
    }
}

public static class ClipboardFileSender
{
    /// <summary>单批总大小超过此阈值（20 MB）时，非前台/被动轮询不主动抢推，待会话窗口获焦或用户按粘贴时再按需高速传输。</summary>
    public const long LargeFileThresholdBytes = 20L * 1024 * 1024;

    private static readonly string[] IgnoredPlaceholderPrefixes =
    [
        ".uuremote",
        ".todesk_clip",
        ".sunlogin_clip",
        ".rustdesk_clip",
        ".parsec_clip",
    ];

    private static readonly string[] ThirdPartyRemoteClipboardMarkers =
    [
        "com.netease.uuremote",
        "/uuremote/",
        "/todesk/",
        "/sunlogin/",
        "/oray/",
        "/anydesk/",
        "/teamviewer/",
    ];

    /// <summary>
    /// 识别第三方远程控制软件（如网易 UU 远程的 0 字节 <c>.uuremote_aeaww*</c>）周期写入系统剪贴板的占位探测文件，
    /// 防止其每 250ms 打断在途大文件同步或把对端真实剪贴板覆盖掉。
    /// </summary>
    public static bool IsIgnoredClipboardPlaceholderName(string? fileName, long fileSize = -1)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        var name = Path.GetFileName(fileName.Replace('\\', '/').Trim());
        if (string.IsNullOrEmpty(name)) return true;
        foreach (var prefix in IgnoredPlaceholderPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsIgnoredClipboardPlaceholderPath(string? fullPath, long fileSize = -1)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return true;
        var normalized = fullPath.Replace('\\', '/');
        var name = Path.GetFileName(normalized.Trim());
        if (IsIgnoredClipboardPlaceholderName(name, fileSize)) return true;

        var lower = normalized.ToLowerInvariant();
        if (lower.Contains("/clipboard/", StringComparison.Ordinal))
        {
            foreach (var marker in ThirdPartyRemoteClipboardMarkers)
            {
                if (lower.Contains(marker, StringComparison.Ordinal))
                    return true;
            }
            if (fileSize == 0 && name.StartsWith('.'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 识别位于 RemoteFlow 自身剪贴板接收暂存目录（<c>RemoteFlowClipboard</c>）下的文件：
    /// 防止应用重启或断线重连后把上次从远端接收的暂存文件（如 200 MB+ 安装包）误判为本机新复制文件而反向传回远端。
    /// </summary>
    public static bool IsRemoteFlowStagingPath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/RemoteFlowClipboard/", StringComparison.OrdinalIgnoreCase);
    }

    public static long ComputeTotalBytes(IReadOnlyList<FileInfo> files)
    {
        long total = 0;
        for (int i = 0; i < files.Count; i++)
            total += Math.Max(0, files[i].Length);
        return total;
    }

    public static List<FileInfo> FilterRegularFiles(IEnumerable<string> paths)
    {
        var list = new List<FileInfo>();
        long total = 0;
        foreach (var raw in paths)
        {
            if (list.Count >= ClipboardFileBatchReceiver.MaxFilesPerBatch) break;
            if (string.IsNullOrWhiteSpace(raw) || Directory.Exists(raw) || !File.Exists(raw)) continue;
            try
            {
                var fi = new FileInfo(raw);
                if (IsIgnoredClipboardPlaceholderPath(fi.FullName, fi.Length)) continue;
                if (fi.Length < 0 || total + fi.Length > ClipboardFileBatchReceiver.MaxBatchTotalBytes) continue;
                total += fi.Length;
                list.Add(fi);
            }
            catch { }
        }
        return list;
    }

    /// <summary>
    /// 计算与落盘时间无关的稳定文件集合摘要（文件名 + 长度 + 头尾 4KB 内容采样）：
    /// 同一份文件在 MacMini ↔ 本机暂存 ↔ Windows 之间中转时，修改时间 mtime 会变化但内容摘要恒定，
    /// 彻底杜绝双高速会话之间把同一文件当成“新文件”来回反射复制冲突！
    /// </summary>
    public static string ComputeFilesDigest(IReadOnlyList<FileInfo> files)
    {
        var sb = new StringBuilder();
        var sampleBuf = new byte[4096];
        foreach (var f in files)
        {
            sb.Append(f.Name).Append('|').Append(f.Length).Append('|');
            try
            {
                if (f.Length > 0 && f.Exists)
                {
                    using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var headLen = fs.Read(sampleBuf, 0, (int)Math.Min(sampleBuf.Length, f.Length));
                    if (headLen > 0)
                        sb.Append(Convert.ToHexString(SHA256.HashData(sampleBuf.AsSpan(0, headLen))));
                    if (f.Length > sampleBuf.Length)
                    {
                        fs.Seek(-sampleBuf.Length, SeekOrigin.End);
                        var tailLen = fs.Read(sampleBuf, 0, sampleBuf.Length);
                        if (tailLen > 0)
                            sb.Append(':').Append(Convert.ToHexString(SHA256.HashData(sampleBuf.AsSpan(0, tailLen))));
                    }
                }
            }
            catch { }
            sb.Append('\n');
        }
        return "F:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static async Task SendFilesAsync(
        IReadOnlyList<string> rawPaths,
        Func<object, CancellationToken, Task> sendJsonAsync,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var files = FilterRegularFiles(rawPaths);
        if (files.Count == 0) return;

        var batchId = Guid.NewGuid().ToString("N")[..12];
        var buf = new byte[ClipboardFileBatchReceiver.ChunkBytes];

        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var info = files[i];
            var fileId = $"{batchId}-{i}";
            if (files.Count == 1)
                onProgress?.Invoke($"正在同步剪贴板文件：{info.Name}…");
            else
                onProgress?.Invoke($"正在同步剪贴板文件（{i + 1}/{files.Count}）：{info.Name}…");

            await sendJsonAsync(new
            {
                t = "clip_file_begin",
                batch = batchId,
                id = fileId,
                name = info.Name,
                size = info.Length,
                index = i,
                count = files.Count,
            }, ct).ConfigureAwait(false);

            await using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            long sent = 0;
            var lastPct = -1;
            while (!ct.IsCancellationRequested)
            {
                var n = await fs.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (n <= 0) break;
                await sendJsonAsync(new
                {
                    t = "clip_file_chunk",
                    id = fileId,
                    d = Convert.ToBase64String(buf, 0, n),
                }, ct).ConfigureAwait(false);
                sent += n;
                if (info.Length >= 2 * 1024 * 1024)
                {
                    var pct = (int)Math.Min(99, sent * 100 / Math.Max(1, info.Length));
                    if (pct >= lastPct + 10)
                    {
                        lastPct = pct;
                        onProgress?.Invoke($"正在同步剪贴板文件“{info.Name}”：{pct}%（{ClipboardFileBatchReceiver.FormatByteSize(sent)} / {ClipboardFileBatchReceiver.FormatByteSize(info.Length)}）");
                    }
                }
            }

            await sendJsonAsync(new
            {
                t = "clip_file_end",
                batch = batchId,
                id = fileId,
            }, ct).ConfigureAwait(false);
        }

        onProgress?.Invoke(files.Count == 1
            ? $"已将“{files[0].Name}”同步到远端剪贴板，可直接粘贴。"
            : $"已将 {files.Count} 个文件同步到远端剪贴板，可直接粘贴。");
    }
}

/// <summary>
/// 独立二进制文件流（<c>macstream-file</c> / <c>winstream-file</c>）帧编解码与高速发送器：
/// <list type="bullet">
///   <item><c>0x01</c> JSON 元数据帧：<c>[1B type=0x01][4B BE len][UTF-8 JSON]</c>；</item>
///   <item><c>0x02</c> 原始二进制数据分片：<c>[1B type=0x02][4B BE len][2B BE fileIdLen][fileId UTF-8][raw bytes]</c>；</item>
///   <item>与控制流物理隔离（0ms 键鼠与心跳延迟），彻底消除 33% Base64 膨胀与托管 LOH 内存尖峰。</item>
/// </list>
/// </summary>
public static class ClipboardFileStreamCodec
{
    public const byte FrameJson = 0x01;
    public const byte FrameRawChunk = 0x02;
    public const int MaxFrameBytes = 1024 * 1024;

    public static async Task WriteJsonFrameAsync(Stream stream, object payloadObj, SemaphoreSlim writeLock, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObj);
        if (jsonBytes.Length > MaxFrameBytes)
            throw new InvalidOperationException("剪贴板文件元数据帧超长。");
        var frame = ArrayPool<byte>.Shared.Rent(5 + jsonBytes.Length);
        try
        {
            frame[0] = FrameJson;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), jsonBytes.Length);
            jsonBytes.CopyTo(frame.AsSpan(5));
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(frame.AsMemory(0, 5 + jsonBytes.Length), ct).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public static async Task WriteRawChunkFrameAsync(Stream stream, string fileId, ReadOnlyMemory<byte> rawData, SemaphoreSlim writeLock, CancellationToken ct)
    {
        var idBytes = Encoding.UTF8.GetBytes(fileId);
        if (idBytes.Length == 0 || idBytes.Length > 128)
            throw new ArgumentException("无效的文件分片 ID。", nameof(fileId));
        var payloadLen = 2 + idBytes.Length + rawData.Length;
        if (payloadLen > MaxFrameBytes)
            throw new InvalidOperationException("剪贴板文件分片帧超长。");

        var frame = ArrayPool<byte>.Shared.Rent(5 + payloadLen);
        try
        {
            frame[0] = FrameRawChunk;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), payloadLen);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(5, 2), (ushort)idBytes.Length);
            idBytes.CopyTo(frame.AsSpan(7));
            rawData.Span.CopyTo(frame.AsSpan(7 + idBytes.Length));
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(frame.AsMemory(0, 5 + payloadLen), ct).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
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
        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;
        return (type, payload);
    }

    public static bool TryParseRawChunkPayload(ReadOnlySpan<byte> payload, out string fileId, out ReadOnlySpan<byte> data)
    {
        fileId = string.Empty;
        data = ReadOnlySpan<byte>.Empty;
        if (payload.Length < 3) return false;
        int idLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
        if (idLen <= 0 || idLen > 128 || 2 + idLen > payload.Length) return false;
        fileId = Encoding.UTF8.GetString(payload.Slice(2, idLen));
        data = payload.Slice(2 + idLen);
        return !data.IsEmpty;
    }

    public static async Task SendFilesBinaryAsync(
        IReadOnlyList<string> rawPaths,
        Stream fileStream,
        SemaphoreSlim writeLock,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var files = ClipboardFileSender.FilterRegularFiles(rawPaths);
        if (files.Count == 0) return;

        var batchId = Guid.NewGuid().ToString("N")[..12];
        var buf = ArrayPool<byte>.Shared.Rent(ClipboardFileBatchReceiver.ChunkBytes);
        var sw = Stopwatch.StartNew();
        long totalSentAll = 0;
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var info = files[i];
                var fileId = $"{batchId}-{i}";
                if (files.Count == 1)
                    onProgress?.Invoke($"正在高速同步剪贴板文件：{info.Name}…");
                else
                    onProgress?.Invoke($"正在高速同步剪贴板文件（{i + 1}/{files.Count}）：{info.Name}…");

                await WriteJsonFrameAsync(fileStream, new
                {
                    t = "clip_file_begin",
                    batch = batchId,
                    id = fileId,
                    name = info.Name,
                    size = info.Length,
                    index = i,
                    count = files.Count,
                }, writeLock, ct).ConfigureAwait(false);

                await using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                long sent = 0;
                var lastPct = -1;
                while (!ct.IsCancellationRequested)
                {
                    var n = await fs.ReadAsync(buf.AsMemory(0, ClipboardFileBatchReceiver.ChunkBytes), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    await WriteRawChunkFrameAsync(fileStream, fileId, buf.AsMemory(0, n), writeLock, ct).ConfigureAwait(false);
                    sent += n;
                    totalSentAll += n;
                    if (info.Length >= 2 * 1024 * 1024)
                    {
                        var pct = (int)Math.Min(99, sent * 100 / Math.Max(1, info.Length));
                        if (pct >= lastPct + 10)
                        {
                            lastPct = pct;
                            onProgress?.Invoke($"正在同步剪贴板文件“{info.Name}”：{pct}%（{ClipboardFileBatchReceiver.FormatByteSize(sent)} / {ClipboardFileBatchReceiver.FormatByteSize(info.Length)}）");
                        }
                    }
                }

                await WriteJsonFrameAsync(fileStream, new
                {
                    t = "clip_file_end",
                    batch = batchId,
                    id = fileId,
                }, writeLock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        var speedSuffix = totalSentAll >= 4 * 1024 * 1024 && sw.Elapsed.TotalSeconds > 0.1
            ? $"（{totalSentAll / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds:0.#} MB/s）"
            : string.Empty;
        onProgress?.Invoke(files.Count == 1
            ? $"已将“{files[0].Name}”同步到远端剪贴板{speedSuffix}，可直接粘贴。"
            : $"已将 {files.Count} 个文件同步到远端剪贴板{speedSuffix}，可直接粘贴。");
    }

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
