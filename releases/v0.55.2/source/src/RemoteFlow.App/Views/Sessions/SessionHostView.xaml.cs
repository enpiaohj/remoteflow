using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using RemoteFlow.App.Services;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.App.Converters;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 会话 Tab 的外壳：工具条 + 协议视图 + 状态层。
/// <para>
/// 会话工具条显示在标题栏行（Tab 条右侧），见 SessionToolsBar。
/// 完全全屏：应用标题栏与 Tab 栏都隐藏了，工具条改为一条<b>悬浮药丸</b>
/// （<c>ToolbarPopup</c>），承担会话切换、最小化 / 关闭 / 退出全屏；默认自动隐藏——
/// 鼠标离开后按设置延迟淡出，移到屏幕顶沿需悬停片刻（延迟可配）再淡入，
/// 单击远端画面立即淡出；可固定常驻，可拖动。
/// </para>
/// <para>
/// 药丸用 <see cref="Popup"/> 承载：RDP 会话用
/// <see cref="System.Windows.Forms.Integration.WindowsFormsHost"/> 承载原生 ActiveX，
/// 普通 WPF 浮层会被这块 airspace 盖住、也收不到其上的鼠标事件。Popup 是独立顶层
/// 窗口，能盖在原生画面之上（mstsc 连接条同理）。顶沿唤出用 <see cref="_edgeWatch"/>
/// 轮询光标位置——光标进带后由 <see cref="_revealTimer"/> 做悬停意图判定，避免掠过
/// 顶沿误弹；单击远端隐藏用 <see cref="_mouseHook"/> 低级鼠标钩子。
/// </para>
/// </summary>
public partial class SessionHostView : UserControl
{
    /// <summary>
    /// 进入完全全屏后，若鼠标未落到药丸上，多久自动收起。
    /// <para>
    /// Windows 端取 3s——比其他平台略长，给用户看清工具条的时间；单击远端画面
    /// 仍由低级鼠标钩子立即收起（见 <see cref="LowLevelMouseHook"/>），不受此值影响。
    /// </para>
    /// </summary>
    private static readonly TimeSpan InitialAutoHideDelay = TimeSpan.FromSeconds(3);

    /// <summary>设置不可用时的兜底显示延迟，与设置默认值一致。</summary>
    private static readonly TimeSpan FallbackRevealDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>设置不可用时的兜底消失延迟，与设置默认值一致。</summary>
    private static readonly TimeSpan FallbackHideDelay = TimeSpan.FromMilliseconds(900);

    /// <summary>首次进全屏、带提示时药丸的驻留时间。</summary>
    private static readonly TimeSpan HintVisibleDelay = TimeSpan.FromSeconds(5);

    /// <summary>光标顶沿轮询间隔。</summary>
    private static readonly TimeSpan EdgeWatchInterval = TimeSpan.FromMilliseconds(80);

    /// <summary>刚唤出后的最短驻留时间，避免鼠标掠过顶沿时一闪而过。</summary>
    private static readonly TimeSpan MinVisibleTime = TimeSpan.FromMilliseconds(450);

    /// <summary>
    /// 未展开时顶沿热区高度（物理像素），避免高 DPI 下感应带随缩放变宽。
    /// 横向只覆盖胶囊本体；找不到位置时可用快捷键居中找回。
    /// </summary>
    private const double EdgeRevealBand = 3;

    /// <summary>展开时，药丸左右各留多少 DIU 作为“停留”感应区。</summary>
    private const double KeepZonePadX = 8;

    /// <summary>展开时，药丸下沿再向下留多少 DIU 作为“停留”感应区。</summary>
    private const double KeepZonePadY = 6;

    private DateTime _forcedVisibleUntil = DateTime.MinValue;

    /// <summary>拖动后药丸至少保留多少像素在可视区内。</summary>
    private const double MinVisibleExtent = 96;

    private FrameworkElement? _protocolView;
    private SessionTabViewModel? _tab;

    private void OnCopyCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RemoteFlow.Core.Sessions.SessionCommandHint hint } element)
        {
            CopyToClipboard(hint.Command, element as System.Windows.Controls.Button);
        }
    }

    private void OnCopyDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is SessionTabViewModel tab)
        {
            CopyToClipboard(tab.BuildDiagnosticText(), sender as System.Windows.Controls.Button);
        }
    }

    private static void CopyToClipboard(string text, System.Windows.Controls.Button? button)
    {
        var feedback = "已复制";
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板被其他程序占用：如实提示，用户可再点一次或选中文字复制。
            feedback = "复制失败";
        }

        if (button is null || button.Content is "已复制" or "复制失败")
        {
            return; // 反馈文字还没换回去：别把它当成按钮原本的文字。
        }

        var label = button.Content;
        button.Content = feedback;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Content = label;
        };
        timer.Start();
    }
    private MainViewModel? _main;
    private Window? _window;

    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _edgeWatch;

    /// <summary>
    /// 顶沿唤出的「悬停意图」计时器：光标进带装表、离带取消、到点复核仍在带内才显示，
    /// 防止鼠标掠过顶沿误弹药丸。间隔每次装表时按档位从设置解析，改设置即生效。
    /// </summary>
    private readonly DispatcherTimer _revealTimer;

    /// <summary>true=药丸固定常驻；false=自动隐藏。仅完全全屏下有意义。</summary>
    private bool _pinned;

    /// <summary>正在以代码同步 <see cref="PinToggle"/> 的选中态，用于抑制回调递归。</summary>
    private bool _syncingPin;

    /// <summary>用户是否手动拖动过药丸——是则不再自动回到顶部居中。</summary>
    private bool _userMoved;

    private bool _dragging;
    private Point _dragAnchorPx;
    private double _dragStartH;

    private ContextMenu? _pillContextMenu;
    private ContextMenu? _pillSubMenu;

    private bool IsToolbarMenuOpen => _sessionMenu is { IsOpen: true }
        || _pillContextMenu is { IsOpen: true }
        || _pillSubMenu is { IsOpen: true };

    /// <summary>会话切换下拉菜单（代码构建，独立 HWND，可盖在 airspace 之上）。</summary>
    private ContextMenu? _sessionMenu;

    /// <summary>连接质量详情 Flyout（同一会话 Tab 同时只允许一个）。</summary>
    private ConnectionQualityFlyout? _flyout;

    /// <summary>Flyout 的锚点（常驻条状态入口或全屏药丸状态入口）。</summary>
    private FrameworkElement? _flyoutAnchor;

    private DateTime _shownAt = DateTime.MinValue;

    /// <summary>低级鼠标钩子：全屏未固定时，单击药丸以外区域立即收起药丸。</summary>
    private nint _mouseHook;
    private NativeMethods.LowLevelMouseProc? _mouseProc;

    public SessionHostView()
    {
        InitializeComponent();

        _autoHideTimer = new DispatcherTimer { Interval = InitialAutoHideDelay };
        _autoHideTimer.Tick += OnAutoHideTick;

        _revealTimer = new DispatcherTimer { Interval = FallbackRevealDelay };
        _revealTimer.Tick += OnRevealTimerTick;

        _edgeWatch = new DispatcherTimer { Interval = EdgeWatchInterval };
        _edgeWatch.Tick += OnEdgeWatchTick;

        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => RepositionOverlays();

        // Popup 是独立 HWND，其内部的 WPF 鼠标事件正常可用。
        PillBar.MouseEnter += (_, _) => _autoHideTimer.Stop();
        PillBar.MouseLeave += (_, _) => ScheduleAutoHide(ResolveHideDelay());
        PillBar.SizeChanged += (_, _) => RepositionPopup();
    }

    // ── 生命周期 ─────────────────────────────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window ??= Window.GetWindow(this);
        _main ??= System.Windows.Application.Current?.MainWindow?.DataContext as MainViewModel
                  ?? _window?.DataContext as MainViewModel;

        if (_main is not null)
        {
            _main.PropertyChanged -= OnMainViewModelChanged;
            _main.PropertyChanged += OnMainViewModelChanged;
        }

        if (_window is MainWindow mainWindow)
        {
            mainWindow.ToolbarRevealRequested -= OnToolbarRevealRequested;
            mainWindow.ToolbarRevealRequested += OnToolbarRevealRequested;
        }

        if (_window is not null)
        {
            _window.LocationChanged -= OnWindowMovedOrResized;
            _window.LocationChanged += OnWindowMovedOrResized;
            _window.SizeChanged -= OnWindowMovedOrResized;
            _window.SizeChanged += OnWindowMovedOrResized;
        }

        // 多会话下切换 Tab 靠 Collapsed/Visible，视图实例不销毁——每次切回来都要
        // 重新套用全屏模式（重建药丸 / 计时器 / 钩子），切走时拆掉交给下一个可见视图。
        IsVisibleChanged -= OnViewVisibilityChanged;
        IsVisibleChanged += OnViewVisibilityChanged;

        if (IsVisible)
        {
            RefreshScreenFullButton(_main?.IsScreenFull == true);
            ApplyScreenFullMode(_main?.IsScreenFull == true);
        }
    }

    /// <summary>
    /// 本视图可见性变化。切回来（且当前处于完全全屏）→ 重新套用药丸模式；
    /// 切走 → 拆掉本视图的悬浮药丸、计时器与低级鼠标钩子，避免多个后台视图的
    /// 药丸 / 钩子并存。（一次性的「首次可见」不够——切走再切回就不会再触发。）
    /// </summary>
    private void OnViewVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            RefreshScreenFullButton(_main?.IsScreenFull == true);
            ApplyScreenFullMode(_main?.IsScreenFull == true);
        }
        else
        {
            _edgeWatch.Stop();
            _autoHideTimer.Stop();
            _revealTimer.Stop();
            RemoveMouseHook();
            CloseQualityFlyout();
            CloseToolbarMenus();
            FullScreenHint.Visibility = Visibility.Collapsed;
            ToolbarPopup.IsOpen = false;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        IsVisibleChanged -= OnViewVisibilityChanged;
        _autoHideTimer.Stop();
        _revealTimer.Stop();
        _edgeWatch.Stop();
        RemoveMouseHook();
        CloseQualityFlyout();
        CloseToolbarMenus();
        ToolbarPopup.IsOpen = false;

        if (_window is MainWindow mainWindow)
        {
            mainWindow.ToolbarRevealRequested -= OnToolbarRevealRequested;
        }

        if (_window is not null)
        {
            _window.LocationChanged -= OnWindowMovedOrResized;
            _window.SizeChanged -= OnWindowMovedOrResized;
            _window = null;
        }

        if (_main is not null)
        {
            _main.PropertyChanged -= OnMainViewModelChanged;
            _main = null;
        }

        if (_protocolView is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _protocolView = null;
        SessionContent.Content = null;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not SessionTabViewModel tab)
        {
            return;
        }

        if (_tab is not null)
        {
            _tab.PropertyChanged -= OnTabPropertyChanged;
        }

        _tab = tab;
        tab.PropertyChanged += OnTabPropertyChanged;
        ApplyFileTransferLayout(tab.IsFileTransferOpen);
        ShowToolsFor(tab.ToolProtocol);
        // 标题栏工具条的状态入口 → 打开质量详情 Flyout（锚定在会话内容顶沿）
        tab.StatusEntryRequested += OnStatusEntryRequested;

        // 协议视图只创建一次；Tab 切换靠可见性，不重建视图，
        // 否则会话会被反复销毁重连。
        if (_protocolView is not null)
        {
            return;
        }

        var factory = App.Services.GetRequiredService<ISessionViewFactory>();
        _protocolView = factory.Create(tab);
        SessionContent.Content = _protocolView;
    }

    // ── 文件传输侧栏 ──────────────────────────────────────────────

    /// <summary>侧栏宽度（像素）。所有会话共用：用户调好一次，之后新开的会话沿用。</summary>
    private static double s_fileTransferWidth = 380;

    private const double FileTransferMinWidth = 300;
    private const double FileTransferMaxWidth = 900;
    private const double SessionMinWidth = 320;

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionTabViewModel.IsFileTransferOpen) && sender is SessionTabViewModel tab)
        {
            ApplyFileTransferLayout(tab.IsFileTransferOpen);
        }

        if (e.PropertyName == nameof(SessionTabViewModel.IsInterrupted)
            && _tab?.IsInterrupted == true && IsLoaded && IsVisible && IsScreenFullTier)
        {
            _autoHideTimer.Stop();
            ShowToolbar();
        }
    }

    /// <summary>
    /// 展开 / 收起侧栏：终端列与侧栏列并排，折叠时侧栏列宽为 0（终端铺满，与没有该功能时完全一致）。
    /// 终端列设最小宽度，防止侧栏被拖得太宽把终端挤没。
    /// </summary>
    private void ApplyFileTransferLayout(bool open)
    {
        if (open)
        {
            var width = Math.Clamp(s_fileTransferWidth, FileTransferMinWidth, FileTransferMaxWidth);
            FileTransferColumn.MinWidth = FileTransferMinWidth;
            FileTransferColumn.Width = new GridLength(width);
            FileTransferSplitterColumn.Width = new GridLength(5);
            SessionColumn.MinWidth = SessionMinWidth;
        }
        else
        {
            SessionColumn.MinWidth = 0;
            FileTransferColumn.MinWidth = 0;
            FileTransferColumn.Width = new GridLength(0);
            FileTransferSplitterColumn.Width = new GridLength(0);
        }

        var visibility = open ? Visibility.Visible : Visibility.Collapsed;
        FileTransferBackdrop.Visibility = visibility;
        FileTransferSplitter.Visibility = visibility;
        FileTransferPanelView.Visibility = visibility;
    }

    private void OnFileTransferSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => s_fileTransferWidth = Math.Clamp(FileTransferColumn.ActualWidth, FileTransferMinWidth, FileTransferMaxWidth);

    private void OnFileTransferCloseRequested(object? sender, EventArgs e)
    {
        if (_tab is not null)
        {
            _tab.IsFileTransferOpen = false;
        }
    }

    /// <summary>按协议显示悬浮药丸的工具分组（高速画面统一走 StreamToolsPill，与常规工具条 100% 对称）。</summary>
    private void ShowToolsFor(ProtocolType protocol)
    {
        var isFast = _tab?.IsFastStream == true;
        StreamToolsPill.Visibility = isFast ? Visibility.Visible : Visibility.Collapsed;
        RdpToolsPill.Visibility = !isFast && protocol == ProtocolType.Rdp ? Visibility.Visible : Visibility.Collapsed;
        SshToolsPill.Visibility = !isFast && protocol == ProtocolType.Ssh ? Visibility.Visible : Visibility.Collapsed;
        VncToolsPill.Visibility = !isFast && protocol == ProtocolType.Vnc ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 全屏 <-> 非全屏 ──────────────────────────────────────────

    private void OpenPillSubMenu(Button button, ContextMenu menu)
    {
        if (_pillSubMenu is not null)
        {
            _pillSubMenu.Closed -= OnPillSubMenuClosed;
            _pillSubMenu.IsOpen = false;
        }

        _pillSubMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += OnPillSubMenuClosed;
        _autoHideTimer.Stop();
        menu.IsOpen = true;
    }

    private void OnPillSubMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            menu.Closed -= OnPillSubMenuClosed;
            if (ReferenceEquals(_pillSubMenu, menu))
                _pillSubMenu = null;
        }

        if (IsLoaded && IsVisible && IsScreenFullTier)
            ScheduleAutoHide(ResolveHideDelay());
    }

    private void OnPillStreamQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _tab is null) return;
        if (_tab.IsWinStream)
            OpenPillSubMenu(button, SessionToolsBar.BuildWinStreamQualityMenu(_tab));
        else if (_tab.IsMacStream)
            OpenPillSubMenu(button, SessionToolsBar.BuildMacQualityMenu(_tab));
    }

    private void OnPillStreamScaleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _tab is null) return;
        OpenPillSubMenu(button, SessionToolsBar.BuildStreamScaleMenu(_tab));
    }

    private void OnPillMacCtrlToCmdClick(object sender, RoutedEventArgs e)
    {
        if (_tab is { IsMacStream: true } tab)
            tab.ToggleMacCtrlToCmd();
    }

    private void OnPillStreamMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _tab is null) return;
        var menu = new ContextMenu();
        foreach (var item in SessionToolsBar.BuildMoreItems("Stream", _tab))
            menu.Items.Add(item);
        OpenPillSubMenu(button, menu);
    }

    private void OnPillMacQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _tab is not { IsMacStream: true } tab) return;
        OpenPillSubMenu(button, SessionToolsBar.BuildMacQualityMenu(tab));
    }

    private void OnPillMacMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _tab is not { IsMacStream: true } tab) return;
        var menu = new ContextMenu();
        foreach (var item in SessionToolsBar.BuildMoreItems("Vnc", tab))
            menu.Items.Add(item);
        OpenPillSubMenu(button, menu);
    }

    private void OnMainViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel main)
        {
            return;
        }

        switch (e.PropertyName)
        {
            // 药丸只属于完全全屏：进入时装载，退到窗口最大化或常规档时立即拆除。
            case nameof(MainViewModel.IsScreenFull):
                ApplyScreenFullMode(main.IsScreenFull);
                RefreshScreenFullButton(main.IsScreenFull);
                break;
        }
    }

    /// <summary>
    /// 同步药丸上「完全全屏」按钮的双态图标与提示。图标为
    /// <c>Ui.FullScreen</c> / <c>Ui.ExitFullScreen</c>。
    /// 该按钮从不禁用、从不隐藏——与 macOS 药丸上的同类按钮一致。
    /// </summary>
    private void RefreshScreenFullButton(bool screenFull)
    {
        ScreenFullButton.Content = TryFindResource(
            screenFull ? "Ui.ExitFullScreen" : "Ui.FullScreen") ?? ScreenFullButton.Content;
        ScreenFullButton.ToolTip = screenFull ? "退出完全全屏 (F11)" : "完全全屏 (F11)";
    }

    /// <summary>只对当前可见（选中）的会话装卸完全全屏药丸，避免影响后台会话。</summary>
    private void ApplyScreenFullMode(bool screenFull)
    {
        if (!IsVisible)
        {
            return;
        }

        if (screenFull)
        {
            // 进入完全全屏：药丸默认自动隐藏（沉浸式），从顶部居中出现，随即排定收起。
            _userMoved = false;
            SetPinnedState(false);
            ShowToolbar();
            _edgeWatch.Start();
            InstallMouseHook();
            ScheduleAutoHide(MaybeShowFirstRunHint() ? HintVisibleDelay : InitialAutoHideDelay);
        }
        else
        {
            // 退到窗口最大化或常规档：先关闭可能锚定在药丸按钮上的 Flyout，
            // 再拆除药丸及其计时器 / 钩子，避免保留失效的定位锚点。
            CloseQualityFlyout();
            CloseToolbarMenus();
            _edgeWatch.Stop();
            _autoHideTimer.Stop();
            _revealTimer.Stop();
            RemoveMouseHook();
            FullScreenHint.Visibility = Visibility.Collapsed;
            ToolbarPopup.IsOpen = false;
        }
    }

    /// <summary>
    /// 首次进全屏时展示一次性提示：工具条会自动隐藏、鼠标移到顶沿再唤出。
    /// <returns>本次展示了提示返回 true（调用方据此延长驻留时间）。</returns>
    /// </summary>
    private bool MaybeShowFirstRunHint()
    {
        var settings = App.Services.GetService<AppSettings>();
        if (settings is null || settings.SessionFullScreenHintShown)
        {
            return false;
        }

        FullScreenHint.Visibility = Visibility.Visible;
        settings.SessionFullScreenHintShown = true;
        _ = App.Services.GetService<JsonSettingsStore>()?.SaveAsync(settings);
        return true;
    }

    private void OnPinChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPin)
        {
            return;
        }

        _pinned = PinToggle.IsChecked == true;

        if (_pinned)
        {
            _autoHideTimer.Stop();
            ShowToolbar();
        }
        else
        {
            ScheduleAutoHide(ResolveHideDelay());
        }
    }

    private void SetPinnedState(bool pinned)
    {
        _pinned = pinned;
        if (PinToggle.IsChecked != pinned)
        {
            _syncingPin = true;
            PinToggle.IsChecked = pinned;
            _syncingPin = false;
        }
    }

    // ── 顶沿唤出 / 自动隐藏 ───────────────────────────────────────

    private void OnEdgeWatchTick(object? sender, EventArgs e)
    {
        if (_pinned || _dragging || !IsLoaded || !IsVisible)
        {
            return;
        }

        if (!TryGetCursorRelativeToRoot(out var rel))
        {
            return;
        }

        if (ToolbarPopup.IsOpen)
        {
            if (IsInKeepZone(rel))
            {
                _autoHideTimer.Stop();
            }
            else if (!_autoHideTimer.IsEnabled)
            {
                ScheduleAutoHide(ResolveHideDelay());
            }
        }
        else if (IsInRevealBand(rel))
        {
            if (!_revealTimer.IsEnabled)
            {
                // 只在未计时装表、不反复重置：光标沿顶沿缓慢横移也算持续悬停。
                _revealTimer.Interval = ResolveRevealDelay();
                _revealTimer.Start();
            }
        }
        else
        {
            _revealTimer.Stop();
        }
    }

    /// <summary>
    /// 取光标位置并换算到 RootGrid 左上角为原点的坐标系（DIU）。取不到（无呈现源等）返回 false。
    /// </summary>
    private bool TryGetCursorRelativeToRoot(out Point rel)
    {
        rel = default;
        var source = PresentationSource.FromVisual(RootGrid);
        if (source?.CompositionTarget is null || !NativeMethods.GetCursorPos(out var cursor))
        {
            return false;
        }

        var origin = RootGrid.PointToScreen(new Point(0, 0));
        rel = source.CompositionTarget.TransformFromDevice.Transform(
            new Point(cursor.X - origin.X, cursor.Y - origin.Y));
        return true;
    }

    /// <summary>仅在胶囊对应的屏幕顶沿窄带唤出；高度按物理像素换算。</summary>
    private bool IsInRevealBand(Point rel)
    {
        var dpi = VisualTreeHelper.GetDpi(RootGrid);
        var height = EdgeRevealBand / dpi.DpiScaleY;
        var width = PillBar.ActualWidth > 0 ? PillBar.ActualWidth : 320;
        var left = _userMoved
            ? ToolbarPopup.HorizontalOffset + PillBar.Margin.Left
            : InitialPillLeft(width);
        return rel.X >= Math.Max(0, left) && rel.X <= Math.Min(RootGrid.ActualWidth, left + width)
            && rel.Y >= 0 && rel.Y <= height;
    }

    /// <summary>悬停意图计时到点：复核光标仍贴着顶沿带才唤出（装表后光标可能早已离开）。</summary>
    private void OnRevealTimerTick(object? sender, EventArgs e)
    {
        _revealTimer.Stop();

        if (_pinned || _dragging || !IsLoaded || !IsVisible
            || !TryGetCursorRelativeToRoot(out var rel) || !IsInRevealBand(rel))
        {
            return;
        }

        ShowToolbar();
    }

    private void OnToolbarRevealRequested(object? sender, EventArgs e)
    {
        if (!IsLoaded || !IsVisible || !IsScreenFullTier
            || !ReferenceEquals(_main?.SelectedTab, _tab))
        {
            return;
        }

        if (_dragging)
        {
            EndDrag();
        }

        _userMoved = false;
        _forcedVisibleUntil = DateTime.UtcNow.AddSeconds(5);
        _revealTimer.Stop();
        ShowToolbar();
        RepositionPopup();
        ScheduleAutoHide(TimeSpan.FromSeconds(5));
    }

    /// <summary>顶沿悬停唤出延迟——按当前全屏档位从设置实时解析，改设置即生效。</summary>
    private TimeSpan ResolveRevealDelay() =>
        App.Services.GetService<AppSettings>()?.GetRevealDelay(IsScreenFullTier) ?? FallbackRevealDelay;

    /// <summary>鼠标离开后收起延迟——按当前全屏档位从设置实时解析，改设置即生效。</summary>
    private TimeSpan ResolveHideDelay() =>
        App.Services.GetService<AppSettings>()?.GetHideDelay(IsScreenFullTier) ?? FallbackHideDelay;

    /// <summary>当前会话是否处于「完全全屏」档（相对「窗口最大化」档）。</summary>
    private bool IsScreenFullTier => _main?.IsScreenFull == true;

    /// <summary>光标是否处于“停留”感应区（药丸本体 + 其上到屏幕顶、四周留边）。</summary>
    private bool IsInKeepZone(Point rel)
    {
        var pillLeft = ToolbarPopup.HorizontalOffset + PillBar.Margin.Left;
        var left = pillLeft - KeepZonePadX;
        var right = pillLeft + PillBar.ActualWidth + KeepZonePadX;
        var bottom = ToolbarPopup.VerticalOffset + PillBar.Margin.Top + PillBar.ActualHeight + KeepZonePadY;

        return rel.X >= left && rel.X <= right && rel.Y >= -EdgeRevealBand && rel.Y <= bottom;
    }

    private void OnAutoHideTick(object? sender, EventArgs e)
    {
        _autoHideTimer.Stop();

        if (_pinned || _dragging || PillBar.IsMouseOver || IsToolbarMenuOpen || _flyout is { IsVisible: true })
        {
            return;
        }

        HideToolbar(immediate: false);
    }

    private void ScheduleAutoHide(TimeSpan delay)
    {
        // 连接质量 Flyout 打开期间不自动收起药丸（Flyout 由它呼出，需保持可见）。
        if (_pinned || IsToolbarMenuOpen || _flyout is { IsVisible: true })
        {
            return;
        }

        _autoHideTimer.Stop();
        _autoHideTimer.Interval = delay;
        _autoHideTimer.Start();
    }

    private void ShowToolbar()
    {
        if (ToolbarPopup.IsOpen)
        {
            return;
        }

        ToolbarPopup.IsOpen = true;
        _shownAt = DateTime.UtcNow;
        Dispatcher.BeginInvoke(RepositionPopup, DispatcherPriority.Loaded);
    }

    private void HideToolbar(bool immediate)
    {
        if (!ToolbarPopup.IsOpen || _pinned || _dragging || IsToolbarMenuOpen)
        {
            return;
        }

        var remaining = _forcedVisibleUntil - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            ScheduleAutoHide(remaining);
            return;
        }

        // 连接中 / 断线时始终保留（状态信息与关闭入口重要）。
        if (_tab is { IsConnected: false })
        {
            return;
        }

        // 定时收起时给一小段驻留期，避免顶沿掠过一闪而过；单击远端隐藏则立即。
        if (!immediate && DateTime.UtcNow - _shownAt < MinVisibleTime)
        {
            ScheduleAutoHide(ResolveHideDelay());
            return;
        }

        FullScreenHint.Visibility = Visibility.Collapsed;
        ToolbarPopup.IsOpen = false;
    }

    // ── 单击远端画面即收起（低级鼠标钩子）──────────────────────

    private void InstallMouseHook()
    {
        if (_mouseHook != 0)
        {
            return;
        }

        _mouseProc ??= LowLevelMouseHook;
        _mouseHook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WhMouseLl, _mouseProc, NativeMethods.GetModuleHandle(null), 0);
    }

    private void RemoveMouseHook()
    {
        if (_mouseHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
    }

    private nint LowLevelMouseHook(int nCode, nint wParam, nint lParam)
    {
        // 连接质量 Flyout 打开期间不因「点击药丸以外」收起药丸——Flyout 也需要被交互。
        if (nCode >= 0 && !_pinned && !IsToolbarMenuOpen && _flyout is not { IsVisible: true } && IsButtonDown(wParam))
        {
            var x = Marshal.ReadInt32(lParam);
            var y = Marshal.ReadInt32(lParam, 4);

            if (ToolbarPopup.IsOpen)
            {
                if (!IsPointOverPill(x, y))
                {
                    // 不吞事件——点击照常送到远端画面，只是顺手收起药丸。
                    Dispatcher.BeginInvoke(new Action(() => HideToolbar(immediate: true)));
                }
            }
            else if (_revealTimer.IsEnabled)
            {
                // 唤出挂起期间点击远端 = 在与远端交互，取消挂起——否则点远端
                // 顶部 UI 后药丸会在延迟到点时突然弹出，挡住刚点的地方。
                Dispatcher.BeginInvoke(new Action(_revealTimer.Stop));
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static bool IsButtonDown(nint wParam)
    {
        var msg = (int)wParam;
        return msg is NativeMethods.WmLButtonDown
            or NativeMethods.WmRButtonDown
            or NativeMethods.WmMButtonDown;
    }

    private bool IsPointOverPill(int screenX, int screenY)
    {
        if (!PillBar.IsVisible || PresentationSource.FromVisual(PillBar) is null)
        {
            return false;
        }

        try
        {
            var topLeft = PillBar.PointToScreen(new Point(0, 0));
            var bottomRight = PillBar.PointToScreen(new Point(PillBar.ActualWidth, PillBar.ActualHeight));
            return screenX >= topLeft.X - 4 && screenX <= bottomRight.X + 4
                && screenY >= topLeft.Y - 4 && screenY <= bottomRight.Y + 4;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ── 拖动 ─────────────────────────────────────────────────────

    private void OnToolbarDragStart(object sender, MouseButtonEventArgs e)
    {
        // 点在按钮 / 切换器等交互控件上时不拖动。
        if (IsInteractive(e.OriginalSource) || !NativeMethods.GetCursorPos(out var p))
        {
            return;
        }

        _dragging = true;
        _userMoved = true;
        _dragAnchorPx = new Point(p.X, p.Y);
        _dragStartH = ToolbarPopup.HorizontalOffset;
        _autoHideTimer.Stop();
        PillBar.CaptureMouse();
        e.Handled = true;
    }

    private void OnToolbarDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var p))
        {
            return;
        }

        var source = PresentationSource.FromVisual(this);
        var toDiu = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var delta = toDiu.Transform(new Vector(p.X - _dragAnchorPx.X, p.Y - _dragAnchorPx.Y));

        ToolbarPopup.HorizontalOffset = ClampHorizontal(_dragStartH + delta.X);
        ToolbarPopup.VerticalOffset = 0;
    }

    private void OnToolbarDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            EndDrag();
            e.Handled = true;
        }
    }

    private void EndDrag()
    {
        _dragging = false;
        PillBar.ReleaseMouseCapture();
        ScheduleAutoHide(ResolveHideDelay());
    }

    private static bool IsInteractive(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ButtonBase or MenuItem)
            {
                return true;
            }
        }

        return false;
    }

    // ── Popup 定位（跟随窗口、居中、限制在可视区）────────────────

    private void OnWindowMovedOrResized(object? sender, EventArgs e) => RepositionOverlays();

    private void RepositionOverlays()
    {
        RepositionPopup();
        PositionQualityFlyout();
    }

    /// <summary>
    /// Popup 默认不会随窗口移动 / 布局变化重新定位。这里重算偏移：
    /// 未被用户拖动过则回到顶部居中，否则夹在可视区内，再轻推一下触发重排。
    /// </summary>
    private void RepositionPopup()
    {
        if (!ToolbarPopup.IsOpen)
        {
            return;
        }

        double h;
        double v;

        if (_userMoved)
        {
            h = ClampHorizontal(ToolbarPopup.HorizontalOffset);
            v = 0;
        }
        else
        {
            // 定位的是「可见的药丸本体」，需要扣掉 Border 自身的左边距。
            var barWidth = PillBar.ActualWidth > 0 ? PillBar.ActualWidth : 320;
            h = Math.Max(0, InitialPillLeft(barWidth) - PillBar.Margin.Left);
            v = 0;
        }

        ToolbarPopup.HorizontalOffset = h + 0.5;
        ToolbarPopup.HorizontalOffset = h;
        ToolbarPopup.VerticalOffset = v;
    }

    /// <summary>药丸未被拖动时的左缘位置（相对 RootGrid）：按设置靠左 / 居中 / 靠右，靠边时留出一点边距。</summary>
    private double InitialPillLeft(double barWidth)
    {
        const double EdgeMargin = 24;
        var free = Math.Max(0, RootGrid.ActualWidth - barWidth);
        // 非 RemoteFlow 的宿主（单元测试里的 Application）没有 DI 容器，按默认居中处理。
        var position = System.Windows.Application.Current is App
            ? App.Services.GetService<AppSettings>()?.SessionPillPosition ?? SessionPillPosition.Center
            : SessionPillPosition.Center;
        return position switch
        {
            SessionPillPosition.Left => Math.Min(EdgeMargin, free),
            SessionPillPosition.Right => Math.Max(0, free - EdgeMargin),
            _ => free / 2,
        };
    }

    private double ClampHorizontal(double value)
    {
        var barWidth = PillBar.ActualWidth > 0 ? PillBar.ActualWidth : 320;
        var min = MinVisibleExtent - barWidth;
        var max = Math.Max(min, RootGrid.ActualWidth - MinVisibleExtent);
        return Math.Clamp(value, min, max);
    }

    // ── 会话切换 / 窗口控制 ──────────────────────────────────────

    private void OnPillContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (_tab is null || _window?.TryFindResource("SessionTabContextMenu") is not ContextMenu menu)
        {
            return;
        }

        if (_sessionMenu is not null)
        {
            _sessionMenu.IsOpen = false;
        }
        if (_pillContextMenu is not null)
        {
            _pillContextMenu.IsOpen = false;
        }

        _pillContextMenu = menu;
        menu.DataContext = _tab;
        menu.PlacementTarget = PillBar;
        menu.Placement = PlacementMode.MousePoint;
        menu.Closed += OnPillContextMenuClosed;
        _autoHideTimer.Stop();
        menu.IsOpen = true;
    }

    private void OnPillContextMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            menu.Closed -= OnPillContextMenuClosed;
            if (ReferenceEquals(_pillContextMenu, menu))
            {
                _pillContextMenu = null;
            }
        }

        if (IsLoaded && IsVisible && IsScreenFullTier)
        {
            ScheduleAutoHide(ResolveHideDelay());
        }
    }

    private void CloseToolbarMenus()
    {
        if (_sessionMenu is not null)
        {
            _sessionMenu.IsOpen = false;
        }

        if (_pillContextMenu is not null)
        {
            _pillContextMenu.IsOpen = false;
        }

        if (_pillSubMenu is not null)
        {
            _pillSubMenu.IsOpen = false;
        }
    }

    private void OnSessionSwitchClick(object sender, RoutedEventArgs e)
    {
        if (_main is null)
        {
            return;
        }

        _sessionMenu ??= new ContextMenu { PlacementTarget = SessionSwitchButton, Placement = PlacementMode.Bottom };
        _sessionMenu.Items.Clear();

        foreach (var tab in _main.Tabs.OfType<SessionTabViewModel>())
        {
            var current = tab;
            var item = new MenuItem
            {
                Header = current.Title,
                IsChecked = ReferenceEquals(current, _main.SelectedTab),
                FontWeight = ReferenceEquals(current, _main.SelectedTab) ? FontWeights.SemiBold : FontWeights.Normal
            };
            MenuItemAssist.SetIconKey(item, UiIconResources.ProtocolKey(current.ToolProtocol));
            item.Click += (_, _) => _main.SelectedTab = current;
            _sessionMenu.Items.Add(item);
        }

        if (_sessionMenu.Items.Count == 0)
        {
            return;
        }

        _autoHideTimer.Stop();
        _sessionMenu.IsOpen = true;
    }

    private void OnMinimizeWindow(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.WindowState = WindowState.Minimized;
        }
    }

    // ── 连接质量详情 Flyout ──────────────────────────────────────

    private DateTime _lastStatusClick = DateTime.MinValue;

    /// <summary>常驻条 / 全屏药丸的状态入口点击 → 打开 Flyout。</summary>
    private void OnStatusEntryRequested(object? sender, EventArgs e)
    {
        if (DebounceStatusEntry())
        {
            return;
        }

        OpenQualityFlyout(QualityFlyoutAnchor);
    }

    private void OnStatusEntryClick(object sender, RoutedEventArgs e)
    {
        if (DebounceStatusEntry())
        {
            return;
        }

        if (sender is FrameworkElement anchor)
        {
            OpenQualityFlyout(anchor);
        }
    }

    /// <summary>
    /// 状态入口点击防抖：双击会触发 Flyout 开→（第二击令主窗激活、Flyout 失活关闭）→开
    /// 的竞态；owned + ShowInTaskbar=False 的无边框窗口在这种反复激活/关闭中会把宿主
    /// 窗口最小化（已知 WPF 问题）。系统双击间隔默认 500ms，窗口内的第二次点击直接吞掉。
    /// 标题栏工具条与悬浮药丸两个入口共用同一防抖。
    /// </summary>
    private bool DebounceStatusEntry()
    {
        var now = DateTime.UtcNow;
        if (now - _lastStatusClick < TimeSpan.FromMilliseconds(500))
        {
            return true;
        }

        _lastStatusClick = now;
        return false;
    }

    /// <summary>
    /// 打开（或切换）连接质量详情 Flyout。同一会话 Tab 只允许一个实例：
    /// 已打开时再次点击同一入口 = 关闭；点击另一入口 = 重新定位。
    /// Flyout 用独立顶层窗口承载，因此能盖在 RDP ActiveX airspace 之上。
    /// </summary>
    private void OpenQualityFlyout(FrameworkElement anchor)
    {
        if (_tab is null)
        {
            return;
        }

        if (_flyout is { IsVisible: true })
        {
            if (ReferenceEquals(_flyoutAnchor, anchor))
            {
                CloseQualityFlyout();
            }
            else
            {
                _flyoutAnchor = anchor;
                PositionQualityFlyout();
            }

            return;
        }

        _flyout = null; // 上一实例已关闭，清引用重建
        _flyoutAnchor = anchor;

        var flyout = new ConnectionQualityFlyout
        {
            DataContext = _tab
        };
        flyout.Closed += OnQualityFlyoutClosed;
        _flyout = flyout;

        // 先按估算高度定位，Show 后拿到真实高度再精修，避免闪到 (0,0)。
        PositionQualityFlyout();
        flyout.Show();
        flyout.UpdateLayout();
        PositionQualityFlyout();

        // 打开即测一次（命令运行中自动禁用，天然防重入）。
        _tab.Quality.RedetectCommand.Execute(null);
    }

    private void CloseQualityFlyout()
    {
        if (_flyout is not { } flyout)
        {
            return;
        }

        flyout.Close();
        _flyout = null;
        _flyoutAnchor = null;
    }

    private void OnQualityFlyoutClosed(object? sender, EventArgs e)
    {
        if (sender is ConnectionQualityFlyout flyout)
        {
            flyout.Closed -= OnQualityFlyoutClosed;
            _tab?.Quality.CancelRunningProbe();

            // Esc / 关闭按钮等用户主动关闭时，把键盘焦点还给会话画面（RDP ActiveX 等）；
            // 因点击外部（Deactivated）而关闭时焦点已由该点击决定，不再争夺。
            if (flyout.CloseByUserIntent)
            {
                _tab?.RequestSessionFocus();
            }
        }

        if (ReferenceEquals(_flyout, sender))
        {
            _flyout = null;
        }

        _flyoutAnchor = null;
    }

    /// <summary>把 Flyout 定位到锚点按钮下方，并夹在主窗口可视区内。</summary>
    private void PositionQualityFlyout()
    {
        if (_flyout is not { } flyout || _flyoutAnchor is not { } anchor)
        {
            return;
        }

        var window = _window ?? Window.GetWindow(this);
        if (window is null)
        {
            return;
        }

        if (!anchor.IsVisible || PresentationSource.FromVisual(anchor) is null)
        {
            return;
        }

        var source = PresentationSource.FromVisual(window);
        var toDiu = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        Point windowOriginPx;
        Point anchorBottomPx;
        try
        {
            windowOriginPx = window.PointToScreen(new Point(0, 0));
            anchorBottomPx = anchor.PointToScreen(new Point(0, anchor.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            // 全屏档切换或 Tab 切换期间，锚点可能刚从可视树移除。
            return;
        }

        var relDiu = toDiu.Transform(new Point(
            anchorBottomPx.X - windowOriginPx.X,
            anchorBottomPx.Y - windowOriginPx.Y));

        const double gap = 8;
        const double edgeMargin = 8;
        var flyoutWidth = flyout.ActualWidth > 0 ? flyout.ActualWidth : flyout.Width;
        var flyoutHeight = flyout.ActualHeight > 0 ? flyout.ActualHeight : 430;

        var x = Math.Clamp(
            window.Left + relDiu.X,
            window.Left + edgeMargin,
            window.Left + window.ActualWidth - flyoutWidth - edgeMargin);

        var yBelow = window.Top + relDiu.Y + gap;
        var yMax = window.Top + window.ActualHeight - flyoutHeight - edgeMargin;
        var y = yBelow > yMax
            ? Math.Max(window.Top + edgeMargin, window.Top + relDiu.Y - gap - flyoutHeight)
            : yBelow;

        flyout.Left = Math.Round(x);
        flyout.Top = Math.Round(y);
    }

    // ── 互操作 ───────────────────────────────────────────────────

    private static class NativeMethods
    {
        public const int WhMouseLl = 14;
        public const int WmLButtonDown = 0x0201;
        public const int WmRButtonDown = 0x0204;
        public const int WmMButtonDown = 0x0207;

        public delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT point);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint GetModuleHandle(string? moduleName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc proc, nint hMod, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(nint hook);

        [DllImport("user32.dll")]
        public static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }
    }
}
