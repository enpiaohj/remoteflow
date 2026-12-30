using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>文件列表排序字段（本地栏与远端栏共用）。</summary>
public enum FileSortColumn
{
    Name = 0,
    Size = 1,
    Modified = 2
}

/// <summary>快捷目录入口（桌面 / 下载 / 文档 / 主目录 / 磁盘根目录）。</summary>
public sealed record QuickPlaceItem(string Label, string Path, string Kind);

/// <summary>本地路径面包屑节点。</summary>
public sealed record LocalPathSegment(string Name, string FullPath);

/// <summary>本地文件/文件夹/磁盘驱动器条目。</summary>
public sealed partial class LocalFileItemViewModel : ObservableObject
{
    public LocalFileItemViewModel(
        string name,
        string fullPath,
        bool isDirectory,
        bool isDrive,
        long size,
        DateTimeOffset? modified,
        string? driveSubtitle = null)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsDrive = isDrive;
        Size = size;
        Modified = modified;
        DriveSubtitle = driveSubtitle ?? string.Empty;
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsDrive { get; }
    public long Size { get; }
    public DateTimeOffset? Modified { get; }
    public string DriveSubtitle { get; }

    public string SizeText => IsDrive
        ? DriveSubtitle
        : (IsDirectory ? string.Empty : ByteSizeFormatter.Format(Size));

    public string ModifiedText => Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty;

    public string ToolTipText => IsDrive && !string.IsNullOrEmpty(DriveSubtitle)
        ? $"{Name}（{DriveSubtitle}）"
        : FullPath;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 独立文件传输 Tab 左侧「本机电脑」文件浏览器视图模型：
/// 支持磁盘根目录（「此电脑」）、面包屑导航、快捷目录、即时搜索、列头排序、新建文件夹、重命名与删除。
/// </summary>
public sealed partial class LocalFileBrowserViewModel : ObservableObject
{
    public const string ComputerRootPath = "::computer::";

    private readonly IDialogService? _dialogs;
    private readonly Action<string>? _onDirectoryChanged;
    private IReadOnlyList<LocalFileItemViewModel> _allEntries = [];

    public LocalFileBrowserViewModel(
        IDialogService? dialogs = null,
        string? initialDirectory = null,
        Action<string>? onDirectoryChanged = null)
    {
        _dialogs = dialogs;
        _onDirectoryChanged = onDirectoryChanged;
        QuickPlaces = BuildQuickPlaces();

        var startDir = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
            ? initialDirectory
            : ResolveDefaultInitialDirectory();

        Navigate(startDir);
    }

    public IReadOnlyList<QuickPlaceItem> QuickPlaces { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAtComputerRoot))]
    [NotifyPropertyChangedFor(nameof(CanGoUp))]
    [NotifyPropertyChangedFor(nameof(CanModifyDirectory))]
    private string _currentPath = string.Empty;

    [ObservableProperty]
    private string _pathText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<LocalPathSegment> _segments = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyDirectory))]
    [NotifyPropertyChangedFor(nameof(ItemCountSummary))]
    private IReadOnlyList<LocalFileItemViewModel> _entries = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(SizeSortGlyph))]
    [NotifyPropertyChangedFor(nameof(ModifiedSortGlyph))]
    private FileSortColumn _sortColumn = FileSortColumn.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(SizeSortGlyph))]
    [NotifyPropertyChangedFor(nameof(ModifiedSortGlyph))]
    private bool _sortDescending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string _noticeMessage = string.Empty;

    public bool HasNotice => NoticeMessage.Length > 0;
    public bool IsAtComputerRoot => CurrentPath == ComputerRootPath;
    public bool CanGoUp => !IsAtComputerRoot;
    public bool CanModifyDirectory => !IsAtComputerRoot && Directory.Exists(CurrentPath);
    public bool IsEmptyDirectory => Entries.Count == 0;

    public string NameSortGlyph => SortColumn == FileSortColumn.Name ? (SortDescending ? "▾" : "▴") : string.Empty;
    public string SizeSortGlyph => SortColumn == FileSortColumn.Size ? (SortDescending ? "▾" : "▴") : string.Empty;
    public string ModifiedSortGlyph => SortColumn == FileSortColumn.Modified ? (SortDescending ? "▾" : "▴") : string.Empty;

    public string ItemCountSummary => string.IsNullOrWhiteSpace(SearchText)
        ? $"共 {Entries.Count} 项"
        : $"筛选 {Entries.Count} / {_allEntries.Count} 项";

    partial void OnSearchTextChanged(string value) => ApplyFilterAndSort();

    public bool Navigate(string? path)
    {
        NoticeMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || path == ComputerRootPath)
        {
            LoadComputerRoot();
            return true;
        }

        var normalized = NormalizeLocalPath(path);
        if (!Directory.Exists(normalized))
        {
            NoticeMessage = $"本地目录不存在：{normalized}";
            PathText = IsAtComputerRoot ? "此电脑" : CurrentPath;
            return false;
        }

        try
        {
            var list = new List<LocalFileItemViewModel>();
            var dirInfo = new DirectoryInfo(normalized);
            foreach (var sub in dirInfo.EnumerateDirectories())
            {
                // 跳过系统隐藏保护项（如 System Volume Information / $RECYCLE.BIN），常规隐藏文件仍保持清爽
                if ((sub.Attributes & FileAttributes.System) != 0 && (sub.Attributes & FileAttributes.Hidden) != 0)
                {
                    continue;
                }

                DateTimeOffset? mtime = null;
                try { mtime = new DateTimeOffset(sub.LastWriteTimeUtc, TimeSpan.Zero); } catch { }
                list.Add(new LocalFileItemViewModel(sub.Name, sub.FullName, isDirectory: true, isDrive: false, size: 0, modified: mtime));
            }

            foreach (var file in dirInfo.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.System) != 0 && (file.Attributes & FileAttributes.Hidden) != 0)
                {
                    continue;
                }

                long len = 0;
                DateTimeOffset? mtime = null;
                try { len = file.Length; } catch { }
                try { mtime = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero); } catch { }
                list.Add(new LocalFileItemViewModel(file.Name, file.FullName, isDirectory: false, isDrive: false, size: len, modified: mtime));
            }

            CurrentPath = normalized;
            PathText = normalized;
            Segments = BuildSegments(normalized);
            _allEntries = list;
            if (!string.IsNullOrEmpty(SearchText))
            {
                SearchText = string.Empty;
            }
            else
            {
                ApplyFilterAndSort();
            }

            _onDirectoryChanged?.Invoke(normalized);
            return true;
        }
        catch (Exception ex)
        {
            NoticeMessage = $"无法打开目录：{ex.Message}";
            PathText = IsAtComputerRoot ? "此电脑" : CurrentPath;
            return false;
        }
    }

    private void LoadComputerRoot()
    {
        var drives = new List<LocalFileItemViewModel>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var root = drive.RootDirectory.FullName;
                var label = string.Empty;
                var subtitle = string.Empty;
                try
                {
                    label = drive.VolumeLabel;
                    subtitle = $"可用 {ByteSizeFormatter.Format(drive.AvailableFreeSpace)} / {ByteSizeFormatter.Format(drive.TotalSize)}";
                }
                catch { }

                var display = string.IsNullOrWhiteSpace(label)
                    ? $"本地磁盘 ({root.TrimEnd('\\')})"
                    : $"{label} ({root.TrimEnd('\\')})";
                drives.Add(new LocalFileItemViewModel(display, root, isDirectory: true, isDrive: true, size: drive.TotalSize, modified: null, driveSubtitle: subtitle));
            }
        }
        else
        {
            drives.Add(new LocalFileItemViewModel("根目录 (/)", "/", isDirectory: true, isDrive: true, size: 0, modified: null));
        }

        CurrentPath = ComputerRootPath;
        PathText = "此电脑";
        Segments = [new LocalPathSegment("此电脑", ComputerRootPath)];
        _allEntries = drives;
        ApplyFilterAndSort();
    }

    private void ApplyFilterAndSort()
    {
        IEnumerable<LocalFileItemViewModel> query = _allEntries;
        var keyword = SearchText.Trim();
        if (keyword.Length > 0)
        {
            query = query.Where(e => e.Name.Contains(keyword, StringComparison.CurrentCultureIgnoreCase));
        }

        IOrderedEnumerable<LocalFileItemViewModel> ordered = query.OrderByDescending(e => e.IsDirectory);
        ordered = (SortColumn, SortDescending) switch
        {
            (FileSortColumn.Size, false) => ordered.ThenBy(e => e.Size).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            (FileSortColumn.Size, true) => ordered.ThenByDescending(e => e.Size).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            (FileSortColumn.Modified, false) => ordered.ThenBy(e => e.Modified ?? DateTimeOffset.MinValue).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            (FileSortColumn.Modified, true) => ordered.ThenByDescending(e => e.Modified ?? DateTimeOffset.MinValue).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            (_, true) => ordered.ThenByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => ordered.ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        Entries = [.. ordered];
        OnPropertyChanged(nameof(ItemCountSummary));
    }

    [RelayCommand]
    private void SortBy(string? columnName)
    {
        var next = columnName switch
        {
            "Size" => FileSortColumn.Size,
            "Modified" => FileSortColumn.Modified,
            _ => FileSortColumn.Name,
        };

        if (SortColumn == next)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = next;
            SortDescending = next != FileSortColumn.Name;
        }

        ApplyFilterAndSort();
    }

    [RelayCommand]
    private void Refresh() => Navigate(CurrentPath);

    [RelayCommand]
    private void GoUp()
    {
        if (IsAtComputerRoot)
        {
            return;
        }

        var parent = Directory.GetParent(CurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (parent is null)
        {
            Navigate(ComputerRootPath);
        }
        else
        {
            Navigate(parent.FullName);
        }
    }

    [RelayCommand]
    private void NavigateTo(string? path) => Navigate(path);

    [RelayCommand]
    private void CommitPath()
    {
        var text = PathText.Trim();
        if (text is "" or "此电脑")
        {
            Navigate(ComputerRootPath);
            return;
        }

        Navigate(text);
    }

    [RelayCommand]
    private void OpenEntry(LocalFileItemViewModel? item)
    {
        if (item is { IsDirectory: true })
        {
            Navigate(item.FullPath);
        }
    }

    [RelayCommand]
    private async Task NewFolderAsync()
    {
        if (!CanModifyDirectory || _dialogs is null)
        {
            return;
        }

        var name = await _dialogs.PromptTextAsync("新建本地文件夹", "文件夹名称", "新建文件夹");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var trimmed = name.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed is "." or "..")
        {
            NoticeMessage = "文件夹名称包含非法字符。";
            return;
        }

        var target = Path.Combine(CurrentPath, trimmed);
        if (Directory.Exists(target) || File.Exists(target))
        {
            NoticeMessage = $"“{trimmed}”已存在。";
            return;
        }

        try
        {
            Directory.CreateDirectory(target);
            Refresh();
        }
        catch (Exception ex)
        {
            NoticeMessage = $"新建文件夹失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (!CanModifyDirectory || _dialogs is null)
        {
            return;
        }

        var selected = SelectedItems();
        if (selected.Count != 1 || selected[0].IsDrive)
        {
            NoticeMessage = "请选择一个本地文件或文件夹进行重命名。";
            return;
        }

        var entry = selected[0];
        var input = await _dialogs.PromptTextAsync("重命名本地项目", "新名称", entry.Name);
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var trimmed = input.Trim();
        if (trimmed == entry.Name)
        {
            return;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed is "." or "..")
        {
            NoticeMessage = "名称包含非法字符。";
            return;
        }

        var target = Path.Combine(CurrentPath, trimmed);
        if (File.Exists(target) || Directory.Exists(target))
        {
            NoticeMessage = $"“{trimmed}”已存在。";
            return;
        }

        try
        {
            if (entry.IsDirectory)
            {
                Directory.Move(entry.FullPath, target);
            }
            else
            {
                File.Move(entry.FullPath, target);
            }

            Refresh();
        }
        catch (Exception ex)
        {
            NoticeMessage = $"重命名失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (!CanModifyDirectory || _dialogs is null)
        {
            return;
        }

        var selected = SelectedItems().Where(i => !i.IsDrive).ToList();
        if (selected.Count == 0)
        {
            NoticeMessage = "请先选择要删除的本地项目。";
            return;
        }

        var hasFolder = selected.Any(e => e.IsDirectory);
        var subject = selected.Count == 1
            ? $"“{selected[0].Name}”"
            : $"选中的 {selected.Count} 项";
        var msg = $"确定要永久删除本机{subject}吗？"
                  + (hasFolder ? "\n\n文件夹会连同其中的全部内容一起删除。" : string.Empty)
                  + "\n\n此操作不会进入回收站，无法撤销。";

        if (!await _dialogs.ConfirmAsync("删除本地项目", msg, "删除", isDanger: true))
        {
            return;
        }

        var failed = 0;
        string? firstErr = null;
        foreach (var item in selected)
        {
            try
            {
                if (item.IsDirectory)
                {
                    Directory.Delete(item.FullPath, recursive: true);
                }
                else
                {
                    File.Delete(item.FullPath);
                }
            }
            catch (Exception ex)
            {
                failed++;
                firstErr ??= ex.Message;
            }
        }

        Refresh();
        NoticeMessage = failed == 0
            ? $"已删除 {selected.Count} 项。"
            : $"{failed} 项未能删除：{firstErr}";
    }

    [RelayCommand]
    private async Task CopyPathAsync()
    {
        if (_dialogs is null)
        {
            return;
        }

        var selected = SelectedItems();
        var text = selected.Count == 1 ? selected[0].FullPath : (IsAtComputerRoot ? string.Empty : CurrentPath);
        if (text.Length == 0)
        {
            return;
        }

        await _dialogs.CopyToClipboardAsync(text);
        NoticeMessage = "本地路径已复制。";
    }

    [RelayCommand]
    private void DismissNotice() => NoticeMessage = string.Empty;

    public List<LocalFileItemViewModel> SelectedItems() => [.. Entries.Where(e => e.IsSelected)];

    public List<string> SelectedPaths() => [.. Entries.Where(e => e.IsSelected && !e.IsDrive).Select(e => e.FullPath)];

    private static string ResolveDefaultInitialDirectory()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
        {
            return desktop;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
        {
            return home;
        }

        return ComputerRootPath;
    }

    private static IReadOnlyList<QuickPlaceItem> BuildQuickPlaces()
    {
        var places = new List<QuickPlaceItem>
        {
            new("此电脑", ComputerRootPath, "computer")
        };

        void TryAdd(string label, string? path, string kind)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)
                && !places.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                places.Add(new QuickPlaceItem(label, path, kind));
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "desktop");
        if (!string.IsNullOrWhiteSpace(home))
        {
            TryAdd("下载", Path.Combine(home, "Downloads"), "downloads");
        }
        TryAdd("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "documents");
        TryAdd("主目录", home, "home");

        return places;
    }

    private static string NormalizeLocalPath(string path)
    {
        var trimmed = path.Trim();
        if (OperatingSystem.IsWindows() && trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            trimmed += "\\";
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private static IReadOnlyList<LocalPathSegment> BuildSegments(string fullPath)
    {
        var list = new List<LocalPathSegment> { new("此电脑", ComputerRootPath) };
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return list;
        }

        var rootLabel = root.Length > 1 ? root.TrimEnd('\\', '/') : root;
        list.Add(new LocalPathSegment(rootLabel, root));

        var relative = fullPath[root.Length..];
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var acc = root;
        foreach (var part in parts)
        {
            acc = Path.Combine(acc, part);
            list.Add(new LocalPathSegment(part, acc));
        }

        return list;
    }
}
