using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteFlow.App.Mac.Host;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 主窗口 —— 原生四栏（导航 / 连接资源 / 连接列表 / 详情，一比一对齐 Windows 版
/// 「图标栏 + 资源分组栏 + 连接主机栏 + 详情栏」）。资源导航与列表各自订阅共享的
/// <see cref="ConnectionsPageViewModel"/>；设置走独立偏好窗口（⌘,）。
/// </summary>
public sealed class MainWindowController : NSWindowController
{
    private readonly IServiceProvider _services;
    private readonly ConnectionsPageViewModel _connectionsVm;
    private readonly SessionManager _sessions;

    private readonly UnifiedTopBar _topBar = new();
    private NSLayoutConstraint _topBarHeight = null!;
    private readonly ConnectionResourcePane _resourcePane;
    private readonly ConnectionListPane _listPane;
    private readonly DetailView _detail = new();
    private readonly SessionPillBar _pill = new();
    private bool _stageIsSession;

    /// <summary>会话画面的三档视图模式。</summary>
    private enum ViewMode
    {
        /// <summary>常规三栏：导航 + 列表 + 详情（会话在详情列，带 Tab 条）。</summary>
        Normal,
        /// <summary>窗口内全屏：折叠导航列与列表列，会话铺满窗口；窗口仍是窗口。</summary>
        WindowFull,
        /// <summary>完全全屏：在窗口内全屏基础上进入 macOS 原生全屏（整屏、菜单栏自动隐藏）。</summary>
        ScreenFull,
    }

    private ViewMode _mode = ViewMode.Normal;
    private bool _resourceWasCollapsed;
    private bool _listWasCollapsed;
    private HotZone _pillHotZone = null!;
    private readonly NSView _stage = new() { TranslatesAutoresizingMaskIntoConstraints = false };
    private NSView _detailRoot = null!;

    /// <summary>详情栏的默认宽度约束（见 BuildSplit 里的说明）。列表栏靠它腾出的剩余空间伸缩。</summary>
    private NSLayoutConstraint _detailWidth = null!;
    private readonly NSSplitViewController _split = new();
    private NSSplitViewItem? _resourceItem;
    private NSSplitViewItem? _listItem;
    private NSSplitViewItem? _detailItem;
    /// <summary>当前页是否有可折叠的列表列（首页 / 凭据没有）。</summary>
    private bool _listApplicable = true;

    // 会话 Id → 其画面视图（SshTerminalView / VncScreenView）。多 Tab 并存。
    private readonly Dictionary<Guid, NSView> _sessionViews = new();
    private readonly Dictionary<Guid, string> _sessionNames = new();
    /// <summary>会话 Id → 它连的那条连接，会话结束后用来把详情页切回该连接的信息卡。</summary>
    private readonly Dictionary<Guid, Guid> _sessionProfileIds = new();
    /// <summary>会话 Id → 完整连接配置（供顶栏「文件传输」按钮直接复用，支持临时 P2P 托管设备）。</summary>
    private readonly Dictionary<Guid, ConnectionProfile> _sessionProfiles = new();

    private NavSidebar.Item? _currentNav;

    public MainWindowController(IServiceProvider services)
        : base(NewWindow())
    {
        _services = services;
        _sessions = services.GetRequiredService<SessionManager>();

        _connectionsVm = services.GetRequiredService<ConnectionsPageViewModel>();
        _resourcePane = new ConnectionResourcePane(_connectionsVm);
        _listPane = new ConnectionListPane(
            _connectionsVm,
            HydrateConnectionMetaAsync,
            services.GetRequiredService<ICredentialRepository>());

        Window.Title = "RemoteFlow";
        Window.ContentMinSize = new CGSize(1020, 580);
        Window.TitleVisibility = NSWindowTitleVisibility.Hidden;
        Window.TitlebarAppearsTransparent = true;
        Window.TitlebarSeparatorStyle = NSTitlebarSeparatorStyle.None;
        Window.CollectionBehavior |= NSWindowCollectionBehavior.FullScreenPrimary;
        Window.AcceptsMouseMovedEvents = true;

        BuildSplit();

        var appSettings = services.GetRequiredService<AppSettings>();
        Palette.Material = WindowMaterial.Solid;
        Palette.Transparency = 0;
        ApplyGlassAppearance(WindowMaterial.Solid);
        if (services.GetRequiredService<IThemeService>() is AppKitThemeService themeService)
        {
            themeService.GlassAppearanceChanged += (_, _) =>
                NSApplication.SharedApplication.BeginInvokeOnMainThread(
                    () => ApplyGlassAppearance(Palette.Material));
            themeService.EffectiveThemeChanged += (_, _) =>
                NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                {
                    ApplyGlassAppearance(Palette.Material);
                    (_statusBar as StatusBarView)?.RefreshTheme();
                });
        }

        // 初始尺寸放在 ContentViewController 设好**之后** —— 见 ApplyInitialSizeAndCenter。
        ApplyInitialSizeAndCenter();

        _resourcePane.PageRequested += OnNavSelected;
        _listPane.ConnectionSelected += (_, c) => ShowInfoCard(c);
        _listPane.ConnectionActivated += (_, c) => _ = OpenAsync(c.Profile, c.Name);
        _listPane.FileTransferRequested += (_, c) => _ = OpenFileTransferAsync(c);
        _listPane.NewConnectionRequested += (_, _) => BeginNewConnection();
        _listPane.NewCredentialRequested += (_, _) => BeginNewCredential();
        _listPane.ToggleSidebarRequested += (_, _) => ToggleSidebarPane();
        _listPane.ToggleInspectorRequested += (_, _) => ToggleInspectorPane();
        _listPane.ReturnSessionRequested += (_, _) => ReturnToSessions();
        _detail.ConnectRequested += (_, c) => _ = OpenAsync(c.Profile, c.Name);
        _detail.FileTransferRequested += (_, c) => _ = OpenFileTransferAsync(c);
        _detail.NewConnectionRequested += (_, _) => BeginNewConnection();
        _detail.EffectiveAppearanceChanged += (_, _) =>
            (_services.GetService<IThemeService>() as Host.AppKitThemeService)?.SyncSystemAppearance();

        _connectionsVm.OpenStandardVncRequested += (_, p) => _ = OpenAsync(p, p.Name, RemoteFlow.Core.Sessions.SessionKind.StandardVnc);
        _connectionsVm.OpenMacStreamTunnelRequested += (_, p) => _ = OpenAsync(p, p.Name, RemoteFlow.Core.Sessions.SessionKind.MacStreamTunnel);
        _connectionsVm.OpenWinStreamRequested += (_, p) => _ = OpenAsync(p, p.Name, RemoteFlow.Core.Sessions.SessionKind.WinStream);
        _connectionsVm.OpenWinStreamTunnelRequested += (_, p) => _ = OpenAsync(p, p.Name, RemoteFlow.Core.Sessions.SessionKind.WinStreamTunnel);
        _connectionsVm.OpenStandardRdpRequested += (_, p) => _ = OpenAsync(p, p.Name, RemoteFlow.Core.Sessions.SessionKind.StandardRdp);
        _connectionsVm.NewSessionRequested += (_, p) => _ = OpenAsync(p, p.Name, forceNew: true);
        _connectionsVm.DirectConnectRequested += (_, p) => _ = OpenDirectAsync(p);
        _connectionsVm.OpenDirectDiagnosticsRequested += (_, _) => ShowDirectDiagnostics();

        _topBar.WorkbenchSelected += (_, _) => ShowDetailStage();
        _topBar.SessionSelected += (_, id) => ShowSessionStage(id);
        _topBar.SessionClosed += (_, id) => _ = CloseSessionAsync(id);
        _topBar.SessionReconnectRequested += (_, id) => _ = ReconnectSessionTabAsync(id);
        _topBar.SessionCloseOthersRequested += (_, id) => _ = CloseOtherSessionsAsync(id);
        _topBar.SessionCloseAllRequested += (_, _) => _ = CloseAllSessionsAsync();
        _topBar.CommandPaletteRequested += (_, _) => OpenCommandPalette();
        _topBar.SettingsRequested += (_, _) => OpenSettings();

        _pill.SessionsProvider = () => _topBar.Sessions;
        _pill.SessionPicked += (_, id) => ShowSessionStage(id);
        _pill.ExitOneLevelRequested += (_, _) => ExitOneLevel();
        _pill.ToggleScreenFullRequested += (_, _) => ToggleScreenFullScreen();
        _pill.MinimizeRequested += (_, _) => Window.Miniaturize(null);
        _pill.CloseSessionRequested += (_, _) =>
        {
            if (_activeSessionId != Guid.Empty)
            {
                _ = CloseSessionAsync(_activeSessionId);
            }
        };
        WireFullScreenNotifications();
        WirePillDismissOnContentClick();
        _sessions.SessionClosed += (_, id) =>
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() => DropSession(id));
        _sessions.SessionsChanged += (_, _) =>
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                _listPane.RefreshRowStatus();
                SyncStatusBar();
                if (_currentNav == NavSidebar.Item.Home && !_stageIsSession)
                {
                    _detail.ShowHome(GetHomeVm());
                }

                SyncTabStates();
                SyncPill();
            });

        _connectionsVm.OpenConnectionRequested += (_, profile) => _ = OpenAsync(profile, profile.Name);
        _connectionsVm.NavigationRequested += (_, page) => NavigateTo(page);

        _ = StartAsync();
    }

    private NSVisualEffectView? _glass;
    private NSView? _baseTint;

    /// <summary>
    /// 对齐 Windows 版「整窗统一机身底色（Bg.Base）+ 内容靠卡片分层」设计：
    /// 纯色模式铺纯色机身（#F3F3F3 / #15171C）；玻璃模式铺柔和的 UnderWindowBackground
    /// 底材再叠一层统一的 Bg.Base 亮度薄涂，彻底消除「周围透明、中间不透明」的视觉割裂。
    /// </summary>
    private void ApplyGlassAppearance(WindowMaterial material)
    {
        if (Window.ContentView is { } host)
        {
            if (_baseTint is null)
            {
                _baseTint = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
                host.AddSubview(_baseTint, NSWindowOrderingMode.Below, null);
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    _baseTint.LeadingAnchor.ConstraintEqualTo(host.LeadingAnchor),
                    _baseTint.TrailingAnchor.ConstraintEqualTo(host.TrailingAnchor),
                    _baseTint.TopAnchor.ConstraintEqualTo(host.TopAnchor),
                    _baseTint.BottomAnchor.ConstraintEqualTo(host.BottomAnchor),
                });
            }

            if (material == WindowMaterial.Solid)
            {
                Window.IsOpaque = true;
                Window.BackgroundColor = NSColor.WindowBackground;
                _glass?.RemoveFromSuperview();
                _glass = null;
            }
            else
            {
                Window.IsOpaque = false;
                Window.BackgroundColor = NSColor.Clear;
                if (_glass is null)
                {
                    _glass = new NSVisualEffectView
                    {
                        BlendingMode = NSVisualEffectBlendingMode.BehindWindow,
                        State = NSVisualEffectState.FollowsWindowActiveState,
                        TranslatesAutoresizingMaskIntoConstraints = false,
                    };
                    host.AddSubview(_glass, NSWindowOrderingMode.Below, _baseTint);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        _glass.LeadingAnchor.ConstraintEqualTo(host.LeadingAnchor),
                        _glass.TrailingAnchor.ConstraintEqualTo(host.TrailingAnchor),
                        _glass.TopAnchor.ConstraintEqualTo(host.TopAnchor),
                        _glass.BottomAnchor.ConstraintEqualTo(host.BottomAnchor),
                    });
                }

                _glass.Material = NSVisualEffectMaterial.UnderWindowBackground;
            }

            Palette.With(host, () => _baseTint.Layer!.BackgroundColor = Palette.BgBase(host).CGColor);
        }

        _topBar.RefreshTheme();
        _resourcePane.RefreshTheme();
        _listPane.RefreshTheme();
        _detail.RefreshGlassAppearance();
    }

    /// <summary>初始窗口尺寸与居中。档位取自「设置 → 常规 → 外观与行为 → 初始窗口大小」
    /// （<see cref="WindowSizePreset"/>）：高分屏 / 普通屏 / 笔记本适合的尺寸差得远，写死一个
    /// 值总有一头不合适，所以做成可选项。无论选哪档都会再夹进当前屏幕可用区域，选「大」也不会
    /// 在小屏上超出。
    ///
    /// 必须在 <c>Window.ContentViewController</c> 设好之后调用：设内容 VC 会让窗口按它的
    /// fittingSize 重算尺寸并压到 contentMinSize，放在前面设的值会被直接盖掉（表现为
    /// 每次打开都是 980×560 的最小尺寸）。</summary>
    private void ApplyInitialSizeAndCenter()
    {
        var preset = _services.GetRequiredService<AppSettings>().WindowSize;
        var visible = (Window.Screen ?? NSScreen.MainScreen)?.VisibleFrame
                      ?? new CGRect(0, 0, 1440, 900);

        nfloat width = preset switch
        {
            WindowSizePreset.Large => 1600,
            WindowSizePreset.Medium => 1280,
            WindowSizePreset.Compact => 1080,
            _ => visible.Width * (nfloat)0.72,  // 跟随屏幕
        };
        nfloat height = preset switch
        {
            WindowSizePreset.Large => 1040,
            WindowSizePreset.Medium => 800,
            WindowSizePreset.Compact => 700,
            _ => visible.Height * (nfloat)0.78, // 跟随屏幕
        };

        if (width < 980) { width = 980; }
        if (height < 560) { height = 560; }
        var maxWidth = visible.Width - 40;
        if (width > maxWidth) { width = maxWidth; }
        var maxHeight = visible.Height - 40;
        if (height > maxHeight) { height = maxHeight; }

        Window.SetContentSize(new CGSize(width, height));
        Window.Center();
    }

    private bool _homeVmWired;
    private bool _vmwareVmWired;

    private HomePageViewModel GetHomeVm()
    {
        var vm = _services.GetRequiredService<HomePageViewModel>();
        if (!_homeVmWired)
        {
            _homeVmWired = true;
            vm.NavigationRequested += (_, page) => NavigateTo(page);
            vm.ConnectionActionRequested += (_, args) => HandleHomeAction(args.Item, args.Action);
        }
        return vm;
    }

    private VmwarePageViewModel GetVmwareVm()
    {
        var vm = _services.GetRequiredService<VmwarePageViewModel>();
        if (!_vmwareVmWired)
        {
            _vmwareVmWired = true;
            vm.OpenConsoleRequested += (_, p) => _ = OpenAsync(p, p.Name);
        }
        return vm;
    }

    private Task StartAsync()
    {
        // 启动落在「设置 → 常规 → 外观与行为 → 默认页面」选的那一页 —— 映射与共享层
        // MainViewModel 保持一致。先设好智能视图再进 OnNavSelected，避免启动期重复查库两次。
        var landing = _services.GetRequiredService<AppSettings>().DefaultLandingPage;
        var item = landing switch
        {
            LandingPage.Credentials => NavSidebar.Item.Credentials,
            LandingPage.Home => NavSidebar.Item.Home,
            _ => NavSidebar.Item.Connections,
        };
        if (item == NavSidebar.Item.Connections)
        {
            _ = _listPane.SetView(landing switch
            {
                LandingPage.Favorites => ConnectionListView.Favorites,
                LandingPage.Recent => ConnectionListView.Recent,
                _ => ConnectionListView.All,
            }, refresh: false);
        }

        _resourcePane.SetActivePage(item);
        OnNavSelected(this, item);
        if (item != NavSidebar.Item.Connections)
        {
            // 非连接工作台落地时也同步加载左侧资源树与计数，避免侧栏显示 0 或空分组。
            _ = _listPane.RefreshAsync();
        }

        return Task.CompletedTask;
    }

    private static NSWindow NewWindow() => new(
        new CGRect(0, 0, 1280, 780),
        NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Resizable
            | NSWindowStyle.Miniaturizable | NSWindowStyle.FullSizeContentView,
        NSBackingStore.Buffered,
        deferCreation: false);

    private void BuildSplit()
    {
        // 第一列：统一资源导航侧栏（216pt，智能视图 + 基础设施 + 分组 + 底部工具，对齐 v3.0 原型）。
        _resourceItem = NSSplitViewItem.FromViewController(_resourcePane);
        _resourceItem.MinimumThickness = 200;
        _resourceItem.MaximumThickness = 280;
        _resourceItem.CanCollapse = true;
        SetFixedSplitCollapseBehavior(_resourceItem);
        _resourceItem.HoldingPriority = 260;
        _split.AddSplitViewItem(_resourceItem);

        // 第二列：弹性连接工作台列表。
        _listItem = NSSplitViewItem.FromViewController(_listPane);
        _listItem.MinimumThickness = 460;
        _listItem.MaximumThickness = 100_000;
        _listItem.CanCollapse = true;
        SetFixedSplitCollapseBehavior(_listItem);
        _listItem.HoldingPriority = 250;
        _split.AddSplitViewItem(_listItem);

        // 第三列：右侧检查器 / 非连接页面全宽画布 / 会话画面舞台。
        var detailRoot = _detailRoot = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        detailRoot.AddSubview(_stage);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _stage.TopAnchor.ConstraintEqualTo(detailRoot.TopAnchor),
            _stage.LeadingAnchor.ConstraintEqualTo(detailRoot.LeadingAnchor),
            _stage.TrailingAnchor.ConstraintEqualTo(detailRoot.TrailingAnchor),
            _stage.BottomAnchor.ConstraintEqualTo(detailRoot.BottomAnchor),
        });

        _pillHotZone = new HotZone(
            onEnter: () => { if (_mode != ViewMode.Normal && _topBar.SessionCount > 0) _pill.Reveal(); },
            onExit: () => _pill.MaybeHide());
        detailRoot.AddSubview(_pillHotZone);
        detailRoot.AddSubview(_pill);
        _pill.CenterOffset = _pill.CenterXAnchor.ConstraintEqualTo(_stage.CenterXAnchor);
        _pill.CenterOffset.Active = true;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _pillHotZone.LeadingAnchor.ConstraintEqualTo(_stage.LeadingAnchor),
            _pillHotZone.TrailingAnchor.ConstraintEqualTo(_stage.TrailingAnchor),
            _pillHotZone.TopAnchor.ConstraintEqualTo(_stage.TopAnchor),
            _pillHotZone.HeightAnchor.ConstraintEqualTo(6),

            _pill.TopAnchor.ConstraintEqualTo(_stage.TopAnchor),
        });

        detailRoot.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        _stage.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        detailRoot.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
        _stage.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
        _detail.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);

        ShowStage(_detail);

        var detailVc = new NSViewController { View = detailRoot };
        _detailItem = NSSplitViewItem.FromViewController(detailVc);
        _detailItem.MinimumThickness = 300;
        _detailItem.MaximumThickness = 100_000;
        _detailItem.CanCollapse = true;
        SetFixedSplitCollapseBehavior(_detailItem);
        _detailItem.HoldingPriority = 260;
        _split.AddSplitViewItem(_detailItem);

        // 优先级 450（严格低于 NSWindowSizeStayPut=500），保证详情栏默认宽度绝不会推大或拉小主窗口。
        _detailWidth = detailRoot.WidthAnchor.ConstraintEqualTo(DetailDefaultWidth);
        _detailWidth.Priority = 450;
        _detailWidth.Active = true;

        // 顶层外壳：UnifiedTopBar (42pt) + 三栏 SplitView + 底部状态栏 (24pt)
        var shell = new NSViewController { View = new NSView { TranslatesAutoresizingMaskIntoConstraints = false } };
        shell.AddChildViewController(_split);
        var splitView = _split.View;
        splitView.TranslatesAutoresizingMaskIntoConstraints = false;
        _statusBar = BuildStatusBar();
        shell.View.AddSubview(_topBar);
        shell.View.AddSubview(splitView);
        shell.View.AddSubview(_statusBar);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _topBar.TopAnchor.ConstraintEqualTo(shell.View.TopAnchor),
            _topBar.LeadingAnchor.ConstraintEqualTo(shell.View.LeadingAnchor),
            _topBar.TrailingAnchor.ConstraintEqualTo(shell.View.TrailingAnchor),

            splitView.TopAnchor.ConstraintEqualTo(_topBar.BottomAnchor),
            splitView.LeadingAnchor.ConstraintEqualTo(shell.View.LeadingAnchor),
            splitView.TrailingAnchor.ConstraintEqualTo(shell.View.TrailingAnchor),
            splitView.BottomAnchor.ConstraintEqualTo(_statusBar.TopAnchor),

            _statusBar.LeadingAnchor.ConstraintEqualTo(shell.View.LeadingAnchor),
            _statusBar.TrailingAnchor.ConstraintEqualTo(shell.View.TrailingAnchor),
            _statusBar.BottomAnchor.ConstraintEqualTo(shell.View.BottomAnchor),
        });
        _topBarHeight = _topBar.HeightAnchor.ConstraintEqualTo(UnifiedTopBar.BarHeightPoints);
        _topBarHeight.Active = true;
        _statusBarHeight = _statusBar.HeightAnchor.ConstraintEqualTo(StatusBarHeight);
        _statusBarHeight.Active = true;

        Window.ContentViewController = shell;
    }

    /// <summary>
    /// 设置原生 AppKit <c>collapseBehavior = NSSplitViewItemCollapseBehaviorPreferResizingSiblingsWithFixedSplitView (2)</c>：
    /// 折叠或展开任意分栏（如切到「设置 / 首页 / 凭据」或进入/退出会话）时只调整相邻分栏宽度，绝不缩小或拉大主窗口。
    /// </summary>
    private static void SetFixedSplitCollapseBehavior(NSSplitViewItem item)
        => item.SetValueForKey(NSNumber.FromNInt(2), new NSString("collapseBehavior"));

    private const int StatusBarHeight = 24;
    private NSView _statusBar = null!;
    private NSLayoutConstraint _statusBarHeight = null!;
    private NSTextField _statusLeft = null!;
    private NSTextField _statusRight = null!;

    /// <summary>窗口底部状态条：左边会话状态，右边在线统计 + 凭据保护方式
    /// （对齐 Windows 版底部「无活动会话 … 在线 10 / 13 · 本地优先」那条）。</summary>
    private NSView BuildStatusBar()
    {
        var bar = new StatusBarView();
        var topLine = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        bar.TopLine = topLine;

        _statusLeft = StatusLabel(NSTextAlignment.Left);
        _statusRight = StatusLabel(NSTextAlignment.Right);
        bar.AddSubview(topLine);
        bar.AddSubview(_statusLeft);
        bar.AddSubview(_statusRight);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            topLine.TopAnchor.ConstraintEqualTo(bar.TopAnchor),
            topLine.LeadingAnchor.ConstraintEqualTo(bar.LeadingAnchor),
            topLine.TrailingAnchor.ConstraintEqualTo(bar.TrailingAnchor),
            topLine.HeightAnchor.ConstraintEqualTo(1),

            _statusLeft.LeadingAnchor.ConstraintEqualTo(bar.LeadingAnchor, 12),
            _statusLeft.CenterYAnchor.ConstraintEqualTo(bar.CenterYAnchor),
            _statusRight.TrailingAnchor.ConstraintEqualTo(bar.TrailingAnchor, -12),
            _statusRight.CenterYAnchor.ConstraintEqualTo(bar.CenterYAnchor),
            _statusRight.LeadingAnchor.ConstraintGreaterThanOrEqualTo(_statusLeft.TrailingAnchor, 12),
        });

        _connectionsVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(_connectionsVm.TotalConnectionsDisplay)
                or nameof(_connectionsVm.PresenceProbeEnabled))
            {
                NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncStatusBar);
            }
        };

        bar.RefreshTheme();
        SyncStatusBar();
        return bar;
    }

    private sealed class StatusBarView : NSView
    {
        public NSView? TopLine { get; set; }
        public StatusBarView()
        {
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
        }
        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            RefreshTheme();
        }
        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = Palette.SidebarBg(this).CGColor;
            if (TopLine is not null) TopLine.Layer!.BackgroundColor = Palette.StrokeSubtle(this).CGColor;
        });
    }

    private static NSTextField StatusLabel(NSTextAlignment align) => new()
    {
        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(11),
        TextColor = NSColor.SecondaryLabel,
        Alignment = align,
        LineBreakMode = NSLineBreakMode.TruncatingTail,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    /// <summary>刷新底部状态条文案。会话数变化、列表重载后都会走到这里。</summary>
    private void SyncStatusBar()
    {
        if (_statusLeft is null || _statusRight is null)
        {
            return;
        }

        var active = _sessions.ActiveSessions.Count;
        _statusLeft.StringValue = active == 0 ? "无活动会话" : $"已连接 {active} 个会话";
        _statusRight.StringValue = $"{_connectionsVm.TotalConnectionsDisplay}   ·   本地优先 · 本地 AES-256 加密保险库";
    }

    /// <summary>
    /// 会话视图模式切换。三档：
    ///   Normal      常规三栏（会话在详情列，带 Tab 条）
    ///   WindowFull  窗口内全屏 —— 折叠导航列 + 列表列 + 隐藏工具栏，会话铺满窗口
    ///   ScreenFull  完全全屏 —— 在上者基础上进 macOS 原生全屏
    /// </summary>
    private void SetViewMode(ViewMode mode)
    {
        if (_mode == mode)
        {
            return;
        }

        var wasNormal = _mode == ViewMode.Normal;
        var goingNormal = mode == ViewMode.Normal;

        if (wasNormal && !goingNormal)
        {
            _resourceWasCollapsed = _resourceItem?.Collapsed ?? false;
            _listWasCollapsed = _listItem?.Collapsed ?? false;
        }

        _mode = mode;

        var chromeHidden = mode != ViewMode.Normal && _stageIsSession;
        if (_resourceItem is not null)
        {
            _resourceItem.Collapsed = chromeHidden || _stageIsSession || (goingNormal && _resourceWasCollapsed);
        }

        if (_listItem is not null)
        {
            _listItem.Collapsed = chromeHidden || _stageIsSession || !_listApplicable || (goingNormal && _listWasCollapsed);
        }

        if (_topBar is not null)
        {
            _topBar.Hidden = chromeHidden;
            _topBarHeight.Constant = chromeHidden ? 0 : UnifiedTopBar.BarHeightPoints;
        }

        SyncDetailWidthConstraint();

        if (_statusBar is not null)
        {
            _statusBar.Hidden = chromeHidden;
            _statusBarHeight.Constant = chromeHidden ? 0 : StatusBarHeight;
        }

        SyncTabBarVisibility();
        SyncPill();
        SyncSessionMatte();

        var wantNative = mode == ViewMode.ScreenFull;
        if (wantNative != IsNativeFullScreen)
        {
            Window.ToggleFullScreen(null);
        }
    }

    /// <summary>
    /// 会话画面四周的衬底：常规三栏用页面底衬（画面像嵌在页面里的一张图），
    /// 两档全屏用纯黑。VNC 的桌面分辨率由服务端定死、比例对不上必然留边，
    /// 纯黑衬底压在窗口模式下看着像渲染坏了。
    /// </summary>
    private void SyncSessionMatte()
    {
        var cinematic = _mode != ViewMode.Normal;
        foreach (var v in _sessionViews.Values)
        {
            (v as VncScreenView)?.SetCinematicMatte(cinematic);
            (v as RdpScreenView)?.SetCinematicMatte(cinematic);
        }
    }

    internal bool IsNativeFullScreen
        => (Window.StyleMask & NSWindowStyle.FullScreenWindow) == NSWindowStyle.FullScreenWindow;

    /// <summary>侧栏（导航列）当前是否折叠 —— 供「显示」菜单动态切换「显示 / 隐藏边栏」标题。</summary>
    internal bool IsSidebarCollapsed => NavItem?.Collapsed ?? true;

    /// <summary>当前页面是否有可折叠的列表列（首页 / 凭据页没有）—— 供「显示」菜单控制启用。</summary>
    internal bool IsListApplicable => _listApplicable;

    /// <summary>列表列当前是否可见 —— 供「显示」菜单动态切换「显示 / 隐藏连接列表」标题。</summary>
    internal bool IsListVisible => _listApplicable && !(_listItem?.Collapsed ?? true);

    private NSSplitViewItem? NavItem => _split.SplitViewItems.Length > 0 ? _split.SplitViewItems[0] : null;

    /// <summary>「全屏」入口：常规 → 窗口内全屏 → 完全全屏，逐档进；药丸上的退出键逐档退。</summary>
    public void EnterWindowFullScreen() => SetViewMode(ViewMode.WindowFull);

    public void ToggleScreenFullScreen()
        => SetViewMode(_mode == ViewMode.ScreenFull ? ViewMode.WindowFull : ViewMode.ScreenFull);

    /// <summary>逐档退出：完全全屏 → 窗口内全屏 → 常规三栏。</summary>
    public void ExitOneLevel()
        => SetViewMode(_mode == ViewMode.ScreenFull ? ViewMode.WindowFull : ViewMode.Normal);

    /// <summary>系统侧（绿灯 / Esc / 调度中心）进出原生全屏时，把内部档位对齐。</summary>
    private readonly List<NSObject> _windowObservers = new();

    /// <summary>全屏下监听画面点击：点在药丸之外就立刻收起工具条（见 <see cref="SessionPillBar.DismissForContentClick"/>）。</summary>
    private NSObject? _pillDismissMonitor;

    private void WirePillDismissOnContentClick()
    {
        _pillDismissMonitor = NSEvent.AddLocalMonitorForEventsMatchingMask(
            NSEventMask.LeftMouseDown | NSEventMask.RightMouseDown,
            evt =>
            {
                if (_mode != ViewMode.Normal && !_pill.Hidden
                    && evt.Window is not null && evt.Window == Window)
                {
                    var p = _detailRoot.ConvertPointFromView(evt.LocationInWindow, null);
                    if (_pill.HitTest(p) is null)
                    {
                        _pill.DismissForContentClick();
                    }
                }

                return evt;
            });
    }

    private void WireFullScreenNotifications()
    {
        var nc = NSNotificationCenter.DefaultCenter;
        _windowObservers.Add(nc.AddObserver(NSWindow.DidEnterFullScreenNotification, _ =>
        {
            if (_mode != ViewMode.ScreenFull)
            {
                SetViewMode(ViewMode.ScreenFull);
            }
        }, Window));
        _windowObservers.Add(nc.AddObserver(NSWindow.DidExitFullScreenNotification, _ =>
        {
            if (_mode == ViewMode.ScreenFull)
            {
                SetViewMode(ViewMode.WindowFull);
            }
        }, Window));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var o in _windowObservers)
            {
                NSNotificationCenter.DefaultCenter.RemoveObserver(o);
            }

            _windowObservers.Clear();

            if (_pillDismissMonitor is not null)
            {
                NSEvent.RemoveMonitor(_pillDismissMonitor);
                _pillDismissMonitor = null;
            }
        }

        base.Dispose(disposing);
    }

    private void SyncTabStates()
    {
        foreach (var (id, _, _) in _topBar.Sessions)
        {
            var session = _sessions.ActiveSessions.FirstOrDefault(s => s.SessionId == id);
            _topBar.SetTabConnected(id, session?.State == ConnectionState.Connected);
        }
    }

    private void SyncPill()
    {
        if (_mode == ViewMode.Normal || _topBar.SessionCount == 0)
        {
            _pill.ForceHide();
            return;
        }

        var active = _topBar.Sessions.FirstOrDefault(x => x.Id == _topBar.ActiveSessionId);
        if (active.Id != Guid.Empty)
        {
            var s = _sessions.ActiveSessions.FirstOrDefault(x => x.SessionId == active.Id);
            var host = s?.Profile is { } p
                ? (p.Port > 0 ? $"{p.Host}:{p.Port}" : p.Host)
                : string.Empty;
            var connected = s?.State == RemoteFlow.Core.Models.ConnectionState.Connected;
            _pill.SetSession(active.Title, active.Protocol, host, connected);
        }

        _pill.SetScreenFull(_mode == ViewMode.ScreenFull);
        _pill.Reveal();
    }

    /// <summary>顶沿唤出热区：只感知鼠标进出，不拦截点击（HitTest 返回 null）。</summary>
    private sealed class HotZone : NSView
    {
        private readonly Action _onEnter;
        private readonly Action _onExit;
        private NSTrackingArea? _tracking;

        public HotZone(Action onEnter, Action onExit)
        {
            _onEnter = onEnter;
            _onExit = onExit;
            TranslatesAutoresizingMaskIntoConstraints = false;
        }

        public override NSView? HitTest(CGPoint aPoint) => null;

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null)
            {
                RemoveTrackingArea(_tracking);
            }

            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow,
                this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) => _onEnter();

        public override void MouseExited(NSEvent theEvent) => _onExit();
    }

    private void SyncTabBarVisibility()
    {
        // UnifiedTopBar 始终位于窗口顶部（全屏时由 SetViewMode 压成 0pt）；
        // 同步「返回会话」按钮与状态栏计数即可。
        var last = _topBar.Sessions.LastOrDefault();
        _listPane.UpdateReturnSession(last.Id != Guid.Empty ? last.Title : null);
    }

    /// <summary>
    /// 把页面内容放进舞台，用 Auto Layout 四边贴死 —— 会话画面必须**精确**填满舞台，
    /// 否则 RDP/VNC 画面四周会露出底色（表现为黑边）。
    /// （曾一度改用 autoresizing 来躲"窗口宽度锁定"，但那个问题的真因是
    /// NSButton.CreateButton 默认 TAMIC=true 与显式约束打架，已在别处修掉。）
    /// </summary>
    private void ShowStage(NSView view)
    {
        foreach (var v in _stage.Subviews.ToArray())
        {
            v.RemoveFromSuperview();
        }

        // 舞台上只有「会话画面」和「详情视图」两类，据此决定是否显示 Tab 条。
        _stageIsSession = !ReferenceEquals(view, _detail);
        if (!_stageIsSession)
        {
            _topBar.SetActiveSessionTools(null, isSession: false, onFullScreen: null);
        }

        view.TranslatesAutoresizingMaskIntoConstraints = false;
        _stage.AddSubview(view);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            view.TopAnchor.ConstraintEqualTo(_stage.TopAnchor),
            view.LeadingAnchor.ConstraintEqualTo(_stage.LeadingAnchor),
            view.TrailingAnchor.ConstraintEqualTo(_stage.TrailingAnchor),
            view.BottomAnchor.ConstraintEqualTo(_stage.BottomAnchor),
        });

        SyncPanesForStage();
    }

    private void SyncPanesForStage()
    {
        if (_mode != ViewMode.Normal)
        {
            return;
        }

        // 冻结当前窗口尺寸 + 0 时长原子切换分栏折叠态：
        // 必须在折叠 _listItem 之前先关闭 _detailWidth，避免分栏切换时把主窗口缩小或弹大。
        var savedFrame = Window.Frame;
        var collapseList = _stageIsSession || !_listApplicable;
        NSAnimationContext.BeginGrouping();
        NSAnimationContext.CurrentContext.Duration = 0;
        try
        {
            if (_detailWidth is not null && collapseList)
            {
                _detailWidth.Active = false;
            }

            if (_resourceItem is not null)
            {
                _resourceItem.Collapsed = _stageIsSession;
            }

            if (_listItem is not null)
            {
                _listItem.Collapsed = collapseList;
            }

            if (_detailItem is not null && collapseList)
            {
                _detailItem.Collapsed = false;
            }

            SyncDetailWidthConstraint();
        }
        finally
        {
            NSAnimationContext.EndGrouping();
        }

        if (savedFrame.Width >= 980 && savedFrame.Height >= 560 && !Window.Frame.Equals(savedFrame))
        {
            Window.SetFrame(savedFrame, display: true, animate: false);
        }
    }

    /// <summary>首页卡片右键动作 → 桥接到「我的连接」既有命令（对齐 Windows MainViewModel）。</summary>
    private void HandleHomeAction(ConnectionItemViewModel item, string action)
    {
        // 尽量用「我的连接」里同一 Profile 的实例（命令内部可能按引用回选）。
        var target = _connectionsVm.Items.FirstOrDefault(x => x.Id == item.Id) ?? item;
        switch (action)
        {
            case HomeRowActions.Connect:
                _ = OpenAsync(item.Profile, item.Name);
                break;
            case HomeRowActions.Disconnect:
                _ = _connectionsVm.DisconnectItemCommand.ExecuteAsync(target);
                break;
            case HomeRowActions.Edit:
                _ = _connectionsVm.EditCommand.ExecuteAsync(target);
                break;
            case HomeRowActions.Test:
                _ = _connectionsVm.TestConnectionCommand.ExecuteAsync(target);
                break;
            case HomeRowActions.Favorite:
                _ = _connectionsVm.ToggleFavoriteCommand.ExecuteAsync(target);
                break;
            case HomeRowActions.Manage:
                NavigateTo(NavigationPage.Connections);
                break;
        }
    }

    /// <summary>连接加载后回填凭据名（VM 不直接依赖凭据服务，见 ApplyCredentialNames），同时刷新左侧栏计数。</summary>
    private async Task HydrateConnectionMetaAsync()
    {
        try
        {
            var creds = await _services.GetRequiredService<ICredentialRepository>().GetAllAsync();
            _listPane.UpdateCachedCredentials(creds);
            _connectionsVm.ApplyCredentialNames(creds.ToDictionary(x => x.Id, x => x.Name));
            var vmwareCount = _vmwareVmWired ? _services.GetService<VmwarePageViewModel>()?.Sources.Count ?? 0 : 0;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                _resourcePane.UpdateInfraCounts(vmwareCount, creds.Count));
        }
        catch
        {
            // 凭据名回填失败不阻塞列表；详情页会显示「未指定」。
        }
    }

    private void ShowInfoCard(ConnectionItemViewModel c)
    {
        if (_currentNav != NavSidebar.Item.Connections)
        {
            return;
        }

        _topBar.HighlightWorkbench();
        _connectionsVm.SelectedItem = c;
        _detail.ShowConnection(_connectionsVm);
        ShowStage(_detail);
    }

    private void ShowDetailStage()
    {
        _topBar.HighlightWorkbench();
        Window.Title = "RemoteFlow";
        ShowStage(_detail);
        SyncTabBarVisibility();
    }

    private void SyncSessionsItem() => SyncTabBarVisibility();

    /// <summary>从任意页面回到会话画面。</summary>
    public void ReturnToSessions()
    {
        if (_topBar.SessionCount == 0)
        {
            return;
        }

        var id = _topBar.ActiveSessionId != Guid.Empty ? _topBar.ActiveSessionId : _topBar.Sessions[^1].Id;
        ShowSessionStage(id);
    }

    private void ShowSessionStage(Guid id)
    {
        if (_sessionViews.TryGetValue(id, out var view))
        {
            _activeSessionId = id;
            _topBar.HighlightSession(id);
            Action? onFileTransfer = null;
            string? fileTransferTip = null;
            if (view is not FileTransferPaneView
                && _sessionProfiles.TryGetValue(id, out var sessionProfile)
                && sessionProfile.FileTransfer.ResolveChannel(sessionProfile) is { } ch)
            {
                onFileTransfer = () => _ = OpenFileTransferForProfileAsync(sessionProfile);
                fileTransferTip = ch switch
                {
                    FileTransferChannel.P2pFile => "文件传输（P2P）· 在新标签页打开",
                    FileTransferChannel.Sftp => "文件传输（SFTP）· 在新标签页打开",
                    FileTransferChannel.Smb => "文件传输（SMB）· 在新标签页打开",
                    _ => "文件传输",
                };
            }

            _topBar.SetActiveSessionTools(
                view as IFastStreamSessionController,
                isSession: true,
                onFullScreen: ToggleScreenFullScreen,
                onFileTransfer: onFileTransfer,
                fileTransferToolTip: fileTransferTip);
            ShowStage(view);
            SyncTabBarVisibility();
            SyncPill();
            if (_sessionNames.TryGetValue(id, out var n))
            {
                Window.Title = $"{n} — RemoteFlow";
            }
        }
    }

    /// <summary>左侧资源侧栏折叠 / 展开。</summary>
    public void ToggleSidebarPane()
    {
        if (_resourceItem is not null && !_stageIsSession)
        {
            _resourceItem.Collapsed = !_resourceItem.Collapsed;
        }
    }

    /// <summary>右侧详情检查器折叠 / 展开（仅连接工作台生效）。</summary>
    public void ToggleInspectorPane()
    {
        if (_detailItem is not null && !_stageIsSession && _listApplicable)
        {
            _detailItem.Collapsed = !_detailItem.Collapsed;
        }
    }

    /// <summary>⌘F：聚焦连接工作台页内搜索框（若当前在其它页面则先切回连接工作台）。</summary>
    public void FocusSearch()
    {
        if (_currentNav != NavSidebar.Item.Connections || _stageIsSession)
        {
            NavigateTo(NavigationPage.Connections);
        }

        _listPane.FocusSearch();
    }

    /// <summary>中间列表列折叠 / 展开（⌘⌥L）。</summary>
    public void ToggleListPane()
    {
        if (_listApplicable && _listItem is not null)
        {
            SetListVisible(_listItem.Collapsed);
        }
    }

    private void OnNavSelected(object? sender, NavSidebar.Item item)
    {
        // 重复点当前页通常无事可做 —— 但会话铺满舞台时，图标栏是唯一还可见的导航，
        // 点「我的连接」就是用户「回到工作台」的入口（对齐 Windows）。此时 _currentNav
        // 仍停在进入会话前的那一页，短路掉就再也回不去了（真实事故：连上后点图标没反应）。
        if (_currentNav == item && !_stageIsSession)
        {
            return;
        }

        _currentNav = item;

        // 先确定新页面是否需要中间列表列，再统一 ShowStage(_detail) -> SyncPanesForStage() 一次性切完，
        // 避免先按旧 _listApplicable 切一次、再在 switch 里切第二次导致窗口抖动。
        SetListApplicable(item == NavSidebar.Item.Connections);
        SetViewMode(ViewMode.Normal);
        _topBar.HighlightWorkbench();
        _resourcePane.SetActivePage(item);
        ShowStage(_detail);
        SyncTabBarVisibility();

        switch (item)
        {
            case NavSidebar.Item.Connections:
                _detail.ShowEmpty();
                // 只刷新当前智能视图（全部 / 收藏 / 最近），不强制重置——用户离开工作台
                // 再点回来，应该还在离开时的那个视图；要切视图走 NavigateTo → SetView。
                _ = _listPane.RefreshAsync();
                break;
            case NavSidebar.Item.Home:
                _detail.ShowHome(GetHomeVm());
                break;
            case NavSidebar.Item.Vmware:
                _detail.ShowVmware(GetVmwareVm());
                break;
            case NavSidebar.Item.Tunnels:
                _detail.ShowTunnels(_services.GetRequiredService<TunnelsPageViewModel>());
                break;
            case NavSidebar.Item.Credentials:
                _detail.ShowCredentials(_services.GetRequiredService<CredentialsPageViewModel>());
                break;
            case NavSidebar.Item.Settings:
                _detail.ShowSettings(
                    _services.GetRequiredService<SettingsPageViewModel>(),
                    _services.GetRequiredService<UpdateViewModel>());
                break;
            case NavSidebar.Item.Help:
                _detail.ShowHelp();
                break;
            case NavSidebar.Item.About:
                _detail.ShowAbout(_services.GetRequiredService<UpdateViewModel>());
                break;
        }
    }

    private void SetListApplicable(bool applicable)
    {
        _listApplicable = applicable;
        if (NSApplication.SharedApplication.Delegate is AppDelegate app && app.ToggleListMenuItem is { } mi)
        {
            mi.Enabled = applicable;
        }
    }

    /// <summary>控制连接列表列显隐：左侧资源侧栏常驻，非连接页只折叠列表列，让详情/子页吃满右侧。</summary>
    private void SetListVisible(bool visible)
    {
        var savedFrame = Window.Frame;
        NSAnimationContext.BeginGrouping();
        NSAnimationContext.CurrentContext.Duration = 0;
        try
        {
            if (_detailWidth is not null && !visible)
                _detailWidth.Active = false;
            if (_resourceItem is not null && !_stageIsSession)
                _resourceItem.Collapsed = false;
            if (_listItem is not null)
                _listItem.Collapsed = !visible;
            if (_detailItem is not null && !visible)
                _detailItem.Collapsed = false;
            SyncDetailWidthConstraint();
        }
        finally
        {
            NSAnimationContext.EndGrouping();
        }

        if (_mode == ViewMode.Normal && savedFrame.Width >= 980 && savedFrame.Height >= 560 && !Window.Frame.Equals(savedFrame))
        {
            Window.SetFrame(savedFrame, display: true, animate: false);
        }
    }

    /// <summary>
    /// 详情栏那条 <see cref="DetailDefaultWidth"/> 定宽约束只在**列表栏可见**时生效。
    /// 列表栏一折叠（首页 / 凭据 / 设置，或会话铺满图标栏以外的全部区域），详情栏就该吃满
    /// 剩余空间；此时这条优先级 500 的约束必须让位，否则会和分栏系统的填充约束打架 ——
    /// 布局最终仍以填充为准，但控制台会持续刷约束冲突警告。
    /// </summary>
    private void SyncDetailWidthConstraint()
    {
        if (_detailWidth is not null && _listItem is not null)
        {
            _detailWidth.Active = !_listItem.Collapsed;
        }
    }

    private const int DetailDefaultWidth = 316;

    /// <summary>⌘, / 菜单「设置…」：切到「设置」页。</summary>
    public void OpenSettings() => NavigateTo(NavigationPage.Settings);

    public void OpenAbout() => OnNavSelected(this, NavSidebar.Item.About);

    public void OpenHelp() => OnNavSelected(this, NavSidebar.Item.Help);

    public void ShowAndActivate()
    {
        Window.MakeKeyAndOrderFront(null);
        NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
    }

    private CommandPaletteWindow? _paletteWindow;

    public async void OpenCommandPalette()
    {
        try
        {
            var paletteVm = new CommandPaletteViewModel(() => []);
            var devices = await _services.GetRequiredService<ConnectionService>().GetAllAsync();
            paletteVm.Open(devices);

            _paletteWindow?.OrderOut(null);
            _paletteWindow = new CommandPaletteWindow(paletteVm, item =>
            {
                switch (item.Kind)
                {
                    case CommandPaletteItemKind.Device when item.Profile is not null:
                        _ = OpenAsync(item.Profile, item.Profile.Name);
                        break;
                    case CommandPaletteItemKind.QuickConnect when item.Target is not null:
                        var defaultPort = item.Protocol switch
                        {
                            ProtocolType.Ssh => 22,
                            ProtocolType.Vnc => 5900,
                            _ => 3389,
                        };
                        var qp = new ConnectionProfile
                        {
                            Name = item.Target.Host,
                            Host = item.Target.Host,
                            Port = item.Target.Port ?? defaultPort,
                            Protocol = item.Protocol,
                        };
                        _ = OpenAsync(qp, qp.Name);
                        break;
                    case CommandPaletteItemKind.Action when item.ActionKey == CommandPaletteViewModel.ActionNewConnection:
                        BeginNewConnection();
                        break;
                    case CommandPaletteItemKind.Action when item.Page is { } pg:
                        NavigateTo(pg);
                        break;
                }
            });
            _paletteWindow.OpenPalette();
        }
        catch { }
    }

    private void ShowDirectDiagnostics()
    {
        var p2p = _services.GetService<RemoteFlow.Core.P2p.IP2pService>();
        if (p2p is null) return;
        var diag = p2p.GetDiagnostics();
        var msg = $"设备名称：{diag.DeviceName}\n"
            + $"设备 ID：{diag.DeviceId}\n"
            + $"被控状态：{p2p.HostStatusSummary}\n"
            + $"NAT 类型：{diag.NatType}\n"
            + $"公网 IPv6：{(diag.HasIpv6 ? "可用" : "未检测到")}";
        _ = _services.GetRequiredService<RemoteFlow.Presentation.Services.IDialogService>()
            .ShowMessageAsync("本机点对点直连诊断", msg, RemoteFlow.Presentation.Services.DialogKind.Info);
    }

    private Task OpenFileTransferAsync(ConnectionItemViewModel conn)
        => OpenFileTransferForProfileAsync(conn.Profile);

    private Task OpenFileTransferForProfileAsync(ConnectionProfile profile)
    {
        // 已打开该主机的文件传输标签页时直接聚焦，不重复建立连接。
        foreach (var (existingId, existingView) in _sessionViews)
        {
            if (existingView is FileTransferPaneView
                && _sessionProfileIds.TryGetValue(existingId, out var existingProfileId)
                && existingProfileId == profile.Id)
            {
                ShowSessionStage(existingId);
                return Task.CompletedTask;
            }
        }

        var connector = _services.GetRequiredService<RemoteFlow.Application.FileTransfer.IFileTransferConnector>();
        var dialogs = _services.GetRequiredService<RemoteFlow.Presentation.Services.IDialogService>();
        var ui = _services.GetRequiredService<IUiDispatcher>();
        var logger = _services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileTransferPaneView>>();

        var channel = profile.FileTransfer.ResolveChannel(profile);
        var tabPrefix = channel == FileTransferChannel.P2pFile ? "文件传输" : "SFTP";
        var tabTitle = $"{tabPrefix} · {profile.Name}";

        var ftVm = new FileTransferViewModel(
            ct => connector.OpenAsync(profile, cancellationToken: ct),
            dialogs,
            ui,
            logger,
            $"文件传输 · {profile.Name}");

        var appSettings = _services.GetRequiredService<AppSettings>();
        var settingsStore = _services.GetService<RemoteFlow.Infrastructure.Settings.JsonSettingsStore>();
        var deviceKey = profile.Network.P2pTargetDeviceId is { } tid ? $"p2p:{tid:N}" : $"profile:{profile.Id:N}";
        appSettings.FileTransferLastRemoteDirectories ??= new(StringComparer.OrdinalIgnoreCase);
        appSettings.FileTransferLastLocalDirectories ??= new(StringComparer.OrdinalIgnoreCase);
        appSettings.FileTransferLastRemoteDirectories.TryGetValue(deviceKey, out var savedRemote);
        appSettings.FileTransferLastLocalDirectories.TryGetValue(deviceKey, out var savedLocal);
        if (string.IsNullOrWhiteSpace(savedLocal) || !System.IO.Directory.Exists(savedLocal))
        {
            savedLocal = System.IO.Directory.Exists(appSettings.LastFileTransferLocalDirectory)
                ? appSettings.LastFileTransferLocalDirectory
                : null;
        }

        ftVm.ConfigureRememberedLocations(
            savedRemote,
            savedLocal,
            remoteDir =>
            {
                var norm = RemoteFlow.Core.FileTransfer.RemotePath.Normalize(remoteDir);
                if (!appSettings.FileTransferLastRemoteDirectories.TryGetValue(deviceKey, out var prev)
                    || !string.Equals(prev, norm, StringComparison.Ordinal))
                {
                    appSettings.FileTransferLastRemoteDirectories[deviceKey] = norm;
                    if (settingsStore is not null) _ = settingsStore.SaveAsync(appSettings);
                }
            },
            localDir =>
            {
                if (string.IsNullOrWhiteSpace(localDir) || !System.IO.Directory.Exists(localDir)) return;
                var changed = false;
                if (!appSettings.FileTransferLastLocalDirectories.TryGetValue(deviceKey, out var prev)
                    || !string.Equals(prev, localDir, StringComparison.OrdinalIgnoreCase))
                {
                    appSettings.FileTransferLastLocalDirectories[deviceKey] = localDir;
                    changed = true;
                }
                if (!string.Equals(appSettings.LastFileTransferLocalDirectory, localDir, StringComparison.OrdinalIgnoreCase))
                {
                    appSettings.LastFileTransferLocalDirectory = localDir;
                    changed = true;
                }
                if (changed && settingsStore is not null) _ = settingsStore.SaveAsync(appSettings);
            });

        var tabId = Guid.NewGuid();
        var view = new FileTransferPaneView(ftVm);
        _sessionViews[tabId] = view;
        _sessionNames[tabId] = tabTitle;
        _sessionProfileIds[tabId] = profile.Id;
        _sessionProfiles[tabId] = profile;
        _topBar.AddSessionTab(tabId, tabTitle, profile.Protocol, UnifiedTopBar.SessionTabKind.Sftp);
        SyncTabBarVisibility();
        SyncSessionsItem();
        ShowSessionStage(tabId);
        return Task.CompletedTask;
    }

    public async void BeginNewConnection()
    {
        try
        {
            await _connectionsVm.CreateConnectionAsync();
            await _listPane.RefreshAsync();
        }
        catch (Exception ex)
        {
            _detail.ShowError("新建连接失败", ex.Message);
        }
    }

    public async void BeginNewCredential()
    {
        try
        {
            var credVm = _services.GetRequiredService<CredentialsPageViewModel>();
            await credVm.CreateCommand.ExecuteAsync(null);
            await HydrateConnectionMetaAsync();
        }
        catch (Exception ex)
        {
            _detail.ShowError("新建凭据失败", ex.Message);
        }
    }

    private Task OpenDirectAsync(ConnectionProfile profile)
    {
        var clone = new ConnectionProfile
        {
            Id = profile.Id,
            Name = profile.Name,
            Host = profile.Host,
            Port = profile.Port,
            Protocol = profile.Protocol,
            CredentialId = profile.CredentialId,
            GroupId = profile.GroupId,
            Rdp = profile.Rdp,
            Ssh = profile.Ssh,
            Vnc = profile.Vnc,
            Vmware = profile.Vmware,
            Network = new NetworkOptions
            {
                JumpConnectionId = null,
                MacAddress = profile.Network.MacAddress,
                P2pTargetDeviceId = profile.Network.P2pTargetDeviceId,
                P2pTargetDeviceName = profile.Network.P2pTargetDeviceName,
            },
        };
        return OpenAsync(clone, $"{profile.Name} (直连)", forceNew: true);
    }

    private async Task ReconnectSessionTabAsync(Guid id)
    {
        var active = _sessions.ActiveSessions.FirstOrDefault(s => s.SessionId == id);
        if (active is null) return;
        var profile = active.Profile;
        var name = _sessionNames.TryGetValue(id, out var n) ? n : profile.Name;
        var kind = active.Kind;
        await CloseSessionAsync(id);
        await OpenAsync(profile, name, kind == RemoteFlow.Core.Sessions.SessionKind.Default ? null : kind, forceNew: true);
    }

    private async Task CloseOtherSessionsAsync(Guid keepId)
    {
        var others = _topBar.Sessions.Select(s => s.Id).Where(id => id != keepId).ToList();
        foreach (var id in others)
        {
            await CloseSessionAsync(id);
        }
    }

    private async Task CloseAllSessionsAsync()
    {
        var all = _topBar.Sessions.Select(s => s.Id).ToList();
        foreach (var id in all)
        {
            await CloseSessionAsync(id);
        }
    }

    /// <summary>菜单「断开会话」⌘⇧W：关闭当前 Tab 的会话。</summary>
    public async void DisconnectCurrentSession()
    {
        // async void：异常逃逸出去就是进程级崩溃，这里必须兜住。
        try
        {
            if (_activeSessionId != Guid.Empty)
            {
                await CloseSessionAsync(_activeSessionId);
            }
        }
        catch (Exception ex)
        {
            _detail.ShowError("断开会话失败", ex.Message);
        }
    }

    private void NavigateTo(NavigationPage page)
    {
        var item = page switch
        {
            NavigationPage.Home => NavSidebar.Item.Home,
            NavigationPage.Vmware => NavSidebar.Item.Vmware,
            NavigationPage.Tunnels => NavSidebar.Item.Tunnels,
            NavigationPage.Credentials => NavSidebar.Item.Credentials,
            NavigationPage.Settings => NavSidebar.Item.Settings,
            NavigationPage.Help => NavSidebar.Item.Help,
            NavigationPage.About => NavSidebar.Item.About,
            _ => NavSidebar.Item.Connections, // Connections / Favorites / Recent 都落在工作台
        };

        var alreadyOnConnections = _currentNav == NavSidebar.Item.Connections && !_stageIsSession;
        if (item == NavSidebar.Item.Connections)
        {
            var view = page switch
            {
                NavigationPage.Favorites => ConnectionListView.Favorites,
                NavigationPage.Recent => ConnectionListView.Recent,
                _ => ConnectionListView.All,
            };
            // 若原本不在工作台（或处于会话舞台），先切换智能视图但不刷新，交由 OnNavSelected 刷新一次；
            // 若已在工作台，OnNavSelected 会短路，由 SetView 直接刷新一次。
            _ = _listPane.SetView(view, refresh: alreadyOnConnections);
        }

        OnNavSelected(this, item);
    }

    private async Task OpenAsync(
        ConnectionProfile profile,
        string name,
        RemoteFlow.Core.Sessions.SessionKind? kindOverride = null,
        bool forceNew = false)
    {
        // 与 Windows MainViewModel.OpenSessionCoreAsync 对齐：
        // Windows 点对点直连设备默认走独立高速画面（WinStream），不依赖标准 RDP 也不连 127.0.0.1:3389。
        var effectiveKind = kindOverride ?? RemoteFlow.Core.Sessions.SessionKind.Default;
        if (effectiveKind == RemoteFlow.Core.Sessions.SessionKind.Default
            && profile.Protocol == ProtocolType.Rdp
            && profile.Network.P2pTargetDeviceId is not null
            && !profile.Vmware.Enabled
            && _sessions.SupportsSessionKind(profile, RemoteFlow.Core.Sessions.SessionKind.WinStream))
        {
            effectiveKind = RemoteFlow.Core.Sessions.SessionKind.WinStream;
        }

        // RDP：内嵌 FreeRDP 可用或走 WinStream 时走会话 / Tab；否则回落外部客户端。
        if (profile.Protocol == ProtocolType.Rdp
            && effectiveKind == RemoteFlow.Core.Sessions.SessionKind.Default
            && profile.Network.P2pTargetDeviceId is null
            && !_sessions.IsProtocolAvailable(ProtocolType.Rdp, out _))
        {
            try
            {
                RemoteFlow.Core.Models.ResolvedCredential? cred = null;
                if (profile.CredentialId is { } cid)
                {
                    cred = await _services.GetRequiredService<CredentialService>().ResolveAsync(cid);
                }

                using (cred)
                {
                    var note = RdpLauncher.Launch(profile, cred);
                    _detail.ShowSessionInfo(name, "RDP 会话已启动（外部客户端）", note);
                }
            }
            catch (Exception ex)
            {
                _detail.ShowError(ex.Message);
            }

            return;
        }

        // 已有同一连接的同种类活动会话且非 forceNew → 切到它的 Tab，不重复建。
        var isSingleFastStream = effectiveKind is RemoteFlow.Core.Sessions.SessionKind.WinStream
            or RemoteFlow.Core.Sessions.SessionKind.WinStreamTunnel
            or RemoteFlow.Core.Sessions.SessionKind.MacStreamTunnel;
        if (!forceNew || isSingleFastStream)
        {
            var existing = _sessions.ActiveSessions.FirstOrDefault(s =>
                s.Profile.Id == profile.Id && s.Kind == effectiveKind);
            if (existing is not null && _sessionViews.ContainsKey(existing.SessionId))
            {
                ShowSessionStage(existing.SessionId);
                return;
            }
        }

        // 不先切白底占位屏再切暗底会话（会造成整窗闪白一次）：本地加密保险库走内存缓存，
        // CreateSessionAsync 在毫秒级完成，直接创建真实会话视图并一步切入会话舞台。
        RemoteFlow.Core.Sessions.IRemoteSession? session = null;
        try
        {
            await ApplyRememberedFastStreamAdaptResolutionAsync(profile);
            session = effectiveKind != RemoteFlow.Core.Sessions.SessionKind.Default
                ? await _sessions.CreateSessionAsync(profile, kind: effectiveKind)
                : await _sessions.CreateSessionAsync(profile);

            var loggerFactory = _services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
            // 会话视图必须在 ConnectAsync 前进入可视树：RDP / VNC 需要先拿到实际舞台尺寸，
            // SSH / WinStream / MacStream 的 WKWebView 也可以在网络握手期间同步完成前端加载。
            NSView view = session switch
            {
                RemoteFlow.Protocol.Ssh.SshSession ssh => _detail.MakeSshTerminal(ssh),
                RemoteFlow.Protocol.Vnc.WinStreamSession ws => new WinStreamSessionView(
                    ws, loggerFactory.CreateLogger<WinStreamSessionView>()),
                RemoteFlow.Protocol.Vnc.MacStreamSession ms => new MacStreamSessionView(
                    ms, loggerFactory.CreateLogger<MacStreamSessionView>()),
                RemoteFlow.Protocol.Vnc.VncSession vnc => _detail.MakeVncScreen(vnc),
                RemoteFlow.Protocol.Rdp.Mac.RdpSession rdp => _detail.MakeRdpScreen(rdp),
                _ => _detail.MakeSessionPlaceholder(name),
            };
            switch (view)
            {
                case SshTerminalView st:
                    st.ReconnectRequested += (_, _) => _ = OpenAsync(profile, name, kindOverride, forceNew: true);
                    break;
                case WinStreamSessionView wsv:
                    wsv.ReconnectRequested += (_, _) => _ = ReconnectSessionTabAsync(session.SessionId);
                    wsv.FallbackStandardRdpRequested += (_, _) =>
                        _ = OpenAsync(profile, name, RemoteFlow.Core.Sessions.SessionKind.StandardRdp, forceNew: true);
                    wsv.FullScreenRequested += (_, _) => ToggleScreenFullScreen();
                    wsv.HudTextUpdated += hud => { if (_activeSessionId == session.SessionId) _pill.SetHudText(hud); };
                    wsv.SessionChromeUpdated += () => { if (_activeSessionId == session.SessionId) _topBar.RefreshSessionTools(); };
                    wsv.AdaptResolutionToggled += enabled => _ = SaveFastStreamAdaptResolutionAsync(profile, enabled);
                    wsv.ResolutionPresetChanged += preset => _ = SaveFastStreamResolutionPresetAsync(profile, preset);
                    wsv.DisplayScalePercentChanged += pct => _ = SaveFastStreamDisplayScaleAsync(profile, pct);
                    break;
                case MacStreamSessionView msv:
                    msv.ReconnectRequested += (_, _) => _ = ReconnectSessionTabAsync(session.SessionId);
                    msv.FallbackStandardVncRequested += (_, _) =>
                        _ = OpenAsync(profile, name, RemoteFlow.Core.Sessions.SessionKind.StandardVnc, forceNew: true);
                    msv.FullScreenRequested += (_, _) => ToggleScreenFullScreen();
                    msv.HudTextUpdated += hud => { if (_activeSessionId == session.SessionId) _pill.SetHudText(hud); };
                    msv.SessionChromeUpdated += () => { if (_activeSessionId == session.SessionId) _topBar.RefreshSessionTools(); };
                    msv.AdaptResolutionToggled += enabled => _ = SaveFastStreamAdaptResolutionAsync(profile, enabled);
                    msv.ResolutionPresetChanged += preset => _ = SaveFastStreamResolutionPresetAsync(profile, preset);
                    msv.DisplayScalePercentChanged += pct => _ = SaveFastStreamDisplayScaleAsync(profile, pct);
                    break;
                case VncScreenView vv:
                    vv.ReconnectRequested += (_, _) => _ = ReconnectSessionTabAsync(session.SessionId);
                    break;
                case RdpScreenView rv:
                    rv.ReconnectRequested += (_, _) => _ = ReconnectSessionTabAsync(session.SessionId);
                    break;
            }

            (view as VncScreenView)?.SetCinematicMatte(_mode != ViewMode.Normal);
            (view as RdpScreenView)?.SetCinematicMatte(_mode != ViewMode.Normal);
            _sessionViews[session.SessionId] = view;
            _sessionNames[session.SessionId] = name;
            _sessionProfileIds[session.SessionId] = profile.Id;
            _sessionProfiles[session.SessionId] = profile;

            var tabKind = session switch
            {
                RemoteFlow.Protocol.Vnc.WinStreamSession => UnifiedTopBar.SessionTabKind.WinStream,
                RemoteFlow.Protocol.Vnc.MacStreamSession => UnifiedTopBar.SessionTabKind.MacStream,
                RemoteFlow.Protocol.Rdp.Mac.RdpSession => UnifiedTopBar.SessionTabKind.Rdp,
                RemoteFlow.Protocol.Vnc.VncSession => UnifiedTopBar.SessionTabKind.Vnc,
                RemoteFlow.Protocol.Ssh.SshSession => UnifiedTopBar.SessionTabKind.Ssh,
                _ when session.Kind == RemoteFlow.Core.Sessions.SessionKind.PowerShell => UnifiedTopBar.SessionTabKind.PowerShell,
                _ => profile.Protocol switch
                {
                    ProtocolType.Rdp => UnifiedTopBar.SessionTabKind.Rdp,
                    ProtocolType.Vnc => UnifiedTopBar.SessionTabKind.Vnc,
                    _ => UnifiedTopBar.SessionTabKind.Ssh,
                },
            };
            // 连接尚在握手时就建立标签并把真实会话视图放上舞台；标签位于统一标题栏工具栏，
            // 不会再出现「详情页里显示正在登录，连上后才突然切过去」的跳变。
            _topBar.AddSessionTab(session.SessionId, name, profile.Protocol, tabKind);
            SyncTabBarVisibility();
            SyncSessionsItem();
            ShowSessionStage(session.SessionId);
            Window.Title = $"{name} — RemoteFlow";

            // ConnectAsync 的部分协议实现会在首次 await 前执行同步握手准备；先让标题栏标签和
            // 真正的会话视图完成一帧绘制，连接中阶段就不会继续残留上一张详情页快照。
            await Task.Yield();
            Window.ContentView?.LayoutSubtreeIfNeeded();
            _stage.LayoutSubtreeIfNeeded();

            // RDP「适应窗口」：按已经收起资源栏 / 列表栏后的真实会话舞台请求桌面尺寸。
            // 标签现在与其它控件共用标题栏工具栏行，不再额外吃掉内容区 38pt。
            if (session is RemoteFlow.Protocol.Rdp.Mac.RdpSession rdpSession
                && profile.Rdp is { DisplayMode: not RemoteFlow.Core.Models.RdpDisplayMode.FixedResolution })
            {
                var stage = _stage.Bounds.Size;
                var scale = Window.BackingScaleFactor;
                double w, h;
                if (stage.Width >= 320 && stage.Height >= 240)
                {
                    w = (double)stage.Width * scale;
                    h = (double)stage.Height * scale;
                }
                else
                {
                    var screen = (Window.Screen ?? NSScreen.MainScreen)?.Frame.Size ?? new CGSize(1680, 1050);
                    w = (double)screen.Width * scale;
                    h = (double)screen.Height * scale;
                }

                var physW = (int)Math.Round(w);
                var physH = (int)Math.Round(h);
                if (w > 2560)
                {
                    h = h * 2560 / w;
                    w = 2560;
                }

                var pw = Math.Max(640, ((int)Math.Round(w) / 4) * 4);
                var ph = Math.Max(480, ((int)Math.Round(h) / 4) * 4);
                rdpSession.PreferredSize = (pw, ph);
                rdpSession.PreferredScalePercent = RemoteFlow.Core.MacStream.MacStreamProtocol.ResolveOptimalDisplayScalePercent(
                    pw, ph, physW, physH, (double)scale);
            }

            // 不套人为总超时：各协议自带连接超时（SSH ConnectionInfo.Timeout / RDP 线程），
            // 且首次连接的主机密钥确认框会停在中途，硬 cap 会把用户读指纹的时间也算进去。
            await session.ConnectAsync(CancellationToken.None);

            if (session.State != RemoteFlow.Core.Models.ConnectionState.Connected)
            {
                var title = RemoteFlow.Presentation.ConnectionErrorText.Title(session.ErrorCode);
                var message = RemoteFlow.Presentation.ConnectionErrorText.Describe(
                    session.ErrorCode,
                    session.ErrorMessage);
                await CloseSessionAsync(session.SessionId);
                _detail.ShowError(title, message);
                ShowStage(_detail);
                SyncTabBarVisibility();
            }
        }
        catch (Exception ex)
        {
            if (session is not null)
            {
                await CloseSessionAsync(session.SessionId);
            }

            _detail.ShowError(ex.Message);
            ShowStage(_detail);
            SyncTabBarVisibility();
        }
    }

    private async Task CloseSessionAsync(Guid id)
    {
        try
        {
            await _sessions.CloseSessionAsync(id);
        }
        catch
        {
            // 收尾尽力而为。
        }

        DropSession(id);
    }

    /// <summary>会话（本地关 / 远端断）后清理 Tab 与视图。</summary>
    private void DropSession(Guid id)
    {
        var removedView = _sessionViews.Remove(id, out var view);
        if (removedView && view is not null)
        {
            (view as SshTerminalView)?.Detach();
            (view as WinStreamSessionView)?.Detach();
            (view as MacStreamSessionView)?.Detach();
            (view as FileTransferPaneView)?.Detach();
            (view as VncScreenView)?.Detach();
            (view as RdpScreenView)?.Detach();
            view.RemoveFromSuperview();
        }

        _sessionNames.Remove(id);
        _sessionProfiles.Remove(id);
        var removedProfile = _sessionProfileIds.Remove(id, out var closedProfileId);

        // 全屏是「用户对当前这个会话」做的操作，不该被下一个会话继承：
        // 主动点标签 / 药丸菜单切会话时保持全屏（那是明确意图），但因为**关闭**当前
        // 会话而被动跳到另一个会话时，先退回常规三栏 —— 用户从没对那个会话要过全屏。
        var wasShowing = _activeSessionId == id;
        if (wasShowing && _mode != ViewMode.Normal)
        {
            SetViewMode(ViewMode.Normal);
        }

        _topBar.RemoveSessionTab(id);
        SyncTabBarVisibility();
        SyncPill();

        if (_topBar.SessionCount > 0 && wasShowing)
        {
            var next = _topBar.Sessions[^1].Id;
            ShowSessionStage(next);
            return;
        }

        if (_topBar.SessionCount == 0 && (removedView || removedProfile || wasShowing))
        {
            SetViewMode(ViewMode.Normal); // 没有会话了就退回常规三栏，别把界面卡在全屏形态
            _activeSessionId = Guid.Empty;
            Window.Title = "RemoteFlow";
            ShowDetailStage();

            // ShowDetailStage 只是把 _detail 放回舞台，_detail 自己的内容还停在
            // 「正在连接 …」那一屏 —— 会话都关了还显示连接中，状态是错的。
            // 切回这条连接的信息卡（能看到"未连接"和重新连接入口）；找不到就回空态。
            var back = closedProfileId != Guid.Empty
                ? _connectionsVm.Items.FirstOrDefault(x => x.Id == closedProfileId)
                : null;
            if (back is not null)
            {
                _connectionsVm.SelectedItem = back;
                _detail.ShowConnection(_connectionsVm);
            }
            else
            {
                _detail.ShowEmpty();
            }
        }
    }

    private static string ResolveFastStreamDeviceKey(ConnectionProfile profile)
        => profile.Network.P2pTargetDeviceId is { } tid
            ? $"p2p:{tid:N}"
            : $"profile:{profile.Id:N}";

    private Task ApplyRememberedFastStreamAdaptResolutionAsync(ConnectionProfile profile)
    {
        try
        {
            var settings = _services.GetRequiredService<AppSettings>();
            var key = ResolveFastStreamDeviceKey(profile);
            if (settings.FastStreamDeviceAdaptResolutionModes is not null
                && settings.FastStreamDeviceAdaptResolutionModes.TryGetValue(key, out var adapt))
            {
                profile.Rdp.WinStreamAdaptResolution = adapt;
                profile.Vnc.MacStream.AdaptResolution = adapt;
            }
            if (settings.FastStreamDeviceResolutionPresets is not null
                && settings.FastStreamDeviceResolutionPresets.TryGetValue(key, out var preset))
            {
                profile.Rdp.WinStreamResolutionPreset = preset ?? string.Empty;
                profile.Vnc.MacStream.ResolutionPreset = preset ?? string.Empty;
            }
            if (settings.FastStreamDeviceDisplayScales is not null
                && settings.FastStreamDeviceDisplayScales.TryGetValue(key, out var scalePct))
            {
                var norm = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent(scalePct);
                profile.Rdp.WinStreamDisplayScalePercent = norm;
                profile.Vnc.MacStream.DisplayScalePercent = norm;
            }
        }
        catch { }
        return Task.CompletedTask;
    }

    private async Task SaveFastStreamAdaptResolutionAsync(ConnectionProfile profile, bool enabled)
    {
        try
        {
            var store = _services.GetService<RemoteFlow.Infrastructure.Settings.JsonSettingsStore>();
            if (store is null) return;
            var settings = _services.GetRequiredService<AppSettings>();
            settings.FastStreamDeviceAdaptResolutionModes ??= new(StringComparer.OrdinalIgnoreCase);
            settings.FastStreamDeviceAdaptResolutionModes[ResolveFastStreamDeviceKey(profile)] = enabled;
            await store.SaveAsync(settings);
        }
        catch { }
    }

    private async Task SaveFastStreamResolutionPresetAsync(ConnectionProfile profile, string preset)
    {
        try
        {
            var store = _services.GetService<RemoteFlow.Infrastructure.Settings.JsonSettingsStore>();
            if (store is null) return;
            var settings = _services.GetRequiredService<AppSettings>();
            settings.FastStreamDeviceResolutionPresets ??= new(StringComparer.OrdinalIgnoreCase);
            var key = ResolveFastStreamDeviceKey(profile);
            if (string.IsNullOrEmpty(preset))
                settings.FastStreamDeviceResolutionPresets.Remove(key);
            else
                settings.FastStreamDeviceResolutionPresets[key] = preset;
            await store.SaveAsync(settings);
        }
        catch { }
    }

    private async Task SaveFastStreamDisplayScaleAsync(ConnectionProfile profile, int percent)
    {
        try
        {
            var store = _services.GetService<RemoteFlow.Infrastructure.Settings.JsonSettingsStore>();
            if (store is null) return;
            var settings = _services.GetRequiredService<AppSettings>();
            settings.FastStreamDeviceDisplayScales ??= new(StringComparer.OrdinalIgnoreCase);
            var key = ResolveFastStreamDeviceKey(profile);
            var norm = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent(percent);
            if (norm <= 0)
                settings.FastStreamDeviceDisplayScales.Remove(key);
            else
                settings.FastStreamDeviceDisplayScales[key] = norm;
            await store.SaveAsync(settings);
        }
        catch { }
    }

    private Guid _activeSessionId;
}
