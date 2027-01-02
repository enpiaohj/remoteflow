using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 反向隧道页面 —— 对齐 Windows 版 <c>TunnelsPage.xaml</c> 现代卡片式视觉。
/// </summary>
public sealed class TunnelsPaneView : NSView
{
    private readonly TunnelsPageViewModel _vm;
    private readonly NSTableView _table = new();
    private readonly NSTextField _statusLabel;

    public TunnelsPaneView(TunnelsPageViewModel vm)
    {
        _vm = vm;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshGround();

        var header = WinStyle.PageHeader("反向隧道", "通过本机用户级 LaunchAgent 常驻 SSH 反向转发，把内网服务安全发布到中转服务器回环端口。");

        var newBtn = new WinStyle.Button("新建隧道", () => _vm.NewCommand.Execute(null), WinStyle.ButtonKind.Primary, "plus");
        var editBtn = new WinStyle.Button("编辑", () => _vm.EditCommand.Execute(SelectedItem), WinStyle.ButtonKind.Secondary, "pencil");
        var installBtn = new WinStyle.Button("安装 / 更新服务", () => _vm.InstallCommand.Execute(SelectedItem), WinStyle.ButtonKind.Secondary, "arrow.down.circle");
        var startBtn = new WinStyle.Button("启动", () => _vm.StartCommand.Execute(SelectedItem), WinStyle.ButtonKind.Secondary, "play.fill");
        var stopBtn = new WinStyle.Button("停止", () => _vm.StopCommand.Execute(SelectedItem), WinStyle.ButtonKind.Secondary, "stop.fill");
        var checkBtn = new WinStyle.Button("检查状态", () => _vm.CheckCommand.Execute(SelectedItem), WinStyle.ButtonKind.Secondary, "arrow.clockwise");
        var uninstallBtn = new WinStyle.Button("卸载服务", () => _vm.UninstallCommand.Execute(SelectedItem), WinStyle.ButtonKind.Danger, "eject");
        var deleteBtn = new WinStyle.Button("删除", () => _vm.DeleteCommand.Execute(SelectedItem), WinStyle.ButtonKind.Danger, "trash");

        _statusLabel = WinStyle.Label(string.Empty, 12, NSFontWeight.Regular, NSColor.SecondaryLabel);

        var toolbarCard = new WinStyle.Card();
        var actions = WinStyle.HStack(8, newBtn, editBtn, installBtn, startBtn, stopBtn, checkBtn, uninstallBtn, deleteBtn);
        var toolStack = WinStyle.VStack(10, actions, _statusLabel);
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

        _table.RowHeight = 36;
        _table.UsesAlternatingRowBackgroundColors = false;
        _table.BackgroundColor = NSColor.Clear;
        _table.FocusRingType = NSFocusRingType.None;
        _table.AddColumn(new NSTableColumn("name") { Title = "隧道名称", Width = 180 });
        _table.AddColumn(new NSTableColumn("relay") { Title = "中转服务器", Width = 200 });
        _table.AddColumn(new NSTableColumn("forwards") { Title = "转发规则", Width = 300 });
        _table.AddColumn(new NSTableColumn("state") { Title = "状态", Width = 140 });
        var src = new TunnelTableSource(_vm);
        _table.DataSource = src;
        _table.Delegate = src;

        var scroll = new NSScrollView
        {
            DocumentView = _table,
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

        _vm.Items.CollectionChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() => _table.ReloadData());
        _vm.PropertyChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _statusLabel.StringValue = _vm.HasUnavailableReason
                ? _vm.UnavailableReason
                : _vm.IsBusy ? _vm.BusyText : $"共 {_vm.Items.Count} 条反向隧道";
            _table.ReloadData();
        });

        _ = _vm.LoadAsync();
    }

    private TunnelItemViewModel? SelectedItem =>
        _table.SelectedRow >= 0 && _table.SelectedRow < _vm.Items.Count
            ? _vm.Items[(int)_table.SelectedRow]
            : null;

    private sealed class TunnelTableSource(TunnelsPageViewModel vm) : NSTableViewDataSource, INSTableViewDelegate
    {
        public override nint GetRowCount(NSTableView tableView) => vm.Items.Count;

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var item = vm.Items[(int)row];
            var text = tableColumn?.Identifier switch
            {
                "name" => item.Name,
                "relay" => item.RelayText,
                "forwards" => string.Join("；", item.ForwardTexts),
                "state" => item.StateText,
                _ => string.Empty,
            };

            var cell = new NSTableCellView();
            var tf = new NSTextField(new CGRect(6, 8, (tableColumn?.Width ?? 140) - 12, 20))
            {
                StringValue = text,
                Bordered = false, Editable = false, DrawsBackground = false,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                Font = NSFont.SystemFontOfSize(12.5f),
            };
            cell.AddSubview(tf);
            return cell;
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
