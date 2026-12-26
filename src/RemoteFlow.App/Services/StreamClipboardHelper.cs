using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using RemoteFlow.App.Views;

namespace RemoteFlow.App.Services;

/// <summary>
/// 高速画面（WinStream / MacStream）共用的本机 WPF 剪贴板双向同步助手：
/// • 支持 UTF-8 文本（≤256KB）与截图 PNG 图片（≤2MB）；
/// • 通过 SHA-256 摘要防回环（收到远端剪贴板写入本机后，不会再反射回远端）。
/// </summary>
internal sealed class StreamClipboardSyncTracker
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 2 * 1024 * 1024;

    private string? _lastSyncedDigest;

    public void ApplyRemoteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _lastSyncedDigest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
        try { ClipboardText.TryCopy(text); } catch { }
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
            }
        }
        catch { }
    }

    /// <summary>检查本机剪贴板是否有新内容（相对上次同步摘要），有则返回待推送的文本或 PNG 字节。</summary>
    public (string? Text, byte[]? ImagePng) TryTakeLocalUpdate()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes)
                {
                    var digest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (text, null);
                    }
                    return (null, null);
                }
            }

            if (Clipboard.ContainsImage())
            {
                var bmp = Clipboard.GetImage();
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
                            return (null, bytes);
                        }
                    }
                }
            }
        }
        catch { }
        return (null, null);
    }

    private static string ComputeDigest(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));
}
