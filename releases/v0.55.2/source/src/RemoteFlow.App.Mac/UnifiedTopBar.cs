using AppKit;
using CoreGraphics;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 顶栏统一多会话标签栏（42pt 高，1:1 复刻 v3.0 原型 &amp; Windows 0.52.2 顶栏体系）：
/// 左侧预留红黄绿窗口按钮 → 品牌蓝标 → 常驻主标签「连接工作台」→ 横向活动会话标签；
/// 右侧全局命令搜索框（⌘K）+ 快捷设置齿轮。空白处支持原生拖拽窗口。
/// </summary>
public sealed class UnifiedTopBar : NSView
{
    public const int BarHeightPoints = 40;

    private readonly NSView _brandTile;
    private readonly NSImageView _brandGlyph;
    private readonly TabPill _workbenchTab;
    private readonly NSStackView _sessionRow;
    private readonly NSStackView _sessionToolsRow;
    private readonly TelemetryChipButton _telemetryChip;
    private readonly TopPillMenuButton _qualityBtn;
    private readonly TopPillMenuButton _scaleBtn;
    private readonly TopIconButton _fileTransferBtn;
    private readonly TopIconButton _moreBtn;
    private readonly TopIconButton _fullScreenBtn;
    private readonly NSView _toolsDivider;
    private readonly CommandTriggerButton _cmdTrigger;
    private readonly NSLayoutConstraint _cmdTriggerWidth;
    private readonly TopIconButton _settingsBtn;
    private readonly NSView _bottomLine;
    private readonly SessionQualityPopover _qualityPopover = new();

    private IFastStreamSessionController? _activeFastStream;
    private Action? _activeFullScreenAction;
    private Action? _activeFileTransferAction;

    private readonly List<TabPill> _sessionTabs = new();
    private Guid _activeSessionId;

    public event EventHandler? WorkbenchSelected;
    public event EventHandler<Guid>? SessionSelected;
    public event EventHandler<Guid>? SessionClosed;
    public event EventHandler<Guid>? SessionReconnectRequested;
    public event EventHandler<Guid>? SessionCloseOthersRequested;
    public event EventHandler? SessionCloseAllRequested;
    public event EventHandler? CommandPaletteRequested;
    public event EventHandler? SettingsRequested;

    public int SessionCount => _sessionTabs.Count;
    public Guid ActiveSessionId => _activeSessionId;

    public enum SessionTabKind
    {
        Ssh,
        Rdp,
        Vnc,
        WinStream,
        MacStream,
        Sftp,
        PowerShell,
    }

    public IReadOnlyList<(Guid Id, string Title, ProtocolType Protocol)> Sessions =>
        _sessionTabs.Select(t => (t.SessionId, t.TitleText, t.Protocol)).ToArray();

    public UnifiedTopBar()
    {
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;

        // 22x22 应用原生图标（与 Windows 顶栏左上角 RemoteFlow 蓝标保持一致）
        _brandTile = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        _brandTile.Layer!.CornerRadius = 6;
        var appIcon = NSApplication.SharedApplication.ApplicationIconImage;
        _brandGlyph = new NSImageView
        {
            Image = appIcon ?? NSImage.GetSystemSymbol("display", null),
            ImageScaling = NSImageScale.ProportionallyUpOrDown,
            SymbolConfiguration = appIcon is null
                ? NSImageSymbolConfiguration.Create(11.5f, NSFontWeight.Semibold)
                : null,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _brandTile.AddSubview(_brandGlyph);
        if (appIcon is not null)
        {
            _brandGlyph.WidthAnchor.ConstraintEqualTo(22).Active = true;
            _brandGlyph.HeightAnchor.ConstraintEqualTo(22).Active = true;
        }

        // 常驻主标签「连接工作台」
        _workbenchTab = new TabPill(Guid.Empty, "连接工作台", null, null, closable: false,
            onSelect: () => { HighlightWorkbench(); WorkbenchSelected?.Invoke(this, EventArgs.Empty); },
            onClose: null);
        _workbenchTab.SetActive(true);

        // 活动会话标签直接放在顶栏中（不套 NSScrollView，避免 NSClipView 裁切或吞掉点击事件）
        _sessionRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.Bottom,
            Spacing = 4,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _sessionRow.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);

        // 右侧：内嵌会话工具（1:1 对齐 Windows 顶栏：✓ ⚡ P2P UDP 27ms  [HD] 超清·60Hz ▾  ↔ 等比适应 ▾  ⋯  全屏）
        // + 全局命令搜索框（看会话时自动收成 26pt 放大镜图标让出空间）+ 设置齿轮。
        _telemetryChip = new TelemetryChipButton(ShowTelemetryPopover);
        _qualityBtn = new TopPillMenuButton("rectangle.inset.filled", "超清 · 60Hz", "画质与显示设置", ShowQualityMenu);
        _scaleBtn = new TopPillMenuButton("arrow.left.and.right", "适应窗口", "视图缩放", ShowScaleMenu);
        _fileTransferBtn = new TopIconButton("folder", "文件传输",
            () => _activeFileTransferAction?.Invoke());
        _moreBtn = new TopIconButton("ellipsis", "更多", ShowFastStreamMoreMenu);
        _fullScreenBtn = new TopIconButton("arrow.up.left.and.arrow.down.right", "全屏（⌃⌘F）",
            () => { if (_activeFastStream is not null) _activeFastStream.RequestFullScreen(); else _activeFullScreenAction?.Invoke(); });
        _toolsDivider = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        _toolsDivider.WidthAnchor.ConstraintEqualTo(1).Active = true;
        _toolsDivider.HeightAnchor.ConstraintEqualTo(14).Active = true;

        _fileTransferBtn.WidthAnchor.ConstraintEqualTo(26).Active = true;
        _fileTransferBtn.HeightAnchor.ConstraintEqualTo(26).Active = true;
        _moreBtn.WidthAnchor.ConstraintEqualTo(26).Active = true;
        _moreBtn.HeightAnchor.ConstraintEqualTo(26).Active = true;
        _fullScreenBtn.WidthAnchor.ConstraintEqualTo(26).Active = true;
        _fullScreenBtn.HeightAnchor.ConstraintEqualTo(26).Active = true;

        _sessionToolsRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 4,
            DetachesHiddenViews = true,
            Hidden = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _sessionToolsRow.SetHuggingPriority(950, NSLayoutConstraintOrientation.Horizontal);
        _sessionToolsRow.AddArrangedSubview(_telemetryChip);
        _sessionToolsRow.AddArrangedSubview(_qualityBtn);
        _sessionToolsRow.AddArrangedSubview(_scaleBtn);
        _sessionToolsRow.AddArrangedSubview(_fileTransferBtn);
        _sessionToolsRow.AddArrangedSubview(_moreBtn);
        _sessionToolsRow.AddArrangedSubview(_fullScreenBtn);
        _sessionToolsRow.AddArrangedSubview(_toolsDivider);

        _cmdTrigger = new CommandTriggerButton(() => CommandPaletteRequested?.Invoke(this, EventArgs.Empty));
        _cmdTriggerWidth = _cmdTrigger.WidthAnchor.ConstraintEqualTo(224);
        _settingsBtn = new TopIconButton("gearshape", "设置（⌘,）",
            () => SettingsRequested?.Invoke(this, EventArgs.Empty));

        _bottomLine = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };

        AddSubview(_bottomLine);
        AddSubview(_brandTile);
        AddSubview(_workbenchTab);
        AddSubview(_sessionRow);
        AddSubview(_sessionToolsRow);
        AddSubview(_cmdTrigger);
        AddSubview(_settingsBtn);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            // 左侧预留 78pt 给 macOS 红黄绿窗口按钮
            _brandTile.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 78),
            _brandTile.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _brandTile.WidthAnchor.ConstraintEqualTo(22),
            _brandTile.HeightAnchor.ConstraintEqualTo(22),
            _brandGlyph.CenterXAnchor.ConstraintEqualTo(_brandTile.CenterXAnchor),
            _brandGlyph.CenterYAnchor.ConstraintEqualTo(_brandTile.CenterYAnchor),

            _workbenchTab.LeadingAnchor.ConstraintEqualTo(_brandTile.TrailingAnchor, 10),
            _workbenchTab.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            _workbenchTab.HeightAnchor.ConstraintEqualTo(32),

            _sessionRow.LeadingAnchor.ConstraintEqualTo(_workbenchTab.TrailingAnchor, 4),
            _sessionRow.TrailingAnchor.ConstraintLessThanOrEqualTo(_sessionToolsRow.LeadingAnchor, -8),
            _sessionRow.TrailingAnchor.ConstraintLessThanOrEqualTo(_cmdTrigger.LeadingAnchor, -10),
            _sessionRow.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            _sessionRow.HeightAnchor.ConstraintEqualTo(32),

            _sessionToolsRow.TrailingAnchor.ConstraintEqualTo(_cmdTrigger.LeadingAnchor, -6),
            _sessionToolsRow.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

            _cmdTrigger.TrailingAnchor.ConstraintEqualTo(_settingsBtn.LeadingAnchor, -6),
            _cmdTrigger.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _cmdTriggerWidth,
            _cmdTrigger.HeightAnchor.ConstraintEqualTo(26),

            _settingsBtn.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -12),
            _settingsBtn.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            _settingsBtn.WidthAnchor.ConstraintEqualTo(26),
            _settingsBtn.HeightAnchor.ConstraintEqualTo(26),

            _bottomLine.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _bottomLine.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _bottomLine.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            _bottomLine.HeightAnchor.ConstraintEqualTo(1),
        });

        RefreshTheme();
    }

    public void AddSessionTab(Guid id, string title, ProtocolType protocol, SessionTabKind? tabKind = null)
    {
        if (_sessionTabs.Any(t => t.SessionId == id))
        {
            HighlightSession(id);
            return;
        }

        var resolvedKind = tabKind ?? protocol switch
        {
            ProtocolType.Rdp => SessionTabKind.Rdp,
            ProtocolType.Vnc => SessionTabKind.Vnc,
            _ => SessionTabKind.Ssh,
        };
        var tab = new TabPill(id, title, protocol, resolvedKind, closable: true,
            onSelect: () => SessionSelected?.Invoke(this, id),
            onClose: () => SessionClosed?.Invoke(this, id));
        var menu = new NSMenu();
        menu.AddItem(WinStyle.MenuItem("重新连接", () => SessionReconnectRequested?.Invoke(this, id), "arrow.clockwise"));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(WinStyle.MenuItem("关闭标签", () => SessionClosed?.Invoke(this, id), "xmark"));
        menu.AddItem(WinStyle.MenuItem("关闭其他标签", () => SessionCloseOthersRequested?.Invoke(this, id), "xmark.square"));
        menu.AddItem(WinStyle.MenuItem("关闭全部标签", () => SessionCloseAllRequested?.Invoke(this, EventArgs.Empty), "xmark.circle", danger: true));
        tab.Menu = menu;
        _sessionTabs.Add(tab);
        _sessionRow.AddArrangedSubview(tab);
        HighlightSession(id);
    }

    public void RemoveSessionTab(Guid id)
    {
        var tab = _sessionTabs.FirstOrDefault(t => t.SessionId == id);
        if (tab is null) return;
        _sessionTabs.Remove(tab);
        _sessionRow.RemoveArrangedSubview(tab);
        tab.RemoveFromSuperview();
        if (_activeSessionId == id)
        {
            _activeSessionId = Guid.Empty;
        }
    }

    public void HighlightWorkbench()
    {
        _activeSessionId = Guid.Empty;
        _workbenchTab.SetActive(true);
        foreach (var t in _sessionTabs) t.SetActive(false);
    }

    public void HighlightSession(Guid id)
    {
        _activeSessionId = id;
        _workbenchTab.SetActive(false);
        foreach (var t in _sessionTabs) t.SetActive(t.SessionId == id);
    }

    public void SetTabConnected(Guid id, bool connected)
    {
        _sessionTabs.FirstOrDefault(t => t.SessionId == id)?.SetConnected(connected);
    }

    /// <summary>切换当前视图（工作台 / 常规会话 / 高速画面）时更新标题栏右侧内嵌工具条与搜索框紧凑态。</summary>
    public void SetActiveSessionTools(
        IFastStreamSessionController? fastStream,
        bool isSession,
        Action? onFullScreen,
        Action? onFileTransfer = null,
        string? fileTransferToolTip = null)
    {
        _activeFastStream = fastStream;
        _activeFullScreenAction = onFullScreen;
        _activeFileTransferAction = onFileTransfer;

        _cmdTrigger.SetCompact(isSession);
        _cmdTriggerWidth.Constant = isSession ? 26 : 224;

        if (!isSession)
        {
            _qualityPopover.Close();
            _sessionToolsRow.Hidden = true;
            return;
        }

        var hasFast = fastStream is not null;
        var hasTransfer = onFileTransfer is not null;
        if (!hasFast) _qualityPopover.Close();
        _telemetryChip.Hidden = !hasFast;
        _qualityBtn.Hidden = !hasFast;
        _scaleBtn.Hidden = !hasFast;
        _fileTransferBtn.Hidden = !hasTransfer;
        if (!string.IsNullOrWhiteSpace(fileTransferToolTip))
        {
            _fileTransferBtn.ToolTip = fileTransferToolTip;
        }
        _moreBtn.Hidden = !hasFast;
        _fullScreenBtn.Hidden = !hasFast && onFullScreen is null;
        _toolsDivider.Hidden = !hasFast && !hasTransfer && onFullScreen is null;
        _sessionToolsRow.Hidden = !hasFast && !hasTransfer && onFullScreen is null;
        RefreshSessionTools();
    }

    /// <summary>刷新当前高速画面在标题栏右侧的实时遥测、画质与缩放提示，并联动已打开的质量详情浮窗。</summary>
    public void RefreshSessionTools()
    {
        var fs = _activeFastStream;
        if (fs is null) return;
        _telemetryChip.Update(fs.LinkBadgeText, fs.FullTelemetryText, fs.IsConnected, fs.IsFailed);
        _qualityBtn.SetTitle(fs.CurrentQualityBadgeLabel);
        _scaleBtn.SetTitle(fs.IsFitMode ? "适应窗口" : "实际大小");
        _qualityPopover.RefreshIfShown();
    }

    private void ShowTelemetryPopover()
    {
        var fs = _activeFastStream;
        if (fs is null) return;
        _qualityPopover.Toggle(_telemetryChip, fs);
    }

    private static NSMenuItem BuildResolutionSubmenuItem(IFastStreamSessionController fs)
    {
        var resHeader = RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(fs.ResolutionPreset, out var rw, out var rh)
            ? $"显示分辨率：{rw} × {rh}"
            : (fs.IsAdaptResolution ? "显示分辨率：自动" : "显示分辨率：远程默认");
        var sub = new NSMenu();
        sub.AddItem(WinStyle.MenuItem("自动（推荐）", () => fs.SetResolutionMode(true, string.Empty),
            checkedState: fs.IsAdaptResolution && string.IsNullOrEmpty(fs.ResolutionPreset)));
        sub.AddItem(WinStyle.MenuItem("远程默认", () => fs.SetResolutionMode(false, string.Empty),
            checkedState: !fs.IsAdaptResolution));
        sub.AddItem(NSMenuItem.SeparatorItem);

        foreach (var (label, preset) in new[]
        {
            ("3840 × 2160", "3840x2160"),
            ("2560 × 1600", "2560x1600"),
            ("2560 × 1440", "2560x1440"),
            ("1920 × 1200", "1920x1200"),
            ("1920 × 1080", "1920x1080"),
            ("1600 × 900", "1600x900"),
            ("1440 × 900", "1440x900"),
        })
        {
            var p = preset;
            sub.AddItem(WinStyle.MenuItem(label, () => fs.SetResolutionMode(true, p),
                checkedState: fs.IsAdaptResolution && string.Equals(fs.ResolutionPreset, p, StringComparison.OrdinalIgnoreCase)));
        }

        return WinStyle.SubmenuItem(resHeader, sub, "display");
    }

    private static NSMenuItem BuildDisplayScaleSubmenuItem(IFastStreamSessionController fs)
    {
        var scaleHeader = fs.DisplayScalePercent > 0
            ? $"缩放：{fs.DisplayScalePercent}%"
            : (fs.ResolvedAutoDisplayScalePercent > 0 ? $"缩放：自动（{fs.ResolvedAutoDisplayScalePercent}%）" : "缩放：自动");
        var sub = new NSMenu();
        sub.AddItem(WinStyle.MenuItem("自动（推荐）", () => fs.SetDisplayScalePercent(0),
            checkedState: fs.DisplayScalePercent == 0));
        sub.AddItem(NSMenuItem.SeparatorItem);
        foreach (var pct in new[] { 100, 125, 150, 175, 200 })
        {
            var p = pct;
            sub.AddItem(WinStyle.MenuItem($"{p}%", () => fs.SetDisplayScalePercent(p),
                checkedState: fs.DisplayScalePercent == p));
        }

        return WinStyle.SubmenuItem(scaleHeader, sub, "textformat.size");
    }

    private void ShowScaleMenu()
    {
        var fs = _activeFastStream;
        if (fs is null) return;
        var menu = new NSMenu();
        menu.AddItem(WinStyle.MenuItem("实际大小", () => fs.SetFitMode(false), "1.square", checkedState: !fs.IsFitMode));
        menu.AddItem(WinStyle.MenuItem("适应窗口", () => fs.SetFitMode(true), "aspectratio", checkedState: fs.IsFitMode));
        menu.PopUpMenu(null, new CGPoint(0, -4), _scaleBtn);
    }

    private void ShowQualityMenu()
    {
        var fs = _activeFastStream;
        if (fs is null) return;
        var menu = new NSMenu();
        var labels = fs.QualityLabels;
        var cur = fs.QualityIndex;
        for (int i = 0; i < labels.Length; i++)
        {
            var idx = i;
            menu.AddItem(WinStyle.MenuItem(labels[i], () => fs.SelectQuality(idx), "sparkles", checkedState: idx == cur));
        }
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(BuildResolutionSubmenuItem(fs));
        menu.AddItem(BuildDisplayScaleSubmenuItem(fs));
        menu.PopUpMenu(null, new CGPoint(0, -4), _qualityBtn);
    }

    private void ShowFastStreamMoreMenu()
    {
        var fs = _activeFastStream;
        if (fs is null) return;
        var menu = new NSMenu();
        menu.AddItem(WinStyle.MenuItem("刷新画面", fs.RefreshKeyFrame, "arrow.clockwise"));
        menu.AddItem(WinStyle.MenuItem(fs.IsFitMode ? "实际大小" : "适应窗口", fs.ToggleScaleMode, "aspectratio"));
        if (fs.HasMultipleDisplays)
        {
            menu.AddItem(WinStyle.MenuItem("切换显示器", fs.CycleDisplay, "display.2"));
        }
        if (fs.SupportsCtrlAltDel)
        {
            menu.AddItem(WinStyle.MenuItem("发送 Ctrl+Alt+Del", fs.SendCtrlAltDel, "keyboard"));
        }
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(WinStyle.MenuItem(fs.FallbackStandardLabel, fs.RequestFallbackStandard, "rectangle.on.rectangle"));
        menu.AddItem(WinStyle.MenuItem("重新连接", fs.RequestReconnect, "bolt.horizontal.circle"));
        menu.PopUpMenu(null, new CGPoint(0, -4), _moreBtn);
    }

    public void RefreshTheme()
    {
        Palette.With(this, () =>
        {
            Layer!.BackgroundColor = Palette.TitlebarBg(this).CGColor;
            var hasAppIcon = _brandGlyph.SymbolConfiguration is null;
            _brandTile.Layer!.BackgroundColor = hasAppIcon ? NSColor.Clear.CGColor : Palette.BrandDefault(this).CGColor;
            if (!hasAppIcon) _brandGlyph.ContentTintColor = Palette.TextOnAccent(this);
            _bottomLine.Layer!.BackgroundColor = Palette.StrokeDefault(this).CGColor;
            _toolsDivider.Layer!.BackgroundColor = Palette.StrokeDefault(this).CGColor;
        });
        _workbenchTab.RefreshTheme();
        foreach (var t in _sessionTabs) t.RefreshTheme();
        _telemetryChip.RefreshTheme();
        _qualityBtn.RefreshTheme();
        _scaleBtn.RefreshTheme();
        _fileTransferBtn.RefreshTheme();
        _moreBtn.RefreshTheme();
        _fullScreenBtn.RefreshTheme();
        _cmdTrigger.RefreshTheme();
        _settingsBtn.RefreshTheme();
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshTheme();
    }

    public override void MouseDown(NSEvent theEvent)
    {
        // 点击顶栏空白处支持原生窗口拖拽；双击执行缩放。
        if (theEvent.ClickCount == 2)
        {
            Window?.PerformZoom(this);
            return;
        }
        Window?.PerformWindowDrag(theEvent);
    }

    // ── 单个顶栏标签胶囊 ─────────────────────────────────────────

    private sealed class TabPill : NSView
    {
        public Guid SessionId { get; }
        public string TitleText { get; }
        public ProtocolType Protocol { get; }
        public SessionTabKind? TabKind { get; }

        private readonly Action _onSelect;
        private readonly Action? _onClose;
        private readonly NSView _topAccent;
        private readonly NSView _bottomMask;
        private readonly NSView? _badgeBg;
        private readonly NSImageView? _badgeIcon;
        private readonly NSTextField? _badgeLabel;
        private readonly NSImageView? _wbIcon;
        private readonly NSTextField _title;
        private readonly CloseGlyphButton? _closeBtn;
        private bool _active;
        private bool _hover;
        private bool _connected = true;
        private NSTrackingArea? _tracking;

        // 禁止 macOS 标题栏区域把标签点击劫持成窗口拖拽，并允许首次点击直接响应。
        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public TabPill(Guid id, string title, ProtocolType? protocol, SessionTabKind? tabKind, bool closable, Action onSelect, Action? onClose)
        {
            SessionId = id;
            TitleText = title;
            Protocol = protocol ?? ProtocolType.Ssh;
            TabKind = tabKind;
            _onSelect = onSelect;
            _onClose = onClose;

            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 7;
            Layer!.MaskedCorners = CoreAnimation.CACornerMask.MinXMaxYCorner | CoreAnimation.CACornerMask.MaxXMaxYCorner;
            Layer!.BorderWidth = 0.5f;

            _topAccent = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
            _topAccent.Layer!.CornerRadius = 1;
            _bottomMask = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };

            var row = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 6,
                EdgeInsets = new NSEdgeInsets(0, 10, 0, closable ? 5 : 11),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            if (protocol is null)
            {
                var wbColor = DeviceIconCatalog.Get("ResourceIcon.AllDevices");
                _wbIcon = new NSImageView
                {
                    Image = wbColor ?? NSImage.GetSystemSymbol("rectangle.stack", null),
                    ImageScaling = NSImageScale.ProportionallyUpOrDown,
                    SymbolConfiguration = wbColor is null
                        ? NSImageSymbolConfiguration.Create(12, NSFontWeight.Medium)
                        : null,
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                _wbIcon.WidthAnchor.ConstraintEqualTo(14).Active = true;
                _wbIcon.HeightAnchor.ConstraintEqualTo(14).Active = true;
                row.AddArrangedSubview(_wbIcon);
            }
            else
            {
                var kind = tabKind ?? SessionTabKind.Ssh;
                var isFast = kind is SessionTabKind.WinStream or SessionTabKind.MacStream;
                _badgeBg = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
                _badgeBg.Layer!.CornerRadius = 4;
                _badgeLabel = new NSTextField
                {
                    StringValue = kind switch
                    {
                        SessionTabKind.WinStream or SessionTabKind.MacStream => "高速",
                        SessionTabKind.Rdp => "RDP",
                        SessionTabKind.Vnc => "VNC",
                        SessionTabKind.Ssh => "SSH",
                        SessionTabKind.Sftp => "SFTP",
                        SessionTabKind.PowerShell => "PS",
                        _ => protocol.Value.ToString().ToUpperInvariant(),
                    },
                    Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                    Font = isFast
                        ? NSFont.SystemFontOfSize(10, NSFontWeight.Semibold)
                        : NSFont.MonospacedSystemFont(10, NSFontWeight.Semibold),
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                if (isFast)
                {
                    _badgeIcon = new NSImageView
                    {
                        Image = NSImage.GetSystemSymbol("bolt.fill", null),
                        SymbolConfiguration = NSImageSymbolConfiguration.Create(8.5f, NSFontWeight.Bold),
                        TranslatesAutoresizingMaskIntoConstraints = false,
                    };
                    _badgeBg.AddSubview(_badgeIcon);
                    _badgeBg.AddSubview(_badgeLabel);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        _badgeIcon.LeadingAnchor.ConstraintEqualTo(_badgeBg.LeadingAnchor, 4.5f),
                        _badgeIcon.CenterYAnchor.ConstraintEqualTo(_badgeBg.CenterYAnchor),
                        _badgeLabel.LeadingAnchor.ConstraintEqualTo(_badgeIcon.TrailingAnchor, 2f),
                        _badgeLabel.TrailingAnchor.ConstraintEqualTo(_badgeBg.TrailingAnchor, -5),
                        _badgeLabel.TopAnchor.ConstraintEqualTo(_badgeBg.TopAnchor, 2),
                        _badgeLabel.BottomAnchor.ConstraintEqualTo(_badgeBg.BottomAnchor, -2),
                    });
                }
                else
                {
                    _badgeBg.AddSubview(_badgeLabel);
                    NSLayoutConstraint.ActivateConstraints(new[]
                    {
                        _badgeLabel.LeadingAnchor.ConstraintEqualTo(_badgeBg.LeadingAnchor, 5),
                        _badgeLabel.TrailingAnchor.ConstraintEqualTo(_badgeBg.TrailingAnchor, -5),
                        _badgeLabel.TopAnchor.ConstraintEqualTo(_badgeBg.TopAnchor, 2),
                        _badgeLabel.BottomAnchor.ConstraintEqualTo(_badgeBg.BottomAnchor, -2),
                    });
                }
                ToolTip = kind switch
                {
                    SessionTabKind.WinStream => $"Windows 高速画面 · {title}",
                    SessionTabKind.MacStream => $"Mac 高速画面 · {title}",
                    SessionTabKind.Rdp => $"标准 RDP · {title}",
                    SessionTabKind.Vnc => $"标准 VNC · {title}",
                    SessionTabKind.Sftp => $"文件传输 · {title}",
                    SessionTabKind.PowerShell => $"PowerShell · {title}",
                    _ => $"SSH 终端 · {title}",
                };
                row.AddArrangedSubview(_badgeBg);
            }

            _title = new NSTextField
            {
                StringValue = title,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Medium),
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _title.WidthAnchor.ConstraintLessThanOrEqualTo(150).Active = true;
            row.AddArrangedSubview(_title);

            if (closable)
            {
                _closeBtn = new CloseGlyphButton(() => _onClose?.Invoke());
                row.AddArrangedSubview(_closeBtn);
            }

            AddSubview(row);
            AddSubview(_topAccent);
            AddSubview(_bottomMask);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                HeightAnchor.ConstraintEqualTo(32),
                row.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                row.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                row.TopAnchor.ConstraintEqualTo(TopAnchor),
                row.BottomAnchor.ConstraintEqualTo(BottomAnchor),

                _topAccent.TopAnchor.ConstraintEqualTo(TopAnchor),
                _topAccent.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 8),
                _topAccent.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -8),
                _topAccent.HeightAnchor.ConstraintEqualTo(2),

                _bottomMask.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 0.5f),
                _bottomMask.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -0.5f),
                _bottomMask.BottomAnchor.ConstraintEqualTo(BottomAnchor),
                _bottomMask.HeightAnchor.ConstraintEqualTo(1.5f),
            });

            RefreshTheme();
        }

        /// <summary>
        /// 统一拦截命中测试：命中关闭按钮时交给关闭按钮，其余一律返回本视图自身，
        /// 防止内部 NSTextField / NSStackView（默认 MouseDownCanMoveWindow=true）把点击让给系统标题栏拖拽。
        /// </summary>
        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            if (!Bounds.Contains(local)) return null;
            if (_closeBtn is not null)
            {
                var closeRect = ConvertRectFromView(_closeBtn.Bounds, _closeBtn).Inset(-3, -3);
                if (closeRect.Contains(local)) return _closeBtn;
            }
            return this;
        }

        public void SetActive(bool active)
        {
            _active = active;
            RefreshTheme();
        }

        public void SetConnected(bool connected)
        {
            _connected = connected;
            RefreshTheme();
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }

        public override void MouseDown(NSEvent theEvent)
        {
            // 中键关闭会话，左键立即切换标签（绝不冒泡给 UnifiedTopBar.PerformWindowDrag）。
            if (theEvent.ButtonNumber == 2 && _onClose is not null)
            {
                _onClose();
                return;
            }
            _onSelect();
        }

        public override void OtherMouseDown(NSEvent theEvent)
        {
            if (theEvent.ButtonNumber == 2 && _onClose is not null)
            {
                _onClose();
            }
        }

        public void RefreshTheme() => Palette.With(this, () =>
        {
            _topAccent.Hidden = !_active;
            _topAccent.Layer!.BackgroundColor = Palette.BrandDefault(this).CGColor;
            _bottomMask.Hidden = !_active;
            _bottomMask.Layer!.BackgroundColor = Palette.BgLayer(this).CGColor;

            Layer!.BackgroundColor = _active
                ? Palette.BgLayer(this).CGColor
                : (_hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor);
            Layer!.BorderColor = _active
                ? Palette.StrokeDefault(this).CGColor
                : NSColor.Clear.CGColor;

            _title.TextColor = _active ? Palette.TextPrimary(this) : Palette.TextSecondary(this);
            _title.Font = NSFont.SystemFontOfSize(12.5f, _active ? NSFontWeight.Semibold : NSFontWeight.Regular);

            if (_wbIcon is not null && _wbIcon.SymbolConfiguration is not null)
                _wbIcon.ContentTintColor = _active ? Palette.BrandDefault(this) : Palette.TextSecondary(this);

            if (_badgeBg is not null && _badgeLabel is not null)
            {
                switch (TabKind)
                {
                    case SessionTabKind.WinStream:
                    case SessionTabKind.MacStream:
                    {
                        var fg = _connected ? Palette.StatusSuccess(this) : Palette.StatusWarning(this);
                        _badgeBg.Layer!.BackgroundColor = _connected
                            ? Palette.StatusSuccessSoft(this).CGColor
                            : Palette.BgSubtle(this).CGColor;
                        _badgeLabel.TextColor = fg;
                        if (_badgeIcon is not null) _badgeIcon.ContentTintColor = fg;
                        break;
                    }
                    case SessionTabKind.Rdp:
                    case SessionTabKind.PowerShell:
                        _badgeBg.Layer!.BackgroundColor = Palette.BrandSubtle(this).CGColor;
                        _badgeLabel.TextColor = Palette.BrandDefault(this);
                        break;
                    case SessionTabKind.Vnc:
                    {
                        var vncTint = Palette.ProtocolVnc(this);
                        _badgeBg.Layer!.BackgroundColor = vncTint.ColorWithAlphaComponent(0.14f).CGColor;
                        _badgeLabel.TextColor = vncTint;
                        break;
                    }
                    case SessionTabKind.Ssh:
                    case SessionTabKind.Sftp:
                    {
                        var sshTint = Palette.ProtocolSsh(this);
                        _badgeBg.Layer!.BackgroundColor = sshTint.ColorWithAlphaComponent(0.14f).CGColor;
                        _badgeLabel.TextColor = sshTint;
                        break;
                    }
                    default:
                        _badgeBg.Layer!.BackgroundColor = Palette.BgSubtle(this).CGColor;
                        _badgeLabel.TextColor = Palette.TextSecondary(this);
                        break;
                }
            }

            if (_closeBtn is not null)
            {
                _closeBtn.SetProminent(_active || _hover);
            }
        });
    }

    private sealed class CloseGlyphButton : NSView
    {
        private readonly Action _onClose;
        private readonly NSImageView _glyph;
        private bool _hover;
        private bool _prominent;
        private NSTrackingArea? _tracking;

        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public CloseGlyphButton(Action onClose)
        {
            _onClose = onClose;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 4;
            ToolTip = "关闭会话";

            _glyph = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("xmark", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(9.5f, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            AddSubview(_glyph);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                WidthAnchor.ConstraintEqualTo(18),
                HeightAnchor.ConstraintEqualTo(18),
                _glyph.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
                _glyph.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
            RefreshTheme();
        }

        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            return Bounds.Inset(-2, -2).Contains(local) ? this : null;
        }

        public void SetProminent(bool prominent) { _prominent = prominent; RefreshTheme(); }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }
        public override void MouseDown(NSEvent theEvent) => _onClose();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = _hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
            _glyph.ContentTintColor = _hover ? Palette.StatusDanger(this) : Palette.TextTertiary(this);
            AlphaValue = (_prominent || _hover) ? 1f : 0.55f;
        });
    }

    private sealed class TopIconButton : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _glyph;
        private bool _hover;
        private NSTrackingArea? _tracking;

        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public TopIconButton(string symbol, string tooltip, Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;
            ToolTip = tooltip;

            _glyph = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(symbol, null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(13.5f, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            AddSubview(_glyph);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _glyph.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
                _glyph.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
            RefreshTheme();
        }

        public void SetSymbol(string symbol)
        {
            _glyph.Image = NSImage.GetSystemSymbol(symbol, null);
        }

        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            return Bounds.Contains(local) ? this : null;
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }
        public override void MouseDown(NSEvent theEvent) => _onClick();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = _hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
            _glyph.ContentTintColor = _hover ? Palette.TextPrimary(this) : Palette.TextSecondary(this);
        });
    }

    // ── 标题栏内嵌高速画面链路延迟按钮 & 紧凑下拉按钮（1:1 Windows 顶栏）──

    private sealed class TelemetryChipButton : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _statusIcon;
        private readonly NSImageView _boltIcon;
        private readonly NSTextField _label;
        private bool _hover;
        private bool _connected;
        private bool _failed;
        private NSTrackingArea? _tracking;

        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public TelemetryChipButton(Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;

            _statusIcon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("checkmark.circle.fill", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(13, NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _boltIcon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("bolt.fill", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(10, NSFontWeight.Bold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _label = new NSTextField
            {
                StringValue = "连接中…",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.MonospacedSystemFont(11.5f, NSFontWeight.Semibold),
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            AddSubview(_statusIcon);
            AddSubview(_boltIcon);
            AddSubview(_label);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                HeightAnchor.ConstraintEqualTo(26),
                _statusIcon.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 6),
                _statusIcon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _boltIcon.LeadingAnchor.ConstraintEqualTo(_statusIcon.TrailingAnchor, 6),
                _boltIcon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _label.LeadingAnchor.ConstraintEqualTo(_boltIcon.TrailingAnchor, 3),
                _label.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -7),
                _label.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
            RefreshTheme();
        }

        public void Update(string shortText, string fullText, bool connected, bool failed)
        {
            _connected = connected;
            _failed = failed;
            _label.StringValue = shortText;
            _statusIcon.Image = NSImage.GetSystemSymbol(
                failed ? "xmark.circle.fill" : (connected ? "checkmark.circle.fill" : "clock.fill"), null);
            ToolTip = $"{fullText}\n（单击查看连接质量详情）";
            RefreshTheme();
        }

        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            return Bounds.Contains(local) ? this : null;
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }
        public override void MouseDown(NSEvent theEvent) => _onClick();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = _hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
            _statusIcon.ContentTintColor = _failed
                ? Palette.StatusDanger(this)
                : (_connected ? Palette.BrandDefault(this) : Palette.StatusWarning(this));
            var linkTint = _failed
                ? Palette.StatusDanger(this)
                : (_connected ? Palette.StatusSuccess(this) : Palette.StatusWarning(this));
            _boltIcon.ContentTintColor = linkTint;
            _label.TextColor = linkTint;
        });
    }

    private sealed class TopPillMenuButton : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _leadingIcon;
        private readonly NSTextField _label;
        private readonly NSImageView _chevron;
        private bool _hover;
        private NSTrackingArea? _tracking;

        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public TopPillMenuButton(string symbol, string title, string tooltip, Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;
            ToolTip = tooltip;

            _leadingIcon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(symbol, null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(11.5f, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _label = new NSTextField
            {
                StringValue = title,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _chevron = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("chevron.down", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(8.5f, NSFontWeight.Semibold),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            AddSubview(_leadingIcon);
            AddSubview(_label);
            AddSubview(_chevron);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                HeightAnchor.ConstraintEqualTo(26),
                _leadingIcon.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 6),
                _leadingIcon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _label.LeadingAnchor.ConstraintEqualTo(_leadingIcon.TrailingAnchor, 4),
                _label.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _chevron.LeadingAnchor.ConstraintEqualTo(_label.TrailingAnchor, 3),
                _chevron.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -6),
                _chevron.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
            RefreshTheme();
        }

        public void SetTitle(string title) => _label.StringValue = title;

        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            return Bounds.Contains(local) ? this : null;
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }
        public override void MouseDown(NSEvent theEvent) => _onClick();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = _hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
            _leadingIcon.ContentTintColor = _hover ? Palette.TextPrimary(this) : Palette.TextSecondary(this);
            _label.TextColor = Palette.TextPrimary(this);
            _chevron.ContentTintColor = Palette.TextTertiary(this);
        });
    }

    // ── 右侧全局命令搜索框（⌘K）─────────────────────────────────

    private sealed class CommandTriggerButton : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _icon;
        private readonly NSTextField _placeholder;
        private readonly NSView _kbdBg;
        private readonly NSTextField _kbd;
        private readonly NSLayoutConstraint _iconLeading;
        private readonly NSLayoutConstraint _iconCenterX;
        private bool _hover;
        private bool _compact;
        private NSTrackingArea? _tracking;

        public override bool MouseDownCanMoveWindow => false;
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        public CommandTriggerButton(Action onClick)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;
            Layer!.BorderWidth = 0.5f;
            ToolTip = "打开全局命令面板（⌘K）";

            _icon = new NSImageView
            {
                Image = NSImage.GetSystemSymbol("magnifyingglass", null),
                SymbolConfiguration = NSImageSymbolConfiguration.Create(11.5f, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _placeholder = new NSTextField
            {
                StringValue = "搜索主机、会话或命令",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _kbdBg = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
            _kbdBg.Layer!.CornerRadius = 4;
            _kbdBg.Layer!.BorderWidth = 0.5f;
            _kbd = new NSTextField
            {
                StringValue = "⌘K",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.MonospacedSystemFont(10.5f, NSFontWeight.Regular),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _kbdBg.AddSubview(_kbd);

            AddSubview(_icon);
            AddSubview(_placeholder);
            AddSubview(_kbdBg);

            _iconLeading = _icon.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 9);
            _iconCenterX = _icon.CenterXAnchor.ConstraintEqualTo(CenterXAnchor);
            _iconLeading.Active = true;

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _icon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                _placeholder.LeadingAnchor.ConstraintEqualTo(_icon.TrailingAnchor, 6),
                _placeholder.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                _kbdBg.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -6),
                _kbdBg.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                _kbd.LeadingAnchor.ConstraintEqualTo(_kbdBg.LeadingAnchor, 5),
                _kbd.TrailingAnchor.ConstraintEqualTo(_kbdBg.TrailingAnchor, -5),
                _kbd.TopAnchor.ConstraintEqualTo(_kbdBg.TopAnchor, 1.5f),
                _kbd.BottomAnchor.ConstraintEqualTo(_kbdBg.BottomAnchor, -1.5f),
            });

            RefreshTheme();
        }

        public void SetCompact(bool compact)
        {
            if (_compact == compact) return;
            _compact = compact;
            _placeholder.Hidden = compact;
            _kbdBg.Hidden = compact;
            _iconLeading.Active = !compact;
            _iconCenterX.Active = compact;
            Layer!.BorderWidth = compact ? 0f : 0.5f;
            RefreshTheme();
        }

        public override NSView? HitTest(CGPoint aPoint)
        {
            var local = ConvertPointFromView(aPoint, Superview);
            return Bounds.Contains(local) ? this : null;
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null) RemoveTrackingArea(_tracking);
            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
            AddTrackingArea(_tracking);
        }

        public override void MouseEntered(NSEvent theEvent) { _hover = true; RefreshTheme(); }
        public override void MouseExited(NSEvent theEvent) { _hover = false; RefreshTheme(); }
        public override void MouseDown(NSEvent theEvent) => _onClick();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            if (_compact)
            {
                Layer!.BackgroundColor = _hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor;
                Layer!.BorderColor = NSColor.Clear.CGColor;
                _icon.ContentTintColor = _hover ? Palette.TextPrimary(this) : Palette.TextSecondary(this);
                return;
            }
            Layer!.BackgroundColor = Palette.BgLayer(this).CGColor;
            Layer!.BorderColor = (_hover ? Palette.BrandDefault(this) : Palette.StrokeDefault(this)).CGColor;
            _icon.ContentTintColor = Palette.TextTertiary(this);
            _placeholder.TextColor = _hover ? Palette.TextSecondary(this) : Palette.TextTertiary(this);
            _kbdBg.Layer!.BackgroundColor = Palette.BgSubtle(this).CGColor;
            _kbdBg.Layer!.BorderColor = Palette.StrokeDefault(this).CGColor;
            _kbd.TextColor = Palette.TextTertiary(this);
        });
    }
}
