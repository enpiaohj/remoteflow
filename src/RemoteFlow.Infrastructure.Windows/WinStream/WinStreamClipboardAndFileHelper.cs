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

    private const uint CfUnicodeText = 13;
    private const uint CfDib = 8;
    private const uint GmemMoveable = 0x0002;
    private static readonly uint CfPng = RegisterClipboardFormatW("PNG");

    public static uint GetSequenceNumber() => GetClipboardSequenceNumber();

    /// <summary>读取当前剪贴板文本（≤256KB）或图片 PNG（≤2MB，支持原生 PNG 与 CF_DIB 转 PNG）。</summary>
    public static (string? Text, byte[]? ImagePng) TryReadClipboard()
    {
        if (!OpenClipboard(IntPtr.Zero)) return (null, null);
        try
        {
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
                                return (text, null);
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
                                return (null, bytes);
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
                                    return (null, png);
                            }
                            finally { GlobalUnlock(hDib); }
                        }
                    }
                }
            }

            return (null, null);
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
        if (!OpenClipboard(IntPtr.Zero)) return false;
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

        if (!OpenClipboard(IntPtr.Zero)) return false;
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

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}

/// <summary>
/// 会话内拖拽传文件被控端安全落盘器：严格净化文件名（禁止路径穿越）、自动避让重名、单文件上限 200 MB、断连自动清理未完成临时文件。
/// </summary>
internal sealed class WinStreamHostFileReceiver : IDisposable
{
    public const long MaxFileSizeBytes = 200L * 1024 * 1024;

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

        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktopDir) || !Directory.Exists(desktopDir))
            desktopDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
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
