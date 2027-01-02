using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 独立「文件传输」Tab 的双栏文件管理器（左本机电脑 ↔ 右远端主机）：
/// 负责原生拖拽互传、系统资源管理器文件拖入上传、面包屑编辑切换、快捷键与定位本地文件夹。
/// </summary>
public partial class DualPaneFileTransferView : UserControl
{
    private const string LocalDragFormat = "RemoteFlow.LocalPaths";
    private const string RemoteDragFormat = "RemoteFlow.RemoteEntries";

    private FileTransferTabViewModel? _observedTab;
    private Point _localDragStart;
    private Point _remoteDragStart;
    private bool _localDragPrimed;
    private bool _remoteDragPrimed;
    private bool _queueCollapsed;

    public DualPaneFileTransferView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        PreviewKeyDown += OnViewPreviewKeyDown;
    }

    private FileTransferTabViewModel? TabVm => DataContext as FileTransferTabViewModel;
    private LocalFileBrowserViewModel? LocalVm => TabVm?.LocalBrowser;
    private FileTransferViewModel? RemoteVm => TabVm?.FileTransfer;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedTab is not null)
        {
            _observedTab.LocalBrowser.PropertyChanged -= OnLocalPropertyChanged;
            _observedTab.FileTransfer.PropertyChanged -= OnRemotePropertyChanged;
        }

        _observedTab = e.NewValue as FileTransferTabViewModel;
        if (_observedTab is not null)
        {
            _observedTab.LocalBrowser.PropertyChanged += OnLocalPropertyChanged;
            _observedTab.FileTransfer.PropertyChanged += OnRemotePropertyChanged;
        }

        EndEditLocalPath();
        EndEditRemotePath();
    }

    private void OnLocalPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalFileBrowserViewModel.CurrentPath))
        {
            Dispatcher.BeginInvoke(() => LocalBreadcrumbScroll.ScrollToRightEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnRemotePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileTransferViewModel.CurrentPath))
        {
            Dispatcher.BeginInvoke(() => RemoteBreadcrumbScroll.ScrollToRightEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    // ── 左栏（本机电脑）交互 ────────────────────────────────────────

    private void OnLocalRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: LocalFileItemViewModel item } && LocalVm is { } local)
        {
            if (item.IsDirectory)
            {
                local.OpenEntryCommand.Execute(item);
                e.Handled = true;
            }
        }
    }

    private void OnLocalRowRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: LocalFileItemViewModel item } || LocalVm is not { } local || item.IsSelected)
        {
            return;
        }

        foreach (var entry in local.Entries)
        {
            entry.IsSelected = false;
        }

        item.IsSelected = true;
    }

    private void OnLocalRowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            _localDragStart = e.GetPosition(LocalList);
            _localDragPrimed = true;
        }
    }

    private void OnLocalRowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_localDragPrimed || e.LeftButton != MouseButtonState.Pressed || LocalVm is not { } local)
        {
            _localDragPrimed = false;
            return;
        }

        var delta = e.GetPosition(LocalList) - _localDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _localDragPrimed = false;
        var paths = local.SelectedPaths();
        if (paths.Count == 0 && sender is ListBoxItem { DataContext: LocalFileItemViewModel { IsDrive: false } row })
        {
            paths.Add(row.FullPath);
        }

        if (paths.Count == 0)
        {
            return;
        }

        var data = new DataObject();
        data.SetData(LocalDragFormat, paths.ToArray());
        data.SetData(DataFormats.FileDrop, paths.ToArray());
        DragDrop.DoDragDrop(LocalList, data, DragDropEffects.Copy);
    }

    private void OnLocalListKeyDown(object sender, KeyEventArgs e)
    {
        if (LocalVm is not { } local) return;

        switch (e.Key)
        {
            case Key.Enter:
                var selected = local.SelectedItems();
                if (selected is [{ IsDirectory: true } only])
                {
                    local.OpenEntryCommand.Execute(only);
                    e.Handled = true;
                }
                break;
            case Key.Back:
                if (local.CanGoUp) { local.GoUpCommand.Execute(null); e.Handled = true; }
                break;
            case Key.F5:
                local.RefreshCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F2:
                local.RenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                local.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnLocalMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || LocalVm is not { } local) return;
        var selected = local.SelectedItems();
        var nonDriveCount = selected.Count(i => !i.IsDrive);
        var canMod = local.CanModifyDirectory;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.Visibility = (item.Tag as string) switch
            {
                "upload" => Show(nonDriveCount > 0 && RemoteVm?.CanUpload == true),
                "rename" => Show(nonDriveCount == 1 && canMod),
                "delete" => Show(nonDriveCount > 0 && canMod),
                "newfolder" => Show(canMod),
                "reveal" => Show(!local.IsAtComputerRoot || selected.Count == 1),
                "copypath" => Show(!local.IsAtComputerRoot || selected.Count == 1),
                _ => Visibility.Visible
            };
        }

        ContextMenuSeparators.Normalize(menu);
        static Visibility Show(bool v) => v ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLocalMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || LocalVm is not { } local) return;
        switch (tag)
        {
            case "upload":
                TabVm?.UploadSelectedToRemoteCommand.Execute(null);
                break;
            case "reveal":
                var first = local.SelectedItems().FirstOrDefault();
                RevealInExplorer(first?.FullPath ?? local.CurrentPath);
                break;
            case "rename":
                local.RenameCommand.Execute(null);
                break;
            case "copypath":
                local.CopyPathCommand.Execute(null);
                break;
            case "newfolder":
                local.NewFolderCommand.Execute(null);
                break;
            case "refresh":
                local.RefreshCommand.Execute(null);
                break;
            case "delete":
                local.DeleteCommand.Execute(null);
                break;
        }
    }

    private void OnOpenLocalExplorerClick(object sender, RoutedEventArgs e)
    {
        if (LocalVm is { IsAtComputerRoot: false } local)
        {
            RevealInExplorer(local.CurrentPath, openDirectoryDirectly: true);
        }
    }

    // ── 右栏（远端主机）交互 ────────────────────────────────────────

    private void OnRemoteRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: RemoteFileItemViewModel item } && RemoteVm is { } remote)
        {
            if (item.IsDirectory)
            {
                remote.OpenEntryCommand.Execute(item);
                e.Handled = true;
            }
        }
    }

    private void OnRemoteRowRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: RemoteFileItemViewModel item } || RemoteVm is not { } remote || item.IsSelected)
        {
            return;
        }

        foreach (var entry in remote.Entries)
        {
            entry.IsSelected = false;
        }

        item.IsSelected = true;
    }

    private void OnRemoteRowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            _remoteDragStart = e.GetPosition(RemoteList);
            _remoteDragPrimed = true;
        }
    }

    private void OnRemoteRowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_remoteDragPrimed || e.LeftButton != MouseButtonState.Pressed || RemoteVm is not { IsConnected: true, IsAtShareList: false } remote)
        {
            _remoteDragPrimed = false;
            return;
        }

        var delta = e.GetPosition(RemoteList) - _remoteDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _remoteDragPrimed = false;
        var entries = remote.Entries.Where(x => x.IsSelected).Select(x => x.Entry).ToList();
        if (entries.Count == 0 && sender is ListBoxItem { DataContext: RemoteFileItemViewModel row })
        {
            entries.Add(row.Entry);
        }

        if (entries.Count == 0)
        {
            return;
        }

        var data = new DataObject(RemoteDragFormat, entries.ToArray());
        DragDrop.DoDragDrop(RemoteList, data, DragDropEffects.Copy);
    }

    private void OnRemoteListKeyDown(object sender, KeyEventArgs e)
    {
        if (RemoteVm is not { } remote) return;

        switch (e.Key)
        {
            case Key.Enter:
                var selected = remote.Entries.Where(x => x.IsSelected).ToList();
                if (selected is [{ IsDirectory: true } only])
                {
                    remote.OpenEntryCommand.Execute(only);
                    e.Handled = true;
                }
                break;
            case Key.Back:
                if (remote.CanGoUp) { remote.GoUpCommand.Execute(null); e.Handled = true; }
                break;
            case Key.F5:
                remote.RefreshCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F2:
                remote.RenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                remote.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnRemoteMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || RemoteVm is not { } remote) return;
        var selectedCount = remote.Entries.Count(x => x.IsSelected);
        var inShare = !remote.IsAtShareList;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.Visibility = (item.Tag as string) switch
            {
                "download_local" => Show(selectedCount > 0 && inShare && LocalVm?.IsAtComputerRoot == false),
                "download_pick" => Show(selectedCount > 0 && inShare),
                "rename" => Show(selectedCount == 1 && inShare),
                "delete" => Show(selectedCount > 0 && inShare),
                "uploadfiles" or "newfolder" => Show(remote.CanUpload),
                _ => Visibility.Visible
            };
        }

        ContextMenuSeparators.Normalize(menu);
        static Visibility Show(bool v) => v ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRemoteMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || RemoteVm is not { } remote) return;
        switch (tag)
        {
            case "download_local":
                TabVm?.DownloadSelectedToLocalCommand.Execute(null);
                break;
            case "download_pick":
                remote.DownloadCommand.Execute(null);
                break;
            case "rename":
                remote.RenameCommand.Execute(null);
                break;
            case "delete":
                remote.DeleteCommand.Execute(null);
                break;
            case "copypath":
                remote.CopyPathCommand.Execute(null);
                break;
            case "uploadfiles":
                remote.UploadFilesCommand.Execute(null);
                break;
            case "newfolder":
                remote.NewFolderCommand.Execute(null);
                break;
            case "refresh":
                remote.RefreshCommand.Execute(null);
                break;
        }
    }

    private void OnRemoteUploadBtnClick(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)FindResource("UploadMenu");
        menu.PlacementTarget = RemoteUploadBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnUploadFilesClick(object sender, RoutedEventArgs e) => RemoteVm?.UploadFilesCommand.Execute(null);
    private void OnUploadFolderClick(object sender, RoutedEventArgs e) => RemoteVm?.UploadFolderCommand.Execute(null);

    // ── 双向拖拽落点处理 ────────────────────────────────────────────

    private void OnRemotePaneDragOver(object sender, DragEventArgs e)
    {
        if (RemoteVm is not { CanUpload: true })
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(LocalDragFormat) || e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            var hoverFolder = FindAncestorDataContext<RemoteFileItemViewModel>(e.OriginalSource as DependencyObject);
            RemoteDropHint.Text = hoverFolder is { IsDirectory: true }
                ? $"松开鼠标上传至远端文件夹「{hoverFolder.Name}」"
                : "松开鼠标上传至远端当前目录";
            RemoteDropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnRemotePaneDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(RemotePaneCard);
        if (pos.X < 0 || pos.Y < 0 || pos.X >= RemotePaneCard.ActualWidth || pos.Y >= RemotePaneCard.ActualHeight)
        {
            RemoteDropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRemotePaneDrop(object sender, DragEventArgs e)
    {
        RemoteDropOverlay.Visibility = Visibility.Collapsed;
        if (RemoteVm is not { CanUpload: true } remote) return;

        string[]? paths = null;
        if (e.Data.GetDataPresent(LocalDragFormat))
        {
            paths = e.Data.GetData(LocalDragFormat) as string[];
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            paths = e.Data.GetData(DataFormats.FileDrop) as string[];
        }

        if (paths is null || paths.Length == 0) return;

        var hoverFolder = FindAncestorDataContext<RemoteFileItemViewModel>(e.OriginalSource as DependencyObject);
        var targetRemoteDir = hoverFolder is { IsDirectory: true } ? hoverFolder.FullPath : remote.CurrentPath;
        remote.EnqueueUploads(paths, targetRemoteDir);
        e.Handled = true;
    }

    private void OnLocalPaneDragOver(object sender, DragEventArgs e)
    {
        if (LocalVm is not { } local || !e.Data.GetDataPresent(RemoteDragFormat))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var hoverFolder = FindAncestorDataContext<LocalFileItemViewModel>(e.OriginalSource as DependencyObject);
        var targetDir = hoverFolder is { IsDirectory: true }
            ? hoverFolder.FullPath
            : (local.IsAtComputerRoot ? null : local.CurrentPath);

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        LocalDropHint.Text = hoverFolder is { IsDirectory: true }
            ? $"松开鼠标下载到本地文件夹「{hoverFolder.Name}」"
            : "松开鼠标下载到此本地目录";
        LocalDropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void OnLocalPaneDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(LocalPaneCard);
        if (pos.X < 0 || pos.Y < 0 || pos.X >= LocalPaneCard.ActualWidth || pos.Y >= LocalPaneCard.ActualHeight)
        {
            LocalDropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnLocalPaneDrop(object sender, DragEventArgs e)
    {
        LocalDropOverlay.Visibility = Visibility.Collapsed;
        if (LocalVm is not { } local || RemoteVm is not { IsConnected: true } remote) return;
        if (!e.Data.GetDataPresent(RemoteDragFormat)) return;

        if (e.Data.GetData(RemoteDragFormat) is not RemoteFileEntry[] entries || entries.Length == 0) return;

        var hoverFolder = FindAncestorDataContext<LocalFileItemViewModel>(e.OriginalSource as DependencyObject);
        var targetDir = hoverFolder is { IsDirectory: true }
            ? hoverFolder.FullPath
            : (local.IsAtComputerRoot ? null : local.CurrentPath);

        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            remote.EnqueueDownloads(entries, targetDir);
        }

        e.Handled = true;
    }

    // ── 面包屑 ↔ 路径编辑 ───────────────────────────────────────────

    private void OnLocalBreadcrumbMouseDown(object sender, MouseButtonEventArgs e)
    {
        BeginEditLocalPath();
        e.Handled = true;
    }

    private void BeginEditLocalPath()
    {
        if (LocalVm is not { } local) return;
        local.PathText = local.IsAtComputerRoot ? "此电脑" : local.CurrentPath;
        LocalBreadcrumbHost.Visibility = Visibility.Collapsed;
        LocalPathBox.Visibility = Visibility.Visible;
        LocalPathBox.Focus();
        LocalPathBox.SelectAll();
    }

    private void EndEditLocalPath()
    {
        LocalPathBox.Visibility = Visibility.Collapsed;
        LocalBreadcrumbHost.Visibility = Visibility.Visible;
    }

    private void OnLocalPathBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (LocalVm is not { } local) return;
        if (e.Key == Key.Enter)
        {
            local.CommitPathCommand.Execute(null);
            EndEditLocalPath();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            local.PathText = local.IsAtComputerRoot ? "此电脑" : local.CurrentPath;
            EndEditLocalPath();
            e.Handled = true;
        }
    }

    private void OnLocalPathBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndEditLocalPath();

    private void OnRemoteBreadcrumbMouseDown(object sender, MouseButtonEventArgs e)
    {
        BeginEditRemotePath();
        e.Handled = true;
    }

    private void BeginEditRemotePath()
    {
        if (RemoteVm is not { IsConnected: true } remote) return;
        remote.PathText = remote.CurrentPath;
        RemoteBreadcrumbHost.Visibility = Visibility.Collapsed;
        RemotePathBox.Visibility = Visibility.Visible;
        RemotePathBox.Focus();
        RemotePathBox.SelectAll();
    }

    private void EndEditRemotePath()
    {
        RemotePathBox.Visibility = Visibility.Collapsed;
        RemoteBreadcrumbHost.Visibility = Visibility.Visible;
    }

    private void OnRemotePathBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (RemoteVm is not { } remote) return;
        if (e.Key == Key.Enter)
        {
            remote.CommitPathCommand.Execute(null);
            EndEditRemotePath();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            remote.PathText = remote.CurrentPath;
            EndEditRemotePath();
            e.Handled = true;
        }
    }

    private void OnRemotePathBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndEditRemotePath();

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (LocalPaneCard.IsKeyboardFocusWithin)
            {
                BeginEditLocalPath();
            }
            else
            {
                BeginEditRemotePath();
            }
            e.Handled = true;
        }
    }

    // ── 传输队列抽屉操作 ────────────────────────────────────────────

    private void OnToggleQueueClick(object sender, RoutedEventArgs e)
    {
        _queueCollapsed = !_queueCollapsed;
        QueueScroll.Visibility = _queueCollapsed ? Visibility.Collapsed : Visibility.Visible;
        QueueToggleBtn.Content = _queueCollapsed ? "展开" : "收起";
    }

    private void OnRevealTransferLocalClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TransferItemViewModel item })
        {
            RevealInExplorer(item.LocalRevealPath);
        }
    }

    private static void RevealInExplorer(string? path, bool openDirectoryDirectly = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!openDirectoryDirectly && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private static T? FindAncestorDataContext<T>(DependencyObject? source) where T : class
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is FrameworkElement { DataContext: T hit })
            {
                return hit;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }
}
