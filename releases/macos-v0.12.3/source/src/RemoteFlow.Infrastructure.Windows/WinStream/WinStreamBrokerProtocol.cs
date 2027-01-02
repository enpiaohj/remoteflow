using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// WinStream 特权控制台服务（LocalSystem）与用户态主进程之间的本机二进制 IPC 协议与共享内存载体。
/// • 仅限本机命名管道（显式拒绝 Network SID，禁止远端网络访问）+ 只读共享内存（最大 4K BGRA32）；
/// • 用于在锁屏、UAC 安全桌面、RDP 断开后的物理控制台锁屏以及管理员窗口场景下提供无阻断采集与键鼠注入。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WinStreamBrokerProtocol
{
    public const string PipeName = "RemoteFlow.WinStreamBroker.v1";
    public const string SharedMemoryName = @"Global\RemoteFlow.WinStreamFrame.v1";

    /// <summary>共享内存容量：最大支持 4096×2160 BGRA32（35.4 MB）+ 64 B 头。</summary>
    public const int MaxFrameBytes = 4096 * 2160 * 4;
    public const int SharedMemoryHeaderBytes = 64;
    public const int SharedMemoryTotalBytes = SharedMemoryHeaderBytes + MaxFrameBytes;

    // Client -> Worker 消息类型
    public const byte MsgStartCapture = 0x01;
    public const byte MsgStopCapture = 0x02;
    public const byte MsgSwitchDisplay = 0x03;
    public const byte MsgInjectRelativeMouse = 0x04;
    public const byte MsgInjectAbsoluteMouse = 0x05;
    public const byte MsgInjectHorizontalWheel = 0x06;
    public const byte MsgInjectKeyboard = 0x07;
    public const byte MsgReleaseAllInputs = 0x08;
    public const byte MsgSendCtrlAltDel = 0x09;
    public const byte MsgFrameAck = 0x0A;
    public const byte MsgActivateVirtualDisplay = 0x0B;
    public const byte MsgDeactivateVirtualDisplay = 0x0C;
    public const byte MsgResizeVirtualDisplay = 0x0D;
    public const byte MsgInjectUnicodeText = 0x0E;
    public const byte MsgWriteClipboardText = 0x0F;
    public const byte MsgWriteClipboardImage = 0x10;
    public const byte MsgWriteClipboardFiles = 0x11;
    public const byte MsgApplyDisplaySettings = 0x12;
    public const byte MsgRestoreDisplaySettings = 0x13;
    public const byte MsgQueryDisplaySettings = 0x14;

    // Worker -> Client 消息类型
    public const byte MsgFrameReady = 0x81;
    public const byte MsgHeartbeat = 0x82;
    public const byte MsgVirtualDisplayResult = 0x83;
    public const byte MsgClipboardTextChanged = 0x84;
    public const byte MsgClipboardImageChanged = 0x85;
    public const byte MsgClipboardFilesChanged = 0x86;
    public const byte MsgDisplaySettingsResult = 0x87;
    public const byte MsgDisplaySettingsCapability = 0x88;

    /// <summary>创建仅限本机的命名管道安全描述符：显式拒绝 Network SID，允许 SYSTEM/管理员完全控制、本机已认证用户读写。</summary>
    public static PipeSecurity CreateLocalOnlyPipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return security;
    }

    public static void WriteFrameHeader(
        Span<byte> buf,
        int width,
        int height,
        int stride,
        int displayCount,
        int activeDisplay,
        bool cursorHidden,
        bool isSecureDesktop,
        int frameSeq)
    {
        buf[0] = MsgFrameReady;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(1, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(5, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(9, 4), stride);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(13, 4), displayCount);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(17, 4), activeDisplay);
        buf[21] = cursorHidden ? (byte)1 : (byte)0;
        buf[22] = isSecureDesktop ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(23, 4), frameSeq);
    }

    public static bool TryReadFrameHeader(
        ReadOnlySpan<byte> buf,
        out int width,
        out int height,
        out int stride,
        out int displayCount,
        out int activeDisplay,
        out bool cursorHidden,
        out bool isSecureDesktop,
        out int frameSeq)
    {
        width = height = stride = displayCount = activeDisplay = frameSeq = 0;
        cursorHidden = isSecureDesktop = false;
        if (buf.Length < 27 || buf[0] != MsgFrameReady) return false;
        width = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(1, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(5, 4));
        stride = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(9, 4));
        displayCount = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(13, 4));
        activeDisplay = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(17, 4));
        cursorHidden = buf[21] != 0;
        isSecureDesktop = buf[22] != 0;
        frameSeq = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(23, 4));
        return width > 0 && height > 0 && stride >= width * 4 && (long)stride * height <= MaxFrameBytes;
    }

    public static byte[] BuildMessage(byte type, ReadOnlySpan<byte> payload = default)
    {
        var msg = new byte[4 + 1 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(0, 4), 1 + payload.Length);
        msg[4] = type;
        if (payload.Length > 0) payload.CopyTo(msg.AsSpan(5));
        return msg;
    }

    public static async ValueTask<byte[]?> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            return null;
        var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len is <= 0 or > (WinStreamHostClipboard.MaxImageBytes + 4096)) return null;
        var body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false))
            return null;
        return body;
    }

    private static async ValueTask<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}

/// <summary>
/// 基于 Win32 <c>CreateFileMappingW</c> + SDDL 的本机零拷贝共享内存段（写端为 SYSTEM Worker，读端为当前用户主进程）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WinStreamSharedMemory : IDisposable
{
    private const uint PageReadWrite = 0x04;
    private const uint FileMapWrite = 0x0002;
    private const uint FileMapRead = 0x0004;
    private const uint SddlRevision1 = 1;

    // 显式拒绝 Network SID（NU），允许 SYSTEM/Admins 全权，允许本机 AuthenticatedUsers 只读。
    private const string SharedMemorySddl = "D:(D;;GA;;;NU)(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";

    private IntPtr _mappingHandle;
    private byte* _viewPtr;
    private bool _disposed;

    public int Capacity { get; }
    public bool IsWritable { get; }

    private WinStreamSharedMemory(IntPtr mappingHandle, byte* viewPtr, int capacity, bool isWritable)
    {
        _mappingHandle = mappingHandle;
        _viewPtr = viewPtr;
        Capacity = capacity;
        IsWritable = isWritable;
    }

    public static WinStreamSharedMemory? CreateWritable(string name = WinStreamBrokerProtocol.SharedMemoryName, int capacity = WinStreamBrokerProtocol.SharedMemoryTotalBytes)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(SharedMemorySddl, SddlRevision1, out sd, IntPtr.Zero))
                return null;

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };

            var handle = CreateFileMappingW(new IntPtr(-1), ref sa, PageReadWrite, 0, (uint)capacity, name);
            if (handle == IntPtr.Zero) return null;

            var view = (byte*)MapViewOfFile(handle, FileMapWrite | FileMapRead, 0, 0, (nuint)capacity);
            if (view is null)
            {
                CloseHandle(handle);
                return null;
            }
            return new WinStreamSharedMemory(handle, view, capacity, isWritable: true);
        }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    public static WinStreamSharedMemory? OpenReadOnly(string name = WinStreamBrokerProtocol.SharedMemoryName, int capacity = WinStreamBrokerProtocol.SharedMemoryTotalBytes)
    {
        var handle = OpenFileMappingW(FileMapRead, false, name);
        if (handle == IntPtr.Zero) return null;

        var view = (byte*)MapViewOfFile(handle, FileMapRead, 0, 0, (nuint)capacity);
        if (view is null)
        {
            CloseHandle(handle);
            return null;
        }
        return new WinStreamSharedMemory(handle, view, capacity, isWritable: false);
    }

    public void WriteFrameBytes(ReadOnlySpan<byte> src)
    {
        if (_disposed || !IsWritable || _viewPtr is null) return;
        var max = Capacity - WinStreamBrokerProtocol.SharedMemoryHeaderBytes;
        var len = Math.Min(src.Length, max);
        fixed (byte* srcPtr = src)
        {
            Buffer.MemoryCopy(srcPtr, _viewPtr + WinStreamBrokerProtocol.SharedMemoryHeaderBytes, max, len);
        }
    }

    /// <summary>直接从非托管像素缓冲（如 GDI DIB bits）拷贝到共享内存，省去 33MB 中间托管数组分配与二次拷贝。</summary>
    public void WriteFrameBytes(IntPtr srcPtr, int byteCount)
    {
        if (_disposed || !IsWritable || _viewPtr is null || srcPtr == IntPtr.Zero || byteCount <= 0) return;
        var max = Capacity - WinStreamBrokerProtocol.SharedMemoryHeaderBytes;
        var len = Math.Min(byteCount, max);
        Buffer.MemoryCopy((void*)srcPtr, _viewPtr + WinStreamBrokerProtocol.SharedMemoryHeaderBytes, max, len);
    }

    public void ReadFrameBytes(byte[] dst, int length)
    {
        if (_disposed || _viewPtr is null || length <= 0) return;
        var max = Math.Min(dst.Length, Capacity - WinStreamBrokerProtocol.SharedMemoryHeaderBytes);
        var len = Math.Min(length, max);
        fixed (byte* dstPtr = dst)
        {
            Buffer.MemoryCopy(_viewPtr + WinStreamBrokerProtocol.SharedMemoryHeaderBytes, dstPtr, max, len);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_viewPtr is not null)
        {
            UnmapViewOfFile((IntPtr)_viewPtr);
            _viewPtr = null;
        }
        if (_mappingHandle != IntPtr.Zero)
        {
            CloseHandle(_mappingHandle);
            _mappingHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSDRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(
        IntPtr hFile, ref SECURITY_ATTRIBUTES lpFileMappingAttributes, uint flProtect,
        uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(
        IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, nuint dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// 用户态 <c>WinStreamHostEngine</c> 侧的特权控制台代理客户端：
/// • 在系统服务运行时自动连入本机 Named Pipe + 只读共享内存；
/// • 正常桌面时仅接管键鼠注入（零 UIPI 拦截），锁屏 / UAC / RDP 断开时按需一键拉起控制台抓屏。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinStreamBrokerClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly WinStreamSharedMemory _shm;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private readonly object _frameLock = new();

    private byte[] _frameBuf = [];
    private int _frameW;
    private int _frameH;
    private int _frameStride;
    private bool _cursorHidden;
    private bool _hasNewFrame;
    private bool _hasAnyFrame;
    private volatile bool _isSecureDesktop;
    private volatile int _displayCount = 1;
    private volatile int _activeDisplay;
    private volatile bool _connected = true;
    private volatile bool _captureEnabled;
    private readonly Channel<byte[]> _sendChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writeLoop;
    private volatile bool _supportsDisplaySettings;
    private volatile bool _displaySettingsCapabilityKnown;
    private readonly long _connectedAtMs = Environment.TickCount64;
    private int _virtualDisplayReadySignal;
    private bool _disposed;

    private WinStreamBrokerClient(NamedPipeClientStream pipe, WinStreamSharedMemory shm, ILogger? logger)
    {
        _pipe = pipe;
        _shm = shm;
        _logger = logger;
        _writeLoop = Task.Run(WriteLoopAsync);
        _readLoop = Task.Run(ReadLoopAsync);
        // 探测特权服务工作进程是否支持新的显示设置协议（旧版服务会忽略未知消息类型，不会回复）。
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgQueryDisplaySettings));
    }

    public bool IsConnected => _connected && !_disposed;
    /// <summary>特权服务 Worker 是否支持 MsgApplyDisplaySettings / MsgRestoreDisplaySettings（旧版服务为 false）。</summary>
    public bool SupportsDisplaySettings => _supportsDisplaySettings;
    /// <summary>能力探测是否已收到明确回复（或已超过 600ms 判定为旧版服务）。</summary>
    public bool IsDisplaySettingsCapabilityKnown => _displaySettingsCapabilityKnown || Environment.TickCount64 - _connectedAtMs >= 600;
    public event Action<bool>? DisplaySettingsCapabilityChanged;
    public bool IsCaptureEnabled => _captureEnabled;
    public bool IsSecureDesktop => _isSecureDesktop;
    public int DisplayCount => _displayCount;
    public int ActiveDisplay => _activeDisplay;

    public static WinStreamBrokerClient? TryConnect(ILogger? logger = null, int timeoutMs = 150)
    {
        NamedPipeClientStream? pipe = null;
        WinStreamSharedMemory? shm = null;
        try
        {
            pipe = new NamedPipeClientStream(".", WinStreamBrokerProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);
            shm = WinStreamSharedMemory.OpenReadOnly();
            if (shm is null)
            {
                pipe.Dispose();
                return null;
            }
            logger?.LogInformation("WinStream 已接入本机特权控制台服务（支持锁屏解锁 / RDP 断开直连 / UAC / 零 UIPI 输入）");
            return new WinStreamBrokerClient(pipe, shm, logger);
        }
        catch
        {
            shm?.Dispose();
            pipe?.Dispose();
            return null;
        }
    }

    public void StartCapture(int displayIndex, int targetFps, int preferredWidth = 0, int preferredHeight = 0)
    {
        if (!IsConnected) return;
        _captureEnabled = true;
        Span<byte> payload = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(payload[..4], Math.Max(0, displayIndex));
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(4, 4), Math.Clamp(targetFps, 10, 60));
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(8, 4), Math.Max(0, preferredWidth));
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(12, 4), Math.Max(0, preferredHeight));
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgStartCapture, payload));
    }

    public void StopCapture()
    {
        if (!IsConnected || !_captureEnabled) return;
        _captureEnabled = false;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgStopCapture));
    }

    public void SwitchDisplay(int displayIndex)
    {
        if (!IsConnected) return;
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, Math.Max(0, displayIndex));
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgSwitchDisplay, payload));
    }

    public void InjectRelativeMouse(short dx, short dy, byte buttonMask, byte buttonEdge, short wheelDelta, bool hasMove)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[9];
        BinaryPrimitives.WriteInt16LittleEndian(p[..2], dx);
        BinaryPrimitives.WriteInt16LittleEndian(p.Slice(2, 2), dy);
        p[4] = buttonMask;
        p[5] = buttonEdge;
        BinaryPrimitives.WriteInt16LittleEndian(p.Slice(6, 2), wheelDelta);
        p[8] = hasMove ? (byte)1 : (byte)0;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgInjectRelativeMouse, p));
    }

    public void InjectAbsoluteMouse(short normX, short normY, byte buttonMask, byte buttonEdge, short wheelDelta, bool hasMove)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[9];
        BinaryPrimitives.WriteInt16LittleEndian(p[..2], normX);
        BinaryPrimitives.WriteInt16LittleEndian(p.Slice(2, 2), normY);
        p[4] = buttonMask;
        p[5] = buttonEdge;
        BinaryPrimitives.WriteInt16LittleEndian(p.Slice(6, 2), wheelDelta);
        p[8] = hasMove ? (byte)1 : (byte)0;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgInjectAbsoluteMouse, p));
    }

    public void InjectHorizontalWheel(short wheelDelta)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(p, wheelDelta);
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgInjectHorizontalWheel, p));
    }

    public void InjectKeyboard(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (!IsConnected || scanCode == 0) return;
        Span<byte> p = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(p[..2], scanCode);
        p[2] = isExtended ? (byte)1 : (byte)0;
        p[3] = isKeyUp ? (byte)1 : (byte)0;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgInjectKeyboard, p));
    }

    public event Action<string>? ClipboardTextReceived;
    public event Action<byte[]>? ClipboardImageReceived;
    public event Action<IReadOnlyList<string>>? ClipboardFilesReceived;
    public event Action<bool, bool, string>? DisplaySettingsApplied;

    public void WriteClipboardFiles(IReadOnlyList<string> paths)
    {
        if (!IsConnected || paths is not { Count: > 0 }) return;
        var joined = string.Join('\n', paths.Where(p => !string.IsNullOrWhiteSpace(p)));
        var utf8 = System.Text.Encoding.UTF8.GetBytes(joined);
        if (utf8.Length == 0 || utf8.Length > 64 * 1024) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgWriteClipboardFiles, utf8));
    }

    public void WriteClipboardText(string text)
    {
        if (!IsConnected || string.IsNullOrEmpty(text)) return;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        if (utf8.Length == 0 || utf8.Length > WinStreamHostClipboard.MaxTextBytes) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgWriteClipboardText, utf8));
    }

    public void WriteClipboardImagePng(byte[] pngBytes)
    {
        if (!IsConnected || pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > WinStreamHostClipboard.MaxImageBytes) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgWriteClipboardImage, pngBytes));
    }

    public void InjectUnicodeText(string text)
    {
        if (!IsConnected || string.IsNullOrEmpty(text)) return;
        var clipped = text.Length > 256 ? text[..256] : text;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(clipped);
        if (utf8.Length == 0 || utf8.Length > 1024) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgInjectUnicodeText, utf8));
    }

    public void ReleaseAllInputs()
    {
        if (!IsConnected) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgReleaseAllInputs));
    }

    public void SendCtrlAltDel()
    {
        if (!IsConnected) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgSendCtrlAltDel));
    }

    /// <summary>请求特权服务按需激活合盖/无头专用虚拟显示器（IddCx MttVDD），支持 60/90/120/144Hz 零拷贝高刷硬编。</summary>
    public void ActivateVirtualDisplay(int preferredWidth, int preferredHeight, int refreshHz = 60)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(p[..4], preferredWidth);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(4, 4), preferredHeight);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(8, 4), Math.Max(60, refreshHz));
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgActivateVirtualDisplay, p));
    }

    /// <summary>通知特权服务休眠虚拟显示器并恢复物理屏幕。</summary>
    public void DeactivateVirtualDisplay()
    {
        if (!IsConnected) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgDeactivateVirtualDisplay));
    }

    /// <summary>虚拟屏活动期间，将虚拟显示器分辨率与刷新率自适应调整为主控端最新视口/目标高刷。</summary>
    public void ResizeVirtualDisplay(int width, int height, int refreshHz = 60)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(p[..4], width);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(4, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(8, 4), Math.Max(60, refreshHz));
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgResizeVirtualDisplay, p));
    }

    /// <summary>请求 Console Session 1 特权工作进程应用目标分辨率、刷新率与系统 DPI 缩放（兼容 Session 0 服务托管与虚拟/物理屏）。</summary>
    public void ApplyDisplaySettings(int width, int height, int refreshHz, int scalePercent, int displayIndex = 0)
    {
        if (!IsConnected) return;
        Span<byte> p = stackalloc byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(p[..4], width);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(4, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(8, 4), Math.Max(60, refreshHz));
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(12, 4), Math.Max(0, scalePercent));
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(16, 4), Math.Max(0, displayIndex));
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgApplyDisplaySettings, p));
    }

    /// <summary>通知 Console Session 1 特权工作进程恢复会话前原始显示分辨率与系统缩放。</summary>
    public void RestoreDisplaySettings()
    {
        if (!IsConnected) return;
        SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgRestoreDisplaySettings));
    }

    /// <summary>消费一次“虚拟显示器已就绪”通知（供主循环立即重置 DXGI 采集并切入 60fps GPU 编码）。</summary>
    public bool TryConsumeVirtualDisplayReady()
        => Interlocked.Exchange(ref _virtualDisplayReadySignal, 0) != 0;

    /// <summary>取出最近一帧（若有新帧返回新帧；forceReturnLast=true 时允许返回上一帧用于静止保活）。</summary>
    public CapturedFrame? TryTakeFrame(bool forceReturnLast)
    {
        lock (_frameLock)
        {
            if (!_hasAnyFrame || (!_hasNewFrame && !forceReturnLast))
                return null;
            _hasNewFrame = false;
            return new CapturedFrame(_frameBuf, _frameW, _frameH, _frameStride, _cursorHidden, IsDxgi: false);
        }
    }

    private async Task ReadLoopAsync()
    {
        var ackBuf = new byte[4];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var msg = await WinStreamBrokerProtocol.ReadMessageAsync(_pipe, _cts.Token).ConfigureAwait(false);
                if (msg is null || msg.Length == 0) break;

                if (msg[0] == WinStreamBrokerProtocol.MsgFrameReady
                    && WinStreamBrokerProtocol.TryReadFrameHeader(
                        msg, out var w, out var h, out var stride, out var displays, out var activeDisp,
                        out var cursorHidden, out var isSecure, out var seq))
                {
                    _displayCount = Math.Max(1, displays);
                    _activeDisplay = Math.Max(0, activeDisp);
                    _isSecureDesktop = isSecure;
                    var total = stride * h;
                    lock (_frameLock)
                    {
                        if (_frameBuf.Length < total)
                            _frameBuf = new byte[total];
                        _shm.ReadFrameBytes(_frameBuf, total);
                        _frameW = w;
                        _frameH = h;
                        _frameStride = stride;
                        _cursorHidden = cursorHidden;
                        _hasNewFrame = true;
                        _hasAnyFrame = true;
                    }

                    // 通知 Worker 已读取完成，允许写入下一帧（零撕裂流控）。
                    BinaryPrimitives.WriteInt32LittleEndian(ackBuf, seq);
                    SendFireAndForget(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgFrameAck, ackBuf));
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgHeartbeat && msg.Length >= 10)
                {
                    _displayCount = Math.Max(1, BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4)));
                    _activeDisplay = Math.Max(0, BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(5, 4)));
                    _isSecureDesktop = msg[9] != 0;
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgVirtualDisplayResult && msg.Length >= 2)
                {
                    var ok = msg[1] != 0;
                    _logger?.LogInformation("WinStream 特权服务虚拟显示器激活结果：ok={Ok}", ok);
                    if (ok)
                    {
                        Interlocked.Exchange(ref _virtualDisplayReadySignal, 1);
                    }
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgClipboardTextChanged && msg.Length > 1)
                {
                    var text = System.Text.Encoding.UTF8.GetString(msg, 1, msg.Length - 1);
                    if (!string.IsNullOrEmpty(text))
                    {
                        ClipboardTextReceived?.Invoke(text);
                    }
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgClipboardImageChanged && msg.Length > 33)
                {
                    var png = msg[1..];
                    ClipboardImageReceived?.Invoke(png);
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgClipboardFilesChanged && msg.Length > 1)
                {
                    var joined = System.Text.Encoding.UTF8.GetString(msg, 1, msg.Length - 1);
                    var paths = joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (paths.Length > 0) ClipboardFilesReceived?.Invoke(paths);
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgDisplaySettingsCapability && msg.Length >= 2)
                {
                    _supportsDisplaySettings = msg[1] != 0;
                    _displaySettingsCapabilityKnown = true;
                    _logger?.LogInformation("WinStream 特权服务显示设置协议：{Supported}", _supportsDisplaySettings ? "新版" : "旧版");
                    DisplaySettingsCapabilityChanged?.Invoke(_supportsDisplaySettings);
                }
                else if (msg[0] == WinStreamBrokerProtocol.MsgDisplaySettingsResult && msg.Length >= 3)
                {
                    var ok = msg[1] != 0;
                    var changed = msg[2] != 0;
                    var summary = msg.Length > 3
                        ? System.Text.Encoding.UTF8.GetString(msg, 3, msg.Length - 3)
                        : string.Empty;
                    _logger?.LogInformation("WinStream 特权服务显示设置结果：ok={Ok} changed={Changed} msg={Msg}", ok, changed, summary);
                    DisplaySettingsApplied?.Invoke(ok, changed, summary);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "WinStream 特权代理管道读取结束");
        }
        finally
        {
            _connected = false;
            _captureEnabled = false;
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var packet in _sendChannel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await _pipe.WriteAsync(packet, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            _connected = false;
        }
    }

    private void SendFireAndForget(byte[] packet)
    {
        if (!_connected || _disposed) return;
        _sendChannel.Writer.TryWrite(packet);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sendChannel.Writer.TryComplete();
        // 给单写循环 150ms 排空关闭前排队的 StopCapture / DeactivateVirtualDisplay / ReleaseAllInputs，避免断开丢指令。
        try { _writeLoop.Wait(150); } catch { }
        _connected = false;
        _cts.Cancel();
        try { _pipe.Dispose(); } catch { }
        try { _readLoop.Wait(500); } catch { }
        try { _writeLoop.Wait(200); } catch { }
        _shm.Dispose();
        _writeLock.Dispose();
        _cts.Dispose();
    }
}
