using System.Security.Cryptography;
using System.Text;
using AppKit;
using Foundation;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 侧高速画面（WinStream / MacStream）共用的本机 <see cref="NSPasteboard"/> 双向同步助手，
/// 对齐 Windows 版 <c>StreamClipboardSyncTracker</c>：
/// <list type="bullet">
///   <item>支持常规文件（≤50 个 / 总计 ≤2GB）、UTF-8 文本（≤256KB）与截图 PNG 图片（≤2MB）；</item>
///   <item>文件优先于纯文本，避免 Finder <c>Cmd+C</c> 复制文件时因附带文件名文本被误判为纯文本同步；</item>
///   <item>通过「进程级远端来源会话标记 + 稳定内容 SHA-256 摘要」防双高速会话反射冲突；</item>
///   <item>支持发送失败/取消时撤销上次同步摘要，允许用户下次按 <c>Cmd+V</c>/<c>Ctrl+V</c> 重试。</item>
/// </list>
/// </summary>
internal sealed class StreamClipboardSyncTracker
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 2 * 1024 * 1024;
    internal const string PasteboardTypeFileUrl = "public.file-url";
    private const string PasteboardTypeString = "public.utf8-plain-text";
    private const string PasteboardTypePng = "public.png";
    private const string PasteboardTypeTiff = "public.tiff";

    private static readonly object SharedLock = new();
    private static nint _sharedRemoteAppliedCount;
    private static bool _hasSharedRemoteAppliedCount;
    private static string? _sharedRemoteAppliedDigest;
    private static Guid _sharedRemoteSourceOwner;

    private readonly Guid _ownerId = Guid.NewGuid();
    private string? _lastSyncedDigest;
    private nint _lastObservedCount = -1;
    private bool _hasObservedCount;

    private void RecordSharedRemoteApply(nint changeCount, string digest)
    {
        lock (SharedLock)
        {
            _sharedRemoteAppliedCount = changeCount;
            _hasSharedRemoteAppliedCount = true;
            _sharedRemoteAppliedDigest = digest;
            _sharedRemoteSourceOwner = _ownerId;
        }
    }

    public void ApplyRemoteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var digest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
        _lastSyncedDigest = digest;
        try
        {
            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            pb.WriteObjects([(NSString)text]);
            var count = pb.ChangeCount;
            _lastObservedCount = count;
            _hasObservedCount = true;
            RecordSharedRemoteApply(count, digest);
        }
        catch { }
    }

    public void ApplyRemoteImagePng(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > MaxImageBytes) return;
        var digest = "I:" + ComputeDigest(pngBytes);
        _lastSyncedDigest = digest;
        try
        {
            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            using var data = NSData.FromArray(pngBytes);
            pb.SetDataForType(data, PasteboardTypePng);
            var count = pb.ChangeCount;
            _lastObservedCount = count;
            _hasObservedCount = true;
            RecordSharedRemoteApply(count, digest);
        }
        catch { }
    }

    public void ApplyRemoteFiles(IReadOnlyList<string> stagedPaths)
    {
        var files = ClipboardFileSender.FilterRegularFiles(stagedPaths);
        if (files.Count == 0) return;
        var digest = ClipboardFileSender.ComputeFilesDigest(files);
        _lastSyncedDigest = digest;
        try
        {
            var urls = new INSPasteboardWriting[files.Count];
            for (int i = 0; i < files.Count; i++)
                urls[i] = NSUrl.FromFilename(files[i].FullName);

            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            pb.WriteObjects(urls);
            var count = pb.ChangeCount;
            _lastObservedCount = count;
            _hasObservedCount = true;
            RecordSharedRemoteApply(count, digest);
        }
        catch { }
    }

    /// <summary>当文件同步因异常或取消未完成时，撤销上次已记摘要，允许下次粘贴重试。</summary>
    public void InvalidateLastSyncedFiles(IReadOnlyList<string> filePaths)
    {
        try
        {
            var files = ClipboardFileSender.FilterRegularFiles(filePaths);
            if (files.Count == 0) return;
            var digest = ClipboardFileSender.ComputeFilesDigest(files);
            if (string.Equals(_lastSyncedDigest, digest, StringComparison.Ordinal))
                _lastSyncedDigest = null;
        }
        catch { }
    }

    /// <summary>检查本机剪贴板是否有新内容（文件优先，其次文本与 PNG 图片）。</summary>
    public (string? Text, byte[]? ImagePng, IReadOnlyList<string>? FilePaths) TryTakeLocalUpdate(bool force = false)
    {
        var pb = NSPasteboard.GeneralPasteboard;
        var curCount = pb.ChangeCount;

        bool isFromAnyRemote;
        bool isFromSelfRemote;
        string? sharedDigest;
        lock (SharedLock)
        {
            isFromAnyRemote = _hasSharedRemoteAppliedCount && curCount == _sharedRemoteAppliedCount;
            isFromSelfRemote = isFromAnyRemote && _sharedRemoteSourceOwner == _ownerId;
            sharedDigest = _sharedRemoteAppliedDigest;
        }

        // 本机剪贴板正是当前会话刚从远端同步下来的内容：即使按 Cmd+V / Ctrl+V (force=true) 也绝不反射回源机。
        if (isFromSelfRemote)
        {
            _lastObservedCount = curCount;
            _hasObservedCount = true;
            if (!string.IsNullOrEmpty(sharedDigest)) _lastSyncedDigest = sharedDigest;
            return (null, null, null);
        }

        // 非主动粘贴时，若剪贴板来自另一远端高速会话，绝不在后台轮询里自动广播。
        if (!force && isFromAnyRemote)
        {
            _lastObservedCount = curCount;
            _hasObservedCount = true;
            return (null, null, null);
        }

        if (!force && _hasObservedCount && curCount == _lastObservedCount)
            return (null, null, null);

        try
        {
            // 1. 优先提取文件 URL 列表（Finder Cmd+C 复制文件时同时会带文件名纯文本，必须优先于纯文本判定！）
            var rawPaths = ExtractFilePaths(pb);
            if (rawPaths.Count > 0)
            {
                _lastObservedCount = curCount;
                _hasObservedCount = true;
                var regularFiles = ClipboardFileSender.FilterRegularFiles(rawPaths);
                if (regularFiles.Count > 0)
                {
                    var digest = ClipboardFileSender.ComputeFilesDigest(regularFiles);
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (null, null, regularFiles.Select(f => f.FullName).ToList());
                    }
                }
                // 剪贴板包含文件 URL（即使全是文件夹被过滤）时，绝不回落读取 Finder 附带的文件名文本！
                return (null, null, null);
            }

            // 2. 纯文本（≤256KB）
            var text = pb.GetStringForType(PasteboardTypeString);
            if (!string.IsNullOrEmpty(text))
            {
                _lastObservedCount = curCount;
                _hasObservedCount = true;
                if (Encoding.UTF8.GetByteCount(text) <= MaxTextBytes)
                {
                    var digest = "T:" + ComputeDigest(Encoding.UTF8.GetBytes(text));
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (text, null, null);
                    }
                }
                return (null, null, null);
            }

            // 3. 图片（PNG 或 TIFF 转无损 PNG，≤2MB）
            var png = ExtractPng(pb);
            if (png is { Length: > 32 and <= MaxImageBytes })
            {
                _lastObservedCount = curCount;
                _hasObservedCount = true;
                var digest = "I:" + ComputeDigest(png);
                if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                {
                    _lastSyncedDigest = digest;
                    return (null, png, null);
                }
                return (null, null, null);
            }

            _lastObservedCount = curCount;
            _hasObservedCount = true;
        }
        catch { }

        return (null, null, null);
    }

    internal static List<string> ExtractFilePaths(NSPasteboard pb)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (pb.PasteboardItems is { Length: > 0 } items)
        {
            foreach (var item in items)
            {
                var rawUrl = item.GetStringForType(PasteboardTypeFileUrl);
                if (string.IsNullOrWhiteSpace(rawUrl)) continue;
                using var url = NSUrl.FromString(rawUrl);
                var resolved = url?.FilePathUrl?.Path ?? url?.Path;
                if (!string.IsNullOrWhiteSpace(resolved) && seen.Add(resolved))
                    result.Add(resolved);
            }
        }

        if (result.Count == 0 && pb.GetPropertyListForType("NSFilenamesPboardType") is NSArray legacy)
        {
            for (nuint i = 0; i < legacy.Count; i++)
            {
                var path = legacy.GetItem<NSString>(i)?.ToString();
                if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                    result.Add(path);
            }
        }

        return result;
    }

    private static byte[]? ExtractPng(NSPasteboard pb)
    {
        using var pngData = pb.GetDataForType(PasteboardTypePng);
        if (pngData is not null && pngData.Length is > 32 and <= MaxImageBytes)
            return pngData.ToArray();

        using var tiffData = pb.GetDataForType(PasteboardTypeTiff);
        if (tiffData is not null && tiffData.Length > 32)
        {
            using var rep = NSBitmapImageRep.ImageRepFromData(tiffData) as NSBitmapImageRep;
            using var converted = rep?.RepresentationUsingTypeProperties(NSBitmapImageFileType.Png, new NSDictionary());
            if (converted is not null && converted.Length is > 32 and <= MaxImageBytes)
                return converted.ToArray();
        }

        return null;
    }

    private static string ComputeDigest(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));
}
