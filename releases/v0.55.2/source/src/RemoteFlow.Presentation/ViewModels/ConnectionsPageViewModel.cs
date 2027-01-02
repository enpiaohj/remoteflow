using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>连接列表的筛选视图。</summary>
public enum ConnectionFilter
{
    All,
    Favorites,
    Recent,
    Direct
}

/// <summary>「最近连接」的时间范围筛选。</summary>
public enum RecentRange
{
    Today,
    Week,
    All
}

/// <summary>连接列表的排序方式。</summary>
public enum ConnectionSortMode
{
    Name,
    LastConnected,
    Protocol,

    /// <summary>在线在前（探测中 / 未知居中，离线在后），同状态按名称。</summary>
    Status
}

/// <summary>协议筛选选项。<see cref="All"/> 表示不筛选。</summary>
public enum ProtocolFilterOption
{
    All,
    Rdp,
    Ssh,
    Vnc
}

/// <summary>在线状态筛选选项（探测关闭时该筛选整体隐藏）。</summary>
public enum PresenceFilterOption
{
    All,
    Online,
    Offline
}

/// <summary>标签筛选下拉的一项。<see cref="Id"/> 为 null 表示「全部标签」。</summary>
public sealed record TagFilterOption(Guid? Id, string Name, string Color, string Icon = TagIconCatalog.DefaultKey);

/// <summary>「移动到分组」子菜单里的一个目标分组。</summary>
/// <param name="GroupId">null 表示「未分组」。</param>
public sealed record GroupTargetOption(Guid? GroupId, string Name, int Depth);

/// <summary>
/// 「我的连接」页面。承担搜索、筛选、分组与发起连接，
/// 不承担凭据密码编辑（页面职责单一，见产品设计文档 §7.6）。
/// </summary>
public sealed partial class ConnectionsPageViewModel : ObservableObject
{
    private readonly ConnectionService _connections;
    private readonly GroupService _groupService;
    private readonly DefaultGroupResolver _defaultGroupResolver;
    private readonly ConnectionSearchService _search;
    private readonly IHistoryRepository _history;
    private readonly IDialogService _dialogs;
    private readonly AppSettings _settings;
    private readonly JsonSettingsStore _settingsStore;
    private readonly ILogger<ConnectionsPageViewModel> _logger;
    private readonly IUiDispatcher _ui;

    /// <summary>在线探测。可空以允许单元测试以 null 构造（不测探测）。</summary>
    private readonly PresenceProbeService? _probe;
    private readonly IFileTransferLauncher? _fileTransferLauncher;

    /// <summary>当前批量探测的取消令牌。新探测 / 重新加载都会取消上一批。</summary>
    private CancellationTokenSource? _probeCts;

    /// <summary>只读会话管理：详情面板展示当前连接状态 / 刷新等用，不在此创建会话。
    /// 可空以允许单元测试以 null 构造（不测会话相关）。</summary>
    private readonly SessionManager? _sessions;

    /// <summary>选中连接的历史条数与最近一次时长（供详情「使用信息」）。</summary>
    private int _selectedHistoryCount;
    private TimeSpan? _selectedLastDuration;

    /// <summary>多选模式下被勾选的连接。批量动作的作用域。</summary>
    public ObservableCollection<ConnectionItemViewModel> SelectedConnections { get; } = [];

    /// <summary>详情面板迷你图表展示的历史条数。</summary>
    private const int SparkCount = 10;

    /// <summary>全量数据。搜索与筛选都在其之上进行，避免每次都回数据库。</summary>
    private readonly List<ConnectionItemViewModel> _allItems = [];

    /// <summary>本次运行是否已确立过选中项：用于“首次默认选最近连接，之后不反复跳”。</summary>
    private bool _selectionEstablished;

    private IReadOnlyList<ConnectionGroup> _groups = [];
    private IReadOnlyDictionary<Guid, string> _groupNames = new Dictionary<Guid, string>();
    private IReadOnlyDictionary<Guid, string> _tagNames = new Dictionary<Guid, string>();
    private IReadOnlyDictionary<Guid, string> _tagColors = new Dictionary<Guid, string>();
    private IReadOnlyDictionary<Guid, string> _tagIcons = new Dictionary<Guid, string>();

    public ConnectionsPageViewModel(
        ConnectionService connections,
        GroupService groupService,
        DefaultGroupResolver defaultGroup,
        ConnectionSearchService search,
        IHistoryRepository history,
        IDialogService dialogs,
        AppSettings settings,
        JsonSettingsStore settingsStore,
        ILogger<ConnectionsPageViewModel> logger,
        IUiDispatcher uiDispatcher,
        SessionManager sessions,
        PresenceProbeService? probe = null,
        IFileTransferLauncher? fileTransferLauncher = null,
        IWakeOnLanSender? wakeSender = null,
        RemoteFlow.Core.Acceleration.IAccelerationService? acceleration = null,
        RemoteFlow.Core.MacStream.IMacStreamService? macStream = null,
        RemoteFlow.Core.P2p.IP2pService? p2p = null)
    {
        _wakeSender = wakeSender;
        _connections = connections;
        _ui = uiDispatcher;
        _groupService = groupService;
        _defaultGroupResolver = defaultGroup;
        _search = search;
        _history = history;
        _dialogs = dialogs;
        _settings = settings;
        _settingsStore = settingsStore;
        _logger = logger;
        _sessions = sessions;
        _probe = probe;
        _fileTransferLauncher = fileTransferLauncher;
        _acceleration = acceleration;
        _macStream = macStream;
        _p2p = p2p;
        if (_p2p is not null)
        {
            _p2p.StatusChanged += (_, _) => _ = RefreshOnlineP2pPeersAsync();
            StartP2pPeerAutoRefreshLoop();
        }

        Items = [];

        // 会话集合快照变化（创建 / 任意状态跳变 / 移除）会改变选中连接的实时状态与“最近连接”，
        // 统一订阅聚合 SessionsChanged 一次刷新详情，不再逐会话订阅 StateChanged。
        if (_sessions is not null)
        {
            _sessions.SessionsChanged += OnSessionsChanged;
            _sessions.LastConnectedUpdated += OnLastConnectedUpdated;
        }

        if (_acceleration is not null)
        {
            _acceleration.StateChanged += OnAccelerationStateChanged;
            _acceleration.OnlineSummariesChanged += OnAccelerationOnlineSummariesChanged;
        }
    }

    /// <summary>
    /// 会话连接成功并写完「最近连接时间」后，把行里缓存的时间同步过来并重排 / 重算计数。
    /// 事件在线程池线程触发；列表行是 UI 对象，先 marshal 回 UI 线程。
    /// </summary>
    private void OnLastConnectedUpdated(object? sender, Guid profileId)
    {
        if (_ui.RequeueIfNeeded(() => OnLastConnectedUpdated(sender, profileId)))
        {
            return;
        }

        _ = RefreshLastConnectedAsync(profileId);
    }

    private async Task RefreshLastConnectedAsync(Guid profileId)
    {
        try
        {
            var fresh = await _connections.GetByIdAsync(profileId);
            var item = _allItems.FirstOrDefault(i => i.Id == profileId);
            if (fresh is null || item is null)
            {
                return;
            }

            item.ApplyLastConnectedAt(fresh.LastConnectedAt);

            // 最近连接视图的成员 / 排序 / 计数都由 LastConnectedAt 决定，需要重新应用筛选。
            ApplyFilter();
            RaiseViewCounts();
            OnPropertyChanged(nameof(SelectedLastConnectedText));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "刷新连接 {ProfileId} 的最近连接时间失败", profileId);
        }
    }

    // ── 连接资源树（左栏）────────────────────────────────────────

    /// <summary>根级分组节点（含末尾「未分组」）。树始终反映全量数据，计数不受筛选影响。</summary>
    public ObservableCollection<ConnectionGroupNodeViewModel> GroupNodes { get; } = [];

    /// <summary>
    /// 左树的摊平节点（折叠的分组不展开子级）。列表本身永远扁平——分组维度由左树承担，
    /// 选中某个分组后中央列表只显示该分组子树内的连接。
    /// </summary>
    public ObservableCollection<ConnectionGroupNodeViewModel> FlatTreeNodes { get; } = [];

    /// <summary>智能视图（树顶部的快捷入口）。与 <see cref="ConnectionFilter"/> 一一对应。</summary>
    /// <remarks>重写 <see cref="object.ToString"/> 返回名称：ListBoxItem 的 UIA Name
    /// 取自该项的 ToString，屏幕阅读器与自动化工具读到的应是友好名而非属性转储。</remarks>
    public sealed record SmartViewOption(ConnectionFilter FilterValue, string Name, string IconResourceKey)
    {
        public override string ToString() => Name;
    }

    public IReadOnlyList<SmartViewOption> SmartViews { get; } =
    [
        new(ConnectionFilter.All, "所有设备", "ResourceIcon.AllDevices"),
        new(ConnectionFilter.Favorites, "收藏", "ResourceIcon.Favorites"),
        new(ConnectionFilter.Recent, "最近连接", "ResourceIcon.Recent"),
        new(ConnectionFilter.Direct, "托管设备", "ResourceIcon.Direct"),
    ];

    /// <summary>左树当前选中的智能视图；选中分组时为 null。</summary>
    [ObservableProperty]
    private SmartViewOption? _selectedSmartView;

    /// <summary>左树当前选中的分组（含子树过滤）；未选分组时为 null。</summary>
    [ObservableProperty]
    private ConnectionGroupNodeViewModel? _selectedGroupNode;

    /// <summary>正在以代码同步 <see cref="SelectedSmartView"/>，抑制回写循环。</summary>
    private bool _syncingSmartView;

    partial void OnSelectedSmartViewChanged(SmartViewOption? value)
    {
        if (_syncingSmartView || value is null)
        {
            return;
        }

        _syncingSmartView = true;
        SelectedGroupNode = null;
        _syncingSmartView = false;

        // 上面清空 SelectedGroupNode 时 _syncingSmartView 仍是 true，OnSelectedGroupNodeChanged
        // 的守卫会原样跳过整个方法体（含 HasGroupFilter / ViewTitle 的变更通知）——不补发，
        // UI 上「分组浏览」提示条会在切到智能视图后残留分组名（Windows「退出分组」胶囊、
        // macOS 资源导航同款胶囊都靠这两个属性隐藏)。
        OnPropertyChanged(nameof(HasGroupFilter));
        OnPropertyChanged(nameof(ViewTitle));
        OnPropertyChanged(nameof(IsDirectView));
        OnPropertyChanged(nameof(HostColumnHeaderText));

        if (Filter != value.FilterValue)
        {
            Filter = value.FilterValue;
        }
        else
        {
            // Filter 未变（如从分组切回「所有设备」），但分组选中刚被清空，
            // 过滤结果仍是分组残留——必须重跑 ApplyFilter 才能恢复全量。
            ApplyFilter();
        }
        TriggerPresenceProbeIfEnabled();
    }

    partial void OnSelectedGroupNodeChanged(ConnectionGroupNodeViewModel? value)
    {
        if (_syncingSmartView)
        {
            return;
        }

        _syncingSmartView = true;
        SelectedSmartView = null;
        _syncingSmartView = false;

        // 分组是独立的过滤域：不继承智能视图的过滤（收藏 / 最近连接）与时间范围
        // （今天 / 7 天），否则三层过滤叠加会让分组内容显示错误——例如从
        // 「最近连接（今天）」点进分组，今天没连过的机器全部消失（v0.19.0 回归）。
        if (Filter != ConnectionFilter.All)
        {
            Filter = ConnectionFilter.All;
        }
        if (RecentRange != RecentRange.All)
        {
            RecentRange = RecentRange.All;
        }

        OnPropertyChanged(nameof(HasGroupFilter));
        OnPropertyChanged(nameof(ViewTitle));
        OnPropertyChanged(nameof(IsDirectView));
        OnPropertyChanged(nameof(HostColumnHeaderText));
        ApplyFilter();
        TriggerPresenceProbeIfEnabled();
    }

    /// <summary>当前是否处于「按分组浏览」（左树选中了某个分组）。</summary>
    public bool HasGroupFilter => SelectedGroupNode is not null;

    /// <summary>列表标题：分组名优先，其次智能视图名。</summary>
    public string ViewTitle => SelectedGroupNode?.Name
        ?? Filter switch
        {
            ConnectionFilter.Favorites => "收藏",
            ConnectionFilter.Recent => "最近连接",
            ConnectionFilter.Direct => "托管设备",
            _ => "所有设备"
        };

    /// <summary>清除分组过滤，回到「全部连接」。</summary>
    [RelayCommand]
    private void ClearGroupFilter()
    {
        SelectedGroupNode = null;
        SelectedSmartView = SmartViews[0];
    }

    /// <summary>树计数徽章：各智能视图的全量计数（高速直连设备独立计入「直连设备」，不混入「所有设备」）。</summary>
    public int AllCount => _allItems.Count(i => !IsDirectFastItem(i));

    /// <summary>读取全部已保存设备（命令面板用；不依赖工作台是否已加载）。</summary>
    public Task<IReadOnlyList<ConnectionProfile>> GetAllProfilesAsync(CancellationToken ct = default)
        => _connections.GetAllAsync(ct);

    public int FavoritesCount => _allItems.Count(i => !IsDirectFastItem(i) && i.IsFavorite);

    public int RecentCount => _allItems.Count(i => !IsDirectFastItem(i) && i.LastConnectedAt is not null);

    public int DirectCount => GetDirectDisplayItems().Count;

    /// <summary>「直连设备」中当前在线的设备数量（含已在线的本机与远端设备，与列表所见一致）。</summary>
    public int DirectOnlineCount => GetDirectDisplayItems().Count(i => i.IsLocalSelfDevice ? i.IsLocalSelfOnline : i.IsP2pOnline);

    public bool HasDirectOnlineDevices => DirectOnlineCount > 0;

    /// <summary>当前是否处于「直连设备」视图（列表第 2 列列头自动切换为「设备识别码」）。</summary>
    public bool IsDirectView => Filter == ConnectionFilter.Direct && SelectedGroupNode is null;

    public string HostColumnHeaderText => IsDirectView ? "设备识别码 / 地址" : "IP / 主机";

    private void RaiseViewCounts()
    {
        OnPropertyChanged(nameof(AllCount));
        OnPropertyChanged(nameof(FavoritesCount));
        OnPropertyChanged(nameof(RecentCount));
        OnPropertyChanged(nameof(DirectCount));
        OnPropertyChanged(nameof(DirectOnlineCount));
        OnPropertyChanged(nameof(HasDirectOnlineDevices));
        OnPropertyChanged(nameof(IsDirectView));
        OnPropertyChanged(nameof(HostColumnHeaderText));
        OnPropertyChanged(nameof(TotalConnectionCount));
        OnPropertyChanged(nameof(TotalConnectionsDisplay));
    }

    /// <summary>「移动到分组」子菜单用的扁平分组列表（含「未分组」）。</summary>
    [ObservableProperty]
    private IReadOnlyList<GroupTargetOption> _groupTargets = [];

    /// <summary>新建连接对话框「分组」的默认值——固定落在内置“我的设备”。</summary>
    public Guid? DefaultGroupId { get; private set; }

    // ── 详情面板：按连接的历史与迷你图表 ─────────────────────────

    /// <summary>当前选中连接的历史记录（倒序），供详情面板「连接历史」列表。</summary>
    public ObservableCollection<HistoryItemViewModel> SelectedItemHistory { get; } = [];

    /// <summary>迷你柱状图的柱子（最近 10 次，按时间正序），高度已归一化到 0~1。</summary>
    public ObservableCollection<SparkBar> SelectedItemSparkline { get; } = [];

    public bool SelectedItemHasHistory => SelectedItemHistory.Count > 0;

    private string _selectedSparklineSummary = string.Empty;

    /// <summary>迷你图上方的一行摘要：「8 成功 · 2 失败」（与柱子同一批最近记录）。</summary>
    public string SelectedSparklineSummary => _selectedSparklineSummary;

    partial void OnSelectedItemChanged(ConnectionItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedItem));
        _ = LoadSelectedHistoryAsync(value);
    }

    private async Task LoadSelectedHistoryAsync(ConnectionItemViewModel? item)
    {
        SelectedItemHistory.Clear();
        SelectedItemSparkline.Clear();
        _selectedSparklineSummary = string.Empty;
        OnPropertyChanged(nameof(SelectedSparklineSummary));

        if (item is null)
        {
            _selectedHistoryCount = 0;
            _selectedLastDuration = null;
            OnPropertyChanged(nameof(SelectedItemHasHistory));
            RaiseSelectedDetail();
            return;
        }

        try
        {
            var entries = await _history.GetByConnectionAsync(item.Id, 50);
            if (!ReferenceEquals(SelectedItem, item))
            {
                return; // 选中已切走：丢弃本次迟到结果，避免详情历史与当前选中错行
            }

            var count = await _history.CountByConnectionAsync(item.Id);
            if (!ReferenceEquals(SelectedItem, item))
            {
                return;
            }

            _selectedHistoryCount = count;
            _selectedLastDuration = entries.FirstOrDefault()?.Duration;

            foreach (var entry in entries)
            {
                SelectedItemHistory.Add(new HistoryItemViewModel(entry));
            }

            // 迷你图：最近 10 次，按时间正序；柱高按时长归一化，无时长（未完成 / 失败）取一个最小值。
            var recent = entries.Take(SparkCount).Reverse().ToList();
            var maxMinutes = recent
                .Select(e => e.Duration?.TotalMinutes ?? 0)
                .DefaultIfEmpty(0)
                .Max();

            foreach (var entry in recent)
            {
                var minutes = entry.Duration?.TotalMinutes ?? 0;
                var ratio = maxMinutes > 0 ? minutes / maxMinutes : 0;
                SelectedItemSparkline.Add(new SparkBar(
                    Math.Max(0.12, ratio),
                    entry.Result == ConnectionResult.Success ? "Status.Success" : "Status.Danger",
                    $"{DateTimeDisplay.Compact(entry.StartedAt)} · {(entry.Duration is { } d ? FormatDuration(d) : "未完成")}"));
            }

            var succeeded = recent.Count(e => e.Result == ConnectionResult.Success);
            _selectedSparklineSummary = recent.Count == 0
                ? string.Empty
                : $"{succeeded} 成功 · {recent.Count - succeeded} 失败";
            OnPropertyChanged(nameof(SelectedSparklineSummary));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载连接历史失败：{ConnectionId}", item.Id);
        }

        OnPropertyChanged(nameof(SelectedItemHasHistory));
        RaiseSelectedDetail();
    }

    private static string FormatDuration(TimeSpan d) => d switch
    {
        { TotalMinutes: < 1 } => $"{(int)d.TotalSeconds} 秒",
        { TotalHours: < 1 } => $"{(int)d.TotalMinutes} 分钟",
        _ => $"{(int)d.TotalHours} 小时 {d.Minutes} 分"
    };

    // ── 详情面板：连接状态与使用信息 ──────────────────────────────

    private string _selectedStatusText = "未连接";
    private string _selectedStatusBrushKey = "Status.Idle";

    public string SelectedConnectionStatusText => _selectedStatusText;
    public string SelectedConnectionStatusBrushKey => _selectedStatusBrushKey;

    public string SelectedLastConnectedText => SelectedItem?.LastConnectedDisplay ?? "—";
    public string SelectedLastDurationText => _selectedLastDuration is { } d ? FormatDuration(d) : "—";
    public string SelectedTotalConnectionsText => $"{_selectedHistoryCount} 次";
    public string SelectedCreatedAtText => SelectedItem?.CreatedAtDisplay ?? "—";

    /// <summary>聚合 <see cref="SessionManager.SessionsChanged"/>：会话创建 / 任意状态跳变 / 移除后
    /// 重算右侧详情状态并刷新连接行的实时已连接状态。事件可在任意线程触发，
    /// 由 <see cref="RefreshSessionDependentState"/> marshal 回 UI。</summary>
    private void OnSessionsChanged(object? sender, EventArgs e) => RefreshSessionDependentState();

    private void RefreshSessionDependentState()
    {
        if (_ui.RequeueIfNeeded(RefreshSessionDependentState))
        {
            return;
        }

        RefreshItemsRealtimeState();
        RaiseSelectedDetail();
    }

    /// <summary>
    /// 把全量连接行的实时状态对齐到 SessionManager 快照：<see cref="ConnectionItemViewModel.IsConnected"/>
    /// 只认“真正已连接”，<see cref="ConnectionItemViewModel.HasActiveSession"/> 表示任意活动（含 Connecting/Failed）。
    /// 我的连接 / 收藏 / 最近连接三视图与分组树共用同一批 <see cref="_allItems"/>，改一处即全同步；不落库。
    /// </summary>
    private void RefreshItemsRealtimeState()
    {
        if (_sessions is null)
        {
            return;
        }

        foreach (var item in _allItems)
        {
            ApplyRealtimeState(item);
        }
        foreach (var item in _transientP2pItems)
        {
            ApplyRealtimeState(item);
        }

        // 「已连接」也是在线数的一部分；会话状态跳变会影响状态栏在线计数。
        RefreshPresenceCounts();
    }

    private void ApplyRealtimeState(ConnectionItemViewModel item)
    {
        if (_sessions is null || item.IsLocalSelfDevice)
        {
            return;
        }

        var p2pId = item.Profile.Network.P2pTargetDeviceId;
        var matches = _sessions.ActiveSessions
            .Where(x => x.Profile.Id == item.Id
                        || (p2pId is { } tid && x.Profile.Network.P2pTargetDeviceId == tid))
            .ToArray();
        item.IsConnected = matches.Any(x => x.State == ConnectionState.Connected);
        item.HasActiveSession = matches.Length > 0;
        item.IsConnecting = matches.Any(x => x.State is ConnectionState.Connecting or ConnectionState.Reconnecting);
        item.IsFailed = matches.Any(x => x.State == ConnectionState.Failed);
    }

    private void RaiseSelectedDetail()
    {
        var item = SelectedItem;
        var p2pId = item?.Profile.Network.P2pTargetDeviceId;
        var matches = item is null || item.IsLocalSelfDevice
            ? Array.Empty<IRemoteSession>()
            : (_sessions?.ActiveSessions ?? Array.Empty<IRemoteSession>())
                .Where(s => s.Profile.Id == item.Id
                            || (p2pId is { } tid && s.Profile.Network.P2pTargetDeviceId == tid)).ToArray();

        if (matches.Any(s => s.State == ConnectionState.Connected))
        {
            _selectedStatusText = "已连接";
            _selectedStatusBrushKey = "Status.Info";
        }
        else if (matches.Any(s => s.State is ConnectionState.Connecting or ConnectionState.Reconnecting))
        {
            _selectedStatusText = "连接中";
            _selectedStatusBrushKey = "Status.Warning";
        }
        else if (matches.Any(s => s.State == ConnectionState.Failed))
        {
            _selectedStatusText = "连接失败";
            _selectedStatusBrushKey = "Status.Danger";
        }
        else
        {
            _selectedStatusText = "未连接";
            _selectedStatusBrushKey = "Status.Idle";
        }

        OnPropertyChanged(nameof(SelectedConnectionStatusText));
        OnPropertyChanged(nameof(SelectedConnectionStatusBrushKey));
        OnPropertyChanged(nameof(SelectedLastConnectedText));
        OnPropertyChanged(nameof(SelectedLastDurationText));
        OnPropertyChanged(nameof(SelectedTotalConnectionsText));
        OnPropertyChanged(nameof(SelectedCreatedAtText));
    }

    /// <summary>
    /// 当前显示的连接（已应用搜索与筛选）。
    /// <para>「最近连接」筛选下按 <see cref="ConnectionItemViewModel.RecentBucket"/> 分组显示，
    /// 分组由 UI 层承接（WPF 用 <c>CollectionViewSource</c>，Avalonia 用其自有分组），
    /// VM 只维护扁平集合并通过 <see cref="IsRecentView"/> 告知是否应分组。</para>
    /// </summary>
    public ObservableCollection<ConnectionItemViewModel> Items { get; }

    // ── 分页 ─────────────────────────────────────────────────────
    // Items 只放「当前页」；_filtered 是筛选后的全部。PageSize 默认 0 = 不分页（macOS 端未提供分页条，行为不变），
    // Windows 列表页打开时设为 20。

    private List<ConnectionItemViewModel> _filtered = [];
    private string _filterSignature = string.Empty;
    private int _currentPage = 1;

    /// <summary>每页条数：正数 = 固定；0 = 不分页。</summary>
    [ObservableProperty]
    private int _pageSize;

    public IReadOnlyList<PageSizeOption> PageSizeOptions { get; } = PageSizeOption.Defaults;

    /// <summary>页码按钮（带省略号）。</summary>
    public ObservableCollection<PageButtonItem> PageButtons { get; } = [];

    /// <summary>筛选后的连接总数（跨页）。</summary>
    public int TotalCount => _filtered.Count;

    private int EffectivePageSize => PageSize;

    public int TotalPages
    {
        get
        {
            var size = EffectivePageSize;
            return size <= 0 || _filtered.Count == 0 ? 1 : (_filtered.Count + size - 1) / size;
        }
    }

    public int CurrentPage
    {
        get => _currentPage;
        set
        {
            var clamped = Math.Clamp(value, 1, TotalPages);
            if (clamped == _currentPage)
            {
                return;
            }

            _currentPage = clamped;
            OnPropertyChanged();
            RebuildPage();
        }
    }

    /// <summary>分页条显示：开启了分页且有数据。</summary>
    public bool IsPagerVisible => PageSize != 0 && _filtered.Count > 0;

    public bool CanGoPrevious => _currentPage > 1;

    public bool CanGoNext => _currentPage < TotalPages;

    partial void OnPageSizeChanged(int value)
    {
        _currentPage = 1;
        OnPropertyChanged(nameof(CurrentPage));
        RebuildPage();
    }

    [RelayCommand]
    private void GoToPage(int page) => CurrentPage = page;

    [RelayCommand]
    private void PreviousPage() => CurrentPage--;

    [RelayCommand]
    private void NextPage() => CurrentPage++;

    private void RefreshPager()
    {
        PageButtons.Clear();
        var total = TotalPages;
        var current = _currentPage;
        if (PageSize != 0)
        {
            var numbers = new List<int>();
            if (total <= 7)
            {
                numbers.AddRange(Enumerable.Range(1, total));
            }
            else
            {
                numbers.Add(1);
                if (current > 3)
                {
                    numbers.Add(0);
                }

                for (var n = Math.Max(2, current - 1); n <= Math.Min(total - 1, current + 1); n++)
                {
                    numbers.Add(n);
                }

                if (current < total - 2)
                {
                    numbers.Add(0);
                }

                numbers.Add(total);
            }

            foreach (var n in numbers)
            {
                PageButtons.Add(new PageButtonItem(n, n == current));
            }
        }

        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(IsPagerVisible));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
    }

    /// <summary>按 Id 找到连接；它在筛选结果里但不在当前页时先翻到它所在的页，让选中项一定可见。</summary>
    private ConnectionItemViewModel? FindAndShow(Guid id)
    {
        var index = _filtered.FindIndex(i => i.Id == id);
        var size = EffectivePageSize;
        if (index >= 0 && size > 0 && !Items.Any(i => i.Id == id))
        {
            CurrentPage = index / size + 1;
        }

        return Items.FirstOrDefault(i => i.Id == id);
    }

    /// <summary>请求打开一个连接（双击 / Enter / 右键连接）。由 MainViewModel 统一开会话。</summary>
    public event EventHandler<ConnectionProfile>? OpenConnectionRequested;

    /// <summary>请求主窗口切换一级页面（详情「查看全部历史」等）。</summary>
    public event EventHandler<NavigationPage>? NavigationRequested;

    [ObservableProperty]
    private ConnectionItemViewModel? _selectedItem;

    /// <summary>搜索词。输入即过滤。</summary>
    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private ConnectionFilter _filter = ConnectionFilter.All;

    /// <summary>「我的连接」页内的名称 / IP / 标签筛选（独立于顶部全局搜索）。</summary>
    [ObservableProperty]
    private string _pageFilterText = string.Empty;

    /// <summary>协议筛选。</summary>
    [ObservableProperty]
    private ProtocolFilterOption _protocolFilter = ProtocolFilterOption.All;

    /// <summary>标签筛选（下拉首项「全部标签」= 不筛选）。</summary>
    [ObservableProperty]
    private TagFilterOption _tagFilter = new(null, "全部标签", "");

    /// <summary>标签筛选选项。加载时由真实标签重建。</summary>
    public IReadOnlyList<TagFilterOption> TagFilterOptions { get; private set; } = [new(null, "全部标签", "")];

    /// <summary>在线状态筛选（探测关闭时该下拉整体隐藏）。</summary>
    [ObservableProperty]
    private PresenceFilterOption _presenceFilter = PresenceFilterOption.All;

    public IReadOnlyList<PresenceFilterOption> PresenceFilterOptions { get; } =
        [PresenceFilterOption.All, PresenceFilterOption.Online, PresenceFilterOption.Offline];

    /// <summary>
    /// 在线探测是否启用（设置项的页面内快照，随每次加载刷新）。
    /// 关闭时隐藏状态筛选下拉与列内探测态，工具条保留手动「探测」入口。
    /// </summary>
    public bool PresenceProbeEnabled { get; private set; }

    /// <summary>排序方式。</summary>
    [ObservableProperty]
    private ConnectionSortMode _sortMode = ConnectionSortMode.Name;

    /// <summary>「最近连接」的时间范围。</summary>
    [ObservableProperty]
    private RecentRange _recentRange = RecentRange.Today;

    public IReadOnlyList<ProtocolFilterOption> ProtocolFilterOptions { get; } =
        [ProtocolFilterOption.All, ProtocolFilterOption.Rdp, ProtocolFilterOption.Ssh, ProtocolFilterOption.Vnc];

    public IReadOnlyList<ConnectionSortMode> SortModeOptions { get; } =
        [ConnectionSortMode.Name, ConnectionSortMode.LastConnected, ConnectionSortMode.Protocol, ConnectionSortMode.Status];

    /// <summary>「最近连接」视图的时间范围选项（下拉胶囊用）。</summary>
    public IReadOnlyList<RecentRange> RecentRangeOptions { get; } =
        [RecentRange.Today, RecentRange.Week, RecentRange.All];

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>是否处于多选模式。</summary>
    [ObservableProperty]
    private bool _isMultiSelect;

    public bool HasSelection => SelectedConnections.Count > 0;

    /// <summary>批量条文案：「已选择 N 项」。</summary>
    public string SelectionSummary => $"已选择 {SelectedConnections.Count} 项";

    /// <summary>进入多选但还没勾选时，只显示提示条（不显示一排业务按钮）。</summary>
    public bool IsSelectionHintVisible => IsMultiSelect && !HasSelection;

    /// <summary>勾选 ≥1 项即显示批量操作栏（勾选框常驻可见，不再有独立的多选模式开关）。</summary>
    public bool IsBatchBarVisible => HasSelection;

    /// <summary>当前是否有选中行（动作条「连接 / Ping / 编辑」的可用性）。</summary>
    public bool HasSelectedItem => SelectedItem is not null;

    /// <summary>收藏动作的文案随选择变化：所选都已是收藏 → 显示「取消收藏」，否则「收藏」。</summary>
    public string FavoriteActionText => SelectedConnections.Any(i => !i.IsFavorite) ? "收藏" : "取消收藏";

    /// <summary>筛选结果（含其它页）是否已全部勾选。</summary>
    public bool IsAllSelected => SelectedConnections.Count > 0
        && _filtered.Count > 0
        && SelectedConnections.Count >= _filtered.Count
        && _filtered.All(SelectedConnections.Contains);

    partial void OnIsMultiSelectChanged(bool value)
    {
        // 进入多选清空旧选择；退出多选同样清空。已选项可能在其它页，必须逐个复位。
        foreach (var item in SelectedConnections.ToList())
        {
            item.IsSelected = false;
        }

        SelectedConnections.Clear();
        RefreshSelectionSummary();
    }

    /// <summary>列表为空时显示的说明文字，区分「没有数据」与「没有匹配结果」。</summary>
    [ObservableProperty]
    private string _emptyMessage = "还没有任何连接。点击“新建连接”开始。";

    public bool IsEmpty => Items.Count == 0;

    public bool ShowEmptyState => IsEmpty && !IsLoading;
    public bool ShowLoadingState => IsEmpty && IsLoading;
    public bool HasConnections => _allItems.Count > 0;

    // 先判断资源域是否为空，再判断搜索条件，避免把「收藏里搜不到」误报成「还没收藏」。
    public string EmptyStateKind => Filter == ConnectionFilter.Direct && SelectedGroupNode is null && DirectCount == 0 ? "Direct"
        : !HasConnections ? "Library"
        : SelectedGroupNode is { TotalCount: 0 } ? "Group"
        : Filter == ConnectionFilter.Favorites && FavoritesCount == 0 ? "Favorites"
        : Filter == ConnectionFilter.Recent && RecentCount == 0 ? "Recent"
        : "NoMatches";

    public string EmptyTitle => EmptyStateKind switch
    {
        "Direct" => "等待托管设备上线",
        "Library" => "从第一个连接开始",
        "Group" => "这个分组还没有连接",
        "Favorites" => "把常用连接放在手边",
        "Recent" => "连接后，从这里快速回来",
        _ => "没有找到匹配的连接"
    };

    public string EmptyDescription => EmptyStateKind switch
    {
        "Direct" => "开启 RemoteFlow 托管服务的 Windows / Mac 设备（含 P2P 跨网直连与 Mac 高速隧道）会统一归集在这里，支持自动优选链路一键连接。",
        "Library" => "添加远程设备，在一个工作台管理 RDP、SSH 与 VNC 连接。已有连接列表？也可以从 CSV 导入。",
        "Group" => $"在“{ViewTitle}”中新建连接，或从其他分组将已有连接移动到这里。",
        "Favorites" => "在设备列表中点击星标收藏，下次就能在这里快速找到。",
        "Recent" => "成功连接过的设备会出现在这里，方便继续上次的工作。",
        _ => $"当前“{ViewTitle}”中没有符合条件的连接。试试其他关键词，或重置搜索与筛选。"
    };

    public string EmptyIconKey => EmptyStateKind switch
    {
        "Direct" => "Ui.P2p",
        "Group" => "Ui.Folder",
        "Favorites" => "Ui.Favorite",
        "Recent" => "Ui.Recent",
        "NoMatches" => "Ui.Search",
        _ => "Ui.Connections"
    };

    public string EmptyActionText => EmptyStateKind switch
    {
        "Direct" => "刷新在线设备",
        "Library" => "新建连接",
        "Group" => "在此分组新建连接",
        "NoMatches" => "重置搜索与筛选",
        _ => "浏览所有设备"
    };

    public bool ShowImportHint => EmptyStateKind == "Library";
    public string EmptyActionHint => EmptyStateKind == "NoMatches"
        ? "保留当前分组或视图；最近连接恢复为全部时间"
        : EmptyStateKind == "Library" ? "支持 RDP · SSH · VNC" : string.Empty;

    partial void OnIsLoadingChanged(bool value) => RaiseEmptyState();

    private void RaiseEmptyState()
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowLoadingState));
        OnPropertyChanged(nameof(HasConnections));
        OnPropertyChanged(nameof(EmptyStateKind));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        OnPropertyChanged(nameof(EmptyIconKey));
        OnPropertyChanged(nameof(EmptyActionText));
        OnPropertyChanged(nameof(EmptyActionHint));
        OnPropertyChanged(nameof(ShowImportHint));
    }

    /// <summary>重置搜索与附加筛选，保留当前资源域和排序。</summary>
    [RelayCommand]
    private void ResetEmptyFilters()
    {
        SearchText = string.Empty;
        PageFilterText = string.Empty;
        ClearFilters();
        if (IsRecentView)
        {
            RecentRange = RecentRange.All;
        }
    }

    [RelayCommand]
    private void BrowseAllConnections()
    {
        ResetEmptyFilters();
        ClearGroupFilter();
    }

    [RelayCommand]
    private async Task EmptyActionAsync()
    {
        switch (EmptyStateKind)
        {
            case "Direct":
                await RefreshOnlineP2pPeersAsync();
                break;
            case "Library":
            case "Group":
                await CreateConnectionAsync(defaultGroupId: SelectedGroupNode?.GroupId);
                break;
            case "NoMatches":
                ResetEmptyFilters();
                break;
            default:
                BrowseAllConnections();
                break;
        }
    }

    [RelayCommand]
    private void OpenImportSettings() => NavigationRequested?.Invoke(this, NavigationPage.Settings);

    /// <summary>「最近连接」视图专属：日期分组 + 时间范围筛选。</summary>
    public bool IsRecentView => Filter == ConnectionFilter.Recent;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnPageFilterTextChanged(string value) => ApplyFilter();

    partial void OnProtocolFilterChanged(ProtocolFilterOption value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        ApplyFilter();
    }

    partial void OnTagFilterChanged(TagFilterOption value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        ApplyFilter();
    }

    partial void OnPresenceFilterChanged(PresenceFilterOption value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        ApplyFilter();
    }

    partial void OnSortModeChanged(ConnectionSortMode value)
    {
        OnPropertyChanged(nameof(NameHeaderText));
        OnPropertyChanged(nameof(ProtocolHeaderText));
        OnPropertyChanged(nameof(RecentHeaderText));
        OnPropertyChanged(nameof(StatusHeaderText));
        ApplyFilter();
    }

    /// <summary>协议 / 标签 / 状态任一筛选偏离默认值（决定「清除筛选」是否显示）。</summary>
    public bool HasActiveFilters => ProtocolFilter != ProtocolFilterOption.All
        || TagFilter.Id is not null
        || PresenceFilter != PresenceFilterOption.All;

    /// <summary>把协议 / 标签 / 状态筛选恢复为默认；搜索词与排序不动。</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        ProtocolFilter = ProtocolFilterOption.All;
        TagFilter = TagFilterOptions[0];
        PresenceFilter = PresenceFilterOption.All;
    }

    /// <summary>点列头排序。排序方式取代原先的下拉框，当前排序列的列头文字带方向箭头。</summary>
    [RelayCommand]
    private void SortBy(ConnectionSortMode mode) => SortMode = mode;

    public string NameHeaderText => SortMode == ConnectionSortMode.Name ? "名称 ↑" : "名称";

    public string ProtocolHeaderText => SortMode == ConnectionSortMode.Protocol ? "协议 ↑" : "协议";

    public string StatusHeaderText => SortMode == ConnectionSortMode.Status ? "状态 ↑" : "状态";

    /// <summary>状态排序的先后：已有会话与在线在前，离线在后。</summary>
    public static int StatusRank(ConnectionItemViewModel item) => item.HasActiveSession ? 0 : item.Presence switch
    {
        PresenceState.Online => 1,
        PresenceState.Probing or PresenceState.Unknown => 2,
        _ => 3
    };

    public string RecentHeaderText => SortMode == ConnectionSortMode.LastConnected ? "最近连接 ↓" : "最近连接";

    partial void OnRecentRangeChanged(RecentRange value)
    {
        ApplyFilter();
        TriggerPresenceProbeIfEnabled();
    }

    partial void OnFilterChanged(ConnectionFilter value)
    {
        OnPropertyChanged(nameof(IsRecentView));
        OnPropertyChanged(nameof(IsDirectView));
        OnPropertyChanged(nameof(HostColumnHeaderText));
        SyncSmartViewSelection();
        ApplyFilter();
        if (value == ConnectionFilter.Direct)
        {
            RefreshOnlineP2pPeersIfStale();
        }
    }

    /// <summary>让左树智能视图的选中态与 Filter / 分组过滤保持一致（分组浏览时无选中项）。</summary>
    private void SyncSmartViewSelection()
    {
        if (HasGroupFilter)
        {
            if (SelectedSmartView is not null)
            {
                _syncingSmartView = true;
                SelectedSmartView = null;
                _syncingSmartView = false;
            }
            return;
        }

        var expected = SmartViews.FirstOrDefault(v => v.FilterValue == Filter);
        if (!ReferenceEquals(SelectedSmartView, expected))
        {
            _syncingSmartView = true;
            SelectedSmartView = expected;
            _syncingSmartView = false;
        }
    }


    // ── 数据加载 ──────────────────────────────────────────────────

    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            DefaultGroupId = await _defaultGroupResolver.ResolveDefaultAsync(ct);

            var profiles = await _connections.GetAllAsync(ct);
            var groups = await _connections.GetGroupsAsync(ct);
            var tags = await _connections.GetTagsAsync(ct);

            _groups = groups;
            _groupNames = groups.ToDictionary(g => g.Id, g => g.Name);
            _tagNames = tags.ToDictionary(t => t.Id, t => t.Name);
            _tagColors = tags.ToDictionary(t => t.Id, t => t.Color);
            _tagIcons = tags.ToDictionary(t => t.Id, t => TagIconCatalog.Normalize(t.Icon));
            RebuildGroupTargets();

            // 刷新重建行对象，探测结果要沿用，否则按状态筛选时整个列表会瞬间清空。
            var previousProbes = _allItems
                .Where(i => i.Presence is PresenceState.Online or PresenceState.Offline && i.LastProbedAt is not null)
                .ToDictionary(i => i.Id, i => (Online: i.Presence == PresenceState.Online, At: i.LastProbedAt!.Value));

            _profilesById = profiles.ToDictionary(p => p.Id);

            _allItems.Clear();
            foreach (var profile in profiles)
            {
                var created = CreateItem(profile);
                if (previousProbes.TryGetValue(profile.Id, out var probe))
                {
                    created.SetProbeResult(probe.Online, probe.At);
                }
                _allItems.Add(created);
            }
            SyncP2pOnlineFlagsToRows();

            // 标签筛选下拉重建；当前选中项若已被删除则回到「全部标签」。
            var tagOptions = new List<TagFilterOption> { new(null, "全部标签", "") };
            tagOptions.AddRange(tags
                .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(t => new TagFilterOption(t.Id, t.Name, t.Color, TagIconCatalog.Normalize(t.Icon))));
            TagFilterOptions = tagOptions;
            if (TagFilter.Id is { } currentTag && tagOptions.All(o => o.Id != currentTag))
            {
                TagFilter = tagOptions[0];
            }

            // 左树反映全量数据（计数不受筛选影响），只在数据变化时重建；
            // 重建后按 GroupId 恢复分组选中（节点对象已换新）。
            BuildGroupTree(_allItems);

            PresenceProbeEnabled = _settings.PresenceProbeEnabled;
            OnPropertyChanged(nameof(PresenceProbeEnabled));

            ApplyFilter();
            RaiseViewCounts();
            SyncSmartViewSelection();
            ApplyAccelerationRowState();

            // 进入工作台自动探测当前视图（设置开关可关）；工具条「探测」随时手动重跑。
            if (PresenceProbeEnabled)
            {
                _ = ProbePresenceAsync();
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>「移动到分组」子菜单：用户分组按层级展开 + 末尾「未分组」。</summary>
    private void RebuildGroupTargets()
    {
        var options = new List<GroupTargetOption>();
        void Walk(Guid? parentId, int depth)
        {
            foreach (var g in _groups
                         .Where(g => g.ParentId == parentId && !g.IsSystem)
                         .OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                options.Add(new GroupTargetOption(g.Id, g.Name, depth));
                Walk(g.Id, depth + 1);
            }
        }
        Walk(null, 0);
        options.Add(new GroupTargetOption(null, "未分组", 0));
        GroupTargets = options;
    }

    /// <summary>凭据名称由外部注入，避免本页面直接依赖凭据服务。
    /// 缓存最近一次注入的映射：页内 LoadAsync 重建条目时复用，否则编辑/新建后会回落为「未指定」。</summary>
    private IReadOnlyDictionary<Guid, string> _credentialNames = new Dictionary<Guid, string>();

    public void ApplyCredentialNames(IReadOnlyDictionary<Guid, string> credentialNames)
    {
        _credentialNames = credentialNames;
        foreach (var item in _allItems)
        {
            ApplyCredentialName(item);
        }
    }

    private void ApplyCredentialName(ConnectionItemViewModel item)
    {
        item.CredentialName = item.Profile.CredentialId is { } id && _credentialNames.TryGetValue(id, out var name)
            ? name
            : "未指定";
    }

    /// <summary>可供「更改凭据」选择的凭据（按名称排序）。</summary>
    public IReadOnlyList<KeyValuePair<Guid, string>> CredentialChoices
        => [.. _credentialNames.OrderBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// 请求新建凭据。凭据页由 MainViewModel 承载，这里只发请求（空白处右键 / 菜单「新建凭据」）。
    /// </summary>
    public event EventHandler? NewCredentialRequested;

    [RelayCommand]
    private void RequestNewCredential() => NewCredentialRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 更改连接引用的凭据；<paramref name="credentialId"/> 为 null 表示改为「未指定」。
    /// 只改引用，不触碰凭据本身。
    /// </summary>
    public async Task ChangeCredentialAsync(ConnectionItemViewModel? item, Guid? credentialId)
    {
        item ??= SelectedItem;
        if (item is null || item.Profile.CredentialId == credentialId)
        {
            return;
        }

        item.Profile.CredentialId = credentialId;
        item.Profile.UpdatedAt = DateTimeOffset.Now;
        await _connections.UpdateAsync(item.Profile);

        ApplyCredentialName(item);
    }

    /// <summary>返回可作为「SSH 跳转主机」的 SSH 连接列表（排除自身、VMware 与已套跳转主机的二级跳板）。</summary>
    public IReadOnlyList<ConnectionProfile> GetJumpHostCandidates(ConnectionItemViewModel? row)
    {
        var selfId = row?.Id ?? Guid.Empty;
        return _allItems
            .Where(i => i.Profile.Protocol == ProtocolType.Ssh
                        && i.Id != selfId
                        && !i.IsLocalSelfDevice
                        && !i.IsTransientP2pPeer
                        && !i.Profile.Vmware.Enabled
                        && i.Profile.Network.JumpConnectionId is null)
            .Select(i => i.Profile)
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 通过右键菜单快速设置或清除连接的 SSH 跳转主机（支持常规设备、Mac 托管设备及 Windows 托管设备）。
    /// 对尚未填写内网地址的 Windows 托管设备（Host 为 127.0.0.1），会自动提示录入一次内网 IP 以便 SSH 高速隧道直达。
    /// </summary>
    public async Task SetJumpConnectionForRowAsync(ConnectionItemViewModel? row, Guid? jumpConnectionId)
    {
        row ??= SelectedItem;
        if (row is null || row.IsLocalSelfDevice || row.Profile.Vmware.Enabled) return;
        if (row.Profile.Protocol == ProtocolType.Rdp && row.Profile.Rdp.UsesGateway) return;

        var host = (row.Profile.Host ?? string.Empty).Trim();
        var isLoopback = string.IsNullOrEmpty(host)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase);

        if (jumpConnectionId is not null && (row.IsWindowsDirectConnection || row.IsMacDirectConnection) && isLoopback)
        {
            var entered = await _dialogs.PromptTextAsync(
                "设置内网主机地址",
                $"请输入“{row.Name}”在跳转主机内网中的 IP 或主机名（如 10.0.0.10），用于高速隧道连接：",
                string.Empty);
            if (string.IsNullOrWhiteSpace(entered)) return;
            row.Profile.Host = entered.Trim();
        }

        if (row.Profile.Network.JumpConnectionId == jumpConnectionId && !row.IsTransientP2pPeer)
        {
            return;
        }

        row.Profile.Network.JumpConnectionId = jumpConnectionId;
        row.Profile.UpdatedAt = DateTimeOffset.Now;

        if (row.IsTransientP2pPeer)
        {
            await _connections.CreateAsync(row.Profile);
            await RefreshAsync();
            return;
        }

        await _connections.UpdateAsync(row.Profile);
        _profilesById = _allItems.ToDictionary(i => i.Id, i => i.Profile);
        row.ApplyRoute(_profilesById);
        row.NotifyP2pIdentityChanged();
    }

    /// <summary>修改 Windows / Mac 托管设备的内网目标主机地址（用于 SSH 高速隧道）。</summary>
    public async Task EditWindowsDirectHostAsync(ConnectionItemViewModel? row)
    {
        row ??= SelectedItem;
        if (row is null || (!row.IsWindowsDirectConnection && !row.IsMacDirectConnection)) return;

        var current = (row.Profile.Host ?? string.Empty).Trim();
        var initial = current.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || current.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : current;

        var entered = await _dialogs.PromptTextAsync(
            "设置内网主机地址",
            $"请输入“{row.Name}”在局域网或 SSH 跳转内网中的 IP / 主机名（留空将清除）：",
            initial);
        if (entered is null) return;

        row.Profile.Host = string.IsNullOrWhiteSpace(entered) ? "127.0.0.1" : entered.Trim();
        row.Profile.UpdatedAt = DateTimeOffset.Now;

        if (row.IsTransientP2pPeer)
        {
            await _connections.CreateAsync(row.Profile);
            await RefreshAsync();
            return;
        }

        await _connections.UpdateAsync(row.Profile);
        row.ApplyRoute(_profilesById);
        row.NotifyP2pIdentityChanged();
    }

    /// <summary>本次加载的全部连接，用来解析各行使用的跳转主机。</summary>
    private IReadOnlyDictionary<Guid, ConnectionProfile> _profilesById = new Dictionary<Guid, ConnectionProfile>();

    private ConnectionItemViewModel CreateItem(ConnectionProfile profile)
    {
        const int MaxVisibleTags = 2;

        var isManaged = profile.Network.P2pTargetDeviceId is not null
            || (profile.Protocol == ProtocolType.Vnc
                && !profile.Vmware.Enabled
                && profile.Vnc.MacStream is { Enabled: true, IsDeployed: true });
        var item = new ConnectionItemViewModel(profile)
        {
            GroupName = isManaged
                ? "托管设备"
                : profile.GroupId is { } gid && _groupNames.TryGetValue(gid, out var groupName)
                    ? groupName
                    : "未分组",
            GroupPath = isManaged ? "托管设备" : BuildGroupPath(profile.GroupId)
        };
        ApplyCredentialName(item);
        item.ApplyRoute(_profilesById);

        var chips = profile.TagIds
            .Where(_tagNames.ContainsKey)
            .Select(id => new TagChip(
                _tagNames[id],
                _tagColors.GetValueOrDefault(id, "#0F6CBD"),
                _tagIcons.GetValueOrDefault(id, TagIconCatalog.DefaultKey)))
            .ToList();

        item.Tags = chips.Take(MaxVisibleTags).ToList();
        item.OverflowTagCount = Math.Max(0, chips.Count - MaxVisibleTags);

        // 行级实时状态：以 SessionManager 为唯一事实来源（可能为 null 以支持单元测试）。
        ApplyRealtimeState(item);

        return item;
    }

    // ── 搜索与筛选 ────────────────────────────────────────────────

    /// <summary>视图 / 分组 / 时间范围切换后自动刷新在线状态（设置开关控制；加载期间跳过）。</summary>
    private void TriggerPresenceProbeIfEnabled()
    {
        if (PresenceProbeEnabled && !IsLoading)
        {
            _ = ProbePresenceAsync();
        }
    }

    /// <summary>
    /// 除「在线状态」外的全部视图 / 分组 / 协议 / 标签 / 页内文字筛选。
    /// 探测需要覆盖这个集合：状态筛选本身依赖探测结果，不能反过来用它限定探测范围。
    /// </summary>
    private IEnumerable<ConnectionItemViewModel> FilterWithoutPresence()
    {
        // 固定分组「直连设备」单独收纳所有高速直连（WinStream / MacStream / P2P），
        // 不混入「所有设备」「收藏」「最近连接」及自定义分组中，保持主列表清爽。
        IEnumerable<ConnectionItemViewModel> source;
        if (Filter == ConnectionFilter.Direct && SelectedGroupNode is null)
        {
            source = GetDirectDisplayItems();
        }
        else
        {
            source = _allItems.Where(i => !IsDirectFastItem(i));
        }

        source = Filter switch
        {
            ConnectionFilter.Favorites => source.Where(i => i.IsFavorite),
            ConnectionFilter.Recent => source.Where(i => i.LastConnectedAt is not null),
            _ => source
        };

        // 「最近连接」的时间范围筛选。
        if (Filter == ConnectionFilter.Recent && RecentRange != RecentRange.All)
        {
            var cutoff = RecentRange == RecentRange.Today
                ? DateTimeOffset.Now.Date
                : DateTimeOffset.Now.Date.AddDays(-6);
            source = source.Where(i => i.LastConnectedAt >= cutoff);
        }

        // 左树选中分组：只显示该分组子树（含子孙分组）内的连接。「未分组」节点
        // GroupId 为 null，与「GroupIds 为空的连接」用同一个 null 键对上。
        if (SelectedGroupNode is { } groupNode)
        {
            var subtree = new HashSet<Guid?>();
            CollectGroupIds(groupNode, subtree);
            source = source.Where(i => subtree.Contains(EffectiveGroupId(i)));
        }

        // 「最近连接」不应用隐藏的协议 / 标签筛选，搜索框在各视图均生效。
        if (Filter != ConnectionFilter.Recent)
        {
            if (ProtocolFilter != ProtocolFilterOption.All)
            {
                var protocol = ProtocolFilter switch
                {
                    ProtocolFilterOption.Ssh => ProtocolType.Ssh,
                    ProtocolFilterOption.Vnc => ProtocolType.Vnc,
                    _ => ProtocolType.Rdp
                };
                source = source.Where(i => i.Profile.Protocol == protocol);
            }

            if (TagFilter.Id is { } tagId)
            {
                source = source.Where(i => i.Profile.TagIds.Contains(tagId));
            }
        }

        if (!string.IsNullOrWhiteSpace(PageFilterText))
        {
            var q = PageFilterText.Trim();
            source = source.Where(i =>
                i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || i.Host.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || (i.Profile.Notes?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || i.Profile.TagIds.Any(id => _tagNames.TryGetValue(id, out var name)
                    && name.Contains(q, StringComparison.CurrentCultureIgnoreCase)));
        }

        return source;
    }

    private void ApplyFilter()
    {
        var source = FilterWithoutPresence();

        // 在线状态筛选：探测关闭时下拉已隐藏，这里对 All 短路即可。
        // 在线 = 存在活动会话，或最近一次探测可达。
        if (PresenceProbeEnabled && PresenceFilter != PresenceFilterOption.All)
        {
            source = PresenceFilter == PresenceFilterOption.Online
                ? source.Where(i => i.IsConnected || i.IsP2pOnline || i.Presence == PresenceState.Online)
                : source.Where(i => !i.IsConnected && !i.IsP2pOnline && i.Presence == PresenceState.Offline);
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            // 顶部全局搜索结果已按相关度排序，此处保持该顺序。
            var matched = _search.Search(
                source.Select(i => i.Profile), SearchText, _groupNames, _tagNames);

            var order = matched.Select((p, index) => (p.Id, index)).ToDictionary(x => x.Id, x => x.index);
            source = source.Where(i => order.ContainsKey(i.Id)).OrderBy(i => order[i.Id]);
        }
        else
        {
            // 「最近连接」固定按时间倒序；其余视图按用户选择的排序方式（本机直连展示行始终置顶，便于随时一眼确认状态）。
            source = Filter == ConnectionFilter.Recent
                ? source.OrderByDescending(i => i.LastConnectedAt)
                : SortMode switch
                {
                    ConnectionSortMode.LastConnected => source
                        .OrderByDescending(i => i.IsLocalSelfDevice)
                        .ThenByDescending(i => i.LastConnectedAt ?? DateTimeOffset.MinValue),
                    ConnectionSortMode.Protocol => source
                        .OrderByDescending(i => i.IsLocalSelfDevice)
                        .ThenBy(i => i.Profile.Protocol)
                        .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
                    ConnectionSortMode.Status => source
                        .OrderByDescending(i => i.IsLocalSelfDevice)
                        .ThenBy(i => StatusRank(i))
                        .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
                    _ => source
                        .OrderByDescending(i => i.IsLocalSelfDevice)
                        .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                };
        }

        _filtered = source.ToList();

        // 用户改了搜索 / 筛选 / 分组 / 排序 → 回到第 1 页；数据刷新（收藏、编辑、探测）则停留在当前页。
        var signature = string.Join(
            '|',
            Filter, RecentRange, ProtocolFilter, PresenceFilter, SortMode, TagFilter.Id, PageFilterText, SearchText,
            SelectedGroupNode is null ? "-" : SelectedGroupNode.GroupId?.ToString() ?? "ungrouped");
        if (signature != _filterSignature)
        {
            _filterSignature = signature;
            _currentPage = 1;
            OnPropertyChanged(nameof(CurrentPage));
        }

        RebuildPage();
    }

    /// <summary>
    /// 按当前页把 <see cref="_filtered"/> 的一段填进 <see cref="Items"/>，并维护选中项与勾选集合。
    /// 翻页、改每页条数、可视高度变化时只走这里，不重跑筛选。
    /// </summary>
    private void RebuildPage()
    {
        var previousSelection = SelectedItem?.Id;
        var size = EffectivePageSize;
        var pages = TotalPages;
        if (_currentPage > pages)
        {
            _currentPage = pages;
            OnPropertyChanged(nameof(CurrentPage));
        }

        IEnumerable<ConnectionItemViewModel> pageItems = size > 0
            ? _filtered.Skip((_currentPage - 1) * size).Take(size)
            : _filtered;

        Items.Clear();
        foreach (var item in pageItems)
        {
            item.RefreshComputed();
            if (Filter == ConnectionFilter.Recent)
            {
                item.RecentBucket = BucketFor(item.LastConnectedAt);
            }
            Items.Add(item);
        }

        EmptyMessage = EmptyDescription;
        RaiseEmptyState();

        // 选中规则（产品约定）：
        // 1) 本次运行内曾选中 → 保留/恢复；2) 首次进入默认选“最近连接”最新；
        // 3) 选中项被删除或被筛选隐藏 → 选第一条可见；4) 无数据 → 不选（右侧空态）。
        ConnectionItemViewModel? selected = null;
        if (previousSelection is { } prevId)
        {
            selected = Items.FirstOrDefault(i => i.Id == prevId);
            selected ??= Items.FirstOrDefault(); // 被删除 / 被过滤掉 → 第一条可见
        }
        else if (Items.Count > 0 && !_selectionEstablished)
        {
            selected = Items
                .OrderByDescending(i => i.LastConnectedAt ?? DateTimeOffset.MinValue)
                .FirstOrDefault()
                ?? Items[0];
        }
        else if (Items.Count > 0)
        {
            selected = Items[0];
        }

        _selectionEstablished |= selected is not null;
        SelectedItem = selected;

        OnPropertyChanged(nameof(IsEmpty));
        RefreshPager();

        // 筛选变化后，被滤掉的已勾选项同步移出选择集合，避免批量作用到不可见项。
        // 判断依据是「筛选结果」而不是「当前页」：翻页只是换一屏看，其它页上已勾选的项必须保留，翻回来还在。
        var visibleIds = _filtered.Select(i => i.Id).ToHashSet();
        for (var i = SelectedConnections.Count - 1; i >= 0; i--)
        {
            if (!visibleIds.Contains(SelectedConnections[i].Id))
            {
                SelectedConnections[i].IsSelected = false;
                SelectedConnections.RemoveAt(i);
            }
        }

        RefreshSelectionSummary();
    }

    /// <summary>把最近连接时间归入「今天 / 昨天 / 更早」三个桶。</summary>
    private static string BucketFor(DateTimeOffset? when)
    {
        if (when is not { } time)
        {
            return "更早";
        }

        var today = DateTimeOffset.Now.Date;
        var day = time.LocalDateTime.Date;
        if (day == today)
        {
            return "今天";
        }
        return day == today.AddDays(-1) ? "昨天" : "更早";
    }

    // ── 分组树构建 ────────────────────────────────────────────────

    /// <summary>连接的归一化分组键：未归类 / 「未分组」桶统一映射为 null。</summary>
    private static Guid? EffectiveGroupId(ConnectionItemViewModel item)
        => item.Profile.GroupId is { } gid && gid != ConnectionGroup.UngroupedId ? gid : null;

    /// <summary>分组完整路径（如「生产环境 / Windows / 应用服务器」），详情面板展示。</summary>
    private string BuildGroupPath(Guid? groupId)
    {
        if (groupId is not { } id || id == ConnectionGroup.UngroupedId)
        {
            return "未分组";
        }

        var names = new Stack<string>();
        var current = _groups.FirstOrDefault(g => g.Id == id);
        var guard = 0;
        while (current is not null && guard++ < 16)
        {
            names.Push(current.Name);
            current = current.ParentId is { } pid
                ? _groups.FirstOrDefault(g => g.Id == pid)
                : null;
        }

        return names.Count > 0 ? string.Join(" / ", names) : "未分组";
    }

    private static void CollectGroupIds(ConnectionGroupNodeViewModel node, HashSet<Guid?> into)
    {
        into.Add(node.GroupId);
        foreach (var child in node.ChildGroups)
        {
            CollectGroupIds(child, into);
        }
    }

    /// <summary>
    /// 重建左树：从**全量**连接构建（计数不受筛选影响），空分组也保留——
    /// 用户按结构组织分组，树不该随搜索结果伸缩。只在数据变化时调用；
    /// 重建后按 GroupId 恢复左树的分组选中（节点对象已换新）。
    /// </summary>
    private void BuildGroupTree(IReadOnlyList<ConnectionItemViewModel> allItems)
    {
        var collapsed = _settings.CollapsedGroupIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var byGroup = new Dictionary<Guid, List<ConnectionItemViewModel>>();
        var ungroupedItems = new List<ConnectionItemViewModel>();
        // P2P 直连设备归属于固定视图「直连设备」，绝不计入「未分组」或普通分组树（防止未分组空列表却显示计数 1）。
        foreach (var item in allItems.Where(i => !IsDirectFastItem(i)).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (item.Profile.GroupId is { } gid && gid != ConnectionGroup.UngroupedId)
            {
                (byGroup.TryGetValue(gid, out var list) ? list : byGroup[gid] = []).Add(item);
            }
            else
            {
                ungroupedItems.Add(item);
            }
        }

        // 必须在清空树之前记住当前分组：左树的 SelectedItem 是双向绑定，节点一清空，
        // 控件就把「未选中」写回 SelectedGroupNode，事后再读已经是 null（表现为刷新后跳回「所有设备」）。
        // 重建期间同时抑制这个回写触发的视图切换。
        var previous = SelectedGroupNode;
        var wasSyncing = _syncingSmartView;
        _syncingSmartView = true;

        GroupNodes.Clear();

        ConnectionGroupNodeViewModel? Build(ConnectionGroup group, int depth)
        {
            var node = new ConnectionGroupNodeViewModel
            {
                GroupId = group.Id,
                Name = group.Name,
                IconResourceKey = group.IsBuiltIn
                    ? GroupIconCatalog.MyDevicesKey
                    : GroupIconCatalog.NormalizeCustom(group.Icon),
                IsBuiltIn = group.IsBuiltIn,
                Depth = depth,
                IsDefault = group.IsDefault,
                IsProtected = group.IsProtected,
                IsExpanded = !collapsed.Contains(group.Id.ToString())
            };

            foreach (var child in _groups
                         .Where(g => g.ParentId == group.Id && !g.IsSystem)
                         .OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var childNode = Build(child, depth + 1);
                if (childNode is not null)
                {
                    node.ChildGroups.Add(childNode);
                }
            }

            if (byGroup.TryGetValue(group.Id, out var conns))
            {
                foreach (var c in conns)
                {
                    node.Connections.Add(c);
                }
            }

            node.TotalCount = node.Connections.Count + node.ChildGroups.Sum(c => c.TotalCount);

            return node;
        }

        foreach (var root in _groups
                     .Where(g => g.ParentId is null && !g.IsSystem)
                     .OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var node = Build(root, 0);
            if (node is not null)
            {
                GroupNodes.Add(node);
            }
        }

        // 「未分组」：仅当有未归类连接时追加到末尾。
        if (ungroupedItems.Count > 0)
        {
            var node = new ConnectionGroupNodeViewModel
            {
                GroupId = null,
                Name = "未分组",
                IconResourceKey = GroupIconCatalog.UngroupedKey,
                Depth = 0,
                IsUngrouped = true,
                IsExpanded = !collapsed.Contains("ungrouped"),
                TotalCount = ungroupedItems.Count
            };
            foreach (var c in ungroupedItems)
            {
                node.Connections.Add(c);
            }
            GroupNodes.Add(node);
        }

        WireExpandPersistence(GroupNodes);
        FlattenTree();

        // 重建后按 GroupId 恢复分组选中（旧节点对象已失效）。
        if (previous is not null)
        {
            ConnectionGroupNodeViewModel? Find(IEnumerable<ConnectionGroupNodeViewModel> nodes)
            {
                foreach (var n in nodes)
                {
                    if (Nullable.Equals(n.GroupId, previous.GroupId))
                    {
                        return n;
                    }

                    var hit = Find(n.ChildGroups);
                    if (hit is not null)
                    {
                        return hit;
                    }
                }

                return null;
            }

            var restored = Find(GroupNodes);
            SelectedGroupNode = restored; // 分组被删 → 回落 null，下面切回全部视图
            _syncingSmartView = wasSyncing;
            if (restored is null)
            {
                SelectedSmartView = SmartViews[0];
            }

            OnPropertyChanged(nameof(HasGroupFilter));
            OnPropertyChanged(nameof(ViewTitle));
            return;
        }

        _syncingSmartView = wasSyncing;
    }

    /// <summary>把分组树按展开状态摊平成左树节点序列；折叠的分组不展开子级。</summary>
    private void FlattenTree()
    {
        FlatTreeNodes.Clear();

        void Emit(ConnectionGroupNodeViewModel node)
        {
            FlatTreeNodes.Add(node);
            if (!node.IsExpanded)
            {
                return;
            }
            foreach (var child in node.ChildGroups)
            {
                Emit(child);
            }
        }

        foreach (var root in GroupNodes)
        {
            Emit(root);
        }
    }

    private void WireExpandPersistence(IEnumerable<ConnectionGroupNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            node.PropertyChanged -= OnNodeExpandedChanged;
            node.PropertyChanged += OnNodeExpandedChanged;
            WireExpandPersistence(node.ChildGroups);
        }
    }

    private void OnNodeExpandedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionGroupNodeViewModel.IsExpanded)
            || sender is not ConnectionGroupNodeViewModel node)
        {
            return;
        }

        // 展开 / 折叠即时反映到左树摊平序列。
        FlattenTree();

        var key = node.IsUngrouped ? "ungrouped" : node.GroupId?.ToString();
        if (key is null)
        {
            return;
        }

        var set = _settings.CollapsedGroupIds;
        if (node.IsExpanded)
        {
            set.RemoveAll(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));
        }
        else if (!set.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            set.Add(key);
        }

        _ = PersistSettingsAsync();
    }

    /// <summary>用户调整过的列表列宽（见 <see cref="AppSettings.ConnectionColumnWidths"/>）。</summary>
    public IReadOnlyDictionary<string, double> ConnectionColumnWidths
        => _settings?.ConnectionColumnWidths ?? new Dictionary<string, double>();

    /// <summary>保存列表列宽。由页面在拖动结束时调用。</summary>
    public void SaveConnectionColumnWidths(IReadOnlyDictionary<string, double> widths)
    {
        if (_settings is null)
        {
            return;
        }

        _settings.ConnectionColumnWidths = new Dictionary<string, double>(widths);
        _ = PersistSettingsAsync();
    }

    private async Task PersistSettingsAsync()
    {
        try
        {
            await _settingsStore.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存分组展开状态失败");
        }
    }

    // ── 命令 ──────────────────────────────────────────────────────

    /// <summary>发起连接。这是列表页最高频的操作，由双击或 Enter 触发。
    /// 真正的开会话由 MainViewModel 的统一漏斗处理（去重 / 聚焦 / 失败提示）。</summary>
    [RelayCommand]
    public async Task ConnectAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        if (item.IsLocalSelfDevice)
        {
            RequestOpenDirectDiagnostics();
            return;
        }

        if (item.IsTransientP2pPeer && !item.HasP2pCapabilities)
        {
            await _dialogs.ShowMessageAsync(
                "对端尚未开放服务",
                $"设备“{item.Name}”已上线，但尚未勾选可被控服务。请在对方「设置 → P2P 直连」中勾选高速画面、RDP、SSH 或 VNC 后重试。",
                DialogKind.Warning);
            return;
        }

        // Windows 点对点直连设备与标准 RDP 彻底解耦：双击直接进入高速画面（WinStream），绝不回落弹 127.0.0.1 RDP 账密框。
        if (item.IsWindowsDirectConnection)
        {
            if (!item.IsP2pOnline && !item.HasActiveSession)
            {
                // 已配置 SSH 跳转主机与内网地址时，0ms 跳过 P2P 离线提示，直接走 SSH 高速隧道。
                if (item.HasWinStreamJumpFallback)
                {
                    OpenWinStreamTunnelRequested?.Invoke(this, item.Profile);
                    return;
                }
                await _dialogs.ShowMessageAsync(
                    "设备当前离线",
                    $"托管设备“{item.Name}”当前未在线，请确认对端 RemoteFlow 已启动并开启被控模式后重试。\n\n提示：若内网部署了 SSH 跳板机，可右键本设备设置「SSH 跳转主机」，即使跨网 P2P 受限也能经单跳板机高速直达。",
                    DialogKind.Warning);
                return;
            }
            OpenWinStreamRequested?.Invoke(this, item.Profile);
            return;
        }

        // 混合 Mac 托管设备：若已知对端 P2P 当前离线（如未重新下发令牌或跨网暂未上报），0ms 跳过 10 秒 P2P 握手等待，
        // 直接走局域网 / SSH 跳转高速隧道（P2P 在线时仍优先 P2P 并在失败时自动回落）。
        if (item.CanConnectMacStreamTunnel && !item.IsP2pOnline && !item.HasActiveSession)
        {
            OpenMacStreamTunnelRequested?.Invoke(this, item.Profile);
            return;
        }

        OpenConnectionRequested?.Invoke(this, item.Profile);
    }

    /// <summary>详情「打开会话 ▾ → 新建会话」：跳过去重聚焦，强制为该设备再开一个会话。</summary>
    public event EventHandler<ConnectionProfile>? NewSessionRequested;

    /// <summary>右键「直接连接」：本次不经跳转主机，直接连目标。</summary>
    public event EventHandler<ConnectionProfile>? DirectConnectRequested;

    /// <summary>请求打开该主机的 PowerShell 远程会话。</summary>
    public event EventHandler<ConnectionProfile>? OpenPowerShellRequested;

    /// <summary>该行是否提供「PowerShell 会话」入口（Windows 版上的 RDP 主机）。</summary>
    public bool CanOpenPowerShell(ConnectionItemViewModel? item)
        => item is not null && !item.IsWindowsDirectConnection && _sessions?.SupportsSessionKind(item.Profile, SessionKind.PowerShell) == true;

    [RelayCommand]
    private void OpenPowerShell(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is not null && CanOpenPowerShell(item))
        {
            OpenPowerShellRequested?.Invoke(this, item.Profile);
        }
    }

    /// <summary>设置了跳转主机的连接，本次改为直接连接；不改连接设置。</summary>
    [RelayCommand]
    private void ConnectDirect(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is { CanConnectDirect: true })
        {
            DirectConnectRequested?.Invoke(this, item.Profile);
        }
    }

    [RelayCommand]
    private Task NewSessionAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return Task.CompletedTask;
        }

        NewSessionRequested?.Invoke(this, item.Profile);
        return Task.CompletedTask;
    }

    /// <summary>详情「打开会话 ▾ → 重新连接」：断开该设备的全部活动会话后重新发起连接。</summary>
    [RelayCommand]
    private async Task ReconnectItemAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        await DisconnectItemAsync(item);
        await ConnectAsync(item);
    }

    /// <summary>右键「断开连接」：关闭该连接 Profile 的全部活动会话（含连接中 / 失败尚未移除的）。
    /// 会话逐个移除后自然经 <see cref="SessionManager.SessionsChanged"/> 驱动行状态与详情熄灭。</summary>
    [RelayCommand]
    private async Task DisconnectItemAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || _sessions is null)
        {
            return;
        }

        var p2pId = item.Profile.Network.P2pTargetDeviceId;
        var sessionIds = _sessions.ActiveSessions
            .Where(s => s.Profile.Id == item.Id
                        || (p2pId is { } tid && s.Profile.Network.P2pTargetDeviceId == tid))
            .Select(s => s.SessionId)
            .ToList();

        foreach (var sessionId in sessionIds)
        {
            await _sessions.CloseSessionAsync(sessionId);
        }
    }

    /// <summary>详情「查看全部历史」：放开时间范围后跳到「最近连接」活动页，
    /// 让当前连接保持选中并展示它的全部历史。复用既有页面，不新增导航入口。</summary>
    [RelayCommand]
    private void ViewAllHistory()
    {
        RecentRange = RecentRange.All;
        NavigationRequested?.Invoke(this, NavigationPage.Recent);
    }

    [RelayCommand]
    private Task CreateAsync() => CreateConnectionAsync();

    /// <summary>
    /// 打开「新建连接」对话框并落库。<paramref name="preselectedProtocol"/> 供托盘
    /// 「新建连接 → 协议」入口预选协议；<paramref name="defaultGroupId"/> 供分组菜单
    /// 指定新连接的目标分组；两者未提供时沿用默认 RDP 与默认分组。保存后刷新列表并选中新连接，
    /// 勾选「保存并连接」则继续走统一开会话漏斗。
    /// </summary>
    public async Task CreateConnectionAsync(
        ProtocolType? preselectedProtocol = null,
        Guid? defaultGroupId = null,
        ConnectionEditorSeed? seed = null)
    {
        var result = await OpenConnectionEditorAsync(
            null,
            preselectedProtocol,
            defaultGroupId,
            seed);
        if (result is null)
        {
            return;
        }

        await _connections.CreateAsync(result.Profile);
        await LoadAsync();

        SelectedItem = FindAndShow(result.Profile.Id);

        if (result.ConnectImmediately)
        {
            await ConnectSavedAsync(result.Profile.Id, result.Profile);
        }
    }

    /// <summary>
    /// 「保存并连接」：保存后发起连接。
    /// <para>
    /// 不能依赖 <see cref="SelectedItem"/>：当前处于「最近连接」「收藏」等筛选视图时，新保存的连接
    /// 不在当前列表里，选中项为空，原先「选中项为空就不连」会让保存并连接静默什么都不做。
    /// 优先用列表里的那份（与行共享同一个 Profile），没有就直接用保存结果。
    /// </para>
    /// </summary>
    private async Task ConnectSavedAsync(Guid profileId, ConnectionProfile saved)
    {
        var profile = _allItems.FirstOrDefault(i => i.Id == profileId)?.Profile ?? saved;

        // 该主机已有会话时，它还在用旧配置（旧凭据 / 地址）；直接聚焦等于「保存并连接」没生效。
        // 征得同意后关闭旧会话，再按新配置新建。
        var staleSessionIds = _sessions?.ActiveSessions
            .Where(s => s.Profile.Id == profileId)
            .Select(s => s.SessionId)
            .ToList() ?? [];
        if (staleSessionIds.Count > 0)
        {
            var reconnect = await _dialogs.ConfirmAsync(
                "重新连接",
                $"“{profile.Name}”已有打开的会话，仍在使用修改前的配置。\n\n关闭现有会话并按新配置重新连接吗？未保存的远程工作将丢失。",
                "重新连接");
            if (!reconnect)
            {
                return;
            }

            foreach (var sessionId in staleSessionIds)
            {
                await _sessions!.CloseSessionAsync(sessionId);
            }
        }

        OpenConnectionRequested?.Invoke(this, profile);
    }

    private Task<ConnectionEditorResult?> OpenConnectionEditorAsync(
        ConnectionProfile? existing,
        ProtocolType? preselectedProtocol,
        Guid? defaultGroupId,
        ConnectionEditorSeed? seed = null)
    {
        // 带预填（凭据 / 名称）的新建：平台支持就走预填通道，否则退回只预选协议。
        if (seed is not null && _dialogs is IConnectionSeedDialogService seedDialogs)
        {
            return seedDialogs.EditConnectionAsync(
                existing,
                seed with { Protocol = seed.Protocol ?? preselectedProtocol, GroupId = seed.GroupId ?? defaultGroupId });
        }

        if (defaultGroupId is { } groupId
            && _dialogs is IConnectionEditorDialogService groupedDialogs)
        {
            return groupedDialogs.EditConnectionAsync(
                existing,
                preselectedProtocol,
                groupId);
        }

        return _dialogs.EditConnectionAsync(existing, seed?.Protocol ?? preselectedProtocol);
    }

    [RelayCommand]
    private async Task EditAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || item.IsLocalSelfDevice)
        {
            return;
        }

        var previousName = item.Profile.Name;
        var result = await _dialogs.EditConnectionAsync(item.Profile);
        if (result is null)
        {
            return;
        }

        await _connections.UpdateAsync(result.Profile);
        if (_acceleration is not null)
        {
            await _acceleration.SyncNodeForEditedProfileAsync(result.Profile, previousName);
        }
        await LoadAsync();

        SelectedItem = FindAndShow(result.Profile.Id);

        if (result.ConnectImmediately)
        {
            await ConnectSavedAsync(result.Profile.Id, result.Profile);
        }
    }

    [RelayCommand]
    private async Task DuplicateAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || item.IsLocalSelfDevice)
        {
            return;
        }

        // 复制 = 深拷贝配置（Clone 已深拷贝 Rdp/Ssh/Vnc 选项与 TagIds）、
        // 生成不冲突名称「原名称 (N)」后落库，并立即对副本打开编辑对话框。
        var copy = item.Profile.Clone(await NextDuplicateNameAsync(item.Name));
        await _connections.CreateAsync(copy);
        await LoadAsync();

        // 从全量 _allItems 定位新副本，不要只在过滤后的 Items 里找：即使当前搜索 /
        // 页内筛选与副本名称不匹配，也能保证后续能选中它。随后清掉会把副本滤掉的
        // 搜索与筛选（SelectById 会置 Filter=All、清 SearchText/PageFilterText/
        // ProtocolFilter 并展开分组选中可见），确保打开编辑不静默失败。
        var copyItem = _allItems.FirstOrDefault(i => i.Id == copy.Id);
        if (copyItem is null)
        {
            return;
        }

        SelectById(copyItem.Id);
        await EditAsync(copyItem);
    }

    /// <summary>为副本生成不冲突名称：<c>原名称 (2)</c>、<c>原名称 (3)</c>…，跳过库里已存在的同名。</summary>
    private async Task<string> NextDuplicateNameAsync(string sourceName)
    {
        var existing = await _connections.GetAllAsync();
        var taken = existing.Select(p => p.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);

        for (var i = 2; ; i++)
        {
            var candidate = $"{sourceName} ({i})";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>打开统一「测试连接」对话框：对目标 host:port 自动执行 DNS → Ping → TCP 诊断，
    /// 不打开会话；命令入口同时被右键菜单与首页快捷操作复用。</summary>
    [RelayCommand]
    private async Task TestConnectionAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        if (!item.Profile.IsDirectlyReachable)
        {
            await _dialogs.ShowMessageAsync(
                "测试连接",
                "此连接经由跳转主机或 RD 网关，从本机直接做 DNS、Ping 和 TCP 诊断不能反映能否连接。\n\n"
                + "如需排查，请先测试作为跳转主机的 SSH 连接，或确认网关服务器可访问。");
            return;
        }

        await _dialogs.ShowConnectionTestAsync(item.Profile);
    }

    /// <summary>
    /// 打开文件传输 Tab：不建立终端 / RDP 会话，直接对该主机传文件（SSH 走 SFTP，RDP 走 SMB 或 SFTP）。
    /// VNC 没有文件传输通道，入口不可用；没有窗口宿主的平台（macOS 本版）同样不可用。
    /// 命令入口同时被右键菜单、详情面板与首页快捷操作复用。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenFileTransfer))]
    private void OpenFileTransfer(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || !item.SupportsFileTransfer)
        {
            return;
        }

        _fileTransferLauncher?.Open(item.Profile);
    }

    private bool CanOpenFileTransfer(ConnectionItemViewModel? item)
        => _fileTransferLauncher is not null && (item ?? SelectedItem)?.SupportsFileTransfer != false;

    [RelayCommand]
    private async Task DeleteAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || item.IsLocalSelfDevice)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "删除连接",
            $"确定要删除连接“{item.Name}”吗？该操作无法撤销。\n\n此操作不会删除它引用的凭据。",
            "删除",
            isDanger: true);

        if (!confirmed)
        {
            return;
        }

        await _connections.DeleteAsync(item.Id);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || !item.CanFavorite)
        {
            return;
        }

        item.IsFavorite = !item.IsFavorite;
        item.Profile.Favorite = item.IsFavorite;

        await _connections.SetFavoriteAsync(item.Id, item.IsFavorite);

        // 收藏视图下取消收藏应立即从列表移除。
        if (Filter == ConnectionFilter.Favorites && !item.IsFavorite)
        {
            ApplyFilter();
        }
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync();
        await RefreshAccelerationOnUserRefreshAsync();
        _transientP2pCache.Clear();
        await RefreshOnlineP2pPeersAsync();
    }

    // ── 在线探测（连接工作台）────────────────────────────────────

    /// <summary>
    /// 探测当前列表（受筛选影响）内全部连接的可达性：TCP 单步、并发 8、超时约 1.5s。
    /// 重复调用会取消上一批再重跑；批量被取消时各连接保留原状态。
    /// </summary>
    [RelayCommand]
    private async Task ProbePresenceAsync()
    {
        if (_probe is null || !PresenceProbeEnabled)
        {
            return;
        }

        // 状态筛选生效时，_filtered 只含已有结果匹配的行（甚至为空）；
        // 探测必须覆盖「除状态外」的全部筛选结果，否则刷新后永远无法恢复。
        var snapshot = PresenceFilter == PresenceFilterOption.All
            ? _filtered.ToList()
            : FilterWithoutPresence().ToList();
        // 经跳转主机的连接探测跳转主机；经 RD 网关或跳转主机不可用的没有可探测的地址，保持“未知”。
        snapshot.RemoveAll(item => item.ProbeTarget is null);
        if (snapshot.Count == 0)
        {
            return;
        }

        _probeCts?.Cancel();
        _probeCts?.Dispose();
        var cts = _probeCts = new CancellationTokenSource();
        var ct = cts.Token;

        foreach (var item in snapshot)
        {
            item.MarkProbing();
        }

        // WPF 会直接观察每个行 VM；AppKit 表格则通过本聚合通知触发状态列重画。
        // 在首个结果返回前先通知一次，确保用户能立即看到「探测中」，而不是沿用上批结果。
        RefreshPresenceCounts();

        var gate = new SemaphoreSlim(8);
        var tasks = snapshot.Select(async item =>
        {
            var acquired = false;
            try
            {
                await gate.WaitAsync(ct);
                acquired = true;

                var (probeHost, probePort) = item.ProbeTarget!.Value;
                var state = await _probe.ProbeAsync(probeHost, probePort, PresenceProbeService.DefaultTimeout, ct);

                // 结果 marshal 回 UI 线程；批次已取消时丢弃，保留原状态。
                _ui.Post(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    item.SetProbeResult(state == PresenceState.Online);
                    ScheduleCountRefresh();
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 整批被取消（换筛选 / 重跑）：保留原状态，交给新一批处理。
            }
            catch (Exception ex)
            {
                // 走到这里的都不是「整批取消」——含硬超时与各类网络异常。
                // 必须把状态从「探测中」落定成离线，否则这一行会永远卡在探测中。
                if (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "在线探测失败：{Host}:{Port}", item.Host, item.Profile.Port);
                }

                _ui.Post(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    item.SetProbeResult(false);
                    ScheduleCountRefresh();
                });
            }
            finally
            {
                if (acquired)
                {
                    gate.Release();
                }
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // 单项异常已在内部消化，聚合不会抛；这里兜底不打断调用方。
        }

        // 收尾兜底：这一批跑完后，凡是还停在「探测中」的一律落定为离线。
        // 上面每条路径都应该自己落定状态了，这里只是保证「探测中」不会成为终态。
        if (!ct.IsCancellationRequested)
        {
            _ui.Post(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var stuck = snapshot.Where(i => i.Presence == PresenceState.Probing).ToList();
                if (stuck.Count == 0)
                {
                    return;
                }

                foreach (var item in stuck)
                {
                    item.SetProbeResult(false);
                }

                _logger.LogWarning("在线探测收尾：{Count} 项未返回结果，已落定为离线", stuck.Count);
                RefreshPresenceCounts();
            });
        }

        // 状态筛选依赖探测结果：整批完成后按新结果重新筛一遍（只在筛选生效时，避免无谓重建）。
        if (!ct.IsCancellationRequested && PresenceFilter != PresenceFilterOption.All)
        {
            _ui.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    ApplyFilterWhenIdle(ct);
                }
            });
        }
    }

    /// <summary>有菜单开着时稍后再筛：重建行会让菜单跳走。</summary>
    private async void ApplyFilterWhenIdle(CancellationToken ct)
    {
        while (UiHold.IsActive && !ct.IsCancellationRequested)
        {
            await Task.Delay(300);
        }

        if (!ct.IsCancellationRequested)
        {
            ApplyFilter();
        }
    }

    private bool _countRefreshPending;

    /// <summary>
    /// 批量探测时合并计数刷新：每次刷新都要遍历全部设备，逐个结果刷新的开销与设备数的平方相关。
    /// 刷新排到界面队列末尾，期间到达的结果并入同一次。只在界面线程调用。
    /// </summary>
    private void ScheduleCountRefresh()
    {
        if (_countRefreshPending)
        {
            return;
        }

        _countRefreshPending = true;
        _ui.Post(() =>
        {
            _countRefreshPending = false;
            RefreshPresenceCounts();
        });
    }

    /// <summary>探测完成 / 会话状态变化后同步状态栏与树计数。</summary>
    private void RefreshPresenceCounts()
    {
        OnPropertyChanged(nameof(OnlineCount));
        OnPropertyChanged(nameof(OfflineCount));
        OnPropertyChanged(nameof(TotalConnectionsDisplay));
        OnPropertyChanged(nameof(WorkbenchSubtitle));
        OnPropertyChanged(nameof(TotalSummaryText));
        OnPropertyChanged(nameof(OnlineSummaryText));
    }

    /// <summary>回到“所有设备”的完整列表：清掉分组、搜索与各项筛选。</summary>
    public void ShowAll()
    {
        SearchText = string.Empty;
        PageFilterText = string.Empty;
        ClearFilters();
        if (SelectedGroupNode is not null)
        {
            SelectedGroupNode = null;
        }

        Filter = ConnectionFilter.All;
        SyncSmartViewSelection();
        ApplyFilter();
    }

    /// <summary>只看在线（含已有会话）的设备；在线检测未开启时只回到完整列表。</summary>
    public void ShowOnline()
    {
        ShowAll();
        if (PresenceProbeEnabled)
        {
            PresenceFilter = PresenceFilterOption.Online;
        }
    }

    /// <summary>选中左树里的某个分组并展开到它。</summary>
    public void ShowGroup(ConnectionGroup group)
    {
        ShowAll();

        bool Find(ConnectionGroupNodeViewModel node)
        {
            if (group.Id == ConnectionGroup.UngroupedId ? node.IsUngrouped : node.GroupId == group.Id)
            {
                SelectedGroupNode = node;
                return true;
            }

            foreach (var child in node.ChildGroups.ToList())
            {
                if (Find(child))
                {
                    node.IsExpanded = true;
                    return true;
                }
            }

            return false;
        }

        foreach (var root in GroupNodes.ToList())
        {
            if (Find(root))
            {
                break;
            }
        }
    }

    /// <summary>标题旁的两个可点统计。</summary>
    public string TotalSummaryText => $"{TotalConnectionCount} 台设备";

    public string OnlineSummaryText => $"{OnlineCount} 台在线";

    /// <summary>状态栏 / 树徽章的全量计数。</summary>
    public int OnlineCount => _allItems.Count(i => i.IsConnected || i.Presence == PresenceState.Online);

    /// <summary>探测为离线、且没有会话的设备数（尚未探测完的不计入）。</summary>
    public int OfflineCount => _allItems.Count(i => !i.IsConnected && i.Presence == PresenceState.Offline);

    public int TotalConnectionCount => _allItems.Count;

    /// <summary>底部状态栏：探测开启时表达覆盖面（在线 X / N），关闭时只报总量。</summary>
    public string TotalConnectionsDisplay => PresenceProbeEnabled
        ? $"在线 {OnlineCount} / {TotalConnectionCount}"
        : $"共 {TotalConnectionCount} 个连接";

    /// <summary>上下文条的副标题（概念稿 v0.2：标题右侧的全量统计）。</summary>
    public string WorkbenchSubtitle => PresenceProbeEnabled
        ? $"{TotalConnectionCount} 台设备 · {OnlineCount} 台在线"
        : $"{TotalConnectionCount} 台设备";

    /// <summary>关闭探测时清空全部探测态（列回到「—」，状态筛选同步隐藏）。</summary>
    private void ClearAllProbes()
    {
        _probeCts?.Cancel();
        foreach (var item in _allItems)
        {
            item.ClearProbe();
        }
        if (PresenceFilter != PresenceFilterOption.All)
        {
            PresenceFilter = PresenceFilterOption.All;
        }
        RefreshPresenceCounts();
    }

    // ── 多选模式与批量操作 ───────────────────────────────────────

    [RelayCommand]
    private void ExitMultiSelect() => IsMultiSelect = false;

    /// <summary>勾选 / 取消勾选单台（多选模式下行单击或点 CheckBox）。</summary>
    public void ToggleSelect(ConnectionItemViewModel? item)
    {
        if (item is null || item.IsLocalSelfDevice)
        {
            return;
        }

        if (SelectedConnections.Contains(item))
        {
            SelectedConnections.Remove(item);
            item.IsSelected = false;
        }
        else
        {
            SelectedConnections.Add(item);
            item.IsSelected = true;
        }

        RefreshSelectionSummary();
    }

    /// <summary>勾选当前列表（筛选结果）的全部，含其它页。</summary>
    [RelayCommand]
    private void SelectAllVisible()
    {
        foreach (var item in _filtered)
        {
            if (item.IsLocalSelfDevice) continue;
            if (!SelectedConnections.Contains(item))
            {
                SelectedConnections.Add(item);
                item.IsSelected = true;
            }
        }

        RefreshSelectionSummary();
    }

    /// <summary>清除全部勾选。</summary>
    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in SelectedConnections.ToList())
        {
            item.IsSelected = false;
        }

        SelectedConnections.Clear();
        RefreshSelectionSummary();
    }

    // ── Ctrl / Shift 多选（资源管理器习惯）─────────────────────────

    /// <summary>Shift 连选的起点：最近一次普通单击或 Ctrl 单击的行。</summary>
    private ConnectionItemViewModel? _selectionAnchor;

    /// <summary>普通单击（无修饰键）：只记下连选起点，不改变勾选集合。</summary>
    public void NoteSelectionAnchor(ConnectionItemViewModel? item) => _selectionAnchor = item;

    /// <summary>
    /// 带修饰键的行选择：Ctrl = 切换该行勾选；Shift = 从起点连选到该行（替换现有勾选）；
    /// Ctrl+Shift = 连选并追加到现有勾选。连选范围按筛选结果的顺序，可跨页。
    /// </summary>
    public void SelectWithModifiers(ConnectionItemViewModel? item, bool ctrl, bool shift)
    {
        if (item is null)
        {
            return;
        }

        if (shift)
        {
            SelectRange(item, additive: ctrl);
        }
        else if (ctrl)
        {
            ToggleSelect(item);
            _selectionAnchor = item;
        }
        else
        {
            _selectionAnchor = item;
        }

        SelectedItem = item;
    }

    /// <summary>从起点到目标行（含两端）连选。起点缺失时以当前选中行、再不行以目标行本身为起点。</summary>
    public void SelectRange(ConnectionItemViewModel target, bool additive)
    {
        var anchor = _selectionAnchor ?? SelectedItem ?? target;
        var from = _filtered.IndexOf(anchor);
        var to = _filtered.IndexOf(target);
        if (to < 0)
        {
            return;
        }

        if (from < 0)
        {
            from = to;
        }

        _selectionAnchor ??= anchor;

        if (!additive)
        {
            foreach (var existing in SelectedConnections.ToList())
            {
                existing.IsSelected = false;
            }

            SelectedConnections.Clear();
        }

        for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
        {
            var item = _filtered[index];
            if (item.IsLocalSelfDevice) continue;
            if (!SelectedConnections.Contains(item))
            {
                SelectedConnections.Add(item);
                item.IsSelected = true;
            }
        }

        RefreshSelectionSummary();
    }

    // ── 分组头三态全选 ────────────────────────────────────────────

    /// <summary>
    /// 点击组头 CheckBox：未全选 → 选中该组全部（含子分组）连接；已全选 → 全部取消。
    /// 范围 = 该分组子树中「当前筛选结果」的连接（折叠不影响，筛选外的不含）。
    /// </summary>
    public void ToggleGroupSelection(ConnectionGroupNodeViewModel? node)
    {
        if (node is null)
        {
            return;
        }

        var items = new List<ConnectionItemViewModel>();
        CollectGroupConnections(node, items);
        if (items.Count == 0)
        {
            return;
        }

        var fullySelected = items.All(SelectedConnections.Contains);
        foreach (var item in items)
        {
            if (fullySelected)
            {
                SelectedConnections.Remove(item);
                item.IsSelected = false;
            }
            else if (!SelectedConnections.Contains(item))
            {
                SelectedConnections.Add(item);
                item.IsSelected = true;
            }
        }

        RefreshSelectionSummary();
    }

    /// <summary>递归收集该分组子树（含所有子分组）里的连接行。</summary>
    private static void CollectGroupConnections(
        ConnectionGroupNodeViewModel node, List<ConnectionItemViewModel> result)
    {
        foreach (var child in node.ChildGroups)
        {
            CollectGroupConnections(child, result);
        }

        result.AddRange(node.Connections);
    }

    /// <summary>根据当前勾选集合刷新每个组头的三态（含嵌套子分组）。</summary>
    public void RefreshGroupSelectionStates()
    {
        foreach (var root in GroupNodes)
        {
            UpdateGroupSelectionStateRecursive(root);
        }
    }

    private void UpdateGroupSelectionStateRecursive(ConnectionGroupNodeViewModel node)
    {
        var items = new List<ConnectionItemViewModel>();
        CollectGroupConnections(node, items);

        node.SelectionState = items.Count == 0
            ? false
            : items.All(SelectedConnections.Contains) ? true
            : items.Any(SelectedConnections.Contains) ? null
            : false;

        foreach (var child in node.ChildGroups)
        {
            UpdateGroupSelectionStateRecursive(child);
        }
    }

    /// <summary>
    /// 请求批量打开会话。由主视图模型逐个处理（每个会话要被选中、真正开始连接后再开下一个）。
    /// </summary>
    public event EventHandler<IReadOnlyList<ConnectionProfile>>? OpenConnectionsRequested;

    /// <summary>
    /// 批量连接：走统一漏斗；已开设备由漏斗自动聚焦，不重复建。
    /// <para>
    /// 不能在这里循环连发「打开会话」：RDP / SSH 的画面控件要可见（被选中）才会开始连接，
    /// 连发时每个新 Tab 只被选中一瞬间就被下一个顶掉，只有一两个来得及开始，
    /// 其余停在「准备中」，要逐个点开才连。所以交给主视图模型按顺序处理。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void ConnectSelected()
    {
        var profiles = SelectedConnections.Select(i => i.Profile).ToList();
        if (profiles.Count == 0)
        {
            return;
        }

        if (OpenConnectionsRequested is not null)
        {
            OpenConnectionsRequested.Invoke(this, profiles);
            return;
        }

        foreach (var profile in profiles)
        {
            OpenConnectionRequested?.Invoke(this, profile);
        }
    }

    /// <summary>批量切换收藏：若存在未收藏项则全部收藏，否则全部取消收藏。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteSelectedAsync()
    {
        var selected = SelectedConnections.ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var wantFavorite = selected.Any(i => !i.IsFavorite);
        foreach (var item in selected)
        {
            item.IsFavorite = wantFavorite;
            item.Profile.Favorite = wantFavorite;
            await _connections.SetFavoriteAsync(item.Id, wantFavorite);
        }

        // 收藏视图下取消收藏应立即从可见列表消失。
        if (Filter == ConnectionFilter.Favorites)
        {
            ApplyFilter();
        }

        RaiseViewCounts();
        RefreshSelectionSummary();
    }

    /// <summary>把所选连接移动到目标分组（菜单项统一入口）。</summary>
    public async Task MoveSelectedToGroupAsync(Guid? targetGroupId)
    {
        var selected = SelectedConnections.ToList();
        foreach (var item in selected)
        {
            try
            {
                await _groupService.MoveConnectionAsync(item.Id, targetGroupId);
            }
            catch (InvalidOperationException ex)
            {
                await _dialogs.ShowMessageAsync("无法移动连接", ex.Message, DialogKind.Warning);
                return;
            }
        }

        await LoadAsync();
    }

    /// <summary>批量加标签到所选（已存在则跳过）。</summary>
    [RelayCommand]
    private async Task AddTagToSelectedAsync(Tag? tag)
    {
        if (tag is null)
        {
            return;
        }

        foreach (var item in SelectedConnections.ToList())
        {
            if (!item.Profile.TagIds.Contains(tag.Id))
            {
                item.Profile.TagIds.Add(tag.Id);
                await _connections.UpdateAsync(item.Profile);
            }
        }

        await LoadAsync();
    }

    /// <summary>批量从所选移除标签。</summary>
    [RelayCommand]
    private async Task RemoveTagFromSelectedAsync(Tag? tag)
    {
        if (tag is null)
        {
            return;
        }

        foreach (var item in SelectedConnections.ToList())
        {
            if (item.Profile.TagIds.Remove(tag.Id))
            {
                await _connections.UpdateAsync(item.Profile);
            }
        }

        await LoadAsync();
    }

    /// <summary>批量删除（强确认）。</summary>
    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedConnections.ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var names = string.Join("、", selected.Select(i => i.Name));
        var confirmed = await _dialogs.ConfirmAsync(
            "删除连接",
            $"确定要删除这 {selected.Count} 个连接吗？\n\n{names}\n\n该操作无法撤销。此操作不会删除它们引用的凭据。",
            "删除",
            isDanger: true);

        if (!confirmed)
        {
            return;
        }

        foreach (var item in selected)
        {
            await _connections.DeleteAsync(item.Id);
        }

        await LoadAsync();
    }

    /// <summary>供批量「标签 ▾」菜单在打开时拉取全部标签。</summary>
    public Task<IReadOnlyList<Tag>> GetTagsAsync()
        => _connections.GetTagsAsync();

    private void RefreshSelectionSummary()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(IsSelectionHintVisible));
        OnPropertyChanged(nameof(IsBatchBarVisible));
        OnPropertyChanged(nameof(FavoriteActionText));
        OnPropertyChanged(nameof(IsAllSelected));

        // 分组树视图下，同步刷新各组头的三态。
        RefreshGroupSelectionStates();
    }

    // ── 分组命令 ──────────────────────────────────────────────────

    /// <summary>新建根级分组（工具条「新建 ▾ → 新建分组」）。</summary>
    [RelayCommand]
    private Task CreateGroupAsync() => CreateGroupUnderAsync(null, null);

    /// <summary>在指定分组下新建子分组（分组右键菜单）。</summary>
    [RelayCommand]
    private Task CreateChildGroupAsync(ConnectionGroupNodeViewModel? parent)
        => CreateGroupUnderAsync(parent?.GroupId, parent?.Name);

    private async Task CreateGroupUnderAsync(Guid? parentId, string? parentName)
    {
        var result = await _dialogs.EditGroupAsync(new GroupEditorPrompt("新建分组", ParentName: parentName));
        if (result is null)
        {
            return;
        }

        try
        {
            await _groupService.CreateAsync(result.Name, parentId, result.Icon);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await _dialogs.ShowMessageAsync("无法创建分组", ex.Message, DialogKind.Warning);
        }
    }

    [RelayCommand]
    private async Task RenameGroupAsync(ConnectionGroupNodeViewModel? node)
    {
        if (node?.GroupId is not { } groupId || node.IsBuiltIn || node.IsUngrouped)
        {
            return;
        }

        var result = await _dialogs.EditGroupAsync(new GroupEditorPrompt(
            "编辑分组", node.Name, node.IconResourceKey));
        if (result is null
            || (result.Name == node.Name && result.Icon == node.IconResourceKey))
        {
            return;
        }

        try
        {
            await _groupService.UpdateAsync(groupId, result.Name, result.Icon);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await _dialogs.ShowMessageAsync("无法重命名分组", ex.Message, DialogKind.Warning);
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(ConnectionGroupNodeViewModel? node)
    {
        if (node?.GroupId is not { } groupId || node.IsBuiltIn || node.IsUngrouped)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "删除分组",
            $"确定要删除分组“{node.Name}”吗？\n\n" +
            "组内连接会移动到“未分组”，子分组会提升到上一级——不会删除任何连接。",
            "删除",
            isDanger: true);

        if (!confirmed)
        {
            return;
        }

        try
        {
            await _groupService.DeleteAsync(groupId);
            await LoadAsync();
        }
        catch (InvalidOperationException ex)
        {
            await _dialogs.ShowMessageAsync("无法删除分组", ex.Message, DialogKind.Warning);
        }
    }

    /// <summary>把连接移动到目标分组（连接右键「移动到分组 &gt;」）。</summary>
    public async Task MoveConnectionToGroupAsync(ConnectionItemViewModel? item, Guid? targetGroupId)
    {
        if (item is null)
        {
            return;
        }

        var currentGroup = item.Profile.GroupId == ConnectionGroup.UngroupedId ? null : item.Profile.GroupId;
        if (currentGroup == targetGroupId)
        {
            return;
        }

        try
        {
            await _groupService.MoveConnectionAsync(item.Id, targetGroupId);
            await LoadAsync();
            SelectedItem = FindAndShow(item.Id);
        }
        catch (InvalidOperationException ex)
        {
            await _dialogs.ShowMessageAsync("无法移动连接", ex.Message, DialogKind.Warning);
        }
    }

    /// <summary>
    /// 按 Id 选中某个连接，并确保它在当前列表里可见。首页 / 收藏 / 最近连接右键
    /// 「管理连接」跳转后调用：切到「全部」视图、清掉会隐藏该行的
    /// 搜索 / 页内筛选，展开所在分组。找不到目标时安全保持现状。
    /// </summary>
    public void SelectById(Guid id)
    {
        // 回到全部视图，并清掉可能把目标行滤掉的搜索与筛选词。
        if (Filter != ConnectionFilter.All)
        {
            Filter = ConnectionFilter.All;
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            SearchText = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(PageFilterText))
        {
            PageFilterText = string.Empty;
        }

        if (ProtocolFilter != ProtocolFilterOption.All)
        {
            ProtocolFilter = ProtocolFilterOption.All;
        }

        // 左树若停在某分组上，目标行可能被组过滤挡住：清掉分组过滤回到全部。
        if (SelectedGroupNode is not null)
        {
            SelectedGroupNode = null;
            SyncSmartViewSelection();
        }

        var target = _allItems.FirstOrDefault(i => i.Id == id);
        if (target is null)
        {
            return;
        }

        // 左树目标所在分组若被折叠：展开祖先链，保持树的可达性（列表本身恒扁平）。
        foreach (var root in GroupNodes)
        {
            if (ExpandToConnection(root, id))
            {
                break;
            }
        }

        FindAndShow(target.Id);
        SelectedItem = target;
    }

    /// <summary>目标连接位于该节点子树时展开节点（含祖先链），返回是否命中。</summary>
    private static bool ExpandToConnection(ConnectionGroupNodeViewModel node, Guid targetId)
    {
        var found = node.Connections.Any(c => c.Id == targetId)
            || node.ChildGroups.Any(child => ExpandToConnection(child, targetId));

        if (found && !node.IsExpanded)
        {
            node.IsExpanded = true; // 触发 OnNodeExpandedChanged → FlattenTree + 持久化折叠状态
        }

        return found;
    }
}
