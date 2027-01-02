using AppKit;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 主窗口第二列：连接资源导航，一比一对齐 Windows 版 <c>ConnectionResourceTree.xaml</c>——
/// 独立的一栏，只负责「智能视图」（所有设备 / 收藏 / 最近连接）+「分组」摊平导航树的筛选，
/// 不显示任何连接行本身（那是第三列 <see cref="ConnectionListPane"/> 的职责）。
/// </summary>
public sealed class ConnectionResourcePane : NSViewController
{
    private readonly ConnectionsPageViewModel _vm;

    private readonly NSTableView _smartTable = new();
    private readonly NSTableView _groupTable = new();
    private readonly NSScrollView _smartScroll;
    private readonly NSScrollView _groupScroll;
    private NSButton _addGroup = null!;
    private readonly Dictionary<NavSidebar.Item, SideNavRow> _infraRows = new();
    private readonly NSView _rightLine = new() { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
    private NavSidebar.Item _activePage = NavSidebar.Item.Connections;
    private bool _syncingHighlight;
    private int _syncHighlightQueued;

    private SmartViewSource? _smartSource;
    private GroupNavSource? _groupSource;

    /// <summary>用户点击左侧栏基础设施或底部页面导航（首页 / 虚拟化 / 反向隧道 / 凭据 / 帮助 / 关于 / 设置）。</summary>
    public event EventHandler<NavSidebar.Item>? PageRequested;

    public ConnectionResourcePane(ConnectionsPageViewModel vm)
    {
        _vm = vm;

        // ── 智能视图（所有设备 / 收藏 / 最近连接 / 托管设备）────────
        _smartTable.HeaderView = null;
        _smartTable.SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.Regular;
        _smartTable.RowSizeStyle = NSTableViewRowSizeStyle.Custom;
        _smartTable.RowHeight = SmartViewSource.RowHeight;
        _smartTable.BackgroundColor = NSColor.Clear;
        _smartTable.Style = NSTableViewStyle.Plain;
        _smartTable.FocusRingType = NSFocusRingType.None;
        _smartTable.ColumnAutoresizingStyle = NSTableViewColumnAutoresizingStyle.LastColumnOnly;
        _smartTable.AddColumn(new NSTableColumn("c") { Width = 80, ResizingMask = NSTableColumnResizing.Autoresizing });
        _smartSource = new SmartViewSource(_smartTable, _vm, () => _activePage == NavSidebar.Item.Connections);
        _smartSource.SelectionChanged += (_, _) =>
        {
            if (_syncingHighlight) return;
            if (_smartSource!.Selected is { } opt)
            {
                _vm.SelectedSmartView = opt;
                if (_activePage != NavSidebar.Item.Connections)
                {
                    _activePage = NavSidebar.Item.Connections;
                    foreach (var row in _infraRows.Values) row.SetSelected(false);
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                        PageRequested?.Invoke(this, NavSidebar.Item.Connections));
                }
            }
        };
        _smartTable.IntercellSpacing = new CoreGraphics.CGSize(0, 0);
        _smartScroll = Scroll(_smartTable);
        _smartScroll.HasVerticalScroller = false;
        _smartScroll.VerticalScrollElasticity = NSScrollElasticity.None;
        _smartScroll.TranslatesAutoresizingMaskIntoConstraints = false;
        _smartScroll.HeightAnchor.ConstraintEqualTo(SmartViewSource.RowHeight * _vm.SmartViews.Count).Active = true;

        // ── 分组导航（可滚动，行数不定）─────────────────────────────
        _groupTable.HeaderView = null;
        _groupTable.SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.Regular;
        _groupTable.RowSizeStyle = NSTableViewRowSizeStyle.Custom;
        _groupTable.RowHeight = 28;
        _groupTable.IntercellSpacing = new CoreGraphics.CGSize(0, 0);
        _groupTable.BackgroundColor = NSColor.Clear;
        _groupTable.Style = NSTableViewStyle.Plain;
        _groupTable.FocusRingType = NSFocusRingType.None; // 同上：关掉整表的焦点框
        _groupTable.ColumnAutoresizingStyle = NSTableViewColumnAutoresizingStyle.LastColumnOnly; // 同上：列宽跟随表格
        _groupTable.AddColumn(new NSTableColumn("c") { Width = 80, ResizingMask = NSTableColumnResizing.Autoresizing });
        _groupSource = new GroupNavSource(_groupTable, _vm.FlatTreeNodes);
        _groupSource.SelectionChanged += (_, _) =>
        {
            if (_syncingHighlight) return;
            if (_groupSource!.Selected is { } node)
            {
                _vm.SelectedGroupNode = node;
                if (_activePage != NavSidebar.Item.Connections)
                {
                    _activePage = NavSidebar.Item.Connections;
                    foreach (var row in _infraRows.Values) row.SetSelected(false);
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                        PageRequested?.Invoke(this, NavSidebar.Item.Connections));
                }
            }
        };

        // 每次 LoadAsync 都会重建 FlatTreeNodes，两张表随之 ReloadData——重载会清掉
        // 选中态，而此时 VM 里的 SelectedSmartView 往往没变（还是「所有设备」），
        // 不会触发下面那个 PropertyChanged，高亮就补不回来。这里在重载后补一次。
        _vm.FlatTreeNodes.CollectionChanged += (_, _) => QueueSyncSelectionHighlight();
        _groupTable.Menu = new NSMenu { Delegate = new GroupRowMenu(this) };
        _groupScroll = Scroll(_groupTable);
        _groupScroll.TranslatesAutoresizingMaskIntoConstraints = false;

        _addGroup = new NSButton
        {
            Image = NSImage.GetSystemSymbol("plus", null),
            Bordered = false,
            ToolTip = "新建分组",
            SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Medium),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _addGroup.WidthAnchor.ConstraintEqualTo(22).Active = true;
        _addGroup.HeightAnchor.ConstraintEqualTo(22).Active = true;
        _addGroup.Activated += (_, _) => _ = RunGroupCreateAsync();

        // 外部（VM.SelectedSmartView / SelectedGroupNode 变化）驱动这里的高亮——
        // 与第三列（ConnectionListPane）各自订阅同一个 VM，互不引用。
        _vm.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(_vm.SelectedSmartView):
                case nameof(_vm.SelectedGroupNode):
                    QueueSyncSelectionHighlight();
                    break;
            }
        };

        var titleLabel = new NSTextField
        {
            StringValue = "连接资源",
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(11.5f, NSFontWeight.Semibold),
            TextColor = NSColor.SecondaryLabel,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var titleSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        titleSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        var titleRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        titleRow.AddArrangedSubview(titleLabel);
        titleRow.AddArrangedSubview(titleSpacer);
        titleRow.AddArrangedSubview(_addGroup);

        var infraStack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        foreach (var (navItem, label, sym, iconKey, jumpArrow) in new[]
        {
            (NavSidebar.Item.Home, "首页", "house", "ResourceIcon.Home", false),
            (NavSidebar.Item.Vmware, "虚拟化", "server.rack", "DeviceIcon.EsxiHost", true),
            (NavSidebar.Item.Tunnels, "反向隧道", "arrow.left.arrow.right", "ResourceIcon.Tunnel", true),
            (NavSidebar.Item.Credentials, "凭据", "key", "Id.Credential", true),
        })
        {
            var row = new SideNavRow(label, sym, () =>
            {
                SetActivePage(navItem);
                PageRequested?.Invoke(this, navItem);
            }, vectorIconKey: iconKey, showJumpArrow: jumpArrow);
            _infraRows[navItem] = row;
            infraStack.AddArrangedSubview(row);
            var rw = row.WidthAnchor.ConstraintEqualTo(infraStack.WidthAnchor);
            rw.Priority = (float)NSLayoutPriority.DefaultHigh;
            rw.Active = true;
        }

        var header = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 6,
            EdgeInsets = new NSEdgeInsets(10, 10, 6, 10),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        header.AddArrangedSubview(titleRow);
        var c1 = titleRow.WidthAnchor.ConstraintEqualTo(header.WidthAnchor, 1, -20); c1.Priority = 750; c1.Active = true;
        header.AddArrangedSubview(_smartScroll);
        var c2 = _smartScroll.WidthAnchor.ConstraintEqualTo(header.WidthAnchor, 1, -20); c2.Priority = 750; c2.Active = true;
        var sep1 = Divider();
        header.AddArrangedSubview(sep1);
        var c3 = sep1.WidthAnchor.ConstraintEqualTo(header.WidthAnchor, 1, -20); c3.Priority = 750; c3.Active = true;
        header.AddArrangedSubview(infraStack);
        var c4 = infraStack.WidthAnchor.ConstraintEqualTo(header.WidthAnchor, 1, -20); c4.Priority = 750; c4.Active = true;
        var sep2 = Divider();
        header.AddArrangedSubview(sep2);
        var c5 = sep2.WidthAnchor.ConstraintEqualTo(header.WidthAnchor, 1, -20); c5.Priority = 750; c5.Active = true;
        header.AddArrangedSubview(SectionLabel("分组"));

        // 底部轻量导航条：帮助 / 关于 / 设置
        var footerBar = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Distribution = NSStackViewDistribution.FillEqually,
            Spacing = 4,
            EdgeInsets = new NSEdgeInsets(6, 8, 8, 8),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        foreach (var (navItem, label, sym, iconKey) in new[]
        {
            (NavSidebar.Item.Help, "帮助", "questionmark.circle", "Id.QuickStart"),
            (NavSidebar.Item.About, "关于", "info.circle", "Id.Info"),
            (NavSidebar.Item.Settings, "设置", "gearshape", "ResourceIcon.Settings"),
        })
        {
            var row = new SideNavRow(label, sym, () =>
            {
                SetActivePage(navItem);
                PageRequested?.Invoke(this, navItem);
            }, compact: true, vectorIconKey: iconKey);
            _infraRows[navItem] = row;
            footerBar.AddArrangedSubview(row);
        }
        var footerSep = Divider();

        var root = new SidebarHostView(this) { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };
        root.AddSubview(header);
        root.AddSubview(_groupScroll);
        root.AddSubview(footerSep);
        root.AddSubview(footerBar);
        root.AddSubview(_rightLine);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(root.TopAnchor),
            header.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            header.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -1),

            _groupScroll.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 2),
            _groupScroll.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor, 10),
            _groupScroll.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -10),
            _groupScroll.BottomAnchor.ConstraintEqualTo(footerSep.TopAnchor, -4),

            footerSep.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            footerSep.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -1),
            footerSep.BottomAnchor.ConstraintEqualTo(footerBar.TopAnchor),

            footerBar.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            footerBar.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor, -1),
            footerBar.BottomAnchor.ConstraintEqualTo(root.BottomAnchor),

            _rightLine.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            _rightLine.TopAnchor.ConstraintEqualTo(root.TopAnchor),
            _rightLine.BottomAnchor.ConstraintEqualTo(root.BottomAnchor),
            _rightLine.WidthAnchor.ConstraintEqualTo(1),
        });

        View = root;
        RefreshTheme();
    }

    public void SetActivePage(NavSidebar.Item page)
    {
        _activePage = page;
        foreach (var (k, row) in _infraRows)
            row.SetSelected(k == page);
        _syncingHighlight = true;
        try
        {
            if (page != NavSidebar.Item.Connections)
            {
                _smartSource?.SelectRowFor(null);
                _groupSource?.SelectRowFor(null);
            }
            else
            {
                SyncSelectionHighlight();
            }
        }
        finally
        {
            _syncingHighlight = false;
        }
    }

    public void RefreshTheme()
    {
        if (View is null) return;
        Palette.With(View, () =>
        {
            View.Layer!.BackgroundColor = Palette.SidebarBg(View).CGColor;
            _rightLine.Layer!.BackgroundColor = Palette.StrokeSubtle(View).CGColor;
            _addGroup.ContentTintColor = Palette.TextSecondary(View);
        });
        foreach (var row in _infraRows.Values) row.RefreshTheme();
    }

    private sealed class SidebarHostView(ConnectionResourcePane owner) : NSView
    {
        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            owner.RefreshTheme();
        }
    }

    public void UpdateInfraCounts(int vmwareCount, int credentialCount)
    {
        if (_infraRows.TryGetValue(NavSidebar.Item.Vmware, out var vmRow))
            vmRow.SetBadge(vmwareCount.ToString());
        if (_infraRows.TryGetValue(NavSidebar.Item.Credentials, out var credRow))
            credRow.SetBadge(credentialCount.ToString());
    }

    private sealed class SideNavRow : NSView
    {
        private readonly Action _onClick;
        private readonly NSImageView _icon;
        private readonly bool _usesColorIcon;
        private readonly NSTextField _label;
        private readonly NSTextField? _badge;
        private readonly NSTextField? _arrow;
        private bool _selected;
        private bool _hover;
        private NSTrackingArea? _tracking;

        public SideNavRow(string title, string symbol, Action onClick, bool compact = false,
            string? vectorIconKey = null, bool showJumpArrow = false)
        {
            _onClick = onClick;
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            Layer!.CornerRadius = 6;

            var colorIcon = vectorIconKey is not null
                ? (vectorIconKey.StartsWith("Id.", StringComparison.Ordinal)
                    ? IdentityIconCatalog.Get(vectorIconKey)
                    : DeviceIconCatalog.Get(vectorIconKey))
                : null;
            _usesColorIcon = colorIcon is not null;

            _icon = new NSImageView
            {
                Image = colorIcon ?? NSImage.GetSystemSymbol(symbol, null),
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                SymbolConfiguration = colorIcon is null
                    ? NSImageSymbolConfiguration.Create(compact ? 12 : 13.5f, NSFontWeight.Regular)
                    : null,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _label = new NSTextField
            {
                StringValue = title,
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(compact ? 11.5f : 12.5f, NSFontWeight.Medium),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            AddSubview(_icon);
            AddSubview(_label);

            if (compact)
            {
                var box = new NSStackView
                {
                    Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                    Alignment = NSLayoutAttribute.CenterY,
                    Spacing = 4,
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                _icon.RemoveFromSuperview();
                _label.RemoveFromSuperview();
                _icon.WidthAnchor.ConstraintEqualTo(14).Active = true;
                _icon.HeightAnchor.ConstraintEqualTo(14).Active = true;
                box.AddArrangedSubview(_icon);
                box.AddArrangedSubview(_label);
                AddSubview(box);
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    HeightAnchor.ConstraintEqualTo(28),
                    box.CenterXAnchor.ConstraintEqualTo(CenterXAnchor),
                    box.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                });
            }
            else
            {
                var constraints = new List<NSLayoutConstraint>
                {
                    HeightAnchor.ConstraintEqualTo(29),
                    _icon.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 8),
                    _icon.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                    _icon.WidthAnchor.ConstraintEqualTo(16),
                    _icon.HeightAnchor.ConstraintEqualTo(16),
                    _label.LeadingAnchor.ConstraintEqualTo(_icon.TrailingAnchor, 8),
                    _label.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
                };

                if (showJumpArrow)
                {
                    _badge = new NSTextField
                    {
                        StringValue = string.Empty,
                        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                        Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular),
                        Alignment = NSTextAlignment.Right,
                        TranslatesAutoresizingMaskIntoConstraints = false,
                    };
                    _arrow = new NSTextField
                    {
                        StringValue = "↗",
                        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                        Font = NSFont.SystemFontOfSize(10),
                        TranslatesAutoresizingMaskIntoConstraints = false,
                    };
                    AddSubview(_badge);
                    AddSubview(_arrow);
                    constraints.Add(_arrow.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -8));
                    constraints.Add(_arrow.CenterYAnchor.ConstraintEqualTo(CenterYAnchor));
                    constraints.Add(_badge.TrailingAnchor.ConstraintEqualTo(_arrow.LeadingAnchor, -3));
                    constraints.Add(_badge.CenterYAnchor.ConstraintEqualTo(CenterYAnchor));
                    constraints.Add(_label.TrailingAnchor.ConstraintLessThanOrEqualTo(_badge.LeadingAnchor, -6));
                }
                else
                {
                    constraints.Add(_label.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -8));
                }

                NSLayoutConstraint.ActivateConstraints(constraints.ToArray());
            }

            RefreshTheme();
        }

        public void SetBadge(string text)
        {
            if (_badge is not null) _badge.StringValue = text;
        }

        public void SetSelected(bool selected) { _selected = selected; RefreshTheme(); }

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
        public override void MouseUp(NSEvent theEvent) => _onClick();

        public void RefreshTheme() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = _selected
                ? Palette.BgSelected(this).CGColor
                : (_hover ? Palette.BgHover(this).CGColor : NSColor.Clear.CGColor);
            _icon.ContentTintColor = _usesColorIcon ? null : (_selected ? Palette.BrandDefault(this) : Palette.TextSecondary(this));
            _label.TextColor = _selected ? Palette.BrandDefault(this) : Palette.TextPrimary(this);
            if (_badge is not null) _badge.TextColor = Palette.TextTertiary(this);
            if (_arrow is not null) _arrow.TextColor = Palette.TextTertiary(this);
        });
    }

    private void QueueSyncSelectionHighlight()
    {
        if (System.Threading.Interlocked.Exchange(ref _syncHighlightQueued, 1) != 0)
        {
            return;
        }

        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            System.Threading.Interlocked.Exchange(ref _syncHighlightQueued, 0);
            SyncSelectionHighlight();
        });
    }

    /// <summary>把两张导航表的高亮同步到 VM 的当前选择：智能视图与分组互斥，
    /// 选中谁就高亮谁、另一张清空。</summary>
    private void SyncSelectionHighlight()
    {
        if (_activePage != NavSidebar.Item.Connections) return;
        _syncingHighlight = true;
        try
        {
            if (_vm.SelectedGroupNode is { } node)
            {
                _groupSource?.SelectRowFor(node);
                _smartSource?.SelectRowFor(null);
                return;
            }

            _smartSource?.SelectRowFor(_vm.SelectedSmartView);
            _groupSource?.SelectRowFor(null);
        }
        finally
        {
            _syncingHighlight = false;
        }
    }

    // ── 右键菜单：分组导航 ──────────────────────────────────────────

    private sealed class GroupRowMenu : NSMenuDelegate
    {
        private readonly ConnectionResourcePane _pane;
        public GroupRowMenu(ConnectionResourcePane pane) => _pane = pane;

        public override void MenuWillOpen(NSMenu menu)
        {
            menu.RemoveAllItems();
            var row = _pane._groupTable.ClickedRow;
            if (_pane._groupSource?.RowObject(row) is not { } group)
            {
                menu.AddItem(WinStyle.MenuItem("新建分组…", () => _ = _pane.RunGroupCreateAsync(), "folder.badge.plus"));
                menu.AddItem(WinStyle.MenuItem("刷新分组", () => _ = _pane._vm.LoadAsync(), "arrow.clockwise"));
                return;
            }

            menu.AddItem(WinStyle.MenuItem("新建子分组…", () => _pane.RunGroupItem(_pane._vm.CreateChildGroupCommand, group), "folder.badge.plus"));
            if (!group.IsUngrouped)
            {
                menu.AddItem(WinStyle.MenuItem("重命名分组…", () => _pane.RunGroupItem(_pane._vm.RenameGroupCommand, group), "pencil"));
                menu.AddItem(NSMenuItem.SeparatorItem);
                menu.AddItem(WinStyle.MenuItem("删除分组…", () => _pane.RunGroupItem(_pane._vm.DeleteGroupCommand, group), "trash", danger: true));
            }
        }
    }

    private async void RunGroupItem(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command, ConnectionGroupNodeViewModel group)
    {
        // async void：任何异常逃逸都会变成进程级崩溃，刷新也得包进来。
        try
        {
            await command.ExecuteAsync(group);
            await _vm.LoadAsync();
        }
        catch
        {
            // 命令内部已负责用户提示。
        }
    }

    private async Task RunGroupCreateAsync()
    {
        try
        {
            await _vm.CreateGroupCommand.ExecuteAsync(null);
            await _vm.LoadAsync();
        }
        catch
        {
            // 命令内部已负责用户提示。
        }
    }

    // ── helpers ─────────────────────────────────────────────────

    private static NSScrollView Scroll(NSView doc) => new()
    {
        DocumentView = doc,
        DrawsBackground = false,
        HasVerticalScroller = true,
        AutomaticallyAdjustsContentInsets = true,
    };

    private static NSView Divider() => new NSBox
    {
        BoxType = NSBoxType.NSBoxSeparator,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static NSTextField SectionLabel(string text) => new()
    {
        StringValue = text,
        Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(11, NSFontWeight.Semibold),
        TextColor = NSColor.SecondaryLabel,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };
}
