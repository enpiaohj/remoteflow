using AppKit;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>「我的连接」工作台的三种智能视图（对齐 Windows 版：收藏 / 最近连接是智能视图导航项，
/// 不再是侧栏一级导航项）。</summary>
public enum ConnectionListView { All, Favorites, Recent }

/// <summary>
/// 主窗口第三列：连接列表，对齐 Windows 版 <c>ConnectionsPage.xaml</c> 的信息架构——
/// 固定页头「连接工作台」+ 全量统计 → 筛选条（协议 / 标签 / 状态 / 排序）→ 多列表格。
/// 分组 / 智能视图导航是独立的第二列（<see cref="ConnectionResourcePane"/>），两者共享同一个
/// <see cref="ConnectionsPageViewModel"/>，各自订阅、互不直接引用。
/// </summary>
public sealed class ConnectionListPane : NSViewController
{
    private readonly ConnectionsPageViewModel _vm;

    private readonly NSTableView _flat = new();
    private readonly NSScrollView _flatScroll;
    private readonly NSSegmentedControl _recentRange;
    private readonly NSStackView _filterBar;
    private readonly NSPopUpButton _protocolPopup = FilterPopup();
    private readonly NSPopUpButton _tagPopup = FilterPopup();
    private readonly NSPopUpButton _presencePopup = FilterPopup();
    private readonly NSPopUpButton _sortPopup = FilterPopup();
    private readonly NSTextField _title = Heading();
    private readonly NSTextField _subtitle = Sub();
    private readonly NSTextField _groupPillLabel = Sub();
    private readonly NSStackView _groupPill;
    private readonly NSSearchField _inlineSearch = new()
    {
        PlaceholderString = "搜索名称、IP、标签、备注…",
        ControlSize = NSControlSize.Small,
        Font = NSFont.SystemFontOfSize(12),
        TranslatesAutoresizingMaskIntoConstraints = false,
    };
    private readonly WinStyle.Button _returnSessionBtn;
    private readonly NSView _headerSep = new() { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };

    private FlatListSource? _flatSource;

    public event EventHandler? NewConnectionRequested;
    public event EventHandler? NewCredentialRequested;
    public event EventHandler? ToggleSidebarRequested;
    public event EventHandler? ToggleInspectorRequested;
    public event EventHandler? ReturnSessionRequested;

    /// <summary>
    /// 会话或在线探测状态变化后重画现有行。使用按行/按列重载而不是 ReloadData，
    /// 保留当前选择与滚动位置；状态既出现在名称角标，也出现在「在线」列，因此两列都要刷新。
    /// </summary>
    public void RefreshRowStatus() => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
    {
        if (_flat.RowCount > 0)
        {
            var rows = Foundation.NSIndexSet.FromNSRange(
                new Foundation.NSRange(0, _flat.RowCount));
            var columns = new Foundation.NSMutableIndexSet();
            columns.Add(0); // 名称列：会话连接状态角标
            columns.Add(5); // 状态列：探测 / 会话统一状态指示
            _flat.ReloadData(rows, columns);
        }
    });

    public event EventHandler<ConnectionItemViewModel>? ConnectionSelected;
    public event EventHandler<ConnectionItemViewModel>? ConnectionActivated;

    /// <summary>每次 LoadAsync 后回填连接的凭据名 / 分组名等外部元数据（VM 不直接依赖凭据服务）。</summary>
    private readonly Func<Task>? _hydrate;
    private readonly Core.Abstractions.ICredentialRepository? _credentials;
    private volatile IReadOnlyList<Core.Models.Credential> _cachedCredentials = Array.Empty<Core.Models.Credential>();

    /// <summary>由宿主在后台查询凭据后写入缓存，供右键菜单零阻塞读取。</summary>
    public void UpdateCachedCredentials(IReadOnlyList<Core.Models.Credential> credentials)
        => _cachedCredentials = credentials;

    public ConnectionListPane(
        ConnectionsPageViewModel vm,
        Func<Task>? hydrate = null,
        Core.Abstractions.ICredentialRepository? credentials = null)
    {
        _vm = vm;
        _hydrate = hydrate;
        _credentials = credentials;

        // ── 连接列表（永远扁平：所有视图 / 分组过滤都归约成同一份 vm.Items）──
        _flat.SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.Regular;
        _flat.RowSizeStyle = NSTableViewRowSizeStyle.Custom;
        _flat.UsesAlternatingRowBackgroundColors = false;
        _flat.IntercellSpacing = new CoreGraphics.CGSize(0, 0);
        _flat.BackgroundColor = NSColor.Clear;
        _flat.Style = NSTableViewStyle.FullWidth;
        _flat.FocusRingType = NSFocusRingType.None;
        _flat.DoubleClick += (_, _) => ActivateFlat();
        _flat.Menu = new NSMenu { Delegate = new ConnectionRowMenu(this) };
        _flatSource = new FlatListSource(_flat, _vm.Items);
        _flatSource.SelectionChanged += (_, _) =>
        {
            if (_flatSource!.Selected is { } c) ConnectionSelected?.Invoke(this, c);
        };
        _flatSource.EditRequested += (_, c) => RunConnItem(_vm.EditCommand, c);
        _flatSource.FileTransferRequested += (_, c) => FileTransferRequested?.Invoke(this, c);
        _flatSource.FavoriteToggleRequested += (_, c) => RunConnItem(_vm.ToggleFavoriteCommand, c);
        _flatSource.MoreRequested += (_, e) =>
        {
            var menu = new NSMenu();
            FillConnectionMenu(menu, e.Item);
            menu.PopUpMenu(null, new CoreGraphics.CGPoint(0, e.Anchor.Bounds.Height + 2), e.Anchor);
        };
        _flatScroll = Scroll(_flat);
        _flatScroll.TranslatesAutoresizingMaskIntoConstraints = false;

        _vm.Items.CollectionChanged += (_, _) =>
        {
            if (Foundation.NSThread.IsMain) RefreshSubtitle();
            else NSApplication.SharedApplication.BeginInvokeOnMainThread(RefreshSubtitle);
        };

        _recentRange = NSSegmentedControl.FromLabels(
            new[] { "今天", "近 7 天", "全部" }, NSSegmentSwitchTracking.SelectOne,
            () =>
            {
                _vm.RecentRange = _recentRange.SelectedSegment switch
                {
                    1 => RecentRange.Week,
                    2 => RecentRange.All,
                    _ => RecentRange.Today,
                };
            });
        _recentRange.SelectedSegment = 0;
        _recentRange.Hidden = true;

        // ── 筛选工具栏（协议 / 标签 / 在线状态 / 排序，对齐 Windows 顶部四个下拉）──
        // 「最近连接」视图不适用页内筛选（见 VM.ApplyFilter 的短路逻辑），与 _recentRange 互斥显示。
        foreach (var opt in _vm.ProtocolFilterOptions) _protocolPopup.AddItem(ProtocolFilterLabel(opt));
        _protocolPopup.Activated += (_, _) =>
            _vm.ProtocolFilter = _vm.ProtocolFilterOptions[(int)_protocolPopup.IndexOfSelectedItem];

        RebuildTagPopup();
        _tagPopup.Activated += (_, _) =>
            _vm.TagFilter = _vm.TagFilterOptions[(int)_tagPopup.IndexOfSelectedItem];

        foreach (var opt in _vm.PresenceFilterOptions) _presencePopup.AddItem(PresenceFilterLabel(opt));
        _presencePopup.Activated += (_, _) =>
            _vm.PresenceFilter = _vm.PresenceFilterOptions[(int)_presencePopup.IndexOfSelectedItem];
        _presencePopup.Hidden = !_vm.PresenceProbeEnabled;

        foreach (var opt in _vm.SortModeOptions) _sortPopup.AddItem(SortModeLabel(opt));
        _sortPopup.Activated += (_, _) =>
            _vm.SortMode = _vm.SortModeOptions[(int)_sortPopup.IndexOfSelectedItem];

        var searchW = _inlineSearch.WidthAnchor.ConstraintEqualTo(200);
        searchW.Priority = (float)NSLayoutPriority.DefaultHigh;
        searchW.Active = true;
        _inlineSearch.Changed += (_, _) => _vm.SearchText = _inlineSearch.StringValue;

        var filterRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        filterRow.AddArrangedSubview(_inlineSearch);
        filterRow.AddArrangedSubview(_protocolPopup);
        filterRow.AddArrangedSubview(_tagPopup);
        filterRow.AddArrangedSubview(_presencePopup);
        filterRow.AddArrangedSubview(_sortPopup);
        _filterBar = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _filterBar.AddArrangedSubview(filterRow);

        // 分组浏览提示：来自第二列（资源导航）的分组选中，一键退出回到「所有设备」。
        var exitGroup = NSButton.CreateButton("退出", () => _vm.ClearGroupFilterCommand.Execute(null));
        exitGroup.BezelStyle = NSBezelStyle.Inline;
        exitGroup.ControlSize = NSControlSize.Small;
        exitGroup.Font = NSFont.SystemFontOfSize(10);
        _groupPillLabel.TextColor = Palette.BrandDefault(_flat);
        _groupPillLabel.LineBreakMode = NSLineBreakMode.TruncatingTail;
        _groupPillLabel.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        _groupPillLabel.WidthAnchor.ConstraintLessThanOrEqualTo(110).Active = true;
        _subtitle.LineBreakMode = NSLineBreakMode.TruncatingTail;
        _subtitle.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        _groupPill = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 5,
            Hidden = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _groupPill.AddArrangedSubview(_groupPillLabel);
        _groupPill.AddArrangedSubview(exitGroup);

        _vm.PropertyChanged += (_, e) =>
        {
            void Apply()
            {
                switch (e.PropertyName)
                {
                    case nameof(_vm.Filter):
                        _recentRange.Hidden = _vm.Filter != ConnectionFilter.Recent;
                        _filterBar.Hidden = _vm.Filter == ConnectionFilter.Recent;
                        break;
                    case nameof(_vm.HasGroupFilter):
                    case nameof(_vm.ViewTitle):
                        _groupPill.Hidden = !_vm.HasGroupFilter;
                        _groupPillLabel.StringValue = _vm.ViewTitle;
                        break;
                    case nameof(_vm.TagFilterOptions):
                        RebuildTagPopup();
                        break;
                    case nameof(_vm.PresenceProbeEnabled):
                        _presencePopup.Hidden = !_vm.PresenceProbeEnabled;
                        RefreshSubtitle();
                        RefreshRowStatus();
                        break;
                    case nameof(_vm.WorkbenchSubtitle):
                        // AppKit 表格不是数据绑定控件：ConnectionItemViewModel 虽然已经从
                        // Probing 落定为 Online/Offline，不主动重画「在线」列仍会保留旧胶囊。
                        RefreshSubtitle();
                        RefreshRowStatus();
                        break;
                    case nameof(_vm.ProtocolFilter):
                        _protocolPopup.SelectItem(_vm.ProtocolFilterOptions.ToList().IndexOf(_vm.ProtocolFilter));
                        break;
                    case nameof(_vm.TagFilter):
                        _tagPopup.SelectItem(Math.Max(0, _vm.TagFilterOptions.ToList().IndexOf(_vm.TagFilter)));
                        break;
                    case nameof(_vm.PresenceFilter):
                        _presencePopup.SelectItem(_vm.PresenceFilterOptions.ToList().IndexOf(_vm.PresenceFilter));
                        break;
                    case nameof(_vm.SortMode):
                        _sortPopup.SelectItem(_vm.SortModeOptions.ToList().IndexOf(_vm.SortMode));
                        break;
                }
            }

            if (Foundation.NSThread.IsMain) Apply();
            else NSApplication.SharedApplication.BeginInvokeOnMainThread(Apply);
        };

        var toggleSideBtn = new NSButton
        {
            Image = NSImage.GetSystemSymbol("sidebar.left", null),
            Bordered = false,
            ToolTip = "折叠 / 展开左侧资源栏",
            SymbolConfiguration = NSImageSymbolConfiguration.Create(13.5f, NSFontWeight.Regular),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        toggleSideBtn.WidthAnchor.ConstraintEqualTo(26).Active = true;
        toggleSideBtn.HeightAnchor.ConstraintEqualTo(26).Active = true;
        toggleSideBtn.Activated += (_, _) => ToggleSidebarRequested?.Invoke(this, EventArgs.Empty);

        _returnSessionBtn = new WinStyle.Button("返回会话", () => ReturnSessionRequested?.Invoke(this, EventArgs.Empty),
            WinStyle.ButtonKind.Secondary, "chevron.left", compact: true)
        {
            Hidden = true,
        };

        var directReadyBtn = new WinStyle.Button("本机托管就绪", () => _vm.RequestOpenDirectDiagnostics(),
            WinStyle.ButtonKind.Subtle, "checkmark.circle.fill", compact: true, iconTint: NSColor.SystemGreen);
        var discoverBtn = new WinStyle.Button("重新发现", () => _ = _vm.RefreshOnlineP2pPeersAsync(),
            WinStyle.ButtonKind.Secondary, "arrow.triangle.2.circlepath", compact: true);
        var refreshBtn = new WinStyle.Button("刷新", () => _ = RefreshAsync(),
            WinStyle.ButtonKind.Secondary, "arrow.clockwise", compact: true);
        var newConnBtn = new WinStyle.Button("新建连接", () => NewConnectionRequested?.Invoke(this, EventArgs.Empty),
            WinStyle.ButtonKind.Primary, "plus", compact: true);

        var toggleInspBtn = new NSButton
        {
            Image = NSImage.GetSystemSymbol("sidebar.right", null),
            Bordered = false,
            ToolTip = "折叠 / 展开右侧详情检查器",
            SymbolConfiguration = NSImageSymbolConfiguration.Create(13.5f, NSFontWeight.Regular),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        toggleInspBtn.WidthAnchor.ConstraintEqualTo(26).Active = true;
        toggleInspBtn.HeightAnchor.ConstraintEqualTo(26).Active = true;
        toggleInspBtn.Activated += (_, _) => ToggleInspectorRequested?.Invoke(this, EventArgs.Empty);

        var spacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        spacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);

        var titleRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        titleRow.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        titleRow.AddArrangedSubview(toggleSideBtn);
        titleRow.AddArrangedSubview(_title);
        titleRow.AddArrangedSubview(_subtitle);
        titleRow.AddArrangedSubview(_groupPill);
        titleRow.AddArrangedSubview(_returnSessionBtn);
        titleRow.AddArrangedSubview(spacer);
        titleRow.AddArrangedSubview(directReadyBtn);
        titleRow.AddArrangedSubview(discoverBtn);
        titleRow.AddArrangedSubview(refreshBtn);
        titleRow.AddArrangedSubview(newConnBtn);
        titleRow.AddArrangedSubview(toggleInspBtn);

        var header = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        header.AddSubview(titleRow);
        header.AddSubview(_filterBar);
        header.AddSubview(_recentRange);
        _recentRange.TranslatesAutoresizingMaskIntoConstraints = false;

        var trTrail = titleRow.TrailingAnchor.ConstraintEqualTo(header.TrailingAnchor, -14);
        trTrail.Priority = 750;
        var fbTrail = _filterBar.TrailingAnchor.ConstraintLessThanOrEqualTo(header.TrailingAnchor, -14);
        fbTrail.Priority = 750;

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            titleRow.TopAnchor.ConstraintEqualTo(header.TopAnchor, 10),
            titleRow.LeadingAnchor.ConstraintEqualTo(header.LeadingAnchor, 14),
            trTrail,

            _filterBar.TopAnchor.ConstraintEqualTo(titleRow.BottomAnchor, 8),
            _filterBar.LeadingAnchor.ConstraintEqualTo(header.LeadingAnchor, 14),
            fbTrail,
            _filterBar.BottomAnchor.ConstraintEqualTo(header.BottomAnchor, -9),

            _recentRange.CenterYAnchor.ConstraintEqualTo(_filterBar.CenterYAnchor),
            _recentRange.LeadingAnchor.ConstraintEqualTo(header.LeadingAnchor, 14),
        });

        var root = new ListHostView(this) { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        root.AddSubview(header);
        root.AddSubview(_headerSep);
        root.AddSubview(_flatScroll);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            header.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            header.TopAnchor.ConstraintEqualTo(root.TopAnchor),

            _headerSep.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            _headerSep.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            _headerSep.TopAnchor.ConstraintEqualTo(header.BottomAnchor),
            _headerSep.HeightAnchor.ConstraintEqualTo(1),

            _flatScroll.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            _flatScroll.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            _flatScroll.TopAnchor.ConstraintEqualTo(_headerSep.BottomAnchor),
            _flatScroll.BottomAnchor.ConstraintEqualTo(root.BottomAnchor),
        });

        _title.StringValue = "连接工作台";
        RefreshSubtitle();
        View = root;
        RefreshTheme();
    }

    public void FocusSearch() => View.Window?.MakeFirstResponder(_inlineSearch);

    public void UpdateReturnSession(string? sessionTitle)
    {
        _returnSessionBtn.Hidden = string.IsNullOrWhiteSpace(sessionTitle);
    }

    public void RefreshTheme()
    {
        if (View is null) return;
        Palette.With(View, () =>
        {
            View.Layer!.BackgroundColor = Palette.BgWorkspace(View).CGColor;
            _headerSep.Layer!.BackgroundColor = Palette.StrokeSubtle(View).CGColor;
        });
    }

    private sealed class ListHostView(ConnectionListPane owner) : NSView
    {
        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            owner.RefreshTheme();
        }
    }

    // ── 模式切换 ────────────────────────────────────────────────

    /// <summary>重新从数据源加载（新建 / 编辑连接后刷新用，也是首次进入本页时的入口）。</summary>
    public async Task RefreshAsync()
    {
        await _vm.LoadAsync();
        if (_hydrate is not null) await _hydrate();
        _recentRange.Hidden = _vm.Filter != ConnectionFilter.Recent;
        _filterBar.Hidden = _vm.Filter == ConnectionFilter.Recent;
        _groupPill.Hidden = !_vm.HasGroupFilter;
        _groupPillLabel.StringValue = _vm.ViewTitle;
        RefreshSubtitle();
        SelectFirstRow();
    }

    /// <summary>工具栏搜索框联动：写入 VM 搜索词，ApplyFilter 会自动刷新 vm.Items。</summary>
    public void ApplySearch(string text) => _vm.SearchText = text;

    /// <summary>切到指定的智能视图（外部——如首页「查看全部收藏」、设置里的默认页面——都走这个入口）。</summary>
    public Task SetView(ConnectionListView view, bool refresh = true)
    {
        _vm.SelectedSmartView = view switch
        {
            ConnectionListView.Favorites => _vm.SmartViews[1],
            ConnectionListView.Recent => _vm.SmartViews[2],
            _ => _vm.SmartViews[0],
        };
        return refresh ? RefreshAsync() : Task.CompletedTask;
    }

    /// <summary>默认选中列表第一项，并触发选中事件——进入工作台时详情栏就有内容，
    /// 不会停在「选择一个连接」的空态。
    /// <para>
    /// 必须排到下一轮 runloop：<see cref="FlatListSource.Reload"/> 自己是
    /// BeginInvokeOnMainThread 派发的，紧跟着同步选中时表格还没重新加载、行数是 0，
    /// SelectRow 直接落空（真实事故：进入工作台详情栏一直空白，手动点一下才正常）。
    /// </para></summary>
    private void SelectFirstRow() => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
    {
        if (_vm.Items.Count == 0 || _flat.RowCount == 0)
        {
            return;
        }

        if (_flat.SelectedRow < 0)
        {
            _flat.SelectRow(0, byExtendingSelection: false);
        }

        if (_flatSource?.Selected is { } sel)
        {
            _flatSource.SelectItem(sel.Id);
            ConnectionSelected?.Invoke(this, sel);
        }
    });

    /// <summary>页头副标题：全量统计（对齐 Windows「N 台设备 · M 台在线」，探测关闭时只报总量）。</summary>
    private void RefreshSubtitle() => _subtitle.StringValue = _vm.WorkbenchSubtitle;

    private void ActivateFlat()
    {
        if (_flatSource?.Selected is { } c) ConnectionActivated?.Invoke(this, c);
    }

    // ── 右键菜单：连接列表 ──────────────────────────────────────────

    private sealed class ConnectionRowMenu : NSMenuDelegate
    {
        private readonly ConnectionListPane _pane;
        public ConnectionRowMenu(ConnectionListPane pane) => _pane = pane;

        public override void MenuWillOpen(NSMenu menu)
        {
            menu.RemoveAllItems();
            var row = (int)_pane._flat.ClickedRow;
            if (row < 0 || row >= _pane._vm.Items.Count)
            {
                _pane.FillBlankMenu(menu);
                return;
            }
            _pane._flat.SelectRow(row, byExtendingSelection: false);
            _pane.FillConnectionMenu(menu, _pane._vm.Items[row]);
        }
    }

    /// <summary>用户从右键菜单请求打开 SFTP 文件传输。</summary>
    public event EventHandler<ConnectionItemViewModel>? FileTransferRequested;

    /// <summary>空白区域右键菜单（对齐 Windows <c>ConnectionsBlankMenu</c>）。</summary>
    private void FillBlankMenu(NSMenu menu)
    {
        menu.AddItem(WinStyle.MenuItem("新建连接…", () => NewConnectionRequested?.Invoke(this, EventArgs.Empty), "plus"));
        menu.AddItem(WinStyle.MenuItem("新建凭据…", () => NewCredentialRequested?.Invoke(this, EventArgs.Empty), "key"));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(WinStyle.MenuItem("重新发现托管设备", () => _ = _vm.RefreshOnlineP2pPeersAsync(), "dot.radiowaves.left.and.right"));
        menu.AddItem(WinStyle.MenuItem("刷新列表", () => _ = RefreshAsync(), "arrow.clockwise"));
    }

    /// <summary>
    /// 装配单条连接的完整操作菜单（1:1 对齐 Windows <c>ConnectionsPage.xaml</c> 行右键菜单）。
    /// 右键菜单和行尾「⋯」按钮共用同一处，统一配 SF Symbol 图标与危险项标红。
    /// </summary>
    private void FillConnectionMenu(NSMenu menu, ConnectionItemViewModel conn)
    {
        if (conn.IsLocalSelfDevice)
        {
            menu.AddItem(WinStyle.MenuItem("查看本机直连诊断…", () => _vm.RequestOpenDirectDiagnostics(), "stethoscope"));
            menu.AddItem(WinStyle.MenuItem("刷新托管设备", () => _ = _vm.RefreshOnlineP2pPeersAsync(), "arrow.clockwise"));
            return;
        }

        var profile = conn.Profile;
        var isActive = conn.IsConnected || conn.HasActiveSession;

        // ── 1. 连接与会话动作 ──
        menu.AddItem(WinStyle.MenuItem(
            isActive ? "切换到会话" : "连接",
            () => ConnectionActivated?.Invoke(this, conn),
            isActive ? "arrow.up.forward.app" : "play.fill"));

        if (!conn.IsTransientP2pPeer)
        {
            menu.AddItem(WinStyle.MenuItem("新建会话", () => _vm.NewSessionCommand.Execute(conn), "plus.rectangle.on.rectangle"));
        }

        if (conn.CanConnectDirect)
        {
            menu.AddItem(WinStyle.MenuItem("直接连接（跳过跳转主机）", () => _vm.ConnectDirectCommand.Execute(conn), "arrow.right.circle"));
        }

        if (isActive)
        {
            menu.AddItem(WinStyle.MenuItem("重新连接", () => RunConnItem(_vm.ReconnectItemCommand, conn), "arrow.clockwise"));
            menu.AddItem(WinStyle.MenuItem("断开连接", () => RunConnItem(_vm.DisconnectItemCommand, conn), "xmark.circle", danger: true));
        }

        // ── 2. 高速画面与协议回退 ──
        if (profile.Protocol == Core.Models.ProtocolType.Rdp && !profile.Vmware.Enabled)
        {
            var wsSub = new NSMenu();
            if (_vm.CanOpenWinStream(conn))
            {
                wsSub.AddItem(WinStyle.MenuItem("高速画面直连 (WinStream)", () => _vm.OpenWinStreamForItem(conn), "bolt.fill"));
                wsSub.AddItem(WinStyle.MenuItem("以标准 RDP 连接", () => _vm.OpenStandardRdpForItem(conn), "display"));
            }
            if (profile.Network.P2pTargetDeviceId is null)
            {
                wsSub.AddItem(WinStyle.MenuItem("经局域网 / SSH 隧道连接 (WinStream)", () => _vm.OpenWinStreamTunnelForRowCommand.Execute(conn), "bolt.horizontal"));
            }
            if (wsSub.Count > 0)
            {
                menu.AddItem(WinStyle.SubmenuItem("Windows 高速画面", wsSub, "bolt.fill"));
            }
        }

        if (profile.Protocol == Core.Models.ProtocolType.Vnc && !profile.Vmware.Enabled)
        {
            var msSub = new NSMenu();
            msSub.AddItem(WinStyle.MenuItem("启用 / 配置 Mac 高速画面…", () => RunConnItem(_vm.EnableMacStreamWizardForRowCommand, conn), "bolt.fill"));
            if (profile.Vnc.MacStream.IsDeployed || profile.Network.P2pTargetDeviceId is not null)
            {
                msSub.AddItem(WinStyle.MenuItem("以标准 VNC 连接", () => _vm.OpenStandardVncForRowCommand.Execute(conn), "rectangle.on.rectangle"));
                if (profile.Vnc.MacStream.IsDeployed)
                {
                    msSub.AddItem(WinStyle.MenuItem("经局域网 / SSH 隧道连接", () => _vm.OpenMacStreamTunnelForRowCommand.Execute(conn), "bolt.horizontal"));
                    msSub.AddItem(WinStyle.MenuItem(
                        profile.Network.P2pTargetDeviceId is not null ? "停用对等直连 (P2P)" : "启用对等直连 (P2P)",
                        () => RunConnItem(
                            profile.Network.P2pTargetDeviceId is not null
                                ? _vm.DisableMacP2pForRowCommand
                                : _vm.EnableMacP2pForRowCommand,
                            conn),
                        "dot.radiowaves.left.and.right"));
                    msSub.AddItem(NSMenuItem.SeparatorItem);
                    msSub.AddItem(WinStyle.MenuItem("检测远端轻代理", () => RunConnItem(_vm.ProbeMacStreamForRowCommand, conn), "stethoscope"));
                    msSub.AddItem(WinStyle.MenuItem("重启远端轻代理", () => RunConnItem(_vm.RestartMacStreamForRowCommand, conn), "arrow.clockwise"));
                    msSub.AddItem(WinStyle.MenuItem("重新部署 / 更新轻代理", () => RunConnItem(_vm.DeployMacStreamForRowCommand, conn), "arrow.down.circle"));
                    msSub.AddItem(WinStyle.MenuItem("卸载远端轻代理…", () => RunConnItem(_vm.UninstallMacStreamForRowCommand, conn), "trash", danger: true));
                }
            }
            menu.AddItem(WinStyle.SubmenuItem("Mac 高速画面", msSub, "bolt.fill"));
        }

        if (conn.IsTransientP2pPeer)
        {
            if (conn.SupportsFileTransfer)
            {
                menu.AddItem(NSMenuItem.SeparatorItem);
                menu.AddItem(WinStyle.MenuItem("文件传输 (P2P)…", () => FileTransferRequested?.Invoke(this, conn), "folder"));
            }
            menu.AddItem(NSMenuItem.SeparatorItem);
            menu.AddItem(WinStyle.MenuItem("保存到我的连接", () => RunAsync(() => _vm.SaveTransientP2pItemAsync(conn)), "plus.circle"));
            menu.AddItem(WinStyle.MenuItem("刷新托管设备", () => _ = _vm.RefreshOnlineP2pPeersAsync(), "arrow.clockwise"));
            return;
        }

        if (profile.Network.P2pTargetDeviceId is not null)
        {
            menu.AddItem(WinStyle.MenuItem("解除托管绑定", () => RunConnItem(_vm.UnbindP2pTargetForRowCommand, conn), "link.badge.minus", danger: true));
        }

        // ── 3. 工具与辅助 ──
        menu.AddItem(NSMenuItem.SeparatorItem);
        if (conn.SupportsFileTransfer)
        {
            var transferLabel = profile.FileTransfer.ResolveChannel(profile) switch
            {
                Core.Models.FileTransferChannel.P2pFile => "文件传输 (P2P)…",
                Core.Models.FileTransferChannel.Sftp => "文件传输 (SFTP)…",
                Core.Models.FileTransferChannel.Smb => "文件传输 (SMB)…",
                _ => "文件传输…",
            };
            menu.AddItem(WinStyle.MenuItem(transferLabel, () => FileTransferRequested?.Invoke(this, conn), "folder"));
        }
        menu.AddItem(WinStyle.MenuItem("测试连接…", () => RunConnItem(_vm.TestConnectionCommand, conn), "waveform.path.ecg"));
        if (_vm.SupportsWake && !string.IsNullOrWhiteSpace(profile.Network.MacAddress))
        {
            menu.AddItem(WinStyle.MenuItem("网络唤醒 (WOL)", () => RunConnItem(_vm.WakeCommand, conn), "power"));
        }
        if (!string.IsNullOrWhiteSpace(conn.CopyableAddress))
        {
            menu.AddItem(WinStyle.MenuItem($"复制地址 ({conn.CopyableAddress})", () =>
            {
                var pb = NSPasteboard.GeneralPasteboard;
                pb.ClearContents();
                pb.WriteObjects([(Foundation.NSString)conn.CopyableAddress]);
            }, "doc.on.doc"));
        }

        // ── 4. 编辑与组织 ──
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(WinStyle.MenuItem("编辑连接…", () => RunConnItem(_vm.EditCommand, conn), "pencil"));
        menu.AddItem(WinStyle.MenuItem("创建副本", () => RunConnItem(_vm.DuplicateCommand, conn), "plus.square.on.square"));
        menu.AddItem(WinStyle.MenuItem(
            conn.IsFavorite ? "取消收藏" : "收藏",
            () => RunConnItem(_vm.ToggleFavoriteCommand, conn),
            conn.IsFavorite ? "star.slash" : "star"));

        // 移动到分组（勾选当前所在分组）
        var moveSub = new NSMenu();
        foreach (var t in _vm.GroupTargets)
        {
            var target = t;
            var isCurrent = profile.GroupId == target.GroupId;
            moveSub.AddItem(WinStyle.MenuItem(
                new string(' ', target.Depth * 2) + target.Name,
                () => RunMoveToGroup(conn, target.GroupId),
                checkedState: isCurrent));
        }
        menu.AddItem(WinStyle.SubmenuItem("移动到分组", moveSub, "folder", enabled: moveSub.Count > 0));

        // 更改凭据（快速切换已保存凭据，免开完整编辑框；使用内存缓存避免阻塞 AppKit 主线程）
        if (_credentials is not null)
        {
            var credSub = new NSMenu();
            var allCreds = _cachedCredentials;
            var matching = allCreds
                .Where(cr => IsCredentialCompatible(profile.Protocol, cr.Type))
                .OrderBy(cr => cr.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            foreach (var cr in matching)
            {
                var cid = cr.Id;
                var label = string.IsNullOrEmpty(cr.Username) ? cr.Name : $"{cr.Name}  ({cr.Username})";
                credSub.AddItem(WinStyle.MenuItem(
                    label,
                    () => RunAsync(() => _vm.ChangeCredentialAsync(conn, cid)),
                    checkedState: profile.CredentialId == cid));
            }
            if (profile.CredentialId is not null)
            {
                if (credSub.Count > 0) credSub.AddItem(NSMenuItem.SeparatorItem);
                credSub.AddItem(WinStyle.MenuItem("清除凭据", () => RunAsync(() => _vm.ChangeCredentialAsync(conn, null)), "xmark.circle"));
            }
            if (credSub.Count == 0)
            {
                credSub.AddItem(WinStyle.MenuItem("暂无匹配凭据", () => { }, enabled: false));
            }
            // 后台顺便刷新一次缓存，供下次右键立即可见最新凭据
            _ = Task.Run(async () =>
            {
                try { _cachedCredentials = await _credentials.GetAllAsync().ConfigureAwait(false); }
                catch { }
            });
            menu.AddItem(WinStyle.SubmenuItem("更改凭据", credSub, "key"));
        }

        // SSH 跳转主机（非 VMware 时提供快速指定/切换/清除）
        if (!profile.Vmware.Enabled)
        {
            var jumpSub = new NSMenu();
            var candidates = _vm.GetJumpHostCandidates(conn);
            jumpSub.AddItem(WinStyle.MenuItem(
                "不使用跳转主机（直连）",
                () => RunAsync(() => _vm.SetJumpConnectionForRowAsync(conn, null)),
                checkedState: profile.Network.JumpConnectionId is null));
            if (candidates.Count > 0)
            {
                jumpSub.AddItem(NSMenuItem.SeparatorItem);
                foreach (var j in candidates)
                {
                    var jid = j.Id;
                    jumpSub.AddItem(WinStyle.MenuItem(
                        $"{j.Name}  ({j.Host}:{j.Port})",
                        () => RunAsync(() => _vm.SetJumpConnectionForRowAsync(conn, jid)),
                        checkedState: profile.Network.JumpConnectionId == jid));
                }
            }
            menu.AddItem(WinStyle.SubmenuItem("SSH 跳转主机", jumpSub, "point.topleft.down.curvedto.point.bottomright.up"));
        }

        // ── 5. 危险操作 ──
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(WinStyle.MenuItem("删除连接…", () => RunConnItem(_vm.DeleteCommand, conn), "trash", danger: true));
    }

    private static bool IsCredentialCompatible(Core.Models.ProtocolType protocol, Core.Models.CredentialType credType) => protocol switch
    {
        Core.Models.ProtocolType.Rdp => credType is Core.Models.CredentialType.WindowsDomain or Core.Models.CredentialType.LocalPassword,
        Core.Models.ProtocolType.Ssh => credType is Core.Models.CredentialType.SshPassword or Core.Models.CredentialType.SshPrivateKey or Core.Models.CredentialType.LocalPassword,
        Core.Models.ProtocolType.Vnc => credType is Core.Models.CredentialType.VncPassword or Core.Models.CredentialType.LocalPassword,
        _ => true,
    };

    private async void RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            await RefreshAsync();
        }
        catch { }
    }

    private async void RunConnItem(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command, ConnectionItemViewModel conn)
    {
        // async void：任何异常逃逸都会变成进程级崩溃，刷新也得包进来。
        try
        {
            await command.ExecuteAsync(conn);
            await RefreshAsync();
        }
        catch
        {
            // 命令内部已负责用户提示。
        }
    }

    private async void RunMoveToGroup(ConnectionItemViewModel conn, Guid? groupId)
    {
        // async void：任何异常逃逸都会变成进程级崩溃，刷新也得包进来。
        try
        {
            await _vm.MoveConnectionToGroupAsync(conn, groupId);
            await RefreshAsync();
        }
        catch
        {
            // VM 内部已负责用户提示。
        }
    }

    /// <summary>标签下拉的选项随 VM.TagFilterOptions（LoadAsync 重建）变化，需要整体重建菜单项。</summary>
    private void RebuildTagPopup()
    {
        var previous = _vm.TagFilter;
        _tagPopup.RemoveAllItems();
        foreach (var opt in _vm.TagFilterOptions) _tagPopup.AddItem(opt.Name);
        var index = _vm.TagFilterOptions.ToList().IndexOf(previous);
        _tagPopup.SelectItem(index < 0 ? 0 : index);
    }

    // ── helpers ─────────────────────────────────────────────────

    private static NSPopUpButton FilterPopup() => new(CoreGraphics.CGRect.Empty, pullsDown: false)
    {
        ControlSize = NSControlSize.Small,
        Font = NSFont.SystemFontOfSize(11),
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static string ProtocolFilterLabel(ProtocolFilterOption option) => option switch
    {
        ProtocolFilterOption.Rdp => "RDP",
        ProtocolFilterOption.Ssh => "SSH",
        ProtocolFilterOption.Vnc => "VNC",
        _ => "全部协议",
    };

    private static string PresenceFilterLabel(PresenceFilterOption option) => option switch
    {
        PresenceFilterOption.Online => "仅在线",
        PresenceFilterOption.Offline => "仅离线",
        _ => "全部状态",
    };

    private static string SortModeLabel(ConnectionSortMode mode) => mode switch
    {
        ConnectionSortMode.LastConnected => "按最近连接排序",
        ConnectionSortMode.Protocol => "按协议排序",
        _ => "按名称排序",
    };

    private static NSScrollView Scroll(NSView doc) => new()
    {
        DocumentView = doc,
        DrawsBackground = false,
        HasVerticalScroller = true,
        AutomaticallyAdjustsContentInsets = true,
    };

    private static NSTextField Heading() => new()
    {
        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(15, NSFontWeight.Bold),
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static NSTextField Sub() => new()
    {
        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(11),
        TextColor = NSColor.SecondaryLabel,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };
}
