using AppKit;
using CoreGraphics;
using Foundation;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// SFTP 文件传输面板 —— 绑定共享 <see cref="FileTransferViewModel"/>，采用 Windows 现代卡片式视觉。
/// </summary>
public sealed class FileTransferPaneView : NSView
{
    private readonly FileTransferViewModel _vm;
    private readonly NSTextField _pathField;
    private readonly NSTextField _statusLabel;
    private readonly NSTableView _table = new();

    public FileTransferPaneView(FileTransferViewModel vm)
    {
        _vm = vm;
        TranslatesAutoresizingMaskIntoConstraints = false;

        var title = WinStyle.Label(vm.Title, 18, NSFontWeight.Bold, NSColor.Label);
        _pathField = new NSTextField
        {
            StringValue = vm.CurrentPath ?? "/",
            Bezeled = true, Bordered = true,
            Font = NSFont.UserFixedPitchFontOfSize(12),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _pathField.EditingEnded += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_pathField.StringValue))
                _vm.NavigateToCommand.Execute(_pathField.StringValue.Trim());
        };

        var upBtn = new WinStyle.Button("上级", () => _vm.GoUpCommand.Execute(null), WinStyle.ButtonKind.Secondary, "arrow.up");
        var refreshBtn = new WinStyle.Button("刷新", () => _vm.RefreshCommand.Execute(null), WinStyle.ButtonKind.Secondary, "arrow.clockwise");
        var uploadBtn = new WinStyle.Button("上传文件", () => _vm.UploadFilesCommand.Execute(null), WinStyle.ButtonKind.Primary, "arrow.up.doc");
        var downloadBtn = new WinStyle.Button("下载选中", () => { SelectCurrentEntry(); _vm.DownloadCommand.Execute(null); }, WinStyle.ButtonKind.Secondary, "arrow.down.doc");
        var mkdirBtn = new WinStyle.Button("新建文件夹", () => _vm.NewFolderCommand.Execute(null), WinStyle.ButtonKind.Secondary, "folder.badge.plus");
        var renameBtn = new WinStyle.Button("重命名", () => { SelectCurrentEntry(); _vm.RenameCommand.Execute(null); }, WinStyle.ButtonKind.Secondary, "pencil");
        var deleteBtn = new WinStyle.Button("删除", () => { SelectCurrentEntry(); _vm.DeleteCommand.Execute(null); }, WinStyle.ButtonKind.Danger, "trash");

        _statusLabel = WinStyle.Label("正在连接 SFTP…", 12, NSFontWeight.Regular, NSColor.SecondaryLabel);

        var toolbarCard = new WinStyle.Card();
        var navRow = WinStyle.HStack(8, upBtn, _pathField, refreshBtn);
        var actRow = WinStyle.HStack(8, uploadBtn, downloadBtn, mkdirBtn, renameBtn, deleteBtn);
        var toolStack = WinStyle.VStack(10, title, navRow, actRow, _statusLabel);
        toolbarCard.AddSubview(toolStack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            toolStack.LeadingAnchor.ConstraintEqualTo(toolbarCard.LeadingAnchor, 16),
            toolStack.TrailingAnchor.ConstraintEqualTo(toolbarCard.TrailingAnchor, -16),
            toolStack.TopAnchor.ConstraintEqualTo(toolbarCard.TopAnchor, 14),
            toolStack.BottomAnchor.ConstraintEqualTo(toolbarCard.BottomAnchor, -14),
            _pathField.WidthAnchor.ConstraintGreaterThanOrEqualTo(320),
        });

        _table.RowHeight = 32;
        _table.UsesAlternatingRowBackgroundColors = false;
        _table.BackgroundColor = NSColor.Clear;
        _table.FocusRingType = NSFocusRingType.None;
        _table.AddColumn(new NSTableColumn("name") { Title = "名称", Width = 340 });
        _table.AddColumn(new NSTableColumn("size") { Title = "大小", Width = 110 });
        _table.AddColumn(new NSTableColumn("modified") { Title = "修改时间", Width = 170 });
        var src = new EntrySource(_vm);
        _table.DataSource = src;
        _table.Delegate = src;
        _table.DoubleClick += (_, _) =>
        {
            if (SelectedEntry is { } e)
            {
                if (e.IsDirectory) _vm.OpenEntryCommand.Execute(e);
                else { SelectCurrentEntry(); _vm.DownloadCommand.Execute(null); }
            }
        };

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

        AddSubview(toolbarCard);
        AddSubview(tableCard);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            toolbarCard.TopAnchor.ConstraintEqualTo(TopAnchor, 16),
            toolbarCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 20),
            toolbarCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -20),

            tableCard.TopAnchor.ConstraintEqualTo(toolbarCard.BottomAnchor, 12),
            tableCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 20),
            tableCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -20),
            tableCard.BottomAnchor.ConstraintEqualTo(BottomAnchor, -16),
        });

        _vm.PropertyChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
        _vm.Transfers.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
            {
                foreach (var obj in e.NewItems)
                {
                    if (obj is TransferItemViewModel item)
                        item.PropertyChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
                }
            }
            NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
        };

        _ = _vm.EnsureConnectedAsync();
    }

    public void Detach() => _vm.Dispose();

    private RemoteFileItemViewModel? SelectedEntry =>
        _table.SelectedRow >= 0 && _table.SelectedRow < _vm.Entries.Count
            ? _vm.Entries[(int)_table.SelectedRow]
            : null;

    private void SelectCurrentEntry()
    {
        var current = SelectedEntry;
        foreach (var e in _vm.Entries) e.IsSelected = ReferenceEquals(e, current);
    }

    private void SyncUi()
    {
        _pathField.StringValue = _vm.CurrentPath ?? "/";
        var channelPrefix = string.IsNullOrWhiteSpace(_vm.ChannelText) ? string.Empty : $"[{_vm.ChannelText}] ";
        if (_vm.HasConnectionProblem)
        {
            _statusLabel.StringValue = _vm.ErrorMessage;
        }
        else if (_vm.IsConnecting)
        {
            _statusLabel.StringValue = "正在建立加密文件传输通道…";
        }
        else if (_vm.Transfers.Count > 0)
        {
            var active = _vm.Transfers.FirstOrDefault(t => !t.IsFinished) ?? _vm.Transfers[^1];
            var activeSummary = string.IsNullOrWhiteSpace(active.DetailText)
                ? $"{active.Name}：{active.StatusText}"
                : $"{active.Name}：{active.StatusText} · {active.DetailText}";
            _statusLabel.StringValue = $"{channelPrefix}共 {_vm.Entries.Count} 项 · {activeSummary}";
        }
        else
        {
            _statusLabel.StringValue = $"{channelPrefix}共 {_vm.Entries.Count} 项";
        }
        _table.ReloadData();
    }

    private sealed class EntrySource(FileTransferViewModel vm) : NSTableViewDataSource, INSTableViewDelegate
    {
        public override nint GetRowCount(NSTableView tableView) => vm.Entries.Count;

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var item = vm.Entries[(int)row];
            var text = tableColumn?.Identifier switch
            {
                "name" => (item.IsDirectory ? "📁 " : "📄 ") + item.Name,
                "size" => item.SizeText,
                "modified" => item.ModifiedText,
                _ => string.Empty,
            };

            var cell = new NSTableCellView();
            var tf = new NSTextField(new CGRect(6, 6, (tableColumn?.Width ?? 120) - 12, 20))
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
}
