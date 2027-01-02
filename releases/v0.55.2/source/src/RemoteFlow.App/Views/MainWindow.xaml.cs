using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using RemoteFlow.App.Services;
using RemoteFlow.App.Views.Pages;
using RemoteFlow.App.Views.Dialogs;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Views;

/// <summary>
/// 主窗口。使用自定义标题栏（WindowChrome），因此最小化/最大化/关闭需要自行处理。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>低于该宽度时自动收起右侧详情面板（产品设计文档 §7.11 响应式规则）。</summary>
    private const double DetailPanelBreakpoint = 1200;

    private readonly MainViewModel _viewModel;
    private readonly AppSettings _settings;
    private readonly IDialogService _dialogs;

    /// <summary>是否为真正的退出（而非最小化到托盘）。</summary>
    private bool _isExiting;

    private readonly System.Windows.Threading.DispatcherTimer _p2pToastTimer;
    private readonly System.Windows.Threading.DispatcherTimer _p2pStatusTimer;

    /// <summary>
    /// 无边框完全全屏生效中（非 null 即 WindowStyle / ResizeMode 已被改写）。
    /// 只表示「是否去边框」；「是否处于某个全屏档」由 <see cref="_windowViewMode"/> 表达。
    /// </summary>
    private (WindowStyle Style, ResizeMode Resize)? _screenFullChrome;

    /// <summary>离开常规档前的窗口状态，回到常规档时还原。</summary>
    private WindowState? _preFullScreenWindowState;

    /// <summary>离开常规档前的窗口位置与尺寸。进入无边框后 WPF 记忆的还原尺寸会被改写，故自行留底。</summary>
    private Rect _preFullScreenBounds = Rect.Empty;

    /// <summary>正在按档位改窗口（程序化设置 WindowState），用于抑制「用户手动还原」的误判。</summary>
    private bool _applyingViewMode;

    /// <summary>已落地的档位，与 ViewModel 的 ViewMode 对齐。</summary>
    private SessionViewMode _windowViewMode = SessionViewMode.Normal;

    /// <summary>是否处于无边框完全全屏（去掉了窗口边框与标题栏）。</summary>
    private bool IsBorderlessActive => _screenFullChrome is not null;

    public MainWindow(MainViewModel viewModel, AppSettings settings, IDialogService dialogs)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _settings = settings;
        _dialogs = dialogs;
        DataContext = viewModel;

        UpdateRootPadding();

        // 玻璃外观：主窗口按设置使用云母或亚克力；纯色或系统不支持时保持原样。
        WindowBackdrop.Attach(this, isMainWindow: true);

        // 全局 Ctrl+K：跳到连接工作台并聚焦页内搜索（标题栏搜索框已按概念稿 v0.2 移除）。
        viewModel.FocusSearchRequested += (_, _) =>
        {
            if (viewModel.CurrentPage != NavigationPage.Connections)
            {
                viewModel.NavigateToCommand.Execute(NavigationPage.Connections);
            }

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (FindDescendant<ConnectionsPage>(this) is { } page)
                {
                    page.FocusFilter();
                }
            });
        };

        // 会话工具条的按钮与 F11 都只改 ViewMode，真正的窗口形态在这里响应。
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += (_, _) => UpdateNewTabButtonVisibility();

        _p2pToastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _p2pToastTimer.Tick += (_, _) =>
        {
            _p2pToastTimer.Stop();
            P2pPresenceToast.Visibility = Visibility.Collapsed;
        };
        _p2pStatusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _p2pStatusTimer.Tick += (_, _) =>
        {
            _p2pStatusTimer.Stop();
            P2pPresenceStatusBlock.Visibility = Visibility.Collapsed;
        };
        viewModel.ConnectionsPage.P2pPresenceNoticeRaised += OnP2pPresenceNoticeRaised;
        Activated += (_, _) => _viewModel.ConnectionsPage.RefreshOnlineP2pPeersIfStale();
        Closed += (_, _) =>
        {
            _p2pToastTimer.Stop();
            _p2pStatusTimer.Stop();
            viewModel.ConnectionsPage.P2pPresenceNoticeRaised -= OnP2pPresenceNoticeRaised;
        };

        // 关闭会话是一次打断性的上下文切换（跳到另一个会话或回工作区）——退出全屏
        // 回到常驻条，让用户看清被切到哪。主动切换会话（不涉及移除）则保持全屏。
        ((INotifyCollectionChanged)viewModel.Tabs).CollectionChanged += OnTabsCollectionChanged;

        SizeChanged += OnWindowSizeChanged;
        PreviewMouseDown += OnWindowPreviewMouseDownForBack;
        StateChanged += OnWindowStateChanged;
        Loaded += (_, _) =>
        {
            TabStripHost.SizeChanged += OnTabStripHostSizeChanged;
            Dispatcher.BeginInvoke(
                () =>
                {
                    EvaluateSessionTabLayout();
                    RefreshTabDividers();
                },
                System.Windows.Threading.DispatcherPriority.Loaded);

            // 窗口画出来之后再问是否恢复上次的会话，避免对话框盖在一片空白窗口上。
            Dispatcher.BeginInvoke(
                async () => await _viewModel.PrepareRestoreSessionsAsync(),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };

        // 设置里改了会话标签显示方式：立刻按新方式重新判定。
        SettingsPageViewModel.SettingsSaved += OnSettingsSaved;
        Closed += (_, _) => SettingsPageViewModel.SettingsSaved -= OnSettingsSaved;

        // RDP / VNC 会话内嵌原生 HWND，键盘焦点在里面时会把普通按键（含 F11）
        // 直接转发给远端，WPF 的 OnPreviewKeyDown 与线程消息预处理都拦不到。
        // 用低级键盘钩子在系统层拦 F11，仅当本窗口为前台且正显示会话时消费。
        _lowLevelKeyboardProc = LowLevelKeyboardHook;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            InstallKeyboardHook();

            // 首次显示前把窗口收进所在显示器工作区：默认 1560×940 在小分辨率屏上
            // 会超出可视区、标题栏被顶出屏幕，导致既无法拖动也无法点窗口按钮。
            FitInitialWindow();
        };
    }

    private const int WhKeyboardLl = 13;
    private const int HcAction = 0;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkF11 = 0x7A;
    private const int VkF12 = 0x7B;
    private const int VkHome = 0x24;

    internal event EventHandler? ToolbarRevealRequested;

    internal void RequestToolbarReveal()
        => Dispatcher.BeginInvoke(() => ToolbarRevealRequested?.Invoke(this, EventArgs.Empty));
    private int _toolbarRevealKey;
    /// <summary>
    /// 已按下、尚未收到抬起的键。用于抑制长按自动重复——F11 改成逐档循环后，
    /// 自动重复会连跳两档，比「被吞掉」更刺眼。
    /// </summary>
    private int _keyDownVk;
    private DateTime _keyDownAt = DateTime.MinValue;

    private nint _hwnd;
    private nint _keyboardHook;
    private LowLevelKeyboardProc? _lowLevelKeyboardProc;

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    private void InstallKeyboardHook()
    {
        if (_keyboardHook != 0 || _lowLevelKeyboardProc is null)
        {
            return;
        }

        // LL 钩子的 proc 在本进程内，hMod 传 exe 基址（GetModuleHandle(NULL)）即可。
        _keyboardHook = NativeMethods.SetWindowsHookEx(
            WhKeyboardLl, _lowLevelKeyboardProc, NativeMethods.GetModuleHandle(null), 0);
    }

    private void RemoveKeyboardHook()
    {
        if (_keyboardHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
    }

    private nint LowLevelKeyboardHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode != HcAction)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // 找回快捷键的抬起与按下成对消费；F11 抬起只清除重复标记并放行。
        if (wParam == WmKeyUp || wParam == WmSysKeyUp)
        {
            if (Marshal.ReadInt32(lParam) == _toolbarRevealKey)
            {
                _toolbarRevealKey = 0;
                return 1;
            }

            if (Marshal.ReadInt32(lParam) == _keyDownVk)
            {
                _keyDownVk = 0;
            }

            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        if (wParam != WmKeyDown && wParam != WmSysKeyDown)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        var vkCode = Marshal.ReadInt32(lParam);
        if (_toolbarRevealKey == vkCode)
        {
            return 1;
        }

        if (vkCode is VkF12 or VkHome
            && NativeMethods.GetForegroundWindow() == _hwnd
            && _viewModel.IsScreenFull
            && _viewModel.SelectedTab is SessionTabViewModel
            && (NativeMethods.GetAsyncKeyState(0x11) & 0x8000) != 0
            && (NativeMethods.GetAsyncKeyState(0x12) & 0x8000) != 0
            && (NativeMethods.GetAsyncKeyState(0x10) & 0x8000) == 0
            && (NativeMethods.GetAsyncKeyState(0x5B) & 0x8000) == 0
            && (NativeMethods.GetAsyncKeyState(0x5C) & 0x8000) == 0)
        {
            if (_toolbarRevealKey != vkCode)
            {
                _toolbarRevealKey = vkCode;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (NativeMethods.GetForegroundWindow() == _hwnd
                        && _viewModel.IsScreenFull
                        && _viewModel.SelectedTab is SessionTabViewModel)
                    {
                        ToolbarRevealRequested?.Invoke(this, EventArgs.Empty);
                    }
                }));
            }

            return 1;
        }

        if (vkCode != VkF11)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // 仅当本窗口为前台、且当前是会话 Tab 时才拦截；否则放行给远端 / 其他应用。
        var consume = NativeMethods.GetForegroundWindow() == _hwnd
                      && _viewModel.SelectedTab is SessionTabViewModel;

        if (!consume)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // 标记必须在这里<b>同步</b>落下：改成异步分发的话，RDP 渲染繁忙时队列延迟
        // 可能超过按下到抬起的间隔，keyup 会清到一个尚未赋值的标记，导致下一次
        // 真实按键被误判成长按而吞掉。
        if (!MarkKeyDown(vkCode))
        {
            return 1; // 长按自动重复：吞掉，但不改档位。
        }

        // 钩子回调必须快速返回，切回 UI 线程再改档位。
        Dispatcher.BeginInvoke(new Action(() => _viewModel.AdvanceSessionView()));
        return 1;
    }

    /// <summary>
    /// 处理会话全屏热键（F11 逐档循环）。仅当前选中的是会话 Tab 时响应。
    /// <see cref="OnPreviewKeyDown"/>（焦点在 WPF 元素上时）与低级键盘钩子
    /// （焦点在内嵌 HWND 里时）共用此方法，靠 <see cref="_keyDownVk"/> 抑制长按重复。
    /// <para>
    /// Esc 不在此列：全屏档下它曾经被吞掉用于退出全屏，导致误触且无法送达远端，
    /// 现已完全移出全屏链路，正常放行给会话。
    /// </para>
    /// <returns>已消费该按键返回 true。</returns>
    /// </summary>
    private bool TryHandleFullScreenHotkey(int virtualKey)
    {
        if (virtualKey != VkF11)
        {
            return false;
        }

        if (_viewModel.SelectedTab is not SessionTabViewModel)
        {
            return false;
        }

        // 长按自动重复：按住不放时只进一档，重复的 KeyDown 直接吞掉。
        if (!MarkKeyDown(virtualKey))
        {
            return true;
        }

        _viewModel.AdvanceSessionView();
        return true;
    }

    /// <summary>
    /// 记下这次 KeyDown。<b>必须同步调用</b>（钩子回调内直接调，不要塞进 Dispatcher），
    /// 否则抬手事件可能先于标记落地被处理，标记清不掉，下一次真实按键会被误判成重复。
    /// <para>
    /// 同一键在收到抬手前再次按下 = 长按自动重复，返回 false。1 秒兜底：若因失焦等原因
    /// 漏掉了 KeyUp，标记不会永久卡住导致 F11 从此失效。按键抬起由
    /// <see cref="LowLevelKeyboardHook"/> 同步清除。
    /// </para>
    /// </summary>
    /// <returns>本次是一次新的按下返回 true；长按重复返回 false。</returns>
    private bool MarkKeyDown(int virtualKey)
    {
        var now = DateTime.UtcNow;
        if (_keyDownVk == virtualKey && (now - _keyDownAt).TotalMilliseconds < 1000)
        {
            return false;
        }

        _keyDownVk = virtualKey;
        _keyDownAt = now;
        return true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ViewMode):
                ApplyViewMode(_viewModel.ViewMode);
                break;

            case nameof(MainViewModel.CurrentPage):
                UpdateNewTabButtonVisibility();
                // 侧栏换页时选中的标签不变，变的是标签里的页面内容：同样要刷新自动化树。
                Dispatcher.BeginInvoke(
                    RefreshContentAutomationTree,
                    System.Windows.Threading.DispatcherPriority.Background);
                break;

            case nameof(MainViewModel.IsSessionSelected):
                UpdateSearchBoxMode();
                break;

            case nameof(MainViewModel.SelectedTab):
                // 新建 / 右键 / Ctrl+Tab / 关闭回退都可能选中视口外的标签。
                // 等容器生成和布局完成后再请求 BringIntoView，原生滚动条保持隐藏，
                // 两侧箭头会由随后触发的 ScrollChanged 自动刷新。
                Dispatcher.BeginInvoke(
                    () =>
                    {
                        EnsureSelectedTabVisible();
                        RefreshTabDividers();
                    },
                    System.Windows.Threading.DispatcherPriority.Loaded);
                Dispatcher.BeginInvoke(
                    RefreshContentAutomationTree,
                    System.Windows.Threading.DispatcherPriority.Background);
                UpdateNewTabButtonVisibility();
                break;
        }
    }

    /// <summary>
    /// 窄窗口、或正在看会话（标题栏右侧要放会话工具）时，搜索框收成放大镜图标；Ctrl+K 照常可用。
    /// </summary>
    private void UpdateSearchBoxMode()
    {
        var compact = ActualWidth < CompactSearchBelowWidth || _viewModel.IsSessionSelected;
        CommandSearchButton.Tag = compact ? "Compact" : null;
        CommandSearchButton.Width = compact ? 34 : 270;
    }

    /// <summary>
    /// 标题栏「+」与页面自己的「新建连接 / 新建凭据」是同一件事：停在这两个页面时只留页面上的主按钮，
    /// 其余场景（会话、首页、设置等）仍由「+」提供新建入口。
    /// </summary>
    private void UpdateNewTabButtonVisibility()
    {
        var pageHasOwnButton = _viewModel.SelectedTab is PageTabViewModel
                               && _viewModel.CurrentPage is NavigationPage.Connections or NavigationPage.Favorites
                                   or NavigationPage.Recent or NavigationPage.Credentials;
        NewTabButton.Visibility = pageHasOwnButton ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 内容区的页面 / 会话一直保留，靠容器可见性切换。WPF 不会因可见性变化刷新自动化树，
    /// 读屏软件和界面自动化于是看不到新显示的页面（切到设置后整页找不到控件）。切换后重建这一子树。
    /// </summary>
    private void RefreshContentAutomationTree()
    {
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(ContentHost);
        if (peer is null)
        {
            return; // 没有自动化客户端在读：无需处理，首次读取时会现建
        }

        ResetSubtree(peer, depth: 0);
    }

    /// <summary>页面根元素在内容区下方第三、四层：往下重置几层缓存，再往下由各层按需重建。</summary>
    private static void ResetSubtree(System.Windows.Automation.Peers.AutomationPeer peer, int depth)
    {
        peer.ResetChildrenCache();
        peer.InvalidatePeer();
        if (depth >= 4)
        {
            return;
        }

        foreach (var child in peer.GetChildren() ?? [])
        {
            ResetSubtree(child, depth + 1);
        }
    }

    /// <summary>
    /// Tab 集合变化。有会话 Tab 被<b>移除</b>（= 关闭会话）且当前处于全屏档时，回到常规档。
    /// 关闭当前会话后 MainViewModel 会自动选中另一个会话或回工作区——这次上下文切换
    /// 应当在常驻条模式下发生，让用户看清自己被切到哪。主动切换会话不移除 Tab，不受影响。
    /// </summary>
    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Remove
            && e.OldItems?.OfType<SessionTabViewModel>().Any() == true
            && _viewModel.IsSessionFullScreen)
        {
            _viewModel.ResetSessionView();
        }

        // 会话数量变化可能跨过紧凑阈值；等布局稳定后再判定模式并刷新标签智能分隔线。
        Dispatcher.BeginInvoke(
            () =>
            {
                EvaluateSessionTabLayout();
                RefreshTabDividers();
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>正在以代码把全屏窗口按回显示器边界，抑制 <see cref="Window.LocationChanged"/> 递归。</summary>
    private bool _snappingFullScreen;

    /// <summary>
    /// 按档位调整窗口形态。<see cref="SessionViewMode.WindowFull"/> 走普通最大化——保留
    /// 标题栏与窗口边框，WindowChrome 的溢出由 <see cref="UpdateRootPadding"/> 补 8px；
    /// <see cref="SessionViewMode.ScreenFull"/> 才去边框铺满显示器。
    /// </summary>
    private void ApplyViewMode(SessionViewMode mode)
    {
        if (_windowViewMode == mode)
        {
            return;
        }

        _applyingViewMode = true;
        try
        {
            // 离开常规档时留底窗口原态，供回到常规档时精确还原。
            // 采样点必须在「离开常规档」而不是「进入无边框」——否则窗口最大化档
            // 与完全全屏之间来回切时，留底值会被无边框那一步冲掉。
            if (_windowViewMode == SessionViewMode.Normal && mode != SessionViewMode.Normal)
            {
                _preFullScreenWindowState = WindowState;
                _preFullScreenBounds = WindowState == WindowState.Maximized
                    ? RestoreBounds
                    : new Rect(Left, Top, Width, Height);
            }

            if (mode == SessionViewMode.ScreenFull)
            {
                if (!IsBorderlessActive)
                {
                    EnterBorderlessFullScreen();
                }
            }
            else if (IsBorderlessActive)
            {
                ExitBorderlessFullScreen();
            }

            if (mode == SessionViewMode.WindowFull)
            {
                WindowState = WindowState.Maximized;
            }
            else if (mode == SessionViewMode.Normal)
            {
                RestoreWindowFromFullScreen();
            }

            _windowViewMode = mode;
        }
        finally
        {
            _applyingViewMode = false;
        }

        UpdateRootPadding();
    }

    /// <summary>
    /// 进入无边框完全全屏。
    /// <para>
    /// <b>不用 <see cref="WindowState.Maximized"/></b>：无边框窗口最大化时 WPF 会
    /// 向四周各溢出约 8px，导致远端画面底部（含目标系统任务栏）和右侧被裁掉。
    /// </para>
    /// <para>
    /// <b>也不走 <see cref="Window.Left"/> / <see cref="Window.Top"/> 等 DIU 属性定位</b>：
    /// PerMonitorV2 下这些属性的 DIU 空间随所在显示器缩放而变；而且在 WindowState /
    /// WindowStyle 刚切换、HWND 尚未稳定关联到目标显示器时，
    /// <see cref="PresentationSource"/> 的 <c>TransformFromDevice</c> 是旧值——
    /// 换算出的边界会差几像素，后果是：
    /// <list type="number">
    ///   <item>窗口与显示器矩形没有<b>严格重合</b> → 系统不认作全屏 →
    ///     本机任务栏仍压在远端画面（含目标系统任务栏）之上；</item>
    ///   <item>上沿落到屏幕可视区之外 → 会话工具条的顶沿唤出带永远碰不到。</item>
    /// </list>
    /// 改为按<b>物理像素</b>用原始 <c>SetWindowPos</c> 铺到 <c>rcMonitor</c>，
    /// 严格边到边、无溢出、覆盖本机任务栏；WindowState 保持 Normal。
    /// </para>
    /// <para>左侧导航、Tab 栏、右侧详情与底部状态栏由 XAML 绑定 IsSessionFullScreen
    /// 收起；应用标题栏只在「完全全屏」档由 IsScreenFull 收起。</para>
    /// </summary>
    private void EnterBorderlessFullScreen()
    {
        if (IsBorderlessActive)
        {
            return;
        }

        _screenFullChrome = (WindowStyle, ResizeMode);

        // 复位后再去边框：从最大化进入时先回到 Normal，避免 WPF 沿用旧的最大化尺寸。
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;

        SnapToMonitorBounds();

        // WindowStyle=None 会触发 WPF 重建窗口框架、可能回写位置，
        // 布局稳定后再断言一次，抢在其之后。
        Dispatcher.BeginInvoke(SnapToMonitorBounds, System.Windows.Threading.DispatcherPriority.Loaded);

        LocationChanged -= OnFullScreenWindowMoved;
        LocationChanged += OnFullScreenWindowMoved;
    }

    /// <summary>退出无边框完全全屏：还原窗口边框，并写回进档前的尺寸。</summary>
    private void ExitBorderlessFullScreen()
    {
        LocationChanged -= OnFullScreenWindowMoved;

        if (_screenFullChrome is not { } previous)
        {
            return;
        }

        WindowStyle = previous.Style;
        ResizeMode = previous.Resize;
        _screenFullChrome = null;

        // 还原 WindowStyle 会让系统重新加回系统菜单样式与边框设置，玻璃外观需要重新接上，
        // 否则系统标题按钮会再次叠在自绘按钮下方。
        WindowBackdrop.Refresh(this, isMainWindow: true);

        ApplySavedBounds();
    }

    /// <summary>回到常规档：还原窗口边框（若在）、位置尺寸，以及离开常规档前的窗口状态。</summary>
    private void RestoreWindowFromFullScreen()
    {
        if (IsBorderlessActive)
        {
            ExitBorderlessFullScreen();
        }

        ApplySavedBounds();

        if (_preFullScreenWindowState is { } state)
        {
            WindowState = state;
            _preFullScreenWindowState = null;
        }

        _preFullScreenBounds = Rect.Empty;
    }

    /// <summary>
    /// 写回离开常规档时留底的位置尺寸。无边框期间的 <c>SetWindowPos</c> 会把 WPF
    /// 记忆的「还原尺寸」改写成整块显示器矩形，不写回的话「向下还原」会还原成整屏。
    /// </summary>
    private void ApplySavedBounds()
    {
        if (_preFullScreenBounds.IsEmpty)
        {
            return;
        }

        Left = _preFullScreenBounds.Left;
        Top = _preFullScreenBounds.Top;
        Width = _preFullScreenBounds.Width;
        Height = _preFullScreenBounds.Height;
    }

    /// <summary>全屏期间窗口被 WPF 重排 / 显示器切换挪离边界时，snap 回当前显示器完整边界。</summary>
    private void OnFullScreenWindowMoved(object? sender, EventArgs e)
    {
        if (IsBorderlessActive && !_snappingFullScreen)
        {
            SnapToMonitorBounds();
        }
    }

    /// <summary>把窗口按当前所在显示器的完整物理边界（rcMonitor）严格铺满。已重合则不动。</summary>
    private void SnapToMonitorBounds()
    {
        if (!IsBorderlessActive)
        {
            return;
        }

        var handle = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;

        // 已严格重合就别再 SetWindowPos，否则 WM_WINDOWPOSCHANGED → LocationChanged 会自激。
        if (NativeMethods.GetWindowRect(handle, out var current)
            && current.Left == bounds.Left && current.Top == bounds.Top
            && current.Right == bounds.Right && current.Bottom == bounds.Bottom)
        {
            return;
        }

        _snappingFullScreen = true;
        try
        {
            NativeMethods.SetWindowPos(
                handle, IntPtr.Zero,
                bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);
        }
        finally
        {
            _snappingFullScreen = false;
        }
    }

    /// <summary>
    /// 根容器外边距：
    /// 普通最大化下 WindowChrome 会溢出工作区约 8px，需要补偿；
    /// 全屏（WindowStyle=None）没有 Chrome，必须归零，否则内容四周留一圈边。
    /// </summary>
    private void UpdateRootPadding()
    {
        // 无边框全屏没有 WindowChrome，必须归零；窗口最大化档仍走普通最大化，需要补 8px。
        var borderless = IsBorderlessActive;
        var maximized = WindowState == WindowState.Maximized;

        RootPadding.Padding = maximized && !borderless ? new Thickness(8) : new Thickness(0);
    }

    /// <summary>请求退出应用（由托盘菜单调用）。</summary>
    public void RequestExit()
    {
        _isExiting = true;
        Close();
    }

    // ── 窗口尺寸自适应（小分辨率 / 显示器切换）──────────────────

    /// <summary>当前窗口所在显示器的工作区，换算为设备无关单位。句柄未就绪返回 null。</summary>
    private Rect? GetMonitorWorkAreaDiu()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var screen = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var toDiu = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                    ?? Matrix.Identity;
        var topLeft = toDiu.Transform(new Point(screen.Left, screen.Top));
        var size = toDiu.Transform(new Vector(screen.Width, screen.Height));
        return new Rect(topLeft.X, topLeft.Y, size.X, size.Y);
    }

    /// <summary>
    /// 首次显示前把尺寸收敛到显示器工作区、位置居中：
    /// 默认 1560×940 在比它小的屏上会让标题栏（拖动区 + 窗口按钮）跑到屏幕外，
    /// 表现为「完全无法操作」。可用区小于最小尺寸时放低下限，保证能缩进来。
    /// </summary>
    private void FitInitialWindow()
    {
        if (WindowState != WindowState.Normal || IsBorderlessActive)
        {
            return;
        }

        if (GetMonitorWorkAreaDiu() is not { } area)
        {
            return;
        }

        MinWidth = Math.Min(MinWidth, Math.Floor(area.Width));
        MinHeight = Math.Min(MinHeight, Math.Floor(area.Height));

        Width = Math.Clamp(Width, MinWidth, area.Width);
        Height = Math.Clamp(Height, MinHeight, area.Height);

        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    /// <summary>
    /// 回到普通态（还原 / 从最小化回来）时，确保窗口仍在显示器工作区内且标题栏可达。
    /// 覆盖「曾在更小屏上最大化、再还原」与「拖动到更小显示器」两类越界。
    /// </summary>
    private void KeepWindowOnScreen()
    {
        if (WindowState != WindowState.Normal || IsBorderlessActive)
        {
            return;
        }

        if (GetMonitorWorkAreaDiu() is not { } area)
        {
            return;
        }

        var minW = Math.Min(MinWidth, area.Width);
        var minH = Math.Min(MinHeight, area.Height);
        var w = Math.Clamp(Width, minW, area.Width);
        var h = Math.Clamp(Height, minH, area.Height);
        var left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - w));
        var top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - h));

        var changed = Math.Abs(Width - w) > 0.5 || Math.Abs(Height - h) > 0.5
                      || Math.Abs(Left - left) > 0.5 || Math.Abs(Top - top) > 0.5;
        if (!changed)
        {
            return;
        }

        Width = w;
        Height = h;
        Left = left;
        Top = top;
    }

    /// <summary>标题栏右键弹出系统菜单（移动 / 还原 / 大小 / 最小化 / 最大化 / 关闭）。</summary>
    private void OnTitleBarSystemMenu(object sender, MouseButtonEventArgs e)
    {
        if (IsBorderlessActive)
        {
            return; // 完全全屏（无边框）没有标题栏，不需要系统菜单；窗口最大化档仍有标题栏。
        }

        // Tab 条上的交互元素（会话 Tab / 会话选择器头部）自带右键菜单，
        // 这里不能抢：命中点向上若存在已设置 ContextMenu 的元素则放行，
        // 否则系统菜单弹出会抢走鼠标，元素自己的菜单永远打不开。
        if (e.OriginalSource is DependencyObject source
            && HasContextMenuAncestor(source, (DependencyObject)sender))
        {
            return;
        }

        if (e.ButtonState == MouseButtonState.Released)
        {
            var point = PointToScreen(e.GetPosition(this));
            SystemCommands.ShowSystemMenu(this, point);
        }
    }

    private static bool HasContextMenuAncestor(DependencyObject? start, DependencyObject? boundary)
    {
        var current = start;
        while (current is not null && !ReferenceEquals(current, boundary))
        {
            if (current is System.Windows.FrameworkElement { ContextMenu: not null })
            {
                return true;
            }

            current = current is System.Windows.Media.Visual
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : null;
        }

        return false;
    }

    // ── 标题栏按钮 ────────────────────────────────────────────────

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ── 标题栏 Tab 条模式：普通 Tab ↔ 紧凑会话选择器 ─────────────

    /// <summary>当前是否处于紧凑模式（工作台 Tab + 会话选择器）。</summary>
    private bool _isCompactTabMode;

    private void OnSettingsSaved(object? sender, EventArgs e)
        => Dispatcher.BeginInvoke(
            EvaluateSessionTabLayout,
            System.Windows.Threading.DispatcherPriority.Loaded);

    /// <summary>横向滚动模式下，两个滚动箭头占的宽度。</summary>
    private const double TabNavArrowsWidth = 56;

    /// <summary>窗口窄于此宽度时，标题栏搜索框收成放大镜图标。</summary>
    private const double CompactSearchBelowWidth = 1180;

    private void OnTabNavPrevClick(object sender, RoutedEventArgs e) => ScrollTabStrip(-1);

    private void OnTabNavNextClick(object sender, RoutedEventArgs e) => ScrollTabStrip(1);

    /// <summary>按可视宽度的一大半滚动一屏，保证前后两屏之间有重叠，不会错过标签。</summary>
    private void ScrollTabStrip(int direction)
    {
        var step = Math.Max(120, TabScrollViewer.ViewportWidth * 0.6);
        TabScrollViewer.ScrollToHorizontalOffset(
            Math.Clamp(TabScrollViewer.HorizontalOffset + direction * step, 0, TabScrollViewer.ScrollableWidth));
    }

    // ── 拖动调整标签顺序 ─────────────────────────────────────────
    // 体验要点：被拖标签跟手移动（带抬起感），邻居平滑让位，越过邻居一半宽度才换位，
    // 拖到边缘自动滚动，松手后平滑落位；捕获鼠标，拖出标签条也不中断。

    private WorkspaceTabViewModel? _dragTab;
    private WorkspaceTabViewModel? _hoveredTab;
    private double _dragStartX;
    private double _dragGrabOffset;
    private bool _dragging;

    private FrameworkElement? TabContainer(int index)
        => TabHeadersItemsControl.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;

    private static RadioButton? FindTabRadioButton(DependencyObject? container)
    {
        if (container is null) return null;
        if (container is RadioButton rb) return rb;
        var count = VisualTreeHelper.GetChildrenCount(container);
        for (var i = 0; i < count; i++)
        {
            if (FindTabRadioButton(VisualTreeHelper.GetChild(container, i)) is { } found)
                return found;
        }
        return null;
    }

    private WorkspaceTabViewModel? HitTestTabFromSource(object? originalSource)
    {
        for (var node = originalSource as DependencyObject; node is not null and not ItemsControl;
             node = node is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(node)
                 : LogicalTreeHelper.GetParent(node))
        {
            if (node is ContentPresenter { Content: WorkspaceTabViewModel tab })
                return tab;
        }
        return null;
    }

    /// <summary>
    /// 浏览器式智能标签分隔线：
    /// 1) 固定页面标签（连接工作台）右侧仅在存在远端会话时显示结构分区线；
    /// 2) 非激活会话标签之间显示 1px×16px 柔和竖向分隔线；
    /// 3) 激活标签、悬停标签的两侧以及最后一个标签右侧自动隐藏分隔线。
    /// </summary>
    private void RefreshTabDividers()
    {
        var tabs = _viewModel.Tabs;
        var count = tabs.Count;
        for (var i = 0; i < count; i++)
        {
            var radio = FindTabRadioButton(TabContainer(i));
            if (radio is null) continue;

            var tab = tabs[i];
            var isLast = i == count - 1;
            var next = isLast ? null : tabs[i + 1];

            if (tab is PageTabViewModel)
            {
                TabHeaderAssist.SetShowRightDivider(radio, false);
                TabHeaderAssist.SetShowZoneDivider(radio, count > 1);
                var adjacentHighlighted = tab.IsActive
                    || ReferenceEquals(tab, _hoveredTab)
                    || (next is not null && (next.IsActive || ReferenceEquals(next, _hoveredTab)));
                TabHeaderAssist.SetZoneDividerOpacity(radio, adjacentHighlighted ? 0.45 : 0.85);
            }
            else
            {
                TabHeaderAssist.SetShowZoneDivider(radio, false);
                var hideRight = isLast
                    || _dragging
                    || tab.IsActive
                    || ReferenceEquals(tab, _hoveredTab)
                    || (next is not null && (next.IsActive || ReferenceEquals(next, _hoveredTab)));
                TabHeaderAssist.SetShowRightDivider(radio, !hideRight);
            }
        }
    }

    private void OnTabStripHoverMove(object sender, MouseEventArgs e)
    {
        if (_dragging) return;
        var hit = HitTestTabFromSource(e.OriginalSource);
        if (!ReferenceEquals(hit, _hoveredTab))
        {
            _hoveredTab = hit;
            RefreshTabDividers();
        }
    }

    private void OnTabStripHoverLeave(object sender, MouseEventArgs e)
    {
        if (_hoveredTab is not null)
        {
            _hoveredTab = null;
            RefreshTabDividers();
        }
    }

    /// <summary>浏览器惯例：鼠标中键点击任意可关闭的会话 / 文件传输标签立即关闭。</summary>
    private void OnTabStripPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        var tab = HitTestTabFromSource(e.OriginalSource);
        if (tab is SessionTabViewModel session)
        {
            session.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (tab is FileTransferTabViewModel transfer)
        {
            transfer.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void UpdateDragInsertLine(int targetIndex, double desiredLeft, double draggedWidth)
    {
        var padLeft = TabHeadersItemsControl.Padding.Left;
        var slotLeft = TabNaturalLeft(targetIndex);
        // 根据被拖标签偏向槽位左半还是右半决定高亮插入边界，确保视觉落点清晰明确。
        var lineX = padLeft + (desiredLeft >= slotLeft ? slotLeft : slotLeft + draggedWidth);
        TabDragInsertLine.Margin = new Thickness(Math.Max(padLeft, lineX - 1), 0, 0, 0);
        TabDragInsertLine.Visibility = Visibility.Visible;
    }

    /// <summary>第 <paramref name="index"/> 个标签在没有任何位移时的左边缘（横向 StackPanel：前面各项宽度之和）。</summary>
    private double TabNaturalLeft(int index)
    {
        var left = 0d;
        for (var i = 0; i < index; i++)
        {
            left += TabContainer(i)?.ActualWidth ?? 0;
        }

        return left;
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement element)
    {
        if (element.RenderTransform is not TranslateTransform transform || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        return transform;
    }

    private static void AnimateTranslate(FrameworkElement element, double from, double to, double milliseconds, Action? completed = null)
    {
        var transform = EnsureTranslate(element);
        var animation = new System.Windows.Media.Animation.DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            transform.X = to;
            completed?.Invoke();
        };
        transform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void OnTabDragStart(object sender, MouseButtonEventArgs e)
    {
        _dragTab = null;
        _dragging = false;

        // 点在标签内的按钮（关闭等）上不启动拖动。
        for (var node = e.OriginalSource as DependencyObject; node is not null and not ItemsControl;
             node = node is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(node)
                 : LogicalTreeHelper.GetParent(node))
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase and not RadioButton)
            {
                return;
            }

            if (node is ContentPresenter { Content: WorkspaceTabViewModel tab } && tab is not PageTabViewModel)
            {
                _dragTab = tab;
                _dragStartX = e.GetPosition(TabHeadersItemsControl).X;
                _dragGrabOffset = _dragStartX - TabNaturalLeft(_viewModel.Tabs.IndexOf(tab));
                return;
            }
        }
    }

    private void OnTabDragMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTabDrag();
            return;
        }

        var x = e.GetPosition(TabHeadersItemsControl).X;
        if (!_dragging)
        {
            if (Math.Abs(x - _dragStartX) < SystemParameters.MinimumHorizontalDragDistance)
            {
                return;
            }

            // 开始拖动：抬起被拖标签并接管鼠标；拖动即选中它（与浏览器标签一致）。
            _dragging = true;
            _viewModel.SelectedTab = _dragTab;
            RefreshTabDividers();
            if (TabContainer(_viewModel.Tabs.IndexOf(_dragTab)) is { } lifted)
            {
                LiftTab(lifted);
            }

            TabHeadersItemsControl.CaptureMouse();
            Mouse.OverrideCursor = Cursors.SizeAll; // Windows 标准「移动」光标（微软规范：以移动为主要动作时使用）
            e.Handled = true;
        }

        AutoScrollTabStrip(e);
        FollowCursor(x);
        e.Handled = true;
    }

    /// <summary>光标靠近标签条左右边缘时自动滚动，便于把标签拖到当前视口之外。</summary>
    private void AutoScrollTabStrip(MouseEventArgs e)
    {
        if (TabScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        const double edge = 28;
        var viewportX = e.GetPosition(TabScrollViewer).X;
        if (viewportX < edge)
        {
            TabScrollViewer.ScrollToHorizontalOffset(Math.Max(0, TabScrollViewer.HorizontalOffset - 14));
        }
        else if (viewportX > TabScrollViewer.ViewportWidth - edge)
        {
            TabScrollViewer.ScrollToHorizontalOffset(
                Math.Min(TabScrollViewer.ScrollableWidth, TabScrollViewer.HorizontalOffset + 14));
        }
    }

    /// <summary>
    /// 被拖标签该落在哪个序号。<paramref name="widths"/> 为当前各标签宽度（含被拖的），
    /// <paramref name="desiredLeft"/> 为被拖标签想要的左边缘。
    /// 换位判断用被拖标签的「边缘」对「邻居中点」：向左看左边缘、向右看右边缘。
    /// 用中线会在被拖标签比邻居宽、且已被限制在边界时永远到不了邻居中点——表现为拖到第一个位置不动、画面重叠。
    /// 越过中点才换位，换位后邻居会让出一个被拖标签的宽度，不会立刻反向换回，所以不抖动。
    /// </summary>
    internal static int ComputeDropIndex(IReadOnlyList<double> widths, int firstMovable, int oldIndex, double desiredLeft)
    {
        double LeftOf(int index)
        {
            var left = 0d;
            for (var i = 0; i < index; i++)
            {
                left += widths[i];
            }

            return left;
        }

        for (var i = firstMovable; i < oldIndex; i++)
        {
            if (desiredLeft < LeftOf(i) + widths[i] / 2)
            {
                return i;
            }
        }

        var right = desiredLeft + widths[oldIndex];
        for (var i = widths.Count - 1; i > oldIndex; i--)
        {
            if (right > LeftOf(i) + widths[i] / 2)
            {
                return i;
            }
        }

        return oldIndex;
    }
    private void FollowCursor(double cursorX)
    {
        if (_dragTab is null)
        {
            return;
        }

        var oldIndex = _viewModel.Tabs.IndexOf(_dragTab);
        if (oldIndex < 0 || TabContainer(oldIndex) is not { } dragged)
        {
            return;
        }

        var firstMovable = _viewModel.Tabs.TakeWhile(static t => t is PageTabViewModel).Count();
        var total = TabNaturalLeft(_viewModel.Tabs.Count);
        var desiredLeft = Math.Clamp(cursorX - _dragGrabOffset, TabNaturalLeft(firstMovable), Math.Max(0, total - dragged.ActualWidth));
        var widths = Enumerable.Range(0, _viewModel.Tabs.Count).Select(i => TabContainer(i)?.ActualWidth ?? 0).ToList();
        var newIndex = ComputeDropIndex(widths, firstMovable, oldIndex, desiredLeft);
        if (newIndex != oldIndex)
        {
            // 换位前记下各标签的左边缘，换位后让邻居从旧位置滑向新位置。
            var before = new Dictionary<WorkspaceTabViewModel, double>();
            for (var i = 0; i < _viewModel.Tabs.Count; i++)
            {
                before[_viewModel.Tabs[i]] = TabNaturalLeft(i);
            }

            if (!_viewModel.MoveTab(_dragTab, newIndex))
            {
                return;
            }

            TabHeadersItemsControl.UpdateLayout();
            for (var i = 0; i < _viewModel.Tabs.Count; i++)
            {
                var tab = _viewModel.Tabs[i];
                if (ReferenceEquals(tab, _dragTab) || TabContainer(i) is not { } neighbor)
                {
                    continue;
                }

                var delta = before[tab] - TabNaturalLeft(i);
                if (Math.Abs(delta) > 0.5)
                {
                    AnimateTranslate(neighbor, delta, 0, 140);
                }
            }
        }

        var curIdx = _viewModel.Tabs.IndexOf(_dragTab);
        if (TabContainer(curIdx) is { } current)
        {
            // 每次换位后 WPF 会重新生成标签容器，抬起的外观要重新套用。
            LiftTab(current);
            var transform = EnsureTranslate(current);
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = desiredLeft - TabNaturalLeft(curIdx);
            UpdateDragInsertLine(curIdx, desiredLeft, current.ActualWidth);
        }
    }

    private static void LiftTab(FrameworkElement container)
    {
        Panel.SetZIndex(container, 100);
        container.Opacity = 0.9;
        container.Effect ??= new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 10, ShadowDepth = 2, Opacity = 0.25, Direction = 270
        };
    }

    private void OnTabDragEnd(object sender, MouseEventArgs e) => EndTabDrag();

    private void OnTabDragLostCapture(object sender, MouseEventArgs e)
    {
        // 只响应标签条自己丢失捕获。按下时标签（RadioButton）自己持有的捕获被我们接管时，
        // 它的 LostMouseCapture 也会冒泡到这里，若不过滤会让拖动刚开始就被结束。
        if (_dragging && ReferenceEquals(e.OriginalSource, TabHeadersItemsControl))
        {
            EndTabDrag();
        }
    }

    /// <summary>结束拖动：平滑落到最终位置，恢复外观并释放鼠标。</summary>
    private void EndTabDrag()
    {
        var tab = _dragTab;
        var wasDragging = _dragging;
        _dragTab = null;
        _dragging = false;
        TabDragInsertLine.Visibility = Visibility.Collapsed;
        if (!wasDragging || tab is null)
        {
            return;
        }

        Mouse.OverrideCursor = null;
        if (TabHeadersItemsControl.IsMouseCaptured)
        {
            TabHeadersItemsControl.ReleaseMouseCapture();
        }

        if (TabContainer(_viewModel.Tabs.IndexOf(tab)) is { } dropped)
        {
            var from = EnsureTranslate(dropped).X;
            dropped.Opacity = 1;
            dropped.Effect = null;
            AnimateTranslate(dropped, from, 0, 120, () => Panel.SetZIndex(dropped, 0));
        }

        RefreshTabDividers();
    }

    /// <summary>鼠标滚轮横向滚动标签条（竖直滚轮在标题栏上没有别的用途）。</summary>
    private void OnTabStripMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (TabScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        TabScrollViewer.ScrollToHorizontalOffset(
            Math.Clamp(TabScrollViewer.HorizontalOffset - e.Delta, 0, TabScrollViewer.ScrollableWidth));
        e.Handled = true;
    }

    /// <summary>左右箭头的可用状态：已在最左 / 最右端时对应箭头置灰。</summary>
    private void UpdateTabNavEnabled()
    {
        TabNavPrevButton.IsEnabled = TabScrollViewer.HorizontalOffset > 0.5;
        TabNavNextButton.IsEnabled =
            TabScrollViewer.HorizontalOffset + TabScrollViewer.ViewportWidth < TabScrollViewer.ExtentWidth - 0.5;
    }

    private void OnNewTabButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindResource("NewItemMenu") is not ContextMenu menu)
        {
            return;
        }

        menu.DataContext = _viewModel;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnTabStripScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        UpdateTabNavEnabled();

        // 会话标题等变化会改变普通 Tab 的需求宽度（ExtentWidth），需重判模式。
        if (e.ExtentWidthChange != 0)
        {
            Dispatcher.BeginInvoke(
                EvaluateSessionTabLayout,
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnTabStripHostSizeChanged(object sender, SizeChangedEventArgs e)
        => Dispatcher.BeginInvoke(
            EvaluateSessionTabLayout,
            System.Windows.Threading.DispatcherPriority.Loaded);

    /// <summary>
    /// 按会话数量与普通 Tab 实测宽度判定呈现模式。
    /// 紧凑态下 NormalTabStrip 保持 Hidden（不可点击）以持续提供 ExtentWidth 测量，
    /// 窗口重新变宽 / 会话减少后能自动切回普通 Tab。
    /// </summary>
    private void EvaluateSessionTabLayout()
    {
        if (!IsLoaded)
        {
            return;
        }

        var layout = _settings.SessionTabLayout;

        var available = Math.Max(
            0,
            TabStripHost.ActualWidth - TabStripHost.Padding.Left - TabStripHost.Padding.Right);

        // 横向滚动模式（类似 Excel 工作表）：放不下时左侧出现滚动箭头，标签区收窄后内部滚动。
        // 用「不含箭头的可用宽度」判断是否溢出，箭头出现后不会反过来触发自己消失。
        var showArrows = SessionTabLayoutPolicy.ShouldShowScrollArrows(layout, TabScrollViewer.ExtentWidth, available);
        var arrowVisibility = showArrows ? Visibility.Visible : Visibility.Collapsed;
        TabNavPrevButton.Visibility = arrowVisibility;
        TabNavNextButton.Visibility = arrowVisibility;
        TabScrollViewer.MaxWidth = Math.Max(0, available - (showArrows ? TabNavArrowsWidth : 0));
        UpdateTabNavEnabled();

        var compact = SessionTabLayoutPolicy.ShouldUseCompactMode(
            layout,
            TabScrollViewer.ExtentWidth,
            available);

        if (_isCompactTabMode == compact)
        {
            return;
        }

        _isCompactTabMode = compact;
        NormalTabStrip.Visibility = compact ? Visibility.Hidden : Visibility.Visible;
        CompactTabStrip.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        if (!compact)
        {
            Dispatcher.BeginInvoke(
                EnsureSelectedTabVisible,
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void EnsureSelectedTabVisible()
    {
        if (_isCompactTabMode || _viewModel.SelectedTab is not { } selected)
        {
            return;
        }

        TabHeadersItemsControl.UpdateLayout();
        if (TabHeadersItemsControl.ItemContainerGenerator.ContainerFromItem(selected)
            is FrameworkElement container)
        {
            container.BringIntoView();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // 最大化后按钮语义变为「还原」，图标需要同步切换。
        MaximizeButton.Content = FindResource(WindowState == WindowState.Maximized ? "Ui.WindowRestore" : "Ui.WindowMaximize");
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "向下还原" : "最大化";

        UpdateRootPadding();

        // 用户在「窗口最大化档」手动取消最大化（点「向下还原」/ 双击标题栏 / 系统菜单）
        // 时退出该档——否则会停在「没最大化，却仍在窗口最大化档」的矛盾态。
        // _applyingViewMode 守卫必不可少：进入完全全屏时程序化设置的 WindowState = Normal
        // 会命中这里，没有守卫就会被自己弹回常规档。
        if (!_applyingViewMode
            && WindowState == WindowState.Normal
            && _windowViewMode == SessionViewMode.WindowFull)
        {
            _viewModel.ResetSessionView();
            return;
        }

        // 还原（退出最大化 / 最小化后回来）时把窗口收进所在显示器工作区，
        // 避免标题栏被顶出屏幕导致无法操作。
        if (WindowState == WindowState.Normal)
        {
            KeepWindowOnScreen();
        }
    }

    // ── 响应式布局 ────────────────────────────────────────────────

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 全屏期间尺寸被 WPF 的窗口态迁移逻辑改动（如从最大化进入时残留的 -8px 溢出
        // 尺寸），snap 回显示器完整边界。SnapToMonitorBounds 已重合则不动，不会自激。
        if (IsBorderlessActive && !_snappingFullScreen)
        {
            SnapToMonitorBounds();
        }

        if (!e.WidthChanged)
        {
            return;
        }

        UpdateSearchBoxMode();

        // 窗口较窄时优先保证中央工作区宽度，自动收起详情面板。
        _viewModel.IsDetailPanelVisible = e.NewSize.Width >= DetailPanelBreakpoint;
    }

    // ── Tab 切换 ──────────────────────────────────────────────────

    /// <summary>
    /// Tab 头被选中。由于内容区采用「常驻可视树 + 切换可见性」，
    /// 这里只需把选中项写回 ViewModel，由它统一更新各 Tab 的 IsActive。
    /// </summary>
    /// <summary>
    /// 导航钮点在「已是当前页」的项上：RadioButton 已选中，点击不会改 CurrentPage，
    /// 属性 hook 不触发。此时（例如正显示会话 Tab）显式导航，回到工作区并刷新当前页。
    /// PreviewMouseLeftButtonUp 时 RadioButton 尚未处理点击，IsChecked 仍是点击前的状态，
    /// 因此切换到其它页的正常点击不会走这里，不会重复加载。
    /// </summary>
    // ── 命令面板（Ctrl+K）──

    private void OnCommandPaletteOpened(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            CommandPaletteInput.Focus();
            Keyboard.Focus(CommandPaletteInput);
            CommandPaletteInput.SelectAll();
        });
    }

    private void OnCommandPaletteClosed(object? sender, EventArgs e) => _viewModel.CommandPalette.IsOpen = false;

    private void OnCommandPaletteKeyDown(object sender, KeyEventArgs e)
    {
        var palette = _viewModel.CommandPalette;
        switch (e.Key)
        {
            case Key.Down:
                palette.MoveSelection(1);
                break;
            case Key.Up:
                palette.MoveSelection(-1);
                break;
            case Key.PageDown:
                palette.MoveSelection(6);
                break;
            case Key.PageUp:
                palette.MoveSelection(-6);
                break;
            case Key.Enter:
                palette.ExecuteCommand.Execute(null);
                break;
            case Key.Escape:
                palette.CloseCommand.Execute(null);
                break;
            default:
                return;
        }

        if (palette.Selected is { } selected)
        {
            CommandPaletteList.ScrollIntoView(selected);
        }

        e.Handled = true;
    }

    private void OnCommandPaletteItemClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(CommandPaletteList, source) is ListBoxItem { DataContext: CommandPaletteItem item })
        {
            _viewModel.CommandPalette.ExecuteCommand.Execute(item);
            e.Handled = true;
        }
    }

    /// <summary>Logo 菜单：S2 去掉左栏后，所有页面入口都在这里。</summary>
    private void OnLogoMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindResource("LogoMenu") is not ContextMenu menu)
        {
            return;
        }

        menu.DataContext = _viewModel;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ── 页面标签 = 页面切换器 ──────────────────────────────────

    /// <summary>按下时页面标签是否已经是当前标签（是 → 松开时弹出页面列表；否 → 只是切回页面）。</summary>
    private bool _pageTabWasActive;

    private void OnPageTabPreviewMouseDown(object sender, MouseButtonEventArgs e)
        => _pageTabWasActive = !IsInsidePageMenuArrow(e.OriginalSource) && _viewModel.WorkspaceTab.IsActive;

    private void OnPageTabPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pageTabWasActive && sender is FrameworkElement tab && tab.IsMouseOver && !IsInsidePageMenuArrow(e.OriginalSource))
        {
            _pageTabWasActive = false;
            OpenPageMenu(tab);
        }
    }

    private void OnPageMenuArrowClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is DependencyObject arrow
            && FindAncestor<RadioButton>(arrow) is { } tab)
        {
            OpenPageMenu(tab);
        }
    }

    private bool IsInsidePageMenuArrow(object source)
        => source is DependencyObject d && FindAncestor<Button>(d) is { Style: { } style }
           && ReferenceEquals(style, TryFindResource("Workspace.PageMenuArrow"));

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T)
        {
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }

        return d as T;
    }

    /// <summary>在页面标签下弹出页面列表；当前页加粗、用品牌色标出。</summary>
    private void OpenPageMenu(FrameworkElement target)
    {
        if (FindResource("PageMenu") is not ContextMenu menu)
        {
            return;
        }

        var current = _viewModel.CurrentPage switch
        {
            NavigationPage.Favorites or NavigationPage.Recent => NavigationPage.Connections,
            NavigationPage.About => NavigationPage.Settings,
            var p => p,
        };
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var isCurrent = item.Tag is NavigationPage page && page == current;
            item.FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal;
            if (isCurrent)
            {
                item.SetResourceReference(ForegroundProperty, "Brand.Default");
            }
            else
            {
                item.ClearValue(ForegroundProperty);
            }

            if (item.Tag is NavigationPage.Tunnels)
            {
                item.Visibility = _viewModel.TunnelsPage is null ? Visibility.Collapsed : Visibility.Visible;
            }

            if (item.Tag is NavigationPage.Vmware)
            {
                item.Visibility = _viewModel.VmwarePage is null ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        menu.DataContext = _viewModel;
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>鼠标侧键「后退」：从工作台跳到凭据 / 虚拟化之后回到工作台（与 Alt+← 相同）。</summary>
    private void OnWindowPreviewMouseDownForBack(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 && _viewModel.WorkspaceTab.IsActive
            && _viewModel.GoBackCommand.CanExecute(null))
        {
            _viewModel.GoBackCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 菜单项直接调用 NavigateTo：已在当前页时再点也会执行，
    /// 从会话标签回到页面、并刷新该页（原左栏「再点一次」的语义）。
    /// </summary>
    private void OnLogoMenuNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: NavigationPage page })
        {
            _viewModel.NavigateTo(page);
        }
    }

    private void OnStatusSessionsClick(object sender, RoutedEventArgs e) => SessionJumpMenu.Show((FrameworkElement)sender);

    private void OnTabHeaderChecked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorkspaceTabViewModel tab })
        {
            _viewModel.SelectedTab = tab;
        }
    }

    // ── 会话 Tab 右键菜单 ─────────────────────────────────────────

    /// <summary>只有会话 Tab 弹右键菜单；首页 Tab 拦掉并同步右键目标为当前会话。</summary>
    private void OnTabContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement
            { DataContext: SessionTabViewModel tab })
        {
            _viewModel.SelectedTab = tab;
            return;
        }

        if (sender is FrameworkElement { DataContext: FileTransferTabViewModel transfer })
        {
            _viewModel.SelectedTab = transfer;
            return;
        }

        e.Handled = true;
    }

    private void OnStatusBarMacTelemetryClick(object sender, RoutedEventArgs e)
        => _viewModel.ActiveMacStreamTab?.RaiseStatusEntryRequested();

    private void OnStatusBarWinStreamTelemetryClick(object sender, RoutedEventArgs e)
        => _viewModel.ActiveWinStreamTab?.RaiseStatusEntryRequested();

    private void OnTabMacCtrlCmdClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { IsMacStream: true } tab)
            tab.ToggleMacCtrlToCmd();
    }

    private void OnTabMacRestartClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { IsMacStream: true } tab)
            tab.RequestMacRestartAgent();
    }

    private void OnTabMacStdVncClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { IsMacStream: true } tab)
            tab.RequestMacOpenStandardVnc();
    }

    private void OnTabContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || ResolveTab(menu) is not { } tab)
        {
            return;
        }

        ConfigureMoveItems(menu, tab);

        // 命令在菜单打开时绑定到右键目标，确认期间切换标签也不会改变操作对象。
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (Equals(item.Tag, "shutdownDevice") || Equals(item.Tag, "restartDevice"))
            {
                item.Visibility = tab.SupportsPowerActions ? Visibility.Visible : Visibility.Collapsed;
                item.Command = Equals(item.Tag, "shutdownDevice") ? tab.ShutdownCommand : tab.RestartDeviceCommand;
            }
        }

        var sessionCount = _viewModel.Tabs.OfType<SessionTabViewModel>().Count();
        var tabIndex = _viewModel.Tabs.IndexOf(tab);
        var hasRightSession = tabIndex >= 0
            && _viewModel.Tabs
                .Skip(tabIndex + 1)
                .OfType<SessionTabViewModel>()
                .Any();

        // 文件传输侧栏只有 SSH 会话有：其它协议不显示该项；文案随侧栏展开状态切换。
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                Equals(item.Tag, "filetransfer")) is { } fileTransfer)
        {
            fileTransfer.Visibility = tab.SupportsFileTransfer ? Visibility.Visible : Visibility.Collapsed;
            fileTransfer.Header = tab.IsFileTransferOpen ? "收起文件传输" : "文件传输";
        }

        // 高速画面（Windows / Mac 统一）会话标签右键专属分组：画质切换（含记忆默认）、Mac 专项操作。
        var isMacStream = tab.IsMacStream;
        var isFastStream = tab.IsFastStream;
        var macVis = isMacStream ? Visibility.Visible : Visibility.Collapsed;
        var fastVis = isFastStream ? Visibility.Visible : Visibility.Collapsed;
        foreach (var sep in menu.Items.OfType<Separator>())
        {
            if (Equals(sep.Tag, "macstreamGroup"))
                sep.Visibility = fastVis;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, "macstreamQuality")) is { } macQ)
        {
            macQ.Visibility = fastVis;
            macQ.Items.Clear();
            if (isMacStream)
            {
                foreach (var qi in Sessions.SessionToolsBar.BuildMacQualityItems(tab))
                    macQ.Items.Add(qi);
            }
            else if (tab.IsWinStream)
            {
                foreach (var qi in Sessions.SessionToolsBar.BuildWinStreamQualityItems(tab))
                    macQ.Items.Add(qi);
            }
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, "macstreamCtrlCmd")) is { } macCtrl)
        {
            macCtrl.Visibility = macVis;
            macCtrl.IsChecked = tab.MacCtrlToCmd;
            macCtrl.Click -= OnTabMacCtrlCmdClick;
            macCtrl.Click += OnTabMacCtrlCmdClick;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, "macstreamRestart")) is { } macRestart)
        {
            macRestart.Visibility = macVis;
            macRestart.Click -= OnTabMacRestartClick;
            macRestart.Click += OnTabMacRestartClick;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, "macstreamStdVnc")) is { } macStdVnc)
        {
            macStdVnc.Visibility = macVis;
            macStdVnc.Click -= OnTabMacStdVncClick;
            macStdVnc.Click += OnTabMacStdVncClick;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                Equals(item.Tag, "closeOthers")) is { } closeOthers)
        {
            closeOthers.IsEnabled = sessionCount > 1;
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                Equals(item.Tag, "closeRight")) is { } closeRight)
        {
            closeRight.IsEnabled = hasRightSession;
        }
    }

    private void OnTransferTabContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && ResolveTransferTab(menu) is { } tab)
        {
            ConfigureMoveItems(menu, tab);
        }
    }

    /// <summary>
    /// 按菜单所在位置给「移动」项定文案、图标与可用状态：标题栏标签是横向排列（左移 / 右移），
    /// 折叠列表与折叠头部对应的是纵向列表（上移 / 下移）。
    /// </summary>
    private void ConfigureMoveItems(ContextMenu menu, WorkspaceTabViewModel tab)
    {
        var vertical = menu.PlacementTarget is not RadioButton;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var back = Equals(item.Tag, "moveBack");
            if (!back && !Equals(item.Tag, "moveForward"))
            {
                continue;
            }

            item.Header = (vertical, back) switch
            {
                (true, true) => "上移",
                (true, false) => "下移",
                (false, true) => "左移",
                _ => "右移"
            };
            MenuItemAssist.SetIconKey(item, (vertical, back) switch
            {
                (true, true) => "Ui.ArrowUp",
                (true, false) => "Ui.ChevronDown",
                (false, true) => "Ui.ChevronLeft",
                _ => "Ui.ChevronRight"
            });
            item.IsEnabled = _viewModel.CanMoveTabBy(tab, back ? -1 : 1);
        }
    }

    private void OnTabMoveBackClick(object sender, RoutedEventArgs e) => MoveFromMenu(sender, -1);

    private void OnTabMoveForwardClick(object sender, RoutedEventArgs e) => MoveFromMenu(sender, 1);

    private void MoveFromMenu(object sender, int delta)
    {
        WorkspaceTabViewModel? tab = ResolveTransferTab(sender);
        tab ??= ResolveTab(sender);
        if (tab is not null)
        {
            _viewModel.MoveTabBy(tab, delta);
        }
    }

    private SessionTabViewModel? ResolveTab(object sender)
    {
        var menuItem = sender as MenuItem;
        var menu = sender as ContextMenu ?? menuItem?.Parent as ContextMenu;

        return menuItem?.DataContext as SessionTabViewModel
            ?? menu?.DataContext as SessionTabViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?
                .DataContext as SessionTabViewModel
            // 选择器头部（ToggleButton）的 DataContext 是工作台 Tab，
            // 此时退回当前选中会话——右键菜单里的会话动作仍有着落。
            ?? _viewModel.SelectedTab as SessionTabViewModel;
    }

    private void OnTabReconnectClick(object sender, RoutedEventArgs e)
        => ResolveTab(sender)?.ReconnectCommand.Execute(null);

    private void OnTabFileTransferClick(object sender, RoutedEventArgs e)
        => ResolveTab(sender)?.ToggleFileTransferCommand.Execute(null);

    /// <summary>与 F11 等价：先选中该会话，再按三档规则推进一档（常规 → 最大化 → 完全全屏）。</summary>
    private void OnTabFullScreenClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { } tab)
        {
            _viewModel.SelectedTab = tab;
            _viewModel.AdvanceSessionView();
        }
    }

    private void OnTabCopyAddressClick(object sender, RoutedEventArgs e)
        => ClipboardText.TryCopy(ResolveTab(sender)?.Session.Profile.Host);

    private static FileTransferTabViewModel? ResolveTransferTab(object sender)
    {
        var menu = (sender as MenuItem)?.Parent as ContextMenu;
        return (sender as FrameworkElement)?.DataContext as FileTransferTabViewModel
            ?? menu?.DataContext as FileTransferTabViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?.DataContext as FileTransferTabViewModel;
    }

    private void OnTransferTabCopyAddressClick(object sender, RoutedEventArgs e)
        => ClipboardText.TryCopy(ResolveTransferTab(sender)?.Profile.Host);

    private void OnTransferTabCloseClick(object sender, RoutedEventArgs e)
        => ResolveTransferTab(sender)?.CloseCommand.Execute(null);

    private void OnTabCloseClick(object sender, RoutedEventArgs e)
        => ResolveTab(sender)?.CloseCommand.Execute(null);

    private void OnTabCloseOthersClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { } tab)
        {
            _viewModel.CloseOtherSessionsCommand.Execute(tab);
        }
    }

    private void OnTabCloseRightClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTab(sender) is { } tab)
        {
            // fire-and-forget：关闭流程异步执行，不阻塞 UI 线程。
            // 页面 Tab 的右键菜单整体已被 OnTabContextMenuOpening 拦掉，到不了这里。
            _ = _viewModel.CloseRightSessionsAsync(tab);
        }
    }

    private void OnTabCloseAllClick(object sender, RoutedEventArgs e)
        => _viewModel.CloseAllSessionsCommand.Execute(null);

    // ── 键盘快捷键 ────────────────────────────────────────────────

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        // F11：焦点在 WPF 元素上时走这里，焦点在内嵌 HWND 里时走低级键盘钩子，
        // 两者共用同一套长按抑制，一次物理按键只进一档。
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (TryHandleFullScreenHotkey(VkF11))
            {
                e.Handled = true;
                return;
            }
        }

        // 其余快捷键与远程会话内部按键存在冲突风险，只保留最必要的几个，
        // 且都带 Ctrl 修饰，避免影响远端程序的普通输入。
        if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_viewModel.SelectedTab is SessionTabViewModel session)
            {
                session.CloseCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.SelectedTab is FileTransferTabViewModel transfer)
            {
                transfer.CloseCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CycleTab(forward: true);
            e.Handled = true;
        }
    }

    private void CycleTab(bool forward)
    {
        if (_viewModel.Tabs.Count <= 1 || _viewModel.SelectedTab is null)
        {
            return;
        }

        var index = _viewModel.Tabs.IndexOf(_viewModel.SelectedTab);
        var next = forward
            ? (index + 1) % _viewModel.Tabs.Count
            : (index - 1 + _viewModel.Tabs.Count) % _viewModel.Tabs.Count;

        _viewModel.SelectedTab = _viewModel.Tabs[next];
    }

    // ── 关闭行为 ──────────────────────────────────────────────────

    protected override void OnClosing(CancelEventArgs e)
    {
        // _isExiting 由托盘「退出」置位：真退出不再走「最小化到托盘」岔路，
        // 但已连接会话的确认同样适用——应用缩在托盘时后台可能挂着多个会话，
        // 一键退出把它们全部静默断开正是要避免的事故。
        if (!_isExiting && _settings.CloseBehavior == WindowCloseBehavior.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        // 还开着会话：无论从关闭按钮还是托盘退出，退出都会断开与远端的全部连接，先问一句。
        var openSessions = _viewModel.OpenSessionCount;
        if (openSessions > 0)
        {
            if (_isExiting)
            {
                // 托盘退出时应用可能已缩在托盘，「最小化到托盘」没有意义，只给「退出 / 取消」。
                // 窗口隐藏时不用它当 owner：CenterOwner 会对着一块看不见的窗口取位置。
                var confirmed = MessageDialog.ShowConfirm(
                    IsVisible ? this : null,
                    "退出 RemoteFlow？",
                    $"当前还开着 {openSessions} 个会话。退出会关闭全部会话，并断开与远端的连接。",
                    "退出",
                    isDanger: true);

                if (!confirmed)
                {
                    CancelExit(e);
                    return;
                }
            }
            else
            {
                // 关窗即退出，而退出会连带结束全部会话。还开着会话时先问一句，
                // 免得单击窗口按钮就把正在进行的连接静默丢掉（并给一条留住会话的出路）。
                var choice = MessageDialog.ShowChoice(
                    this,
                    "退出 RemoteFlow？",
                    $"当前还开着 {openSessions} 个会话。退出会关闭全部会话，并断开与远端的连接。\n" +
                    "若想保留会话，请选择“最小化到托盘”——应用会继续在后台运行。",
                    "退出",
                    "最小化到托盘",
                    isDanger: true);

                switch (choice)
                {
                    case MessageDialogChoice.Cancel:
                        e.Cancel = true;
                        return;

                    case MessageDialogChoice.Alternative:
                        e.Cancel = true;
                        Hide();
                        return;
                }
            }
        }

        // 文件传输 Tab 里还有进行中的传输：退出会取消它们并清理尚未完成的临时文件，先问一句。
        if (_viewModel.HasActiveFileTransfers
            && !MessageDialog.ShowConfirm(
                IsVisible ? this : null,
                "退出 RemoteFlow？",
                "还有文件正在传输。退出会取消这些传输，并清理尚未完成的临时文件。",
                "退出",
                isDanger: true))
        {
            CancelExit(e);
            return;
        }

        // 已确认退出：先记下还开着的会话，下次启动时询问是否恢复。
        _viewModel.SaveSessionSnapshot();

        RemoveKeyboardHook();

        base.OnClosing(e);
    }

    /// <summary>
    /// 取消一次退出。托盘「退出」留下的 <see cref="_isExiting"/> 必须一并清掉：
    /// 否则用户在确认框里点了取消之后，下次点窗口关闭按钮会被当成真退出，
    /// 绕过「最小化到托盘」设置直接把应用关掉。
    /// </summary>
    private void CancelExit(CancelEventArgs e)
    {
        _isExiting = false;
        e.Cancel = true;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint GetModuleHandle(string? moduleName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc proc, nint hMod, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(nint hook);

        [DllImport("user32.dll")]
        public static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        // ── 无边框全屏定位（物理像素，绕过 WPF 的 DIU 往返）──────────

        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpFrameChanged = 0x0020;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hWnd, out RECT rect);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }

    /// <summary>在可视树中查找指定类型的后代（用于跨 DataTemplate 触达页面视图）。</summary>
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit)
            {
                return hit;
            }

            var deep = FindDescendant<T>(child);
            if (deep is not null)
            {
                return deep;
            }
        }

        return null;
    }

    private void OnP2pPresenceNoticeRaised(object? sender, P2pPresenceNotice notice)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnP2pPresenceNoticeRaised(sender, notice));
            return;
        }

        var brushKey = !string.IsNullOrWhiteSpace(notice.BrushKey)
            ? notice.BrushKey
            : (notice.IsOnline ? "Status.Success" : "Status.Warning");
        P2pPresenceStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);
        P2pPresenceStatusText.Text = notice.Message;
        P2pPresenceStatusBlock.Visibility = Visibility.Visible;
        _p2pStatusTimer.Stop();
        _p2pStatusTimer.Start();

        if (!_viewModel.IsSessionFullScreen && WindowState != WindowState.Minimized)
        {
            P2pPresenceToastDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);
            P2pPresenceToastText.Text = notice.Message;
            P2pPresenceToast.Visibility = Visibility.Visible;
            _p2pToastTimer.Stop();
            _p2pToastTimer.Start();
        }
    }
}
