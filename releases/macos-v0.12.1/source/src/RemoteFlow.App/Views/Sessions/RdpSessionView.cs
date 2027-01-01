using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using RemoteFlow.App.Services;
using RemoteFlow.Infrastructure.Windows.WinStream;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Protocol.Rdp;
using Forms = System.Windows.Forms;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// RDP 会话视图。用 <see cref="WindowsFormsHost"/> 承载 RDP ActiveX 控件。
/// <para>
/// 时序要求：ActiveX 必须先进入可视树并创建句柄，才能配置属性与连接，
/// 因此连接动作在 <see cref="FrameworkElement.Loaded"/> 之后才发起。
/// </para>
/// </summary>
public sealed partial class RdpSessionView : ContentControl, IDisposable
{
    /// <summary>窗口尺寸变化后延迟多久再通知远端调整分辨率，避免拖拽过程中频繁重协商。</summary>
    private static readonly TimeSpan ResizeDebounce = TimeSpan.FromMilliseconds(400);

    /// <summary>聚焦 RDP 控件后、触发远端输入动作前的等待时间，让焦点交接完成。</summary>
    private static readonly TimeSpan FocusSettleDelay = TimeSpan.FromMilliseconds(50);

    private readonly RdpSession _session;
    private readonly SessionTabViewModel _viewModel;
    private readonly ILogger<RdpSessionView> _logger;
    private readonly WindowsFormsHost _host;
    private readonly DispatcherTimer _resizeTimer;
    private readonly Win32RawInputCapture _rdpEscapeHook = new();
    private HwndSource? _rdpHwndSource;
    private Window? _rdpHostWindow;

    private CancellationTokenSource? _connectCts;
    private bool _connectStarted;
    private bool _disposed;

    public RdpSessionView(RdpSession session, SessionTabViewModel viewModel, ILogger<RdpSessionView> logger)
    {
        _session = session;
        _viewModel = viewModel;
        _logger = logger;

        _host = new WindowsFormsHost
        {
            Child = session.HostControl,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        // 视图自身也必须拉伸，否则全屏后 RDP 画面缩在左上角。
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        Content = _host;

        _resizeTimer = new DispatcherTimer { Interval = ResizeDebounce };
        _resizeTimer.Tick += OnResizeTimerTick;

        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
        IsVisibleChanged += OnIsVisibleChanged;

        _viewModel.ActionRequested += OnActionRequested;
        _viewModel.GameMouseModeRequested += OnRdpGameMouseModeRequested;
        _rdpEscapeHook.UnlockedBySafety += OnRdpEscapeUnlocked;
        _session.StateChanged += OnSessionStateChanged;
    }

    private void OnRdpEscapeUnlocked(string reason)
        => Dispatcher.BeginInvoke(ReleaseRdpGameMouseMode);

    private IntPtr RdpWndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_rdpEscapeHook.ProcessWindowMessage(msg, wParam, lParam))
            handled = true;
        return IntPtr.Zero;
    }

    private void AttachRdpEscapeHook()
    {
        var win = Window.GetWindow(this);
        if (win is null || ReferenceEquals(win, _rdpHostWindow)) return;
        DetachRdpEscapeHook();

        _rdpHostWindow = win;
        _rdpHostWindow.Deactivated += OnRdpHostDeactivated;
        _rdpHwndSource = PresentationSource.FromVisual(win) as HwndSource;
        if (_rdpHwndSource is not null)
        {
            _rdpHwndSource.AddHook(RdpWndProcHook);
            _rdpEscapeHook.AttachWindow(_rdpHwndSource.Handle);
        }
    }

    private void DetachRdpEscapeHook()
    {
        if (_rdpHwndSource is not null)
        {
            _rdpHwndSource.RemoveHook(RdpWndProcHook);
            _rdpHwndSource = null;
        }
        if (_rdpHostWindow is not null)
        {
            _rdpHostWindow.Deactivated -= OnRdpHostDeactivated;
            _rdpHostWindow = null;
        }
        _rdpEscapeHook.DetachWindow();
    }

    private void OnRdpGameMouseModeRequested(bool enable)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnRdpGameMouseModeRequested(enable));
            return;
        }

        if (enable && _session.State == ConnectionState.Connected && IsVisible)
        {
            AttachRdpEscapeHook();
            // 用 RIDEV_INPUTSINK 硬件键盘监听保证即便 mstscax 抢占焦点，Ctrl+Alt+G / Win / Alt+Tab 仍 100% 强制退出。
            _rdpEscapeHook.EnterKeyboardEscapeOnly();
            _session.TrySetRelativeMouseMode(true);
            var tl = _host.PointToScreen(new Point(0, 0));
            var br = _host.PointToScreen(new Point(_host.ActualWidth, _host.ActualHeight));
            var rect = new ClipRect { Left = (int)tl.X, Top = (int)tl.Y, Right = (int)br.X, Bottom = (int)br.Y };
            if (rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                ClipCursor(ref rect);
            }
            _viewModel.SetGameMouseModeVisual(true);
        }
        else
        {
            ReleaseRdpGameMouseMode();
        }
    }

    private void OnRdpHostDeactivated(object? sender, EventArgs e) => ReleaseRdpGameMouseMode();

    private void ReleaseRdpGameMouseMode()
    {
        _rdpEscapeHook.ExitGameMode(null);
        try { ClipCursor(IntPtr.Zero); } catch { }
        _session.TrySetRelativeMouseMode(false);
        _viewModel.SetGameMouseModeVisual(false);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Tab 切换会反复触发 Loaded，只在首次真正发起连接。
        if (_connectStarted)
        {
            ScheduleDisplayUpdate();
            return;
        }

        _connectStarted = true;
        _connectCts = new CancellationTokenSource();
        UpdateHostVisibility(_session.State);

        ApplyOpaqueSurface();
        if (ThemeService.Instance is { } theme)
        {
            theme.AppearanceChanged += OnAppearanceChanged;
        }

        // 确保首帧 Arrange/Render 布局已完成再读取像素尺寸，避免连接握手拿到 0×0 回落到 1024×768，
        // 随后登录后又猛地拉大分辨率触发远端 Windows WM_DISPLAYCHANGE 抖动（导致远端聊天/编辑器滚动条重置到开头）。
        if (ActualWidth < 200 || ActualHeight < 200)
        {
            await WaitForLayoutReadyAsync();
        }
        if (_disposed) return;

        _session.SetSmartSizing(_viewModel.ScaleToFit);
        UpdateDisplaySize();
        await _session.ConnectAsync(_connectCts.Token);
    }

    private async Task WaitForLayoutReadyAsync()
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        if (_disposed || (ActualWidth >= 200 && ActualHeight >= 200))
        {
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLayoutUpdated(object? s, EventArgs args)
        {
            if (ActualWidth >= 200 && ActualHeight >= 200)
            {
                tcs.TrySetResult();
            }
        }

        LayoutUpdated += OnLayoutUpdated;
        try
        {
            if (ActualWidth >= 200 && ActualHeight >= 200) return;
            await Task.WhenAny(tcs.Task, Task.Delay(350));
        }
        finally
        {
            LayoutUpdated -= OnLayoutUpdated;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged && !e.HeightChanged) return;
        if (ActualWidth < 200 || ActualHeight < 200) return;
        ScheduleDisplayUpdate();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            ScheduleDisplayUpdate();
        }
        else
        {
            ReleaseRdpGameMouseMode();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleDisplayUpdate();
    }

    /// <summary>
    /// 连接阶段隐藏原生控件：ActiveX 窗口总在 WPF 内容之上（airspace），连上之前它只画一块白底，
    /// 会盖住会话页的「正在连接」提示层。用 Hidden 而不是 Collapsed：保留布局尺寸，分辨率计算不受影响；
    /// 控件句柄仍在，连接照常进行。自动重连期间控件自己画重连界面，保持显示。
    /// </summary>
    private void UpdateHostVisibility(ConnectionState state)
    {
        var visibility = state is ConnectionState.Idle or ConnectionState.Connecting ? Visibility.Hidden : Visibility.Visible;
        if (_host.Visibility != visibility)
        {
            _host.Visibility = visibility;
        }
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
            {
                UpdateHostVisibility(e.NewState);
            }
        });

        // 仅当登录期间窗口真实发生了尺寸变化（由 RdpSession 内部去重判定）才补发一次；
        // 尺寸未变时不重复发送 UpdateSessionDisplaySettings，避免远端 Windows 无谓触发 WM_DISPLAYCHANGE。
        if (e.NewState == ConnectionState.Connected)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _session.SetSmartSizing(_viewModel.ScaleToFit);
                UpdateDisplaySize();
            });
        }
    }

    private void ScheduleDisplayUpdate()
    {
        if (_disposed || _session.Profile.Rdp.DisplayMode != RdpDisplayMode.FitToWindow)
        {
            return;
        }

        // 重启计时器：只有尺寸稳定下来之后才通知远端，避免拖拽期间反复重协商分辨率。
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        UpdateDisplaySize();
    }

    private void UpdateDisplaySize()
    {
        if (_disposed || !IsVisible || ActualWidth < 200 || ActualHeight < 200)
        {
            return;
        }

        var win = Window.GetWindow(this);
        if (win?.WindowState == WindowState.Minimized)
        {
            return;
        }

        // ActiveX 使用物理像素，WPF 使用设备无关单位，跨 DPI 时必须换算，
        // 否则在 125% / 150% 缩放下远程桌面分辨率会偏小。
        var scale = VisualTreeHelper.GetDpi(this);
        var width = (int)Math.Round(ActualWidth * scale.DpiScaleX);
        var height = (int)Math.Round(ActualHeight * scale.DpiScaleY);

        _session.UpdateDisplaySize(width, height, scale.DpiScaleX);
    }

    private async void OnActionRequested(object? sender, SessionAction action)
    {
        switch (action)
        {
            case SessionAction.ToggleScaling:
                _session.SetSmartSizing(_viewModel.ScaleToFit);
                break;

            case SessionAction.SendCtrlAltDelete:
                try
                {
                    await SendCtrlAltDeleteAsync();
                }
                catch (Exception ex)
                {
                    // async void 事件处理器：吞掉并记录异常，避免未观察异常击穿 UI。
                    _logger.LogWarning(ex, "RDP 会话 {SessionId} “发送 Ctrl+Alt+Del”失败", _session.SessionId);
                }
                break;

            case SessionAction.LaunchTaskManager:
                try
                {
                    await LaunchTaskManagerAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "RDP 会话 {SessionId} “启动任务管理器”失败", _session.SessionId);
                }
                break;

            case SessionAction.ReturnFocusToSession:
                ReturnFocusToRemoteSurface();
                break;
        }
    }

    /// <summary>
    /// Flyout / 下拉等浮层关闭后把键盘焦点还给 RDP 画面：
    /// 置前主窗 → 聚焦控件 → SetFocus 兜底。RDP 接收不到键时，多半是焦点仍停在浮层上。
    /// </summary>
    private void ReturnFocusToRemoteSurface()
    {
        if (_disposed)
        {
            return;
        }

        BringHostWindowToForeground();

        var control = _session.HostControl;
        if (control is null || control.IsDisposed || !control.IsHandleCreated)
        {
            return;
        }

        control.Focus();
        if (GetFocus() != control.Handle)
        {
            SetFocus(control.Handle);
        }
    }

    private async Task LaunchTaskManagerAsync()
    {
        var control = await PrepareRdpControlForRemoteInputAsync("启动任务管理器");
        if (control is null)
        {
            return;
        }

        _session.LaunchTaskManager();
    }

    /// <summary>
    /// 向远程会话发送 Ctrl+Alt+Del。
    /// <para>
    /// RDP 控件没有直接的注入 API，其约定是把本机的 <b>Ctrl+Alt+End</b> 翻译成
    /// 远端的 Ctrl+Alt+Del（本机的真实 Ctrl+Alt+Del 会被 Windows 安全桌面拦截，
    /// 永远送不到远端）。因此这里用 SendKeys.SendWait 在 UI 线程合成一次
    /// Ctrl+Alt+End（SendKeys 表达式 <c>^%{END}</c>），由 mstsc 控件转发给远端。
    /// </para>
    /// </summary>
    private Task SendCtrlAltDeleteAsync() =>
        SendKeyComboAsync("Ctrl+Alt+Del", "^%{END}");

    /// <summary>
    /// 触发远端输入动作前的统一准备：
    /// 置前主窗口 → 聚焦 RDP 控件 → 延时稳定 → SetFocus 钉住焦点。
    /// <para>
    /// 全屏时工具条是 Popup（独立顶层窗口），点击其按钮后 Popup 持有前台与键盘焦点；
    /// 若不先把承载 RDP ActiveX 的主窗口带回前台并让 RDP 控件取得焦点，后续动作会被控件拒绝
    /// 或落到其它元素。返回就绪的宿主控件；任一前置条件不满足时返回 null
    /// （已记录日志）。只能在 UI 线程调用（命令 / 事件触发）。
    /// </para>
    /// </summary>
    private async Task<Forms.Control?> PrepareRdpControlForRemoteInputAsync(string actionName)
    {
        if (_disposed)
        {
            return null;
        }

        _logger.LogInformation(
            "RDP 会话 {SessionId} 收到“{ActionName}”注入请求，当前状态 {State}",
            _session.SessionId, actionName, _session.State);

        if (_session.State != ConnectionState.Connected)
        {
            _logger.LogWarning(
                "RDP 会话 {SessionId} 忽略“{ActionName}”：当前状态 {State}，非已连接",
                _session.SessionId, actionName, _session.State);
            return null;
        }

        var control = _session.HostControl;
        if (control is null)
        {
            _logger.LogWarning(
                "RDP 会话 {SessionId} 无法“{ActionName}”：RDP 宿主控件为 null",
                _session.SessionId, actionName);
            return null;
        }

        if (control.IsDisposed || !control.IsHandleCreated)
        {
            _logger.LogWarning(
                "RDP 会话 {SessionId} 无法“{ActionName}”：RDP 宿主控件未就绪（IsDisposed={IsDisposed}, IsHandleCreated={IsHandleCreated}）",
                _session.SessionId, actionName, control.IsDisposed, control.IsHandleCreated);
            return null;
        }

        // 1) 先把承载 RDP ActiveX 的主窗口带到前台，再聚焦控件，避免 Popup 抢走前台。
        BringHostWindowToForeground();

        // 2) 让 RDP 控件请求键盘焦点。Focus() 返回 false 不代表最终失败，
        //    后续注入前还会用 SetFocus 强制把焦点钉到控件句柄上兜底。
        var focusResult = control.Focus();
        _logger.LogInformation(
            "RDP 会话 {SessionId} “{ActionName}”宿主窗口已置前，HostControl.Focus()={FocusResult}",
            _session.SessionId, actionName, focusResult);

        // 3) 焦点稳定后再注入。WPF/WinForms 焦点交接有异步时序，立即注入
        //    可能抢在焦点真正落到 RDP 控件之前。
        await Task.Delay(FocusSettleDelay);

        // 延迟期间会话可能被关闭 / 断开 / 控件被销毁，注入前复检，避免把按键发到已释放的控件上。
        if (_disposed || _session.State != ConnectionState.Connected
            || control.IsDisposed || !control.IsHandleCreated)
        {
            _logger.LogWarning(
                "RDP 会话 {SessionId} 取消“{ActionName}”：延时后视图已释放 / 状态已变化 / 控件不可用（State={State}, IsDisposed={IsDisposed}, IsHandleCreated={IsHandleCreated}）",
                _session.SessionId, actionName, _session.State, control.IsDisposed, control.IsHandleCreated);
            return null;
        }

        // 4) 注入前把键盘焦点钉在 RDP 控件句柄上（覆盖延时期间焦点管理器把焦点移回
        //    工具条 / 其它元素的场景），并记录实际焦点句柄，便于无反应时定位。
        if (GetFocus() != control.Handle)
        {
            _logger.LogInformation(
                "RDP 会话 {SessionId} “{ActionName}”当前焦点不在控件句柄上，执行 SetFocus（控件句柄 {ControlHandle}）",
                _session.SessionId, actionName, control.Handle);
            SetFocus(control.Handle);
        }

        _logger.LogInformation(
            "RDP 会话 {SessionId} “{ActionName}”延时后焦点句柄 {FocusHandle}，控件句柄 {ControlHandle}（两者一致即已聚焦）",
            _session.SessionId, actionName, GetFocus(), control.Handle);

        return control;
    }

    /// <summary>
    /// 用 <see cref="System.Windows.Forms.SendKeys.SendWait"/> 在 UI 线程合成 Ctrl+Alt+End，
    /// 由已聚焦的 RDP 控件翻译为远端 Ctrl+Alt+Del。
    /// </summary>
    private async Task SendKeyComboAsync(string actionName, string sendKeysExpression)
    {
        var control = await PrepareRdpControlForRemoteInputAsync(actionName);
        if (control is null)
        {
            return;
        }

        _logger.LogInformation(
            "RDP 会话 {SessionId} 开始 SendWait({SendKeysExpression}) 注入“{ActionName}”",
            _session.SessionId, sendKeysExpression, actionName);
        try
        {
            Forms.SendKeys.SendWait(sendKeysExpression);
            _logger.LogInformation(
                "RDP 会话 {SessionId} SendWait({SendKeysExpression}) 注入“{ActionName}”完成",
                _session.SessionId, sendKeysExpression, actionName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "RDP 会话 {SessionId} SendWait({SendKeysExpression}) 注入“{ActionName}”抛出异常",
                _session.SessionId, sendKeysExpression, actionName);
        }
    }

    /// <summary>
    /// 把承载本视图的主窗口带到前台（还原最小化 → WPF Activate → SetForegroundWindow 兜底）。
    /// <para>
    /// 全屏药丸是 Popup 独立顶层窗口，点击其按钮后 Popup 持有前台；而 SendKeys.SendWait
    /// 把按键投递给前台窗口中持有键盘焦点的控件，因此必须先让主窗口抢回前台。置前失败
    /// 不致命：下方 Focus / SetFocus 仍会尽力把焦点交给 RDP 控件，故失败仅记日志、不抛。
    /// </para>
    /// </summary>
    private void BringHostWindowToForeground()
    {
        try
        {
            var window = System.Windows.Window.GetWindow(this);
            if (window is null)
            {
                _logger.LogInformation(
                    "RDP 会话 {SessionId} 无法置前宿主窗口：未能定位所属 Window",
                    _session.SessionId);
                return;
            }

            // 最小化时先还原，否则激活不会落到可见窗口。
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            // WPF 激活遵守前台切换规则；随后用 SetForegroundWindow 兜底，覆盖
            // Popup 占用前台导致 Activate 被系统吞掉的情况。
            window.Activate();

            var hwnd = new WindowInteropHelper(window).Handle;
            var foregroundResult = hwnd != nint.Zero && SetForegroundWindow(hwnd);
            _logger.LogInformation(
                "RDP 会话 {SessionId} 宿主窗口置前完成（Hwnd={Hwnd}, SetForegroundWindow={Result}）",
                _session.SessionId, hwnd, foregroundResult);
        }
        catch (Exception ex)
        {
            // 置前失败不阻断后续 Focus + 注入流程；记录后由下方 Focus / SetFocus 兜底。
            _logger.LogWarning(ex, "RDP 会话 {SessionId} 宿主窗口置前失败", _session.SessionId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Loaded -= OnLoaded;
        SizeChanged -= OnSizeChanged;
        IsVisibleChanged -= OnIsVisibleChanged;
        _viewModel.ActionRequested -= OnActionRequested;
        _viewModel.GameMouseModeRequested -= OnRdpGameMouseModeRequested;
        _rdpEscapeHook.UnlockedBySafety -= OnRdpEscapeUnlocked;
        _session.StateChanged -= OnSessionStateChanged;
        ReleaseRdpGameMouseMode();
        DetachRdpEscapeHook();
        _rdpEscapeHook.Dispose();
        if (ThemeService.Instance is { } theme)
        {
            theme.AppearanceChanged -= OnAppearanceChanged;
        }

        _resizeTimer.Stop();
        _resizeTimer.Tick -= OnResizeTimerTick;

        _connectCts?.Cancel();
        _connectCts?.Dispose();
        _connectCts = null;

        // 先摘掉 Child 再释放宿主，避免 WindowsFormsHost 连同会话持有的
        // ActiveX 控件一起销毁——控件的生命周期由 RdpSession 负责。
        _host.Child = null;
        _host.Dispose();
    }

    // ── 玻璃外观下的不透明合成 ────────────────────────────────────

    private const int GwlExStyle = -20;
    private const nint WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;

    private void OnAppearanceChanged(object? sender, EventArgs e) => Dispatcher.Invoke(ApplyOpaqueSurface);

    /// <summary>
    /// 玻璃外观（亚克力 / 云母）下主窗口把 DWM 边框扩展到了整个客户区，子窗口里用 GDI 画出的像素
    /// 不带 Alpha，会被 DWM 当成透明、透出窗口材质——画面发白几乎看不见。
    /// 新系统的 RDP 走硬件加速路径不受影响；Windows Server 2003 这类老服务器只有 GDI 位图路径，必现。
    /// 把 ActiveX 宿主设为分层子窗口（整体不透明度 255），DWM 即按不透明表面合成它及其子窗口。
    /// 纯色外观下不需要，保持原样。
    /// </summary>
    private void ApplyOpaqueSurface()
    {
        if (_disposed || _session.HostControl is not { IsDisposed: false, IsHandleCreated: true } control)
        {
            return;
        }

        var hwnd = control.Handle;
        var style = GetWindowLongPtr(hwnd, GwlExStyle);
        var glass = ThemeService.Instance?.IsGlass == true;

        if (glass && (style & WsExLayered) == 0)
        {
            SetWindowLongPtr(hwnd, GwlExStyle, style | WsExLayered);
            if (!SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha))
            {
                _logger.LogWarning("RDP 宿主窗口设置分层属性失败（错误 {Error}），玻璃外观下老服务器画面可能发白", Marshal.GetLastPInvokeError());
            }
        }
        else if (!glass && (style & WsExLayered) != 0)
        {
            SetWindowLongPtr(hwnd, GwlExStyle, style & ~WsExLayered);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hWnd, int index, nint value);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(nint hWnd, uint colorKey, byte alpha, uint flags);

    // ── 焦点互操作 ────────────────────────────────────────────────

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint SetFocus(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetFocus();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref ClipRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(IntPtr lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct ClipRect { public int Left, Top, Right, Bottom; }
}
