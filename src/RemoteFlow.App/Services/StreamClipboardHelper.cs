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
    private bool _hasPendingLargeLocalFiles;

    /// <summary>
    /// 构造时立即记录当前本机剪贴板序列号基线：
    /// 新建或重连会话时绝不把「连接前剪贴板里残留的旧文件（如刚下载的 200 MB 安装包）」误判为新复制而自动反传远端；
    /// 仅同步连接后新产生的内容，或在用户显式按 Ctrl+V / Cmd+V（force=true）时按需推送。
    /// </summary>
    public StreamClipboardSyncTracker()
    {
        CaptureBaseline();
    }

    public void CaptureBaseline()
    {
        _lastObservedSeq = GetClipboardSequenceNumber();
        _hasObservedSeq = true;
        _hasPendingLargeLocalFiles = false;
    }

    private const uint CfHdrop = 15;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private static readonly uint CfPreferredDropEffect = RegisterClipboardFormatW("Preferred DropEffect");

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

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
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (ClipboardText.TryCopy(text))
            {
                _lastSyncedDigest = digest;
                var seq = GetClipboardSequenceNumber();
                _lastObservedSeq = seq;
                _hasObservedSeq = true;
                RecordSharedRemoteApply(seq, digest);
                return;
            }
            if (attempt < 4) Thread.Sleep(20);
        }
    }

    public void ApplyRemoteImagePng(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > MaxImageBytes) return;
        var digest = "I:" + ComputeDigest(pngBytes);
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return;
            var frame = decoder.Frames[0];
            frame.Freeze();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetImage(frame);
                    _lastSyncedDigest = digest;
                    var seq = GetClipboardSequenceNumber();
                    _lastObservedSeq = seq;
                    _hasObservedSeq = true;
                    RecordSharedRemoteApply(seq, digest);
                    return;
                }
                catch
                {
                    if (attempt < 4) Thread.Sleep(20);
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 使用原生 Win32 <c>CF_HDROP</c> + <c>Preferred DropEffect (DROPEFFECT_COPY)</c> 写入本机剪贴板（带 10 次重试），
    /// 彻底规避 WPF OLE <c>CLIPBRD_E_CANT_OPEN</c> 偶发失败被静默吞掉导致粘贴出旧文件的问题。
    /// </summary>
    public bool ApplyRemoteFiles(IReadOnlyList<string> stagedPaths)
    {
        var files = ClipboardFileSender.FilterRegularFiles(stagedPaths);
        if (files.Count == 0) return false;
        var digest = ClipboardFileSender.ComputeFilesDigest(files);
        if (!TryWriteWin32FileDropList(files.Select(f => f.FullName).ToList(), out var seq))
            return false;

        _lastSyncedDigest = digest;
        _lastObservedSeq = seq;
        _hasObservedSeq = true;
        RecordSharedRemoteApply(seq, digest);
        return true;
    }

    private static bool TryWriteWin32FileDropList(IReadOnlyList<string> paths, out uint newSeq)
    {
        newSeq = GetClipboardSequenceNumber();
        if (paths.Count == 0) return false;

        var payloadSb = new StringBuilder();
        foreach (var p in paths) payloadSb.Append(p).Append('\0');
        payloadSb.Append('\0');
        var pathBytes = Encoding.Unicode.GetBytes(payloadSb.ToString());
        const int dropFilesHeaderBytes = 20;
        var totalBytes = dropFilesHeaderBytes + pathBytes.Length;

        var opened = false;
        for (int i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                opened = true;
                break;
            }
            if (i < 9) Thread.Sleep(25);
        }
        if (!opened) return false;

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

    /// <summary>
    /// 原生 Win32 读取 <c>CF_HDROP</c> 文件路径列表（带 5 次重试），
    /// 彻底绕过 WPF OLE <c>Clipboard.GetFileDropList()</c> 在剪贴板历史/第三方远控竞争下偶发失败的问题。
    /// </summary>
    private static bool TryReadWin32FileDropList(out bool hasFileDropFormat, out List<string> paths)
    {
        hasFileDropFormat = false;
        paths = [];
        if (!IsClipboardFormatAvailable(CfHdrop))
            return true;

        var opened = false;
        for (int i = 0; i < 5; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                opened = true;
                break;
            }
            if (i < 4) Thread.Sleep(15);
        }
        if (!opened) return false;

        try
        {
            if (!IsClipboardFormatAvailable(CfHdrop))
                return true;
            hasFileDropFormat = true;
            var hDrop = GetClipboardData(CfHdrop);
            if (hDrop == IntPtr.Zero) return true;
            var count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
            var take = (int)Math.Min(count, (uint)ClipboardFileBatchReceiver.MaxFilesPerBatch);
            if (take <= 0) return true;
            paths = new List<string>(take);
            for (uint i = 0; i < (uint)take; i++)
            {
                var chars = DragQueryFileW(hDrop, i, null, 0);
                if (chars == 0 || chars > 32767) continue;
                var sb = new StringBuilder((int)chars + 1);
                if (DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity) > 0)
                    paths.Add(sb.ToString());
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>检查本机剪贴板是否有新内容（相对上次同步摘要），有则返回待推送的文件、文本或 PNG 字节。</summary>
    public (string? Text, byte[]? ImagePng, IReadOnlyList<string>? FilePaths) TryTakeLocalUpdate(bool force = false, bool isForegroundActive = true)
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
            _hasPendingLargeLocalFiles = false;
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
            _hasPendingLargeLocalFiles = false;
            return (null, null, null);
        }

        if (!force && _hasObservedSeq && curSeq == _lastObservedSeq)
        {
            // 若此前本机在后台复制了 >20 MB 大文件并暂缓上传，现在用户切回 RemoteFlow 前台则立即放行上传。
            if (!(_hasPendingLargeLocalFiles && isForegroundActive))
                return (null, null, null);
        }

        try
        {
            // 1. 优先使用原生 Win32 CF_HDROP 读取文件列表（资源管理器 Ctrl+C 文件）
            if (!TryReadWin32FileDropList(out var hasFileDrop, out var rawPaths))
            {
                // 剪贴板短暂被其他程序占用：不推进 _lastObservedSeq，待事件或下次兜底自动重试。
                return (null, null, null);
            }
            if (hasFileDrop)
            {
                var regularFiles = ClipboardFileSender.FilterRegularFiles(rawPaths);
                if (!force && regularFiles.Count > 0 && regularFiles.All(f => ClipboardFileSender.IsRemoteFlowStagingPath(f.FullName)))
                {
                    // 来自 RemoteFlow 自身剪贴板接收暂存目录的文件：重启/重连后绝不自动反传回远端（仅在用户主动按粘贴 force=true 时允许跨会话转发）。
                    _lastObservedSeq = curSeq;
                    _hasObservedSeq = true;
                    _hasPendingLargeLocalFiles = false;
                    return (null, null, null);
                }

                if (regularFiles.Count > 0)
                {
                    var totalBytes = ClipboardFileSender.ComputeTotalBytes(regularFiles);
                    if (!force && !isForegroundActive && totalBytes > ClipboardFileSender.LargeFileThresholdBytes)
                    {
                        // 用户正在本机其他软件操作大文件（>20 MB）且 RemoteFlow 在后台：暂缓上传，等窗口切回前台或按粘贴时再高速传输。
                        _lastObservedSeq = curSeq;
                        _hasObservedSeq = true;
                        _hasPendingLargeLocalFiles = true;
                        return (null, null, null);
                    }

                    _lastObservedSeq = curSeq;
                    _hasObservedSeq = true;
                    _hasPendingLargeLocalFiles = false;
                    var digest = ClipboardFileSender.ComputeFilesDigest(regularFiles);
                    if (!string.Equals(digest, _lastSyncedDigest, StringComparison.Ordinal))
                    {
                        _lastSyncedDigest = digest;
                        return (null, null, regularFiles.Select(f => f.FullName).ToList());
                    }
                }
                else
                {
                    _lastObservedSeq = curSeq;
                    _hasObservedSeq = true;
                    _hasPendingLargeLocalFiles = false;
                }
                // 剪贴板包含 FileDropList（即使全是文件夹或第三方占位文件）：绝不回落误读纯文本！
                return (null, null, null);
            }
            _hasPendingLargeLocalFiles = false;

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
