using System.Collections.Specialized;
using System.ComponentModel;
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
    private readonly EntrySource _entrySource;
    private readonly HashSet<TransferItemViewModel> _watchedTransfers = [];
    private volatile bool _detached;
    private bool _tableReloadQueued;
    private bool _statusSyncQueued;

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
        _entrySource = new EntrySource(_vm);
        _table.DataSource = _entrySource;
        _table.Delegate = _entrySource;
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

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.Transfers.CollectionChanged += OnTransfersCollectionChanged;
        foreach (var existing in _vm.Transfers)
        {
            if (_watchedTransfers.Add(existing))
                existing.PropertyChanged += OnTransferItemPropertyChanged;
        }

        _ = _vm.EnsureConnectedAsync();
    }

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.Transfers.CollectionChanged -= OnTransfersCollectionChanged;
        foreach (var item in _watchedTransfers)
        {
            item.PropertyChanged -= OnTransferItemPropertyChanged;
        }
        _watchedTransfers.Clear();
        _vm.Dispose();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_detached) return;
        if (e.PropertyName is nameof(FileTransferViewModel.CurrentPath))
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                if (_detached) return;
                var next = _vm.CurrentPath ?? "/";
                if (_pathField.StringValue != next)
                {
                    _pathField.StringValue = next;
                }
            });
            return;
        }
        if (e.PropertyName is nameof(FileTransferViewModel.Entries))
        {
            QueueTableReload();
            QueueStatusSync();
            return;
        }
        QueueStatusSync();
    }

    private void OnTransfersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_detached) return;
        if (e.OldItems is not null)
        {
            foreach (var obj in e.OldItems)
            {
                if (obj is TransferItemViewModel item && _watchedTransfers.Remove(item))
                    item.PropertyChanged -= OnTransferItemPropertyChanged;
            }
        }
        if (e.NewItems is not null)
        {
            foreach (var obj in e.NewItems)
            {
                if (obj is TransferItemViewModel item && _watchedTransfers.Add(item))
                    item.PropertyChanged += OnTransferItemPropertyChanged;
            }
        }
        QueueStatusSync();
    }

    private void OnTransferItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_detached) return;
        QueueStatusSync();
    }

    private void QueueTableReload()
    {
        if (_tableReloadQueued) return;
        _tableReloadQueued = true;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _tableReloadQueued = false;
            if (!_detached) _table.ReloadData();
        });
    }

    private void QueueStatusSync()
    {
        if (_statusSyncQueued) return;
        _statusSyncQueued = true;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _statusSyncQueued = false;
            if (!_detached) SyncStatusLabel();
        });
    }

    private RemoteFileItemViewModel? SelectedEntry =>
        _table.SelectedRow >= 0 && _table.SelectedRow < _vm.Entries.Count
            ? _vm.Entries[(int)_table.SelectedRow]
            : null;

    private void SelectCurrentEntry()
    {
        var current = SelectedEntry;
        foreach (var e in _vm.Entries) e.IsSelected = ReferenceEquals(e, current);
    }

    private void SyncStatusLabel()
    {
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
    }

    private sealed class EntrySource(FileTransferViewModel vm) : NSTableViewDataSource, INSTableViewDelegate
    {
        public override nint GetRowCount(NSTableView tableView) => vm.Entries.Count;

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var colId = tableColumn?.Identifier ?? "cell";
            var text = string.Empty;
            var idx = (int)row;
            if (idx >= 0 && idx < vm.Entries.Count)
            {
                var item = vm.Entries[idx];
                text = colId switch
                {
                    "name" => (item.IsDirectory ? "📁 " : "📄 ") + item.Name,
                    "size" => item.SizeText,
                    "modified" => item.ModifiedText,
                    _ => string.Empty,
                };
            }

            if (tableView.MakeView(colId, this) is NSTableCellView reused && reused.TextField is { } reusedTf)
            {
                reusedTf.StringValue = text;
                return reused;
            }

            var cell = new NSTableCellView { Identifier = colId };
            var tf = new NSTextField
            {
                StringValue = text,
                Bordered = false, Editable = false, DrawsBackground = false,
                LineBreakMode = NSLineBreakMode.TruncatingTail,
                Font = NSFont.SystemFontOfSize(12.5f),
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            cell.TextField = tf;
            cell.AddSubview(tf);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                tf.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor, 6),
                tf.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -6),
                tf.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
            return cell;
        }
    }
}
