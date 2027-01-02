using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 全局命令面板（⌘K）—— 绑定共享 <see cref="CommandPaletteViewModel"/>，
/// 支持模糊搜索已保存设备、打开的会话、页面跳转与直接输入地址快速连接。
/// </summary>
public sealed class CommandPaletteWindow : NSPanel
{
    private readonly CommandPaletteViewModel _vm;
    private readonly NSSearchField _input;
    private readonly NSTableView _table;
    private readonly Action<CommandPaletteItem> _onExecute;

    public CommandPaletteWindow(CommandPaletteViewModel vm, Action<CommandPaletteItem> onExecute)
        : base(
            new CGRect(0, 0, 560, 400),
            NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.FullSizeContentView,
            NSBackingStore.Buffered,
            false)
    {
        _vm = vm;
        _onExecute = onExecute;

        Title = "命令面板";
        TitleVisibility = NSWindowTitleVisibility.Hidden;
        TitlebarAppearsTransparent = true;
        Level = NSWindowLevel.Floating;

        _input = new NSSearchField(new CGRect(16, 344, 528, 32))
        {
            PlaceholderString = "搜索设备、会话、页面，或输入 IP / ssh user@host 快速连接…",
            Font = NSFont.SystemFontOfSize(14),
        };
        _input.Changed += (_, _) => _vm.Query = _input.StringValue;
        _input.Delegate = new SearchKeyDelegate(this);

        _table = new NSTableView
        {
            HeaderView = null,
            RowHeight = 38,
            BackgroundColor = NSColor.Clear,
            FocusRingType = NSFocusRingType.None,
            SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.Regular,
        };
        _table.AddColumn(new NSTableColumn("item") { Width = 520 });
        var src = new PaletteSource(_vm);
        _table.DataSource = src;
        _table.Delegate = src;
        _table.DoubleClick += (_, _) => ExecuteSelected();

        var scroll = new NSScrollView(new CGRect(16, 16, 528, 318))
        {
            DocumentView = _table,
            DrawsBackground = false,
            HasVerticalScroller = true,
            BorderType = NSBorderType.BezelBorder,
        };

        ContentView!.AddSubview(_input);
        ContentView.AddSubview(scroll);

        _vm.Items.CollectionChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _table.ReloadData();
            if (_vm.Items.Count > 0)
                _table.SelectRow(0, byExtendingSelection: false);
        });
    }

    public void OpenPalette()
    {
        _input.StringValue = string.Empty;
        _vm.Query = string.Empty;
        _table.ReloadData();
        if (_vm.Items.Count > 0)
            _table.SelectRow(0, byExtendingSelection: false);

        Center();
        MakeKeyAndOrderFront(null);
        MakeFirstResponder(_input);
    }

    [Export("cancelOperation:")]
    public void CancelOperation(NSObject? sender) => OrderOut(null);

    private void MoveSelection(int delta)
    {
        if (_vm.Items.Count == 0) return;
        var next = Math.Clamp((int)_table.SelectedRow + delta, 0, _vm.Items.Count - 1);
        _table.SelectRow(next, byExtendingSelection: false);
        _table.ScrollRowToVisible(next);
    }

    private void ExecuteSelected()
    {
        var row = (int)_table.SelectedRow;
        if (row < 0 && _vm.Items.Count > 0) row = 0;
        if (row >= 0 && row < _vm.Items.Count)
        {
            var picked = _vm.Items[row];
            OrderOut(null);
            _onExecute(picked);
        }
    }

    private sealed class SearchKeyDelegate(CommandPaletteWindow owner) : NSSearchFieldDelegate
    {
        public override bool DoCommandBySelector(NSControl control, NSTextView textView, ObjCRuntime.Selector commandSelector)
        {
            switch (commandSelector.Name)
            {
                case "moveDown:":
                    owner.MoveSelection(1);
                    return true;
                case "moveUp:":
                    owner.MoveSelection(-1);
                    return true;
                case "insertNewline:":
                    owner.ExecuteSelected();
                    return true;
                case "cancelOperation:":
                    owner.OrderOut(null);
                    return true;
                default:
                    return false;
            }
        }
    }

    private sealed class PaletteSource(CommandPaletteViewModel vm) : NSTableViewDataSource, INSTableViewDelegate
    {
        public override nint GetRowCount(NSTableView tableView) => vm.Items.Count;

        [Export("tableView:rowViewForRow:")]
        public NSTableRowView CoreGetRowView(NSTableView tableView, nint row)
            => new WinStyle.SoftTableRowView(insetX: 4, insetY: 1, cornerRadius: 6, useRowSelected: true);

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var item = vm.Items[(int)row];
            var cell = new NSTableCellView();

            var icon = item.DeviceIconKey is not null ? DeviceIconCatalog.Get(item.DeviceIconKey) : null;
            nfloat textX = 10;
            if (icon is not null)
            {
                var iv = new NSImageView(new CGRect(10, 9, 20, 20))
                {
                    Image = icon,
                    ImageScaling = NSImageScale.ProportionallyUpOrDown,
                };
                cell.AddSubview(iv);
                textX = 38;
            }

            var title = new NSTextField(new CGRect(textX, 18, 340, 17))
            {
                StringValue = item.Title,
                Bordered = false, Editable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(12.5f, NSFontWeight.Medium),
                LineBreakMode = NSLineBreakMode.TruncatingTail,
            };
            var sub = new NSTextField(new CGRect(textX, 3, 340, 14))
            {
                StringValue = string.IsNullOrEmpty(item.Subtitle) ? item.Group : $"{item.Group} · {item.Subtitle}",
                Bordered = false, Editable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(11),
                TextColor = NSColor.SecondaryLabel,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
            };
            var hint = new NSTextField(new CGRect(385, 11, 125, 16))
            {
                StringValue = item.Hint,
                Bordered = false, Editable = false, DrawsBackground = false,
                Alignment = NSTextAlignment.Right,
                Font = NSFont.SystemFontOfSize(11),
                TextColor = NSColor.TertiaryLabel,
            };

            cell.AddSubview(title);
            cell.AddSubview(sub);
            cell.AddSubview(hint);
            return cell;
        }
    }
}
