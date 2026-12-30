using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 虚拟化（VMware ESXi / vCenter）页面 —— 对齐 Windows 版 <c>VmwarePage.xaml</c> 现代卡片式视觉。
/// </summary>
public sealed class VmwarePaneView : NSView
{
    private readonly VmwarePageViewModel _vm;
    private readonly NSPopUpButton _sourcePopup = new(new CGRect(0, 0, 260, 28), pullsDown: false) { TranslatesAutoresizingMaskIntoConstraints = false };
    private readonly NSSearchField _search = new() { PlaceholderString = "搜索虚拟机名称 / IP / 系统", TranslatesAutoresizingMaskIntoConstraints = false };
    private readonly NSTextField _statusLabel;
    private readonly NSTableView _vmTable = new();
    private readonly VmTableSource _tableSource;

    public VmwarePaneView(VmwarePageViewModel vm)
    {
        _vm = vm;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshGround();

        var header = WinStyle.PageHeader("虚拟化（VMware）", "连接 ESXi 主机或 vCenter，实时查看虚拟机状态、管理快照并一键打开控制台。");
        var addBtn = new WinStyle.Button("添加来源", () => _vm.AddSourceCommand.Execute(null), WinStyle.ButtonKind.Primary, "plus");
        var editBtn = new WinStyle.Button("编辑来源", () => _vm.EditSourceCommand.Execute(null), WinStyle.ButtonKind.Secondary, "pencil");
        var delBtn = new WinStyle.Button("删除来源", () => _vm.DeleteSourceCommand.Execute(null), WinStyle.ButtonKind.Danger, "trash");
        var refreshBtn = new WinStyle.Button("刷新", () => _vm.RefreshCommand.Execute(null), WinStyle.ButtonKind.Secondary, "arrow.clockwise");

        var consoleBtn = new WinStyle.Button("打开控制台", () => _vm.OpenConsoleCommand.Execute(SelectedVm), WinStyle.ButtonKind.Primary, "display");
        var powerOnBtn = new WinStyle.Button("开机", () => _vm.PowerOnCommand.Execute(SelectedVm), WinStyle.ButtonKind.Secondary, "play.fill");
        var shutdownBtn = new WinStyle.Button("关机", () => _vm.ShutdownCommand.Execute(SelectedVm), WinStyle.ButtonKind.Secondary, "power");
        var rebootBtn = new WinStyle.Button("重启", () => _vm.RebootCommand.Execute(SelectedVm), WinStyle.ButtonKind.Secondary, "arrow.triangle.2.circlepath");
        var snapBtn = new WinStyle.Button("快照管理", () => _vm.SnapshotsCommand.Execute(SelectedVm), WinStyle.ButtonKind.Secondary, "camera");

        _statusLabel = WinStyle.Label("尚未加载来源。", 12, NSFontWeight.Regular, NSColor.SecondaryLabel);

        _sourcePopup.Activated += (_, _) =>
        {
            var idx = (int)_sourcePopup.IndexOfSelectedItem;
            if (idx >= 0 && idx < _vm.Sources.Count)
                _vm.SelectedSource = _vm.Sources[idx];
        };
        _search.Changed += (_, _) => _vm.SearchText = _search.StringValue;
        _search.WidthAnchor.ConstraintEqualTo(240).Active = true;

        var toolbarCard = new WinStyle.Card();
        var topRow = WinStyle.HStack(8, _sourcePopup, addBtn, editBtn, delBtn, refreshBtn);
        var actRow = WinStyle.HStack(8, _search, consoleBtn, powerOnBtn, shutdownBtn, rebootBtn, snapBtn);
        var toolStack = WinStyle.VStack(10, topRow, actRow, _statusLabel);
        toolbarCard.AddSubview(toolStack);
        var trailingCap = toolStack.TrailingAnchor.ConstraintLessThanOrEqualTo(toolbarCard.TrailingAnchor, -16);
        trailingCap.Priority = 490;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            toolStack.LeadingAnchor.ConstraintEqualTo(toolbarCard.LeadingAnchor, 16),
            trailingCap,
            toolStack.TopAnchor.ConstraintEqualTo(toolbarCard.TopAnchor, 14),
            toolStack.BottomAnchor.ConstraintEqualTo(toolbarCard.BottomAnchor, -14),
        });

        _vmTable.RowHeight = 34;
        _vmTable.UsesAlternatingRowBackgroundColors = false;
        _vmTable.BackgroundColor = NSColor.Clear;
        _vmTable.FocusRingType = NSFocusRingType.None;
        _vmTable.AddColumn(new NSTableColumn("name") { Title = "虚拟机", Width = 220 });
        _vmTable.AddColumn(new NSTableColumn("state") { Title = "状态", Width = 92 });
        _vmTable.AddColumn(new NSTableColumn("ip") { Title = "IP 地址", Width = 135 });
        _vmTable.AddColumn(new NSTableColumn("spec") { Title = "配置", Width = 125 });
        _vmTable.AddColumn(new NSTableColumn("os") { Title = "系统", Width = 185 });
        _vmTable.AddColumn(new NSTableColumn("tools") { Title = "Tools / 运行时长", Width = 170 });
        _tableSource = new VmTableSource(_vm);
        _vmTable.DataSource = _tableSource;
        _vmTable.Delegate = _tableSource;
        _vmTable.DoubleClick += (_, _) =>
        {
            if (SelectedVm is { } item) _vm.OpenConsoleCommand.Execute(item);
        };

        var scroll = new NSScrollView
        {
            DocumentView = _vmTable,
            DrawsBackground = false,
            HasVerticalScroller = true,
            HasHorizontalScroller = true,
            BorderType = NSBorderType.NoBorder,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var tableCard = new WinStyle.Card();
        tableCard.AddSubview(scroll);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            scroll.LeadingAnchor.ConstraintEqualTo(tableCard.LeadingAnchor, 8),
            scroll.TrailingAnchor.ConstraintEqualTo(tableCard.TrailingAnchor, -8),
            scroll.TopAnchor.ConstraintEqualTo(tableCard.TopAnchor, 8),
            scroll.BottomAnchor.ConstraintEqualTo(tableCard.BottomAnchor, -8),
        });

        AddSubview(header);
        AddSubview(toolbarCard);
        AddSubview(tableCard);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TopAnchor, 20),
            header.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            header.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -28),

            toolbarCard.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 16),
            toolbarCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            toolbarCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),

            tableCard.TopAnchor.ConstraintEqualTo(toolbarCard.BottomAnchor, 12),
            tableCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            tableCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),
            tableCard.BottomAnchor.ConstraintEqualTo(BottomAnchor, -22),
        });

        _vm.Sources.CollectionChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncSources);
        _vm.Vms.CollectionChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() => _vmTable.ReloadData());
        _vm.PropertyChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            SyncSources();
            _statusLabel.StringValue = string.IsNullOrEmpty(_vm.StatusText)
                ? $"共 {_vm.Vms.Count} 台虚拟机"
                : _vm.StatusText;
            _vmTable.ReloadData();
        });

        SyncSources();
        _ = _vm.LoadAsync();
    }

    private VmwareVmItemViewModel? SelectedVm =>
        _vmTable.SelectedRow >= 0 && _vmTable.SelectedRow < _vm.Vms.Count
            ? _vm.Vms[(int)_vmTable.SelectedRow]
            : _vm.SelectedVm;

    private void SyncSources()
    {
        _sourcePopup.RemoveAllItems();
        if (_vm.Sources.Count == 0)
        {
            _sourcePopup.AddItem("（尚未添加 ESXi / vCenter 来源）");
            return;
        }

        var idx = 0;
        for (var i = 0; i < _vm.Sources.Count; i++)
        {
            var s = _vm.Sources[i];
            _sourcePopup.AddItem($"{s.Name} ({s.Address})");
            if (_vm.SelectedSource?.Source.Id == s.Source.Id) idx = i;
        }
        _sourcePopup.SelectItem(idx);
    }

    private sealed class VmTableSource(VmwarePageViewModel vm) : NSTableViewDataSource, INSTableViewDelegate
    {
        public override nint GetRowCount(NSTableView tableView) => vm.Vms.Count;

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var item = vm.Vms[(int)row];
            var text = tableColumn?.Identifier switch
            {
                "name" => item.Name,
                "state" => $"{item.PowerGlyph} {item.PowerText}",
                "ip" => item.IpText,
                "spec" => item.CpuMemoryText,
                "os" => item.GuestOsShortText,
                "tools" => item.HasToolsText ? $"{item.ToolsText} · {item.UptimeText}" : item.UptimeText,
                _ => string.Empty,
            };

            var cell = new NSTableCellView();
            var tf = new NSTextField(new CGRect(6, 7, (tableColumn?.Width ?? 120) - 12, 20))
            {
                StringValue = text,
                Bordered = false, Editable = false, DrawsBackground = false,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                Font = NSFont.SystemFontOfSize(12.5f),
            };
            cell.AddSubview(tf);
            return cell;
        }

        [Export("tableViewSelectionDidChange:")]
        public void SelectionDidChange(NSNotification notification)
        {
            if (notification.Object is NSTableView tv && tv.SelectedRow >= 0 && tv.SelectedRow < vm.Vms.Count)
                vm.SelectedVm = vm.Vms[(int)tv.SelectedRow];
        }
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshGround();
    }

    private void RefreshGround() => Palette.With(this, () =>
        Layer!.BackgroundColor = Palette.BgBase(this).CGColor);
}
