namespace RemoteFlow.Core.Models;

/// <summary>应用主题。</summary>
public enum AppTheme
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>窗口材质（玻璃外观）。</summary>
public enum WindowMaterial
{
    /// <summary>纯色：不使用系统材质。</summary>
    Solid = 0,

    /// <summary>云母（Mica）：随桌面壁纸淡淡透色，最克制。</summary>
    Mica = 1,

    /// <summary>亚克力（Acrylic）：模糊透出窗口后方内容，玻璃感最强。</summary>
    Acrylic = 2
}

/// <summary>关闭主窗口时的行为。</summary>
public enum WindowCloseBehavior
{
    /// <summary>退出应用。</summary>
    Exit = 0,

    /// <summary>最小化到系统托盘。</summary>
    MinimizeToTray = 1
}

/// <summary>标题栏会话标签的呈现方式。</summary>
public enum SessionTabLayout
{
    /// <summary>自动折叠：标题栏放得下就逐个显示标签，放不下时折叠成「当前会话」下拉选择器。</summary>
    AutoCollapse = 0,

    /// <summary>横向滚动（类似 Excel 工作表）：标签始终逐个显示，放不下时两端出现左右箭头，可滚动切换。</summary>
    Scroll = 1
}

/// <summary>全屏悬浮工具条（药丸）的初始水平位置。用户拖动过之后以拖动位置为准。</summary>
public enum SessionPillPosition
{
    Center = 0,
    Left = 1,
    Right = 2
}

/// <summary>日期格式。</summary>
public enum AppDateFormat
{
    System = 0,
    Dash = 1,
    Slash = 2,
    Chinese = 3
}

/// <summary>时间格式。</summary>
public enum AppTimeFormat
{
    Hour24 = 0,
    Hour12 = 1
}

/// <summary>
/// 首页标题下方那行日期的详略程度。一个下拉即预览，取代原先「显示时间 / 显示秒 /
/// 显示星期 / 显示周数 / 显示顺序」五个分散控件。
/// </summary>
public enum HomeDateLine
{
    /// <summary>只有日期。例：<c>2026年9月8日</c></summary>
    DateOnly = 0,

    /// <summary>日期 + 时间。例：<c>2026年9月8日 · 22:30</c></summary>
    DateTime = 1,

    /// <summary>日期 + 星期 + 时间。例：<c>2026年9月8日 周一 · 22:30</c></summary>
    DateWeekdayTime = 2,

    /// <summary>完整：日期 + 星期 + 周数 + 时间。例：<c>2026年9月8日 周一 · 第37周 · 22:30</c></summary>
    Full = 3
}

/// <summary>
/// 主窗口**初始**尺寸的预置档位。高分屏、普通屏、笔记本适合的大小差得远，写死一个值
/// 总有一头不合适，所以做成可选项放进设置。「跟随屏幕」按可用区域比例算，其余是固定值
/// —— 固定值实际使用时仍会被夹进当前屏幕的可用区域，选「大」也不会在小屏上超出。
/// </summary>
public enum WindowSizePreset
{
    /// <summary>跟随屏幕：可用区域的 72% 宽 / 78% 高。</summary>
    Auto = 0,

    /// <summary>大 —— 适合高分辨率外接显示器。</summary>
    Large = 1,

    /// <summary>中 —— 常规桌面。</summary>
    Medium = 2,

    /// <summary>小 —— 笔记本 / 小屏。</summary>
    Compact = 3
}

/// <summary>
/// 应用级设置。持久化为独立 JSON 文件，写入采用原子替换，避免异常退出导致配置损坏。
/// </summary>
public sealed class AppSettings
{
    // ── 常规 ──────────────────────────────────────────────
    public bool LaunchOnStartup { get; set; }

    public WindowCloseBehavior CloseBehavior { get; set; } = WindowCloseBehavior.Exit;

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>
    /// 窗口材质（玻璃外观）：主窗口使用系统材质（Windows 11 Mica / Acrylic），面板为半透明；
    /// 对话框与浮层在非纯色时统一使用亚克力。系统不支持（Windows 11 22H2 以下）时自动保持纯色；
    /// 关闭系统透明效果、节能模式等场景由系统改画纯色兜底。
    /// </summary>
    public WindowMaterial WindowMaterial { get; set; } = WindowMaterial.Acrylic;

    /// <summary>
    /// 玻璃外观的透明度，0（最不透明）～100（最透明），默认 50。仅在非纯色材质下生效；
    /// 越透明玻璃感越强，但窗口后方内容过亮或过暗时文字对比度会下降。
    /// </summary>
    public int WindowTransparency { get; set; } = 50;

    /// <summary>主窗口初始尺寸预置。见 <see cref="WindowSizePreset"/>。</summary>
    public WindowSizePreset WindowSize { get; set; } = WindowSizePreset.Auto;

    /// <summary>界面语言。V0.1 仅提供简体中文，保留字段以便后续 i18n。</summary>
    public string Language { get; set; } = "zh-CN";

    // ── 日期与时间 ─────────────────────────────────────────
    public AppDateFormat DateFormat { get; set; } = AppDateFormat.Chinese;
    public AppTimeFormat TimeFormat { get; set; } = AppTimeFormat.Hour24;

    /// <summary>首页标题下方日期行的详略程度。默认「完整」≈ 旧版全开时的效果。</summary>
    public HomeDateLine HomeDateLine { get; set; } = HomeDateLine.Full;

    /// <summary>是否已展示过「全屏工具条自动隐藏」的首次提示。</summary>
    public bool SessionFullScreenHintShown { get; set; }

    // ── 全屏悬浮工具条（药丸）───────────────────────────────
    /// <summary>窗口最大化档：鼠标在屏幕（内容区）顶沿需悬停多久才唤出药丸。0 = 立即唤出。</summary>
    public int PillRevealDelayWindowFullMs { get; set; } = 1500;

    /// <summary>窗口最大化档：鼠标离开药丸 / 停留感应区后多久收起。0 = 立即收起。</summary>
    public int PillHideDelayWindowFullMs { get; set; } = 900;

    /// <summary>完全全屏档：顶沿悬停唤出延迟。语义同窗口最大化档。</summary>
    public int PillRevealDelayScreenFullMs { get; set; } = 1500;

    /// <summary>完全全屏档：鼠标离开后收起延迟。语义同窗口最大化档。</summary>
    public int PillHideDelayScreenFullMs { get; set; } = 900;

    /// <summary>全屏悬浮工具条的初始水平位置（左 / 中 / 右）。默认居中。</summary>
    public SessionPillPosition SessionPillPosition { get; set; } = SessionPillPosition.Center;

    // ── 会话 ──────────────────────────────────────────────
    /// <summary>标题栏会话标签的呈现方式。默认自动折叠，仅在标题栏放不下时才折叠。</summary>
    public SessionTabLayout SessionTabLayout { get; set; } = SessionTabLayout.AutoCollapse;

    /// <summary>关闭一个仍在连接 / 已连接的会话前先确认，避免误点 × 丢掉进行中的连接。</summary>
    public bool ConfirmCloseSession { get; set; } = true;

    /// <summary>不在前台的终端会话发出响铃或终端通知时，在标签上标记提醒，窗口不在前台时闪烁任务栏。</summary>
    public bool TerminalAttentionAlerts { get; set; } = true;

    /// <summary>应用程序窗口不在前台时，终端提醒同时发送 Windows 通知。依赖 <see cref="TerminalAttentionAlerts"/>。</summary>
    public bool TerminalAttentionNotifications { get; set; } = true;

    /// <summary>启动时，若上次退出时还开着会话，提示是否重新打开这些会话。</summary>
    public bool OfferRestoreSessions { get; set; } = true;

    /// <summary>
    /// 启动时直接重新打开上次退出时还开着的会话，不再询问（Windows 首页改版后新增，默认关）。
    /// 关闭时，这些会话显示在首页「恢复上次的会话」卡片里，点一下恢复。
    /// </summary>
    public bool AutoRestoreSessions { get; set; }

    /// <summary>
    /// 上次退出时仍开着的会话所对应的连接 Id（只存 Id，不含任何凭据）。启动提示恢复后清空。
    /// </summary>
    public List<string> LastSessionProfileIds { get; set; } = [];

    /// <summary>启动或新建连接后默认打开的页面。</summary>
    public LandingPage DefaultLandingPage { get; set; } = LandingPage.Connections;

    /// <summary>用户是否已关闭首页底部的安全提示横幅。</summary>
    public bool HomeSecurityTipDismissed { get; set; }

    /// <summary>
    /// 「我的连接」里被折叠的分组 Id（字符串形式）。分组默认展开，只记录例外，
    /// 这样新建的分组自然是展开状态。
    /// </summary>
    public List<string> CollapsedGroupIds { get; set; } = [];

    /// <summary>首页“需要注意”里已忽略的条目键。同一台设备再次失败、或凭据更新后又过期时是新键，会重新提醒。</summary>
    public List<string> DismissedAttentionKeys { get; set; } = [];

    /// <summary>
    /// 连接工作台列表各列的宽度（键：Name / Host / Proto / Tags / Group / Presence / Recent）。
    /// 只记录用户拖动调整过的列，没有记录的列用默认宽度。
    /// </summary>
    public Dictionary<string, double> ConnectionColumnWidths { get; set; } = [];

    /// <summary>是否已完成默认分组种子（首启）。用于区分「真·首次安装」与「用户已删光分组」，
    /// 避免删光后每次启动又自动复活默认组。</summary>
    public bool DefaultGroupSeedDone { get; set; }

    // ── RDP 默认值 ────────────────────────────────────────
    public RdpDisplayMode RdpDefaultDisplayMode { get; set; } = RdpDisplayMode.FitToWindow;
    public bool RdpDefaultRedirectClipboard { get; set; } = true;
    public bool RdpDefaultRedirectAudio { get; set; }
    public bool RdpDefaultUseMultimon { get; set; }

    /// <summary>RDP 连接超时（秒），作用于所有 RDP 连接。默认 120，与 mstsc 一致；取值范围见 <see cref="RdpConnectionTimeoutMin"/> ~ <see cref="RdpConnectionTimeoutMax"/>。</summary>
    public int RdpConnectionTimeoutSeconds { get; set; } = RdpConnectionTimeoutDefault;

    public const int RdpConnectionTimeoutDefault = 120;
    public const int RdpConnectionTimeoutMin = 10;
    public const int RdpConnectionTimeoutMax = 600;

    // ── 日志 ──────────────────────────────────────────────
    /// <summary>日志级别。默认「信息」；排查连接问题时可切到「调试」（记录更多连接过程细节，日志文件会更大），改动立即生效。</summary>
    public AppLogLevel LogLevel { get; set; } = AppLogLevel.Information;

    // ── SSH 默认值 ────────────────────────────────────────
    public string SshDefaultEncoding { get; set; } = "UTF-8";
    public string SshFontFamily { get; set; } = "Cascadia Mono, Consolas, 微软雅黑";
    public int SshFontSize { get; set; } = 14;
    public int SshDefaultKeepAliveSeconds { get; set; } = 30;
    public string SshDefaultTerminalType { get; set; } = "xterm-256color";

    /// <summary>SSH 终端配色主题。默认 Dark Gray（深灰）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SshTerminalTheme SshTerminalTheme
    {
        get => SshUsePowerShellColors ? SshTerminalTheme.Campbell : StoredSshTerminalTheme;
        set
        {
            SshUsePowerShellColors = value == SshTerminalTheme.Campbell;
            StoredSshTerminalTheme = SshUsePowerShellColors ? SshTerminalTheme.DarkGray : value;
        }
    }

    /// <summary>
    /// <see cref="SshTerminalTheme"/> 落盘用的值，只会是旧版本认识的主题名。旧版本读到不认识的名字会解析失败、
    /// 整份设置回退为默认值，因此后加的主题另用开关记录（旧版本忽略未知字段，回退后看到的是 Dark Gray）。
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("SshTerminalTheme")]
    public SshTerminalTheme StoredSshTerminalTheme { get; set; } = SshTerminalTheme.DarkGray;

    /// <summary>SSH 终端使用 PowerShell 同款配色。</summary>
    public bool SshUsePowerShellColors { get; set; }

    /// <summary>SSH / VNC 会话连接后意外中断时自动重新连接（最多 5 次）。默认开启。</summary>
    public bool AutoReconnectDroppedSessions { get; set; } = true;

    /// <summary>已在 PowerShell 会话里关掉「不支持交互式程序」的提示条。</summary>
    public bool PowerShellInteractiveHintDismissed { get; set; }

    /// <summary>多行粘贴时先确认，避免误把多行命令直接执行。</summary>
    public bool SshConfirmMultilinePaste { get; set; } = true;

    /// <summary>大文本粘贴时先警告。</summary>
    public bool SshWarnLargePaste { get; set; } = true;

    /// <summary>
    /// 粘贴时使用括号模式（bracketed paste）：告知远端「这是粘贴」，使 bash 5.1+ 等
    /// readline 不把多行内容逐行执行，并给出粘贴高亮。关闭后粘贴内容直接回显，
    /// 不再出现粘贴高亮，但多行粘贴会被 shell 逐行立即执行（有误执行风险）。
    /// </summary>
    public bool SshBracketedPaste { get; set; } = true;

    /// <summary>SSH 终端中 Shift+Enter 发送换行符（等同 Ctrl+J），供命令行工具换行而不提交。</summary>
    public bool SshShiftEnterNewline { get; set; } = true;

    /// <summary>允许远端程序经 OSC 52 写入本机剪贴板（只写不读，且仅限正在查看的会话）。</summary>
    public bool SshAllowRemoteClipboard { get; set; } = true;

    // ── VNC 默认值 ────────────────────────────────────────
    public VncScaleMode VncDefaultScaleMode { get; set; } = VncScaleMode.FitToWindow;
    public bool VncDefaultViewOnly { get; set; }
    public bool VncDefaultSharedConnection { get; set; } = true;

    /// <summary>新建 VNC 连接默认开启「剪贴板同步（远端 → 本机）」。</summary>
    public bool VncDefaultClipboardToLocal { get; set; } = true;

    /// <summary>新建 VNC 连接默认开启「剪贴板同步（本机 → 远端）」。</summary>
    public bool VncDefaultClipboardFromLocal { get; set; } = true;

    // ── 安全 ──────────────────────────────────────────────
    /// <summary>连接历史保留天数。0 表示不自动清理。</summary>
    public int HistoryRetentionDays { get; set; }

    // ── 云同步 ────────────────────────────────────────────
    /// <summary>
    /// AppsCloud 服务地址（API 根，末尾带斜杠）。默认指向正式部署域名，
    /// 该域名专用于同步服务、不设 PathBase。已配置时 UI 锁定该字段，
    /// 需要连自建 / 内网实例时由用户勾选解锁再改。
    /// </summary>
    public string CloudBaseUrl { get; set; } = "https://sync.appscloud.cn/";

    /// <summary>是否已启用云同步（登录过 AppsCloud 且本地保留会话）。</summary>
    public bool CloudSyncEnabled { get; set; }

    /// <summary>上次登录的邮箱，回填到登录框省得重输。「清除此设备云数据」时一并清空。</summary>
    public string CloudEmail { get; set; } = string.Empty;

    /// <summary>
    /// 上一次同步所用 Vault 的标识（服务端 VaultId）。用于识别「Vault 被重建 / 换账号」：
    /// 与当前 Vault 不一致时清空本地同步指针，避免客户端永远以为「已同步」而不再推拉。
    /// </summary>
    public string CloudVaultId { get; set; } = string.Empty;

    /// <summary>本机云设备标识（首次登录时生成的稳定 Guid 字符串）。清除云数据时一并清空。</summary>
    public string CloudDeviceId { get; set; } = string.Empty;

    // ── 数据 ──────────────────────────────────────────────
    /// <summary>数据库文件所在目录。留空表示使用默认的 %LOCALAPPDATA%\RemoteFlow。</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>会话区最大并发 Tab 数，用于防止异常情况下无限创建重复连接。</summary>
    public int MaxConcurrentSessions { get; set; } = 20;

    /// <summary>
    /// 连接工作台是否自动探测连接的可达性（TCP 单步、并发受限）。
    /// 关闭后「在线状态」列回到未探测态，可随时用列表工具条的「探测」手动触发。
    /// </summary>
    public bool PresenceProbeEnabled { get; set; } = true;

    /// <summary>
    /// 自动检查更新（启动后及运行期间定期访问发布源，只提示、不自动下载）。默认开启，可在「关于」里关闭。
    /// </summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>「自动检查更新默认开启」是否已对本设置文件应用过（只应用一次，见 JsonSettingsStore）。</summary>
    public bool AutoCheckDefaultApplied { get; set; }

    // ── 高性能加速通道（Hysteria2 / QUIC + BBR，独立于 SSH 转发）──
    /// <summary>加速通道非敏感配置与节点列表（密钥由 DPAPI 安全存储独立保存）。</summary>
    public Acceleration.AccelerationSettings Acceleration { get; set; } = new();

    // ── P2P 点对点直连与用户自有中继（appscloud.cn 纯信令协调）──
    /// <summary>P2P 被控模式白名单与自有中继非敏感配置（中继共享密钥由安全存储独立保存）。</summary>
    public P2p.P2pSettings P2p { get; set; } = new();

    // ── 高速画面（WinStream / MacStream）默认画质与全屏 HUD 记忆 ──
    /// <summary>Windows 高速画面全局默认画质（新设备或未单独记忆过的设备生效）。</summary>
    public WinStream.WinStreamQuality DefaultWinStreamQuality { get; set; } = WinStream.WinStreamQuality.Balanced;

    /// <summary>Mac 高速画面全局默认画质（新设备或未单独记忆过的设备生效）。</summary>
    public MacStream.MacStreamQuality DefaultMacStreamQuality { get; set; } = MacStream.MacStreamQuality.Balanced;

    /// <summary>按设备（P2P 设备 ID 或连接 Profile ID）记住的最近一次高速画面画质，确保自动发现设备也能跨会话持久记忆。</summary>
    public Dictionary<string, string> FastStreamDeviceQualities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的最近一次高速画面目标刷新率（0=自动 / 60 / 90 / 120 / 144）。</summary>
    public Dictionary<string, int> FastStreamDeviceRefreshRates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的是否开启「单层高刷真彩（零切换）」模式。</summary>
    public Dictionary<string, bool> FastStreamDeviceSingleLayerModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的是否开启「适配本机分辨率」模式。</summary>
    public Dictionary<string, bool> FastStreamDeviceAdaptResolutionModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的高速画面指定远程分辨率预设（空字符串表示跟随自动/原始模式）。</summary>
    public Dictionary<string, string> FastStreamDeviceResolutionPresets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的高速画面远程显示缩放比例（0 = 自动跟随本地显示器缩放，支持 100/125/150/175/200）。</summary>
    public Dictionary<string, int> FastStreamDeviceDisplayScales { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>全屏胶囊条是否展开实时遥测参数（延迟 / FPS / 码率），默认展开，可一键收起。</summary>
    public bool FullScreenHudExpanded { get; set; } = true;

    /// <summary>高速画面解码兼容模式（自动优先硬解 / 兼容模式禁用混合解码器 / 强制软件解码）。</summary>
    public StreamDecoderMode StreamDecoderMode { get; set; } = StreamDecoderMode.Auto;

    // ── 文件传输位置记忆（仅本机持久，不参与云同步）────────────────────
    /// <summary>最近一次文件传输使用的本机目录（新连接无专属记录时作为默认起点）。</summary>
    public string LastFileTransferLocalDirectory { get; set; } = string.Empty;

    /// <summary>按设备（P2P 设备 ID 或连接 Profile ID）记住的最后一次文件传输本机目录。</summary>
    public Dictionary<string, string> FileTransferLastLocalDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按设备记住的最后一次文件传输远端目录。</summary>
    public Dictionary<string, string> FileTransferLastRemoteDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.CollapsedGroupIds = [.. CollapsedGroupIds];
        copy.DismissedAttentionKeys = [.. DismissedAttentionKeys];
        copy.ConnectionColumnWidths = new(ConnectionColumnWidths);
        copy.LastSessionProfileIds = [.. LastSessionProfileIds];
        copy.FastStreamDeviceQualities = new(FastStreamDeviceQualities ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FastStreamDeviceRefreshRates = new(FastStreamDeviceRefreshRates ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FastStreamDeviceSingleLayerModes = new(FastStreamDeviceSingleLayerModes ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FastStreamDeviceAdaptResolutionModes = new(FastStreamDeviceAdaptResolutionModes ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FastStreamDeviceResolutionPresets = new(FastStreamDeviceResolutionPresets ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FastStreamDeviceDisplayScales = new(FastStreamDeviceDisplayScales ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FileTransferLastLocalDirectories = new(FileTransferLastLocalDirectories ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.FileTransferLastRemoteDirectories = new(FileTransferLastRemoteDirectories ?? new(), StringComparer.OrdinalIgnoreCase);
        copy.Acceleration = Acceleration.Clone();
        copy.P2p = (P2p ?? new P2p.P2pSettings()).Clone();
        return copy;
    }
}

/// <summary>高速画面解码兼容模式（针对不同 GPU 驱动与虚拟机环境）。</summary>
public enum StreamDecoderMode
{
    /// <summary>自动：优先 GPU 硬件解码，连续异常时自动回落至软件解码。</summary>
    Auto = 0,

    /// <summary>兼容模式：禁用 Chromium D3D11 混合解码器封装，规避双显卡/老旧核显退化卡顿（重启生效）。</summary>
    Compatible = 1,

    /// <summary>强制软解：跳过 GPU 硬解直接使用软件解码，适合老旧显卡驱动或虚拟机黑屏/花屏场景。</summary>
    ForceSoftware = 2,
}

/// <summary>进程级高速画面解码兼容模式共享状态（供 WebView2 环境初始化与已打开会话即时同步读取）。</summary>
public static class StreamDecoderRuntime
{
    private static int _currentMode = (int)StreamDecoderMode.Auto;

    public static StreamDecoderMode CurrentMode
    {
        get => (StreamDecoderMode)Volatile.Read(ref _currentMode);
        set => Volatile.Write(ref _currentMode, (int)value);
    }

    public static string ToWireMode(StreamDecoderMode? mode = null) => (mode ?? CurrentMode) switch
    {
        StreamDecoderMode.ForceSoftware => "software",
        StreamDecoderMode.Compatible => "compatible",
        _ => "auto",
    };
}

/// <summary>应用日志级别（用户可选）。日志内容始终脱敏，不含密码与密钥。</summary>
public enum AppLogLevel
{
    /// <summary>信息：记录运行与连接的关键事件（默认）。</summary>
    Information = 0,

    /// <summary>调试：额外记录连接过程与控件属性等细节，用于排查问题。</summary>
    Debug = 1,
}
