using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>凭据类型筛选。</summary>
public enum CredentialTypeFilter
{
    All,
    WindowsDomain,
    LocalPassword,
    SshPassword,
    SshPrivateKey,
    VncPassword
}

/// <summary>筛选下拉的一项。</summary>
public sealed record CredentialTypeOption(CredentialTypeFilter Value, string Label);

/// <summary>批量“更改类型”菜单的一项（目标凭据类型）。</summary>
public sealed record CredentialTypeTargetOption(CredentialType Value, string Label);

/// <summary>
/// 「凭据」页面。只管理凭据元数据与安全存储，不承担主机列表管理。
/// <para>
/// <b>界面从不显示任何密码或私钥明文</b>，列表中只呈现名称、类型、用户名与备注。
/// </para>
/// </summary>
public sealed partial class CredentialsPageViewModel(
    CredentialService credentials,
    ConnectionService connections,
    IDialogService dialogs) : ObservableObject
{
    /// <summary>过滤后展示的行。完整集合保存在 <see cref="_all"/>。</summary>
    public ObservableCollection<CredentialItemViewModel> Items { get; } = [];

    private readonly List<CredentialItemViewModel> _all = [];

    [ObservableProperty]
    private CredentialItemViewModel? _selectedItem;

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>按名称 / 用户名 / 类型筛选。</summary>
    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>多选模式下被勾选的凭据。</summary>
    public ObservableCollection<CredentialItemViewModel> SelectedCredentials { get; } = [];

    [ObservableProperty]
    private bool _isMultiSelect;

    public bool HasSelection => SelectedCredentials.Count > 0;

    public string SelectionSummary => $"已选择 {SelectedCredentials.Count} 项";

    /// <summary>批量「更改类型」当前合法的目标（混合选择只给对全部合法项）。</summary>
    public IReadOnlyList<CredentialTypeTargetOption> ChangeTypeOptions { get; private set; } = [];

    /// <summary>全部类型下拉项。</summary>
    public IReadOnlyList<CredentialTypeOption> TypeOptions { get; } =
    [
        new(CredentialTypeFilter.All, "全部类型"),
        new(CredentialTypeFilter.WindowsDomain, "Windows 域账号"),
        new(CredentialTypeFilter.LocalPassword, "本地账号"),
        new(CredentialTypeFilter.SshPassword, "SSH 口令"),
        new(CredentialTypeFilter.SshPrivateKey, "SSH 私钥"),
        new(CredentialTypeFilter.VncPassword, "VNC 口令"),
    ];

    [ObservableProperty]
    private CredentialTypeOption _typeOption = new(CredentialTypeFilter.All, "全部类型");

    partial void OnIsMultiSelectChanged(bool value)
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        SelectedCredentials.Clear();
        RefreshSelectionSummary();
    }

    partial void OnTypeOptionChanged(CredentialTypeOption value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        ApplyFilter();
    }

    /// <summary>类型筛选偏离默认值（决定「清除筛选」是否显示；与连接工作台同一约定，不含搜索词）。</summary>
    public bool HasActiveFilters => TypeOption.Value != CredentialTypeFilter.All;

    /// <summary>把类型筛选恢复为「全部」；搜索词不动。</summary>
    [RelayCommand]
    private void ClearFilters() => TypeOption = TypeOptions[0];

    /// <summary>一条凭据都没有（与「筛选无结果」区分）。</summary>
    public bool IsEmpty => _all.Count == 0;

    /// <summary>有凭据，但当前筛选没有命中任何一条。</summary>
    public bool HasNoMatch => _all.Count > 0 && Items.Count == 0;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    /// <summary>定位到某条凭据：清掉可能把它滤掉的搜索词与类型筛选。</summary>
    public void SelectById(Guid id)
    {
        SearchText = string.Empty;
        TypeOption = TypeOptions[0];
        SelectedItem = Items.FirstOrDefault(i => i.Id == id);
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            var all = await credentials.GetAllAsync(ct);
            var previousSelection = SelectedItem?.Id;
            _profiles = [.. await connections.GetAllAsync(ct)];

            _all.Clear();
            foreach (var credential in all)
            {
                var usageCount = await connections.CountConnectionsUsingCredentialAsync(credential.Id, ct);
                _all.Add(new CredentialItemViewModel(credential, usageCount));
            }

            ApplyFilter();
            SelectedItem = previousSelection is { } id ? Items.FirstOrDefault(i => i.Id == id) : null;
            RefreshDetail();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyFilter()
    {
        var q = SearchText?.Trim() ?? string.Empty;
        var type = TypeOption.Value;

        IEnumerable<CredentialItemViewModel> matches = _all;
        if (type != CredentialTypeFilter.All)
        {
            matches = matches.Where(i => FilterMatches(i.Credential.Type, type));
        }

        if (q.Length > 0)
        {
            matches = matches.Where(i =>
                i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || i.Username.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || i.TypeName.Contains(q, StringComparison.CurrentCultureIgnoreCase));
        }

        Items.Clear();
        foreach (var item in matches)
        {
            Items.Add(item);
        }

        // 筛选后不可见的已勾选项同步移出选择，避免删除/计数错乱。
        var visible = Items.Select(i => i.Id).ToHashSet();
        for (var i = SelectedCredentials.Count - 1; i >= 0; i--)
        {
            if (!visible.Contains(SelectedCredentials[i].Id))
            {
                SelectedCredentials[i].IsSelected = false;
                SelectedCredentials.RemoveAt(i);
            }
        }

        RefreshSelectionSummary();

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasNoMatch));
    }

    private static bool FilterMatches(CredentialType type, CredentialTypeFilter filter)
        => filter switch
        {
            CredentialTypeFilter.WindowsDomain => type == CredentialType.WindowsDomain,
            CredentialTypeFilter.LocalPassword => type == CredentialType.LocalPassword,
            CredentialTypeFilter.SshPassword => type == CredentialType.SshPassword,
            CredentialTypeFilter.SshPrivateKey => type == CredentialType.SshPrivateKey,
            CredentialTypeFilter.VncPassword => type == CredentialType.VncPassword,
            _ => true
        };

    /// <summary>凭据名称映射，供连接列表显示「凭据」列。</summary>
    public IReadOnlyDictionary<Guid, string> GetNameMap()
        => _all.ToDictionary(i => i.Id, i => i.Name);

    [RelayCommand]
    private async Task CreateAsync()
    {
        var result = await dialogs.EditCredentialAsync(null);
        if (result is null)
        {
            return;
        }

        await credentials.CreateAsync(result.Credential, result.Password, result.PrivateKey);
        await LoadAsync();
        SelectedItem = Items.FirstOrDefault(i => i.Id == result.Credential.Id);
    }

    [RelayCommand]
    private async Task EditAsync(CredentialItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        var result = await dialogs.EditCredentialAsync(item.Credential);
        if (result is null)
        {
            return;
        }

        // Password / PrivateKey 为 null 表示用户未修改，服务层会保留原有 Secret。
        await credentials.UpdateAsync(result.Credential, result.Password, result.PrivateKey);
        await LoadAsync();
    }

    /// <summary>
    /// 创建副本：同类型 / 账号 / 备注，密码或私钥另存一份，名称自动避让为「原名称 - 副本」。
    /// 复制后选中副本，方便立刻重命名或改账号。
    /// </summary>
    [RelayCommand]
    private async Task DuplicateAsync(CredentialItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        try
        {
            var copy = await credentials.DuplicateAsync(item.Id);

            // 清掉可能把副本滤掉的搜索 / 类型筛选，保证选得中。
            SearchText = string.Empty;
            TypeOption = TypeOptions[0];
            await LoadAsync();
            SelectedItem = Items.FirstOrDefault(i => i.Id == copy.Id);
        }
        catch (InvalidOperationException ex)
        {
            await dialogs.ShowMessageAsync("无法创建副本", ex.Message, DialogKind.Warning);
        }
    }

    /// <summary>
    /// 请求新建主机连接。连接页由 MainViewModel 承载：这里只发请求，由它切到连接页并打开编辑器。
    /// 载荷为预填内容，null 表示空白新建。
    /// </summary>
    public event EventHandler<ConnectionEditorSeed?>? NewConnectionRequested;

    /// <summary>空白处右键 / 菜单「新建主机连接」：不预填任何内容。</summary>
    [RelayCommand]
    private void CreateConnection() => NewConnectionRequested?.Invoke(this, null);

    /// <summary>
    /// 「用此凭据新建主机连接」：连接引用这条凭据，协议按凭据类型预选。
    /// <paramref name="useAccountAsName"/> 为 true 时连接名称预填为账号（域\用户名），
    /// 否则预填为凭据名称；两种都只是起点，编辑器里仍可修改名称，也可改引用的凭据。
    /// </summary>
    public void CreateConnectionFromCredential(CredentialItemViewModel? item, bool useAccountAsName)
    {
        if (item is null)
        {
            return;
        }

        var suggestedName = useAccountAsName && !string.IsNullOrWhiteSpace(item.Username)
            ? item.Username
            : item.Name;

        NewConnectionRequested?.Invoke(
            this,
            new ConnectionEditorSeed(item.Id, suggestedName, ProtocolFor(item.Credential.Type)));
    }

    /// <summary>凭据类型对应的连接协议：Windows 账号走 RDP，SSH 口令 / 私钥走 SSH，VNC 口令走 VNC。</summary>
    internal static ProtocolType ProtocolFor(CredentialType type) => type switch
    {
        CredentialType.WindowsDomain or CredentialType.LocalPassword => ProtocolType.Rdp,
        CredentialType.SshPassword or CredentialType.SshPrivateKey => ProtocolType.Ssh,
        _ => ProtocolType.Vnc,
    };

    [RelayCommand]
    private async Task DeleteAsync(CredentialItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null)
        {
            return;
        }

        // 删除凭据会影响仍在引用它的连接，必须明确告知而不是静默解除引用。
        var impact = item.UsageCount > 0
            ? $"\n\n有 {item.UsageCount} 个连接正在引用该凭据，删除后这些连接将变为“未指定凭据”，需要重新选择后才能连接。"
            : string.Empty;

        var confirmed = await dialogs.ConfirmAsync(
            "删除凭据",
            $"确定要删除凭据“{item.Name}”吗？其保存的密码或私钥会被一并从保险库中清除，该操作无法撤销。{impact}",
            "删除",
            isDanger: true);

        if (!confirmed)
        {
            return;
        }

        await credentials.DeleteAsync(item.Id);
        await LoadAsync();
    }

    // ── 多选与批量删除 ────────────────────────────────────────────

    public void ToggleSelect(CredentialItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (SelectedCredentials.Contains(item))
        {
            SelectedCredentials.Remove(item);
            item.IsSelected = false;
        }
        else
        {
            SelectedCredentials.Add(item);
            item.IsSelected = true;
        }

        RefreshSelectionSummary();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        SelectedCredentials.Clear();
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        RefreshSelectionSummary();
    }

    [RelayCommand]
    private void ExitMultiSelect() => IsMultiSelect = false;

    /// <summary>批量删除所选凭据（强确认；汇总引用影响）。</summary>
    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedCredentials.ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var names = string.Join("、", selected.Select(i => i.Name));
        var referenced = selected.Sum(i => i.UsageCount);
        var impact = referenced > 0
            ? $"\n\n其中 {referenced} 个连接引用到这些凭据，删除后它们将变为“未指定凭据”，需要重新选择后才能连接。"
            : string.Empty;

        var confirmed = await dialogs.ConfirmAsync(
            "删除凭据",
            $"确定要删除这 {selected.Count} 个凭据吗？其保存的密码或私钥会被一并从保险库中清除，该操作无法撤销。\n\n{names}{impact}",
            "删除",
            isDanger: true);

        if (!confirmed)
        {
            return;
        }

        foreach (var item in selected)
        {
            await credentials.DeleteAsync(item.Id);
        }

        await LoadAsync();
        ExitMultiSelect();
    }

    private void RefreshSelectionSummary()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionSummary));

        RecomputeChangeTypeOptions();
    }

    /// <summary>按当前勾选推算合法的「更改类型」目标：
    /// SSH 私钥（KeyReference）与口令型结构不同，一律不允许批量转换。</summary>
    private void RecomputeChangeTypeOptions()
    {
        var selected = SelectedCredentials.ToList();
        if (selected.Count == 0 || selected.Any(i => i.Credential.Type == CredentialType.SshPrivateKey))
        {
            ChangeTypeOptions = [];
        }
        else
        {
            var current = selected.Select(i => i.Credential.Type).ToHashSet();
            var options = PasswordTargetTypes
                .Where(t => !(current.Count == 1 && current.Contains(t)))
                .Select(t => new CredentialTypeTargetOption(t, TypeLabel(t)))
                .ToList();
            ChangeTypeOptions = options;
        }

        OnPropertyChanged(nameof(ChangeTypeOptions));
    }

    /// <summary>口令型（可互转）目标类型；SSH 私钥为独立 Secret 结构，不在此列。</summary>
    private static readonly CredentialType[] PasswordTargetTypes =
    [
        CredentialType.WindowsDomain,
        CredentialType.LocalPassword,
        CredentialType.SshPassword,
        CredentialType.VncPassword,
    ];

    private static string TypeLabel(CredentialType type) => type switch
    {
        CredentialType.WindowsDomain => "Windows 域账号",
        CredentialType.LocalPassword => "本地账号",
        CredentialType.SshPassword => "SSH 口令",
        CredentialType.SshPrivateKey => "SSH 私钥",
        _ => "VNC 口令"
    };

    /// <summary>批量更改所选凭据类型（仅口令型互转）。不触碰 Secret 内容。</summary>
    public async Task ChangeTypeSelectedAsync(CredentialType target)
    {
        var selected = SelectedCredentials.ToList();
        if (selected.Count == 0)
        {
            return;
        }

        // 校验引用兼容性：改类型不能破坏仍在引用它的连接。
        var selectedIds = selected.Select(i => i.Id).ToHashSet();
        var profiles = await connections.GetAllAsync();
        var incompatible = profiles
            .Where(p => p.CredentialId is { } cid && selectedIds.Contains(cid))
            .Where(p => !TypeAllowedForProtocol(target, p.Protocol))
            .ToList();

        if (incompatible.Count > 0)
        {
            await dialogs.ShowMessageAsync(
                "无法更改类型",
                $"有 {incompatible.Count} 个连接引用到所选凭据，但目标类型“{TypeLabel(target)}”与这些连接的协议不兼容" +
                "（如 SSH 连接不能使用 Windows 域账号）。请先处理这些引用，未做任何更改。",
                DialogKind.Warning);
            return;
        }

        var names = string.Join("、", selected.Select(i => i.Name));
        var confirmed = await dialogs.ConfirmAsync(
            "更改凭据类型",
            $"把所选 {selected.Count} 个凭据的类型统一改为“{TypeLabel(target)}”？\n\n{names}\n\n" +
            "只修改类型与元数据，不触碰已保存的密码 / 私钥内容。",
            "更改",
            isDanger: false);

        if (!confirmed)
        {
            return;
        }

        foreach (var item in selected)
        {
            item.Credential.Type = target;
            await credentials.UpdateAsync(item.Credential, null, null);
        }

        await LoadAsync();
        ExitMultiSelect();
    }

    /// <summary>目标类型对该协议是否允许（决定引用是否兼容）。</summary>
    private static bool TypeAllowedForProtocol(CredentialType type, ProtocolType protocol)
        => protocol switch
        {
            ProtocolType.Rdp => type is CredentialType.WindowsDomain or CredentialType.LocalPassword,
            ProtocolType.Ssh => type is CredentialType.SshPassword or CredentialType.SshPrivateKey,
            _ => type == CredentialType.VncPassword
        };

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    // ── 凭据详情（Windows 主从视图）：用在这些设备、批量更换、显示 / 复制密钥 ──
    // 只做加法：macOS 凭据页不绑定这些成员。明文 Secret 不存进本视图模型。

    private List<ConnectionProfile> _profiles = [];

    /// <summary>选中凭据被哪些设备使用。</summary>
    public ObservableCollection<ConnectionItemViewModel> SelectedUsages { get; } = [];

    public bool HasSelectedUsages => SelectedUsages.Count > 0;

    public string SelectedUsagesTitle => SelectedUsages.Count == 0 ? "还没有设备使用这条凭据" : $"用在这 {SelectedUsages.Count} 台设备";

    /// <summary>批量更换的候选：同一类（Windows / SSH / VNC）的其他凭据。</summary>
    public ObservableCollection<CredentialItemViewModel> ReplaceOptions { get; } = [];

    [ObservableProperty]
    private CredentialItemViewModel? _replaceTarget;

    public bool CanReplace => SelectedItem is not null && SelectedUsages.Count > 0 && ReplaceOptions.Count > 0;

    partial void OnSelectedItemChanged(CredentialItemViewModel? value) => RefreshDetail();

    private void RefreshDetail()
    {
        SelectedUsages.Clear();
        ReplaceOptions.Clear();
        ReplaceTarget = null;
        if (SelectedItem is { } item)
        {
            foreach (var profile in _profiles
                         .Where(p => p.CredentialId == item.Id)
                         .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                SelectedUsages.Add(new ConnectionItemViewModel(profile));
            }

            foreach (var other in _all
                         .Where(c => c.Id != item.Id && SameFamily(c.Credential.Type, item.Credential.Type))
                         .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                ReplaceOptions.Add(other);
            }

            ReplaceTarget = ReplaceOptions.FirstOrDefault();
        }

        OnPropertyChanged(nameof(HasSelectedUsages));
        OnPropertyChanged(nameof(SelectedUsagesTitle));
        OnPropertyChanged(nameof(CanReplace));
        OnPropertyChanged(nameof(SelectedLastUsedText));
    }

    /// <summary>选中凭据最近一次被用来连接的时间（取用它的设备里最近的一次）；从没用过时写「还没用过」。</summary>
    public string SelectedLastUsedText => SelectedUsages
        .Select(u => u.LastConnectedAt)
        .Where(t => t is not null)
        .Max() is { } last
        ? $"{last.ToLocalTime():yyyy-MM-dd HH:mm}（{SelectedUsages.Where(u => u.LastConnectedAt == last).Select(u => u.Name).First()}）"
        : "还没用过";

    /// <summary>同一类凭据才能互换：Windows 账号之间、SSH 之间、VNC 之间。</summary>
    private static bool SameFamily(CredentialType a, CredentialType b) => Family(a) == Family(b);

    private static int Family(CredentialType type) => type switch
    {
        CredentialType.WindowsDomain or CredentialType.LocalPassword => 1,
        CredentialType.SshPassword or CredentialType.SshPrivateKey => 2,
        _ => 3
    };

    /// <summary>把用到选中凭据的设备全部改成 <see cref="ReplaceTarget"/>（先确认）。</summary>
    [RelayCommand]
    private async Task ReplaceCredentialAsync()
    {
        if (SelectedItem is not { } source || ReplaceTarget is not { } target || SelectedUsages.Count == 0)
        {
            return;
        }

        var count = SelectedUsages.Count;
        if (!await dialogs.ConfirmAsync(
                "批量更换凭据",
                $"把用“{source.Name}”的 {count} 台设备改成用“{target.Name}”？\n\n“{source.Name}”本身不会被删除。",
                "全部更换"))
        {
            return;
        }

        foreach (var profile in _profiles.Where(p => p.CredentialId == source.Id).ToList())
        {
            profile.CredentialId = target.Id;
            profile.UpdatedAt = DateTimeOffset.Now;
            await connections.UpdateAsync(profile);
        }

        await LoadAsync();
    }

    /// <summary>
    /// 取出凭据的密码 / 私钥交给界面显示或复制。不在本视图模型里保存；取不到（保险库里没有）返回 null。
    /// </summary>
    public async Task<string?> GetSecretForDisplayAsync(CredentialItemViewModel? item, CancellationToken ct = default)
    {
        if (item is null || !item.HasSecret)
        {
            return null;
        }

        using var resolved = await credentials.ResolveAsync(item.Id, ct);
        if (resolved is null || resolved.SecretMissing)
        {
            return null;
        }

        return item.Credential.Type == CredentialType.SshPrivateKey ? resolved.PrivateKey : resolved.Password;
    }

    /// <summary>
    /// SSH 私钥凭据的公钥指纹（由平台层提供计算方法，如 SSH.NET）。私钥与口令只在本方法内经手，不保存、不返回。
    /// 不是私钥凭据、保险库里没有、或算不出来时返回 null。
    /// </summary>
    public async Task<string?> GetPrivateKeyFingerprintAsync(
        CredentialItemViewModel? item,
        Func<string, string?, string?> computeFingerprint,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(computeFingerprint);
        if (item is not { HasSecret: true } || item.Credential.Type != CredentialType.SshPrivateKey)
        {
            return null;
        }

        using var resolved = await credentials.ResolveAsync(item.Id, ct);
        if (resolved is null || resolved.SecretMissing || string.IsNullOrEmpty(resolved.PrivateKey))
        {
            return null;
        }

        return computeFingerprint(resolved.PrivateKey, resolved.Password);
    }
}

/// <summary>凭据列表行。</summary>
public sealed partial class CredentialItemViewModel(Credential credential, int usageCount) : ObservableObject
{
    public Credential Credential { get; } = credential;

    /// <summary>创建时间（详情里显示）。</summary>
    public string CreatedDisplay => Credential.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public Guid Id => Credential.Id;

    public string Name => Credential.Name;

    /// <summary>列表项的无障碍名称。</summary>
    public override string ToString() => Name;

    public string Username => string.IsNullOrEmpty(Credential.Domain)
        ? Credential.Username
        : $"{Credential.Domain}\\{Credential.Username}";

    public string Description => Credential.Description;

    /// <summary>引用该凭据的连接数量，用于删除前的影响提示。</summary>
    public int UsageCount { get; } = usageCount;

    public string UsageDisplay => UsageCount == 0 ? "未被引用" : $"{UsageCount} 个连接";

    public string TypeName => Credential.Type switch
    {
        CredentialType.WindowsDomain => "Windows 域账号",
        CredentialType.LocalPassword => "本地账号",
        CredentialType.SshPassword => "SSH 口令",
        CredentialType.SshPrivateKey => "SSH 私钥",
        _ => "VNC 口令"
    };

    // Segoe Fluent Icons，\uXXXX 转义写死（直接贴字形会被文本编码吞掉）。
    public string TypeIcon => Credential.Type switch
    {
        CredentialType.WindowsDomain or CredentialType.LocalPassword => "\uE77B", // Contact
        CredentialType.SshPassword or CredentialType.SshPrivateKey => "\uE756",   // CommandPrompt
        _ => "\uE8D7"                                                             // Permissions
    };

    /// <summary>凭据类型身份图标资源键（Id.* 彩色图标，Windows 端使用；字形 <see cref="TypeIcon"/> 保留给其它端）。</summary>
    public string TypeIconKey => Credential.Type switch
    {
        CredentialType.WindowsDomain => "Id.WindowsDomain",
        CredentialType.LocalPassword => "Id.LocalAccount",
        CredentialType.SshPassword => "Id.SshPassword",
        CredentialType.SshPrivateKey => "Id.SshKey",
        _ => "Id.VncPassword"
    };

    /// <summary>类型徽章的语义色键。与协议色系保持一致，便于扫读。</summary>
    public string TypeAccentBrushKey => Credential.Type switch
    {
        CredentialType.WindowsDomain => "Protocol.Rdp",
        CredentialType.LocalPassword => "Text.Secondary",
        CredentialType.SshPassword or CredentialType.SshPrivateKey => "Protocol.Ssh",
        _ => "Protocol.Vnc"
    };

    /// <summary>是否已在保险库中保存了 Secret。只显示「有/无」，绝不显示内容。</summary>
    public string SecretStateDisplay => Credential.Type == CredentialType.SshPrivateKey
        ? Credential.KeyReference is not null ? "已保存私钥" : "未保存私钥"
        : Credential.SecretReference is not null ? "已保存密码" : "未保存密码";

    /// <summary>Secret 是否已保存——控制列表里锁图标是否点亮。</summary>
    public bool HasSecret => Credential.Type == CredentialType.SshPrivateKey
        ? Credential.KeyReference is not null
        : Credential.SecretReference is not null;

    /// <summary>多选模式下是否被勾选。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>超过这么多天没改就提醒更新。</summary>
    public static readonly TimeSpan StaleAge = TimeSpan.FromDays(180);

    public int DaysSinceUpdate => Math.Max(0, (int)(DateTimeOffset.Now - Credential.UpdatedAt).TotalDays);

    public string UpdatedDisplay => DaysSinceUpdate switch
    {
        0 => "今天更新",
        1 => "昨天更新",
        var d => $"更新于 {d} 天前"
    };

    /// <summary>超过 180 天未更新。</summary>
    public bool IsStale => DateTimeOffset.Now - Credential.UpdatedAt > StaleAge;

    /// <summary>密钥一栏的标题：私钥 / 密码 / 口令。</summary>
    public string SecretLabel => Credential.Type switch
    {
        CredentialType.SshPrivateKey => "私钥",
        CredentialType.VncPassword or CredentialType.SshPassword => "口令",
        _ => "密码"
    };
}
