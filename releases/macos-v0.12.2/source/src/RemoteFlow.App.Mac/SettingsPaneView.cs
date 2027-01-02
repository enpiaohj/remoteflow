using System.Collections.ObjectModel;
using System.Collections.Specialized;
using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.App.Mac.Binding;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 设置页（内嵌主窗口，1:1 对齐 Windows 版 <c>SettingsPage.xaml</c>）：
/// 10 个下划线式横向分页（常规 / RDP / SSH / VNC / 网络代理 / P2P 直连 / 安全 / 云同步 / 数据与备份 / 关于），
/// 统一采用 Bg.Base 画布 + Bg.Layer 圆角卡片 + 左标题说明 / 右控件布局 + 原生 NSSwitch 开关。
/// </summary>
public sealed class SettingsPaneView : NSView
{
    private static readonly string[] TabTitles =
    {
        "常规",
        "RDP",
        "SSH",
        "VNC",
        "网络代理",
        "P2P 直连",
        "安全",
        "云同步",
        "数据与备份",
        "关于",
    };

    private readonly SettingsPageViewModel _vm;
    private readonly UpdateViewModel? _updateVm;
    private readonly NSView _content = new() { TranslatesAutoresizingMaskIntoConstraints = false };
    private readonly Lazy<NSView>[] _pages;
    private readonly List<TabButton> _tabButtons = new();
    private readonly NSView _tabDivider = new HairlineView();
    private readonly NSTextField _pageTitle;

    public SettingsPaneView(SettingsPageViewModel vm, UpdateViewModel? updateVm = null)
    {
        _vm = vm;
        _updateVm = updateVm;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;

        _pages = new[]
        {
            new Lazy<NSView>(BuildGeneral),
            new Lazy<NSView>(BuildRdp),
            new Lazy<NSView>(BuildSsh),
            new Lazy<NSView>(BuildVnc),
            new Lazy<NSView>(BuildProxy),
            new Lazy<NSView>(BuildP2p),
            new Lazy<NSView>(BuildSecurity),
            new Lazy<NSView>(BuildCloud),
            new Lazy<NSView>(BuildData),
            new Lazy<NSView>(BuildAbout),
        };

        _pageTitle = new NSTextField
        {
            StringValue = "设置",
            Bordered = false,
            Editable = false,
            Selectable = false,
            DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(22, NSFontWeight.Bold),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var tabStack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.Bottom,
            Spacing = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        for (var i = 0; i < TabTitles.Length; i++)
        {
            var idx = i;
            var btn = new TabButton(TabTitles[i], () => Select(idx));
            _tabButtons.Add(btn);
            tabStack.AddArrangedSubview(btn);
        }

        // 横向可滚标签容器：宽窗下 10 个标签一次铺全；窄窗下左对齐不裁切左侧、不折行，支持滚轮/触控板左右滑动。
        var tabDoc = new FlippedView { TranslatesAutoresizingMaskIntoConstraints = false };
        tabDoc.AddSubview(tabStack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            tabStack.LeadingAnchor.ConstraintEqualTo(tabDoc.LeadingAnchor),
            tabStack.TrailingAnchor.ConstraintEqualTo(tabDoc.TrailingAnchor),
            tabStack.TopAnchor.ConstraintEqualTo(tabDoc.TopAnchor),
            tabStack.BottomAnchor.ConstraintEqualTo(tabDoc.BottomAnchor),
        });

        var tabScroll = new NSScrollView
        {
            DocumentView = tabDoc,
            DrawsBackground = false,
            HasVerticalScroller = false,
            HasHorizontalScroller = false,
            BorderType = NSBorderType.NoBorder,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var tabBar = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        tabBar.AddSubview(_tabDivider);
        tabBar.AddSubview(tabScroll);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            tabScroll.LeadingAnchor.ConstraintEqualTo(tabBar.LeadingAnchor, PageHInset - 8),
            tabScroll.TrailingAnchor.ConstraintEqualTo(tabBar.TrailingAnchor, -PageHInset),
            tabScroll.TopAnchor.ConstraintEqualTo(tabBar.TopAnchor),
            tabScroll.BottomAnchor.ConstraintEqualTo(tabBar.BottomAnchor),
            tabScroll.HeightAnchor.ConstraintEqualTo(36),
            tabDoc.HeightAnchor.ConstraintEqualTo(tabScroll.HeightAnchor),

            _tabDivider.LeadingAnchor.ConstraintEqualTo(tabBar.LeadingAnchor, PageHInset),
            _tabDivider.TrailingAnchor.ConstraintEqualTo(tabBar.TrailingAnchor, -PageHInset),
            _tabDivider.BottomAnchor.ConstraintEqualTo(tabBar.BottomAnchor),
        });

        AddSubview(_pageTitle);
        AddSubview(tabBar);
        AddSubview(_content);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _pageTitle.LeadingAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.LeadingAnchor, PageHInset),
            _pageTitle.TopAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TopAnchor, 20),

            tabBar.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            tabBar.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            tabBar.TopAnchor.ConstraintEqualTo(_pageTitle.BottomAnchor, 14),

            _content.TopAnchor.ConstraintEqualTo(tabBar.BottomAnchor),
            _content.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _content.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _content.BottomAnchor.ConstraintEqualTo(BottomAnchor),
        });

        RefreshTheme();
        Select(0);
        _ = _vm.LoadHostKeysAsync();
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshTheme();
    }

    private void RefreshTheme() => Palette.With(this, () =>
    {
        // Bg.Base（#F3F3F3 / #15171C）作为画布，让 Bg.Layer（#FFFFFF / #1D2027）设置卡片拥有清晰的表面层级对比。
        Layer!.BackgroundColor = Palette.BgBase(this).CGColor;
        _pageTitle.TextColor = Palette.TextPrimary(this);
    });

    public void SelectTab(int index)
    {
        if (index >= 0 && index < _pages.Length)
        {
            Select(index);
        }
    }

    private static readonly SettingsTab[] TabMapping =
    [
        SettingsTab.General,
        SettingsTab.Rdp,
        SettingsTab.Ssh,
        SettingsTab.Vnc,
        SettingsTab.Proxy,
        SettingsTab.P2p,
        SettingsTab.Security,
        SettingsTab.Cloud,
        SettingsTab.Data,
        SettingsTab.About,
    ];

    private void Select(int index)
    {
        foreach (var v in _content.Subviews.ToArray())
        {
            v.RemoveFromSuperview();
        }

        for (var i = 0; i < _tabButtons.Count; i++)
        {
            _tabButtons[i].SetActive(i == index);
        }

        if (index >= 0 && index < TabMapping.Length)
        {
            _vm.ActiveTab = TabMapping[index];
        }

        var page = _pages[index].Value;
        page.TranslatesAutoresizingMaskIntoConstraints = false;
        _content.AddSubview(page);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            page.TopAnchor.ConstraintEqualTo(_content.TopAnchor),
            page.LeadingAnchor.ConstraintEqualTo(_content.LeadingAnchor),
            page.TrailingAnchor.ConstraintEqualTo(_content.TrailingAnchor),
            page.BottomAnchor.ConstraintEqualTo(_content.BottomAnchor),
        });
    }

    // ═══════════════════════════════════════════════════════════
    //  0. 常规
    // ═══════════════════════════════════════════════════════════

    private NSView BuildGeneral()
    {
        // ── 卡片 1：外观与行为 ──
        var themeSeg = new SegmentGroup(
            new[]
            {
                ("跟随系统", "circle.lefthalf.filled"),
                ("浅色", "sun.max"),
                ("深色", "moon"),
            },
            _vm.SelectedTheme switch
            {
                AppTheme.Light => 1,
                AppTheme.Dark => 2,
                _ => 0,
            },
            idx => _vm.SelectedTheme = idx switch
            {
                1 => AppTheme.Light,
                2 => AppTheme.Dark,
                _ => AppTheme.System,
            });

        var materialSeg = new SegmentGroup(
            new[]
            {
                ("亚克力", (string?)null),
                ("云母", (string?)null),
                ("纯色", (string?)null),
            },
            _vm.SelectedWindowMaterial switch
            {
                WindowMaterial.Mica => 1,
                WindowMaterial.Solid => 2,
                _ => 0,
            },
            idx => _vm.SelectedWindowMaterial = idx switch
            {
                1 => WindowMaterial.Mica,
                2 => WindowMaterial.Solid,
                _ => WindowMaterial.Acrylic,
            });

        var opaqueLbl = InlineCaption("不透明");
        var transLbl = InlineCaption("透明");
        var pctLbl = InlineBody($"{_vm.WindowTransparency}%");
        pctLbl.Alignment = NSTextAlignment.Right;
        pctLbl.WidthAnchor.ConstraintEqualTo(38).Active = true;

        var slider = new NSSlider
        {
            MinValue = 0,
            MaxValue = 100,
            DoubleValue = _vm.WindowTransparency,
            Enabled = _vm.IsGlassMaterial,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        slider.WidthAnchor.ConstraintEqualTo(180).Active = true;
        slider.Activated += (_, _) =>
        {
            var v = (int)Math.Round(slider.DoubleValue);
            _vm.WindowTransparency = v;
            pctLbl.StringValue = $"{v}%";
        };
        var transparencyControl = HStack(8, opaqueLbl, slider, transLbl, pctLbl);
        transparencyControl.AlphaValue = _vm.IsGlassMaterial ? 1f : 0.45f;

        Binder.On(_vm, nameof(SettingsPageViewModel.IsGlassMaterial), () =>
        {
            slider.Enabled = _vm.IsGlassMaterial;
            transparencyControl.AlphaValue = _vm.IsGlassMaterial ? 1f : 0.45f;
        });
        Binder.On(_vm, nameof(SettingsPageViewModel.WindowTransparency), () =>
        {
            slider.DoubleValue = _vm.WindowTransparency;
            pctLbl.StringValue = $"{_vm.WindowTransparency}%";
        });

        var appearanceCard = Card(
            CardHeader("外观与行为", "Id.Appearance", "paintbrush"),
            SettingRow("主题", "更改应用外观主题，当前主题将应用到所有页面。", themeSeg),
            Hairline(),
            SettingRow("窗口材质", "亚克力：模糊透出窗口后方内容；云母：随桌面壁纸淡淡透色；纯色：不使用透明材质。", materialSeg),
            Hairline(),
            SettingRow("透明度", "越透明玻璃感越强；仅在亚克力 / 云母下生效。", transparencyControl));

        // ── 卡片 2：日期与时间 ──
        var dateFmt = Popup(
            _vm.DateFormatOptions.Select(o => o.Label),
            Math.Max(0, _vm.DateFormatOptions.ToList().FindIndex(o => o.Value == _vm.SelectedDateFormat.Value)),
            i => _vm.SelectedDateFormat = _vm.DateFormatOptions[i],
            width: 220);

        var timeFmt = Popup(
            _vm.TimeFormatOptions.Select(o => o.Label),
            Math.Max(0, _vm.TimeFormatOptions.ToList().FindIndex(o => o.Value == _vm.SelectedTimeFormat.Value)),
            i => _vm.SelectedTimeFormat = _vm.TimeFormatOptions[i],
            width: 220);

        var homeLine = new NSPopUpButton(new CGRect(0, 0, 290, 26), pullsDown: false)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        homeLine.WidthAnchor.ConstraintEqualTo(290).Active = true;
        void RebuildHomeLine()
        {
            homeLine.RemoveAllItems();
            foreach (var o in _vm.HomeDateLineOptions) homeLine.AddItem(o.Sample);
            var idx = _vm.HomeDateLineOptions.ToList().FindIndex(o => o.Value == _vm.SelectedHomeDateLine.Value);
            if (idx >= 0) homeLine.SelectItem(idx);
        }
        RebuildHomeLine();
        homeLine.Activated += (_, _) =>
        {
            var i = (int)homeLine.IndexOfSelectedItem;
            if (i >= 0 && i < _vm.HomeDateLineOptions.Count)
                _vm.SelectedHomeDateLine = _vm.HomeDateLineOptions[i];
        };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsPageViewModel.HomeDateLineOptions)
                or nameof(SettingsPageViewModel.SelectedHomeDateLine))
            {
                NSApplication.SharedApplication.BeginInvokeOnMainThread(RebuildHomeLine);
            }
        };

        var dateTimeCard = Card(
            CardHeader("日期与时间", "Id.DateTime", "calendar"),
            SettingRow("日期格式", "首页完整日期、创建时间等使用此格式。", dateFmt),
            Hairline(),
            SettingRow("时间格式", "列表与历史中的时间采用此格式。", timeFmt),
            Hairline(),
            SettingRow("首页时间行", "首页标题下方那行的详略程度；下拉项即当前格式下的真实样例。", homeLine));

        // ── 卡片 3：启动与托盘（菜单栏） ──
        var landing = Popup(
            new[] { "首页", "我的连接", "收藏", "最近连接", "凭据" },
            (int)_vm.DefaultLandingPage,
            i => _vm.DefaultLandingPage = (LandingPage)i,
            width: 220);

        var windowSize = Popup(
            _vm.WindowSizeOptions.Select(WindowSizeLabel),
            Math.Max(0, _vm.WindowSizeOptions.ToList().IndexOf(_vm.SelectedWindowSize)),
            i => _vm.SelectedWindowSize = _vm.WindowSizeOptions[i],
            width: 220);

        var concurrency = IntInput(_vm.MaxConcurrentSessions, v => _vm.MaxConcurrentSessions = v, width: 120);

        var startupCard = Card(
            CardHeader("启动与菜单栏", "Id.Startup", "power"),
            SettingRow("登录时启动 RemoteFlow", "登录 macOS 后自动运行。",
                Toggle(_vm.LaunchOnStartup, v => _vm.LaunchOnStartup = v)),
            Hairline(),
            SettingRow("关闭窗口时最小化到菜单栏", "关闭主窗口时，程序将驻留在顶部菜单栏，方便快速访问。",
                Toggle(_vm.MinimizeToTrayOnClose, v => _vm.MinimizeToTrayOnClose = v)),
            Hairline(),
            SettingRow("连接意外中断时自动重新连接", "适用于 SSH 和 VNC 会话，最多尝试 5 次。仅重新建立连接，不会重新发送任何输入。",
                Toggle(_vm.AutoReconnectDroppedSessions, v => _vm.AutoReconnectDroppedSessions = v)),
            Hairline(),
            SettingRow("默认进入页面", "启动或新建连接后，默认打开的页面。", landing),
            Hairline(),
            SettingRow("初始窗口大小", "高分屏可选大，笔记本可选小；修改后下次启动生效。", windowSize),
            Hairline(),
            SettingRow("并发会话上限", "达到上限后将拒绝新建会话，防止异常情况下重复创建连接。", concurrency),
            Hairline(),
            SettingRow("连接工作台在线探测", "进入“首页”或“连接工作台”时自动用 TCP 探测主机可达性（并发受限）。关闭后仍可在工具条手动触发。",
                Toggle(_vm.PresenceProbeEnabled, v => _vm.PresenceProbeEnabled = v)));

        // ── 卡片 4：会话 ──
        var tabLayout = Popup(
            _vm.SessionTabLayoutOptions.Select(o => o.Label),
            Math.Max(0, _vm.SessionTabLayoutOptions.ToList().FindIndex(o => o.Value == _vm.SelectedSessionTabLayout.Value)),
            i => _vm.SelectedSessionTabLayout = _vm.SessionTabLayoutOptions[i],
            width: 220);

        var sessionsCard = Card(
            CardHeader("会话", "Id.Sessions", "rectangle.stack"),
            SettingRow("会话标签显示方式", "自动折叠：空间不足时收纳为下拉列表；横向滚动：始终逐个显示标签。", tabLayout),
            Hairline(),
            SettingRow("关闭当前会话前确认", "关闭正在查看且仍处于连接状态的会话时先确认，防止误操作。",
                Toggle(_vm.ConfirmCloseSession, v => _vm.ConfirmCloseSession = v)),
            Hairline(),
            SettingRow("终端提醒", "当 SSH 会话在后台发出响铃或终端通知时，在会话标签上显示提醒标记。",
                Toggle(_vm.TerminalAttentionAlerts, v => _vm.TerminalAttentionAlerts = v)),
            Hairline(),
            SettingRow("启动时自动恢复上次的会话", "退出时记住仍开着的会话（只记连接，不记密码）。打开后下次启动自动重开。",
                Toggle(_vm.AutoRestoreSessions, v => _vm.AutoRestoreSessions = v)));

        // ── 卡片 5：全屏悬浮工具条 ──
        var pillPos = Popup(
            _vm.SessionPillPositionOptions.Select(o => o.Label),
            Math.Max(0, _vm.SessionPillPositionOptions.ToList().FindIndex(o => o.Value == _vm.SelectedSessionPillPosition.Value)),
            i => _vm.SelectedSessionPillPosition = _vm.SessionPillPositionOptions[i],
            width: 220);

        var revealWin = Popup(
            _vm.PillRevealDelayOptions.Select(o => o.Label),
            Math.Max(0, _vm.PillRevealDelayOptions.ToList().FindIndex(o => o.Ms == _vm.SelectedPillRevealDelayWindowFull.Ms)),
            i => _vm.SelectedPillRevealDelayWindowFull = _vm.PillRevealDelayOptions[i],
            width: 220);

        var hideWin = Popup(
            _vm.PillHideDelayOptions.Select(o => o.Label),
            Math.Max(0, _vm.PillHideDelayOptions.ToList().FindIndex(o => o.Ms == _vm.SelectedPillHideDelayWindowFull.Ms)),
            i => _vm.SelectedPillHideDelayWindowFull = _vm.PillHideDelayOptions[i],
            width: 220);

        var revealFull = Popup(
            _vm.PillRevealDelayOptions.Select(o => o.Label),
            Math.Max(0, _vm.PillRevealDelayOptions.ToList().FindIndex(o => o.Ms == _vm.SelectedPillRevealDelayScreenFull.Ms)),
            i => _vm.SelectedPillRevealDelayScreenFull = _vm.PillRevealDelayOptions[i],
            width: 220);

        var hideFull = Popup(
            _vm.PillHideDelayOptions.Select(o => o.Label),
            Math.Max(0, _vm.PillHideDelayOptions.ToList().FindIndex(o => o.Ms == _vm.SelectedPillHideDelayScreenFull.Ms)),
            i => _vm.SelectedPillHideDelayScreenFull = _vm.PillHideDelayOptions[i],
            width: 220);

        var pillCard = Card(
            CardHeader("全屏悬浮工具条", "Id.FloatingToolbar", "menubar.dock.rectangle"),
            SettingRow("初始位置", "工具条出现在屏幕顶沿的左侧、中间还是右侧；拖动过之后以拖动位置为准。", pillPos),
            Hairline(),
            SettingRow("窗口最大化档 · 显示延迟", "鼠标移到内容区顶沿需停留多久才唤出工具条。", revealWin),
            Hairline(),
            SettingRow("窗口最大化档 · 消失延迟", "鼠标离开工具条后多久自动收起。", hideWin),
            Hairline(),
            SettingRow("完全全屏档 · 显示延迟", "顶沿即远端画面，悬停延迟可避免操作远端时误弹工具条。", revealFull),
            Hairline(),
            SettingRow("完全全屏档 · 消失延迟", "鼠标离开工具条后多久自动收起；单击远端画面仍会立即收起。", hideFull));

        // ── 卡片 6：语言 ──
        var language = Popup(new[] { "简体中文" }, 0, _ => { }, width: 220);
        language.Enabled = false;
        var languageCard = Card(
            CardHeader("语言", "Id.Language", "globe"),
            SettingRow("界面语言", "选择 RemoteFlow 的用户界面语言（当前仅提供简体中文）。", language));

        // ── 卡片 7：版本摘要卡 ──
        var appVer = NSBundle.MainBundle.InfoDictionary?["CFBundleShortVersionString"]?.ToString() ?? _vm.AppVersion;
        var appIcon = new NSImageView
        {
            Image = NSApplication.SharedApplication.ApplicationIconImage,
            ImageScaling = NSImageScale.ProportionallyUpOrDown,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        appIcon.WidthAnchor.ConstraintEqualTo(34).Active = true;
        appIcon.HeightAnchor.ConstraintEqualTo(34).Active = true;

        var brandName = BodyLabel("RemoteFlow", semibold: true);
        var brandSub = CaptionLabel($"版本 v{appVer} · 统一远程连接工作台（macOS 原生版）");
        var aboutStrip = Card(HStack(12, appIcon, VStack(2, brandName, brandSub)));

        return Page(appearanceCard, dateTimeCard, startupCard, sessionsCard, pillCard, languageCard, aboutStrip);
    }

    // ═══════════════════════════════════════════════════════════
    //  1. RDP
    // ═══════════════════════════════════════════════════════════

    private NSView BuildRdp()
    {
        var timeoutField = IntInput(_vm.RdpConnectionTimeoutSeconds, v => _vm.RdpConnectionTimeoutSeconds = v, width: 140);

        return Page(
            IntroLabel("新建 RDP 连接时的默认值"),
            Card(
                SectionHeader("显示"),
                SettingRow("画面适应窗口", "窗口尺寸变化时动态调整远程分辨率。",
                    Toggle(_vm.RdpFitToWindow, v => _vm.RdpFitToWindow = v)),
                Hairline(),
                SettingRow("使用全部显示器", "增强项：部分服务器或控件版本可能不支持。",
                    Toggle(_vm.RdpUseMultimon, v => _vm.RdpUseMultimon = v)),
                Hairline(),
                SectionHeader("连接"),
                SettingRow("连接超时（秒）", "默认 120，范围 10–600。域控制器或带登录消息对话框的服务器登录较慢时可调大。", timeoutField),
                Hairline(),
                SectionHeader("本地资源"),
                SettingRow("启用剪贴板重定向", "允许本机与远端 Windows 互相复制粘贴文本。",
                    Toggle(_vm.RdpRedirectClipboard, v => _vm.RdpRedirectClipboard = v)),
                Hairline(),
                SettingRow("将远程音频播放到本机", "把远端 Windows 的声音重定向到当前 Mac 扬声器。",
                    Toggle(_vm.RdpRedirectAudio, v => _vm.RdpRedirectAudio = v))));
    }

    // ═══════════════════════════════════════════════════════════
    //  2. SSH
    // ═══════════════════════════════════════════════════════════

    private NSView BuildSsh()
    {
        var fontFamily = TextInput(_vm.SshFontFamily, v => _vm.SshFontFamily = v, width: 220, placeholder: "JetBrains Mono, Menlo");

        var fontSize = Popup(
            _vm.FontSizeOptions.Select(s => $"{s} px"),
            Math.Max(0, _vm.FontSizeOptions.ToList().IndexOf(_vm.SshFontSize)),
            i => _vm.SshFontSize = _vm.FontSizeOptions[i],
            width: 220);

        var termTheme = Popup(
            _vm.SshTerminalThemeOptions.Select(t => t.Label),
            Math.Max(0, _vm.SshTerminalThemeOptions.ToList().FindIndex(t => t.Value == _vm.SelectedSshTerminalTheme.Value)),
            i => _vm.SelectedSshTerminalTheme = _vm.SshTerminalThemeOptions[i],
            width: 220);

        var termType = Popup(
            _vm.TerminalTypeOptions,
            Math.Max(0, _vm.TerminalTypeOptions.ToList().IndexOf(_vm.SshTerminalType)),
            i => _vm.SshTerminalType = _vm.TerminalTypeOptions[i],
            width: 220);

        var encoding = Popup(
            _vm.SshEncodingOptions,
            Math.Max(0, _vm.SshEncodingOptions.ToList().IndexOf(_vm.SshEncoding)),
            i => _vm.SshEncoding = _vm.SshEncodingOptions[i],
            width: 220);

        var keepAlive = IntInput(_vm.SshKeepAliveSeconds, v => _vm.SshKeepAliveSeconds = v, width: 140);

        return Page(
            Card(
                SectionHeader("终端外观"),
                SettingRow("终端字体", "填字体族名（逗号分隔），首个本机可用的生效。", fontFamily),
                Hairline(),
                SettingRow("字号", "终端文字渲染字号。", fontSize),
                Hairline(),
                SettingRow("终端主题", "配色跟随选择的终端主题。", termTheme),
                Gap(4),
                CaptionLabel("实时预览（近似）"),
                TerminalPreview(),
                Hairline(),
                SectionHeader("终端默认值"),
                SettingRow("终端类型", "需与远端服务端 terminfo 匹配，默认 xterm-256color。", termType),
                Hairline(),
                SettingRow("字符编码", "与远端 Locale 不一致时容易出现中文乱码。", encoding),
                Hairline(),
                SettingRow("KeepAlive 间隔（秒）", "0 表示关闭。用于避免空闲会话被防火墙或网络设备断开。", keepAlive),
                Hairline(),
                SectionHeader("交互安全"),
                SettingRow("多行粘贴时确认", "粘贴多行命令前先弹窗确认，避免误把多行命令直接执行。",
                    Toggle(_vm.SshConfirmMultilinePaste, v => _vm.SshConfirmMultilinePaste = v)),
                Hairline(),
                SettingRow("大文本粘贴时警告", "粘贴大量文本前先警告，防止误把超长内容刷进终端。",
                    Toggle(_vm.SshWarnLargePaste, v => _vm.SshWarnLargePaste = v)),
                Hairline(),
                SettingRow("粘贴时使用括号模式", "告知远端“这是粘贴”，多行内容不会被逐行执行，可避免误执行风险。",
                    Toggle(_vm.SshBracketedPaste, v => _vm.SshBracketedPaste = v)),
                Hairline(),
                SettingRow("Shift+Enter 换行", "按 Shift+Enter 发送换行符（等同于 Ctrl+J），便于在 Claude Code、Codex 等命令行工具中换行而不提交。",
                    Toggle(_vm.SshShiftEnterNewline, v => _vm.SshShiftEnterNewline = v)),
                Hairline(),
                SettingRow("允许远端写入剪贴板", "远端应用程序可通过 OSC 52 把文本复制到本机剪贴板（仅限当前可见会话，无法读取本机剪贴板）。",
                    Toggle(_vm.SshAllowRemoteClipboard, v => _vm.SshAllowRemoteClipboard = v))));
    }

    private NSView TerminalPreview()
    {
        var box = new NSView { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false };
        box.Layer!.CornerRadius = 8;
        box.Layer.BorderWidth = 1;

        NSTextField SampleLine(string text) => new()
        {
            StringValue = text,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            LineBreakMode = NSLineBreakMode.Clipping,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var line1 = SampleLine("user@remote ~ $ ls -la");
        var line2 = SampleLine("drwxr-xr-x  5 root  staff   160  RemoteFlow");
        line2.AlphaValue = 0.85f;

        var swatchRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Distribution = NSStackViewDistribution.FillEqually,
            Spacing = 3,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var swatches = new NSView[16];
        for (var i = 0; i < swatches.Length; i++)
        {
            var s = new NSView { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false };
            s.Layer!.CornerRadius = 2.5f;
            s.Layer.BorderWidth = 1;
            s.Layer.BorderColor = NSColor.White.ColorWithAlphaComponent(0.24f).CGColor;
            s.HeightAnchor.ConstraintEqualTo(14).Active = true;
            swatches[i] = s;
            swatchRow.AddArrangedSubview(s);
        }

        var col = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 4,
            EdgeInsets = new NSEdgeInsets(12, 14, 12, 14),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        col.AddArrangedSubview(line1);
        col.AddArrangedSubview(line2);
        col.SetCustomSpacing(10, line2);
        col.AddArrangedSubview(swatchRow);
        swatchRow.WidthAnchor.ConstraintEqualTo(col.WidthAnchor, 1, -28).Active = true;

        box.AddSubview(col);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            col.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor),
            col.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor),
            col.TopAnchor.ConstraintEqualTo(box.TopAnchor),
            col.BottomAnchor.ConstraintEqualTo(box.BottomAnchor),
        });

        void Apply()
        {
            var bg = ColorFromHex(_vm.TerminalPreviewBackground);
            var fg = ColorFromHex(_vm.TerminalPreviewForeground);
            var font = ResolveTerminalFont(_vm.SshFontFamily, _vm.SshFontSize);
            box.Layer!.BackgroundColor = bg.CGColor;
            box.Layer.BorderColor = fg.ColorWithAlphaComponent(0.16f).CGColor;
            line1.TextColor = fg;
            line2.TextColor = fg;
            line1.Font = font;
            line2.Font = font;
            var colors = _vm.TerminalPreviewColors;
            for (var i = 0; i < swatches.Length; i++)
            {
                swatches[i].Layer!.BackgroundColor =
                    (i < colors.Count ? ColorFromHex(colors[i].Hex) : NSColor.Clear).CGColor;
            }
        }

        Apply();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsPageViewModel.TerminalPreviewBackground)
                or nameof(SettingsPageViewModel.TerminalPreviewForeground)
                or nameof(SettingsPageViewModel.TerminalPreviewColors)
                or nameof(SettingsPageViewModel.SshFontFamily)
                or nameof(SettingsPageViewModel.SshFontSize))
            {
                NSApplication.SharedApplication.BeginInvokeOnMainThread(Apply);
            }
        };
        return box;
    }

    // ═══════════════════════════════════════════════════════════
    //  3. VNC
    // ═══════════════════════════════════════════════════════════

    private NSView BuildVnc() => Page(
        IntroLabel("新建 VNC 连接时的默认值"),
        Card(
            SettingRow("画面适应窗口", "缩放远程画面以铺满窗口；关闭则按 1:1 原始像素显示。",
                Toggle(_vm.VncFitToWindow, v => _vm.VncFitToWindow = v)),
            Hairline(),
            SettingRow("只读模式", "只观看，不向远端发送键盘和鼠标。",
                Toggle(_vm.VncViewOnly, v => _vm.VncViewOnly = v)),
            Hairline(),
            SettingRow("共享连接", "允许其他客户端同时连接，不踢掉已有会话。",
                Toggle(_vm.VncSharedConnection, v => _vm.VncSharedConnection = v)),
            Hairline(),
            SettingRow("剪贴板：远端 → 本机", "接收远端复制内容到本机剪贴板。",
                Toggle(_vm.VncClipboardToLocal, v => _vm.VncClipboardToLocal = v)),
            Hairline(),
            SettingRow("剪贴板：本机 → 远端", "切换到会话或使用粘贴快捷键时同步本机剪贴板文本。",
                Toggle(_vm.VncClipboardFromLocal, v => _vm.VncClipboardFromLocal = v)),
            Hairline(),
            SettingRow("高速画面解码兼容模式", "默认自动优先 GPU 硬解并在异常时自动回落真软解；老旧显卡或虚拟机异常可切至“强制软解”。",
                Popup(
                    _vm.StreamDecoderModeOptions.Select(o => o.Label),
                    Math.Max(0, _vm.StreamDecoderModeOptions.ToList().FindIndex(o => o.Value == _vm.SelectedStreamDecoderMode.Value)),
                    i => _vm.SelectedStreamDecoderMode = _vm.StreamDecoderModeOptions[i],
                    width: 240))));

    // ═══════════════════════════════════════════════════════════
    //  4. 网络代理（Hysteria2 / QUIC + BBR）
    // ═══════════════════════════════════════════════════════════

    private NSView BuildProxy()
    {
        // ── 卡片 1：状态横幅 + 当前节点 ──
        var heroDot = new StatusDot(() => _vm.HeroStatusBrushKey);
        var statusTitle = new NSTextField
        {
            StringValue = _vm.AccelerationStatusText,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(15, NSFontWeight.Semibold),
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var targetSub = CaptionLabel(_vm.AccelerationTargetDisplay);
        var remoteOnlineDot = new StatusDot(() => "Brand.Default", size: 6);
        var remoteOnlineText = AccentLabel(_vm.SelectedNodeRemoteOnlineText);
        remoteOnlineText.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        var remoteOnlineLink = new WinStyle.Button("查看在线用户…",
            () => _vm.OpenSelectedNodeOnlineUsersCommand.Execute(null), WinStyle.ButtonKind.Subtle, compact: true);
        var remoteOnlineRow = HStack(6, remoteOnlineDot, remoteOnlineText, remoteOnlineLink);

        var testBtn = new WinStyle.Button("测试连接", () => _vm.TestAccelerationCommand.Execute(null),
            WinStyle.ButtonKind.Subtle, "speedometer", compact: true);
        var copyEnvBtn = new WinStyle.Button("复制代理环境变量", () => _vm.CopyAccelerationEnvCommand.Execute(null),
            WinStyle.ButtonKind.Subtle, "doc.on.doc", compact: true);
        var activeOnlineBtn = new WinStyle.Button("查看在线用户…", () => _vm.OpenSelectedNodeOnlineUsersCommand.Execute(null),
            WinStyle.ButtonKind.Subtle, "person.2", compact: true);
        var activeLinks = HStack(6, testBtn, copyEnvBtn, activeOnlineBtn);

        var startBtn = new WinStyle.Button("启动", () => _vm.StartAccelerationCommand.Execute(null),
            WinStyle.ButtonKind.Primary, "play.fill", centered: true);
        startBtn.WidthAnchor.ConstraintEqualTo(92).Active = true;
        var stopBtn = new WinStyle.Button("停止", () => _vm.StopAccelerationCommand.Execute(null),
            WinStyle.ButtonKind.Secondary, "stop.fill", centered: true);
        stopBtn.WidthAnchor.ConstraintEqualTo(92).Active = true;

        var targetIndent = Indent(targetSub, 18, stretch: true);
        var heroLeft = VStack(5,
            HStack(8, heroDot, statusTitle),
            targetIndent,
            Indent(remoteOnlineRow, 18),
            Indent(activeLinks, 14));
        targetIndent.WidthAnchor.ConstraintEqualTo(heroLeft.WidthAnchor).Active = true;
        var heroRight = HStack(8, startBtn, stopBtn);
        var heroRow = SplitRow(heroLeft, heroRight);

        // 当前节点选择器
        var nodePopup = new NSPopUpButton(new CGRect(0, 0, 220, 26), pullsDown: false)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        nodePopup.WidthAnchor.ConstraintEqualTo(220).Active = true;
        var shareBtn = new WinStyle.Button("共享", () => _vm.ShareAccelerationNodeCommand.Execute(null), WinStyle.ButtonKind.Secondary, compact: true);
        var importBtn = new WinStyle.Button("导入…", () => _vm.ImportAccelerationNodeCommand.Execute(null), WinStyle.ButtonKind.Secondary, compact: true);
        var delBtn = new WinStyle.Button("删除", () => _vm.DeleteAccelerationNodeCommand.Execute(null), WinStyle.ButtonKind.Danger, compact: true);
        var hasNodesCtrl = HStack(6, nodePopup, shareBtn, importBtn, delBtn);

        var emptyBadge = SubtlePill("暂无代理节点");
        var emptyImportBtn = new WinStyle.Button("导入链接…", () => _vm.ImportAccelerationNodeCommand.Execute(null), WinStyle.ButtonKind.Secondary, compact: true);
        var noNodesCtrl = HStack(8, emptyBadge, emptyImportBtn);

        var nodeRightContainer = HStack(0, hasNodesCtrl, noNodesCtrl);

        void RefreshNodes()
        {
            nodePopup.RemoveAllItems();
            foreach (var n in _vm.AccelerationNodes)
            {
                nodePopup.AddItem($"{n.Name}  (UDP {n.ServerPort})");
            }
            if (_vm.AccelerationNodes.Count > 0)
            {
                var idx = _vm.SelectedAccelerationNode is not null ? _vm.AccelerationNodes.IndexOf(_vm.SelectedAccelerationNode) : 0;
                idx = Math.Max(0, idx);
                nodePopup.SelectItem(idx);
                if (_vm.SelectedAccelerationNode is null) _vm.SelectedAccelerationNode = _vm.AccelerationNodes[idx];
            }
            hasNodesCtrl.Hidden = !_vm.HasAccelerationNodes;
            noNodesCtrl.Hidden = !_vm.HasNoAccelerationNodes;
        }
        nodePopup.Activated += (_, _) =>
        {
            var idx = (int)nodePopup.IndexOfSelectedItem;
            if (idx >= 0 && idx < _vm.AccelerationNodes.Count)
                _vm.SelectedAccelerationNode = _vm.AccelerationNodes[idx];
        };
        var refreshNodesQueued = 0;
        void QueueRefreshNodes()
        {
            if (System.Threading.Interlocked.Exchange(ref refreshNodesQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref refreshNodesQueued, 0);
                RefreshNodes();
            });
        }
        _vm.AccelerationNodes.CollectionChanged += (_, _) => QueueRefreshNodes();

        void SyncHero()
        {
            Palette.With(this, () => statusTitle.TextColor = Palette.TextPrimary(this));
            heroDot.Refresh();
            statusTitle.StringValue = _vm.AccelerationStatusText;
            targetSub.StringValue = _vm.AccelerationTargetDisplay;
            remoteOnlineText.StringValue = _vm.SelectedNodeRemoteOnlineText;
            remoteOnlineRow.Hidden = !_vm.ShowSelectedNodeRemoteOnline;
            activeLinks.Hidden = !_vm.IsAccelerationActive;
            activeOnlineBtn.Hidden = !_vm.ShowActiveAdminOnlineLink;
            startBtn.Hidden = !_vm.CanStartAcceleration;
            stopBtn.Hidden = !_vm.CanStopAcceleration;
            var notBusy = !_vm.IsAccelerationBusy;
            testBtn.Enabled = notBusy;
            remoteOnlineLink.Enabled = notBusy;
            activeOnlineBtn.Enabled = notBusy;
            shareBtn.Enabled = notBusy;
            importBtn.Enabled = notBusy;
            emptyImportBtn.Enabled = notBusy;
            delBtn.Enabled = notBusy;
            hasNodesCtrl.Hidden = !_vm.HasAccelerationNodes;
            noNodesCtrl.Hidden = !_vm.HasNoAccelerationNodes;
        }
        RefreshNodes();
        SyncHero();

        var statusCard = Card(
            heroRow,
            Hairline(),
            SettingRow("当前节点", "固定证书 SHA-256 指纹；支持导入他人共享的 hysteria2:// 链接，无需 SSH 权限。", nodeRightContainer));

        // ── 卡片 2：远程部署与 BBR 优化 ──
        var sshPopup = new NSPopUpButton(new CGRect(0, 0, 240, 26), pullsDown: false)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        sshPopup.WidthAnchor.ConstraintGreaterThanOrEqualTo(180).Active = true;
        var refreshSshBtn = new WinStyle.Button("刷新", () => _vm.RefreshAccelerationListsCommand.Execute(null),
            WinStyle.ButtonKind.Secondary, "arrow.clockwise", compact: true);

        void RefreshSsh()
        {
            sshPopup.RemoveAllItems();
            foreach (var item in _vm.SshDeployTargets) sshPopup.AddItem(item.Name);
            if (_vm.SshDeployTargets.Count > 0)
            {
                var idx = _vm.SelectedSshTarget is not null ? _vm.SshDeployTargets.IndexOf(_vm.SelectedSshTarget) : 0;
                idx = Math.Max(0, idx);
                sshPopup.SelectItem(idx);
                if (_vm.SelectedSshTarget is null) _vm.SelectedSshTarget = _vm.SshDeployTargets[idx];
            }
        }
        RefreshSsh();
        var refreshSshQueued = 0;
        _vm.SshDeployTargets.CollectionChanged += (_, _) =>
        {
            if (System.Threading.Interlocked.Exchange(ref refreshSshQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref refreshSshQueued, 0);
                RefreshSsh();
            });
        };
        sshPopup.Activated += (_, _) =>
        {
            var idx = (int)sshPopup.IndexOfSelectedItem;
            if (idx >= 0 && idx < _vm.SshDeployTargets.Count)
                _vm.SelectedSshTarget = _vm.SshDeployTargets[idx];
        };

        var bbrSub = CaptionLabel(_vm.RemoteBbrStatusText);
        var udpPortInput = IntInput(_vm.DeployListenPort, v => _vm.DeployListenPort = v, width: 120);
        var bbrToggle = Toggle(_vm.DeployEnableBbr, v => _vm.DeployEnableBbr = v);

        var obfsToggle = Toggle(_vm.DeployUseSalamanderObfs, v => _vm.DeployUseSalamanderObfs = v);
        var upInput = IntInput(_vm.DeployUpMbps, v => _vm.DeployUpMbps = v, width: 76);
        var downInput = IntInput(_vm.DeployDownMbps, v => _vm.DeployDownMbps = v, width: 76);
        var advanced = new CollapsibleSection("高级选项（混淆与 Brutal 带宽）", danger: false,
            SettingRow("启用 Salamander 混淆", "可选的开源 QUIC 混淆，密钥加密保存在本机保险库。", obfsToggle),
            Hairline(),
            SettingRow("Brutal 带宽提示 (Mbps)", "均为 0 时自动使用 QUIC BBR 自适应；跨海高丢包线路可填入实际带宽。",
                HStack(8, InlineCaption("上行"), upInput, InlineCaption("下行"), downInput)));

        var adoptPrimaryBtn = new WinStyle.Button("接入现有服务", () => _vm.AdoptRemoteAccelerationCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var deployPrimaryBtn = new WinStyle.Button(_vm.DeployButtonLabel, () => _vm.DeployRemoteAccelerationCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var adoptSecondaryBtn = new WinStyle.Button("接入现有服务", () => _vm.AdoptRemoteAccelerationCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var usersBtn = new WinStyle.Button("管理用户…", () => _vm.ManageRemoteUsersCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var probeBtn = new WinStyle.Button("检查环境", () => _vm.ProbeRemoteBbrCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var uninstallBtn = new WinStyle.Button("卸载服务", () => _vm.UninstallRemoteAccelerationCommand.Execute(null), WinStyle.ButtonKind.Danger);
        var removeSelfBtn = new WinStyle.Button("移除本设备", () => _vm.RemoveSelfFromSelectedRemoteCommand.Execute(null), WinStyle.ButtonKind.Danger);

        var deployActions = SplitRow(
            HStack(8, adoptPrimaryBtn, deployPrimaryBtn, adoptSecondaryBtn, usersBtn, probeBtn),
            HStack(8, uninstallBtn, removeSelfBtn),
            flexLeft: false);

        void SyncDeploy()
        {
            bbrSub.StringValue = _vm.RemoteBbrStatusText;
            var notBusy = !_vm.IsAccelerationBusy;
            refreshSshBtn.Enabled = notBusy;
            adoptPrimaryBtn.Hidden = !_vm.ShowAdoptAsPrimary;
            deployPrimaryBtn.Hidden = !_vm.ShowDeployAsPrimary;
            deployPrimaryBtn.Title = _vm.DeployButtonLabel;
            adoptSecondaryBtn.Hidden = !_vm.ShowDeployAsPrimary;
            uninstallBtn.Hidden = !_vm.CanUninstallSelectedRemote;
            removeSelfBtn.Hidden = !_vm.CanRemoveSelfFromSelectedRemote;
            foreach (var b in new[] { adoptPrimaryBtn, deployPrimaryBtn, adoptSecondaryBtn, usersBtn, probeBtn, uninstallBtn, removeSelfBtn })
                b.Enabled = notBusy;
        }
        SyncDeploy();

        var proxySyncQueued = 0;
        _vm.PropertyChanged += (_, e) =>
        {
            var name = e.PropertyName;
            if (!string.IsNullOrEmpty(name)
                && !name.Contains("Acceleration", StringComparison.Ordinal)
                && !name.Contains("Deploy", StringComparison.Ordinal)
                && !name.Contains("Remote", StringComparison.Ordinal)
                && !name.Contains("Bbr", StringComparison.Ordinal)
                && !name.Contains("SelectedNode", StringComparison.Ordinal)
                && !name.Contains("SelectedSsh", StringComparison.Ordinal)
                && !name.Contains("Adopt", StringComparison.Ordinal)
                && !name.Contains("AdminOnline", StringComparison.Ordinal))
            {
                return;
            }

            if (name == nameof(_vm.SelectedAccelerationNode))
            {
                QueueRefreshNodes();
            }

            if (System.Threading.Interlocked.Exchange(ref proxySyncQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref proxySyncQueued, 0);
                SyncHero();
                SyncDeploy();
            });
        };

        var deployCard = Card(
            CardHeader("远程部署与 BBR 优化", "Id.RouteJump", "terminal"),
            SettingRow("远程 Linux 服务器", bbrSub, HStack(8, sshPopup, refreshSshBtn)),
            Hairline(),
            SettingRow("服务器 UDP 端口", "需在云安全组或防火墙放行入站 UDP 流量；如 443 空闲建议优先使用。", udpPortInput),
            Hairline(),
            SettingRow("Linux BBR 优化", "写入 /etc/sysctl.d/99-remoteflow-bbr.conf（fq、bbr、16 MB UDP 缓冲区）。", bbrToggle),
            Gap(4),
            advanced,
            Hairline(),
            deployActions);

        // ── 卡片 3：代理与分流 ──
        var localPortInput = IntInput(_vm.AccelerationLocalPort, v => _vm.AccelerationLocalPort = v, width: 120);
        var syncCliToggle = Toggle(_vm.AccelerationSyncCliEnv, v => _vm.AccelerationSyncCliEnv = v);
        var bypassInput = TextInput(_vm.AccelerationBypassRules, v => _vm.AccelerationBypassRules = v, width: 290);

        var routingCard = Card(
            CardHeader("代理与分流", "Id.RouteJump", "arrow.triangle.branch"),
            SettingRow("本地混合代理端口", "同一端口同时提供 HTTP CONNECT 与 SOCKS5h，启动时自动接管 macOS 系统代理。", localPortInput),
            Hairline(),
            SettingRow("同步命令行代理环境变量", "同时配置 HTTP_PROXY / HTTPS_PROXY / ALL_PROXY 与 NO_PROXY，停止后自动还原。", syncCliToggle),
            Hairline(),
            SettingRow("代理绕过规则", "分号分隔。匹配的地址与私有内网直连，其余流量经由 Hysteria2 转发。", bypassInput));

        _ = _vm.RefreshAccelerationListsCommand.ExecuteAsync(null);
        return Page(
            IntroLabel("基于开源 Hysteria2（QUIC 与 BBR/Brutal），免管理员权限提供系统代理；SSH 仅用于远程部署与优化。"),
            statusCard,
            deployCard,
            routingCard);
    }

    // ═══════════════════════════════════════════════════════════
    //  5. P2P 直连
    // ═══════════════════════════════════════════════════════════

    private NSView BuildP2p()
    {
        if (!_vm.IsP2pAvailable)
        {
            return Page(Card(
                CardHeader("P2P 点对点直连", "Id.Sync", "point.3.connected.trianglepath.dotted"),
                CaptionLabel("当前环境未启用 P2P 协调服务。")));
        }

        // ── 卡片 1：允许通过 P2P 远程连接本机 ──
        var hostToggle = Toggle(_vm.P2pHostModeEnabled, v => _vm.P2pHostModeEnabled = v);
        Binder.On(_vm, nameof(_vm.P2pHostModeEnabled),
            () => hostToggle.State = _vm.P2pHostModeEnabled ? (nint)1 : (nint)0);

        var hostStatusDot = new StatusDot(() => _vm.P2pHostStatusBrushKey, size: 8);
        var hostStatusLbl = BodyLabel(_vm.P2pHostStatusText);
        hostStatusLbl.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        hostStatusLbl.MaximumNumberOfLines = 0;
        var hostStatusBar = SubtleBanner(hostStatusDot, hostStatusLbl);
        Binder.On(_vm, nameof(_vm.P2pHostStatusText), () => hostStatusLbl.StringValue = _vm.P2pHostStatusText);
        Binder.On(_vm, nameof(_vm.P2pHostStatusBrushKey), () => hostStatusDot.Refresh());

        var svcRow1 = HStack(18,
            Check("Mac 高速画面（15900）", _vm.P2pAllowMacStream, v => _vm.P2pAllowMacStream = v),
            Check("标准 VNC / 屏幕共享（5900）", _vm.P2pAllowVnc, v => _vm.P2pAllowVnc = v),
            Check("SSH 终端（22）", _vm.P2pAllowSsh, v => _vm.P2pAllowSsh = v));
        var svcRow2 = HStack(18,
            Check("远程桌面 RDP（3389）", _vm.P2pAllowRdp, v => _vm.P2pAllowRdp = v),
            Check("Windows 高速画面", _vm.P2pAllowWinStream, v => _vm.P2pAllowWinStream = v),
            Check("文件传输（P2P）", _vm.P2pAllowFileTransfer, v => _vm.P2pAllowFileTransfer = v));

        var hostCard = Card(
            SettingRow("允许通过 P2P 远程连接本机",
                "开启后，本机将使用当前云账号定期向协调服上报在线状态，仅允许同一账号下已批准的设备端到端加密直连，严格限制本机回环白名单端口。",
                hostToggle, titleLarge: true),
            hostStatusBar,
            Gap(4),
            SectionHeader("允许直连的本机服务（仅限 127.0.0.1 回环，防内网渗透）"),
            svcRow1,
            svcRow2);

        // ── 卡片 2：NAT 穿透与 IPv6 诊断 ──
        var natStatusLbl = CaptionLabel(_vm.P2pNatDiagnosticText);
        Binder.Text(natStatusLbl, _vm, nameof(_vm.P2pNatDiagnosticText), () => _vm.P2pNatDiagnosticText);

        var probeNatBtn = new WinStyle.Button("检测本机 NAT 类型", () => _vm.ProbeP2pNatCommand.Execute(null),
            WinStyle.ButtonKind.Secondary, "network");
        Binder.On(_vm, nameof(_vm.IsP2pBusy), () => probeNatBtn.Enabled = !_vm.IsP2pBusy);

        var stunInput = TextInput(_vm.P2pCustomStunServers, v => _vm.P2pCustomStunServers = v,
            width: 300, placeholder: "stun.cloudflare.com:3478, stun.miwifi.com:3478");

        var natCard = Card(
            SettingRow("NAT 穿透与 IPv6 诊断", natStatusLbl, probeNatBtn, titleLarge: true),
            Hairline(),
            SettingRow("自定义 STUN 服务器（可选）", "逗号分隔的 host:port；留空将自动使用内置多路公共 STUN 探测。", stunInput));

        // ── 卡片 3：自有中继服务器（BYO Relay） ──
        var relayToggle = Toggle(_vm.P2pRelayEnabled, v => _vm.P2pRelayEnabled = v);
        Binder.On(_vm, nameof(_vm.P2pRelayEnabled),
            () => relayToggle.State = _vm.P2pRelayEnabled ? (nint)1 : (nint)0);

        var relayStatusLbl = CaptionLabel(_vm.P2pRelayStatusText);
        Binder.Text(relayStatusLbl, _vm, nameof(_vm.P2pRelayStatusText), () => _vm.P2pRelayStatusText);

        var relayHost = TextInput(_vm.P2pRelayHost, v => _vm.P2pRelayHost = v, width: 220, placeholder: "relay.example.com");
        var relayPort = IntInput(_vm.P2pRelayPort, v => _vm.P2pRelayPort = v, width: 96);
        var relaySecret = SecureInput(v => _vm.P2pRelaySecretInput = v, width: 210, placeholder: "留空保留已存密钥");

        var relayFields = HStack(12,
            VStack(4, InlineCaption("中继主机地址"), relayHost),
            VStack(4, InlineCaption("UDP 端口"), relayPort),
            VStack(4, InlineCaption("共享密钥"), relaySecret));

        var saveRelayBtn = new WinStyle.Button("保存中继配置", () => _vm.SaveP2pRelayCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var testRelayBtn = new WinStyle.Button("测试连通性", () => _vm.TestP2pRelayCommand.Execute(null), WinStyle.ButtonKind.Secondary);

        var sshPopup = new NSPopUpButton(new CGRect(0, 0, 240, 26), pullsDown: false)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        sshPopup.WidthAnchor.ConstraintGreaterThanOrEqualTo(180).Active = true;
        void RefreshRelaySsh()
        {
            sshPopup.RemoveAllItems();
            foreach (var item in _vm.SshDeployTargets) sshPopup.AddItem(item.Name);
            if (_vm.SshDeployTargets.Count > 0)
            {
                var idx = _vm.SelectedP2pRelaySshTarget is not null ? _vm.SshDeployTargets.IndexOf(_vm.SelectedP2pRelaySshTarget) : 0;
                idx = Math.Max(0, idx);
                sshPopup.SelectItem(idx);
                if (_vm.SelectedP2pRelaySshTarget is null) _vm.SelectedP2pRelaySshTarget = _vm.SshDeployTargets[idx];
            }
        }
        RefreshRelaySsh();
        var refreshRelaySshQueued = 0;
        _vm.SshDeployTargets.CollectionChanged += (_, _) =>
        {
            if (System.Threading.Interlocked.Exchange(ref refreshRelaySshQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref refreshRelaySshQueued, 0);
                RefreshRelaySsh();
            });
        };
        sshPopup.Activated += (_, _) =>
        {
            var idx = (int)sshPopup.IndexOfSelectedItem;
            if (idx >= 0 && idx < _vm.SshDeployTargets.Count)
                _vm.SelectedP2pRelaySshTarget = _vm.SshDeployTargets[idx];
        };

        var refreshRelaySshBtn = new WinStyle.Button("刷新", () => _vm.RefreshP2pRelaySshTargetsCommand.Execute(null), WinStyle.ButtonKind.Secondary, compact: true);
        var deployRelayBtn = new WinStyle.Button("一键部署中继", () => _vm.DeployP2pRelayViaSshCommand.Execute(null), WinStyle.ButtonKind.Secondary, compact: true);
        var uninstallRelayBtn = new WinStyle.Button("卸载中继", () => _vm.UninstallP2pRelayViaSshCommand.Execute(null), WinStyle.ButtonKind.Danger, compact: true);

        Binder.On(_vm, nameof(_vm.IsP2pBusy), () =>
        {
            var ok = !_vm.IsP2pBusy;
            saveRelayBtn.Enabled = ok;
            testRelayBtn.Enabled = ok;
            refreshRelaySshBtn.Enabled = ok;
            deployRelayBtn.Enabled = ok;
            uninstallRelayBtn.Enabled = ok;
        });

        var relayCard = Card(
            SettingRow("自有中继服务器（BYO Relay，可选兜底）",
                "仅在 P2P 双方对称型 NAT 打洞失败时自动兜底（加密 UDP 盲转发，保留高速串流，无法解密画面）。",
                relayToggle, titleLarge: true),
            relayStatusLbl,
            relayFields,
            HStack(8, saveRelayBtn, testRelayBtn),
            Hairline(),
            SectionHeader("通过 SSH 一键部署到我的公网服务器（支持 Linux / Windows）"),
            SplitRow(sshPopup, HStack(8, refreshRelaySshBtn, deployRelayBtn, uninstallRelayBtn)));

        // ── 卡片 4：Mac 轻代理脱机安装程序 ──
        var exportAgentBtn = new WinStyle.Button("导出安装脚本…", () => _vm.ExportMacAgentInstallerCommand.Execute(null),
            WinStyle.ButtonKind.Secondary, "square.and.arrow.up");
        var agentCard = Card(
            SettingRow("Mac 轻代理脱机安装程序 (.command)", _vm.MacAgentInstallerDescription, exportAgentBtn, titleLarge: true));

        _ = _vm.RefreshAccelerationListsCommand.ExecuteAsync(null);
        return Page(
            IntroLabel("无公网 IP、无 SSH 跳转主机即可跨网直连 Windows 与 macOS 设备。appscloud.cn 仅做端到端加密信令协调，绝不中继任何画面或数据流量。"),
            hostCard,
            natCard,
            relayCard,
            agentCard);
    }

    // ═══════════════════════════════════════════════════════════
    //  6. 安全
    // ═══════════════════════════════════════════════════════════

    private NSView BuildSecurity()
    {
        var countLbl = InlineCaption(string.Empty);
        var clearBtn = new WinStyle.Button("清空全部…", () => _ = _vm.ClearHostKeysCommand.ExecuteAsync(null),
            WinStyle.ButtonKind.Danger, "trash", compact: true);

        var listHost = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        void Rebuild()
        {
            foreach (var v in listHost.ArrangedSubviews.ToArray())
            {
                listHost.RemoveArrangedSubview(v);
                v.RemoveFromSuperview();
            }

            var n = _vm.TrustedHostKeys.Count;
            countLbl.StringValue = n > 0 ? $"共 {n} 条已记录的主机指纹" : "暂无已信任的主机密钥";
            clearBtn.Hidden = n == 0;

            if (n == 0)
            {
                var empty = SubtleBanner(null, CaptionLabel("首次连接某台 SSH 或 RDP 服务器时，它的公钥 / 证书指纹会记录在这里。"));
                listHost.AddArrangedSubview(empty);
                empty.WidthAnchor.ConstraintEqualTo(listHost.WidthAnchor).Active = true;
                return;
            }

            foreach (var item in _vm.TrustedHostKeys)
            {
                var row = HostKeyCardRow(item);
                listHost.AddArrangedSubview(row);
                row.WidthAnchor.ConstraintEqualTo(listHost.WidthAnchor).Active = true;
            }
        }

        Rebuild();
        var hostKeysRebuildQueued = 0;
        _vm.TrustedHostKeys.CollectionChanged += (_, _) =>
        {
            if (System.Threading.Interlocked.Exchange(ref hostKeysRebuildQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref hostKeysRebuildQueued, 0);
                Rebuild();
            });
        };

        var secSub = CaptionLabel("首次连接时记录指纹；若指纹发生变化，连接会被中止并明确警告。移除记录后下次连接将重新确认。");
        var secLeft = VStack(3, CardHeader("已信任的 SSH / RDP 主机指纹", "Id.Encryption", "lock.shield"), secSub);
        secSub.WidthAnchor.ConstraintEqualTo(secLeft.WidthAnchor).Active = true;

        var headerRow = SplitRow(secLeft, HStack(10, countLbl, clearBtn));

        return Page(Card(headerRow, Gap(4), listHost));
    }

    private NSView HostKeyCardRow(HostKeyItemViewModel item)
    {
        var box = new SubtleBox();

        var host = MonoLabel(item.Host, 12.5f, primary: true);
        host.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        var algo = SubtlePill(item.Algorithm, mono: true);
        var fp = MonoLabel(item.Fingerprint, 11f, primary: false);
        fp.Selectable = true;
        fp.LineBreakMode = NSLineBreakMode.CharWrapping;
        fp.MaximumNumberOfLines = 0;

        var removeBtn = new WinStyle.Button("移除", () => _ = _vm.RemoveHostKeyCommand.ExecuteAsync(item),
            WinStyle.ButtonKind.Danger, "trash", compact: true);

        var left = VStack(4, HStack(8, host, algo), fp);
        fp.WidthAnchor.ConstraintEqualTo(left.WidthAnchor).Active = true;
        var content = SplitRow(left, removeBtn);

        box.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            content.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor, 14),
            content.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor, -14),
            content.TopAnchor.ConstraintEqualTo(box.TopAnchor, 10),
            content.BottomAnchor.ConstraintEqualTo(box.BottomAnchor, -10),
        });
        return box;
    }

    // ═══════════════════════════════════════════════════════════
    //  7. 云同步
    // ═══════════════════════════════════════════════════════════

    private NSView BuildCloud()
    {
        var c = _vm.Cloud;
        var page = Page(
            CloudRecoveryBanner(c),
            CloudSignInCard(c),
            CloudVaultSetupCard(c),
            CloudNeedsPasswordCard(c),
            CloudApprovalCard(c),
            CloudStatusCard(c),
            CloudPendingDevicesCard(c),
            CloudConflictsCard(c),
            CloudSecurityCard(c),
            CloudAccountCard(c),
            CloudDangerCard(c));

        _ = c.InitializeAsync();
        return page;
    }

    private static NSView CloudRecoveryBanner(CloudSyncViewModel c)
    {
        var mono = MonoLabel(c.NewRecoveryKey ?? string.Empty, 13f, primary: true);
        mono.Selectable = true;
        mono.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        Binder.Text(mono, c, nameof(c.NewRecoveryKey), () => c.NewRecoveryKey ?? string.Empty);

        var copy = new WinStyle.Button("复制", () => c.CopyRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Primary, "doc.on.doc");
        var save = new WinStyle.Button("另存为文件…", () => c.SaveRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Secondary, "square.and.arrow.down");
        var ack = new WinStyle.Button("我已妥善保存", () => c.AcknowledgeRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Secondary, "checkmark");

        var info = StatusTextLabel(string.Empty, "Status.Success");
        Binder.Text(info, c, nameof(c.InfoMessage), () => c.InfoMessage ?? string.Empty);
        Binder.On(c, nameof(c.InfoMessage), () => info.Hidden = string.IsNullOrEmpty(c.InfoMessage));

        var card = Card(
            CardHeader("请立即保存 Recovery Key", "Id.Encryption", "key.horizontal"),
            CaptionLabel("忘记主口令时用它恢复访问权。它只显示这一次，请复制或另存到安全的地方。"),
            SubtleBanner(null, mono),
            HStack(8, copy, save, ack),
            info);

        Binder.On(c, nameof(c.HasNewRecoveryKey), () => card.Hidden = !c.HasNewRecoveryKey);
        return card;
    }

    private static NSView CloudSignInCard(CloudSyncViewModel c)
    {
        var email = CloudTextInput(c, nameof(c.Email), () => c.Email, v => c.Email = v, "name@example.com");
        var pwd = CloudSecureInput(c, nameof(c.Password), () => c.Password, v => c.Password = v, "AppsCloud 登录密码");

        void SubmitSignIn()
        {
            c.Email = email.StringValue;
            c.Password = pwd.StringValue;
            if (!c.IsBusy && c.ConnectCommand.CanExecute(null))
                c.ConnectCommand.Execute(null);
        }

        BindReturnKey(email, () =>
        {
            if (string.IsNullOrEmpty(pwd.StringValue))
                pwd.Window?.MakeFirstResponder(pwd);
            else
                SubmitSignIn();
        });
        BindReturnKey(pwd, SubmitSignIn);

        var connect = new WinStyle.Button("登录并启用同步", () => c.ConnectCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var register = new WinStyle.Button("创建账户", () => c.OpenRegisterPageCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var resetPwd = new WinStyle.Button("忘记密码？", () => c.OpenResetPasswordPageCommand.Execute(null), WinStyle.ButtonKind.Subtle);
        Binder.On(c, nameof(c.IsBusy), () => connect.Enabled = !c.IsBusy);

        var card = Card(
            CardHeader("登录 AppsCloud", "Id.Sync", "person.badge.key"),
            CaptionLabel("登录后，连接、分组、标签、凭据与密码将端到端加密同步；服务端看不到明文。新用户请点击“创建账户”在网页端完成注册。"),
            Gap(4),
            VStack(4, CaptionLabel("电子邮件"), email),
            VStack(4, CaptionLabel("密码"), pwd),
            CloudErrorLabel(c),
            HStack(8, connect, register, resetPwd));

        GateByState(c, card, s => s == CloudSyncUiState.SignedOut);
        return card;
    }

    private static NSView CloudVaultSetupCard(CloudSyncViewModel c)
    {
        var create = new WinStyle.Button("初始化加密保管库", () => c.CreateVaultCommand.Execute(null), WinStyle.ButtonKind.Primary);
        Binder.On(c, nameof(c.IsBusy), () => create.Enabled = !c.IsBusy);

        var card = Card(
            CardHeader("初始化加密保管库", "Id.Encryption", "lock.rectangle.stack"),
            CaptionLabel("本设备是这个账号的第一台设备。将在本机生成端到端加密主密钥与 Recovery Key（只显示一次）。"),
            HStack(8, create));

        GateByState(c, card, s => s == CloudSyncUiState.NeedsVaultSetup);
        return card;
    }

    private static NSView CloudNeedsPasswordCard(CloudSyncViewModel c)
    {
        var pwd = CloudSecureInput(c, nameof(c.UnlockPassword), () => c.UnlockPassword, v => c.UnlockPassword = v, "输入主密码");
        var unlock = new WinStyle.Button("解锁", () => c.UnlockCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var rk = CloudTextInput(c, nameof(c.RecoveryKeyInput), () => c.RecoveryKeyInput, v => c.RecoveryKeyInput = v, "XXXX-XXXX-...");
        var restore = new WinStyle.Button("用恢复密钥解锁并重封", () => c.RestoreWithRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var resetVault = new WinStyle.Button("重置云端加密保管库…", () => c.ResetCloudVaultCommand.Execute(null), WinStyle.ButtonKind.Danger);

        BindReturnKey(pwd, () =>
        {
            c.UnlockPassword = pwd.StringValue;
            if (!c.IsBusy && c.UnlockCommand.CanExecute(null))
                c.UnlockCommand.Execute(null);
        });
        BindReturnKey(rk, () =>
        {
            c.RecoveryKeyInput = rk.StringValue;
            if (!c.IsBusy && c.RestoreWithRecoveryKeyCommand.CanExecute(null))
                c.RestoreWithRecoveryKeyCommand.Execute(null);
        });

        Binder.On(c, nameof(c.IsBusy), () =>
        {
            var ok = !c.IsBusy;
            unlock.Enabled = ok;
            restore.Enabled = ok;
            resetVault.Enabled = ok;
        });

        var card = Card(
            CardHeader("解锁加密保管库", "Id.Encryption", "lock.open"),
            CaptionLabel("本机已登录，需要主密码解开加密保管库。若已在网页端重置密码，可用恢复密钥解锁并自动重封。"),
            VStack(4, CaptionLabel("主密码"), pwd),
            CloudErrorLabel(c),
            HStack(8, unlock),
            Hairline(),
            VStack(4, CaptionLabel("恢复密钥（忘记旧主密码时）"), rk),
            HStack(8, restore, resetVault));

        GateByState(c, card, s => s == CloudSyncUiState.NeedsPassword);
        return card;
    }

    private static NSView CloudApprovalCard(CloudSyncViewModel c)
    {
        var retry = new WinStyle.Button("我已被批准，重试", () => c.RetryUnlockCommand.Execute(null), WinStyle.ButtonKind.Primary);
        var info = CaptionLabel(string.Empty);
        Binder.Text(info, c, nameof(c.InfoMessage), () => c.InfoMessage ?? string.Empty);
        Binder.On(c, nameof(c.InfoMessage), () => info.Hidden = string.IsNullOrEmpty(c.InfoMessage));

        var rk = CloudTextInput(c, nameof(c.RecoveryKeyInput), () => c.RecoveryKeyInput, v => c.RecoveryKeyInput = v, "XXXX-XXXX-...");
        var restore = new WinStyle.Button("用 Recovery Key 恢复", () => c.RestoreWithRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        Binder.On(c, nameof(c.IsBusy), () =>
        {
            retry.Enabled = !c.IsBusy;
            restore.Enabled = !c.IsBusy;
        });

        var card = Card(
            CardHeader("这台设备还需要获得 Vault 访问权", "Id.DataSafety", "person.badge.clock"),
            CaptionLabel("本账号开启了“新设备需批准”。在另一台已登录设备上批准本机，或用 Recovery Key 恢复。"),
            HStack(8, retry),
            info,
            Hairline(),
            VStack(4, CaptionLabel("Recovery Key"), rk),
            CloudErrorLabel(c),
            HStack(8, restore));

        GateByState(c, card, s => s == CloudSyncUiState.NeedsApproval);
        return card;
    }

    private static NSView CloudStatusCard(CloudSyncViewModel c)
    {
        var statusDot = new StatusDot(() => "Status.Success", size: 8);
        var status = BodyLabel(c.StatusLine, semibold: true);
        Binder.Text(status, c, nameof(c.StatusLine), () => c.StatusLine);

        var pending = CaptionLabel(string.Empty);
        Binder.Text(pending, c, nameof(c.PendingChangeCount), () => $"{c.PendingChangeCount} 项本地改动待上传");

        var synced = CaptionLabel(string.Empty);
        Binder.Text(synced, c, nameof(c.SyncedSummary), () => $"云端已存：{c.SyncedSummary}");

        var summary = CaptionLabel(string.Empty);
        Binder.Text(summary, c, nameof(c.LastSyncSummary), () =>
            string.IsNullOrEmpty(c.LastSyncSummary) ? string.Empty : $"上次同步：{c.LastSyncSummary}");
        Binder.On(c, nameof(c.LastSyncSummary), () => summary.Hidden = string.IsNullOrEmpty(c.LastSyncSummary));

        var info = StatusTextLabel(string.Empty, "Status.Success");
        Binder.Text(info, c, nameof(c.InfoMessage), () => c.InfoMessage ?? string.Empty);
        Binder.On(c, nameof(c.InfoMessage), () => info.Hidden = string.IsNullOrEmpty(c.InfoMessage));

        var sync = new WinStyle.Button("立即同步", () => c.SyncNowCommand.Execute(null), WinStyle.ButtonKind.Primary, "arrow.triangle.2.circlepath");
        var refresh = new WinStyle.Button("刷新", () => c.RefreshCommand.Execute(null), WinStyle.ButtonKind.Secondary, "arrow.clockwise");

        void SyncBtns()
        {
            sync.Enabled = c.SyncNowCommand.CanExecute(null);
            refresh.Enabled = c.RefreshCommand.CanExecute(null);
        }
        Binder.On(c, nameof(c.State), SyncBtns);
        Binder.On(c, nameof(c.IsBusy), SyncBtns);

        var syncSub = CaptionLabel("本地优先：改动先写本地，再由后台端到端加密流同步；也可在此手动触发。");
        var syncLeft = VStack(4, CardHeader("同步状态", "Id.Sync", "arrow.triangle.2.circlepath"), syncSub);
        syncSub.WidthAnchor.ConstraintEqualTo(syncLeft.WidthAnchor).Active = true;

        var statusStack = VStack(3, status, pending, summary, synced);
        foreach (var lbl in new[] { status, pending, summary, synced })
            lbl.WidthAnchor.ConstraintEqualTo(statusStack.WidthAnchor).Active = true;

        var card = Card(
            SplitRow(syncLeft, HStack(8, sync, refresh)),
            SubtleBanner(statusDot, statusStack),
            info,
            CloudErrorLabel(c));

        GateByState(c, card, s => s == CloudSyncUiState.Ready);
        return card;
    }

    private static NSView CloudPendingDevicesCard(CloudSyncViewModel c)
    {
        var list = CloudRowList(c.PendingDevices, d =>
        {
            var approve = new WinStyle.Button("批准", () => c.ApproveDeviceCommand.Execute(d), WinStyle.ButtonKind.Primary, compact: true);
            return SubtleBanner(null, SplitRow(VStack(2, BodyLabel(d.Name, semibold: true), CaptionLabel(d.Platform)), approve));
        });

        var card = Card(
            CardHeader("待批准的设备", "Id.DataSafety", "checkmark.seal"),
            CaptionLabel("用此账号在其他设备上登录后，需要在这里批准它，才允许它参与同步。"),
            list);

        GateCountByState(c, card, c.PendingDevices, () => c.PendingDevices.Count);
        return card;
    }

    private static NSView CloudConflictsCard(CloudSyncViewModel c)
    {
        var list = CloudRowList(c.Conflicts, cf =>
        {
            var keep = new WinStyle.Button("保留本机", () => c.KeepLocalCommand.Execute(cf), WinStyle.ButtonKind.Secondary, compact: true);
            var use = new WinStyle.Button("使用云端", () => c.UseRemoteCommand.Execute(cf), WinStyle.ButtonKind.Primary, compact: true);
            return SubtleBanner(null, SplitRow(
                VStack(2, BodyLabel(cf.Label, semibold: true), CaptionLabel($"{cf.Kind} · {cf.EntityId}")),
                HStack(8, keep, use)));
        });

        var card = Card(
            CardHeader("需要处理的同步冲突", "Id.Info", "exclamationmark.triangle"),
            CaptionLabel("同一条目在多台设备上都改过。选择保留哪一份，另一份会被覆盖。"),
            list);

        GateCountByState(c, card, c.Conflicts, () => c.Conflicts.Count);
        return card;
    }

    private static NSView CloudSecurityCard(CloudSyncViewModel c)
    {
        var approval = Toggle(c.RequireApproval, v => c.RequireApproval = v);
        Binder.On(c, nameof(c.RequireApproval), () => approval.State = c.RequireApproval ? (nint)1 : (nint)0);
        Binder.On(c, nameof(c.IsBusy), () => approval.Enabled = !c.IsBusy);

        var changePwd = new WinStyle.Button("更改主口令", () => c.ChangePasswordCommand.Execute(null), WinStyle.ButtonKind.Secondary);
        var resetRk = new WinStyle.Button("重置 Recovery Key", () => c.ResetRecoveryKeyCommand.Execute(null), WinStyle.ButtonKind.Secondary);

        var card = Card(
            CardHeader("安全", "Id.Encryption", "lock.shield"),
            SettingRow("新设备登录需在已有设备上批准",
                "开启后，即使输入正确主口令，新设备也要等一台已登录设备批准才能同步。", approval),
            Hairline(),
            HStack(8, changePwd, resetRk));

        GateByState(c, card, s => s == CloudSyncUiState.Ready);
        return card;
    }

    private static NSView CloudAccountCard(CloudSyncViewModel c)
    {
        var signOut = new WinStyle.Button("退出云账号", () => c.DisconnectCommand.Execute(null), WinStyle.ButtonKind.Secondary);

        var card = Card(
            SettingRow("账号", "退出仅撤销本机登录并停止同步，本地连接与凭据保留。", signOut, titleLarge: true));

        GateByState(c, card, s => s == CloudSyncUiState.Ready);
        return card;
    }

    private static NSView CloudDangerCard(CloudSyncViewModel c)
    {
        var phrase = TextInput(c.DangerPhrase, v => c.DangerPhrase = v, width: 220, placeholder: "输入“清除”以启用按钮");
        Binder.Text(phrase, c, nameof(c.DangerPhrase), () => c.DangerPhrase);

        var wipe = new WinStyle.Button("清除此设备云数据", () => c.DisconnectAndWipeCommand.Execute(null), WinStyle.ButtonKind.Danger);
        var restore = new WinStyle.Button("清空本机数据并从云端恢复", () => c.RestoreFromCloudCommand.Execute(null), WinStyle.ButtonKind.Danger);

        void SyncStates()
        {
            wipe.Enabled = c.DisconnectAndWipeCommand.CanExecute(null);
            restore.Enabled = c.RestoreFromCloudCommand.CanExecute(null);
        }
        SyncStates();
        Binder.On(c, nameof(c.DangerArmed), SyncStates);
        Binder.On(c, nameof(c.State), SyncStates);
        Binder.On(c, nameof(c.IsBusy), SyncStates);

        var collapsible = new CollapsibleSection("危险操作（清除数据）", danger: true,
            CaptionLabel("以下操作会删除数据且不可恢复。为避免误点，请先在下方输入“清除”以启用按钮。"),
            phrase,
            Hairline(),
            SettingRow("清除此设备云数据", "退出登录，并清掉本机的同步状态与 Vault 密钥缓存；本地连接与凭据保留。", wipe),
            Hairline(),
            SettingRow("清空本机数据并以云端为准", "删除本机全部连接、凭据、分组、标签与密码，然后从云端重新拉取一份。", restore));

        GateByState(c, collapsible, s => s == CloudSyncUiState.Ready);
        return collapsible;
    }

    // ═══════════════════════════════════════════════════════════
    //  8. 数据与备份（对齐 Windows 两列均衡卡片网格）
    // ═══════════════════════════════════════════════════════════

    private NSView BuildData()
    {
        // 左上：连接数据
        var connCard = Card(
            CardHeader("连接数据", "Id.ConnectionData", "tray.and.arrow.down"),
            LinkRow(IdentityOrSymbol("Id.ConnectionData", "doc.text"), "导入连接 CSV",
                "从 CSV 文件导入连接，快速批量添加服务器。",
                () => _ = _vm.ImportConnectionsCsvCommand.ExecuteAsync(null)),
            LinkRow(DeviceOrSymbol("Ssh", "terminal"), "导入 SSH 配置",
                "从 ~/.ssh/config 导入主机和一级跳转（ProxyJump）。",
                () => _ = _vm.ImportSshConfigCommand.ExecuteAsync(null)),
            LinkRow(DeviceOrSymbol("Rdp", "display"), "导入 .rdp 文件",
                "导入远程桌面连接文件中的计算机、网关和常用选项，不读取密码。",
                () => _ = _vm.ImportRdpFileCommand.ExecuteAsync(null)),
            Hairline(),
            LinkRow(IdentityOrSymbol("Id.ConnectionData", "square.and.arrow.up"), "导出连接 CSV",
                "将现有连接导出为 CSV 文件，便于备份或迁移。不含任何密码。",
                () => _ = _vm.ExportConnectionsCsvCommand.ExecuteAsync(null)));

        // 右上：凭据备份
        var credCard = Card(
            CardHeader("凭据备份", "Id.CredentialBackup", "key.fill"),
            LinkRow(IdentityOrSymbol("Id.CredentialBackup", "arrow.down.doc"), "导入 .rfbackup",
                "从 .rfbackup 加密文件导入凭据，恢复保存的登录信息。",
                () => _ = _vm.ImportCredentialsCommand.ExecuteAsync(null)),
            Hairline(),
            LinkRow(IdentityOrSymbol("Id.CredentialBackup", "lock.doc"), "导出 .rfbackup",
                "将所有凭据导出为 .rfbackup 文件（PBKDF2 + AES-256-GCM 跨平台加密）。",
                () => _ = _vm.ExportCredentialsCommand.ExecuteAsync(null)));

        // 左下：应用数据
        var logLevelPopup = Popup(
            _vm.LogLevelOptions.Select(o => o.Label),
            Math.Max(0, _vm.LogLevelOptions.ToList().FindIndex(o => o.Value == _vm.SelectedLogLevel.Value)),
            i => _vm.SelectedLogLevel = _vm.LogLevelOptions[i],
            width: 112);

        var backupBtn = new WinStyle.Button("立即备份", () => _ = _vm.BackupDataCommand.ExecuteAsync(null), WinStyle.ButtonKind.Secondary, compact: true);
        var clearHistBtn = new WinStyle.Button("清理历史", () => _ = _vm.ClearHistoryCommand.ExecuteAsync(null), WinStyle.ButtonKind.Danger, compact: true);

        var appDataCard = Card(
            CardHeader("应用数据", "Id.AppData", "externaldrive"),
            LinkRow(IdentityOrSymbol("Id.Folder", "folder"), "数据存储位置", _vm.DataDirectory,
                () => _vm.OpenDataDirectoryCommand.Execute(null), monoSub: true),
            Hairline(),
            LinkRow(IdentityOrSymbol("Id.ConnectionData", "doc.plaintext"), "打开日志目录",
                "在访达（Finder）中打开运行日志目录。",
                () => _vm.OpenLogDirectoryCommand.Execute(null)),
            Hairline(),
            IconActionRow(IdentityOrSymbol("Id.Info", "info.circle"), "日志级别",
                "默认“信息”。排查连接问题时切到“调试”，立即生效；日志始终不含密码与密钥。",
                logLevelPopup),
            Hairline(),
            IconActionRow(IdentityOrSymbol("Id.AppData", "externaldrive.badge.plus"), "备份数据",
                "把连接数据库、加密保险库与设置复制到指定目录。",
                backupBtn),
            Hairline(),
            IconActionRow(IdentityOrSymbol("Id.History", "clock.arrow.circlepath"), "清理连接历史",
                "删除不再需要的历史记录，释放空间。不影响连接与凭据。",
                clearHistBtn));

        // 右下：数据安全提示（BgSubtle 柔和信息卡，准确说明 macOS 加密保险库机制）
        var safetyCard = new SubtleBox(cornerRadius: 10);
        var safetyCol = VStack(14,
            VStack(5,
                CardHeader("数据安全提示", "Id.DataSafety", "checkmark.shield"),
                CaptionLabel("默认本地优先存储：未登录云同步时，所有连接与凭据仅保存在本机，不会上传到任何服务器；启用云同步后全程端到端加密。")),
            Hairline(),
            VStack(5,
                CardHeader("加密保护", "Id.Encryption", "lock.fill"),
                CaptionLabel("密码与 SSH 私钥使用 AES-256-GCM 单独加密存放于本机 vault.mac.enc，并与连接数据库隔离；.rfbackup 备份文件采用 PBKDF2-HMAC-SHA256（600,000 次）+ AES-256-GCM 加密，与 Windows 版互通。")));
        safetyCard.AddSubview(safetyCol);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            safetyCol.LeadingAnchor.ConstraintEqualTo(safetyCard.LeadingAnchor, 22),
            safetyCol.TrailingAnchor.ConstraintEqualTo(safetyCard.TrailingAnchor, -22),
            safetyCol.TopAnchor.ConstraintEqualTo(safetyCard.TopAnchor, 20),
            safetyCol.BottomAnchor.ConstraintEqualTo(safetyCard.BottomAnchor, -20),
        });

        var row1 = TwoColGrid(connCard, credCard);
        var row2 = TwoColGrid(appDataCard, safetyCard);

        return Page(row1, row2, ImportMessagesPanel());
    }

    private NSView ImportMessagesPanel()
    {
        var list = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 4,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var card = Card(CardHeader("导入提示", "Id.Info", "exclamationmark.triangle"), list);

        void Sync()
        {
            foreach (var v in list.ArrangedSubviews.ToArray())
            {
                list.RemoveArrangedSubview(v);
                v.RemoveFromSuperview();
            }

            foreach (var msg in _vm.ImportMessages)
            {
                var lbl = CaptionLabel("· " + msg);
                list.AddArrangedSubview(lbl);
            }

            card.Hidden = !_vm.HasMessages;
        }

        Sync();
        var importSyncQueued = 0;
        _vm.ImportMessages.CollectionChanged += (_, _) =>
        {
            if (System.Threading.Interlocked.Exchange(ref importSyncQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref importSyncQueued, 0);
                Sync();
            });
        };
        Binder.On(_vm, nameof(SettingsPageViewModel.HasMessages), Sync);
        return card;
    }

    // ═══════════════════════════════════════════════════════════
    //  9. 关于（嵌入 AboutPaneView，与 Windows 设置页内含「关于」对齐）
    // ═══════════════════════════════════════════════════════════

    private NSView BuildAbout()
    {
        if (_updateVm is not null)
        {
            return new AboutPaneView(_updateVm, embeddedInSettings: true);
        }

        var appVer = NSBundle.MainBundle.InfoDictionary?["CFBundleShortVersionString"]?.ToString() ?? _vm.AppVersion;
        return Page(Card(
            CardHeader("关于 RemoteFlow", "Id.Info", "info.circle"),
            BodyLabel($"RemoteFlow v{appVer}（macOS 原生版）", semibold: true),
            CaptionLabel("统一远程连接工作台 · RDP / SSH / VNC / 高速画面 / P2P 直连。")));
    }

    // ═══════════════════════════════════════════════════════════
    //  统一设计系统原语（对齐 Windows Controls.Base.xaml）
    // ═══════════════════════════════════════════════════════════

    private const int PageHInset = 28;

    private static NSView Page(params NSView[] items)
    {
        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 16,
            DetachesHiddenViews = true,
            EdgeInsets = new NSEdgeInsets(18, PageHInset, 28, PageHInset),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        foreach (var item in items)
        {
            stack.AddArrangedSubview(item);
            item.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor, 1, -(PageHInset * 2)).Active = true;
        }

        var flipped = new FlippedView { TranslatesAutoresizingMaskIntoConstraints = false };
        flipped.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.TopAnchor.ConstraintEqualTo(flipped.TopAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(flipped.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(flipped.TrailingAnchor),
            stack.BottomAnchor.ConstraintEqualTo(flipped.BottomAnchor),
        });

        // 用 ViewportScrollHost 在 Layout() 里同步常量宽度约束到 flipped：
        // 1) 卡片始终 100% 铺满当前窗口宽度，随窗口缩放实时自适应，绝不出现右侧大块空白或文字挤压；
        // 2) 常量宽度约束不向父级 NSWindow 反向传递，绝不会推大或拉小主窗口。
        return new ViewportScrollHost(flipped);
    }

    private sealed class ViewportScrollHost : NSView
    {
        private readonly NSScrollView _scroll;
        private readonly NSLayoutConstraint _docWidth;
        private nfloat _lastWidth;

        public ViewportScrollHost(NSView documentView)
        {
            TranslatesAutoresizingMaskIntoConstraints = false;
            SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);

            _scroll = new NSScrollView
            {
                DocumentView = documentView,
                DrawsBackground = false,
                HasVerticalScroller = true,
                HasHorizontalScroller = false,
                AutohidesScrollers = true,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _scroll.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            _scroll.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);

            AddSubview(_scroll);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _scroll.TopAnchor.ConstraintEqualTo(TopAnchor),
                _scroll.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                _scroll.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                _scroll.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            });

            _docWidth = documentView.WidthAnchor.ConstraintEqualTo(760);
            _docWidth.Active = true;
        }

        public override void Layout()
        {
            base.Layout();
            var w = _scroll.ContentView.Bounds.Width;
            if (w < 320) w = Bounds.Width;
            if (w >= 320 && Math.Abs((double)(w - _lastWidth)) > 0.5)
            {
                _lastWidth = w;
                _docWidth.Constant = w;
                _scroll.DocumentView?.NeedsLayout = true;
            }
        }
    }

    private static NSView Card(params NSView[] content)
    {
        var box = new WinStyle.Card();
        var col = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 10,
            DetachesHiddenViews = true,
            EdgeInsets = new NSEdgeInsets(20, 24, 20, 24),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        col.SetHuggingPriority(999, NSLayoutConstraintOrientation.Vertical);
        col.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Vertical);
        foreach (var c in content)
        {
            col.AddArrangedSubview(c);
            // 横向按钮组 / 复选框行 / 输入组保持紧凑左对齐，不强行拉宽到整张卡片（否则子项会被扯到两端）。
            if (c is not NSStackView { Orientation: NSUserInterfaceLayoutOrientation.Horizontal })
            {
                c.WidthAnchor.ConstraintEqualTo(col.WidthAnchor, 1, -48).Active = true;
            }
        }

        box.AddSubview(col);
        var snugBottom = col.BottomAnchor.ConstraintEqualTo(box.BottomAnchor);
        snugBottom.Priority = 200;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            col.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor),
            col.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor),
            col.TopAnchor.ConstraintEqualTo(box.TopAnchor),
            // LessThanOrEqualTo + 低优先级 EqualTo：单列卡片自然紧贴，两列等高网格里较短卡片内容顶对齐紧致排布。
            col.BottomAnchor.ConstraintLessThanOrEqualTo(box.BottomAnchor),
            snugBottom,
        });
        return box;
    }

    private static NSView CardHeader(string title, string identityKey, string fallbackSymbol)
    {
        var icon = IdentityOrSymbol(identityKey, fallbackSymbol, size: 20);
        var label = new ThemeTextField(title, 15, NSFontWeight.Semibold, TextTone.Primary);
        label.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        label.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        var row = HStack(10, icon, label);
        row.EdgeInsets = new NSEdgeInsets(0, 0, 4, 0);

        // 用左对齐包装层包裹 HStack，防止 Card() 把外层撑宽到整卡宽度时把图标和标题拉到卡片两端。
        var wrap = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        wrap.AddSubview(row);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            row.LeadingAnchor.ConstraintEqualTo(wrap.LeadingAnchor),
            row.TrailingAnchor.ConstraintLessThanOrEqualTo(wrap.TrailingAnchor),
            row.TopAnchor.ConstraintEqualTo(wrap.TopAnchor),
            row.BottomAnchor.ConstraintEqualTo(wrap.BottomAnchor),
        });
        return wrap;
    }

    private static NSView SectionHeader(string title)
    {
        var label = new ThemeTextField(title, 12, NSFontWeight.Semibold, TextTone.Primary);
        var wrap = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        wrap.AddSubview(label);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            label.LeadingAnchor.ConstraintEqualTo(wrap.LeadingAnchor),
            label.TrailingAnchor.ConstraintLessThanOrEqualTo(wrap.TrailingAnchor),
            label.TopAnchor.ConstraintEqualTo(wrap.TopAnchor, 2),
            label.BottomAnchor.ConstraintEqualTo(wrap.BottomAnchor, -2),
        });
        return wrap;
    }

    private static NSView SettingRow(string title, string? description, NSView rightControl, bool titleLarge = false)
    {
        var descView = string.IsNullOrWhiteSpace(description) ? null : CaptionLabel(description);
        return SettingRow(title, descView, rightControl, titleLarge);
    }

    private static NSView SettingRow(string title, NSView? descriptionView, NSView rightControl, bool titleLarge = false)
    {
        var titleLbl = new ThemeTextField(
            title,
            titleLarge ? 15 : 13,
            titleLarge ? NSFontWeight.Semibold : NSFontWeight.Medium,
            TextTone.Primary);
        titleLbl.LineBreakMode = NSLineBreakMode.ByWordWrapping;

        NSView left;
        if (descriptionView is null)
        {
            left = titleLbl;
        }
        else
        {
            var stack = VStack(3, titleLbl, descriptionView);
            stack.SetHuggingPriority(1, NSLayoutConstraintOrientation.Horizontal);
            titleLbl.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor).Active = true;
            var fillW = descriptionView.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor);
            fillW.Priority = 500;
            fillW.Active = true;
            var maxW = descriptionView.WidthAnchor.ConstraintLessThanOrEqualTo(580);
            maxW.Priority = 750;
            maxW.Active = true;
            left = stack;
        }

        return SplitRow(left, rightControl);
    }

    /// <summary>左右分栏：<paramref name="flexLeft"/> 为 true 时左侧严格撑满剩余宽度（避免副文案被压成单字折行）；右侧控件贴齐右缘、不被挤压。</summary>
    private static NSView SplitRow(NSView left, NSView right, bool flexLeft = true)
    {
        left.TranslatesAutoresizingMaskIntoConstraints = false;
        right.TranslatesAutoresizingMaskIntoConstraints = false;
        left.SetContentHuggingPriorityForOrientation(flexLeft ? 1 : 250, NSLayoutConstraintOrientation.Horizontal);
        left.SetContentCompressionResistancePriority(150, NSLayoutConstraintOrientation.Horizontal);
        if (left is NSStackView leftStack)
        {
            leftStack.SetHuggingPriority(flexLeft ? 1 : 250, NSLayoutConstraintOrientation.Horizontal);
        }

        right.SetContentHuggingPriorityForOrientation(950, NSLayoutConstraintOrientation.Horizontal);
        right.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        if (right is NSStackView rightStack)
        {
            rightStack.SetHuggingPriority(950, NSLayoutConstraintOrientation.Horizontal);
        }

        var row = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        row.AddSubview(left);
        row.AddSubview(right);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            left.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor),
            left.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            left.TopAnchor.ConstraintGreaterThanOrEqualTo(row.TopAnchor, 2),
            left.BottomAnchor.ConstraintLessThanOrEqualTo(row.BottomAnchor, -2),
            flexLeft
                ? left.TrailingAnchor.ConstraintEqualTo(right.LeadingAnchor, -20)
                : left.TrailingAnchor.ConstraintLessThanOrEqualTo(right.LeadingAnchor, -16),

            right.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor),
            right.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            right.TopAnchor.ConstraintGreaterThanOrEqualTo(row.TopAnchor, 2),
            right.BottomAnchor.ConstraintLessThanOrEqualTo(row.BottomAnchor, -2),

            row.HeightAnchor.ConstraintGreaterThanOrEqualTo(32),
        });
        return row;
    }

    private static NSView TwoColGrid(NSView left, NSView right)
    {
        var row = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        row.AddSubview(left);
        row.AddSubview(right);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            left.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor),
            left.TopAnchor.ConstraintEqualTo(row.TopAnchor),
            left.BottomAnchor.ConstraintEqualTo(row.BottomAnchor),

            right.LeadingAnchor.ConstraintEqualTo(left.TrailingAnchor, 18),
            right.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor),
            right.TopAnchor.ConstraintEqualTo(row.TopAnchor),
            right.BottomAnchor.ConstraintEqualTo(row.BottomAnchor),
            right.WidthAnchor.ConstraintEqualTo(left.WidthAnchor),
        });
        return row;
    }

    private static NSView LinkRow(NSView icon, string title, string subtitle, Action onClick, bool monoSub = false)
        => new ClickableLinkRow(icon, title, subtitle, onClick, monoSub);

    private static NSView IconActionRow(NSView icon, string title, string subtitle, NSView trailing)
    {
        var tile = IconTile(icon);
        var titleLbl = BodyLabel(title, semibold: true);
        var subLbl = CaptionLabel(subtitle);
        var textCol = VStack(2, titleLbl, subLbl);
        textCol.SetHuggingPriority(1, NSLayoutConstraintOrientation.Horizontal);
        textCol.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        textCol.SetContentCompressionResistancePriority(150, NSLayoutConstraintOrientation.Horizontal);
        titleLbl.WidthAnchor.ConstraintEqualTo(textCol.WidthAnchor).Active = true;
        subLbl.WidthAnchor.ConstraintEqualTo(textCol.WidthAnchor).Active = true;

        trailing.TranslatesAutoresizingMaskIntoConstraints = false;
        trailing.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        trailing.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);

        var row = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        row.AddSubview(tile);
        row.AddSubview(textCol);
        row.AddSubview(trailing);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            tile.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor),
            tile.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),

            textCol.LeadingAnchor.ConstraintEqualTo(tile.TrailingAnchor, 12),
            textCol.TrailingAnchor.ConstraintEqualTo(trailing.LeadingAnchor, -14),
            textCol.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            textCol.TopAnchor.ConstraintGreaterThanOrEqualTo(row.TopAnchor, 4),
            textCol.BottomAnchor.ConstraintLessThanOrEqualTo(row.BottomAnchor, -4),

            trailing.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor),
            trailing.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),

            row.HeightAnchor.ConstraintGreaterThanOrEqualTo(42),
        });
        return row;
    }

    private static NSView IconTile(NSView icon)
    {
        var box = new SubtleBox(cornerRadius: 8);
        box.WidthAnchor.ConstraintEqualTo(34).Active = true;
        box.HeightAnchor.ConstraintEqualTo(34).Active = true;
        box.AddSubview(icon);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            icon.CenterXAnchor.ConstraintEqualTo(box.CenterXAnchor),
            icon.CenterYAnchor.ConstraintEqualTo(box.CenterYAnchor),
        });
        return box;
    }

    private static NSView SubtleBanner(NSView? leading, NSView body)
    {
        var box = new SubtleBox(cornerRadius: 8);
        body.TranslatesAutoresizingMaskIntoConstraints = false;
        body.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        body.SetContentCompressionResistancePriority(150, NSLayoutConstraintOrientation.Horizontal);
        if (body is NSStackView bodyStack) bodyStack.SetHuggingPriority(1, NSLayoutConstraintOrientation.Horizontal);

        if (leading is not null)
        {
            leading.TranslatesAutoresizingMaskIntoConstraints = false;
            leading.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
            leading.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
            box.AddSubview(leading);
            box.AddSubview(body);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                leading.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor, 12),
                leading.CenterYAnchor.ConstraintEqualTo(box.CenterYAnchor),
                body.LeadingAnchor.ConstraintEqualTo(leading.TrailingAnchor, 9),
                body.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor, -12),
                body.TopAnchor.ConstraintEqualTo(box.TopAnchor, 9),
                body.BottomAnchor.ConstraintEqualTo(box.BottomAnchor, -9),
            });
        }
        else
        {
            box.AddSubview(body);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                body.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor, 12),
                body.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor, -12),
                body.TopAnchor.ConstraintEqualTo(box.TopAnchor, 9),
                body.BottomAnchor.ConstraintEqualTo(box.BottomAnchor, -9),
            });
        }
        return box;
    }

    private static NSView SubtlePill(string text, bool mono = false)
    {
        var box = new SubtleBox(cornerRadius: 5);
        box.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        box.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        var lbl = mono ? MonoLabel(text, 10.5f, primary: false) : InlineCaption(text);
        lbl.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        lbl.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        box.AddSubview(lbl);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            lbl.LeadingAnchor.ConstraintEqualTo(box.LeadingAnchor, 8),
            lbl.TrailingAnchor.ConstraintEqualTo(box.TrailingAnchor, -8),
            lbl.TopAnchor.ConstraintEqualTo(box.TopAnchor, 3),
            lbl.BottomAnchor.ConstraintEqualTo(box.BottomAnchor, -3),
        });
        return box;
    }

    private static NSImageView IdentityOrSymbol(string identityKey, string fallbackSymbol, int size = 22)
    {
        NSImageView iv;
        if (IdentityIconCatalog.Get(identityKey) is { } img)
        {
            iv = new NSImageView
            {
                Image = img,
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
        }
        else
        {
            iv = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(fallbackSymbol, null),
                ContentTintColor = NSColor.ControlAccent,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(size - 4, NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
        }
        iv.WidthAnchor.ConstraintEqualTo(size).Active = true;
        iv.HeightAnchor.ConstraintEqualTo(size).Active = true;
        return iv;
    }

    private static NSImageView DeviceOrSymbol(string deviceKey, string fallbackSymbol, int size = 22)
    {
        var path = NSBundle.MainBundle.PathForResource(deviceKey, "png", "DeviceIcons");
        if (path is not null && new NSImage(path) is { } img)
        {
            var iv = new NSImageView
            {
                Image = img,
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            iv.WidthAnchor.ConstraintEqualTo(size).Active = true;
            iv.HeightAnchor.ConstraintEqualTo(size).Active = true;
            return iv;
        }
        return IdentityOrSymbol(deviceKey, fallbackSymbol, size);
    }

    private static NSSwitch Toggle(bool initial, Action<bool> onChange)
    {
        var sw = new NSSwitch
        {
            State = initial ? (nint)1 : (nint)0,
            ControlSize = NSControlSize.Small,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        sw.Activated += (_, _) => onChange(sw.State != 0);
        return sw;
    }

    private static NSButton Check(string title, bool initial, Action<bool> onChange)
    {
        var b = new NSButton { Title = title, TranslatesAutoresizingMaskIntoConstraints = false };
        b.SetButtonType(NSButtonType.Switch);
        b.State = initial ? NSCellStateValue.On : NSCellStateValue.Off;
        b.Activated += (_, _) => onChange(b.State == NSCellStateValue.On);
        return b;
    }

    private static NSPopUpButton Popup(IEnumerable<string> items, int selected, Action<int> onSelect, int width = 220)
    {
        var p = new NSPopUpButton(new CGRect(0, 0, width, 26), pullsDown: false)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        p.WidthAnchor.ConstraintEqualTo(width).Active = true;
        foreach (var i in items) p.AddItem(i);
        if (selected >= 0 && selected < p.Items().Length) p.SelectItem(selected);
        p.Activated += (_, _) => onSelect((int)p.IndexOfSelectedItem);
        return p;
    }

    private static NSTextField IntInput(int value, Action<int> onChange, int width = 120)
    {
        var f = new NSTextField
        {
            StringValue = value.ToString(),
            Alignment = NSTextAlignment.Right,
            Bordered = true,
            Bezeled = true,
            BezelStyle = NSTextFieldBezelStyle.Rounded,
            Font = NSFont.SystemFontOfSize(13),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        f.WidthAnchor.ConstraintEqualTo(width).Active = true;
        f.Changed += (_, _) =>
        {
            if (int.TryParse(f.StringValue.Trim(), out var v) && v >= 0) onChange(v);
        };
        return f;
    }

    private static NSTextField TextInput(string value, Action<string> onChange, int width = 240, string? placeholder = null)
    {
        var f = new NSTextField
        {
            StringValue = value ?? string.Empty,
            PlaceholderString = placeholder ?? string.Empty,
            Bordered = true,
            Bezeled = true,
            BezelStyle = NSTextFieldBezelStyle.Rounded,
            Font = NSFont.SystemFontOfSize(13),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        f.WidthAnchor.ConstraintEqualTo(width).Active = true;
        f.Changed += (_, _) => onChange(f.StringValue);
        return f;
    }

    private static NSSecureTextField SecureInput(Action<string> onChange, int width = 240, string? placeholder = null)
    {
        var f = new NSSecureTextField
        {
            PlaceholderString = placeholder ?? string.Empty,
            Bordered = true,
            Bezeled = true,
            BezelStyle = NSTextFieldBezelStyle.Rounded,
            Font = NSFont.SystemFontOfSize(13),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        f.WidthAnchor.ConstraintEqualTo(width).Active = true;
        f.Changed += (_, _) => onChange(f.StringValue);
        return f;
    }

    private static NSTextField CloudTextInput(
        CloudSyncViewModel c, string property, Func<string> getter, Action<string> setter, string placeholder)
    {
        var f = TextInput(getter(), setter, width: 420, placeholder: placeholder);
        Binder.Text(f, c, property, getter);
        return f;
    }

    private static NSSecureTextField CloudSecureInput(
        CloudSyncViewModel c, string property, Func<string> getter, Action<string> setter, string placeholder)
    {
        var f = SecureInput(setter, width: 420, placeholder: placeholder);
        Binder.Text(f, c, property, getter);
        return f;
    }

    private static void BindReturnKey(NSTextField field, Action onReturn)
    {
        field.DoCommandBySelector = (_, _, selector) =>
        {
            if (selector?.Name == "insertNewline:")
            {
                onReturn();
                return true;
            }
            return false;
        };
    }

    private static NSTextField CloudErrorLabel(CloudSyncViewModel c)
    {
        var l = StatusTextLabel(string.Empty, "Status.Danger");
        Binder.Text(l, c, nameof(c.ErrorMessage), () => c.ErrorMessage ?? string.Empty);
        Binder.On(c, nameof(c.ErrorMessage), () => l.Hidden = string.IsNullOrEmpty(c.ErrorMessage));
        return l;
    }

    private static void GateByState(CloudSyncViewModel c, NSView view, Func<CloudSyncUiState, bool> show)
        => Binder.On(c, nameof(c.State), () => SetPageItemVisible(view, show(c.State)));

    private static void GateCountByState(
        CloudSyncViewModel c, NSView view, INotifyCollectionChanged collection, Func<int> count)
    {
        void Update() => SetPageItemVisible(view, c.State == CloudSyncUiState.Ready && count() > 0);
        Update();
        c.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(c.State) || string.IsNullOrEmpty(e.PropertyName))
                NSApplication.SharedApplication.BeginInvokeOnMainThread(Update);
        };
        collection.CollectionChanged += (_, _) =>
            NSApplication.SharedApplication.BeginInvokeOnMainThread(Update);
    }

    /// <summary>
    /// NSStackView 默认 DetachesHiddenViews=true：隐藏后从父视图卸载会清掉外挂宽度约束，
    /// 再次显示时补回通栏宽度，避免云同步状态切换后卡片缩成窄条。
    /// </summary>
    private static void SetPageItemVisible(NSView view, bool visible)
    {
        var wasHidden = view.Hidden;
        view.Hidden = !visible;
        if (visible && wasHidden && view.Superview is NSStackView stack)
        {
            view.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor, 1, -(PageHInset * 2)).Active = true;
        }
    }

    private static NSView CloudRowList<TRow>(ObservableCollection<TRow> items, Func<TRow, NSView> makeRow)
    {
        var col = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        void Rebuild()
        {
            foreach (var v in col.ArrangedSubviews.ToArray())
            {
                col.RemoveArrangedSubview(v);
                v.RemoveFromSuperview();
            }
            foreach (var item in items)
            {
                var row = makeRow(item);
                col.AddArrangedSubview(row);
                row.WidthAnchor.ConstraintEqualTo(col.WidthAnchor).Active = true;
            }
        }
        Rebuild();
        var rebuildQueued = 0;
        items.CollectionChanged += (_, _) =>
        {
            if (System.Threading.Interlocked.Exchange(ref rebuildQueued, 1) != 0) return;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                System.Threading.Interlocked.Exchange(ref rebuildQueued, 0);
                Rebuild();
            });
        };
        return col;
    }

    private static NSView Hairline() => new HairlineView();

    private static NSView Gap(nfloat h)
    {
        var v = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        v.HeightAnchor.ConstraintEqualTo(h).Active = true;
        return v;
    }

    private static NSView Indent(NSView child, nfloat left, bool stretch = false)
    {
        var wrap = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        wrap.AddSubview(child);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            child.LeadingAnchor.ConstraintEqualTo(wrap.LeadingAnchor, left),
            stretch
                ? child.TrailingAnchor.ConstraintEqualTo(wrap.TrailingAnchor)
                : child.TrailingAnchor.ConstraintLessThanOrEqualTo(wrap.TrailingAnchor),
            child.TopAnchor.ConstraintEqualTo(wrap.TopAnchor),
            child.BottomAnchor.ConstraintEqualTo(wrap.BottomAnchor),
        });
        return wrap;
    }

    private static NSStackView HStack(nfloat spacing, params NSView[] views)
    {
        var s = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = spacing,
            DetachesHiddenViews = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        // 关键：必须调用 NSStackView 专属 SetHuggingPriority，否则 HStack 会拉宽内部按钮或留出大块空白。
        s.SetHuggingPriority(950, NSLayoutConstraintOrientation.Horizontal);
        foreach (var v in views) s.AddArrangedSubview(v);
        return s;
    }

    private static NSStackView VStack(nfloat spacing, params NSView[] views)
    {
        var s = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = spacing,
            DetachesHiddenViews = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        foreach (var v in views) s.AddArrangedSubview(v);
        return s;
    }

    private static NSTextField IntroLabel(string text)
        => new ThemeTextField(text, 12.5f, NSFontWeight.Regular, TextTone.Secondary)
        {
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MaximumNumberOfLines = 0,
        };

    private static NSTextField BodyLabel(string text, bool semibold = false)
        => new ThemeTextField(text, 13, semibold ? NSFontWeight.Semibold : NSFontWeight.Regular, TextTone.Primary);

    private static NSTextField CaptionLabel(string text)
        => new ThemeTextField(text, 11.5f, NSFontWeight.Regular, TextTone.Secondary)
        {
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MaximumNumberOfLines = 0,
        };

    private static NSTextField InlineCaption(string text)
    {
        var f = new ThemeTextField(text, 11.5f, NSFontWeight.Regular, TextTone.Secondary)
        {
            MaximumNumberOfLines = 1,
            LineBreakMode = NSLineBreakMode.Clipping,
        };
        f.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        f.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        return f;
    }

    private static NSTextField InlineBody(string text, bool semibold = false)
    {
        var f = new ThemeTextField(text, 13, semibold ? NSFontWeight.Semibold : NSFontWeight.Regular, TextTone.Primary)
        {
            MaximumNumberOfLines = 1,
            LineBreakMode = NSLineBreakMode.Clipping,
        };
        f.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
        f.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
        return f;
    }

    private static NSTextField AccentLabel(string text)
        => new ThemeTextField(text, 11.5f, NSFontWeight.Medium, TextTone.Accent);

    private static NSTextField StatusTextLabel(string text, string brushKey)
        => new StatusKeyTextField(text, brushKey);

    private static NSTextField MonoLabel(string text, nfloat size, bool primary)
        => new ThemeTextField(text, size, NSFontWeight.Regular, primary ? TextTone.Primary : TextTone.Secondary, mono: true);

    private static string WindowSizeLabel(WindowSizePreset preset) => preset switch
    {
        WindowSizePreset.Large => "大",
        WindowSizePreset.Medium => "中",
        WindowSizePreset.Compact => "小",
        _ => "跟随屏幕",
    };

    private static NSFont ResolveTerminalFont(string? family, int size)
    {
        nfloat pt = size > 0 ? size : 13;
        foreach (var raw in (family ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = raw.Trim().Trim('\'', '"').Trim();
            if (name.Length > 0 && NSFont.FromFontName(name, pt) is { } f) return f;
        }
        return NSFont.MonospacedSystemFont(pt, NSFontWeight.Regular);
    }

    private static NSColor ColorFromHex(string? hex)
    {
        var h = (hex ?? string.Empty).Trim().TrimStart('#');
        if ((h.Length == 6 || h.Length == 8)
            && uint.TryParse(h, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var v))
        {
            var (r, g, b, a) = h.Length == 8
                ? ((v >> 24) & 0xFF, (v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF)
                : ((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF, 0xFFu);
            return NSColor.FromSrgb(r / 255f, g / 255f, b / 255f, a / 255f);
        }
        return NSColor.Black;
    }

    // ═══════════════════════════════════════════════════════════
    //  自定义响应式组件
    // ═══════════════════════════════════════════════════════════

    private enum TextTone { Primary, Secondary, Tertiary, Accent }

    private sealed class ThemeTextField : NSTextField
    {
        private readonly TextTone _tone;

        public ThemeTextField(string text, nfloat size, nfloat weight, TextTone tone, bool mono = false)
        {
            _tone = tone;
            StringValue = text;
            Bordered = false;
            Editable = false;
            Selectable = false;
            DrawsBackground = false;
            Font = mono ? NSFont.MonospacedSystemFont(size, weight) : NSFont.SystemFontOfSize(size, weight);
            TranslatesAutoresizingMaskIntoConstraints = false;
            SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            TextColor = _tone switch
            {
                TextTone.Primary => Palette.TextPrimary(this),
                TextTone.Tertiary => Palette.TextTertiary(this),
                TextTone.Accent => Palette.BrandDefault(this),
                _ => Palette.TextSecondary(this),
            };
        });
    }

    private sealed class StatusKeyTextField : NSTextField
    {
        private readonly string _brushKey;

        public StatusKeyTextField(string text, string brushKey)
        {
            _brushKey = brushKey;
            StringValue = text;
            Bordered = false; Editable = false; Selectable = false; DrawsBackground = false;
            Font = NSFont.SystemFontOfSize(11.5f);
            LineBreakMode = NSLineBreakMode.ByWordWrapping;
            MaximumNumberOfLines = 0;
            TranslatesAutoresizingMaskIntoConstraints = false;
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
            TextColor = Palette.StatusByKey(this, _brushKey));
    }

    private sealed class HairlineView : NSView
    {
        public HairlineView()
        {
            WantsLayer = true;
            TranslatesAutoresizingMaskIntoConstraints = false;
            HeightAnchor.ConstraintEqualTo(1).Active = true;
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
            Layer!.BackgroundColor = Palette.StrokeSubtle(this).CGColor);
    }

    private sealed class SubtleBox : NSView
    {
        public SubtleBox(int cornerRadius = 8)
        {
            WantsLayer = true;
            TranslatesAutoresizingMaskIntoConstraints = false;
            Layer!.CornerRadius = cornerRadius;
            Layer.BorderWidth = 1;
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = Palette.BgSubtle(this).CGColor;
            Layer.BorderColor = Palette.StrokeSubtle(this).CGColor;
        });
    }

    private sealed class StatusDot : NSView
    {
        private readonly Func<string> _keyGetter;

        public StatusDot(Func<string> keyGetter, int size = 10)
        {
            _keyGetter = keyGetter;
            WantsLayer = true;
            TranslatesAutoresizingMaskIntoConstraints = false;
            Layer!.CornerRadius = size / 2f;
            WidthAnchor.ConstraintEqualTo(size).Active = true;
            HeightAnchor.ConstraintEqualTo(size).Active = true;
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        public void Refresh() => Palette.With(this, () =>
            Layer!.BackgroundColor = Palette.StatusByKey(this, _keyGetter()).CGColor);
    }

    /// <summary>对齐 Windows <c>Settings.Tab</c>：悬停微高亮圆角底 + 选中态品牌色文字与 2pt 下划线。</summary>
    private sealed class TabButton : NSView
    {
        private readonly NSView _pill = new() { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false };
        private readonly NSTextField _label;
        private readonly NSView _indicator = new() { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false };
        private readonly Action _onClick;
        private bool _active;
        private bool _hovering;
        private NSTrackingArea? _tracking;

        public TabButton(string title, Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            _pill.Layer!.CornerRadius = 6;
            _indicator.Layer!.CornerRadius = 1;

            _label = new NSTextField
            {
                StringValue = title,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(13),
                MaximumNumberOfLines = 1,
                LineBreakMode = NSLineBreakMode.Clipping,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _label.SetContentHuggingPriorityForOrientation(1000, NSLayoutConstraintOrientation.Horizontal);
            _label.SetContentCompressionResistancePriority(1000, NSLayoutConstraintOrientation.Horizontal);

            _pill.AddSubview(_label);
            AddSubview(_pill);
            AddSubview(_indicator);

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _label.LeadingAnchor.ConstraintEqualTo(_pill.LeadingAnchor, 8),
                _label.TrailingAnchor.ConstraintEqualTo(_pill.TrailingAnchor, -8),
                _label.TopAnchor.ConstraintEqualTo(_pill.TopAnchor, 6),
                _label.BottomAnchor.ConstraintEqualTo(_pill.BottomAnchor, -6),

                _pill.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                _pill.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                _pill.TopAnchor.ConstraintEqualTo(TopAnchor),

                _indicator.TopAnchor.ConstraintEqualTo(_pill.BottomAnchor, 3),
                _indicator.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 8),
                _indicator.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -8),
                _indicator.HeightAnchor.ConstraintEqualTo(2),
                _indicator.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            });

            Restyle();
        }

        public void SetActive(bool active)
        {
            _active = active;
            Restyle();
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hovering = true; Restyle(); }
        public override void MouseExited(NSEvent theEvent) { _hovering = false; Restyle(); }
        public override void MouseDown(NSEvent theEvent) => _onClick();
        public override void ResetCursorRects() => AddCursorRect(Bounds, NSCursor.PointingHandCursor);

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Restyle();
        }

        private void Restyle() => Palette.With(this, () =>
        {
            _pill.Layer!.BackgroundColor = (_hovering ? Palette.BgHover(this) : NSColor.Clear).CGColor;
            _label.TextColor = _active ? Palette.BrandDefault(this) : Palette.TextSecondary(this);
            _label.Font = NSFont.SystemFontOfSize(13, _active ? NSFontWeight.Semibold : NSFontWeight.Regular);
            _indicator.Layer!.BackgroundColor = (_active ? Palette.BrandDefault(this) : NSColor.Clear).CGColor;
        });
    }

    /// <summary>对齐 Windows <c>Segment</c> 胶囊分段控件：带可选图标，选中态品牌浅底 + 品牌边框。</summary>
    private sealed class SegmentGroup : NSView
    {
        private readonly List<SegmentItem> _items = new();

        public SegmentGroup((string Label, string? Symbol)[] options, int initialIndex, Action<int> onSelect)
        {
            TranslatesAutoresizingMaskIntoConstraints = false;
            SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
            SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);

            var stack = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 6,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            stack.SetHuggingPriority(999, NSLayoutConstraintOrientation.Horizontal);

            for (var i = 0; i < options.Length; i++)
            {
                var idx = i;
                var item = new SegmentItem(options[i].Label, options[i].Symbol, () =>
                {
                    Select(idx);
                    onSelect(idx);
                });
                _items.Add(item);
                stack.AddArrangedSubview(item);
            }

            AddSubview(stack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                stack.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                stack.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                stack.TopAnchor.ConstraintEqualTo(TopAnchor),
                stack.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            });

            Select(initialIndex);
        }

        public void Select(int index)
        {
            for (var i = 0; i < _items.Count; i++)
                _items[i].SetSelected(i == index);
        }

        private sealed class SegmentItem : NSView
        {
            private readonly NSTextField _label;
            private readonly NSImageView? _icon;
            private readonly Action _onClick;
            private bool _selected;
            private bool _hovering;
            private NSTrackingArea? _tracking;

            public SegmentItem(string text, string? symbol, Action onClick)
            {
                _onClick = onClick;
                TranslatesAutoresizingMaskIntoConstraints = false;
                WantsLayer = true;
                Layer!.CornerRadius = 6;
                Layer.BorderWidth = 1;
                SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
                SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);

                var row = new NSStackView
                {
                    Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                    Alignment = NSLayoutAttribute.CenterY,
                    Spacing = 6,
                    EdgeInsets = new NSEdgeInsets(6, 12, 6, 12),
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                row.SetHuggingPriority(999, NSLayoutConstraintOrientation.Horizontal);
                if (!string.IsNullOrEmpty(symbol))
                {
                    _icon = new NSImageView
                    {
                        Image = NSImage.GetSystemSymbol(symbol, null),
                        SymbolConfiguration = NSImageSymbolConfiguration.Create(12.5f, NSFontWeight.Medium),
                        TranslatesAutoresizingMaskIntoConstraints = false,
                    };
                    _icon.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
                    _icon.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
                    row.AddArrangedSubview(_icon);
                }
                _label = new NSTextField
                {
                    StringValue = text,
                    Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                    MaximumNumberOfLines = 1,
                    LineBreakMode = NSLineBreakMode.Clipping,
                    Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Medium),
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                _label.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
                _label.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);
                row.AddArrangedSubview(_label);

                AddSubview(row);
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    row.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                    row.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                    row.TopAnchor.ConstraintEqualTo(TopAnchor),
                    row.BottomAnchor.ConstraintEqualTo(BottomAnchor),
                });
                Refresh();
            }

            public void SetSelected(bool selected) { _selected = selected; Refresh(); }

            public override void UpdateTrackingAreas()
            {
                base.UpdateTrackingAreas();
                if (_tracking is not null) RemoveTrackingArea(_tracking);
                _tracking = new NSTrackingArea(Bounds,
                    NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
                AddTrackingArea(_tracking);
            }

            public override void MouseEntered(NSEvent theEvent) { _hovering = true; Refresh(); }
            public override void MouseExited(NSEvent theEvent) { _hovering = false; Refresh(); }
            public override void MouseUp(NSEvent theEvent)
            {
                if (Bounds.Contains(ConvertPointFromView(theEvent.LocationInWindow, null))) _onClick();
            }
            public override void ResetCursorRects() => AddCursorRect(Bounds, NSCursor.PointingHandCursor);
            public override void ViewDidChangeEffectiveAppearance() { base.ViewDidChangeEffectiveAppearance(); Refresh(); }

            private void Refresh() => Palette.With(this, () =>
            {
                if (_selected)
                {
                    Layer!.BackgroundColor = Palette.BrandSubtle(this).CGColor;
                    Layer.BorderColor = Palette.BrandDefault(this).CGColor;
                    _label.TextColor = Palette.BrandDefault(this);
                    if (_icon is not null) _icon.ContentTintColor = Palette.BrandDefault(this);
                }
                else
                {
                    Layer!.BackgroundColor = (_hovering ? Palette.BgHover(this) : Palette.BgLayer(this)).CGColor;
                    Layer.BorderColor = Palette.StrokeDefault(this).CGColor;
                    _label.TextColor = Palette.TextPrimary(this);
                    if (_icon is not null) _icon.ContentTintColor = Palette.TextSecondary(this);
                }
            });
        }
    }

    /// <summary>对齐 Windows <c>Settings.LinkRow</c>：左侧圆角图标块 + 标题/说明 + 右侧 › 箭头，整行悬停高亮可点击。</summary>
    private sealed class ClickableLinkRow : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _chevron;
        private bool _hovering;
        private NSTrackingArea? _tracking;

        public ClickableLinkRow(NSView icon, string title, string subtitle, Action onClick, bool monoSub)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 8;

            var tile = IconTile(icon);
            var titleLbl = BodyLabel(title, semibold: true);
            var subLbl = monoSub ? MonoLabel(subtitle, 11f, primary: false) : CaptionLabel(subtitle);
            if (monoSub)
            {
                subLbl.LineBreakMode = NSLineBreakMode.TruncatingMiddle;
                subLbl.MaximumNumberOfLines = 1;
                subLbl.ToolTip = subtitle;
            }
            var textCol = VStack(2, titleLbl, subLbl);
            textCol.SetHuggingPriority(1, NSLayoutConstraintOrientation.Horizontal);
            textCol.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            textCol.SetContentCompressionResistancePriority(150, NSLayoutConstraintOrientation.Horizontal);
            titleLbl.WidthAnchor.ConstraintEqualTo(textCol.WidthAnchor).Active = true;
            subLbl.WidthAnchor.ConstraintEqualTo(textCol.WidthAnchor).Active = true;

            _chevron = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("chevron.right", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _chevron.WidthAnchor.ConstraintEqualTo(14).Active = true;
            _chevron.HeightAnchor.ConstraintEqualTo(14).Active = true;
            _chevron.SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Horizontal);
            _chevron.SetContentCompressionResistancePriority(999, NSLayoutConstraintOrientation.Horizontal);

            AddSubview(tile);
            AddSubview(textCol);
            AddSubview(_chevron);
            SetContentHuggingPriorityForOrientation(999, NSLayoutConstraintOrientation.Vertical);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                tile.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 8),
                tile.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                textCol.LeadingAnchor.ConstraintEqualTo(tile.TrailingAnchor, 12),
                textCol.TrailingAnchor.ConstraintEqualTo(_chevron.LeadingAnchor, -12),
                textCol.TopAnchor.ConstraintEqualTo(TopAnchor, 10),
                textCol.BottomAnchor.ConstraintEqualTo(BottomAnchor, -10),

                _chevron.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -10),
                _chevron.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                HeightAnchor.ConstraintGreaterThanOrEqualTo(52),
            });
            Refresh();
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hovering = true; Refresh(); }
        public override void MouseExited(NSEvent theEvent) { _hovering = false; Refresh(); }
        public override void MouseUp(NSEvent theEvent)
        {
            if (Bounds.Contains(ConvertPointFromView(theEvent.LocationInWindow, null))) _onClick();
        }
        public override void ResetCursorRects() => AddCursorRect(Bounds, NSCursor.PointingHandCursor);
        public override void ViewDidChangeEffectiveAppearance() { base.ViewDidChangeEffectiveAppearance(); Refresh(); }

        private void Refresh() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = (_hovering ? Palette.BgHover(this) : NSColor.Clear).CGColor;
            _chevron.ContentTintColor = Palette.TextTertiary(this);
        });
    }

    /// <summary>折叠面板（对齐 Windows Expander）：用于「高级选项」与红框「危险操作」。</summary>
    private sealed class CollapsibleSection : NSView
    {
        private readonly bool _danger;
        private readonly NSImageView _arrow;
        private readonly NSTextField _titleLbl;
        private readonly NSView _bodyBox;
        private bool _expanded;

        private readonly NSStackView _stack;

        public CollapsibleSection(string title, bool danger, params NSView[] content)
        {
            _danger = danger;
            TranslatesAutoresizingMaskIntoConstraints = false;

            _arrow = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("chevron.right", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(11, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _arrow.WidthAnchor.ConstraintEqualTo(12).Active = true;
            _arrow.HeightAnchor.ConstraintEqualTo(12).Active = true;

            _titleLbl = new NSTextField
            {
                StringValue = title,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12.5f, danger ? NSFontWeight.Semibold : NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            var headerBtn = new ClickHost(() => ToggleExpand());
            var headerRow = HStack(6, _arrow, _titleLbl);
            headerBtn.AddSubview(headerRow);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                headerRow.LeadingAnchor.ConstraintEqualTo(headerBtn.LeadingAnchor, 2),
                headerRow.TrailingAnchor.ConstraintLessThanOrEqualTo(headerBtn.TrailingAnchor),
                headerRow.TopAnchor.ConstraintEqualTo(headerBtn.TopAnchor, 4),
                headerRow.BottomAnchor.ConstraintEqualTo(headerBtn.BottomAnchor, -4),
            });

            _bodyBox = new NSView { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false, Hidden = true };
            _bodyBox.Layer!.CornerRadius = 8;
            _bodyBox.Layer.BorderWidth = danger ? 1 : 0;

            var bodyCol = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.Leading,
                Spacing = 10,
                DetachesHiddenViews = true,
                EdgeInsets = danger ? new NSEdgeInsets(16, 18, 16, 18) : new NSEdgeInsets(10, 4, 4, 4),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var inset = danger ? 36 : 8;
            foreach (var c in content)
            {
                bodyCol.AddArrangedSubview(c);
                if (c is not NSStackView { Orientation: NSUserInterfaceLayoutOrientation.Horizontal })
                {
                    c.WidthAnchor.ConstraintEqualTo(bodyCol.WidthAnchor, 1, -inset).Active = true;
                }
            }
            _bodyBox.AddSubview(bodyCol);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                bodyCol.LeadingAnchor.ConstraintEqualTo(_bodyBox.LeadingAnchor),
                bodyCol.TrailingAnchor.ConstraintEqualTo(_bodyBox.TrailingAnchor),
                bodyCol.TopAnchor.ConstraintEqualTo(_bodyBox.TopAnchor),
                bodyCol.BottomAnchor.ConstraintEqualTo(_bodyBox.BottomAnchor),
            });

            _stack = VStack(8, headerBtn, _bodyBox);
            headerBtn.WidthAnchor.ConstraintEqualTo(_stack.WidthAnchor).Active = true;

            AddSubview(_stack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _stack.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                _stack.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                _stack.TopAnchor.ConstraintEqualTo(TopAnchor),
                _stack.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            });

            Refresh();
        }

        private void ToggleExpand()
        {
            _expanded = !_expanded;
            _bodyBox.Hidden = !_expanded;
            if (_expanded)
            {
                _bodyBox.WidthAnchor.ConstraintEqualTo(_stack.WidthAnchor).Active = true;
            }
            _arrow.Image = NSImage.GetSystemSymbol(_expanded ? "chevron.down" : "chevron.right", null);
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            var color = _danger ? Palette.StatusDanger(this) : Palette.TextSecondary(this);
            _titleLbl.TextColor = color;
            _arrow.ContentTintColor = color;
            if (_danger)
            {
                _bodyBox.Layer!.BackgroundColor = Palette.BgLayer(this).CGColor;
                _bodyBox.Layer.BorderColor = Palette.StatusDanger(this).ColorWithAlphaComponent(0.55f).CGColor;
            }
            else
            {
                _bodyBox.Layer!.BackgroundColor = NSColor.Clear.CGColor;
            }
        });

        private sealed class ClickHost(Action onClick) : NSView
        {
            public override void MouseDown(NSEvent theEvent) => onClick();
            public override void ResetCursorRects() => AddCursorRect(Bounds, NSCursor.PointingHandCursor);
        }
    }

    private sealed class FlippedView : NSView
    {
        public override bool IsFlipped => true;
    }
}
