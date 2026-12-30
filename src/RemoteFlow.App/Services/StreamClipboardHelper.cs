using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using RemoteFlow.App.Views;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.App.Services;

/// <summary>
/// 高速画面（WinStream / MacStream）共用的本机 WPF 剪贴板双向同步助手：
/// • 支持常规文件（最多 50 个 / 总计 ≤2GB）、UTF-8 文本（≤256KB）与截图 PNG 图片（≤2MB）；
/// • 先比对 Win32 GetClipboardSequenceNumber() 实现近零开销 250ms 实时轮询；
/// • 通过 SHA-256 摘要防回环（收到远端剪贴板写入本机后，不会再反射回远端）。
/// </summary>
internal sealed class StreamClipboardSyncTracker
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 2 * 1024 * 1024;

    private string? _lastSyncedDigest;
    private uint _lastObservedSeq;
    private bool _hasObservedSeq;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public void ApplyRemoteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _lastSyncedDigest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
        try
        {
            ClipboardText.TryCopy(text);
            _lastObservedSeq = GetClipboardSequenceNumber();
            _hasObservedSeq = true;
        }
        catch { }
    }

    public void ApplyRemoteImagePng(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > MaxImageBytes) return;
        _lastSyncedDigest = "I:" + ComputeDigest(pngBytes);
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                frame.Freeze();
                Clipboard.SetImage(frame);
                _lastObservedSeq = GetClipboardSequenceNumber();
                _hasObservedSeq = true;
            }
        }
        catch { }
    }

    public void ApplyRemoteFiles(IReadOnlyList<string> stagedPaths)
    {
        var files = ClipboardFileSender.FilterRegularFiles(stagedPaths);
        if (files.Count == 0) return;
        _lastSyncedDigest = ClipboardFileSender.ComputeFilesDigest(files);
        try
        {
            var sc = new StringCollection();
            foreach (var f in files) sc.Add(f.FullName);
            Clipboard.SetFileDropList(sc);
            _lastObservedSeq = GetClipboardSequenceNumber();
            _hasObservedSeq = true;
        }
        catch { }
    }

    /// <summary>检查本机剪贴板是否有新内容（相对上次同步摘要），有则返回待推送的文件、文本或 PNG 字节。</summary>
    public (string? Text, byte[]? ImagePng, IReadOnlyList<string>? FilePaths) TryTakeLocalUpdate(bool force = false)
    {
        var curSeq = GetClipboardSequenceNumber();
        if (!force && _hasObservedSeq && curSeq == _lastObservedSeq)
            return (null, null, null);

        try
        {
            // 1. 优先检测文件列表（资源管理器 Ctrl+C 文件）
            if (Clipboard.ContainsFileDropList())
            {
                var dropList = Clipboard.GetFileDropList();
                var rawPaths = new List<string>(dropList.Count);
                foreach (var p in dropList)
                {
                    if (!string.IsNullOrWhiteSpace(p)) rawPaths.Add(p);
                }
                var regularFiles = ClipboardFileSender.FilterRegularFiles(rawPaths);
                _lastObservedSeq = curSeq;
                _hasObservedSeq = true;
                if (regularFiles.Count > 0)
                {
                    var digest = ClipboardFileSender.ComputeFilesDigest(regularFiles);
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (null, null, regularFiles.Select(f => f.FullName).ToList());
                    }
                    return (null, null, null);
                }
            }

            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                _lastObservedSeq = curSeq;
                _hasObservedSeq = true;
                if (!string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes)
                {
                    var digest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (text, null, null);
                    }
                    return (null, null, null);
                }
            }

            if (Clipboard.ContainsImage())
            {
                var bmp = Clipboard.GetImage();
                _lastObservedSeq = curSeq;
                _hasObservedSeq = true;
                if (bmp is not null && bmp.PixelWidth > 0 && bmp.PixelHeight > 0
                    && bmp.PixelWidth <= 4096 && bmp.PixelHeight <= 4096)
                {
                    using var ms = new MemoryStream();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    encoder.Save(ms);
                    var bytes = ms.ToArray();
                    if (bytes.Length is > 32 and <= MaxImageBytes)
                    {
                        var digest = "I:" + ComputeDigest(bytes);
                        if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                        {
                            _lastSyncedDigest = digest;
                            return (null, bytes, null);
                        }
                    }
                }
                return (null, null, null);
            }

            _lastObservedSeq = curSeq;
            _hasObservedSeq = true;
        }
        catch
        {
            // 本机剪贴板短暂被占用时不推进 _lastObservedSeq，下次 250ms 轮询自动重试。
        }
        return (null, null, null);
    }

    private static string ComputeDigest(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));
}
