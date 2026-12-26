using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 被控端原生输入注入器（Win32 <c>SendInput</c>）：
/// • 游戏模式：<c>MOUSEEVENTF_MOVE</c>（不带 <c>ABSOLUTE</c>），向 3D 游戏 / Blender / CAD 注入真实无界相对位移；
/// • 桌面模式：<c>MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK</c> 精准映射到目标显示器；
/// • 键盘：硬件扫描码 <c>KEYEVENTF_SCANCODE</c>，并跟踪全部已按下按键/鼠标键以便断线或失焦一键清零防卡键。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Win32InputInjector : IDisposable
{
    internal const uint InputMouse = 0;
    internal const uint InputKeyboard = 1;

    internal const uint MouseEventFMove = 0x0001;
    internal const uint MouseEventFLeftDown = 0x0002;
    internal const uint MouseEventFLeftUp = 0x0004;
    internal const uint MouseEventFRightDown = 0x0008;
    internal const uint MouseEventFRightUp = 0x0010;
    internal const uint MouseEventFMiddleDown = 0x0020;
    internal const uint MouseEventFMiddleUp = 0x0040;
    internal const uint MouseEventFXDown = 0x0080;
    internal const uint MouseEventFXUp = 0x0100;
    internal const uint MouseEventFWheel = 0x0800;
    internal const uint MouseEventFHWheel = 0x1000;
    internal const uint MouseEventFVirtualDesk = 0x4000;
    internal const uint MouseEventFAbsolute = 0x8000;

    internal const uint XButton1 = 0x0001;
    internal const uint XButton2 = 0x0002;

    internal const uint KeyEventFExtendedKey = 0x0001;
    internal const uint KeyEventFKeyUp = 0x0002;
    internal const uint KeyEventFUnicode = 0x0004;
    internal const uint KeyEventFScanCode = 0x0008;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly object _gate = new();
    private readonly FakerInputHidClient _hid = new();
    private byte _pressedButtons;
    private readonly HashSet<(ushort ScanCode, bool IsExtended)> _pressedKeys = [];
    private long _lastUipiNoticeTicks;
    public int LastSendInputError { get; private set; }
    public bool IsVirtualHidActive => _hid.IsConnected;

    /// <summary>尝试预连 FakerInput 虚拟 HID 键鼠驱动，返回是否已就绪（供日志诊断）。</summary>
    public bool TryConnectVirtualHid() => _hid.EnsureConnected();

    /// <summary>当远端目标窗口以管理员权限运行导致 Windows UIPI 拦截 SendInput 时触发（30 秒节流，持续拦截会反复提醒而非一次即静默）。</summary>
    public event Action? UipiBlocked;

    /// <summary>注入真实相对鼠标位移（游戏鼠标模式核心：优先走 FakerInput 硬件 HID，未安装时回退纯 MOUSEEVENTF_MOVE）。</summary>
    public void InjectRelativeMouse(short dx, short dy, byte buttonMask, byte buttonEdge, short wheelDelta, bool hasMove)
    {
        if (_hid.InjectRelativeMouse(hasMove ? dx : (short)0, hasMove ? dy : (short)0, buttonMask, buttonEdge, wheelDelta))
            return;

        var inputs = BuildRelativeMouseInputs(dx, dy, buttonMask, buttonEdge, wheelDelta, hasMove);
        lock (_gate)
        {
            UpdatePressedButtons(buttonMask, buttonEdge);
            DispatchInputs(inputs);
        }
    }

    /// <summary>注入绝对鼠标坐标（桌面模式：将 0..32767 归一化坐标映射到目标显示器区域）。</summary>
    public void InjectAbsoluteMouse(
        short normX,
        short normY,
        byte buttonMask,
        byte buttonEdge,
        short wheelDelta,
        bool hasMove,
        int monitorLeft,
        int monitorTop,
        int monitorWidth,
        int monitorHeight)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var px = monitorLeft + (int)Math.Round(Math.Clamp(normX / 32767.0, 0.0, 1.0) * Math.Max(1, monitorWidth - 1));
        var py = monitorTop + (int)Math.Round(Math.Clamp(normY / 32767.0, 0.0, 1.0) * Math.Max(1, monitorHeight - 1));
        var absX = (int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1));
        var absY = (int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1));

        var inputs = new List<INPUT>(6);
        if (hasMove)
        {
            inputs.Add(CreateMouseInput(absX, absY, 0, MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk));
        }

        AppendButtonAndWheelInputs(inputs, buttonMask, buttonEdge, wheelDelta);

        lock (_gate)
        {
            UpdatePressedButtons(buttonMask, buttonEdge);
            DispatchInputs(inputs);
        }
    }

    /// <summary>构造严格符合 MSDN 与 DirectInput 规范的硬件扫描码键盘事件（设置 KEYEVENTF_SCANCODE 时 wVk 必须为 0）。</summary>
    internal static INPUT BuildKeyboardInput(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        var flags = KeyEventFScanCode;
        if (isExtended) flags |= KeyEventFExtendedKey;
        if (isKeyUp) flags |= KeyEventFKeyUp;

        return new INPUT
        {
            Type = InputKeyboard,
            Union = new INPUTUNION
            {
                Keyboard = new KEYBDINPUT
                {
                    // MSDN KEYBDINPUT 规范与 DirectInput 要求：启用 KEYEVENTF_SCANCODE 时 wVk 必须置 0，
                    // 避免同时携带非零 wVk 与 wScan 导致部分游戏/DirectInput 丢弃或双映射按键。
                    VirtualKey = 0,
                    ScanCode = scanCode,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    /// <summary>注入硬件扫描码键盘事件：优先经 FakerInput 虚拟 HID 硬件层注入（零 LLKHF_INJECTED，兼容网游反作弊），不可用时自动回退 SendInput。</summary>
    public void InjectKeyboard(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (scanCode == 0) return;

        if (_hid.InjectKeyboard(scanCode, isExtended, isKeyUp))
            return;

        var input = BuildKeyboardInput(scanCode, isExtended, isKeyUp);

        lock (_gate)
        {
            if (isKeyUp) _pressedKeys.Remove((scanCode, isExtended));
            else _pressedKeys.Add((scanCode, isExtended));
            var sent = SendInput(1, [input], Marshal.SizeOf<INPUT>());
            if (sent == 0) LastSendInputError = Marshal.GetLastWin32Error();
            TryRaiseUipiBlocked(sent == 0);
        }
    }

    /// <summary>
    /// 注入 Unicode 文本（<c>KEYEVENTF_UNICODE</c>）：
    /// 彻底解决主控端开启中文输入法（百度 / 微软拼音 / 搜狗等）时，标点符号（，。！？；：“”、@#￥%）
    /// 或已上屏中文词组因 <c>VK_PACKET</c> 无物理扫描码而被丢弃的问题；不受远端输入法中/英状态干扰。
    /// </summary>
    public void InjectUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var inputs = BuildUnicodeTextInputs(text);
        if (inputs.Count == 0) return;

        lock (_gate)
        {
            DispatchInputs(inputs);
        }
    }

    internal static List<INPUT> BuildUnicodeTextInputs(string text)
    {
        var inputs = new List<INPUT>(Math.Min(text.Length, 256) * 2);
        var count = Math.Min(text.Length, 256);
        for (int i = 0; i < count; i++)
        {
            var ch = text[i];
            if (ch == '\0') continue;
            inputs.Add(new INPUT
            {
                Type = InputKeyboard,
                Union = new INPUTUNION
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = 0,
                        ScanCode = ch,
                        Flags = KeyEventFUnicode,
                        Time = 0,
                        ExtraInfo = IntPtr.Zero,
                    },
                },
            });
            inputs.Add(new INPUT
            {
                Type = InputKeyboard,
                Union = new INPUTUNION
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = 0,
                        ScanCode = ch,
                        Flags = KeyEventFUnicode | KeyEventFKeyUp,
                        Time = 0,
                        ExtraInfo = IntPtr.Zero,
                    },
                },
            });
        }
        return inputs;
    }

    /// <summary>释放所有仍处于按下状态的鼠标按键与键盘按键（会话断开/切窗时调用，杜绝卡键）。</summary>
    public void ReleaseAllInputs()
    {
        _hid.ReleaseAll();
        var inputs = new List<INPUT>();
        lock (_gate)
        {
            if (_pressedButtons != 0)
            {
                AppendButtonAndWheelInputs(inputs, buttonMask: 0, buttonEdge: _pressedButtons, wheelDelta: 0);
                _pressedButtons = 0;
            }

            foreach (var (scanCode, isExtended) in _pressedKeys)
            {
                var flags = KeyEventFScanCode | KeyEventFKeyUp | (isExtended ? KeyEventFExtendedKey : 0u);
                inputs.Add(new INPUT
                {
                    Type = InputKeyboard,
                    Union = new INPUTUNION
                    {
                        Keyboard = new KEYBDINPUT { ScanCode = scanCode, Flags = flags },
                    },
                });
            }
            _pressedKeys.Clear();

            DispatchInputs(inputs);
        }
    }

    internal static List<INPUT> BuildRelativeMouseInputs(
        short dx,
        short dy,
        byte buttonMask,
        byte buttonEdge,
        short wheelDelta,
        bool hasMove)
    {
        var inputs = new List<INPUT>(6);
        if (hasMove && (dx != 0 || dy != 0))
        {
            // 严禁包含 MouseEventFAbsolute：只有纯 MouseEventFMove 才会生成真实相对位移给游戏引擎。
            inputs.Add(CreateMouseInput(dx, dy, 0, MouseEventFMove));
        }

        AppendButtonAndWheelInputs(inputs, buttonMask, buttonEdge, wheelDelta);
        return inputs;
    }

    private void UpdatePressedButtons(byte buttonMask, byte buttonEdge)
    {
        if (buttonEdge == 0) return;
        _pressedButtons = (byte)((_pressedButtons & ~buttonEdge) | (buttonMask & buttonEdge));
    }

    private static void AppendButtonAndWheelInputs(List<INPUT> inputs, byte buttonMask, byte buttonEdge, short wheelDelta)
    {
        if ((buttonEdge & 0x01) != 0)
            inputs.Add(CreateMouseInput(0, 0, 0, (buttonMask & 0x01) != 0 ? MouseEventFLeftDown : MouseEventFLeftUp));
        if ((buttonEdge & 0x02) != 0)
            inputs.Add(CreateMouseInput(0, 0, 0, (buttonMask & 0x02) != 0 ? MouseEventFRightDown : MouseEventFRightUp));
        if ((buttonEdge & 0x04) != 0)
            inputs.Add(CreateMouseInput(0, 0, 0, (buttonMask & 0x04) != 0 ? MouseEventFMiddleDown : MouseEventFMiddleUp));
        if ((buttonEdge & 0x08) != 0)
            inputs.Add(CreateMouseInput(0, 0, XButton1, (buttonMask & 0x08) != 0 ? MouseEventFXDown : MouseEventFXUp));
        if ((buttonEdge & 0x10) != 0)
            inputs.Add(CreateMouseInput(0, 0, XButton2, (buttonMask & 0x10) != 0 ? MouseEventFXDown : MouseEventFXUp));
        if (wheelDelta != 0)
            inputs.Add(CreateMouseInput(0, 0, unchecked((uint)(int)wheelDelta), MouseEventFWheel));
    }

    /// <summary>注入水平滚轮（<c>MOUSEEVENTF_HWHEEL</c>，正负号语义与垂直滚轮一致）。</summary>
    public void InjectHorizontalWheel(short wheelDelta)
    {
        if (wheelDelta == 0) return;
        var input = CreateMouseInput(0, 0, unchecked((uint)(int)wheelDelta), MouseEventFHWheel);
        lock (_gate)
        {
            DispatchInputs([input]);
        }
    }

    private static INPUT CreateMouseInput(int dx, int dy, uint mouseData, uint flags) => new()
    {
        Type = InputMouse,
        Union = new INPUTUNION
        {
            Mouse = new MOUSEINPUT
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                Flags = flags,
                Time = 0,
                ExtraInfo = IntPtr.Zero,
            },
        },
    };

    private void DispatchInputs(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        if (sent == 0) LastSendInputError = Marshal.GetLastWin32Error();
        TryRaiseUipiBlocked(sent == 0);
    }

    /// <summary>SendInput 全部被拒时判定是否为 UIPI（ERROR_ACCESS_DENIED）拦截，30 秒节流通知宿主上报。</summary>
    private void TryRaiseUipiBlocked(bool allRejected)
    {
        if (!allRejected || Marshal.GetLastWin32Error() != 5) return; // 5 = ERROR_ACCESS_DENIED
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastUipiNoticeTicks);
        if (prev != 0 && now - prev < 30_000) return;
        Interlocked.Exchange(ref _lastUipiNoticeTicks, now);
        UipiBlocked?.Invoke();
    }

    public void Dispose()
    {
        try { ReleaseAllInputs(); } catch { }
        _hid.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint Type;
        public INPUTUNION Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }
}
