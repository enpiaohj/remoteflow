using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// 主控端游戏鼠标模式底层捕获与防卡死管理器（Win32 Raw Input + <c>ClipCursor</c>）：
/// • 开启游戏模式时注册 <c>WM_INPUT</c> 鼠标/键盘原始设备，直接读取硬件物理位移 <c>(lLastX, lLastY)</c>（绕过指针加速与屏幕边缘）；
/// • 通过 <c>ClipCursor</c> 将指针锁定在视频画布中心并隐藏光标；
/// • 铁律级防锁死：<c>Ctrl + Alt + G</c>、<c>Win</c> 键、<c>Alt + Tab</c>、窗口失焦、会话断开、进程退出均无条件立即解锁。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Win32RawInputCapture : IDisposable
{
    public const int WmInput = 0x00FF;

    private const ushort HidUsagePageGeneric = 0x01;
    private const ushort HidUsageGenericMouse = 0x02;
    private const ushort HidUsageGenericKeyboard = 0x06;
    private const uint RidevRemove = 0x00000001;
    private const uint RidevInputSink = 0x00000100;
    private const uint RidInput = 0x10000003;
    private const uint RimTypeMouse = 0;
    private const uint RimTypeKeyboard = 1;
    private const ushort MouseMoveAbsolute = 0x0001;

    private const ushort RiMouseLeftDown = 0x0001;
    private const ushort RiMouseLeftUp = 0x0002;
    private const ushort RiMouseRightDown = 0x0004;
    private const ushort RiMouseRightUp = 0x0008;
    private const ushort RiMouseMiddleDown = 0x0010;
    private const ushort RiMouseMiddleUp = 0x0020;
    private const ushort RiMouseButton4Down = 0x0040;
    private const ushort RiMouseButton4Up = 0x0080;
    private const ushort RiMouseButton5Down = 0x0100;
    private const ushort RiMouseButton5Up = 0x0200;
    private const ushort RiMouseWheel = 0x0400;

    private const ushort RiKeyBreak = 0x0001;
    private const ushort RiKeyE0 = 0x0002;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkTab = 0x09;
    private const ushort VkG = 0x47;
    private const int VkControl = 0x11;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkMenu = 0x12; // Alt
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;

    private IntPtr _hwnd;
    private bool _registered;
    private bool _keyboardOnly;
    private bool _cursorHidden;
    private bool _isLocked;
    private bool _ctrlHeld;
    private bool _altHeld;
    private byte _buttonMask;
    private bool _disposed;

    static Win32RawInputCapture()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { ClipCursor(IntPtr.Zero); } catch { }
        };
    }

    public bool IsLocked => _isLocked;

    public event Action<short, short, byte, byte, short>? RelativeMouseSampled;
    public event Action<ushort, bool, bool>? RawKeySampled;
    public event Action<string>? UnlockedBySafety;

    public void AttachWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hwnd == hwnd) return;
        DetachWindow();
        _hwnd = hwnd;
    }

    public void DetachWindow()
    {
        ExitGameMode(null);
        UnregisterDevices();
        _hwnd = IntPtr.Zero;
    }

    /// <summary>进入游戏鼠标模式：锁定指针到指定屏幕矩形并开启 Raw Input 原始位移采集。</summary>
    public bool EnterGameMode(int screenLeft, int screenTop, int screenRight, int screenBottom)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        if (screenRight <= screenLeft || screenBottom <= screenTop) return false;

        if (!_registered && !RegisterDevices(_hwnd))
            return false;

        var cx = (screenLeft + screenRight) / 2;
        var cy = (screenTop + screenBottom) / 2;
        SetCursorPos(cx, cy);

        // 将本地鼠标指针锁定在画布中心极小矩形内，防止点到窗口边框或任务栏。
        var clip = new RECT
        {
            Left = Math.Max(screenLeft, cx - 2),
            Top = Math.Max(screenTop, cy - 2),
            Right = Math.Min(screenRight, cx + 2),
            Bottom = Math.Min(screenBottom, cy + 2),
        };
        if (!ClipCursor(ref clip))
            return false;

        HideCursorSafely();
        _isLocked = true;
        return true;
    }

    /// <summary>仅注册硬件键盘逃生监听（供经典 RDP ActiveX 会话使用，mstscax 吞按键时仍可响应 Ctrl+Alt+G 强制释放）。</summary>
    public bool EnterKeyboardEscapeOnly()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        UnregisterDevices();
        var devices = new RAWINPUTDEVICE[]
        {
            new() { UsagePage = HidUsagePageGeneric, Usage = HidUsageGenericKeyboard, Flags = RidevInputSink, Target = _hwnd },
        };
        _registered = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        _keyboardOnly = _registered;
        _isLocked = _registered;
        _ctrlHeld = false;
        _altHeld = false;
        return _registered;
    }

    /// <summary>无条件退出游戏鼠标模式：立即恢复系统光标与自由移动。</summary>
    public void ExitGameMode(string? reason)
    {
        var wasLocked = _isLocked;
        _isLocked = false;
        _keyboardOnly = false;
        _ctrlHeld = false;
        _altHeld = false;
        _buttonMask = 0;

        try { ClipCursor(IntPtr.Zero); } catch { }
        ShowCursorSafely();
        UnregisterDevices();

        if (wasLocked && !string.IsNullOrEmpty(reason))
        {
            UnlockedBySafety?.Invoke(reason);
        }
    }

    /// <summary>在 WPF <c>HwndSourceHook</c> 中处理 <c>WM_INPUT</c>；返回 true 表示已消费。</summary>
    public bool ProcessWindowMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WmInput || !_isLocked) return false;

        uint size = 0;
        var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        if (GetRawInputData(lParam, RidInput, IntPtr.Zero, ref size, headerSize) != 0 || size == 0 || size > 1024)
            return false;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RidInput, buffer, ref size, headerSize) != size)
                return false;

            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            var dataPtr = IntPtr.Add(buffer, (int)headerSize);

            if (header.Type == RimTypeMouse && !_keyboardOnly)
            {
                var mouse = Marshal.PtrToStructure<RAWMOUSE>(dataPtr);
                if ((mouse.Flags & MouseMoveAbsolute) == 0)
                {
                    var dx = ClampToInt16(mouse.LastX);
                    var dy = ClampToInt16(mouse.LastY);
                    var (mask, edge) = UpdateMouseButtons(mouse.ButtonFlags);
                    short wheel = (mouse.ButtonFlags & RiMouseWheel) != 0
                        ? unchecked((short)mouse.ButtonData)
                        : (short)0;

                    if (dx != 0 || dy != 0 || edge != 0 || wheel != 0)
                    {
                        RelativeMouseSampled?.Invoke(dx, dy, mask, edge, wheel);
                    }
                }
                return true;
            }

            if (header.Type == RimTypeKeyboard)
            {
                var kb = Marshal.PtrToStructure<RAWKEYBOARD>(dataPtr);
                var isKeyUp = (kb.Flags & RiKeyBreak) != 0;
                var isExtended = (kb.Flags & RiKeyE0) != 0;

                // 同步跟踪硬件修饰键状态（部分嵌套 ActiveX/WebView 场景下 GetAsyncKeyState 可能滞后，双保险合并判定）。
                if (kb.VKey is VkControl or VkLControl or VkRControl)
                    _ctrlHeld = !isKeyUp;
                if (kb.VKey is VkMenu or VkLMenu or VkRMenu)
                    _altHeld = !isKeyUp;

                // 铁律级安全退出：Ctrl+Alt+G / Win / Alt+Tab 立即释放本机鼠标！
                if (!isKeyUp)
                {
                    var ctrlDown = _ctrlHeld
                        || (GetAsyncKeyState(VkControl) & 0x8000) != 0
                        || (GetAsyncKeyState(VkLControl) & 0x8000) != 0
                        || (GetAsyncKeyState(VkRControl) & 0x8000) != 0;
                    var altDown = _altHeld
                        || (GetAsyncKeyState(VkMenu) & 0x8000) != 0
                        || (GetAsyncKeyState(VkLMenu) & 0x8000) != 0
                        || (GetAsyncKeyState(VkRMenu) & 0x8000) != 0;

                    if (kb.VKey == VkG && ctrlDown && altDown)
                    {
                        ExitGameMode("快捷键 Ctrl+Alt+G");
                        return true;
                    }
                    if (kb.VKey is VkLWin or VkRWin)
                    {
                        ExitGameMode("按下 Win 键");
                        return false;
                    }
                    if (kb.VKey == VkTab && altDown)
                    {
                        ExitGameMode("切换窗口 Alt+Tab");
                        return false;
                    }
                }

                if (!_keyboardOnly && kb.MakeCode != 0 && kb.MakeCode != 0xFF)
                {
                    RawKeySampled?.Invoke(kb.MakeCode, isExtended, isKeyUp);
                }
                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return false;
    }

    internal (byte Mask, byte Edge) UpdateMouseButtons(ushort buttonFlags)
    {
        byte edge = 0;
        ApplyButton(buttonFlags, RiMouseLeftDown, RiMouseLeftUp, 0x01, ref _buttonMask, ref edge);
        ApplyButton(buttonFlags, RiMouseRightDown, RiMouseRightUp, 0x02, ref _buttonMask, ref edge);
        ApplyButton(buttonFlags, RiMouseMiddleDown, RiMouseMiddleUp, 0x04, ref _buttonMask, ref edge);
        ApplyButton(buttonFlags, RiMouseButton4Down, RiMouseButton4Up, 0x08, ref _buttonMask, ref edge);
        ApplyButton(buttonFlags, RiMouseButton5Down, RiMouseButton5Up, 0x10, ref _buttonMask, ref edge);
        return (_buttonMask, edge);
    }

    private static void ApplyButton(ushort flags, ushort downBit, ushort upBit, byte maskBit, ref byte mask, ref byte edge)
    {
        if ((flags & downBit) != 0)
        {
            mask |= maskBit;
            edge |= maskBit;
        }
        if ((flags & upBit) != 0)
        {
            mask = (byte)(mask & ~maskBit);
            edge |= maskBit;
        }
    }

    private bool RegisterDevices(IntPtr hwnd)
    {
        var devices = new RAWINPUTDEVICE[]
        {
            new() { UsagePage = HidUsagePageGeneric, Usage = HidUsageGenericMouse, Flags = RidevInputSink, Target = hwnd },
            new() { UsagePage = HidUsagePageGeneric, Usage = HidUsageGenericKeyboard, Flags = RidevInputSink, Target = hwnd },
        };
        _registered = RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        return _registered;
    }

    private void UnregisterDevices()
    {
        if (!_registered) return;
        _registered = false;
        try
        {
            var devices = new RAWINPUTDEVICE[]
            {
                new() { UsagePage = HidUsagePageGeneric, Usage = HidUsageGenericMouse, Flags = RidevRemove, Target = IntPtr.Zero },
                new() { UsagePage = HidUsagePageGeneric, Usage = HidUsageGenericKeyboard, Flags = RidevRemove, Target = IntPtr.Zero },
            };
            RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }
        catch { }
    }

    private void HideCursorSafely()
    {
        if (_cursorHidden) return;
        _cursorHidden = true;
        // Win32 ShowCursor 维护内部显示计数器，调用一次配对一次避免把整个进程光标藏没。
        ShowCursor(false);
    }

    private void ShowCursorSafely()
    {
        if (!_cursorHidden) return;
        _cursorHidden = false;
        ShowCursor(true);
    }

    private static short ClampToInt16(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachWindow();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(IntPtr lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
        [FieldOffset(8)] public uint RawButtons;
        [FieldOffset(12)] public int LastX;
        [FieldOffset(16)] public int LastY;
        [FieldOffset(20)] public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }
}
