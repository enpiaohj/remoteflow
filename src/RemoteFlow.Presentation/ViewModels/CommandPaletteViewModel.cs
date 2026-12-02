using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Presentation.ViewModels;

public enum CommandPaletteItemKind
{
    /// <summary>已打开的会话：切过去。</summary>
    Session,

    /// <summary>已保存的设备：连接（已有会话则切过去）。</summary>
    Device,

    /// <summary>输入的地址：用某个协议直接连（不保存）。</summary>
    QuickConnect,

    /// <summary>操作：新建、打开页面等。</summary>
    Action
}

/// <summary>命令面板里的一项。</summary>
public sealed class CommandPaletteItem
{
    public required CommandPaletteItemKind Kind { get; init; }

    /// <summary>所在分组的标题；与上一项不同时视图在它上方显示分组标题。</summary>
    public required string Group { get; init; }

    public required string Title { get; init; }

    public string Subtitle { get; init; } = string.Empty;

    /// <summary>右侧提示：「切换」「连接」或快捷键。</summary>
    public string Hint { get; init; } = string.Empty;

    /// <summary>设备图标资源键（会话 / 设备项）。</summary>
    public string? DeviceIconKey { get; init; }

    /// <summary>操作项的线性图标键（Ui.*）。</summary>
    public string? IconKey { get; init; }

    /// <summary>协议标记文字（SSH / RDP / VNC / PS）。</summary>
    public string? BadgeText { get; init; }

    /// <summary>协议标记里的立体图标，与连接列表一致。</summary>
    public string? BadgeIconKey => BadgeText switch
    {
        "RDP" => "ProtocolIcon.Rdp",
        "SSH" => "ProtocolIcon.Ssh",
        "VNC" => "ProtocolIcon.Vnc",
        "PS" => "ProtocolIcon.PowerShell",
        _ => null
    };

    public string BadgeBrushKey => BadgeText switch
    {
        "SSH" => "Protocol.Ssh",
        "VNC" => "Protocol.Vnc",
        "PS" => "Protocol.PowerShell",
        _ => "Protocol.Rdp"
    };

    public bool IsFirstInGroup { get; set; }

    public SessionTabViewModel? Tab { get; init; }

    public ConnectionProfile? Profile { get; init; }

    public QuickConnectTarget? Target { get; init; }

    public ProtocolType Protocol { get; init; }

    public string? ActionKey { get; init; }

    public NavigationPage? Page { get; init; }
}

/// <summary>
/// 命令面板（Ctrl+K）：一处搜已打开的会话、设备和操作；输入像地址时给出「直接连接」。
/// 只负责列出与选择，执行交给 <see cref="ExecuteRequested"/> 的订阅方（主视图模型）。
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    public const string GroupSessions = "已打开的会话";
    public const string GroupRecent = "最近连接";
    public const string GroupDevices = "设备";
    public const string GroupActions = "操作";

    public const string ActionNewConnection = "new-connection";
    public const string ActionNewCredential = "new-credential";
    public const string ActionNewGroup = "new-group";
    public const string ActionNavigate = "navigate";
    public const string ActionCheckUpdate = "check-update";
    public const string ActionSaveAsDevice = "save-as-device";

    private const int SessionLimit = 8;
    private const int DeviceLimit = 8;
    private const int RecentLimit = 5;

    private readonly Func<IEnumerable<SessionTabViewModel>> _sessions;
    private IReadOnlyList<ConnectionProfile> _devices = [];

    private static readonly (string Title, string Hint, string Icon, NavigationPage Page)[] Pages =
    [
        ("首页", "Ctrl+1", "Ui.Home", NavigationPage.Home),
        ("连接工作台", "Ctrl+2", "Ui.Connections", NavigationPage.Connections),
        ("虚拟化", "Ctrl+3", "Ui.Server", NavigationPage.Vmware),
        ("凭据", "Ctrl+4", "Ui.Credential", NavigationPage.Credentials),
        ("设置", "Ctrl+,", "Ui.Settings", NavigationPage.Settings),
        ("帮助", "F1", "Ui.Help", NavigationPage.Help),
    ];

    public CommandPaletteViewModel(Func<IEnumerable<SessionTabViewModel>> sessions)
    {
        _sessions = sessions;
    }

    public ObservableCollection<CommandPaletteItem> Items { get; } = [];

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private CommandPaletteItem? _selected;

    /// <summary>没有任何结果。</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>选中项执行（面板已关闭）。</summary>
    public event EventHandler<CommandPaletteItem>? ExecuteRequested;

    /// <summary>打开面板。<paramref name="devices"/> 为当前全部已保存设备。</summary>
    public void Open(IReadOnlyList<ConnectionProfile> devices, string? initialQuery = null)
    {
        _devices = devices;
        if (Query == (initialQuery ?? string.Empty))
        {
            Rebuild();
        }
        else
        {
            Query = initialQuery ?? string.Empty;
        }

        IsOpen = true;
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    public void MoveSelection(int delta)
    {
        if (Items.Count == 0)
        {
            return;
        }

        var index = Selected is null ? -1 : Items.IndexOf(Selected);
        index = Math.Clamp(index + delta, 0, Items.Count - 1);
        Selected = Items[index];
    }

    [RelayCommand]
    private void Execute(CommandPaletteItem? item)
    {
        item ??= Selected;
        if (item is null)
        {
            return;
        }

        IsOpen = false;
        ExecuteRequested?.Invoke(this, item);
    }

    partial void OnQueryChanged(string value) => Rebuild();

    private void Rebuild()
    {
        var results = Build(Query.Trim());
        string? previous = null;
        foreach (var item in results)
        {
            item.IsFirstInGroup = item.Group != previous;
            previous = item.Group;
        }

        Items.Clear();
        foreach (var item in results)
        {
            Items.Add(item);
        }

        Selected = Items.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    private List<CommandPaletteItem> Build(string query)
    {
        var list = new List<CommandPaletteItem>();

        // 「>」开头只看操作。
        if (query.StartsWith('>'))
        {
            list.AddRange(Actions(query[1..].Trim(), target: null));
            return list;
        }

        var sessions = _sessions().ToList();
        if (query.Length == 0)
        {
            list.AddRange(sessions.Take(SessionLimit).Select(SessionItem));
            list.AddRange(_devices
                .Where(d => d.LastConnectedAt is not null)
                .OrderByDescending(d => d.LastConnectedAt)
                .Take(RecentLimit)
                .Select(d => DeviceItem(d, GroupRecent)));
            list.AddRange(Actions(string.Empty, target: null).Take(4));
            return list;
        }

        list.AddRange(sessions
            .Where(s => Matches(s.TabTitle, query) || Matches(s.Session.Profile.Host, query))
            .Take(SessionLimit)
            .Select(SessionItem));

        list.AddRange(_devices
            .Select(d => (Device: d, Score: Score(d, query)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Device.Favorite)
            .ThenBy(x => x.Device.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(DeviceLimit)
            .Select(x => DeviceItem(x.Device, GroupDevices)));

        var target = QuickConnectParser.Parse(query);
        if (target is not null)
        {
            list.AddRange(QuickConnectItems(target));
        }

        list.AddRange(Actions(query, target));
        return list;
    }

    private static IEnumerable<CommandPaletteItem> QuickConnectItems(QuickConnectTarget target)
    {
        var group = $"直接连接 {target.Display}";
        if (target.Kind == SessionKind.PowerShell)
        {
            yield return QuickItem(target, ProtocolType.Rdp, group, "PowerShell 远程", "PS", isDefault: true);
            yield break;
        }

        var first = target.ResolveProtocol(ProtocolType.Rdp);
        IEnumerable<ProtocolType> order = target.HasExplicitProtocol
            ? [first]
            : new[] { first }.Concat(new[] { ProtocolType.Rdp, ProtocolType.Ssh, ProtocolType.Vnc }.Where(p => p != first));
        var isDefault = true;
        foreach (var protocol in order)
        {
            var (title, badge) = protocol switch
            {
                ProtocolType.Ssh => ("SSH 连接", "SSH"),
                ProtocolType.Vnc => ("VNC 连接", "VNC"),
                _ => ("远程桌面连接", "RDP")
            };
            yield return QuickItem(target, protocol, group, title, badge, isDefault);
            isDefault = false;
        }
    }

    private static CommandPaletteItem QuickItem(
        QuickConnectTarget target, ProtocolType protocol, string group, string title, string badge, bool isDefault)
        => new()
        {
            Kind = CommandPaletteItemKind.QuickConnect,
            Group = group,
            Title = title,
            Subtitle = $"{target.Host}:{target.Port ?? ConnectionProfile.GetDefaultPort(protocol)}",
            Hint = isDefault ? "连接 ↵" : "连接",
            BadgeText = badge,
            Target = target,
            Protocol = protocol,
        };

    private static IEnumerable<CommandPaletteItem> Actions(string query, QuickConnectTarget? target)
    {
        var actions = new List<CommandPaletteItem>();
        if (target is not null)
        {
            actions.Add(new CommandPaletteItem
            {
                Kind = CommandPaletteItemKind.Action,
                Group = GroupActions,
                Title = $"把 {target.Host} 新建为设备…",
                Hint = string.Empty,
                IconKey = "Ui.Add",
                ActionKey = ActionSaveAsDevice,
                Target = target,
                Protocol = target.ResolveProtocol(ProtocolType.Rdp),
            });
        }

        actions.Add(Action("新建连接…", "Ctrl+N", "Ui.Add", ActionNewConnection));
        actions.Add(Action("新建凭据…", string.Empty, "Ui.Credential", ActionNewCredential));
        foreach (var (title, hint, icon, page) in Pages)
        {
            actions.Add(new CommandPaletteItem
            {
                Kind = CommandPaletteItemKind.Action,
                Group = GroupActions,
                Title = $"打开{title}",
                Hint = hint,
                IconKey = icon,
                ActionKey = ActionNavigate,
                Page = page,
            });
        }

        actions.Add(Action("新建分组…", string.Empty, "Ui.Folder", ActionNewGroup));
        actions.Add(Action("检查更新", string.Empty, "Ui.Download", ActionCheckUpdate));

        return actions.Where(a => query.Length == 0 || a.ActionKey == ActionSaveAsDevice || Matches(a.Title, query));
    }

    private static CommandPaletteItem Action(string title, string hint, string icon, string key) => new()
    {
        Kind = CommandPaletteItemKind.Action,
        Group = GroupActions,
        Title = title,
        Hint = hint,
        IconKey = icon,
        ActionKey = key,
    };

    private static CommandPaletteItem SessionItem(SessionTabViewModel tab) => new()
    {
        Kind = CommandPaletteItemKind.Session,
        Group = GroupSessions,
        Title = tab.TabTitle,
        Subtitle = tab.Session.Profile.Host,
        Hint = "切换",
        DeviceIconKey = tab.DeviceIconKey,
        BadgeText = tab.Session.Kind == SessionKind.PowerShell ? "PS" : tab.Session.Profile.Protocol.ToString().ToUpperInvariant(),
        Tab = tab,
    };

    private static CommandPaletteItem DeviceItem(ConnectionProfile profile, string group) => new()
    {
        Kind = CommandPaletteItemKind.Device,
        Group = group,
        Title = profile.Name,
        Subtitle = profile.Host,
        Hint = "连接",
        DeviceIconKey = new ConnectionItemViewModel(profile).DeviceIconKey,
        BadgeText = profile.Protocol.ToString().ToUpperInvariant(),
        Profile = profile,
    };

    private static bool Matches(string? text, string query)
        => !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>名称开头匹配优先，其次名称包含，再次主机包含；0 表示不匹配。</summary>
    private static int Score(ConnectionProfile profile, string query)
    {
        if (profile.Name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
        {
            return 3;
        }

        if (Matches(profile.Name, query))
        {
            return 2;
        }

        return Matches(profile.Host, query) ? 1 : 0;
    }
}
