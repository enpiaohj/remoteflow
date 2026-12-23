using CommunityToolkit.Mvvm.ComponentModel;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>
/// 连接列表中的一行。把领域对象包装为界面直接可用的显示属性，
/// 避免在 XAML 里堆转换器。
/// </summary>
public sealed partial class ConnectionItemViewModel(ConnectionProfile profile) : ObservableObject
{
    public ConnectionProfile Profile { get; } = profile;

    public Guid Id => Profile.Id;

    public string Name => Profile.Name;

    /// <summary>列表项的无障碍名称（读屏读出的就是它）。</summary>
    public override string ToString() => Name;

    public string Host => Profile.Host;

    /// <summary>端口（详情面板展示）。</summary>
    public string PortDisplay => Profile.Port.ToString();

    /// <summary>端口为协议默认值时不显示，减少列表噪音。</summary>
    public string HostDisplay => Profile.Port == ConnectionProfile.GetDefaultPort(Profile.Protocol)
        ? Profile.Host
        : $"{Profile.Host}:{Profile.Port}";

    public string ProtocolName => Profile.Protocol switch
    {
        ProtocolType.Rdp => "RDP",
        ProtocolType.Ssh => "SSH",
        _ => "VNC"
    };

    // Segoe Fluent Icons：与 Icons.xaml 的 Icon.Rdp/Ssh/Vnc 一致。
    public string ProtocolIcon => Profile.Protocol switch
    {
        ProtocolType.Rdp => "\uE7F4",
        ProtocolType.Ssh => "\uE756",
        _ => "\uE7F8"
    };

    /// <summary>
    /// 该连接能否做文件传输（不建立会话）：VNC 协议本身没有文件传输通道。
    /// 只按协议判断，不含平台可用性（SMB 仅 Windows 版可用由通道工厂在打开时判定）。
    /// </summary>
    public bool SupportsFileTransfer => Profile.FileTransfer.ResolveChannel(Profile.Protocol) is not null;

    /// <summary>「文件传输」菜单项 / 按钮的悬停说明。</summary>
    public string FileTransferHint => SupportsFileTransfer
        ? "打开文件传输窗口（不建立远程会话）"
        : "VNC 协议本身不支持文件传输";

    public string ProtocolIconKey => Profile.Protocol switch
    {
        ProtocolType.Rdp => "ProtocolIcon.Rdp",
        ProtocolType.Ssh => "ProtocolIcon.Ssh",
        _ => "ProtocolIcon.Vnc"
    };

    public string ProtocolBrushKey => Profile.Protocol switch
    {
        ProtocolType.Rdp => "Protocol.Rdp",
        ProtocolType.Ssh => "Protocol.Ssh",
        _ => "Protocol.Vnc"
    };

    // ── 设备主图标（正式多色矢量套系）：显式指定设备类型时用对应资源键，
    //    未指定（Unknown）按协议推断——与升级前行为兼容。 ──
    private readonly DeviceTypeInfo _deviceVisual = DeviceTypeCatalog.Resolve(profile.DeviceType)
        ?? DeviceTypeCatalog.InferFromProtocol(profile.Protocol);

    /// <summary>设备类型矢量图标资源键。列表 / 详情 / 首页共用。</summary>
    public string DeviceIconKey => _deviceVisual.IconResourceKey;

    /// <summary>设备类型配色资源键。列表 / 详情 / 首页共用。</summary>
    public string DeviceBrushKey => _deviceVisual.AccentBrushKey;

    /// <summary>设备类型显示名（详情面板）。未指定时显示“自动”。</summary>
    public string DeviceTypeDisplay => DeviceTypeCatalog.DisplayName(Profile.DeviceType);

    public string Notes => Profile.Notes;

    /// <summary>分组名称。用于列表分组标题与详情面板。</summary>
    [ObservableProperty]
    private string _groupName = "未分组";

    /// <summary>分组完整路径（如「生产环境 / Windows / 应用服务器」）。详情面板展示。</summary>
    [ObservableProperty]
    private string _groupPath = "未分组";

    /// <summary>凭据名称。详情面板只显示名称，绝不显示密码。</summary>
    [ObservableProperty]
    private string _credentialName = "未指定";

    /// <summary>标签名称列表。列表中最多展示 3 个，超出以 +N 表示。</summary>
    [ObservableProperty]
    private IReadOnlyList<TagChip> _tags = [];

    /// <summary>超出展示上限的标签数量。</summary>
    [ObservableProperty]
    private int _overflowTagCount;

    [ObservableProperty]
    private bool _isFavorite = profile.Favorite;

    /// <summary>
    /// 该连接是否存在任意活动会话（含 Connecting / Failed 尚未移除）。
    /// 用于右键「连接 / 切换到会话 / 断开连接」的动作区分——只要有会话在跑，
    /// 首操作就应是聚焦既有会话而非新建。由页面 VM 按 SessionManager 快照统一写入。
    /// </summary>
    [ObservableProperty]
    private bool _hasActiveSession;

    /// <summary>
    /// 该连接是否存在「真正已连接」（State == Connected）的会话。
    /// 与 <see cref="HasActiveSession"/>（任意活动）语义区分：列表「最近连接」列
    /// 的蓝色“已连接”点只认本属性。由页面 VM 在会话集合变化时按
    /// SessionManager.HasConnectedSession 统一写入，不落库。
    /// </summary>
    [ObservableProperty]
    private bool _isConnected;

    /// <summary>
    /// 该连接是否有会话正处于 <c>Connecting</c>。
    /// 与 <see cref="HasActiveSession"/> 区分：后者把断开中 / 失败未清理也算「活动」，
    /// 拿它当「正在连接」会出现「已经关掉了却还显示连接中」的错误状态。
    /// </summary>
    [ObservableProperty]
    private bool _isConnecting;

    /// <summary>该连接是否有仍保留在活动集合中的失败会话。</summary>
    [ObservableProperty]
    private bool _isFailed;

    /// <summary>该连接是否需要显示加速状态图标（已部署 / 启动中 / 运行中 / 停止中 / 错误）。</summary>
    [ObservableProperty]
    private bool _hasAccelerationState;

    /// <summary>加速状态图标语义色资源键（Status.Success / Brand.Default / Status.Warning / Status.Danger / Status.Idle）。</summary>
    [ObservableProperty]
    private string _accelerationBrushKey = "Status.Idle";

    /// <summary>加速状态图标悬停提示。</summary>
    [ObservableProperty]
    private string _accelerationTooltip = string.Empty;

    /// <summary>是否为过渡态（启动 / 停止 / 部署），用于图标呼吸反馈与禁用重复点击。</summary>
    [ObservableProperty]
    private bool _isAccelerationTransitioning;

    partial void OnIsAccelerationTransitioningChanged(bool value)
        => OnPropertyChanged(nameof(CanToggleAcceleration));

    /// <summary>是否允许单击启停网络代理。</summary>
    public bool CanToggleAcceleration => !IsAccelerationTransitioning;

    /// <summary>本地网络代理当前是否正经由该主机运行。</summary>
    [ObservableProperty]
    private bool _isAccelerationRunning;

    /// <summary>当前设备是否为该主机的代理管理员（用于属性面板区分“管理用户”与“移除本设备”）。</summary>
    [ObservableProperty]
    private bool _isAccelerationAdmin = true;

    /// <summary>属性面板「网络代理」卡片的简短状态标签（如“正在运行”“远程在线 1/3”“已关闭”）。</summary>
    [ObservableProperty]
    private string _accelerationStatusTitle = string.Empty;

    /// <summary>属性面板「网络代理」卡片的摘要信息（端口、本地入口、帐户或在线成员）。</summary>
    [ObservableProperty]
    private string _accelerationSummaryText = string.Empty;

    /// <summary>强制通知绑定了 OneWay 开关的 UI 重新同步状态（防止启停失败时开关视觉偏移）。</summary>
    public void NotifyAccelerationToggleSynced() => OnPropertyChanged(nameof(IsAccelerationRunning));

    // ── Mac 高速画面（H.264 轻代理）显示属性（仅 VNC 非 VMware 连接）──

    public bool HasMacStreamDeployed =>
        Profile.Protocol == ProtocolType.Vnc && !Profile.Vmware.Enabled && Profile.Vnc.MacStream.IsDeployed;

    public bool IsMacStreamEnabled => HasMacStreamDeployed && Profile.Vnc.MacStream.Enabled;

    public string MacStreamStatusTitle => IsMacStreamEnabled ? "已启用 (H.264)" : "已暂停";

    public string MacStreamBrushKey => IsMacStreamEnabled ? "Status.Success" : "Status.Idle";

    public string MacStreamSummaryText
    {
        get
        {
            if (!HasMacStreamDeployed) return string.Empty;
            var ms = Profile.Vnc.MacStream;
            var q = ms.Quality switch
            {
                Core.MacStream.MacStreamQuality.Smooth => "标清流畅",
                Core.MacStream.MacStreamQuality.Retina => "超清原画",
                _ => "高清均衡",
            };
            return IsMacStreamEnabled
                ? $"硬件 H.264 · {q} · TCP {ms.StreamPort}"
                : $"当前走标准 VNC · 轻代理端口 TCP {ms.StreamPort}";
        }
    }

    public void RefreshMacStreamDisplay()
    {
        OnPropertyChanged(nameof(HasMacStreamDeployed));
        OnPropertyChanged(nameof(IsMacStreamEnabled));
        OnPropertyChanged(nameof(MacStreamStatusTitle));
        OnPropertyChanged(nameof(MacStreamBrushKey));
        OnPropertyChanged(nameof(MacStreamSummaryText));
    }

    /// <summary>多选模式下是否被勾选。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>「最近连接」视图下的日期分组名（今天 / 昨天 / 更早）。</summary>
    [ObservableProperty]
    private string _recentBucket = "更早";

    /// <summary>
    /// 在线探测状态（列表「状态」列）。与 <see cref="IsConnected"/>（存在活动会话）语义区分：
    /// 探测的是「现在能否连通主机」，有活动会话时无论探测结果如何都按在线呈现。
    /// </summary>
    [ObservableProperty]
    private PresenceState _presence = PresenceState.Unknown;

    /// <summary>最近一次探测完成的时间（tooltip 用）。null 表示从未探测。</summary>
    private DateTimeOffset? _lastProbedAt;

    /// <summary>最近一次探测完成时间；行对象重建时用来沿用上次结果。</summary>
    public DateTimeOffset? LastProbedAt => _lastProbedAt;

    partial void OnPresenceChanged(PresenceState value) => RaisePresenceDisplays();

    partial void OnIsConnectedChanged(bool value) => RaisePresenceDisplays();

    partial void OnIsConnectingChanged(bool value) => RaisePresenceDisplays();

    partial void OnIsFailedChanged(bool value) => RaisePresenceDisplays();

    partial void OnHasActiveSessionChanged(bool value)
        => OnPropertyChanged(nameof(QuickActionText));

    /// <summary>
    /// 行 / 详情主按钮文案：无活动会话 = 「连接」；有活动会话（含连接中）= 「打开会话」
    /// （点击走统一漏斗聚焦既有 Tab，不再二次发起连接）。
    /// </summary>
    public string QuickActionText => HasActiveSession ? "切换到会话" : "连接";

    /// <summary>
    /// 原始在线探测文字。列表统一展示使用 <see cref="ConnectionStatusDisplay"/>，
    /// 会话状态为空时才回退到此值。
    /// </summary>
    public string PresenceDisplay => Presence switch
    {
        PresenceState.Probing => "探测中",
        PresenceState.Online => "在线",
        PresenceState.Offline => "离线",
        _ => "—"
    };

    /// <summary>探测状态点 / 文字的颜色语义键。离线与未知均使用中性灰。</summary>
    public string PresenceBrushKey => Presence switch
    {
        PresenceState.Probing => "Status.Warning",
        PresenceState.Online => "Status.Success",
        _ => "Status.Idle"
    };

    /// <summary>
    /// 列表统一状态：会话实时状态优先，未启动会话时回退到主机在线探测。
    /// 已连接使用蓝色，与绿色「在线」明确区分。
    /// </summary>
    public string ConnectionStatusDisplay => IsConnected
        ? "已连接"
        : IsConnecting
            ? "连接中"
            : IsFailed
                ? "异常"
                : PresenceDisplay;

    /// <summary>
    /// 状态是否需要胶囊强调：只有会话相关状态（已连接 / 连接中 / 异常）用带底色胶囊，
    /// 在线 / 离线这类探测结果只画小圆点 + 文字，让需要注意的行一眼可见。
    /// </summary>
    public bool IsStatusEmphasized => IsConnected || IsConnecting || IsFailed;

    public string ConnectionStatusBrushKey => IsConnected
        ? "Status.Info"
        : IsConnecting
            ? "Status.Warning"
            : IsFailed
                ? "Status.Danger"
                : PresenceBrushKey;

    public string ConnectionStatusTooltip => IsConnected
        ? "存在已连接会话，双击或“切换到会话”可聚焦"
        : IsConnecting
            ? "会话正在建立连接"
            : IsFailed
                ? "最近的活动会话连接异常"
                : PresenceTooltip;

    /// <summary>状态列 tooltip：说明数据来自什么时候，避免把陈旧结果当实时。</summary>
    public string PresenceTooltip => Presence switch
    {
        PresenceState.Probing => "正在探测…",
        PresenceState.Online or PresenceState.Offline when _lastProbedAt is { } at
            => Jump is { } jump
                ? $"SSH 跳转主机“{jump.Name}”{(Presence == PresenceState.Online ? "可以访问" : "无法访问")}"
                  + $"（探测于 {DateTimeDisplay.Compact(at)}）\n目标计算机无法从本机直接检测。"
                : $"探测于 {DateTimeDisplay.Compact(at)}",
        _ => HasRoute && ProbeTarget is null ? "此连接无法从本机检测在线状态" : "尚未探测，点击工具条“探测”立即检查"
    };

    private void RaisePresenceDisplays()
    {
        OnPropertyChanged(nameof(PresenceDisplay));
        OnPropertyChanged(nameof(PresenceBrushKey));
        OnPropertyChanged(nameof(PresenceTooltip));
        OnPropertyChanged(nameof(ConnectionStatusDisplay));
        OnPropertyChanged(nameof(IsStatusEmphasized));
        OnPropertyChanged(nameof(ConnectionStatusBrushKey));
        OnPropertyChanged(nameof(ConnectionStatusTooltip));
    }

    /// <summary>标记进入探测中（发起批量探测前统一置位）。</summary>
    public void MarkProbing() => Presence = PresenceState.Probing;

    /// <summary>写入一次探测结果并记录探测时间。</summary>
    public void SetProbeResult(bool online) => SetProbeResult(online, DateTimeOffset.Now);

    /// <summary>
    /// 写入一次探测结果并保留原始探测时间。行对象重建（如首页随会话变化刷新）时复用上次结果，
    /// 提示里的「探测于」仍是真实探测时刻。
    /// </summary>
    public void SetProbeResult(bool online, DateTimeOffset probedAt)
    {
        _lastProbedAt = probedAt;
        Presence = online ? PresenceState.Online : PresenceState.Offline;
    }

    /// <summary>清空探测状态（关闭探测开关时）。</summary>
    public void ClearProbe()
    {
        _lastProbedAt = null;
        Presence = PresenceState.Unknown;
    }

    public DateTimeOffset? LastConnectedAt => Profile.LastConnectedAt;

    /// <summary>
    /// 会话连接成功后同步「最近连接时间」。时间只写数据库，行里缓存的 Profile 不会自己变，
    /// 不刷新的话列表 / 详情会一直显示「从未连接」，最近连接视图也看不到它。
    /// </summary>
    public void ApplyLastConnectedAt(DateTimeOffset? value)
    {
        Profile.LastConnectedAt = value;
        OnPropertyChanged(nameof(LastConnectedAt));
        OnPropertyChanged(nameof(LastConnectedDisplay));
        OnPropertyChanged(nameof(LastConnectedCompact));
    }

    /// <summary>最近连接：刚刚 / N 分钟前；更早则用统一紧凑时间。从未连接给占位。</summary>
    public string LastConnectedDisplay
        => Profile.LastConnectedAt is { } time ? DateTimeDisplay.RelativeRecent(time) : "从未连接";

    /// <summary>列表「最近连接」列用的超短时间（09-23 15:46），固定数字格式利于扫读。</summary>
    public string LastConnectedCompact
        => Profile.LastConnectedAt is { } time ? DateTimeDisplay.ShortDateTime(time) : "从未连接";

    /// <summary>详情面板快捷宫格的收藏切换文案。</summary>
    public string FavoriteToggleText => IsFavorite ? "取消收藏" : "收藏";

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteToggleText));

    /// <summary>创建时间等档案信息用绝对时间（统一格式）。</summary>
    public string CreatedAtDisplay => DateTimeDisplay.Absolute(Profile.CreatedAt);

    /// <summary>刷新那些依赖外部数据或时间的显示属性。</summary>
    public void RefreshComputed()
    {
        OnPropertyChanged(nameof(LastConnectedDisplay));
        OnPropertyChanged(nameof(HostDisplay));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Notes));
    }
}

/// <summary>标签展示单元。</summary>
public sealed record TagChip(string Name, string Color, string Icon = TagIconCatalog.DefaultKey);

/// <summary>
/// 详情面板迷你柱状图的一根柱子。
/// </summary>
/// <param name="Height">归一化高度，0~1。</param>
/// <param name="BrushKey">柱色语义键（成功 / 失败）。</param>
/// <param name="Tooltip">悬停提示：时间 + 时长。</param>
public sealed record SparkBar(double Height, string BrushKey, string Tooltip);
