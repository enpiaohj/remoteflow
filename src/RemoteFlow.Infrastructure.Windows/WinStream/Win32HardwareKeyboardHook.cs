using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面主控端硬件键盘透传钩子（<c>WH_KEYBOARD_LL</c>）：
/// 在 Windows TSF / IMM（百度、微软拼音、搜狗等本地中文输入法）之前直接截取物理键盘扫描码并透传给远端 Windows，
/// 彻底解决本地开启中文输入法时标点符号（，。！？；：“”（）/ \ - = 等）被本地 IME 吞掉或转成 VK_PACKET 丢失的问题，
/// 与系统原生远程桌面（mstsc）保持一致的键位体验。
/// <para>
/// 安全边界：
/// • 仅在宿主窗口为前台、会话画面拥有键盘焦点、已连接且非仅查看、非游戏鼠标锁定时生效；
/// • 放行系统与本应用热键：F11、Ctrl+Alt+F12/Home、Alt+Tab、窗口模式下的 Win 键、软件注入事件；
/// • Ctrl+Alt+G 触发游戏鼠标切换回调并本地消费；
/// • 精确跟踪已本地消费的键集合，失焦或切窗时绝不遗留本地或远端卡键。
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Win32HardwareKeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int HcAction = 0;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;

    internal const uint VkTab = 0x09;
    internal const uint VkControl = 0x11;
    internal const uint VkMenu = 0x12;
    internal const uint VkG = 0x47;
    internal const uint VkLWin = 0x5B;
    internal const uint VkRWin = 0x5C;
    internal const uint VkF11 = 0x7A;
    internal const uint VkF12 = 0x7B;
    internal const uint VkHome = 0x24;
    internal const uint VkRShift = 0xA1;
    internal const uint VkLControl = 0xA2;
    internal const uint VkRControl = 0xA3;
    internal const uint VkLMenu = 0xA4;
    internal const uint VkRMenu = 0xA5;

    private readonly object _gate = new();
    private readonly HashSet<(ushort ScanCode, bool IsExtended)> _consumedKeys = [];

    private LowLevelKeyboardProc? _hookProc;
    private nint _hookHandle;
    private nint _hostHwnd;
    private volatile bool _viewportFocused;
    private volatile bool _gameMouseLocked;
    private volatile bool _sessionActive;
    private volatile bool _paused;
    private volatile bool _isFullScreen;
    private volatile bool _disposed;

    private bool _ctrlHeld;
    private bool _altHeld;

    public bool IsInstalled => _hookHandle != 0;

    /// <summary>是否拦截 Ctrl+Alt+G 切换游戏鼠标模式（WinStream 默认启用；MacStream 无游戏鼠标模式可关闭以透传该组合键）。</summary>
    public bool InterceptGameMouseShortcut { get; set; } = true;

    /// <summary>当前是否处于主动截取并透传硬件键盘的激活态（供 WPF 兜底与 WebView2 避让防双发）。</summary>
    public bool IsActive => !_disposed && _hookHandle != 0 && _hostHwnd != 0 && (_viewportFocused || _gameMouseLocked) && _sessionActive && !_paused;

    public event Action<ushort, bool, bool>? HardwareKeySampled;
    public event Action? GameMouseToggleRequested;
    public event Action? ToolbarRevealRequested;
    public event Action? RemoteInputsReleaseRequested;

    public void AttachWindow(nint hostHwnd)
    {
        if (_disposed || hostHwnd == 0) return;
        _hostHwnd = hostHwnd;
        if (_hookHandle == 0)
        {
            _hookProc = HookCallback;
            _hookHandle = SetWindowsHookEx(WhKeyboardLl, _hookProc, GetModuleHandle(null), 0);
        }
    }

    public void DetachWindow()
    {
        _viewportFocused = false;
        _gameMouseLocked = false;
        _hostHwnd = 0;
        ResetLocalTracking(requestRemoteRelease: true);
        if (_hookHandle != 0)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = 0;
            _hookProc = null;
        }
    }

    public void SetSessionActive(bool active)
    {
        _sessionActive = active;
        if (!active)
        {
            _gameMouseLocked = false;
            ResetLocalTracking(requestRemoteRelease: false);
        }
    }

    public void SetViewportFocused(bool focused)
    {
        var was = _viewportFocused || _gameMouseLocked;
        _viewportFocused = focused;
        if (was && !(_viewportFocused || _gameMouseLocked))
        {
            ResetLocalTracking(requestRemoteRelease: true);
        }
    }

    /// <summary>游戏鼠标模式锁定态：锁定期间只要宿主窗口位于前台即无条件保持硬件键直通，绝不因 WebView2/HwndHost 焦点抖动失活。</summary>
    public void SetGameMouseLocked(bool locked)
    {
        _gameMouseLocked = locked;
        if (locked)
        {
            _viewportFocused = true;
            _paused = false;
        }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused) ResetLocalTracking(requestRemoteRelease: false);
    }

    public void SetFullScreen(bool isFullScreen) => _isFullScreen = isFullScreen;

    private void ResetLocalTracking(bool requestRemoteRelease)
    {
        bool hadAny;
        lock (_gate)
        {
            hadAny = _consumedKeys.Count > 0 || _ctrlHeld || _altHeld;
            _consumedKeys.Clear();
            _ctrlHeld = false;
            _altHeld = false;
        }
        if (requestRemoteRelease && hadAny)
        {
            RemoteInputsReleaseRequested?.Invoke();
        }
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode != HcAction || _disposed)
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var msg = (int)wParam;
        if (msg is not (WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp))
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

        // 绝不拦截软件注入按键（防自环与虚拟键盘冲突）。
        if ((kb.flags & LlkhfInjected) != 0)
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var isKeyUp = (kb.flags & LlkhfUp) != 0 || msg is WmKeyUp or WmSysKeyUp;
        var (scanCode, isExtended) = NormalizeScanCode(kb.vkCode, kb.scanCode, (kb.flags & LlkhfExtended) != 0);
        if (scanCode == 0)
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        // 先检查是否是对此前已被我们消费的 keyDown 的配对抬起：即使刚切焦点也要成对释放并消费，防本地/远端卡键。
        if (isKeyUp)
        {
            var wasConsumed = false;
            lock (_gate)
            {
                UpdateModifierState(kb.vkCode, isDown: false);
                wasConsumed = _consumedKeys.Remove((scanCode, isExtended));
            }
            if (wasConsumed)
            {
                HardwareKeySampled?.Invoke(scanCode, isExtended, true);
                return 1;
            }
            // Alt 透传（未本地消费）但按下时曾转发给远端：抬起时若仍激活，同步给远端释放并放行本地。
            if (IsAltKey(kb.vkCode) && IsForegroundCaptureReady())
            {
                HardwareKeySampled?.Invoke(scanCode, isExtended, true);
            }
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (!IsForegroundWindowActive())
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        // 实时合并真实硬件修饰键状态，杜绝因焦点切换漏接 Ctrl/Alt keyDown 导致 Ctrl+Alt+G 失效或卡键。
        var realCtrl = _ctrlHeld
            || (GetAsyncKeyState((int)VkControl) & 0x8000) != 0
            || (GetAsyncKeyState((int)VkLControl) & 0x8000) != 0
            || (GetAsyncKeyState((int)VkRControl) & 0x8000) != 0;
        var realAlt = _altHeld
            || (GetAsyncKeyState((int)VkMenu) & 0x8000) != 0
            || (GetAsyncKeyState((int)VkLMenu) & 0x8000) != 0
            || (GetAsyncKeyState((int)VkRMenu) & 0x8000) != 0;

        // 只要当前会话页可见且宿主窗口在前台，Ctrl+Alt+G 无条件响应（不依赖易抖动的 WPF _viewportFocused 或 _paused 状态）。
        if (InterceptGameMouseShortcut && realCtrl && realAlt && kb.vkCode == VkG)
        {
            GameMouseToggleRequested?.Invoke();
            return 1;
        }

        if (_paused || !(_viewportFocused || _gameMouseLocked))
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var decision = EvaluateKeyDown(kb.vkCode, realCtrl, realAlt, _isFullScreen, InterceptGameMouseShortcut);
        switch (decision)
        {
            case KeyRouteDecision.PassThrough:
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            case KeyRouteDecision.PassThroughAndReleaseRemote:
                ResetLocalTracking(requestRemoteRelease: true);
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            case KeyRouteDecision.ToggleGameMouse:
                GameMouseToggleRequested?.Invoke();
                return 1;

            case KeyRouteDecision.RevealToolbar:
                ToolbarRevealRequested?.Invoke();
                return 1;

            case KeyRouteDecision.ForwardAndPassThrough:
                // Alt 键本身放行给 Windows 以保证 Alt+Tab 切窗原生可用，同时同步转发给远端支持 Alt+S / Alt+Enter 等组合。
                lock (_gate)
                {
                    UpdateModifierState(kb.vkCode, isDown: true);
                }
                HardwareKeySampled?.Invoke(scanCode, isExtended, false);
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            default: // ForwardAndConsume
                lock (_gate)
                {
                    UpdateModifierState(kb.vkCode, isDown: true);
                    _consumedKeys.Add((scanCode, isExtended));
                }
                HardwareKeySampled?.Invoke(scanCode, isExtended, false);
                return 1;
        }
    }

    private bool IsForegroundWindowActive()
    {
        var host = _hostHwnd;
        return !_disposed
               && host != 0
               && _sessionActive
               && GetForegroundWindow() == host
               && IsWindowEnabled(host);
    }

    private bool IsForegroundCaptureReady()
        => IsForegroundWindowActive() && (_viewportFocused || _gameMouseLocked);

    private void UpdateModifierState(uint vkCode, bool isDown)
    {
        if (vkCode is VkControl or VkLControl or VkRControl) _ctrlHeld = isDown;
        else if (IsAltKey(vkCode)) _altHeld = isDown;
    }

    private static bool IsAltKey(uint vkCode) => vkCode is VkMenu or VkLMenu or VkRMenu;

    internal enum KeyRouteDecision
    {
        ForwardAndConsume,
        ForwardAndPassThrough,
        PassThrough,
        PassThroughAndReleaseRemote,
        ToggleGameMouse,
        RevealToolbar,
    }

    /// <summary>纯函数路由判定（便于单元测试覆盖全部热键与安全边界）。</summary>
    internal static KeyRouteDecision EvaluateKeyDown(uint vkCode, bool ctrlHeld, bool altHeld, bool isFullScreen, bool interceptGameMouseShortcut = true)
    {
        if (vkCode == VkF11)
            return KeyRouteDecision.PassThrough;

        if (ctrlHeld && altHeld && vkCode is VkF12 or VkHome && isFullScreen)
            return KeyRouteDecision.RevealToolbar;

        if (interceptGameMouseShortcut && ctrlHeld && altHeld && vkCode == VkG)
            return KeyRouteDecision.ToggleGameMouse;

        if (altHeld && vkCode == VkTab)
            return KeyRouteDecision.PassThroughAndReleaseRemote;

        if (vkCode is VkLWin or VkRWin && !isFullScreen)
            return KeyRouteDecision.PassThroughAndReleaseRemote;

        if (IsAltKey(vkCode))
            return KeyRouteDecision.ForwardAndPassThrough;

        return KeyRouteDecision.ForwardAndConsume;
    }

    /// <summary>归一化硬件扫描码与扩展位（修正 Right Shift 误带 E0 及虚拟键无扫描码兜底）。</summary>
    internal static (ushort ScanCode, bool IsExtended) NormalizeScanCode(uint vkCode, uint rawScanCode, bool rawExtended)
    {
        if (vkCode == VkRShift)
            return (0x36, false);

        var sc = (ushort)(rawScanCode & 0xFF);
        if (sc != 0)
            return (sc, rawExtended);

        var mapped = MapVirtualKeyW(vkCode, 4 /* MAPVK_VK_TO_VSC_EX */);
        if (mapped == 0) return (0, false);
        var ext = (mapped & 0xFF00) == 0xE000;
        return ((ushort)(mapped & 0xFF), ext);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachWindow();
    }

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc proc, nint hMod, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
