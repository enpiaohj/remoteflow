using System.Collections.ObjectModel;
using AppKit;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 连接工作台第三列的核心：连接列表，对齐 Windows 版 <c>ConnectionsPage.xaml</c> 的
/// <c>ConnRowTemplate</c>——真正的多列表格（名称 / 主机 / 协议 / 标签 / 在线 / 最近连接 / 收藏），
/// 而不是单列复合卡片，可一眼扫出哪些在线、哪些离线。列的 Schema 由本类持有并在构造时
/// 装配到 <see cref="NSTableView"/> 上（含表头），调用方只负责把这张表放进布局。
/// </summary>
public sealed class FlatListSource : NSTableViewDelegate
{
    private readonly NSTableView _table;
    private readonly ObservableCollection<ConnectionItemViewModel> _items;
    private Guid _selectedId;
    private bool _suppressSelection;
    private int _reloadQueued;

    public FlatListSource(NSTableView table, ObservableCollection<ConnectionItemViewModel> items)
    {
        _table = table;
        _items = items;

        table.HeaderView = new NSTableHeaderView();
        table.ColumnAutoresizingStyle = NSTableViewColumnAutoresizingStyle.FirstColumnOnly;
        table.AddColumn(Column("name", "名称", 178, 136, 1000,
            NSTableColumnResizing.UserResizingMask | NSTableColumnResizing.Autoresizing));
        table.AddColumn(Column("host", "IP / 主机", 132, 98, 240, NSTableColumnResizing.UserResizingMask));
        table.AddColumn(Column("protocol", "协议", 68, 60, 84, NSTableColumnResizing.None));
        table.AddColumn(Column("tags", "标签", 70, 52, 160, NSTableColumnResizing.UserResizingMask));
        table.AddColumn(Column("group", "分组", 76, 54, 150, NSTableColumnResizing.UserResizingMask));
        table.AddColumn(Column("status", "状态", 74, 68, 94, NSTableColumnResizing.None));
        table.AddColumn(Column("recent", "最近连接", 90, 84, 112, NSTableColumnResizing.None));
        table.AddColumn(Column("ops", "操作", 94, 92, 98, NSTableColumnResizing.None));

        _table.DataSource = new RowCount(this);
        _table.Delegate = this;
        _items.CollectionChanged += (_, _) => Reload();
        Reload();
    }

    public ConnectionItemViewModel? Selected =>
        _table.SelectedRow >= 0 && _table.SelectedRow < _items.Count ? _items[(int)_table.SelectedRow] : null;

    public event EventHandler? SelectionChanged;

    /// <summary>行内编辑按钮点击。</summary>
    public event EventHandler<ConnectionItemViewModel>? EditRequested;

    /// <summary>行内文件传输按钮点击。</summary>
    public event EventHandler<ConnectionItemViewModel>? FileTransferRequested;

    /// <summary>收藏列点击星标：由调用方决定怎么落地（跑 VM 的 ToggleFavoriteCommand 并刷新）。</summary>
    public event EventHandler<ConnectionItemViewModel>? FavoriteToggleRequested;

    /// <summary>行尾「⋯」被点击：调用方在给定锚点视图下方弹出该行的操作菜单。</summary>
    public event EventHandler<(ConnectionItemViewModel Item, NSView Anchor)>? MoreRequested;

    public void SelectItem(Guid id)
    {
        _selectedId = id;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(RestoreSelection);
    }

    public void Reload()
    {
        if (Interlocked.Exchange(ref _reloadQueued, 1) != 0) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            Volatile.Write(ref _reloadQueued, 0);
            _table.ReloadData();
            RestoreSelection();
        });
    }

    private void RestoreSelection()
    {
        if (_items.Count == 0 || _table.RowCount == 0) return;
        var idx = 0;
        if (_selectedId != Guid.Empty)
        {
            idx = -1;
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Id == _selectedId)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) idx = 0;
        }
        if (_table.SelectedRow == idx) return;

        _suppressSelection = true;
        try
        {
            _table.SelectRow(idx, byExtendingSelection: false);
            _selectedId = _items[idx].Id;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private static NSTableColumn Column(string id, string title, nfloat width, nfloat min, nfloat max, NSTableColumnResizing resizing) => new(id)
    {
        Title = title,
        Width = width,
        MinWidth = min,
        MaxWidth = max,
        ResizingMask = resizing,
        HeaderCell = { Alignment = id is "status" or "recent" or "ops" ? NSTextAlignment.Center : NSTextAlignment.Left },
    };

    public override nfloat GetRowHeight(NSTableView tableView, nint row) => 40;

    public override NSTableRowView CoreGetRowView(NSTableView tableView, nint row)
    {
        const string rowId = "rf.flat.row";
        if (tableView.MakeView(rowId, this) is NSTableRowView reused) return reused;
        return new WinStyle.SoftTableRowView(insetX: 4, insetY: 1, cornerRadius: 6, drawBottomSeparator: true, useRowSelected: true)
        {
            Identifier = rowId,
        };
    }

    public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
    {
        var item = _items[(int)row];
        return tableColumn?.Identifier switch
        {
            "name" => NameCell(tableView, item),
            "host" => TextCell(tableView, "host", item.HostDisplay, mono: true, secondary: true),
            "protocol" => ProtocolCell(tableView, item),
            "tags" => TagsCell(tableView, item),
            "group" => TextCell(tableView, "group", string.IsNullOrEmpty(item.GroupName) ? "未分组" : item.GroupName, secondary: true),
            "status" => StatusCell(tableView, item),
            "recent" => TextCell(tableView, "recent", item.LastConnectedCompact, secondary: true, align: NSTextAlignment.Center),
            "ops" => OpsCell(tableView, item),
            _ => new NSView(),
        };
    }

    // ── 标签列：首个标签用标签色的胶囊，其余折叠成「+N」──────────────
    // 对齐 Windows 版的彩色 chip；列宽有限，只铺第一个，避免挤成一坨。

    private NSView TagsCell(NSTableView tableView, ConnectionItemViewModel item)
    {
        const string id = "tags";
        TagRow cell;
        if (tableView.MakeView(id, this) is TagRow reused)
        {
            cell = reused;
        }
        else
        {
            cell = new TagRow { Identifier = id };
            cell.Pill = new PillView(10f);
            cell.Overflow = new NSTextField
            {
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(10),
                TextColor = NSColor.TertiaryLabel,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            cell.Empty = new NSTextField
            {
                StringValue = "—",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12),
                TextColor = NSColor.SecondaryLabel,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            cell.AddSubview(cell.Pill);
            cell.AddSubview(cell.Overflow);
            cell.AddSubview(cell.Empty);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                cell.Pill.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
                cell.Pill.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
                cell.Pill.TrailingAnchor.ConstraintLessThanOrEqualTo(cell.Overflow.LeadingAnchor, -4),
                cell.Overflow.TrailingAnchor.ConstraintLessThanOrEqualTo(cell.TrailingAnchor, -4),
                cell.Overflow.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
                cell.Empty.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
                cell.Empty.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
        }

        if (item.Tags.Count == 0)
        {
            cell.Pill.Hidden = true;
            cell.Overflow.Hidden = true;
            cell.Empty.Hidden = false;
            cell.ToolTip = null;
            return cell;
        }

        var first = item.Tags[0];
        var color = OrganizationStyle.ColorFromHex(first.Color) ?? Palette.StatusIdle(cell);
        cell.Pill.Hidden = false;
        cell.Pill.ApplyTag(first.Name, color, OrganizationStyle.TagSymbol(first.Icon));
        cell.Empty.Hidden = true;

        // 列宽放不下时其余标签折叠成 +N；完整清单挂 tooltip，悬停可见。
        var hidden = item.Tags.Count - 1 + item.OverflowTagCount;
        cell.Overflow.Hidden = hidden <= 0;
        cell.Overflow.StringValue = hidden > 0 ? $"+{hidden}" : string.Empty;
        cell.ToolTip = string.Join("、", item.Tags.Select(t => t.Name));
        return cell;
    }

    // ── 名称列：图标 + 名称 + 会话状态角标 ─────────────────────────

    private NSView NameCell(NSTableView tableView, ConnectionItemViewModel item)
    {
        const string id = "name";
        NSTableCellView cell;
        NSImageView icon;
        NSView badge;

        if (tableView.MakeView(id, this) is NSTableCellView reused)
        {
            cell = reused;
            icon = (NSImageView)cell.Subviews[0];
            badge = cell.Subviews[2];
        }
        else
        {
            cell = new NSTableCellView { Identifier = id };
            icon = new NSImageView
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
                ContentTintColor = NSColor.SecondaryLabel,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(16, NSFontWeight.Regular),
            };
            var name = new NSTextField
            {
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Medium),
                TextColor = NSColor.Label,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            badge = ProtocolStyle.StatusBadge();

            cell.AddSubview(icon);
            cell.AddSubview(name);
            cell.AddSubview(badge);
            cell.TextField = name;

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                icon.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
                icon.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
                icon.WidthAnchor.ConstraintEqualTo(20),
                icon.HeightAnchor.ConstraintEqualTo(20),
                name.LeadingAnchor.ConstraintEqualTo(icon.TrailingAnchor, 8),
                name.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -4),
                name.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
                badge.TrailingAnchor.ConstraintEqualTo(icon.TrailingAnchor),
                badge.BottomAnchor.ConstraintEqualTo(icon.BottomAnchor),
            });
        }

        cell.TextField!.StringValue = item.Name;
        var deviceIcon = DeviceIconCatalog.Get(item.DeviceIconKey);
        if (deviceIcon is not null)
        {
            icon.Image = deviceIcon;
            icon.ContentTintColor = null;
        }
        else
        {
            icon.Image = ProtocolStyle.Symbol(item.Profile.Protocol);
            icon.ContentTintColor = ProtocolStyle.Tint(item.Profile.Protocol);
        }
        ProtocolStyle.ApplyStatus(badge, item.IsConnected, item.IsConnecting);
        return cell;
    }

    // ── 协议列：Windows 原版彩色协议图标 + 淡协议色胶囊 ──────────────

    private NSView ProtocolCell(NSTableView tableView, ConnectionItemViewModel item)
    {
        var cell = PillCell(tableView, "protocol");
        var proto = item.Profile.Protocol;
        cell.Pill.ApplyProtocol(
            item.ProtocolName,
            v => ProtocolStyle.Tint(proto, v),
            ProtocolStyle.ColorIcon(proto),
            ProtocolStyle.Symbol(proto));
        return cell;
    }

    // ── 在线列：Windows 原版状态指示（会话带淡底胶囊，在线/离线纯净圆点+文字）──

    private NSView StatusCell(NSTableView tableView, ConnectionItemViewModel item)
    {
        var cell = PillCell(tableView, "status");
        var brushKey = item.ConnectionStatusBrushKey;
        cell.Pill.ApplyStatus(
            item.ConnectionStatusDisplay,
            v => Palette.StatusByKey(v, brushKey),
            item.IsStatusEmphasized);
        cell.ToolTip = item.ConnectionStatusTooltip;
        return cell;
    }

    /// <summary>只装一个胶囊的列（协议 / 在线）共用的 cell 骨架。</summary>
    private PillRow PillCell(NSTableView tableView, string id)
    {
        if (tableView.MakeView(id, this) is PillRow reused)
        {
            return reused;
        }

        var cell = new PillRow { Identifier = id };
        cell.Pill = new PillView(10f);
        cell.AddSubview(cell.Pill);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            cell.Pill.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
            cell.Pill.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            cell.Pill.TrailingAnchor.ConstraintLessThanOrEqualTo(cell.TrailingAnchor, -4),
        });
        return cell;
    }

    private static NSColor StatusColor(string brushKey) => brushKey switch
    {
        "Status.Success" => NSColor.SystemGreen,
        "Status.Info" => NSColor.SystemBlue,
        "Status.Warning" => NSColor.SystemOrange,
        "Status.Danger" => NSColor.SystemRed,
        _ => NSColor.SystemGray,
    };

    // ── 操作列：对齐 Windows 0.52.2 行尾 4 按钮（编辑 / 传输 / 收藏 / 更多）──

    private NSView OpsCell(NSTableView tableView, ConnectionItemViewModel item)
    {
        const string id = "ops";
        OpsRow cell;
        if (tableView.MakeView(id, this) is OpsRow reused)
        {
            cell = reused;
        }
        else
        {
            cell = new OpsRow { Identifier = id };
            cell.EditBtn = ActionIcon("pencil", "编辑连接");
            cell.TransferBtn = ActionIcon("folder", "文件传输");
            cell.FavBtn = ActionIcon("star", "收藏 / 取消收藏");
            cell.MoreBtn = ActionIcon("ellipsis", "更多操作");

            cell.EditBtn.Activated += (_, _) =>
            {
                if (cell.Item is { } c) EditRequested?.Invoke(this, c);
            };
            cell.TransferBtn.Activated += (_, _) =>
            {
                if (cell.Item is { } c) FileTransferRequested?.Invoke(this, c);
            };
            cell.FavBtn.Activated += (_, _) =>
            {
                if (cell.Item is { } c) FavoriteToggleRequested?.Invoke(this, c);
            };
            cell.MoreBtn.Activated += (_, _) =>
            {
                if (cell.Item is { } c) MoreRequested?.Invoke(this, (c, cell.MoreBtn));
            };

            var stack = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 2,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            stack.AddArrangedSubview(cell.EditBtn);
            stack.AddArrangedSubview(cell.TransferBtn);
            stack.AddArrangedSubview(cell.FavBtn);
            stack.AddArrangedSubview(cell.MoreBtn);
            cell.AddSubview(stack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                stack.CenterXAnchor.ConstraintEqualTo(cell.CenterXAnchor),
                stack.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
        }

        cell.Item = item;
        var hideReg = item.HideRegularConnectionActions;
        cell.EditBtn.Hidden = hideReg;
        cell.TransferBtn.Hidden = item.IsLocalSelfDevice;
        var canTransfer = item.SupportsFileTransfer;
        cell.TransferBtn.Enabled = canTransfer;
        cell.TransferBtn.AlphaValue = canTransfer ? 1f : 0.35f;
        cell.TransferBtn.ToolTip = item.FileTransferHint;

        cell.FavBtn.Hidden = !item.CanFavorite;
        cell.FavBtn.Image = NSImage.GetSystemSymbol(item.IsFavorite ? "star.fill" : "star", null);
        cell.FavBtn.ContentTintColor = item.IsFavorite ? Palette.AccentFavorite() : NSColor.TertiaryLabel;
        cell.FavBtn.ToolTip = item.FavoriteToggleText;
        return cell;
    }

    private static NSButton ActionIcon(string symbol, string tooltip)
    {
        var btn = new NSButton
        {
            Bordered = false,
            ImagePosition = NSCellImagePosition.ImageOnly,
            Image = NSImage.GetSystemSymbol(symbol, null),
            ContentTintColor = NSColor.SecondaryLabel,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Regular),
            ToolTip = tooltip,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        btn.WidthAnchor.ConstraintEqualTo(22).Active = true;
        btn.HeightAnchor.ConstraintEqualTo(22).Active = true;
        return btn;
    }

    // ── 主机 / 标签等纯文本列 ────────────────────────────────────────

    private NSView TextCell(NSTableView tableView, string id, string text, bool mono = false, bool secondary = false,
        NSTextAlignment align = NSTextAlignment.Left)
    {
        NSTableCellView cell;
        if (tableView.MakeView(id, this) is NSTableCellView reused)
        {
            cell = reused;
        }
        else
        {
            var label = new NSTextField
            {
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            cell = new NSTableCellView { Identifier = id };
            cell.AddSubview(label);
            cell.TextField = label;
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                label.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 4),
                label.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -4),
                label.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
        }

        cell.TextField!.StringValue = text;
        cell.TextField!.Font = mono ? NSFont.MonospacedSystemFont(11, NSFontWeight.Regular) : NSFont.SystemFontOfSize(12);
        cell.TextField!.TextColor = secondary ? NSColor.SecondaryLabel : NSColor.Label;
        cell.TextField!.Alignment = align;
        return cell;
    }

    public override void SelectionDidChange(Foundation.NSNotification notification)
    {
        if (_suppressSelection) return;
        if (Selected is { } s) _selectedId = s.Id;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>行尾 4 操作按钮单元（编辑 / 传输 / 收藏 / 更多）。</summary>
    private sealed class OpsRow : NSTableCellView
    {
        public ConnectionItemViewModel? Item;
        public NSButton EditBtn = null!;
        public NSButton TransferBtn = null!;
        public NSButton FavBtn = null!;
        public NSButton MoreBtn = null!;
    }

    /// <summary>只有一个胶囊的 cell（协议 / 在线）。</summary>
    private sealed class PillRow : NSTableCellView
    {
        public PillView Pill = null!;
    }

    /// <summary>标签 cell：首个标签的胶囊 + 「+N」+ 无标签时的占位。</summary>
    private sealed class TagRow : NSTableCellView
    {
        public PillView Pill = null!;
        public NSTextField Overflow = null!;
        public NSTextField Empty = null!;
    }

    private sealed class RowCount : NSTableViewDataSource
    {
        private readonly FlatListSource _o;
        public RowCount(FlatListSource o) => _o = o;
        public override nint GetRowCount(NSTableView tableView) => _o._items.Count;
    }
}
