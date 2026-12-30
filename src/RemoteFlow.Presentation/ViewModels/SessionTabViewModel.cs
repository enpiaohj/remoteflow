using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>
/// 单个远程会话 Tab。
/// <para>
/// 负责把协议层的连接状态翻译成用户可读的界面状态。
/// 断线时在会话内部显示轻量状态层并提供「重新连接」，
/// 而不是弹出模态错误框打断用户（产品设计文档 §7.9）。
/// </para>
/// </summary>
public sealed partial class SessionTabViewModel : WorkspaceTabViewModel, IDisposable
{
    private readonly Func<Guid, Task> _closeCallback;
    private readonly Func<ConnectionProfile, Task> _reconnectCallback;

    /// <summary>在工作区为该主机开一个独立的文件传输 Tab（主视图模型提供；测试 / 不支持的平台为 null）。</summary>
    private readonly Action<ConnectionProfile>? _openFileTransferTab;

    /// <summary>会话时长走秒刷新；仅在已连接（含自动重连期间）运行，空闲不打扰。</summary>
    private readonly IUiTimer _durationTimer;

    private readonly IUiDispatcher _ui;

    /// <summary>首次进入 Connected 的时刻（UTC）。自动重连不重置，UI 刷新不重置。</summary>
    private DateTime? _connectedAtUtc;

    public SessionTabViewModel(
        IRemoteSession session,
        Func<Guid, Task> closeCallback,
        Func<ConnectionProfile, Task> reconnectCallback,
        IUiDispatcher uiDispatcher,
        IUiTimerFactory timerFactory,
        IDialogService? dialogs = null,
        ILogger? logger = null,
        Action<ConnectionProfile>? openFileTransferTab = null,
        string? account = null,
        Func<ConnectionProfile, Task>? openPowerShell = null,
        Func<SessionTabViewModel, Task>? enableRemoting = null,
        string? route = null,
        (string Host, int Port, string? ViaLabel)? probeTarget = null)
    {
        Session = session;
        _initialRouteDescription = route;
        _openPowerShell = openPowerShell;
        _enableRemoting = enableRemoting;
        AccountDisplay = string.IsNullOrWhiteSpace(account) ? "未提供账号" : account;
        _closeCallback = closeCallback;
        _reconnectCallback = reconnectCallback;
        _openFileTransferTab = openFileTransferTab;
        _ui = uiDispatcher;
        InitializePowerActions(dialogs, logger);

        // 同一主机可能同时开着远程桌面与 PowerShell，标题要能分清。
        var cleanName = session.Profile.Network.P2pTargetDeviceId is not null
            ? Core.P2p.P2pPeerDeduplicator.NormalizeDeviceName(session.Profile.Name)
            : session.Profile.Name;
        Title = session.Kind == SessionKind.PowerShell ? $"{cleanName} · PowerShell" : cleanName;
        Icon = ToolProtocol switch
        {
            ProtocolType.Rdp => "\uE7F4",
            ProtocolType.Ssh => "\uE756",
            _ => "\uE7F8"
        };

        // 连接质量详情（Flyout 数据源）。经 SSH 跳转或 RD 网关时，探测目标自动切换为可达的跳转/网关主机，
        // 避免直探 RFC 1918 内网地址导致 RDP 已连接却一直显示“目标端口不可达 / 未测得”。
        var qHost = probeTarget?.Host ?? session.Profile.Host;
        var qPort = probeTarget is { Port: > 0 } pt
            ? pt.Port
            : (session.Kind == SessionKind.PowerShell ? PowerShellEndpoint.DefaultPort : session.Profile.Port);
        Quality = new SessionQualityState(this, qHost, qPort, probeTarget?.ViaLabel);
        Quality.PropertyChanged += OnQualityPropertyChanged;

        _durationTimer = timerFactory.Create(TimeSpan.FromSeconds(1));
        _durationTimer.Tick += OnDurationTick;

        // 文件传输侧栏：只有具备文件传输能力的会话（SSH）才创建；VM 本身很轻，真正连接要等用户第一次打开面板。
        if (dialogs is not null && session is IFileTransferSession transferSession)
        {
            FileTransfer = new FileTransferViewModel(
                transferSession.OpenFileSystemAsync,
                dialogs,
                uiDispatcher,
                logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                $"文件传输 · {session.Profile.Name}");
        }

        session.StateChanged += OnSessionStateChanged;
        if (session is IConnectNoticeSource noticeSource)
        {
            noticeSource.ConnectNoticeChanged += OnConnectNoticeChanged;
        }

        UpdateStateDisplay(session.State, session.ErrorCode, session.ErrorMessage);

        // VNC / 高速画面缩放初始化（Windows 与 Mac 高速画面统一对齐）：
        // • 默认等比适应（FitToWindow），配合高 DPI WebGL2 CAS 锐化零滚条且清晰；用户切到 1:1 / 拉伸时保留偏好。
        if (IsWinStream || IsMacStream)
        {
            VncScale = Session.Profile.Vnc.ScaleMode is VncScaleMode.FitToWindow or VncScaleMode.Fill or VncScaleMode.Original
                ? Session.Profile.Vnc.ScaleMode
                : VncScaleMode.FitToWindow;
        }
        else if (Protocol == ProtocolType.Vnc)
        {
            VncScale = Session.Profile.Vnc.ScaleMode;
        }

        InitializeMacStreamState();
        InitializeWinStreamState();
    }

    public IRemoteSession Session { get; }

    private readonly Func<ConnectionProfile, Task>? _openPowerShell;
    private readonly Func<SessionTabViewModel, Task>? _enableRemoting;

    /// <summary>PowerShell 会话因 WinRM 端口不通而失败时，提供「远程启用」。</summary>
    public bool CanEnableRemoting => _enableRemoting is not null
                                     && Session.Kind == SessionKind.PowerShell
                                     && Session.State == ConnectionState.Failed
                                     && Session.ErrorCode == ConnectionErrorCode.NetworkUnreachable;

    /// <summary>连接过程中的说明（例如即将弹出系统确认框），显示在连接中遮罩上。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectNotice))]
    private string _connectNotice = string.Empty;

    public bool HasConnectNotice => ConnectNotice.Length > 0;

    private void OnConnectNoticeChanged(object? sender, EventArgs e)
    {
        if (_ui.RequeueIfNeeded(() => OnConnectNoticeChanged(sender, e)))
        {
            return;
        }

        ConnectNotice = ((IConnectNoticeSource)sender!).ConnectNotice;
    }

    /// <summary>失败时建议执行的命令（只提供复制，应用不替用户执行）。</summary>
    public IReadOnlyList<SessionCommandHint> CommandHints
        => IsInterrupted && Session is ISessionGuidanceSource guidance ? guidance.CommandHints : [];

    public bool HasCommandHints => CommandHints.Count > 0;

    /// <summary>处理办法前的原因说明（默认折叠）。</summary>
    public string GuidanceIntro
        => IsInterrupted && Session is ISessionGuidanceSource guidance ? guidance.GuidanceIntro ?? string.Empty : string.Empty;

    public bool HasGuidanceIntro => GuidanceIntro.Length > 0;

    /// <summary>折叠区标题：写明有几种办法，展开前就知道里面有什么。</summary>
    public string GuidanceHeader => CommandHints.Count > 1 ? $"查看处理办法（{CommandHints.Count} 种）" : "查看处理办法";

    /// <summary>系统返回的原始报错，默认折叠。</summary>
    public string ErrorDetail
        => IsInterrupted && Session is ISessionGuidanceSource guidance ? guidance.ErrorDetail ?? string.Empty : string.Empty;

    public bool HasErrorDetail => ErrorDetail.Length > 0;

    /// <summary>「复制全部」的内容：求助或记录时一次带齐。不含账号与密码。</summary>
    public string BuildDiagnosticText()
    {
        var text = new System.Text.StringBuilder()
            .AppendLine($"{Title}（{ProtocolName}，{Profile.Host}）— {StateText}")
            .AppendLine(InterruptionMessage);
        if (HasGuidanceIntro)
        {
            text.AppendLine().AppendLine(GuidanceIntro);
        }

        foreach (var hint in CommandHints)
        {
            text.AppendLine().AppendLine(hint.Title).AppendLine(hint.Command);
            if (hint.HasNote)
            {
                text.AppendLine(hint.Note);
            }
        }

        if (HasErrorDetail)
        {
            text.AppendLine().Append("详细信息：").AppendLine(ErrorDetail);
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>远程启用过程中的进度说明；空表示没有在进行。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemotingStatus))]
    private string _remotingStatus = string.Empty;

    public bool HasRemotingStatus => RemotingStatus.Length > 0;

    /// <summary>异步命令执行期间自动禁用按钮，不会重复发起。</summary>
    [RelayCommand]
    private async Task EnableRemotingAsync()
    {
        if (CanEnableRemoting)
        {
            await _enableRemoting!(this);
        }
    }

    /// <summary>
    /// 界面按哪种协议呈现工具与行为。通常就是会话协议；终端类的附加会话（PowerShell 挂在 RDP 主机上）
    /// 按终端呈现——否则会出现「发送 Ctrl+Alt+Del」、按 RDP 配置自动全屏等不适用的行为。
    /// </summary>
    public ProtocolType ToolProtocol => Session is ITerminalSession ? ProtocolType.Ssh : Session.Protocol;

    /// <summary>在当前主机上另开 PowerShell 会话的入口（仅远程桌面会话上、且平台支持时出现）。</summary>
    public bool CanOpenPowerShell => _openPowerShell is not null && Session.Kind == SessionKind.Default;

    [RelayCommand]
    private async Task OpenPowerShellSessionAsync()
    {
        if (CanOpenPowerShell)
        {
            await _openPowerShell!(Profile);
        }
    }

    /// <summary>
    /// 文件传输侧栏的视图模型；会话不支持文件传输（RDP / VNC）时为 null。
    /// 与 <see cref="Quality"/> 同样是会话级子对象，随本 Tab 释放。
    /// </summary>
    public FileTransferViewModel? FileTransfer { get; }

    public bool SupportsFileTransfer => FileTransfer is not null;

    /// <summary>文件传输侧栏是否展开。纯界面状态，不是 <see cref="SessionAction"/>（不需要协议视图参与）。</summary>
    [ObservableProperty]
    private bool _isFileTransferOpen;

    /// <summary>展开 / 收起文件传输侧栏；首次展开时才发起 SFTP 连接。</summary>
    [RelayCommand]
    private async Task ToggleFileTransferAsync()
    {
        if (FileTransfer is null)
        {
            return;
        }

        IsFileTransferOpen = !IsFileTransferOpen;
        if (IsFileTransferOpen)
        {
            await FileTransfer.EnsureConnectedAsync();
        }
    }

    /// <summary>
    /// 在新标签页打开该主机的文件传输：给没有会话内侧栏的协议（RDP）用。RDP 本身没有文件传输通道，
    /// 走连接设置里选的 SMB 管理共享或 SFTP，与连接列表里的「文件传输…」是同一个入口，
    /// 不占用当前 RDP 会话，也不需要重新连接。VNC 没有可用通道，SSH 已有侧栏，均不显示。
    /// </summary>
    public bool CanOpenFileTransferTab
        => _openFileTransferTab is not null
           && FileTransfer is null
           && Profile.FileTransfer.ResolveChannel(Profile) is not null;

    /// <summary>入口按钮的提示：带上实际走的通道，并说明是新标签页。</summary>
    public string FileTransferTabToolTip => Profile.FileTransfer.ResolveChannel(Profile) switch
    {
        FileTransferChannel.P2pFile => "独立文件传输（P2P 加密直传）· 在新标签页打开",
        FileTransferChannel.Smb => "文件传输（SMB 管理共享）· 在新标签页打开",
        FileTransferChannel.Sftp => "文件传输（SFTP）· 在新标签页打开",
        _ => "文件传输",
    };

    [RelayCommand]
    private void OpenFileTransferTab()
    {
        if (CanOpenFileTransferTab)
        {
            _openFileTransferTab!(Profile);
        }
    }

    public ProtocolType Protocol => Session.Protocol;

    public ConnectionProfile Profile => Session.Profile;

    /// <summary>会话连接中遮罩与全屏状态条展示的目标地址：P2P 直连设备展示 9 位识别码，常规主机展示 IP/域名。</summary>
    public string TargetAddressDisplay => Profile.Network.P2pTargetDeviceId is { } pid
        ? Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)
        : Profile.Host;

    // ── 标签头：主机设备图标（与列表 / 详情 / 首页同一套规则），协议与状态进悬停提示 ──

    private DeviceTypeInfo DeviceVisual => DeviceTypeCatalog.Resolve(Profile.DeviceType)
        ?? DeviceTypeCatalog.InferFromProtocol(Profile.Protocol);

    /// <summary>设备类型矢量图标资源键：同类会话多开时靠设备形状一眼区分。</summary>
    public string DeviceIconKey => DeviceVisual.IconResourceKey;

    /// <summary>设备类型配色资源键。</summary>
    public string DeviceBrushKey => DeviceVisual.AccentBrushKey;

    public string ProtocolName => Session.Kind == SessionKind.PowerShell ? "PowerShell"
        : Session.Kind == SessionKind.WinStreamTunnel ? "Windows 高速隧道"
        : Session.Kind == SessionKind.MacStreamTunnel ? "Mac 高速隧道"
        : (IsWinStream || (IsMacStream && Profile.Network.P2pTargetDeviceId is not null)) ? "点对点高速直连"
        : IsMacStream ? "Mac 高速画面"
        : IsVmwareConsole ? "VMware 控制台"
        : Protocol switch
        {
            ProtocolType.Rdp => "RDP",
            ProtocolType.Ssh => "SSH",
            _ => "VNC"
        };

    /// <summary>本次连接实际使用的账号，仅含用户名 / 域，不持有解析后的凭据。</summary>
    public string AccountDisplay { get; }

    /// <summary>标签上显示的名字。类型由前面的标记区分，不再拼在名字后面（会被截断）。</summary>
    public string TabTitle => Profile.Network.P2pTargetDeviceId is not null
        ? Core.P2p.P2pPeerDeduplicator.NormalizeDeviceName(Profile.Name)
        : Profile.Name;

    /// <summary>标签最前面的类型标记：短、定宽，名字再长也不会被挤掉。</summary>
    public string KindBadge => Session.Kind == SessionKind.PowerShell ? "PS"
        : IsWinStream ? "高速"
        : IsMacStream ? "高速"
        : IsVmwareConsole ? "VM"
        : Protocol switch
        {
            ProtocolType.Rdp => "RDP",
            ProtocolType.Ssh => "SSH",
            _ => "VNC"
        };

    /// <summary>类型标记里的立体图标，与连接列表的协议图标一致。</summary>
    public string KindIconKey => Session.Kind == SessionKind.PowerShell ? "ProtocolIcon.PowerShell"
        : (IsWinStream || Profile.Network.P2pTargetDeviceId is not null) ? "ResourceIcon.Direct"
        : IsVmwareConsole ? "DeviceIcon.VirtualMachine"
        : Protocol switch
        {
            ProtocolType.Rdp => "ProtocolIcon.Rdp",
            ProtocolType.Ssh => "ProtocolIcon.Ssh",
            _ => "ProtocolIcon.Vnc"
        };

    public string KindBrushKey => Session.Kind == SessionKind.PowerShell ? "Protocol.PowerShell"
        : (IsWinStream || IsMacStream) ? "Status.Success"
        : Protocol switch
        {
            ProtocolType.Rdp => "Protocol.Rdp",
            ProtocolType.Ssh => "Protocol.Ssh",
            _ => "Protocol.Vnc"
        };

    public override string AccentBrushKey => KindBrushKey;

    /// <summary>会话选择器第二行：地址/识别码 · 协议。</summary>
    public string TabHostLine => $"{TargetAddressDisplay} · {ProtocolName}";

    private readonly string? _initialRouteDescription;
    private string? _liveFastStreamRouteDescription;
    private string? _liveFastStreamRouteIconKey;
    private string? _liveFastStreamRouteBadge;
    private bool _hasLiveFastStreamRouteOverride;
    private string? _liveFastStreamTransportMode;
    private string? _liveFastStreamTransportEndpoint;

    /// <summary>当前高速画面实际使用的中继、SSH 跳转或直连端点地址。</summary>
    public string? FastStreamTransportEndpoint => _liveFastStreamTransportEndpoint;

    /// <summary>连接路径说明；直接连接（含端到端 P2P / 内网 / IPv6 直连）为 null，仅自有中继、SSH 跳转或 RD 网关非空。</summary>
    public string? RouteDescription => _hasLiveFastStreamRouteOverride ? _liveFastStreamRouteDescription : _initialRouteDescription;

    public bool HasRoute => RouteDescription is not null;

    /// <summary>标签上路径标记的图标资源键，明确区分 SSH 跳转主机（Id.RouteJump）与自有 UDP 中继 / 网关（Id.RouteGateway）。</summary>
    public string RouteIconKey => _hasLiveFastStreamRouteOverride
        ? (_liveFastStreamRouteIconKey ?? "Id.RouteGateway")
        : (Profile.Network.JumpConnectionId is not null ? "Id.RouteJump" : "Id.RouteGateway");

    /// <summary>标记的名称（读屏读出的就是它）。</summary>
    public string RouteBadge => !HasRoute ? string.Empty
        : _hasLiveFastStreamRouteOverride
            ? (_liveFastStreamRouteBadge ?? string.Empty)
            : (Profile.Network.JumpConnectionId is not null ? "SSH 跳转" : "网关");

    internal void ApplyFastStreamRoute(string transportMode, string? transportEndpoint = null)
    {
        if (string.IsNullOrWhiteSpace(transportMode)) return;
        var normEp = string.IsNullOrWhiteSpace(transportEndpoint) ? null : transportEndpoint.Trim();
        if (string.Equals(_liveFastStreamTransportMode, transportMode, StringComparison.Ordinal)
            && string.Equals(_liveFastStreamTransportEndpoint, normEp, StringComparison.Ordinal))
        {
            return;
        }
        _liveFastStreamTransportMode = transportMode;
        _liveFastStreamTransportEndpoint = normEp;
        _hasLiveFastStreamRouteOverride = true;

        if (string.Equals(transportMode, "自有中继", StringComparison.Ordinal))
        {
            _liveFastStreamRouteDescription = normEp is not null
                ? $"经自有 UDP 中继 {normEp} 盲转发（端到端加密，未走 SSH 跳转）"
                : "经自有 UDP 中继服务器盲转发（端到端加密，未走 SSH 跳转）";
            _liveFastStreamRouteIconKey = "Id.RouteGateway";
            _liveFastStreamRouteBadge = "自有中继";
        }
        else if (string.Equals(transportMode, "SSH 隧道", StringComparison.Ordinal))
        {
            var jumpHint = normEp is not null
                ? $"经 SSH 跳转主机“{normEp}”TCP 隧道转发（未走 P2P / 自有中继）"
                : (!string.IsNullOrWhiteSpace(_initialRouteDescription)
                   && _initialRouteDescription.Contains("SSH 跳转", StringComparison.Ordinal)
                    ? _initialRouteDescription
                    : "经 SSH 跳转主机 TCP 隧道转发（未走 P2P / 自有中继）");
            _liveFastStreamRouteDescription = jumpHint;
            _liveFastStreamRouteIconKey = "Id.RouteJump";
            _liveFastStreamRouteBadge = "SSH 跳转";
        }
        else
        {
            // 内网 UDP / IPv6 UDP / P2P UDP / 内网 TCP 均属点对点直连，不挂中继/跳转小图标。
            _liveFastStreamRouteDescription = null;
            _liveFastStreamRouteIconKey = null;
            _liveFastStreamRouteBadge = string.Empty;
        }

        OnPropertyChanged(nameof(FastStreamTransportEndpoint));
        OnPropertyChanged(nameof(RouteDescription));
        OnPropertyChanged(nameof(FlyoutRouteDisplay));
        OnPropertyChanged(nameof(HasRoute));
        OnPropertyChanged(nameof(RouteIconKey));
        OnPropertyChanged(nameof(RouteBadge));
        OnPropertyChanged(nameof(TabToolTip));
    }

    /// <summary>连接质量详情弹窗中的「连接路径」单行摘要，明确区分直连、自有 UDP 中继与 SSH 跳转主机。</summary>
    public string FlyoutRouteDisplay
    {
        get
        {
            if (_hasLiveFastStreamRouteOverride && !string.IsNullOrWhiteSpace(_liveFastStreamTransportMode))
            {
                return _liveFastStreamTransportMode switch
                {
                    "自有中继" => _liveFastStreamTransportEndpoint is not null ? $"自有中继（{_liveFastStreamTransportEndpoint}）" : "自有中继",
                    "SSH 隧道" => _liveFastStreamTransportEndpoint is not null ? $"SSH 跳转（{_liveFastStreamTransportEndpoint}）" : "SSH 跳转隧道",
                    _ => _liveFastStreamTransportEndpoint is not null ? $"{_liveFastStreamTransportMode}（{_liveFastStreamTransportEndpoint}）" : _liveFastStreamTransportMode,
                };
            }
            return string.IsNullOrWhiteSpace(RouteDescription) ? "直接连接" : RouteDescription;
        }
    }

    public string TabToolTip => IsFastStream
        ? $"名称：{Title}\n协议：{ProtocolName}\n{HostLabelText}：{HostPortLine}"
          + (RouteDescription is not null
              ? $"\n连接路径：{RouteDescription}"
              : (!string.IsNullOrWhiteSpace(_liveFastStreamTransportMode)
                  ? (_liveFastStreamTransportEndpoint is not null
                      ? $"\n连接路径：端到端直连（{_liveFastStreamTransportMode} · {_liveFastStreamTransportEndpoint}）"
                      : $"\n连接路径：端到端直连（{_liveFastStreamTransportMode}）")
                  : string.Empty))
          + $"\n状态：{StateText}"
        : $"名称：{Title}\n协议：{ProtocolName}\n主机：{HostPortLine}"
          + (RouteDescription is null ? string.Empty : $"\n连接路径：{RouteDescription}")
          + $"\n账号：{AccountDisplay}\n状态：{StateText}";

    /// <summary>连接质量详情状态（Flyout 绑定源）。</summary>
    public SessionQualityState Quality { get; }

    /// <summary>Flyout 目标地址行标签：直连设备显示「设备识别码」，常规主机显示「主机」。</summary>
    public string HostLabelText => Profile.Network.P2pTargetDeviceId is not null ? "设备识别码" : "主机";

    /// <summary>目标地址摘要：P2P 直连设备展示 9 位识别码（绝不暴露 127.0.0.1:3389），常规主机展示 Host:Port。</summary>
    public string HostPortLine => Profile.Network.P2pTargetDeviceId is { } pid
        ? Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(pid)
        : (Session.Kind == SessionKind.PowerShell ? Profile.Host : $"{Profile.Host}:{Profile.Port}");

    // ── Flyout 头部（统一连接状态，叠加「网络波动」派生）───────────

    /// <summary>Flyout 头部状态文案：通常等于 <see cref="StateText"/>；
    /// 已连接但质量为较差时显示「网络波动」。常驻条不用这三者。</summary>
    [ObservableProperty]
    private string _flyoutStateText = "准备中";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlyoutStateIconKey))]
    private string _flyoutStateIcon = "";

    /// <summary>Flyout 头部状态图标资源键（Ui.* 线性图标，Windows 端使用）。</summary>
    public string FlyoutStateIconKey => StateGlyphToIconKey(FlyoutStateIcon);

    [ObservableProperty]
    private string _flyoutStateBrushKey = "Status.Idle";

    /// <summary>会话真实自动重连次数（进入 Reconnecting 才 +1，首次连接不计）。</summary>
    [ObservableProperty]
    private int _reconnectCount;

    /// <summary>会话时长 HH:mm:ss，从首次 ConnectedAt 起算，重连不重置。</summary>
    [ObservableProperty]
    private string _sessionDurationText = "--";

    /// <summary>面向用户的状态短语，如「已连接」「正在连接…」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabToolTip))]
    private string _stateText = "准备中";

    /// <summary>
    /// 状态图标。与状态文字同时呈现，
    /// 确保不单靠颜色传达信息（可访问性要求）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateIconKey))]
    private string _stateIcon = "\uE895";

    /// <summary>状态图标资源键（Ui.* 线性图标，Windows 端使用；字形 <see cref="StateIcon"/> 保留给其它端）。</summary>
    public string StateIconKey => StateGlyphToIconKey(StateIcon);

    /// <summary>状态字形 → Ui.* 图标键。状态字形只有下列四种，集中映射，避免每个状态分支重复赋值。</summary>
    private static string StateGlyphToIconKey(string glyph) => glyph switch
    {
        "\uE930" => "Ui.Success.Filled",
        "\uE7BA" => "Ui.Warning.Filled",
        "\uEA39" => "Ui.Error.Filled",
        _ => "Ui.Pending"
    };

    /// <summary>状态色资源键。</summary>
    [ObservableProperty]
    private string _stateBrushKey = "Status.Idle";

    /// <summary>是否处于连接中（用于显示进度指示）。</summary>
    [ObservableProperty]
    private bool _isConnecting;

    /// <summary>是否已成功连接。</summary>
    [ObservableProperty]
    private bool _isConnected;

    /// <summary>是否需要显示断线/失败的状态层。</summary>
    [ObservableProperty]
    private bool _isInterrupted;

    /// <summary>是否已按「启动后全屏」发起过一次进入全屏请求。同一会话实例只触发一次。</summary>
    private bool _startFullScreenRequested;

    /// <summary>失败原因（面向用户的中文说明，不含任何 Secret）。</summary>
    [ObservableProperty]
    private string _interruptionMessage = string.Empty;

    // ── 会话工具条状态 ────────────────────────────────────────────

    /// <summary>缩放以适应窗口。RDP 与 VNC 共用该开关。</summary>
    [ObservableProperty]
    private bool _scaleToFit = true;

    /// <summary>VNC 缩放模式（VNC 专用三态；RDP 仍用 ScaleToFit bool）。</summary>
    [ObservableProperty]
    private VncScaleMode _vncScale = VncScaleMode.Original;

    /// <summary>是否为任意高速画面会话（Windows 高速画面 或 Mac 高速画面）。</summary>
    public bool IsFastStream => IsWinStream || IsMacStream;

    /// <summary>VNC / 高速画面缩放按钮文案，随档位变化。</summary>
    public string VncScalingLabel => VncScale switch
    {
        VncScaleMode.Fill => "拉伸铺满",
        VncScaleMode.Original => "1:1 原始",
        _ => "等比适应"
    };

    /// <summary>全屏药丸与紧凑标题栏使用的简短缩放标签。</summary>
    public string VncScalingShortLabel => VncScale switch
    {
        VncScaleMode.Fill => "铺满",
        VncScaleMode.Original => "1:1",
        _ => "等比"
    };

    /// <summary>是否为 VMware 虚拟机控制台（工具条据此显示「分辨率」按钮）。</summary>
    public bool IsVmwareConsole => Session.Profile.Vmware.Enabled;

    /// <summary>VMware 控制台分辨率档位。纯文本控制台等场景下自适应并不合适，由用户切换。</summary>
    [ObservableProperty]
    private RemoteFlow.Core.Vmware.VmwareResolutionMode _vmwareResolution = RemoteFlow.Core.Vmware.VmwareResolutionMode.Auto;

    /// <summary>分辨率按钮的 ToolTip，随档位变化。</summary>
    public string VmwareResolutionLabel => RemoteFlow.Core.Vmware.VmwareResolution.Label(VmwareResolution);

    /// <summary>请求宿主视图执行某个操作（全屏、发送 Ctrl+Alt+Del 等）。</summary>
    public event EventHandler<SessionAction>? ActionRequested;

    /// <summary>
    /// 标题栏工具条的状态入口被点击：宿主视图据此打开连接质量详情 Flyout
    /// （Flyout 的定位与生命周期由会话视图管理，ViewModel 只转发请求）。
    /// </summary>
    public event EventHandler? StatusEntryRequested;

    /// <summary>由视图层调用以触发 <see cref="StatusEntryRequested"/>。</summary>
    public void RaiseStatusEntryRequested() => StatusEntryRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>逐档进：常规 → 窗口最大化 → 完全全屏 → 常规。</summary>
    [RelayCommand]
    private void AdvanceFullScreen() => ActionRequested?.Invoke(this, SessionAction.AdvanceFullScreen);

    /// <summary>一路退到底：无论哪一档都直接回常规。</summary>
    [RelayCommand]
    private void ExitFullScreen() => ActionRequested?.Invoke(this, SessionAction.ExitFullScreen);

    /// <summary>完全全屏开关：窗口最大化 ↔ 完全全屏。</summary>
    [RelayCommand]
    private void ToggleScreenFull() => ActionRequested?.Invoke(this, SessionAction.ToggleScreenFull);

    [RelayCommand]
    private void SendCtrlAltDelete() => ActionRequested?.Invoke(this, SessionAction.SendCtrlAltDelete);

    /// <summary>请求 RDP 视图向远端发送 Ctrl+Shift+Esc（启动任务管理器）。</summary>
    [RelayCommand]
    private void SendTaskManager() => ActionRequested?.Invoke(this, SessionAction.LaunchTaskManager);

    [RelayCommand]
    private void CopySelection() => ActionRequested?.Invoke(this, SessionAction.Copy);

    [RelayCommand]
    private void PasteClipboard() => ActionRequested?.Invoke(this, SessionAction.Paste);

    /// <summary>请求 VNC 视图把本机剪贴板内容作为键盘输入发给远端。</summary>
    [RelayCommand]
    private void TypeClipboard() => ActionRequested?.Invoke(this, SessionAction.TypeClipboard);

    [RelayCommand]
    private void ClearTerminal() => ActionRequested?.Invoke(this, SessionAction.ClearTerminal);

    [RelayCommand]
    private void SearchTerminal() => ActionRequested?.Invoke(this, SessionAction.SearchTerminal);

    [RelayCommand]
    private void ToggleScaling()
    {
        ScaleToFit = !ScaleToFit;
        ActionRequested?.Invoke(this, SessionAction.ToggleScaling);
    }

    /// <summary>直接切换并记住缩放模式（供统一下拉菜单及播放器溢出提示按钮调用）。</summary>
    public void SetVncScale(VncScaleMode mode)
    {
        if (VncScale == mode) return;
        VncScale = mode;
        Session.Profile.Vnc.ScaleMode = mode;
        OnPropertyChanged(nameof(VncScalingLabel));
        OnPropertyChanged(nameof(VncScalingShortLabel));
        ActionRequested?.Invoke(this, SessionAction.ToggleScaling);
    }

    /// <summary>缩放三档循环：1:1 原始 → 等比适应 → 拉伸铺满 → 1:1 原始。</summary>
    [RelayCommand]
    private void CycleVncScaling()
    {
        var next = VncScale switch
        {
            VncScaleMode.Original => VncScaleMode.FitToWindow,
            VncScaleMode.FitToWindow => VncScaleMode.Fill,
            _ => VncScaleMode.Original
        };
        SetVncScale(next);
    }

    /// <summary>VMware 控制台分辨率档位循环：自适应 → 1280×720 → 1024×768 → 800×600 → 保持不变。</summary>
    [RelayCommand]
    private void CycleVmwareResolution()
    {
        VmwareResolution = RemoteFlow.Core.Vmware.VmwareResolution.Next(VmwareResolution);
        OnPropertyChanged(nameof(VmwareResolutionLabel));
        ActionRequested?.Invoke(this, SessionAction.CycleVmwareResolution);
    }

    [RelayCommand]
    private async Task CloseAsync() => await _closeCallback(Session.SessionId);

    /// <summary>
    /// 重新连接。当前会话已不可用，因此关闭它并以相同配置新建一个会话，
    /// 保证协议控件与后台线程被完整释放，不残留半个会话。
    /// </summary>
    [RelayCommand]
    private async Task ReconnectAsync()
    {
        var profile = Session.Profile;
        await _closeCallback(Session.SessionId);
        await _reconnectCallback(profile);
    }

    /// <summary>请求宿主把键盘焦点还给会话画面（RDP ActiveX / 终端 / VNC）。由 Flyout 关闭等场景调用。</summary>
    public void RequestSessionFocus() => ActionRequested?.Invoke(this, SessionAction.ReturnFocusToSession);

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        // 状态事件可能来自协议库的后台线程，切回 UI 线程再更新绑定属性。
        if (_ui.RequeueIfNeeded(() => OnSessionStateChanged(sender, e)))
        {
            return;
        }

        if (e.NewState != ConnectionState.Idle)
        {
            IsStartingInBackground = false;
        }

        UpdateStateDisplay(e.NewState, e.ErrorCode, e.ErrorMessage);
        TrackSessionStats(e.NewState);
        FileTransfer?.OnHostStateChanged(e.NewState);
    }

    /// <summary>
    /// 跟踪会话时长与重连次数（Flyout 数据）。首次进入 Connected 记起点；
    /// 每次真实自动重连（Reconnecting）计数 +1；断开 / 失败 / 终结时停表并复位展示。
    /// </summary>
    private void TrackSessionStats(ConnectionState state)
    {
        switch (state)
        {
            case ConnectionState.Connected when _connectedAtUtc is null:
                _connectedAtUtc = DateTime.UtcNow;
                _durationTimer.Start();
                RefreshDurationText();
                break;

            case ConnectionState.Reconnecting:
                ReconnectCount++;
                break;

            case ConnectionState.Failed or ConnectionState.Disconnected or ConnectionState.Closed:
                _connectedAtUtc = null;
                _durationTimer.Stop();
                SessionDurationText = "--";
                break;
        }

        RefreshFlyoutStateDisplay();
    }

    private void OnDurationTick(object? sender, EventArgs e) => RefreshDurationText();

    private void RefreshDurationText()
    {
        if (_connectedAtUtc is not { } connectedAt)
        {
            SessionDurationText = "--";
            return;
        }

        var elapsed = DateTime.UtcNow - connectedAt;
        SessionDurationText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    /// <summary>Quality 状态（网络波动判定）变化时同步 Flyout 头部。</summary>
    private void OnQualityPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionQualityState.IsVolatile))
        {
            RefreshFlyoutStateDisplay();
        }
    }

    /// <summary>
    /// 计算 Flyout 头部状态：常驻条始终显示 <see cref="StateText"/>；
    /// Flyout 在「已连接但网络波动」时改显「网络波动」（橙色），其余情况与常驻条一致。
    /// </summary>
    private void RefreshFlyoutStateDisplay()
    {
        if (IsConnected && Quality.IsVolatile)
        {
            FlyoutStateText = "网络波动";
            FlyoutStateIcon = ((char)0xE7BA).ToString();
            FlyoutStateBrushKey = "Status.Warning";
        }
        else
        {
            FlyoutStateText = StateText;
            FlyoutStateIcon = StateIcon;
            FlyoutStateBrushKey = StateBrushKey;
        }
    }

    private void UpdateStateDisplay(ConnectionState state, ConnectionErrorCode errorCode, string? errorMessage)
    {
        // 自动重连（Reconnecting）与初次连接一样需要进度指示，因此并入 IsConnecting；
        // 但不算已连接，也不进入断线状态层（由协议库自动恢复，无需手动「重新连接」按钮）。
        IsConnecting = state is ConnectionState.Connecting or ConnectionState.Reconnecting;
        IsConnected = state == ConnectionState.Connected;
        IsInterrupted = state is ConnectionState.Failed or ConnectionState.Disconnected;
        OnPropertyChanged(nameof(CanEnableRemoting));
        OnPropertyChanged(nameof(CommandHints));
        OnPropertyChanged(nameof(HasCommandHints));
        OnPropertyChanged(nameof(GuidanceIntro));
        OnPropertyChanged(nameof(HasGuidanceIntro));
        OnPropertyChanged(nameof(GuidanceHeader));
        OnPropertyChanged(nameof(ErrorDetail));
        OnPropertyChanged(nameof(HasErrorDetail));

        switch (state)
        {
            case ConnectionState.Idle:
                StateText = "准备中";
                StateIcon = "\uE895";
                StateBrushKey = "Status.Idle";
                break;

            case ConnectionState.Connecting:
                StateText = "正在连接…";
                StateIcon = "\uE895";
                StateBrushKey = "Status.Warning";
                break;

            case ConnectionState.Connected:
                StateText = "已连接";
                StateIcon = "\uE930";
                // 全应用统一：已连接 = 蓝；绿色只用于「在线（可达）」。
                StateBrushKey = "Status.Info";
                InterruptionMessage = string.Empty;
                RequestStartFullScreenIfConfigured();
                break;

            case ConnectionState.Reconnecting:
                // 自动重连中：表现对齐 Connecting（IsConnecting/图标/琥珀色），
                // 不再让状态栏停留在「已连接」造成「已连却断」的观感矛盾。
                StateText = "重新连接中…";
                StateIcon = "\uE895";
                StateBrushKey = "Status.Warning";
                InterruptionMessage = string.Empty;
                break;

            case ConnectionState.Disconnecting:
                StateText = "正在断开…";
                StateIcon = "\uE895";
                StateBrushKey = "Status.Idle";
                break;

            case ConnectionState.Disconnected:
                StateText = "已断开";
                StateIcon = "\uE7BA";
                // 琥珀已表示「连接中」；断开用中性灰，由会话内断线状态层提示重连。
                StateBrushKey = "Status.Idle";
                InterruptionMessage = !string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : "会话已断开。";
                break;

            case ConnectionState.Failed:
                StateText = "连接失败";
                StateIcon = "\uEA39";
                StateBrushKey = "Status.Danger";
                InterruptionMessage = errorMessage ?? ConnectionException.Describe(errorCode);
                break;

            case ConnectionState.Closed:
                // 会话已终结（SessionManager 移除后 MarkClosed），Tab 即将被移除：短暂窗口内给出明确文案。
                StateText = "已关闭";
                StateIcon = "\uE7BA";
                StateBrushKey = "Status.Idle";
                break;
        }

        RefreshFlyoutStateDisplay();
    }

    /// <summary>
    /// 连接配置勾选「启动后进入全屏」时，首次进入 Connected 后向宿主请求应用级全屏。
    /// 只在当前会话可见（选中）时生效；自动重连回到 Connected 不重复请求。
    /// </summary>
    private void RequestStartFullScreenIfConfigured()
    {
        if (_startFullScreenRequested || !IsActive)
        {
            return;
        }

        if (ToolProtocol != ProtocolType.Rdp || !Profile.Rdp.StartFullScreen)
        {
            return;
        }

        _startFullScreenRequested = true;
        ActionRequested?.Invoke(this, SessionAction.EnterScreenFull);
    }

    private bool _disposed;

    /// <summary>幂等：退出清理路径会对本对象 dispose 两次（见 <see cref="SessionQualityState.Dispose"/>）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopReconnectTimer();
        Session.StateChanged -= OnSessionStateChanged;
        if (Session is IConnectNoticeSource noticeSource)
        {
            noticeSource.ConnectNoticeChanged -= OnConnectNoticeChanged;
        }
        Quality.PropertyChanged -= OnQualityPropertyChanged;
        Quality.Dispose();
        FileTransfer?.Dispose();
        _durationTimer.Tick -= OnDurationTick;
        _durationTimer.Dispose();
    }
}

/// <summary>
/// 会话工具条动作。由 ViewModel 发出，具体行为交给对应的协议视图执行。
/// <para>
/// 新增成员时必须同步复查 <c>RdpSessionView</c> / <c>VncSessionView</c> /
/// <c>SshSessionView</c> 的 <c>switch (action)</c>——这三处目前都没有 default 分支，
/// 未匹配的动作被静默忽略，不会抛异常。
/// </para>
/// </summary>
public enum SessionAction
{
    /// <summary>逐档进：常规 → 窗口最大化 → 完全全屏 → 常规。</summary>
    AdvanceFullScreen,

    /// <summary>一路退到底：无论哪一档都直接回常规。</summary>
    ExitFullScreen,

    /// <summary>完全全屏开关：窗口最大化 ↔ 完全全屏。</summary>
    ToggleScreenFull,

    /// <summary>直达完全全屏，只进不退（连接配置「启动后进入全屏」）。</summary>
    EnterScreenFull,

    ToggleScaling,

    /// <summary>VMware 控制台切换分辨率档位（仅 VNC 视图响应）。</summary>
    CycleVmwareResolution,

    SendCtrlAltDelete,
    LaunchTaskManager,
    Copy,
    Paste,
    ClearTerminal,
    SearchTerminal,

    /// <summary>把本机剪贴板内容作为键盘输入发给远端（仅 VNC 视图响应）。</summary>
    TypeClipboard,

    /// <summary>Flyout 等浮层关闭后把键盘焦点还给会话画面（RDP ActiveX / 终端 / VNC 画面）。</summary>
    ReturnFocusToSession
}
