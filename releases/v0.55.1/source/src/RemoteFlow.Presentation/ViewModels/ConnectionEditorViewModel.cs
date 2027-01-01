using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>
/// 新建 / 编辑连接对话框。
/// <para>
/// 首屏只暴露最少的必填字段（协议、名称、主机、端口、凭据、分组、标签），
/// Windows 端按页签分组（<see cref="ConnectionEditorSection"/>），macOS 端仍用“高级设置”折叠区。
/// </para>
/// </summary>
public sealed partial class ConnectionEditorViewModel : ObservableObject
{
    private readonly ConnectionProfile _profile;
    private readonly bool _isNew;

    /// <summary>新建凭据并落库的回调；为 null 的平台不显示「新建凭据」入口。返回 null 表示用户取消。</summary>
    private readonly Func<Task<Credential?>>? _createCredentialAsync;

    /// <summary>端口是否被用户手工改过。未改过时切换协议会自动带出新默认端口。</summary>
    private bool _portManuallyEdited;

    public ConnectionEditorViewModel(
        ConnectionProfile? existing,
        IReadOnlyList<Credential> credentials,
        IReadOnlyList<ConnectionGroup> groups,
        IReadOnlyList<Tag> tags,
        AppSettings defaults,
        Guid? defaultGroupId = null,
        ProtocolType? preselectedProtocol = null,
        Services.ConnectionEditorSeed? seed = null,
        Func<Task<Credential?>>? createCredentialAsync = null,
        IReadOnlyList<ConnectionProfile>? jumpCandidates = null,
        Func<string, Task<string?>>? resolveMac = null)
    {
        _createCredentialAsync = createCredentialAsync;
        _isNew = existing is null;
        _profile = existing is null ? new ConnectionProfile() : existing.Clone(existing.Name);

        if (existing is not null)
        {
            // Clone 会生成新 Id，编辑场景必须保留原 Id 与创建时间。
            _profile.Id = existing.Id;
            _profile.CreatedAt = existing.CreatedAt;
            _profile.LastConnectedAt = existing.LastConnectedAt;
            _profile.Favorite = existing.Favorite;
        }
        else
        {
            // 新建连接时套用设置页中的协议默认值；协议按托盘入口预选，null 默认 RDP。
            var initialProtocol = preselectedProtocol ?? ProtocolType.Rdp;
            _profile.Protocol = initialProtocol;
            _profile.Port = ConnectionProfile.GetDefaultPort(initialProtocol);
            _profile.Rdp.DisplayMode = defaults.RdpDefaultDisplayMode;
            _profile.Rdp.RedirectClipboard = defaults.RdpDefaultRedirectClipboard;
            _profile.Rdp.RedirectAudio = defaults.RdpDefaultRedirectAudio;
            _profile.Rdp.UseMultimon = defaults.RdpDefaultUseMultimon;
            // 「使用全部显示器」依赖全屏才真正生效；若全局默认开启了多显示器，
            // 新建连接联动默认进入全屏，避免出现「勾了多显示器却不全屏」的无效态。
            if (_profile.Rdp.UseMultimon)
            {
                _profile.Rdp.StartFullScreen = true;
            }
            _profile.Ssh.KeepAliveSeconds = defaults.SshDefaultKeepAliveSeconds;
            _profile.Ssh.TerminalType = defaults.SshDefaultTerminalType;
            _profile.Ssh.Encoding = defaults.SshDefaultEncoding;
            _profile.Vnc.ScaleMode = defaults.VncDefaultScaleMode;
            _profile.Vnc.ViewOnly = defaults.VncDefaultViewOnly;
            _profile.Vnc.SharedConnection = defaults.VncDefaultSharedConnection;
            _profile.Vnc.ClipboardToLocal = defaults.VncDefaultClipboardToLocal;
            _profile.Vnc.ClipboardFromLocal = defaults.VncDefaultClipboardFromLocal;
            // 新建连接默认进入默认分组「我的设备」（§9）。
            _profile.GroupId = defaultGroupId;

            // 「用此凭据新建主机连接」等入口的预填：只是起点，对话框里仍可改。
            if (seed is not null)
            {
                if (!string.IsNullOrWhiteSpace(seed.Name))
                {
                    _profile.Name = seed.Name.Trim();
                }

                if (seed.CredentialId is { } credentialId && credentials.Any(c => c.Id == credentialId))
                {
                    _profile.CredentialId = credentialId;
                }

                // 快速连接「存为设备」：带上输入的主机与端口。
                if (!string.IsNullOrWhiteSpace(seed.Host))
                {
                    _profile.Host = seed.Host.Trim();
                }

                if (seed.Port is { } seedPort and > 0 and <= 65535)
                {
                    _profile.Port = seedPort;
                }
            }
        }

        Title = _isNew ? "新建连接" : "编辑连接";

        // 「未指定」与「未分组」用 null 作为哨兵项，避免额外的可空判断散落在界面里。
        AvailableCredentials = [new CredentialOption(null, "未指定"),
            .. credentials.Select(c => new CredentialOption(c.Id, c.Name))];
        CredentialChoices = createCredentialAsync is null
            ? [.. AvailableCredentials]
            : [CredentialOption.NewCredentialEntry, .. AvailableCredentials];
        // 「未分组」用 null 哨兵项表示；数据库里的系统「未分组」行不重复列出。
        AvailableGroups = [new GroupOption(null, "未分组"),
            .. groups.Where(g => !g.IsSystem)
                     .OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                     .Select(g => new GroupOption(g.Id, g.Name))];

        AvailableTags = [.. tags.Select(t => new TagSelection(t.Id, t.Name, t.Color, t.Icon)
        {
            IsSelected = _profile.TagIds.Contains(t.Id)
        })];

        InitializeNetwork(credentials, jumpCandidates, resolveMac);

        _name = _profile.Name;
        _host = _profile.Host;
        _port = _profile.Port;
        _protocol = _profile.Protocol;
        _selectedDeviceType = _profile.DeviceType;
        _notes = _profile.Notes;
        _portManuallyEdited = !_isNew;

        _selectedCredential = AvailableCredentials.FirstOrDefault(c => c.Id == _profile.CredentialId)
                              ?? AvailableCredentials[0];
        _selectedGroup = AvailableGroups.FirstOrDefault(g => g.Id == _profile.GroupId)
                         ?? AvailableGroups[0];

        // 用既有 Profile 的 RDP 状态初始化编辑器；直接写字段避免构造期触发联动。
        // 分辨率始终按已存桌面尺寸回填：适应窗口时该行隐藏，切到固定分辨率时即为当前预设。
        _rdpDisplayMode = _profile.Rdp.DisplayMode;
        _rdpCustomWidth = _profile.Rdp.DesktopWidth.ToString(CultureInfo.InvariantCulture);
        _rdpCustomHeight = _profile.Rdp.DesktopHeight.ToString(CultureInfo.InvariantCulture);
        _selectedResolution = MatchPreset(_profile.Rdp.DesktopWidth, _profile.Rdp.DesktopHeight) ?? CustomResolution;
        _rdpStartFullScreen = _profile.Rdp.StartFullScreen;
        _rdpUseMultimon = _profile.Rdp.UseMultimon;
        _rdpRedirectAudio = _profile.Rdp.RedirectAudio;
        _rdpRedirectMicrophone = _profile.Rdp.RedirectMicrophone;
        _selectedConnectionQuality = MatchQuality(_profile.Rdp.ConnectionQuality);
        _selectedColorDepth = MatchColorDepth(_profile.Rdp.ColorDepth);

        // 文件传输通道下拉只对 RDP 有意义：Auto 在 RDP 下即 SMB，所以用 RDP 语义解析初始选中项
        // （不能用当前协议——SSH 会解析成 SFTP，用户在编辑器里切到 RDP 时就会错误地预选 SFTP）。
        _selectedFileTransferChannel = MatchFileTransferChannel(
            _profile.FileTransfer.ResolveChannel(ProtocolType.Rdp) ?? FileTransferChannel.Smb);
    }

    private ResolutionOption? MatchPreset(int width, int height)
        => AvailableResolutions.FirstOrDefault(r => r.Width == width && r.Height == height);

    public string Title { get; }

    public IReadOnlyList<CredentialOption> AvailableCredentials { get; }

    public IReadOnlyList<GroupOption> AvailableGroups { get; }

    public ObservableCollection<TagSelection> AvailableTags { get; }

    public IReadOnlyList<ProtocolType> AvailableProtocols { get; } =
        [ProtocolType.Rdp, ProtocolType.Ssh, ProtocolType.Vnc];

    // ── RDP 显示 / 分辨率 ─────────────────────────────────────────

    private static readonly ResolutionOption CustomResolution = new(RdpDisplayResolution.Custom, "自定义…", null, null);

    /// <summary>
    /// 分辨率预设下拉项（固定分辨率模式可见）。不包含「自动」项——
    /// 适应窗口是独立的显示模式（<see cref="RdpDisplayMode.FitToWindow"/>），
    /// 由会话随窗口自适应，与固定分辨率互斥，语义上不应混入分辨率下拉。
    /// </summary>
    public IReadOnlyList<ResolutionOption> AvailableResolutions { get; } =
    [
        new(RdpDisplayResolution.Res1280x720, "1280 × 720", 1280, 720),
        new(RdpDisplayResolution.Res1366x768, "1366 × 768", 1366, 768),
        new(RdpDisplayResolution.Res1600x900, "1600 × 900", 1600, 900),
        new(RdpDisplayResolution.Res1920x1080, "1920 × 1080", 1920, 1080),
        new(RdpDisplayResolution.Res2560x1440, "2560 × 1440", 2560, 1440),
        CustomResolution
    ];

    /// <summary>「体验」连接质量下拉项。Auto 表示不主动写入连接类型。</summary>
    public IReadOnlyList<ConnectionQualityOption> ConnectionQualityOptions => ConnectionQualityOptionItems;

    private static readonly IReadOnlyList<ConnectionQualityOption> ConnectionQualityOptionItems =
    [
        new(RdpConnectionQuality.Auto, "自动"),
        new(RdpConnectionQuality.Lan, "局域网", "LAN"),
        new(RdpConnectionQuality.HighSpeed, "高速宽带"),
        new(RdpConnectionQuality.LowBandwidth, "低带宽")
    ];

    private static ConnectionQualityOption MatchQuality(RdpConnectionQuality value)
        => ConnectionQualityOptionItems.FirstOrDefault(o => o.Value == value) ?? ConnectionQualityOptionItems[0];

    // ── 文件传输（RDP 主机不建立会话时的传输通道） ─────────────────

    /// <summary>直接绑定到 profile 上的文件传输参数（SFTP 端口）。</summary>
    public FileTransferOptions FileTransfer => _profile.FileTransfer;

    /// <summary>
    /// 通道下拉项。RDP 协议本身没有文件传输通道，「不连接传文件」借用别的协议：
    /// SMB 管理共享（默认，目标无需额外安装）或 SFTP（目标 Windows 需安装并启用 OpenSSH Server）。
    /// </summary>
    public IReadOnlyList<FileTransferChannelOption> FileTransferChannelOptions => FileTransferChannelOptionItems;

    private static readonly IReadOnlyList<FileTransferChannelOption> FileTransferChannelOptionItems =
    [
        new(FileTransferChannel.Smb, "SMB 管理共享", "访问 \\\\主机\\C$"),
        new(FileTransferChannel.Sftp, "SFTP", "目标需运行 OpenSSH Server")
    ];

    private static FileTransferChannelOption MatchFileTransferChannel(FileTransferChannel value)
        => FileTransferChannelOptionItems.FirstOrDefault(o => o.Value == value) ?? FileTransferChannelOptionItems[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileTransferSftp))]
    private FileTransferChannelOption? _selectedFileTransferChannel;

    /// <summary>当前选的是 SFTP：显示端口输入并在保存时校验端口。</summary>
    public bool IsFileTransferSftp => SelectedFileTransferChannel?.Value == FileTransferChannel.Sftp;

    partial void OnSelectedFileTransferChannelChanged(FileTransferChannelOption? value)
    {
        // 只在用户真的改了选择时才写回：没动过就保存的连接保持 Auto，行为不变。
        if (value is not null)
        {
            _profile.FileTransfer.Channel = value.Value;
        }
    }

    /// <summary>RDP 显示模式。写回 <see cref="RdpOptions.DisplayMode"/>。</summary>
    [ObservableProperty]
    private RdpDisplayMode _rdpDisplayMode;

    /// <summary>当前选中的分辨率预设。</summary>
    [ObservableProperty]
    private ResolutionOption? _selectedResolution;

    /// <summary>自定义分辨率宽度输入（仅「自定义」时生效）。</summary>
    [ObservableProperty]
    private string _rdpCustomWidth = "1920";

    /// <summary>自定义分辨率高度输入（仅「自定义」时生效）。</summary>
    [ObservableProperty]
    private string _rdpCustomHeight = "1080";

    /// <summary>是否处于「固定分辨率」显示模式。适应窗口时分辨率下拉 / 自定义输入整体隐藏。</summary>
    public bool IsFixedResolution => RdpDisplayMode == RdpDisplayMode.FixedResolution;

    /// <summary>当前是否选择了「自定义」分辨率（且处于固定分辨率模式）。</summary>
    public bool IsCustomResolution => IsFixedResolution && SelectedResolution == CustomResolution;

    /// <summary>颜色深度下拉项。老服务器（如 Windows Server 2003）最高只到 24 位，协商不理想时可手动降低。</summary>
    public IReadOnlyList<ColorDepthOption> ColorDepthOptions => ColorDepthOptionItems;

    private static readonly IReadOnlyList<ColorDepthOption> ColorDepthOptionItems =
    [
        new(32, "32 位", "最高质量"),
        new(24, "24 位", "真彩色"),
        new(16, "16 位", "增强色"),
        new(15, "15 位", "增强色")
    ];

    private static ColorDepthOption MatchColorDepth(int value)
        => ColorDepthOptionItems.FirstOrDefault(o => o.Value == value) ?? ColorDepthOptionItems[0];

    /// <summary>当前选中的颜色深度。写回 <see cref="RdpOptions.ColorDepth"/>。</summary>
    [ObservableProperty]
    private ColorDepthOption? _selectedColorDepth;

    partial void OnSelectedColorDepthChanged(ColorDepthOption? value)
    {
        if (value is not null)
        {
            _profile.Rdp.ColorDepth = value.Value;
        }
    }

    /// <summary>当前选中的连接质量预设。写回 <see cref="RdpOptions.ConnectionQuality"/>。</summary>
    [ObservableProperty]
    private ConnectionQualityOption? _selectedConnectionQuality;

    /// <summary>「启动后进入全屏」。勾选「使用全部显示器」会自动联动勾选此项。</summary>
    [ObservableProperty]
    private bool _rdpStartFullScreen;

    /// <summary>「使用全部显示器」。取消勾选不会联动取消「启动后进入全屏」。</summary>
    [ObservableProperty]
    private bool _rdpUseMultimon;

    /// <summary>
    /// 多显示器相关的行内提示文案。未勾选多显示器时为 null（隐藏）；
    /// 勾选后给出说明，若「启动后全屏」被取消则明确指出其仍生效需全屏配合。
    /// </summary>
    public string? UseMultimonHint => RdpUseMultimon switch
    {
        false => null,
        _ when RdpStartFullScreen => "已联动勾选“启动后进入全屏”：多显示器布局需要会话进入全屏后才会真正扩展。",
        _ => "已保留“使用全部显示器”，但它需要“启动后进入全屏”才会真正生效。"
    };

    /// <summary>「音频播放到本机」。勾选「麦克风重定向」会自动联动勾选此项（音频捕获依赖本机播放通道）。</summary>
    [ObservableProperty]
    private bool _rdpRedirectAudio;

    /// <summary>「麦克风重定向」。勾选时自动联动「音频播放到本机」。</summary>
    [ObservableProperty]
    private bool _rdpRedirectMicrophone;

    /// <summary>分辨率选择 / 显示模式互斥联动是否在进行中，用于抑制回调递归。</summary>
    private bool _syncingDisplay;

    // ── 基本字段 ──────────────────────────────────────────────────

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _host;

    [ObservableProperty]
    private int _port;

    [ObservableProperty]
    private ProtocolType _protocol;

    /// <summary>设备类型（图标套系）。Unknown = 自动（按协议推断显示）。</summary>
    [ObservableProperty]
    private DeviceType _selectedDeviceType;

    public IReadOnlyList<DeviceType> AvailableDeviceTypes { get; } =
    [
        DeviceType.Unknown,
        .. DeviceTypeCatalog.All.Select(i => i.Type),
    ];

    [ObservableProperty]
    private string _notes;

    [ObservableProperty]
    private CredentialOption _selectedCredential;

    /// <summary>
    /// 凭据下拉的数据源：第一行是「＋ 新建凭据…」（平台提供新建能力时），其后是「未指定」和已有凭据。
    /// 新建成功的凭据会追加到末尾并自动选中。<see cref="AvailableCredentials"/> 保持不含操作项（macOS 编辑器在用）。
    /// </summary>
    public ObservableCollection<CredentialOption> CredentialChoices { get; private set; } = [];

    /// <summary>
    /// 下拉当前选中项。选中「＋ 新建凭据…」时不改变真正的选中值：弹出新建对话框，
    /// 建好后自动选中新凭据，取消则下拉回到原来的选择。
    /// </summary>
    public CredentialOption SelectedCredentialChoice
    {
        get => SelectedCredential;
        set
        {
            if (value is null)
            {
                return;
            }

            if (value.IsNewCredentialEntry)
            {
                _ = CreateCredentialAsync();
                OnPropertyChanged(); // 让下拉立刻回到真实选中项，不停在操作项上。
                return;
            }

            SelectedCredential = value;
        }
    }

    partial void OnSelectedCredentialChanged(CredentialOption value)
        => OnPropertyChanged(nameof(SelectedCredentialChoice));

    private bool _creatingCredential;

    private async Task CreateCredentialAsync()
    {
        if (_createCredentialAsync is null || _creatingCredential)
        {
            return;
        }

        _creatingCredential = true;
        try
        {
            // 先让出一次：等下拉的绑定更新结束后再通知回退、再弹对话框，
            // 否则 WPF 会忽略在属性赋值过程中发出的同名变更通知，下拉停在「新建凭据」上。
            await Task.Yield();
            OnPropertyChanged(nameof(SelectedCredentialChoice));

            if (await _createCredentialAsync() is not { } created)
            {
                return;
            }

            var option = new CredentialOption(created.Id, created.Name);
            CredentialChoices.Add(option);
            SelectedCredential = option;
        }
        finally
        {
            _creatingCredential = false;
            OnPropertyChanged(nameof(SelectedCredentialChoice));
        }
    }

    [ObservableProperty]
    private GroupOption _selectedGroup;

    /// <summary>高级设置折叠区是否展开。默认收起，保持首屏简洁。</summary>
    [ObservableProperty]
    private bool _isAdvancedExpanded;

    [ObservableProperty]
    private string _validationMessage = string.Empty;

    public bool HasValidationMessage => !string.IsNullOrEmpty(ValidationMessage);

    // 按协议显示对应的高级设置分区
    public bool IsRdp => Protocol == ProtocolType.Rdp;
    public bool IsSsh => Protocol == ProtocolType.Ssh;
    public bool IsVnc => Protocol == ProtocolType.Vnc;

    // ── 协议专项参数（直接绑定到 profile 上的选项对象） ──────────

    public RdpOptions Rdp => _profile.Rdp;
    public SshOptions Ssh => _profile.Ssh;
    public VncOptions Vnc => _profile.Vnc;

    public IReadOnlyList<string> EncodingOptions { get; } = ["UTF-8", "GBK", "GB18030", "Big5", "ISO-8859-1"];
    public IReadOnlyList<string> TerminalTypeOptions { get; } = ["xterm-256color", "xterm", "vt100", "linux"];

    partial void OnProtocolChanged(ProtocolType value)
    {
        // 用户没手工改过端口时，切换协议自动带出该协议的标准端口。
        if (!_portManuallyEdited)
        {
            Port = ConnectionProfile.GetDefaultPort(value);
        }

        OnPropertyChanged(nameof(IsRdp));
        OnPropertyChanged(nameof(IsSsh));
        OnPropertyChanged(nameof(IsVnc));
        OnPropertyChanged(nameof(HasNetworkSettings));

        // “显示”和“本地资源”只有 RDP 有；切到其他协议时回到“常规”。
        if (value != ProtocolType.Rdp
            && SelectedSection is ConnectionEditorSection.Display or ConnectionEditorSection.Resources)
        {
            SelectedSection = ConnectionEditorSection.General;
        }
    }

    partial void OnPortChanged(int value)
    {
        // 由 OnProtocolChanged 自动带出的端口不算手工修改。
        if (value != ConnectionProfile.GetDefaultPort(Protocol))
        {
            _portManuallyEdited = true;
        }
    }

    partial void OnValidationMessageChanged(string value) => OnPropertyChanged(nameof(HasValidationMessage));

    partial void OnRdpDisplayModeChanged(RdpDisplayMode value)
    {
        OnPropertyChanged(nameof(IsCustomResolution));
        OnPropertyChanged(nameof(IsFixedResolution));

        // 由分辨率下拉联动设置显示模式时跳过，避免覆盖用户刚选的分辨率。
        if (_syncingDisplay)
        {
            return;
        }

        if (value == RdpDisplayMode.FixedResolution)
        {
            // 固定分辨率：按连接里已存宽高回填分辨率预设（或自定义）。
            SyncResolutionFromProfile();
        }
        // 适应窗口：分辨率随窗口自动调整，不写死桌面尺寸；不改动已存宽高，
        // 分辨率行整体隐藏，切回固定分辨率时仍按已存宽高回填。
    }

    partial void OnSelectedConnectionQualityChanged(ConnectionQualityOption? value)
    {
        if (value is not null)
        {
            _profile.Rdp.ConnectionQuality = value.Value;
        }
    }

    partial void OnRdpStartFullScreenChanged(bool value)
    {
        _profile.Rdp.StartFullScreen = value;
        OnPropertyChanged(nameof(UseMultimonHint));
    }

    partial void OnRdpUseMultimonChanged(bool value)
    {
        _profile.Rdp.UseMultimon = value;

        // 勾选「使用全部显示器」自动联动勾选「启动后进入全屏」（多显示器需在全屏下才真正生效）；
        // 取消多显示器不联动取消全屏，避免打断用户对全屏的独立选择。
        if (value && !_profile.Rdp.StartFullScreen)
        {
            RdpStartFullScreen = true;
        }

        OnPropertyChanged(nameof(UseMultimonHint));
    }

    partial void OnRdpRedirectAudioChanged(bool value)
    {
        _profile.Rdp.RedirectAudio = value;
    }

    partial void OnRdpRedirectMicrophoneChanged(bool value)
    {
        _profile.Rdp.RedirectMicrophone = value;

        // 麦克风捕获依赖远端音频通道：勾选「麦克风重定向」时自动勾选「音频播放到本机」。
        // 取消麦克风不联动取消音频播放，避免打断用户对音频输出的独立选择。
        if (value && !_profile.Rdp.RedirectAudio)
        {
            RdpRedirectAudio = true;
        }
    }

    partial void OnSelectedResolutionChanged(ResolutionOption? value)
    {
        OnPropertyChanged(nameof(IsCustomResolution));

        if (value is null)
        {
            return;
        }

        switch (value.Value)
        {
            case RdpDisplayResolution.Custom:
                // 先落显示模式再展开自定义输入，自定义宽高回填当前已存桌面尺寸。
                _syncingDisplay = true;
                try
                {
                    RdpDisplayMode = RdpDisplayMode.FixedResolution;
                }
                finally
                {
                    _syncingDisplay = false;
                }

                RdpCustomWidth = _profile.Rdp.DesktopWidth.ToString(CultureInfo.InvariantCulture);
                RdpCustomHeight = _profile.Rdp.DesktopHeight.ToString(CultureInfo.InvariantCulture);
                break;

            default:
                if (value.Width is { } w && value.Height is { } h)
                {
                    // 先写宽高、再切固定分辨率，使固定分辨率回调按新宽高回填而非旧值。
                    _profile.Rdp.DesktopWidth = w;
                    _profile.Rdp.DesktopHeight = h;
                    RdpCustomWidth = w.ToString(CultureInfo.InvariantCulture);
                    RdpCustomHeight = h.ToString(CultureInfo.InvariantCulture);

                    _syncingDisplay = true;
                    try
                    {
                        RdpDisplayMode = RdpDisplayMode.FixedResolution;
                    }
                    finally
                    {
                        _syncingDisplay = false;
                    }
                }
                break;
        }
    }

    /// <summary>固定分辨率下，按 Profile 已存的桌面尺寸回填分辨率预设 / 自定义输入。</summary>
    private void SyncResolutionFromProfile()
    {
        var match = MatchPreset(_profile.Rdp.DesktopWidth, _profile.Rdp.DesktopHeight);
        if (match is not null)
        {
            if (SelectedResolution != match)
            {
                SelectedResolution = match;
            }
        }
        else
        {
            RdpCustomWidth = _profile.Rdp.DesktopWidth.ToString(CultureInfo.InvariantCulture);
            RdpCustomHeight = _profile.Rdp.DesktopHeight.ToString(CultureInfo.InvariantCulture);
            if (SelectedResolution != CustomResolution)
            {
                SelectedResolution = CustomResolution;
            }
        }
    }

    /// <summary>校验并生成最终的连接配置。校验不通过返回 null 并设置提示。</summary>
    /// <summary>校验失败：切到出错的页签并显示提示。</summary>
    private ConnectionProfile? Fail(ConnectionEditorSection section, string message)
    {
        SelectedSection = section;
        ValidationMessage = message;
        return null;
    }

    public ConnectionProfile? Build()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return Fail(ConnectionEditorSection.General, "请填写连接名称。");
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            return Fail(ConnectionEditorSection.General, "请填写主机地址或 IP。");
        }

        if (Port is < 1 or > 65535)
        {
            return Fail(ConnectionEditorSection.General, "端口必须在 1~65535 之间。");
        }

        // SFTP 端口只在「RDP 主机走 SFTP」时被使用；其它情况下它不生效，不拦保存。
        if (IsRdp && IsFileTransferSftp && FileTransfer.SftpPort is < 1 or > 65535)
        {
            return Fail(ConnectionEditorSection.Resources, "SFTP 端口必须在 1~65535 之间。");
        }

        if (!TryApplyNetwork())
        {
            return null;
        }

        // RDP 显示：把编辑器里的显示模式 / 分辨率写回 Profile。
        // 适应窗口时宽高对协议无意义（随窗口），保留已存值、不覆盖。
        _profile.Rdp.DisplayMode = RdpDisplayMode;
        if (RdpDisplayMode == RdpDisplayMode.FixedResolution)
        {
            if (SelectedResolution is { Value: RdpDisplayResolution.Custom })
            {
                if (!TryParseDimension(RdpCustomWidth, out var customWidth)
                    || !TryParseDimension(RdpCustomHeight, out var customHeight))
                {
                    return Fail(ConnectionEditorSection.Display, "自定义分辨率需填写有效的宽与高（如 1920 与 1080）。");
                }

                _profile.Rdp.DesktopWidth = customWidth;
                _profile.Rdp.DesktopHeight = customHeight;
            }
            else if (SelectedResolution is { Width: { } presetWidth, Height: { } presetHeight })
            {
                _profile.Rdp.DesktopWidth = presetWidth;
                _profile.Rdp.DesktopHeight = presetHeight;
            }
        }

        // 全屏 / 多显示器 / 音频重定向 / 连接质量由编辑器属性写回（属性已 write-through，这里再确保与 VM 一致）。
        _profile.Rdp.StartFullScreen = RdpStartFullScreen;
        _profile.Rdp.UseMultimon = RdpUseMultimon;
        _profile.Rdp.RedirectAudio = RdpRedirectAudio;
        _profile.Rdp.RedirectMicrophone = RdpRedirectMicrophone;
        _profile.Rdp.ConnectionQuality = SelectedConnectionQuality?.Value ?? RdpConnectionQuality.Auto;

        ValidationMessage = string.Empty;

        _profile.Name = Name.Trim();
        _profile.Host = Host.Trim();
        _profile.Port = Port;
        _profile.Protocol = Protocol;
        _profile.DeviceType = SelectedDeviceType;
        _profile.Notes = Notes;
        _profile.CredentialId = SelectedCredential.Id;
        _profile.GroupId = SelectedGroup.Id;
        _profile.TagIds = AvailableTags.Where(t => t.IsSelected).Select(t => t.Id).ToList();
        _profile.UpdatedAt = DateTimeOffset.Now;

        return _profile;
    }

    /// <summary>解析自定义分辨率输入。仅接受 1~16384 的正整数。</summary>
    private static bool TryParseDimension(string? text, out int value)
        => int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
           && value is > 0 and <= 16384;

    [RelayCommand]
    private void ToggleAdvanced() => IsAdvancedExpanded = !IsAdvancedExpanded;

    /// <summary>
    /// 标签管理对话框关闭后调用，用最新的标签列表刷新 <see cref="AvailableTags"/>。
    /// 已勾选的标签按 Id 保留选中状态；被删除的标签自然从列表消失（选中状态一并丢弃）。
    /// </summary>
    public void RefreshAvailableTags(IReadOnlyList<Tag> tags)
    {
        var selectedIds = AvailableTags.Where(t => t.IsSelected).Select(t => t.Id).ToHashSet();

        AvailableTags.Clear();
        foreach (var tag in tags)
        {
            AvailableTags.Add(new TagSelection(tag.Id, tag.Name, tag.Color, tag.Icon)
            {
                IsSelected = selectedIds.Contains(tag.Id)
            });
        }
    }
}

/// <summary>
/// 凭据下拉项。Id 为 null 表示「未指定」；<see cref="NewCredentialEntry"/> 是下拉第一行的
/// 「＋ 新建凭据…」操作项（不是真实凭据，永远不会成为连接的选中值）。
/// </summary>
public sealed record CredentialOption(Guid? Id, string Name)
{
    /// <summary>下拉第一行的「新建凭据」操作项。选中它会打开新建凭据对话框，而不是选中一个凭据。</summary>
    public static CredentialOption NewCredentialEntry { get; } = new(Guid.Empty, "＋ 新建凭据…");

    public bool IsNewCredentialEntry => Id == Guid.Empty;

    public override string ToString() => Name;
}

/// <summary>分组下拉项。Id 为 null 表示「未分组」。</summary>
public sealed record GroupOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>可勾选的标签。</summary>
public sealed partial class TagSelection(Guid id, string name, string color, string icon) : ObservableObject
{
    public Guid Id { get; } = id;

    public string Name { get; } = name;

    public string Color { get; } = color;

    public string Icon { get; } = TagIconCatalog.Normalize(icon);

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>RDP 分辨率下拉项。Width/Height 为 null 表示「自定义」（无固定尺寸）。</summary>
public sealed record ResolutionOption(RdpDisplayResolution Value, string Label, int? Width, int? Height)
{
    public override string ToString() => Label;
}

/// <summary>RDP 颜色深度下拉项。</summary>
public sealed record ColorDepthOption(int Value, string Label, string? Hint = null)
{
    public override string ToString() => Label;
}

/// <summary>RDP 连接质量下拉项。</summary>
public sealed record ConnectionQualityOption(RdpConnectionQuality Value, string Label, string? Hint = null)
{
    public override string ToString() => Label;
}

/// <summary>文件传输通道下拉项。</summary>
public sealed record FileTransferChannelOption(FileTransferChannel Value, string Label, string? Hint = null)
{
    public override string ToString() => Label;
}
