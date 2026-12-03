using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>首页「最近」里的一天（今天 / 昨天 / 某月某日）。</summary>
public sealed class HomeRecentDay(string title, IReadOnlyList<HomeRecentRow> rows)
{
    public string Title { get; } = title;

    public IReadOnlyList<HomeRecentRow> Rows { get; } = rows;
}

/// <summary>首页「最近」里的一条连接记录：时间、设备、做了什么、结果，以及一个就地操作按钮。</summary>
public sealed class HomeRecentRow
{
    public HomeRecentRow(ConnectionHistoryEntry entry, ConnectionItemViewModel? item, bool isLive)
    {
        Entry = entry;
        Item = item;
        IsLive = isLive;
    }

    /// <summary>
    /// 连接记录不够时用来补齐的一行：没有对应的记录，只知道设备上次连接的时间（如历史被清理过）。
    /// 显示日期而不是时刻，不显示时长与结果。
    /// </summary>
    public static HomeRecentRow FromDevice(ConnectionProfile profile, ConnectionItemViewModel item, bool isLive) => new(
        new ConnectionHistoryEntry
        {
            ConnectionId = profile.Id,
            ConnectionName = profile.Name,
            Host = profile.Host,
            Protocol = profile.Protocol,
            StartedAt = profile.LastConnectedAt ?? DateTimeOffset.MinValue,
            Result = ConnectionResult.Success,
        },
        item,
        isLive)
    {
        IsFromDevice = true,
    };

    /// <summary>这一行来自设备的「最近连接时间」，不是一条真实的连接记录。</summary>
    public bool IsFromDevice { get; private init; }

    public ConnectionHistoryEntry Entry { get; }

    /// <summary>对应的连接；连接已删除时为 null（只显示，不能再连）。</summary>
    public ConnectionItemViewModel? Item { get; }

    /// <summary>这台设备此刻正有会话开着。</summary>
    public bool IsLive { get; }

    public string TimeText => Entry.StartedAt.ToLocalTime().ToString(IsFromDevice ? "MM-dd" : "HH:mm");

    public string Name => Item?.Name ?? Entry.ConnectionName;

    /// <summary>设备图标：优先用连接本身的设备图标，与工作台、收藏一致；连接已删除时按记录推断。</summary>
    public string DeviceIconKey => Item?.DeviceIconKey ?? new HistoryItemViewModel(Entry).DeviceIconKey;

    public bool IsPowerShell => Entry.SessionKind == SessionKind.PowerShell;

    public string ActionText => IsPowerShell
        ? "PowerShell"
        : Entry.Protocol switch
        {
            ProtocolType.Rdp => "远程桌面",
            ProtocolType.Ssh => "SSH 连接",
            ProtocolType.Vnc => "VNC 连接",
            _ => "连接"
        };

    public bool IsFailed => !IsLive && Entry.Result is ConnectionResult.Failed;

    public string ResultText
    {
        get
        {
            if (IsLive)
            {
                return "进行中";
            }

            if (IsFromDevice)
            {
                return string.Empty;
            }

            // 失败不写原因（「找不到主机」之类）：首页只关心现在连不连得上，由在线状态写「离线」；
            // 在线检测关闭时界面上看不到离线，才用这句兜底（Windows 视图在显示在线状态时把它隐藏）。
            if (Entry.Result is ConnectionResult.Failed)
            {
                return "连接失败";
            }

            return Entry.Duration is { } d ? HomeOverviewText.Duration(d) : "已结束";
        }
    }

    /// <summary>「Failed」「Live」「Normal」，视图据此给结果文字上色。</summary>
    public string State => IsLive ? "Live" : IsFailed ? "Failed" : "Normal";

    public string ActionLabel => IsLive ? "切换" : IsFailed ? "重试" : "连接";

    public bool CanAct => Item is not null;
}

/// <summary>首页「常用设备」里的一台：按连接次数排，次数一样按最近连接时间。点一下就连。</summary>
public sealed class HomeFrequentDevice(ConnectionItemViewModel item, int connectionCount, DateTimeOffset? lastConnectedAt)
{
    public ConnectionItemViewModel Item { get; } = item;

    public int ConnectionCount { get; } = connectionCount;

    /// <summary>「23 次」；没有连接记录（只知道上次连接时间）时显示日期。</summary>
    public string DetailText => ConnectionCount > 0
        ? $"{ConnectionCount} 次"
        : lastConnectedAt?.ToLocalTime().ToString("MM-dd") ?? string.Empty;
}

/// <summary>首页右栏的一个分组：名称、设备数，以及组里前几台设备的图标。</summary>
public sealed class HomeGroupSummary(ConnectionGroup group, int count, IReadOnlyList<string> deviceIconKeys)
{
    public ConnectionGroup Group { get; } = group;

    public string Name => Group.Name;

    /// <summary>与工作台资源树相同的分组图标键（GroupIcon.*）。</summary>
    public string IconKey => Group.IsBuiltIn ? GroupIconCatalog.MyDevicesKey : GroupIconCatalog.NormalizeCustom(Group.Icon);

    /// <summary>与工作台资源树相同的分组图标颜色。</summary>
    public string FolderBrushKey => ConnectionGroupNodeViewModel.FolderBrushKeyFor(Group.Id, Group.IsBuiltIn);

    public int Count { get; } = count;

    public string CountText => $"{Count} 台";

    public IReadOnlyList<string> DeviceIconKeys { get; } = deviceIconKeys;
}

/// <summary>首页「需要注意」里的一条。</summary>
public sealed class HomeAttentionItem(
    string kind, string title, string detail, NavigationPage target, Guid targetId, string key)
{
    /// <summary>「Error」或「Warning」。</summary>
    public string Kind { get; } = kind;

    /// <summary>出问题的设备或凭据名称。</summary>
    public string Title { get; } = title;

    public string Detail { get; } = detail;

    public NavigationPage Target { get; } = target;

    /// <summary>设备或凭据的 Id：点这一条直接定位到它。</summary>
    public Guid TargetId { get; } = targetId;

    /// <summary>忽略时记录的键。</summary>
    public string Key { get; } = key;
}

/// <summary>首页用到的文案格式。</summary>
public static class HomeOverviewText
{
    public static string Duration(TimeSpan d)
    {
        if (d.TotalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        return d.TotalHours >= 1
            ? $"{(int)d.TotalHours} 小时 {d.Minutes} 分"
            : $"{(int)d.TotalMinutes} 分钟";
    }

    public static string DayTitle(DateTime day, DateTime today)
    {
        if (day == today)
        {
            return "今天";
        }

        if (day == today.AddDays(-1))
        {
            return "昨天";
        }

        return day.Year == today.Year ? $"{day.Month}月{day.Day}日" : $"{day.Year}年{day.Month}月{day.Day}日";
    }
}
