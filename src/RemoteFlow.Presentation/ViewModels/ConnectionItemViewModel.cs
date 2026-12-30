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

    public string Name => Profile.Network.P2pTargetDeviceId is not null
        ? Core.P2p.P2pPeerDeduplicator.NormalizeDeviceName(Profile.Name)
        : Profile.Name;

    /// <summary>列表项的无障碍名称（读屏读出的就是它）。</summary>
    public override string ToString() => Name;

    public string Host => Profile.Host;

    /// <summary>端口（详情面板展示）。</summary>
    public string PortDisplay => Profile.Port.ToString();

    /// <summary>端口为协议默认值时不显示，减少列表噪音；直连设备展示纯净等宽 9 位识别码，不暴露无意义的 127.0.0.1。</summary>
    public string HostDisplay => IsLocalSelfDevice
        ? (Profile.Network.P2pTargetDeviceId is { } selfPid && selfPid != Guid.Empty
            ? Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(selfPid)
            : "未生成")
        : Profile.Network.P2pTargetDeviceId is { } pid
            ? (HasP2pCapabilities
                ? Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)
                : $"{Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)} · 待授权")
            : Profile.Port == ConnectionProfile.GetDefaultPort(Profile.Protocol)
                ? Profile.Host
                : $"{Profile.Host}:{Profile.Port}";

    /// <summary>用于一键复制的地址：直连设备复制 9 位设备识别码，常规主机复制 IP/域名。</summary>
    public string CopyableAddress => Profile.Network.P2pTargetDeviceId is { } pid && pid != Guid.Empty
        ? Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)
        : (IsLocalSelfDevice ? string.Empty : Profile.Host);

    /// <summary>通知直连目标 ID / 名称变化（自动重绑旧设备 ID 时同步刷新 UI）。</summary>
    public void NotifyP2pIdentityChanged()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DetailDeviceName));
        OnPropertyChanged(nameof(DeviceTypeDisplay));
        OnPropertyChanged(nameof(HostDisplay));
        OnPropertyChanged(nameof(HostColumnToolTip));
        OnPropertyChanged(nameof(NameColumnToolTip));
        OnPropertyChanged(nameof(CopyableAddress));
        OnPropertyChanged(nameof(P2pOnlineToolTip));
        OnPropertyChanged(nameof(P2pIconBrushKey));
        OnPropertyChanged(nameof(ProtocolName));
        OnPropertyChanged(nameof(ProtocolIconKey));
        OnPropertyChanged(nameof(ProtocolBrushKey));
        OnPropertyChanged(nameof(IsHighSpeedStream));
        OnPropertyChanged(nameof(DirectStatusLabel));
        OnPropertyChanged(nameof(DirectSummaryText));
        OnPropertyChanged(nameof(IsDirectPreferHighSpeed));
        OnPropertyChanged(nameof(CanToggleDirectHighSpeed));
        OnPropertyChanged(nameof(CanFallbackStandardRdp));
        OnPropertyChanged(nameof(CanFallbackStandardVnc));
        OnPropertyChanged(nameof(CanConnectMacStreamTunnel));
        OnPropertyChanged(nameof(CanConnectWinStreamTunnel));
        OnPropertyChanged(nameof(HasWinStreamJumpFallback));
        OnPropertyChanged(nameof(QuickActionText));
        OnPropertyChanged(nameof(DetailPrimaryActionText));
        OnPropertyChanged(nameof(HideRegularConnectionActions));
        OnPropertyChanged(nameof(SupportsFileTransfer));
        OnPropertyChanged(nameof(FileTransferHint));
        OnPropertyChanged(nameof(ShowStandaloneFileTransferAction));
        OnPropertyChanged(nameof(HasAgentVersionBadge));
        OnPropertyChanged(nameof(AgentVersionDisplay));
        OnPropertyChanged(nameof(IsAgentVersionOutdated));
        OnPropertyChanged(nameof(AgentVersionBrushKey));
        OnPropertyChanged(nameof(AgentVersionBorderBrushKey));
        OnPropertyChanged(nameof(AgentVersionToolTip));
        OnPropertyChanged(nameof(HasMacStreamManagement));
        OnPropertyChanged(nameof(CanToggleMacStreamEnabled));
        OnPropertyChanged(nameof(CanUnbindP2pTarget));
        OnPropertyChanged(nameof(MacStreamStatusTitle));
        OnPropertyChanged(nameof(MacStreamSummaryText));
        RaisePresenceDisplays();
    }

    /// <summary>是否为本机直连展示行（置顶于「直连设备」，仅用于直观查看本机在线状态与 9 位识别码，不可自环连接）。</summary>
    public bool IsLocalSelfDevice { get; init; }

    [ObservableProperty]
    private bool _isLocalSelfOnline;

    [ObservableProperty]
    private bool _isLocalSelfHighSpeedReady;

    [ObservableProperty]
    private string _localSelfStatusText = "离线";

    [ObservableProperty]
    private string _localSelfStatusBrushKey = "Status.Idle";

    [ObservableProperty]
    private string _localSelfSummaryText = string.Empty;

    [ObservableProperty]
    private string _localSelfToolTip = string.Empty;

    /// <summary>将本机 P2P 诊断快照同步到本机展示行。</summary>
    public void ApplyLocalSelfDiagnostics(Core.P2p.P2pDiagnosticSnapshot diag)
    {
        if (!string.IsNullOrWhiteSpace(diag.DeviceName))
        {
            Profile.Name = diag.DeviceName;
            Profile.Network.P2pTargetDeviceName = diag.DeviceName;
        }
        if (Guid.TryParse(diag.DeviceId, out var parsedId) && parsedId != Guid.Empty)
        {
            Profile.Network.P2pTargetDeviceId = parsedId;
        }

        var hasFast = diag.AllowedServices.Contains(Core.P2p.P2pServiceWhitelist.WinStream, StringComparer.OrdinalIgnoreCase)
            || diag.AllowedServices.Contains(Core.P2p.P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase);

        if (!diag.VaultReady)
        {
            IsLocalSelfOnline = false;
            IsLocalSelfHighSpeedReady = false;
            LocalSelfStatusText = "待解锁";
            LocalSelfStatusBrushKey = "Status.Warning";
            LocalSelfToolTip = "本机尚未登录云账号或未解锁保险库，暂未上报托管在线状态（点击查看诊断）";
        }
        else if (!diag.HostModeEnabled)
        {
            IsLocalSelfOnline = false;
            IsLocalSelfHighSpeedReady = false;
            LocalSelfStatusText = "仅主控";
            LocalSelfStatusBrushKey = "Status.Idle";
            LocalSelfToolTip = "本机未开启被控模式：可连接其他托管设备，但不接受他人连入（点击查看诊断）";
        }
        else if (!string.IsNullOrEmpty(diag.LastError))
        {
            IsLocalSelfOnline = false;
            IsLocalSelfHighSpeedReady = false;
            LocalSelfStatusText = "异常";
            LocalSelfStatusBrushKey = "Status.Danger";
            LocalSelfToolTip = $"本机托管上报异常：{diag.LastError}（点击查看诊断）";
        }
        else if (diag.IsHostModeRunning)
        {
            IsLocalSelfOnline = true;
            IsLocalSelfHighSpeedReady = hasFast;
            LocalSelfStatusText = "在线";
            LocalSelfStatusBrushKey = "Status.Success";
            var hb = diag.LastHeartbeatUtc is { } at ? $" · 心跳 {at.ToLocalTime():HH:mm:ss}" : string.Empty;
            LocalSelfToolTip = $"本机托管在线 · 识别码 {diag.DeviceCode} · NAT {diag.NatType}{hb}（本机不可连接自己，点击查看诊断）";
        }
        else
        {
            IsLocalSelfOnline = false;
            IsLocalSelfHighSpeedReady = false;
            LocalSelfStatusText = "离线";
            LocalSelfStatusBrushKey = "Status.Idle";
            LocalSelfToolTip = "本机托管服务正在初始化或离线（点击查看诊断）";
        }

        var servicesText = diag.AllowedServices.Count > 0
            ? string.Join(" / ", diag.AllowedServices).ToUpperInvariant()
            : "未开放服务";
        P2pAgentVersion = diag.AppVersion ?? string.Empty;
        P2pAgentMode = OperatingSystem.IsMacOS() ? "agent" : "client";
        P2pPlatform = OperatingSystem.IsMacOS() ? "macos" : "windows";
        P2pReportedDeviceName = !string.IsNullOrWhiteSpace(diag.DeviceName) ? diag.DeviceName : Environment.MachineName;
        P2pNatType = diag.NatType;
        P2pHasIpv6 = diag.HasIpv6;
        P2pCapabilitiesText = servicesText;
        var verPart = string.IsNullOrWhiteSpace(AgentVersionDisplay) ? string.Empty : $" · {AgentVersionDisplay}";
        LocalSelfSummaryText = diag.HostModeEnabled
            ? $"识别码 {diag.DeviceCode}{verPart} · NAT {diag.NatType} · 已开启被控（{servicesText}）· 本机不可自环连接"
            : $"识别码 {diag.DeviceCode}{verPart} · NAT {diag.NatType} · 仅主控模式（未开启被控）";
        if (diag.IsHostModeRunning)
        {
            var hb = diag.LastHeartbeatUtc is { } at ? $"{at.ToLocalTime():HH:mm:ss}" : "待同步";
            LocalSelfToolTip = string.Join("\n", new[]
            {
                $"{Name}（本机托管在线）",
                $"识别码：{diag.DeviceCode}",
                string.IsNullOrWhiteSpace(AgentVersionDisplay) ? null : $"客户端版本：{AgentVersionDisplay}",
                $"网络类型：{FormatNatLabel(diag.NatType)}{(diag.HasIpv6 ? " · IPv6 可用" : " · IPv4")}",
                $"开放服务：{servicesText}",
                $"最近心跳：{hb}",
                "说明：本机不可自环连接，单击“诊断”查看详情"
            }.Where(s => s is not null));
        }

        NotifyP2pIdentityChanged();
    }

    /// <summary>是否为 Windows 点对点高速直连设备（纯 WinStream，不走标准 RDP、无需 RDP 凭据）。</summary>
    public bool IsWindowsDirectConnection =>
        !IsLocalSelfDevice && IsP2pConnection && Profile.Protocol == ProtocolType.Rdp && !Profile.Vmware.Enabled;

    /// <summary>隐藏常规主机的编辑 / 测试 / 凭据区块（Windows 直连设备与本机展示行均无常规 IP/凭据编辑语义）。</summary>
    public bool HideRegularConnectionActions => IsWindowsDirectConnection || IsLocalSelfDevice;

    /// <summary>
    /// 常规动作行隐藏但仍支持文件传输（如 Windows 点对点直连）时，在详情面板单独展示「独立文件传输」按钮。
    /// </summary>
    public bool ShowStandaloneFileTransferAction => HideRegularConnectionActions && SupportsFileTransfer;

    /// <summary>是否允许收藏（本机展示行与未保存的临时发现设备不显示收藏星标）。</summary>
    public bool CanFavorite => !IsLocalSelfDevice && !IsTransientP2pPeer;

    /// <summary>是否允许从自动发现保存为持久连接（本机展示行不可保存）。</summary>
    public bool CanSaveTransientP2p => IsTransientP2pPeer && !IsLocalSelfDevice;

    /// <summary>是否允许解除当前已保存连接的托管设备绑定（仅已落库且绑定了 P2pTargetDeviceId 的非本机行可见）。</summary>
    public bool CanUnbindP2pTarget => !IsLocalSelfDevice && !IsTransientP2pPeer && Profile.Network.P2pTargetDeviceId is not null;

    /// <summary>是否为已部署并启用高速画面的 Mac 托管设备（涵盖 P2P、局域网与 SSH 跳转隧道）。</summary>
    public bool IsMacManagedConnection =>
        !IsLocalSelfDevice
        && Profile.Protocol == ProtocolType.Vnc
        && !Profile.Vmware.Enabled
        && Profile.Vnc.MacStream is { Enabled: true, IsDeployed: true };

    /// <summary>是否为 Mac 点对点托管设备（归属「托管设备」，保留自动优选与随时回退标准 VNC 的能力）。</summary>
    public bool IsMacDirectConnection =>
        !IsLocalSelfDevice && IsP2pConnection && Profile.Protocol == ProtocolType.Vnc && !Profile.Vmware.Enabled;

    /// <summary>是否同时具备 P2P 与局域网/SSH 隧道能力（右键及详情提供「以 SSH 隧道连接」显式入口）。</summary>
    public bool CanConnectMacStreamTunnel =>
        IsMacManagedConnection
        && IsP2pConnection
        && !string.IsNullOrWhiteSpace(Profile.Host)
        && !Profile.Host.Trim().Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        && !Profile.Host.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否支持以 Windows 高速画面（TCP 15910 + E2EE，经局域网或 SSH 跳转主机）连接：
    /// 涵盖已填内网 IP 的 Windows 托管设备以及「所有设备」里的常规 Windows RDP 主机。
    /// </summary>
    public bool CanConnectWinStreamTunnel =>
        !IsLocalSelfDevice
        && Profile.Protocol == ProtocolType.Rdp
        && !Profile.Vmware.Enabled
        && !string.IsNullOrWhiteSpace(Profile.Host)
        && !Profile.Host.Trim().Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        && !Profile.Host.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase)
        && !Profile.Host.Trim().Equals("::1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Windows 托管设备是否已配置 SSH 跳转高速隧道回退（P2P 离线或受限时自动切入）。</summary>
    public bool HasWinStreamJumpFallback =>
        IsWindowsDirectConnection
        && CanConnectWinStreamTunnel
        && Profile.Network.JumpConnectionId is not null;

    /// <summary>规范化协议简称：托管设备（Windows / Mac / 本机）统一展示为「托管」，常规主机展示 RDP / SSH / VNC。</summary>
    public string ProtocolName => (IsLocalSelfDevice || IsWindowsDirectConnection || IsMacDirectConnection || IsMacManagedConnection)
        ? "托管"
        : Profile.Protocol switch
        {
            ProtocolType.Rdp => "RDP",
            ProtocolType.Ssh => "SSH",
            _ => "VNC"
        };

    /// <summary>当前连接是否启用了硬件高速画面直连（Windows WinStream 或 Mac MacStream 统一标志）。</summary>
    public bool IsHighSpeedStream => IsLocalSelfDevice
        ? IsLocalSelfHighSpeedReady
        : (IsWindowsDirectConnection || IsMacStreamEnabled);

    /// <summary>Windows 托管设备独立于标准 RDP，不再提供 127.0.0.1 RDP 回退（用户常规 RDP 独立管理）。</summary>
    public bool CanFallbackStandardRdp => false;

    /// <summary>是否支持一键回退标准 VNC（Mac 托管设备或已启用 MacStream 的 VNC 设备）。</summary>
    public bool CanFallbackStandardVnc =>
        !IsLocalSelfDevice && Profile.Protocol == ProtocolType.Vnc && !Profile.Vmware.Enabled && (IsMacStreamEnabled || IsP2pConnection);

    /// <summary>详情面板「托管通道」卡片高速开关：Windows 托管设备恒为高速串流，无需切换回 RDP。</summary>
    public bool CanToggleDirectHighSpeed => false;

    /// <summary>详情面板「托管通道」卡片默认高速画面开关状态。</summary>
    public bool IsDirectPreferHighSpeed => IsWindowsDirectConnection;

    /// <summary>详情面板「托管通道」卡片状态简短文案。</summary>
    public string DirectStatusLabel => IsLocalSelfDevice
        ? LocalSelfStatusText
        : IsP2pOnline
            ? (HasP2pCapabilities ? "在线" : "待授权")
            : (CanConnectMacStreamTunnel || HasWinStreamJumpFallback ? "SSH 隧道可用" : "离线");

    /// <summary>详情面板「托管通道」卡片摘要说明。</summary>
    public string DirectSummaryText
    {
        get
        {
            if (IsLocalSelfDevice) return LocalSelfSummaryText;
            if (!IsP2pConnection) return string.Empty;
            var code = Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(Profile.Network.P2pTargetDeviceId!.Value);
            var verPart = HasAgentVersionBadge ? $" · 代理 {AgentVersionDisplay}" : string.Empty;
            if (IsWindowsDirectConnection)
            {
                return HasWinStreamJumpFallback
                    ? $"识别码 {code}{verPart} · 自动优选 P2P 直连，离线或受限时自动切入 SSH 高速隧道（{Profile.Host}）"
                    : $"识别码 {code}{verPart} · 端到端加密托管串流（60 FPS / 游戏鼠标），免账密直进桌面";
            }
            if (CanConnectMacStreamTunnel)
            {
                return $"识别码 {code}{verPart} · 自动优选 P2P 直连，离线或未登录时无感回落至 SSH 隧道 / 内网高速通道";
            }
            if (Profile.Protocol == ProtocolType.Vnc)
            {
                return $"识别码 {code}{verPart} · Mac 跨网托管串流，支持随时回退标准 VNC";
            }
            return $"识别码 {code}{verPart} · 端到端加密 P2P 跨网托管连接";
        }
    }

    // Segoe Fluent Icons：与 Icons.xaml 的 Icon.Rdp/Ssh/Vnc 一致。
    public string ProtocolIcon => Profile.Protocol switch
    {
        ProtocolType.Rdp => "\uE7F4",
        ProtocolType.Ssh => "\uE756",
        _ => "\uE7F8"
    };

    /// <summary>
    /// 该连接能否做独立文件传输（不建立远程会话）：支持 P2P 加密直传（含 Windows / Mac 点对点直连与托管设备）、
    /// SSH (SFTP) 以及 RDP (SMB / SFTP)；仅本机展示行与未启用 P2P 的纯 VNC 不可用。
    /// </summary>
    public bool SupportsFileTransfer => !IsLocalSelfDevice && Profile.FileTransfer.ResolveChannel(Profile) is not null;

    /// <summary>「文件传输」菜单项 / 按钮的悬停说明。</summary>
    public string FileTransferHint
    {
        get
        {
            if (IsLocalSelfDevice)
                return "当前为本机设备";
            return Profile.FileTransfer.ResolveChannel(Profile) switch
            {
                FileTransferChannel.P2pFile => "打开独立文件传输（P2P 加密直传，不开启远程桌面）",
                FileTransferChannel.Sftp => "打开文件传输窗口（SFTP，不建立远程会话）",
                FileTransferChannel.Smb => "打开文件传输窗口（SMB 管理共享，不建立远程会话）",
                _ => "纯 VNC 连接不支持文件传输（启用 P2P 托管后支持独立加密直传）",
            };
        }
    }

    public string ProtocolIconKey => (IsLocalSelfDevice || IsWindowsDirectConnection || IsMacDirectConnection || IsMacManagedConnection)
        ? "ResourceIcon.Direct"
        : Profile.Protocol switch
        {
            ProtocolType.Rdp => "ProtocolIcon.Rdp",
            ProtocolType.Ssh => "ProtocolIcon.Ssh",
            _ => "ProtocolIcon.Vnc"
        };

    public string ProtocolBrushKey => IsLocalSelfDevice
        ? LocalSelfStatusBrushKey
        : (IsWindowsDirectConnection || IsMacDirectConnection || IsMacManagedConnection)
            ? "Status.Success"
            : Profile.Protocol switch
            {
                ProtocolType.Rdp => "Protocol.Rdp",
                ProtocolType.Ssh => "Protocol.Ssh",
                _ => "Protocol.Vnc"
            };

    // ── 设备主图标（正式多色矢量套系）：显式指定设备类型时用对应资源键；
    //    未指定（Unknown）时优先根据托管平台 / Mac 轻代理动态识别为 Apple / Windows 图标，最后再按协议推断。 ──
    private DeviceTypeInfo ResolveDeviceVisual()
    {
        if (Profile.DeviceType != DeviceType.Unknown && DeviceTypeCatalog.Resolve(Profile.DeviceType) is { } explicitInfo)
            return explicitInfo;
        if (P2pPlatform.Equals("macos", StringComparison.OrdinalIgnoreCase)
            || IsMacAgentPeer
            || IsMacDirectConnection
            || IsMacManagedConnection)
        {
            return DeviceTypeCatalog.Resolve(DeviceType.Mac)!;
        }
        if (P2pPlatform.Equals("windows", StringComparison.OrdinalIgnoreCase)
            || IsWindowsDirectConnection)
        {
            return DeviceTypeCatalog.Resolve(DeviceType.WindowsPc)!;
        }
        return DeviceTypeCatalog.InferFromProtocol(Profile.Protocol);
    }

    /// <summary>设备类型矢量图标资源键。列表 / 详情 / 首页共用。</summary>
    public string DeviceIconKey => ResolveDeviceVisual().IconResourceKey;

    /// <summary>设备类型配色资源键。列表 / 详情 / 首页共用。</summary>
    public string DeviceBrushKey => ResolveDeviceVisual().AccentBrushKey;

    /// <summary>详情面板展示的真实设备名称：托管设备优先显示对端实时上报的计算机名，避免与自定义别名或旧记录混淆。</summary>
    public string DetailDeviceName
    {
        get
        {
            var reported = Core.P2p.P2pPeerDeduplicator.NormalizeDeviceName(P2pReportedDeviceName);
            if (!string.IsNullOrWhiteSpace(reported)) return reported;
            var target = Core.P2p.P2pPeerDeduplicator.NormalizeDeviceName(Profile.Network.P2pTargetDeviceName);
            if (!string.IsNullOrWhiteSpace(target)) return target;
            return Name;
        }
    }

    /// <summary>设备类型显示名（详情面板与悬停提示）：结合手动指定类型、在线平台与托管模式给出规范中文类型。</summary>
    public string DeviceTypeDisplay
    {
        get
        {
            var baseType = Profile.DeviceType != DeviceType.Unknown
                ? DeviceTypeCatalog.DisplayName(Profile.DeviceType)
                : P2pPlatform.Equals("macos", StringComparison.OrdinalIgnoreCase) || IsMacAgentPeer
                    ? "macOS 设备"
                    : P2pPlatform.Equals("windows", StringComparison.OrdinalIgnoreCase) || IsWindowsDirectConnection
                        ? "Windows 计算机"
                        : ResolveDeviceVisual().Name;

            if (IsP2pConnection)
            {
                if (IsMacAgentPeer) return $"{baseType}（轻代理）";
                if (P2pPlatform.Equals("windows", StringComparison.OrdinalIgnoreCase) || IsWindowsDirectConnection)
                    return $"{baseType}（托管客户端）";
            }
            return baseType;
        }
    }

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

    /// <summary>是否为同账号在线发现、尚未持久化到数据库的 P2P 临时主机行。</summary>
    public bool IsTransientP2pPeer { get; init; }

    /// <summary>绑定的 P2P 目标设备当前是否在线（由工作台 P2P 在线列表同步刷新）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(P2pIconBrushKey))]
    [NotifyPropertyChangedFor(nameof(DirectStatusLabel))]
    [NotifyPropertyChangedFor(nameof(DirectSummaryText))]
    [NotifyPropertyChangedFor(nameof(HasAgentVersionBadge))]
    [NotifyPropertyChangedFor(nameof(AgentVersionToolTip))]
    private bool _isP2pOnline;

    partial void OnIsP2pOnlineChanged(bool value) => RaisePresenceDisplays();

    /// <summary>对端上报的在线代理 / 客户端版本号（如 Mac 轻代理 <c>0.2.0-r41</c>、Windows 主机 <c>0.52.2-rc.31</c>）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAgentVersionBadge))]
    [NotifyPropertyChangedFor(nameof(AgentVersionDisplay))]
    [NotifyPropertyChangedFor(nameof(IsAgentVersionOutdated))]
    [NotifyPropertyChangedFor(nameof(AgentVersionBrushKey))]
    [NotifyPropertyChangedFor(nameof(AgentVersionBorderBrushKey))]
    [NotifyPropertyChangedFor(nameof(AgentVersionToolTip))]
    [NotifyPropertyChangedFor(nameof(DirectSummaryText))]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private string _p2pAgentVersion = string.Empty;

    /// <summary>对端上报的运行形态（<c>agent</c> 表示独立轻代理，<c>client</c> 表示桌面客户端）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAgentVersionOutdated))]
    [NotifyPropertyChangedFor(nameof(AgentVersionBrushKey))]
    [NotifyPropertyChangedFor(nameof(AgentVersionBorderBrushKey))]
    [NotifyPropertyChangedFor(nameof(AgentVersionToolTip))]
    [NotifyPropertyChangedFor(nameof(DeviceTypeDisplay))]
    [NotifyPropertyChangedFor(nameof(DeviceIconKey))]
    [NotifyPropertyChangedFor(nameof(DeviceBrushKey))]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(NameColumnToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private string _p2pAgentMode = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceTypeDisplay))]
    [NotifyPropertyChangedFor(nameof(DeviceIconKey))]
    [NotifyPropertyChangedFor(nameof(DeviceBrushKey))]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(NameColumnToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private string _p2pPlatform = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailDeviceName))]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(NameColumnToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private string _p2pReportedDeviceName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private Core.P2p.P2pNatType _p2pNatType = Core.P2p.P2pNatType.Unknown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private bool _p2pHasIpv6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(HostColumnToolTip))]
    private string _p2pCapabilitiesText = string.Empty;

    /// <summary>是否在详情面板显示在线代理版本徽章。</summary>
    public bool HasAgentVersionBadge =>
        !string.IsNullOrWhiteSpace(P2pAgentVersion) && (IsLocalSelfDevice || IsP2pOnline);

    /// <summary>规范化代理版本展示文案（带前缀 v，如 <c>v0.2.0-r41</c>）。</summary>
    public string AgentVersionDisplay
    {
        get
        {
            var raw = P2pAgentVersion?.Trim();
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            return raw.StartsWith('v') || raw.StartsWith('V') ? raw : $"v{raw}";
        }
    }

    private bool IsMacAgentPeer =>
        string.Equals(P2pAgentMode, "agent", StringComparison.OrdinalIgnoreCase)
        || (!IsLocalSelfDevice && (IsMacDirectConnection || IsMacManagedConnection));

    /// <summary>Mac 轻代理版本是否落后于当前客户端内置最新版本。</summary>
    public bool IsAgentVersionOutdated =>
        HasAgentVersionBadge
        && IsMacAgentPeer
        && Core.MacStream.MacStreamProtocol.IsAgentBuildOutdated(P2pAgentVersion);

    public string AgentVersionBrushKey => IsAgentVersionOutdated ? "Status.Warning" : "Text.Secondary";

    public string AgentVersionBorderBrushKey => IsAgentVersionOutdated ? "Status.Warning" : "Stroke.Subtle";

    public string AgentVersionToolTip
    {
        get
        {
            if (!HasAgentVersionBadge) return string.Empty;
            if (IsMacAgentPeer)
            {
                return IsAgentVersionOutdated
                    ? $"Mac 轻代理版本 {AgentVersionDisplay}（当前最新 v{Core.MacStream.MacStreamProtocol.CurrentAgentBuild}，建议更新）"
                    : $"Mac 轻代理版本 {AgentVersionDisplay}（已是最新）";
            }
            return IsLocalSelfDevice
                ? $"本机 RemoteFlow 客户端版本 {AgentVersionDisplay}"
                : $"对端托管代理版本 {AgentVersionDisplay}";
        }
    }

    /// <summary>主机/识别码列悬停提示：托管设备展示完整代理版本与网络详情，常规主机展示地址。</summary>
    public string HostColumnToolTip => IsP2pConnection ? P2pOnlineToolTip : HostDisplay;

    /// <summary>名称列悬停提示：托管设备展示完整代理版本与网络详情，常规主机展示设备名。</summary>
    public string NameColumnToolTip => IsP2pConnection ? P2pOnlineToolTip : Name;

    private static string FormatNatLabel(Core.P2p.P2pNatType nat) => nat switch
    {
        Core.P2p.P2pNatType.OpenInternet => "公网直通",
        Core.P2p.P2pNatType.FullCone => "完全锥型 NAT",
        Core.P2p.P2pNatType.RestrictedCone => "受限锥型 NAT",
        Core.P2p.P2pNatType.PortRestrictedCone => "端口受限锥型 NAT",
        Core.P2p.P2pNatType.Symmetric => "对称型 NAT",
        Core.P2p.P2pNatType.UdpBlocked => "UDP 受限",
        _ => "未知",
    };

    private string BuildOnlinePeerDetailToolTip()
    {
        var lines = new List<string>();
        var status = !HasP2pCapabilities ? "已上线 · 待授权" : "在线";
        lines.Add($"{Name}（{status}）");
        if (!string.IsNullOrWhiteSpace(DetailDeviceName))
            lines.Add($"设备名称：{DetailDeviceName}");
        if (!string.IsNullOrWhiteSpace(DeviceTypeDisplay))
            lines.Add($"设备类型：{DeviceTypeDisplay}");
        if (Profile.Network.P2pTargetDeviceId is { } pid && pid != Guid.Empty)
            lines.Add($"识别码：{Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)}");
        if (HasAgentVersionBadge)
        {
            var verNote = IsMacAgentPeer
                ? (IsAgentVersionOutdated ? $"（最新 v{Core.MacStream.MacStreamProtocol.CurrentAgentBuild}，建议更新）" : "（已是最新）")
                : string.Empty;
            lines.Add($"代理版本：{AgentVersionDisplay}{verNote}");
        }
        if (P2pNatType != Core.P2p.P2pNatType.Unknown || P2pHasIpv6)
            lines.Add($"网络类型：{FormatNatLabel(P2pNatType)}{(P2pHasIpv6 ? " · IPv6 可用" : " · IPv4")}");
        if (!string.IsNullOrWhiteSpace(P2pCapabilitiesText))
            lines.Add($"开放服务：{P2pCapabilitiesText}");

        if (!HasP2pCapabilities)
            lines.Add("提示：对端尚未勾选可被控服务，请在对方“设置 → P2P 直连”中启用");
        else if (IsP2pWinStreamReady)
            lines.Add("连接方式：双击默认高速画面直连（60 FPS / 游戏鼠标）");
        else if (CanConnectMacStreamTunnel)
            lines.Add($"连接方式：自动优选 P2P 直连，不可达时回落 SSH 隧道（{Profile.Host}）");
        else
            lines.Add("连接方式：端到端加密 P2P 跨网直连");

        return string.Join("\n", lines);
    }

    /// <summary>绑定的 P2P 目标设备是否已开放 Windows 高速画面能力。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(HostDisplay))]
    private bool _isP2pWinStreamReady;

    /// <summary>自动发现的直连设备是否至少开放了一项远程服务（用于阻止盲连未开放服务的设备）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostDisplay))]
    [NotifyPropertyChangedFor(nameof(P2pOnlineToolTip))]
    [NotifyPropertyChangedFor(nameof(P2pIconBrushKey))]
    [NotifyPropertyChangedFor(nameof(DirectStatusLabel))]
    private bool _hasP2pCapabilities = true;

    partial void OnHasP2pCapabilitiesChanged(bool value) => RaisePresenceDisplays();

    public bool IsP2pConnection => IsLocalSelfDevice || Profile.Network.P2pTargetDeviceId is not null;

    /// <summary>
    /// 双击/点击连接后、会话 Tab 正式建出前的过渡期（如 P2P 打洞 / STUN / 信令协商 1.5~4s），
    /// 0ms 立即点亮「连接中」胶囊与「正在连接…」按钮，避免用户误以为点击无响应。
    /// </summary>
    [ObservableProperty]
    private bool _isOpeningConnection;

    partial void OnIsOpeningConnectionChanged(bool value)
    {
        OnPropertyChanged(nameof(QuickActionText));
        OnPropertyChanged(nameof(DetailPrimaryActionText));
        OnPropertyChanged(nameof(HideRegularConnectionActions));
        OnPropertyChanged(nameof(SupportsFileTransfer));
        OnPropertyChanged(nameof(FileTransferHint));
        OnPropertyChanged(nameof(ShowStandaloneFileTransferAction));
        OnPropertyChanged(nameof(HasAgentVersionBadge));
        OnPropertyChanged(nameof(AgentVersionDisplay));
        OnPropertyChanged(nameof(IsAgentVersionOutdated));
        OnPropertyChanged(nameof(AgentVersionBrushKey));
        OnPropertyChanged(nameof(AgentVersionBorderBrushKey));
        OnPropertyChanged(nameof(AgentVersionToolTip));
        OnPropertyChanged(nameof(HasMacStreamManagement));
        OnPropertyChanged(nameof(CanToggleMacStreamEnabled));
        OnPropertyChanged(nameof(CanUnbindP2pTarget));
        OnPropertyChanged(nameof(MacStreamStatusTitle));
        OnPropertyChanged(nameof(MacStreamSummaryText));
        RaisePresenceDisplays();
    }

    /// <summary>设备图标右下角 Fluent 2 状态角标是否可见（活动会话 / 正在建立连接 / 直连在线 / 本机在线或告警）。</summary>
    public bool ShowAvatarPresenceDot => IsLocalSelfDevice
        ? (IsLocalSelfOnline || LocalSelfStatusBrushKey is "Status.Warning" or "Status.Danger")
        : (HasActiveSession || IsOpeningConnection || (IsP2pConnection && IsP2pOnline));

    /// <summary>设备图标右下角 Fluent 2 状态角标颜色（已连接蓝 / 异常红 / 连接中琥珀 / 直连在线绿 / 待授权琥珀）。</summary>
    public string AvatarPresenceBrushKey => IsLocalSelfDevice
        ? LocalSelfStatusBrushKey
        : IsConnected
            ? "Status.Info"
            : IsFailed
                ? "Status.Danger"
                : (IsConnecting || IsOpeningConnection)
                    ? "Status.Warning"
                    : (IsP2pConnection && IsP2pOnline)
                        ? (HasP2pCapabilities ? "Status.Success" : "Status.Warning")
                        : "Status.Warning";

    /// <summary>P2P 状态图标配色：在线为绿色，待开放服务为琥珀色，离线为次级灰。</summary>
    public string P2pIconBrushKey => IsLocalSelfDevice
        ? LocalSelfStatusBrushKey
        : IsP2pOnline
            ? (HasP2pCapabilities ? "Status.Success" : "Status.Warning")
            : "Text.Tertiary";

    public string P2pOnlineToolTip => IsLocalSelfDevice
        ? LocalSelfToolTip
        : IsP2pOnline
            ? BuildOnlinePeerDetailToolTip()
            : (CanConnectMacStreamTunnel || HasWinStreamJumpFallback)
            ? $"P2P 暂未在线（连接时将自动切换至 SSH 高速隧道：{Profile.Host}）"
            : "已绑定托管设备（对端暂未上线）";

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

    /// <summary>是否展示 Mac 高速画面完整管理能力（涵盖 SSH 部署的轻代理与 P2P 在线发现的 Mac 轻代理）。</summary>
    public bool HasMacStreamManagement =>
        !IsLocalSelfDevice
        && Profile.Protocol == ProtocolType.Vnc
        && !Profile.Vmware.Enabled
        && (Profile.Vnc.MacStream.IsDeployed || IsMacDirectConnection);

    /// <summary>是否允许在详情卡片直接切换「默认启用高速画面」开关（仅本地已部署 TLS/SSH 隧道凭据时有切换意义）。</summary>
    public bool CanToggleMacStreamEnabled => HasMacStreamDeployed;

    public bool IsMacStreamEnabled =>
        Profile.Protocol == ProtocolType.Vnc
        && !Profile.Vmware.Enabled
        && (Profile.Vnc.MacStream.Enabled || IsMacDirectConnection)
        && (HasMacStreamDeployed || IsP2pConnection);

    public string MacStreamStatusTitle => !IsMacStreamEnabled
        ? "已停用"
        : (IsP2pConnection
            ? (IsP2pOnline ? "在线 · P2P" : (HasMacStreamDeployed ? "已启用 · 隧道" : "P2P 离线"))
            : "已启用 · 隧道");

    public string MacStreamBrushKey => IsMacStreamEnabled
        ? (!IsP2pConnection || IsP2pOnline || HasMacStreamDeployed ? "Status.Success" : "Status.Idle")
        : "Status.Idle";

    public string MacStreamSummaryText
    {
        get
        {
            if (!HasMacStreamManagement) return string.Empty;
            var ms = Profile.Vnc.MacStream;
            var q = ms.Quality switch
            {
                Core.MacStream.MacStreamQuality.Smooth => "流畅",
                Core.MacStream.MacStreamQuality.Retina => "超清",
                _ => "均衡",
            };
            if (!HasMacStreamDeployed)
            {
                var ver = HasAgentVersionBadge ? $" · {AgentVersionDisplay}" : string.Empty;
                var sshHint = ms.LinkedSshProfileId is { } sid && sid != Core.MacStream.MacStreamOptions.UnlinkedSshId
                    ? "已关联管理 SSH"
                    : "可在右键关联 SSH 以远程更新，或导出脱机脚本";
                return $"对等直连轻代理{ver} · {q} · {sshHint}";
            }
            return IsMacStreamEnabled
                ? $"H.264 / HEVC · {q} · TCP {ms.StreamPort}"
                : $"标准 VNC · 端口 TCP {ms.StreamPort}";
        }
    }

    public void RefreshMacStreamDisplay()
    {
        OnPropertyChanged(nameof(HasMacStreamDeployed));
        OnPropertyChanged(nameof(HasMacStreamManagement));
        OnPropertyChanged(nameof(CanToggleMacStreamEnabled));
        OnPropertyChanged(nameof(IsMacStreamEnabled));
        OnPropertyChanged(nameof(IsHighSpeedStream));
        OnPropertyChanged(nameof(CanFallbackStandardVnc));
        OnPropertyChanged(nameof(MacStreamStatusTitle));
        OnPropertyChanged(nameof(MacStreamBrushKey));
        OnPropertyChanged(nameof(MacStreamSummaryText));
        OnPropertyChanged(nameof(DeviceIconKey));
        OnPropertyChanged(nameof(DeviceBrushKey));
        OnPropertyChanged(nameof(DeviceTypeDisplay));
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
    {
        OnPropertyChanged(nameof(QuickActionText));
        OnPropertyChanged(nameof(DetailPrimaryActionText));
        OnPropertyChanged(nameof(HideRegularConnectionActions));
        OnPropertyChanged(nameof(SupportsFileTransfer));
        OnPropertyChanged(nameof(FileTransferHint));
        OnPropertyChanged(nameof(ShowStandaloneFileTransferAction));
        OnPropertyChanged(nameof(ShowAvatarPresenceDot));
        OnPropertyChanged(nameof(AvatarPresenceBrushKey));
    }

    /// <summary>
    /// 行快捷按钮文案：本机 = 「诊断」；有活动会话 = 「切换到会话」；其余 = 「连接」。
    /// （建连过渡态已由状态列「连接中」胶囊清晰表达，按钮不再重复显示「正在连接…」。）
    /// </summary>
    public string QuickActionText => IsLocalSelfDevice
        ? "诊断"
        : HasActiveSession
            ? "切换到会话"
            : "连接";

    /// <summary>右侧详情面板主按钮文案（本机行清晰提示为「查看本机托管诊断」）。</summary>
    public string DetailPrimaryActionText => IsLocalSelfDevice ? "查看本机托管诊断" : QuickActionText;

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
    /// 列表统一状态：本机展示本机在线态；其他设备会话实时状态优先（含 0ms 连接中反馈），
    /// 未启动会话时直连设备按 P2P 实时在线态展示，常规主机回退到在线探测。
    /// </summary>
    public string ConnectionStatusDisplay => IsLocalSelfDevice
        ? LocalSelfStatusText
        : IsConnected
            ? "已连接"
            : (IsConnecting || IsOpeningConnection)
                ? "连接中"
                : IsFailed
                    ? "异常"
                    : IsP2pConnection
                        ? DirectStatusLabel
                        : PresenceDisplay;

    /// <summary>
    /// 状态是否需要胶囊强调：会话相关状态（已连接 / 连接中 / 异常）或本机告警态用带底色胶囊，
    /// 在线 / 离线这类常态只画小圆点 + 文字，让需要注意的行一眼可见。
    /// </summary>
    public bool IsStatusEmphasized => IsLocalSelfDevice
        ? LocalSelfStatusBrushKey is "Status.Warning" or "Status.Danger"
        : (IsConnected || IsConnecting || IsOpeningConnection || IsFailed);

    public string ConnectionStatusBrushKey => IsLocalSelfDevice
        ? LocalSelfStatusBrushKey
        : IsConnected
            ? "Status.Info"
            : (IsConnecting || IsOpeningConnection)
                ? "Status.Warning"
                : IsFailed
                    ? "Status.Danger"
                    : IsP2pConnection
                        ? (IsP2pOnline ? (HasP2pCapabilities ? "Status.Success" : "Status.Warning") : "Status.Idle")
                        : PresenceBrushKey;

    public string ConnectionStatusTooltip => IsLocalSelfDevice
        ? LocalSelfToolTip
        : IsConnected
            ? (IsP2pConnection && IsP2pOnline ? $"存在已连接会话，双击或“切换到会话”可聚焦\n{BuildOnlinePeerDetailToolTip()}" : "存在已连接会话，双击或“切换到会话”可聚焦")
            : (IsConnecting || IsOpeningConnection)
                ? "正在建立连接，请稍候…"
                : IsFailed
                    ? "最近的活动会话连接异常"
                    : IsP2pConnection
                        ? P2pOnlineToolTip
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
        OnPropertyChanged(nameof(ShowAvatarPresenceDot));
        OnPropertyChanged(nameof(AvatarPresenceBrushKey));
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
