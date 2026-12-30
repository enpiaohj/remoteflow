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
/// • 通过「进程级远端来源会话标记 + 稳定内容 SHA-256 摘要」彻底防双高速会话冲突：
///   1）会话 A（如 MacMini）同步到本机剪贴板的内容，切换到会话 B（如 Windows）浏览时绝不自动反射轰炸给 B；
///   2）仅当用户在 B 中主动按 Ctrl+V / Cmd+V（force=true）或用户在本机新复制内容时，才按需推送给 B；
///   3）在源会话 A 内按 Ctrl+V / Cmd+V 时识别来源为自己，绝不把本机暂存副本反向传回覆盖源机剪贴板。
/// </summary>
internal sealed class StreamClipboardSyncTracker
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 2 * 1024 * 1024;

    private static readonly object SharedLock = new();
    private static uint _sharedRemoteAppliedSeq;
    private static bool _hasSharedRemoteAppliedSeq;
    private static string? _sharedRemoteAppliedDigest;
    private static Guid _sharedRemoteSourceOwner;

    private readonly Guid _ownerId = Guid.NewGuid();
    private string? _lastSyncedDigest;
    private uint _lastObservedSeq;
    private bool _hasObservedSeq;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private void RecordSharedRemoteApply(uint seq, string digest)
    {
        lock (SharedLock)
        {
            _sharedRemoteAppliedSeq = seq;
            _hasSharedRemoteAppliedSeq = true;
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
            ClipboardText.TryCopy(text);
            var seq = GetClipboardSequenceNumber();
            _lastObservedSeq = seq;
            _hasObservedSeq = true;
            RecordSharedRemoteApply(seq, digest);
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
            using var ms = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                frame.Freeze();
                Clipboard.SetImage(frame);
                var seq = GetClipboardSequenceNumber();
                _lastObservedSeq = seq;
                _hasObservedSeq = true;
                RecordSharedRemoteApply(seq, digest);
            }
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
            var dataObj = new DataObject();
            var sc = new StringCollection();
            foreach (var f in files) sc.Add(f.FullName);
            dataObj.SetFileDropList(sc);
            // 显式标记 DROPEFFECT_COPY (1)，确保从 Temp\RemoteFlowClipboard 粘贴到同盘目录时始终执行复制而非移动。
            var dropEffect = new MemoryStream(BitConverter.GetBytes(1));
            dataObj.SetData("Preferred DropEffect", dropEffect);
            Clipboard.SetDataObject(dataObj, copy: true);
            var seq = GetClipboardSequenceNumber();
            _lastObservedSeq = seq;
            _hasObservedSeq = true;
            RecordSharedRemoteApply(seq, digest);
        }
        catch { }
    }

    /// <summary>当文件同步因网络异常或中途取消未完成时，撤销上次已记摘要，允许用户下次按 Ctrl+V / Cmd+V 重试。</summary>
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

    /// <summary>检查本机剪贴板是否有新内容（相对上次同步摘要），有则返回待推送的文件、文本或 PNG 字节。</summary>
    public (string? Text, byte[]? ImagePng, IReadOnlyList<string>? FilePaths) TryTakeLocalUpdate(bool force = false)
    {
        var curSeq = GetClipboardSequenceNumber();

        bool isFromAnyRemote;
        bool isFromSelfRemote;
        string? sharedDigest;
        lock (SharedLock)
        {
            isFromAnyRemote = _hasSharedRemoteAppliedSeq && curSeq == _sharedRemoteAppliedSeq;
            isFromSelfRemote = isFromAnyRemote && _sharedRemoteSourceOwner == _ownerId;
            sharedDigest = _sharedRemoteAppliedDigest;
        }

        // 本机剪贴板里的内容正是当前会话自己刚从远端同步下来的：即使按下 Ctrl+V / Cmd+V (force=true) 也绝不反射回传覆盖源机！
        if (isFromSelfRemote)
        {
            _lastObservedSeq = curSeq;
            _hasObservedSeq = true;
            if (!string.IsNullOrEmpty(sharedDigest)) _lastSyncedDigest = sharedDigest;
            return (null, null, null);
        }

        // 非主动粘贴（定时轮询 / 切换标签页获焦）时，若剪贴板内容是另一个远端会话同步下来的，绝不自动反手轰炸给当前会话，
        // 避免同时开 Windows + MacMini 两个高速标签时在一端复制文件自动触发另一端文件上传冲突！
        // （当用户切到另一端并主动按 Ctrl+V / Cmd+V 时 force=true，将精准按需同步一次。）
        if (!force && isFromAnyRemote)
        {
            _lastObservedSeq = curSeq;
            _hasObservedSeq = true;
            return (null, null, null);
        }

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
