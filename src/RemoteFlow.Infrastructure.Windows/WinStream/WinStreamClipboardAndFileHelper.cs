using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面被控端剪贴板（文本 + PNG 图片）与桌面安全收文件助手（零 WPF 依赖，纯 Win32 P/Invoke）。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WinStreamHostClipboard
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 2 * 1024 * 1024;
    public const int MaxClipboardFiles = 50;
    public const long MaxClipboardFilesTotalBytes = 2L * 1024 * 1024 * 1024;

    private const uint CfUnicodeText = 13;
    private const uint CfDib = 8;
    private const uint CfHdrop = 15;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private static readonly uint CfPng = RegisterClipboardFormatW("PNG");
    private static readonly uint CfPreferredDropEffect = RegisterClipboardFormatW("Preferred DropEffect");

    public static uint GetSequenceNumber() => GetClipboardSequenceNumber();

    private static bool TryOpenClipboardWithRetry(int attempts = 5)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            if (i + 1 < attempts) Thread.Sleep(12);
        }
        return false;
    }

    /// <summary>读取当前剪贴板常规文件列表（≤50个 / 总计 ≤2GB）、文本（≤256KB）或图片 PNG（≤2MB）。Opened=false 表示剪贴板被短暂占用，调用方应重试而非跳过序号。</summary>
    public static (bool Opened, string? Text, byte[]? ImagePng, IReadOnlyList<string>? FilePaths) TryReadClipboard()
    {
        if (!TryOpenClipboardWithRetry()) return (false, null, null, null);
        try
        {
            // 0. 优先读取 CF_HDROP 文件列表（资源管理器 Ctrl+C 文件）
            if (IsClipboardFormatAvailable(CfHdrop))
            {
                var hDrop = GetClipboardData(CfHdrop);
                if (hDrop != IntPtr.Zero)
                {
                    var count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
                    if (count > 0)
                    {
                        var take = (int)Math.Min(count, (uint)MaxClipboardFiles);
                        var files = new List<string>(take);
                        long totalBytes = 0;
                        for (uint i = 0; i < (uint)take; i++)
                        {
                            var chars = DragQueryFileW(hDrop, i, null, 0);
                            if (chars == 0 || chars > 32767) continue;
                            var sb = new StringBuilder((int)chars + 1);
                            if (DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity) == 0) continue;
                            var path = sb.ToString();
                            if (Directory.Exists(path) || !File.Exists(path)) continue;
                            try
                            {
                                var len = new FileInfo(path).Length;
                                if (RemoteFlow.Core.Sessions.ClipboardFileSender.IsIgnoredClipboardPlaceholderPath(path, len))
                                    continue;
                                if (len < 0 || totalBytes + len > MaxClipboardFilesTotalBytes) continue;
                                totalBytes += len;
                                files.Add(path);
                            }
                            catch { }
                        }
                        if (files.Count > 0)
                            return (true, null, null, files);
                    }
                }
                // 剪贴板已包含 CF_HDROP（例如纯文件夹或第三方远控占位文件）：直接结束，不回落误读纯文本。
                return (true, null, null, null);
            }

            // 1. 优先读取 Unicode 文本
            if (IsClipboardFormatAvailable(CfUnicodeText))
            {
                var hData = GetClipboardData(CfUnicodeText);
                if (hData != IntPtr.Zero)
                {
                    var ptr = GlobalLock(hData);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            var text = Marshal.PtrToStringUni(ptr);
                            if (!string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes)
                                return (true, text, null, null);
                        }
                        finally { GlobalUnlock(hData); }
                    }
                }
            }

            // 2. 尝试直接读取原生 PNG 格式
            if (CfPng != 0 && IsClipboardFormatAvailable(CfPng))
            {
                var hPng = GetClipboardData(CfPng);
                if (hPng != IntPtr.Zero)
                {
                    var size = (int)Math.Min((ulong)MaxImageBytes + 1, (ulong)GlobalSize(hPng));
                    if (size is > 32 and <= MaxImageBytes)
                    {
                        var ptr = GlobalLock(hPng);
                        if (ptr != IntPtr.Zero)
                        {
                            try
                            {
                                var bytes = new byte[size];
                                Marshal.Copy(ptr, bytes, 0, size);
                                return (true, null, bytes, null);
                            }
                            finally { GlobalUnlock(hPng); }
                        }
                    }
                }
            }

            // 3. 回退读取 CF_DIB (24/32-bit BI_RGB) 并编码为无损 PNG
            if (IsClipboardFormatAvailable(CfDib))
            {
                var hDib = GetClipboardData(CfDib);
                if (hDib != IntPtr.Zero)
                {
                    var dibSize = (long)GlobalSize(hDib);
                    if (dibSize is >= 40 and <= 32 * 1024 * 1024)
                    {
                        var ptr = GlobalLock(hDib);
                        if (ptr != IntPtr.Zero)
                        {
                            try
                            {
                                var png = TryConvertDibToPng(ptr, (int)dibSize);
                                if (png is { Length: > 32 and <= MaxImageBytes })
                                    return (true, null, png, null);
                            }
                            finally { GlobalUnlock(hDib); }
                        }
                    }
                }
            }

            return (true, null, null, null);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryWriteText(string text, out uint newSeq)
    {
        newSeq = GetClipboardSequenceNumber();
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > MaxTextBytes) return false;

        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        if (!TryOpenClipboardWithRetry()) return false;
        try
        {
            EmptyClipboard();
            var hMem = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
            if (hMem == IntPtr.Zero) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            GlobalUnlock(hMem);
            if (SetClipboardData(CfUnicodeText, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
            newSeq = GetClipboardSequenceNumber();
        }
    }

    public static bool TryWriteImagePng(byte[] pngBytes, out uint newSeq)
    {
        newSeq = GetClipboardSequenceNumber();
        if (pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > MaxImageBytes || CfPng == 0)
            return false;

        if (!TryOpenClipboardWithRetry()) return false;
        try
        {
            EmptyClipboard();
            var hMem = GlobalAlloc(GmemMoveable, (UIntPtr)pngBytes.Length);
            if (hMem == IntPtr.Zero) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            Marshal.Copy(pngBytes, 0, ptr, pngBytes.Length);
            GlobalUnlock(hMem);
            if (SetClipboardData(CfPng, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
            newSeq = GetClipboardSequenceNumber();
        }
    }

    private static byte[]? TryConvertDibToPng(IntPtr dibPtr, int dibSize)
    {
        var headerSize = Marshal.ReadInt32(dibPtr, 0);
        if (headerSize < 40 || headerSize > dibSize) return null;
        var width = Marshal.ReadInt32(dibPtr, 4);
        var rawHeight = Marshal.ReadInt32(dibPtr, 8);
        var height = Math.Abs(rawHeight);
        var bpp = Marshal.ReadInt16(dibPtr, 14);
        var compression = Marshal.ReadInt32(dibPtr, 16);
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096) return null;
        if (bpp is not (24 or 32) || (compression != 0 && compression != 3)) return null;

        var maskBytes = (compression == 3 && headerSize == 40) ? 12 : 0;
        var pixelOffset = headerSize + maskBytes;
        var srcStride = ((width * bpp + 31) / 32) * 4;
        if (pixelOffset + (long)srcStride * height > dibSize) return null;

        var topDown = rawHeight < 0;
        var dstStride = width * 4;
        var bgra = new byte[dstStride * height];
        var srcRow = new byte[srcStride];
        for (int y = 0; y < height; y++)
        {
            var srcY = topDown ? y : (height - 1 - y);
            Marshal.Copy(IntPtr.Add(dibPtr, pixelOffset + srcY * srcStride), srcRow, 0, srcStride);
            var dstOff = y * dstStride;
            if (bpp == 32)
            {
                Buffer.BlockCopy(srcRow, 0, bgra, dstOff, dstStride);
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    bgra[dstOff + x * 4 + 0] = srcRow[x * 3 + 0];
                    bgra[dstOff + x * 4 + 1] = srcRow[x * 3 + 1];
                    bgra[dstOff + x * 4 + 2] = srcRow[x * 3 + 2];
                    bgra[dstOff + x * 4 + 3] = 255;
                }
            }
        }

        return LosslessPatchEncoder.EncodeTilePng(bgra, dstStride, 0, 0, width, height);
    }

    public static bool TryWriteFileDropList(IReadOnlyList<string> paths, out uint newSeq)
    {
        newSeq = GetClipboardSequenceNumber();
        var valid = new List<string>(Math.Min(paths.Count, MaxClipboardFiles));
        foreach (var p in paths)
        {
            if (valid.Count >= MaxClipboardFiles) break;
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                valid.Add(p);
        }
        if (valid.Count == 0) return false;

        var payloadSb = new StringBuilder();
        foreach (var p in valid)
        {
            payloadSb.Append(p).Append('\0');
        }
        payloadSb.Append('\0');
        var pathBytes = Encoding.Unicode.GetBytes(payloadSb.ToString());
        const int dropFilesHeaderBytes = 20;
        var totalBytes = dropFilesHeaderBytes + pathBytes.Length;

        if (!TryOpenClipboardWithRetry()) return false;
        try
        {
            EmptyClipboard();
            var hMem = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)totalBytes);
            if (hMem == IntPtr.Zero) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            Marshal.WriteInt32(ptr, 0, dropFilesHeaderBytes); // pFiles
            Marshal.WriteInt32(ptr, 4, 0);                    // pt.x
            Marshal.WriteInt32(ptr, 8, 0);                    // pt.y
            Marshal.WriteInt32(ptr, 12, 0);                   // fNC
            Marshal.WriteInt32(ptr, 16, 1);                   // fWide = TRUE (UTF-16LE)
            Marshal.Copy(pathBytes, 0, IntPtr.Add(ptr, dropFilesHeaderBytes), pathBytes.Length);
            GlobalUnlock(hMem);
            if (SetClipboardData(CfHdrop, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            // 显式写入 Preferred DropEffect = DROPEFFECT_COPY (1)，防止同盘粘贴时资源管理器把暂存文件「移动」走导致二次粘贴失败。
            if (CfPreferredDropEffect != 0)
            {
                var hEffect = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)4);
                if (hEffect != IntPtr.Zero)
                {
                    var effPtr = GlobalLock(hEffect);
                    if (effPtr != IntPtr.Zero)
                    {
                        Marshal.WriteInt32(effPtr, 0, 1); // DROPEFFECT_COPY
                        GlobalUnlock(hEffect);
                        if (SetClipboardData(CfPreferredDropEffect, hEffect) == IntPtr.Zero)
                            GlobalFree(hEffect);
                    }
                    else
                    {
                        GlobalFree(hEffect);
                    }
                }
            }
            return true;
        }
        finally
        {
            CloseClipboard();
            newSeq = GetClipboardSequenceNumber();
        }
    }

    public static string ComputeFilesDigest(IReadOnlyList<string> paths)
        => RemoteFlow.Core.Sessions.ClipboardFileSender.ComputeFilesDigest(
            RemoteFlow.Core.Sessions.ClipboardFileSender.FilterRegularFiles(paths));

    /// <summary>
    /// 在 Session 0（LocalSystem 服务）下解析当前登录控制台用户的 Profile 目录，确保桌面拖拽与剪贴板暂存文件落到真实用户目录下且用户可读。
    /// </summary>
    public static string ResolveInteractiveUserProfileDir()
    {
        try
        {
            var sessionId = WTSGetActiveConsoleSessionId();
            if (sessionId != 0xFFFFFFFFu && WTSQueryUserToken(sessionId, out var hToken))
            {
                try
                {
                    uint size = 512;
                    var sb = new StringBuilder((int)size);
                    if (GetUserProfileDirectoryW(hToken, sb, ref size))
                    {
                        var dir = sb.ToString();
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                            return dir;
                    }
                }
                finally { CloseHandle(hToken); }
            }
        }
        catch { }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public static string ResolveClipboardStagingRoot()
    {
        var profile = ResolveInteractiveUserProfileDir();
        var tempDir = Path.Combine(profile, "AppData", "Local", "Temp");
        if (!Directory.Exists(tempDir)) tempDir = Path.GetTempPath();
        return Path.Combine(tempDir, "RemoteFlowClipboard");
    }

    public static string ComputeDigest(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string ComputeDigest(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserProfileDirectoryW(IntPtr hToken, StringBuilder lpProfileDir, ref uint lpcchSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}

/// <summary>
/// 会话内拖拽传文件被控端安全落盘器：严格净化文件名（禁止路径穿越）、自动避让重名、单文件上限 2 GB、断连自动清理未完成临时文件。
/// </summary>
internal sealed class WinStreamHostFileReceiver : IDisposable
{
    public const long MaxFileSizeBytes = 2L * 1024 * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Dictionary<string, ActiveUpload> _uploads = new(StringComparer.Ordinal);

    private sealed class ActiveUpload(string tempPath, string finalPath, string savedName, long expectedSize, FileStream stream)
    {
        public string TempPath { get; } = tempPath;
        public string FinalPath { get; } = finalPath;
        public string SavedName { get; } = savedName;
        public long ExpectedSize { get; } = expectedSize;
        public FileStream Stream { get; } = stream;
        public long WrittenBytes { get; set; }
    }

    public (bool Ok, string Message) Begin(string id, string rawFileName, long expectedSize)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64)
            return (false, "无效的传输标识。");
        if (expectedSize < 0 || expectedSize > MaxFileSizeBytes)
            return (false, $"文件大小超出单文件上限（{MaxFileSizeBytes / (1024 * 1024)} MB）。");

        var safeName = SanitizeFileName(rawFileName);
        if (string.IsNullOrEmpty(safeName))
            return (false, "文件名不合法。");

        var interactiveProfile = WinStreamHostClipboard.ResolveInteractiveUserProfileDir();
        var desktopDir = Path.Combine(interactiveProfile, "Desktop");
        if (!Directory.Exists(desktopDir))
        {
            desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktopDir) || !Directory.Exists(desktopDir))
                desktopDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
        }
        Directory.CreateDirectory(desktopDir);

        var (finalPath, uniqueName) = ResolveUniquePath(desktopDir, safeName);
        var tempPath = finalPath + ".rfpart";

        lock (_lock)
        {
            if (_uploads.Count >= 4)
                return (false, "并发传输文件数过多，请稍后重试。");
            var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
            _uploads[id] = new ActiveUpload(tempPath, finalPath, uniqueName, expectedSize, fs);
        }
        return (true, uniqueName);
    }

    public bool AppendChunk(string id, string base64Data, out string? error)
    {
        error = null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64Data); }
        catch { error = "文件数据块编码损坏。"; return false; }

        lock (_lock)
        {
            if (!_uploads.TryGetValue(id, out var up))
            {
                error = "未找到对应的文件传输上下文。";
                return false;
            }
            if (up.WrittenBytes + bytes.Length > MaxFileSizeBytes)
            {
                AbortLocked(id);
                error = "接收字节超出上限。";
                return false;
            }
            up.Stream.Write(bytes, 0, bytes.Length);
            up.WrittenBytes += bytes.Length;
            return true;
        }
    }

    public (bool Ok, string SavedName, string Message) Complete(string id)
    {
        ActiveUpload? up;
        lock (_lock)
        {
            if (!_uploads.Remove(id, out up))
                return (false, string.Empty, "传输会话不存在。");
        }
        try
        {
            up.Stream.Flush();
            up.Stream.Dispose();
            if (File.Exists(up.FinalPath)) File.Delete(up.FinalPath);
            File.Move(up.TempPath, up.FinalPath);
            return (true, up.SavedName, $"已保存到桌面：{up.SavedName}");
        }
        catch (Exception ex)
        {
            try { File.Delete(up.TempPath); } catch { }
            return (false, up.SavedName, $"保存文件失败：{ex.Message}");
        }
    }

    private void AbortLocked(string id)
    {
        if (_uploads.Remove(id, out var up))
        {
            try { up.Stream.Dispose(); } catch { }
            try { File.Delete(up.TempPath); } catch { }
        }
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

    private static (string FullPath, string Name) ResolveUniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return (candidate, fileName);

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i <= 999; i++)
        {
            var nextName = $"{stem} ({i}){ext}";
            var nextPath = Path.Combine(dir, nextName);
            if (!File.Exists(nextPath)) return (nextPath, nextName);
        }
        var fallback = $"{stem}-{Guid.NewGuid().ToString("N")[..6]}{ext}";
        return (Path.Combine(dir, fallback), fallback);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var up in _uploads.Values)
            {
                try { up.Stream.Dispose(); } catch { }
                try { File.Delete(up.TempPath); } catch { }
            }
            _uploads.Clear();
        }
    }
}
