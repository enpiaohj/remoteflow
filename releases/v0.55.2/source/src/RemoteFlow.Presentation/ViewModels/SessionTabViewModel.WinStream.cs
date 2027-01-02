using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.WinStream;

namespace RemoteFlow.Presentation.ViewModels;

public sealed partial class SessionTabViewModel
{
    /// <summary>是否为 Windows 高速画面（DXGI + 硬件编码 + 相对鼠标游戏模式）会话。</summary>
    public bool IsWinStream => Session is IWinStreamSessionControl;

    /// <summary>是否支持「游戏鼠标模式」（Windows 高速画面原生 Raw Input，或经典 RDP 轻量相对鼠标兜底）。</summary>
    public bool SupportsGameMouseMode => IsWinStream || ToolProtocol == ProtocolType.Rdp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WinStreamQualityLabel))]
    [NotifyPropertyChangedFor(nameof(WinStreamQualityShortLabel))]
    [NotifyPropertyChangedFor(nameof(FastStreamQualityShortLabel))]
    private WinStreamQuality _winStreamQuality = WinStreamQuality.Balanced;

    public string WinStreamQualityLabel => WinStreamQuality switch
    {
        WinStreamQuality.Smooth => "流畅优先",
        WinStreamQuality.Ultra => "超清原画",
        _ => "高清均衡",
    };

    public string WinStreamQualityShortLabel => WinStreamQuality switch
    {
        WinStreamQuality.Smooth => "流畅",
        WinStreamQuality.Ultra => "超清",
        _ => "高清",
    };

    /// <summary>高速画面（Windows/Mac 通用）紧凑画质标签，供全屏胶囊条与精致工具条复用。</summary>
    public string FastStreamQualityShortLabel
    {
        get
        {
            var baseLabel = IsMacStream ? MacQualityShortLabel : WinStreamQualityShortLabel;
            if (StreamTargetFps >= 90)
                return $"{baseLabel} · {StreamTargetFps}Hz";
            if (StreamSingleLayerHighRefresh)
                return $"{baseLabel} · 真彩";
            return baseLabel;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FastStreamQualityShortLabel))]
    private int _streamTargetFps;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FastStreamQualityShortLabel))]
    private bool _streamSingleLayerHighRefresh;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamResolutionMenuHeader))]
    private bool _streamAdaptResolution = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamResolutionMenuHeader))]
    private string _streamResolutionPreset = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamDisplayScaleMenuHeader))]
    [NotifyPropertyChangedFor(nameof(StreamAutoScaleOptionToolTip))]
    private int _streamDisplayScalePercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamDisplayScaleMenuHeader))]
    [NotifyPropertyChangedFor(nameof(StreamAutoScaleOptionToolTip))]
    private int _resolvedAutoDisplayScalePercent;

    public string StreamResolutionMenuHeader
    {
        get
        {
            if (MacStreamProtocol.TryParseResolutionPreset(StreamResolutionPreset, out var rw, out var rh))
                return $"显示分辨率：{rw} × {rh}";
            return StreamAdaptResolution ? "显示分辨率：自动" : "显示分辨率：远程默认";
        }
    }

    public string StreamDisplayScaleMenuHeader
    {
        get
        {
            if (StreamDisplayScalePercent > 0) return $"缩放：{StreamDisplayScalePercent}%";
            return ResolvedAutoDisplayScalePercent > 0
                ? $"缩放：自动（{ResolvedAutoDisplayScalePercent}%）"
                : "缩放：自动";
        }
    }

    public string StreamAutoScaleOptionToolTip
        => ResolvedAutoDisplayScalePercent > 0
            ? $"根据客户端缩放与窗口分辨率自动匹配最佳比例（当前 {ResolvedAutoDisplayScalePercent}%）"
            : "根据客户端缩放与窗口分辨率自动匹配最佳比例";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameMouseLabel))]
    [NotifyPropertyChangedFor(nameof(GameMouseToolTip))]
    [NotifyPropertyChangedFor(nameof(GameMouseBrushKey))]
    private bool _isGameMouseMode;

    public string GameMouseLabel => IsWinStream
        ? (IsGameMouseMode ? "游戏中 (Ctrl+Alt+G)" : "游戏鼠标")
        : (IsGameMouseMode ? "已锁定 (Ctrl+Alt+G)" : "锁定光标");

    public string GameMouseToolTip => IsWinStream
        ? (IsGameMouseMode
            ? "游戏鼠标模式已开启（虚拟 HID / Raw Input 相对位移）· 按 Ctrl+Alt+G 退出"
            : "游戏鼠标模式（Raw Input 相对位移 + 指针锁定，支持 3D 视角 · Ctrl+Alt+G）")
        : (IsGameMouseMode
            ? "RDP 窗口光标锁定已开启 · 按 Ctrl+Alt+G 退出（玩 3D 游戏请用「Windows 高速画面」）"
            : "锁定光标在 RDP 窗口内（玩 3D 游戏请改用「Windows 高速画面」）");

    public string GameMouseBrushKey => IsGameMouseMode ? "Brand.Default" : "Text.Primary";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamAudioLabel))]
    [NotifyPropertyChangedFor(nameof(StreamAudioIconKey))]
    [NotifyPropertyChangedFor(nameof(StreamAudioBrushKey))]
    [NotifyPropertyChangedFor(nameof(StreamAudioToolTip))]
    private bool _isStreamAudioMuted;

    public string StreamAudioLabel => IsStreamAudioMuted ? "已静音" : "声音";
    public string StreamAudioIconKey => IsStreamAudioMuted ? "Ui.SpeakerMute" : "Ui.Speaker";
    public string StreamAudioBrushKey => IsStreamAudioMuted ? "Text.Tertiary" : "Text.Primary";
    public string StreamAudioToolTip => IsStreamAudioMuted ? "远端声音已静音 · 单击开启声音" : "远端声音已开启 · 单击静音";

    public event Action<bool>? StreamAudioMuteChanged;

    public enum StreamMicPhase
    {
        Off = 0,
        Connecting = 1,
        InstallingDriver = 2,
        Active = 3,
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreamMicEnabled))]
    [NotifyPropertyChangedFor(nameof(ShowStreamMicLabel))]
    [NotifyPropertyChangedFor(nameof(StreamMicLabel))]
    [NotifyPropertyChangedFor(nameof(StreamMicIconKey))]
    [NotifyPropertyChangedFor(nameof(StreamMicBrushKey))]
    [NotifyPropertyChangedFor(nameof(StreamMicToolTip))]
    private StreamMicPhase _micPhase = StreamMicPhase.Off;

    public bool IsStreamMicEnabled => MicPhase == StreamMicPhase.Active;
    public bool ShowStreamMicLabel => MicPhase != StreamMicPhase.Off;
    public string StreamMicLabel => MicPhase switch
    {
        StreamMicPhase.Active => "麦克风",
        StreamMicPhase.Connecting => "连接中…",
        StreamMicPhase.InstallingDriver => "安装中…",
        _ => string.Empty,
    };
    public string StreamMicIconKey => MicPhase == StreamMicPhase.Off ? "Ui.MicOff" : "Ui.Mic";
    public string StreamMicBrushKey => MicPhase == StreamMicPhase.Off ? "Text.Tertiary" : "Brand.Default";
    public string StreamMicToolTip => MicPhase switch
    {
        StreamMicPhase.Active => "本地麦克风重定向已启用\n单击以关闭远程音频输入",
        StreamMicPhase.Connecting => "正在启用本地麦克风重定向…",
        StreamMicPhase.InstallingDriver => "正在远程安装虚拟音频驱动程序，请在远程画面中完成管理员身份验证",
        _ => "将本地麦克风重定向至远程设备\n单击以启用音频输入",
    };

    public event Action<bool>? StreamMicEnabledChanged;

    public void SetStreamMicPhase(StreamMicPhase phase)
    {
        if (MicPhase == phase) return;
        MicPhase = phase;
    }

    public void ForceStreamMicDisabled() => SetStreamMicPhase(StreamMicPhase.Off);

    /// <summary>全屏胶囊条实时遥测参数（延迟 / FPS / 码率 / 编码）展开态，可一键显示或隐藏（对标 UU 悬浮条）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullScreenHudToggleIconKey))]
    [NotifyPropertyChangedFor(nameof(FullScreenHudToggleToolTip))]
    private bool _fullScreenHudExpanded = true;

    public string FullScreenHudToggleIconKey => FullScreenHudExpanded ? "Ui.Hide" : "Ui.Reveal";
    public string FullScreenHudToggleToolTip => FullScreenHudExpanded ? "隐藏实时延迟与帧率参数" : "显示实时延迟与帧率参数";

    [ObservableProperty]
    private string _fullScreenHudRttText = "--ms";

    [ObservableProperty]
    private string _fullScreenHudFpsText = "-- FPS";

    [ObservableProperty]
    private string _fullScreenHudBitrateText = "--";

    [ObservableProperty]
    private string _fullScreenHudCodecText = "--";

    [ObservableProperty]
    private string _fastStreamLatencyBrushKey = "Status.Success";

    public event Action<bool>? FullScreenHudExpandedChanged;

    [RelayCommand]
    private void ToggleFullScreenHud()
    {
        FullScreenHudExpanded = !FullScreenHudExpanded;
        FullScreenHudExpandedChanged?.Invoke(FullScreenHudExpanded);
    }

    /// <summary>用户切换任意高速画面画质时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, string>? StreamQualityPersisted;

    /// <summary>用户切换目标刷新率时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, int>? StreamRefreshRatePersisted;

    /// <summary>用户切换单层高刷真彩模式时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, bool>? StreamSingleLayerPersisted;

    /// <summary>用户切换「适配本机分辨率」时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, bool>? StreamAdaptResolutionPersisted;

    /// <summary>用户切换指定远程分辨率预设时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, string>? StreamResolutionPresetPersisted;

    /// <summary>用户切换远程显示缩放比例时通知主视图模型按设备持久化记忆。</summary>
    public event Action<ConnectionProfile, int>? StreamDisplayScalePersisted;

    /// <summary>分辨率或显示缩放变更时通知当前视图立即上报最新物理视口与缩放倍率。</summary>
    public event Action? StreamDisplaySettingsChanged;

    /// <summary>用户点击「设为所有高速设备默认画质」时通知主视图模型保存全局默认。</summary>
    public event Action<bool, string>? StreamDefaultQualityRequested;

    /// <summary>初始化 Windows 高速画面记住的默认画质、刷新率与单层真彩偏好（由构造函数调用）。</summary>
    private void InitializeWinStreamState()
    {
        if (!IsWinStream) return;
        WinStreamQuality = Session.Profile.Rdp.WinStreamQuality;
        StreamTargetFps = WinStreamProtocol.NormalizeRefreshRate(Session.Profile.Rdp.WinStreamTargetFps);
        StreamSingleLayerHighRefresh = Session.Profile.Rdp.WinStreamSingleLayerHighRefresh;
        StreamAdaptResolution = Session.Profile.Rdp.WinStreamAdaptResolution;
        StreamResolutionPreset = Session.Profile.Rdp.WinStreamResolutionPreset ?? string.Empty;
        StreamDisplayScalePercent = MacStreamProtocol.NormalizeDisplayScalePercent(Session.Profile.Rdp.WinStreamDisplayScalePercent);
        if (StreamAdaptResolution && string.IsNullOrEmpty(StreamResolutionPreset))
            VncScale = VncScaleMode.Original;
        WinStreamPatchStatusText = StreamSingleLayerHighRefresh
            ? "单层高刷真彩"
            : (WinStreamQuality == WinStreamQuality.Smooth ? "流畅档关闭" : "自动启用");
        WinStreamTitleToolTip = $"{Title} · {TargetAddressDisplay}（单击查看连接质量与流遥测）";
    }

    /// <summary>按延迟阈值映射语义色：&lt;35ms 绿、35~85ms 琥珀、&gt;85ms 红。</summary>
    /// <summary>按传输路径类型与实时 RTT 映射语义色，清晰区分直连 UDP、自有 UDP 中继与 SSH TCP 隧道。</summary>
    public static string ResolveTransportBrushKey(string transportMode, int rttMs)
    {
        if (string.Equals(transportMode, "自有中继", StringComparison.Ordinal))
        {
            if (rttMs >= 95) return "Status.Danger";
            if (rttMs >= 50) return "Status.Warning";
            return "Brand.Default";
        }
        if (string.Equals(transportMode, "SSH 隧道", StringComparison.Ordinal)
            || string.Equals(transportMode, "内网 TCP", StringComparison.Ordinal))
        {
            if (rttMs >= 110) return "Status.Danger";
            if (rttMs >= 60) return "Status.Warning";
            return "Text.Secondary";
        }
        var isFastUdp = transportMode.Contains("UDP", StringComparison.OrdinalIgnoreCase)
            || transportMode.StartsWith("P2P", StringComparison.OrdinalIgnoreCase);
        return ResolveLatencyBrushKey(rttMs, isFastUdp);
    }

    public static string ResolveLatencyBrushKey(int rttMs, bool isFastUdp = true)
    {
        if (rttMs >= 85) return "Status.Danger";
        if (rttMs >= 35) return "Status.Warning";
        return isFastUdp ? "Status.Success" : "Text.Secondary";
    }

    [RelayCommand]
    private void ToggleStreamAudio()
    {
        if (!IsWinStream && !IsMacStream) return;
        IsStreamAudioMuted = !IsStreamAudioMuted;
        if (Session is IWinStreamSessionControl winCtrl)
            _ = winCtrl.SetAudioMutedAsync(IsStreamAudioMuted);
        else if (Session is IMacStreamSessionControl macCtrl)
            _ = macCtrl.SetAudioMutedAsync(IsStreamAudioMuted);
        StreamAudioMuteChanged?.Invoke(IsStreamAudioMuted);
    }

    [RelayCommand]
    private void ToggleStreamMic()
    {
        if (!IsFastStream) return;
        // 不在此处提前切 Active（避免驱动未装时图标先闪烁再回弹），由会话视图按实际握手结果驱动 MicPhase 状态机。
        var wantEnable = MicPhase is StreamMicPhase.Off or StreamMicPhase.InstallingDriver;
        StreamMicEnabledChanged?.Invoke(wantEnable);
    }

    [ObservableProperty]
    private string _winStreamTitleBadgeText = string.Empty;

    [ObservableProperty]
    private string _winStreamTitleToolTip = string.Empty;

    [ObservableProperty]
    private string _winStreamStatusBarSummary = string.Empty;

    [ObservableProperty]
    private string _winStreamTransportMode = "P2P UDP";

    [ObservableProperty]
    private string _winStreamTransportBrushKey = "Status.Success";

    [ObservableProperty]
    private string _winStreamCodecSummary = "--";

    [ObservableProperty]
    private string _winStreamResolutionFpsText = "--";

    [ObservableProperty]
    private string _winStreamLatencyBreakdownText = "--";

    [ObservableProperty]
    private string _winStreamBitrateText = "--";

    [ObservableProperty]
    private string _winStreamDropFecText = "0 / 0";

    [ObservableProperty]
    private string _winStreamPatchStatusText = "自动启用";

    private double _winStreamDecodeMs;

    /// <summary>最近一次 P2P 实时链路 RTT（ms），供连接质量详情 Flyout 直接展示真实直连延迟而非探测 127.0.0.1。</summary>
    public int? WinStreamLastRttMs { get; private set; }
    public double? WinStreamLastJitterMs { get; private set; }
    public long WinStreamLastLostFrames { get; private set; }
    public DateTime? WinStreamLastTelemetryAt { get; private set; }

    /// <summary>用户点击标题栏按钮或触发命令切换游戏鼠标模式时通知视图层。</summary>
    public event Action<bool>? GameMouseModeRequested;
    public event Action? WinStreamRefreshFrameRequested;
    public event Action? WinStreamOpenStandardRdpRequested;

    [RelayCommand]
    private void ToggleGameMouseMode()
    {
        if (!SupportsGameMouseMode) return;
        GameMouseModeRequested?.Invoke(!IsGameMouseMode);
    }

    public void SetGameMouseModeVisual(bool active) => IsGameMouseMode = active;

    public void RequestWinStreamRefreshFrame()
    {
        if (Session is IWinStreamSessionControl ctrl)
            _ = ctrl.RequestKeyFrameAsync();
        WinStreamRefreshFrameRequested?.Invoke();
    }

    public void RequestWinStreamOpenStandardRdp() => WinStreamOpenStandardRdpRequested?.Invoke();

    public void SetWinStreamDecodeMs(double decodeMs) => _winStreamDecodeMs = decodeMs;

    public void SetWinStreamQuality(WinStreamQuality quality)
    {
        if (Session is not IWinStreamSessionControl ctrl) return;
        WinStreamQuality = quality;
        Session.Profile.Rdp.WinStreamQuality = quality;
        WinStreamPatchStatusText = StreamSingleLayerHighRefresh
            ? "单层高刷真彩"
            : (quality == WinStreamQuality.Smooth ? "流畅档关闭" : "自动启用");
        _ = ctrl.SetQualityAsync(quality);
        StreamQualityPersisted?.Invoke(Session.Profile, quality.ToString());
    }

    public void SetStreamRefreshRate(int targetFps)
    {
        if (Session is IWinStreamSessionControl winCtrl)
        {
            var norm = WinStreamProtocol.NormalizeRefreshRate(targetFps);
            StreamTargetFps = norm;
            Session.Profile.Rdp.WinStreamTargetFps = norm;
            _ = winCtrl.SetRefreshRateAsync(norm);
            StreamRefreshRatePersisted?.Invoke(Session.Profile, norm);
        }
        else if (Session is IMacStreamSessionControl macCtrl)
        {
            var norm = MacStreamProtocol.NormalizeRefreshRate(targetFps);
            StreamTargetFps = norm;
            Session.Profile.Vnc.MacStream.TargetFps = norm;
            _ = macCtrl.SetRefreshRateAsync(norm);
            StreamRefreshRatePersisted?.Invoke(Session.Profile, norm);
        }
    }

    public void ToggleStreamSingleLayerHighRefresh()
    {
        var next = !StreamSingleLayerHighRefresh;
        StreamSingleLayerHighRefresh = next;
        if (Session is IWinStreamSessionControl winCtrl)
        {
            Session.Profile.Rdp.WinStreamSingleLayerHighRefresh = next;
            WinStreamPatchStatusText = next
                ? "单层高刷真彩"
                : (WinStreamQuality == WinStreamQuality.Smooth ? "流畅档关闭" : "自动启用");
            _ = winCtrl.SetSingleLayerHighRefreshAsync(next);
            StreamSingleLayerPersisted?.Invoke(Session.Profile, next);
        }
        else if (Session is IMacStreamSessionControl macCtrl)
        {
            Session.Profile.Vnc.MacStream.SingleLayerHighRefresh = next;
            _ = macCtrl.SetSingleLayerHighRefreshAsync(next);
            StreamSingleLayerPersisted?.Invoke(Session.Profile, next);
        }
    }

    public void ToggleStreamAdaptResolution(int viewportWidth = 0, int viewportHeight = 0, double scaleFactor = 1.0)
        => SetStreamResolutionMode(!StreamAdaptResolution, preset: string.Empty, viewportWidth, viewportHeight, scaleFactor);

    public void SetStreamResolutionMode(bool adaptResolution, string preset = "", int viewportWidth = 0, int viewportHeight = 0, double scaleFactor = 1.0)
    {
        var normPreset = MacStreamProtocol.TryParseResolutionPreset(preset, out var pw, out var ph)
            ? $"{pw}x{ph}"
            : string.Empty;
        if (!string.IsNullOrEmpty(normPreset))
            adaptResolution = true;

        StreamAdaptResolution = adaptResolution;
        StreamResolutionPreset = normPreset;
        if (!adaptResolution)
            StreamDisplayScalePercent = 0;

        // 匹配客户端窗口自动切 1:1 零重采样；固定分辨率预设或使用远程默认分辨率时等比适应窗口（避免溢出滚动条）。
        SetVncScale(adaptResolution && string.IsNullOrEmpty(normPreset) ? VncScaleMode.Original : VncScaleMode.FitToWindow);

        if (Session is IWinStreamSessionControl winCtrl)
        {
            Session.Profile.Rdp.WinStreamAdaptResolution = adaptResolution;
            Session.Profile.Rdp.WinStreamResolutionPreset = normPreset;
            if (!adaptResolution)
            {
                Session.Profile.Rdp.WinStreamDisplayScalePercent = 0;
                _ = winCtrl.SetAdaptResolutionAsync(false, 0, 0, 1.0);
                StreamDisplayScalePersisted?.Invoke(Session.Profile, 0);
            }
            else if (viewportWidth >= 640 && viewportHeight >= 480 && StreamDisplaySettingsChanged is null)
                _ = winCtrl.SetAdaptResolutionAsync(true, !string.IsNullOrEmpty(normPreset) ? pw : viewportWidth, !string.IsNullOrEmpty(normPreset) ? ph : viewportHeight, StreamDisplayScalePercent > 0 ? StreamDisplayScalePercent / 100.0 : scaleFactor);
            StreamAdaptResolutionPersisted?.Invoke(Session.Profile, adaptResolution);
            StreamResolutionPresetPersisted?.Invoke(Session.Profile, normPreset);
        }
        else if (Session is IMacStreamSessionControl macCtrl)
        {
            Session.Profile.Vnc.MacStream.AdaptResolution = adaptResolution;
            Session.Profile.Vnc.MacStream.ResolutionPreset = normPreset;
            if (!adaptResolution)
            {
                Session.Profile.Vnc.MacStream.DisplayScalePercent = 0;
                _ = macCtrl.SetAdaptResolutionAsync(false, 0, 0, 1.0);
                StreamDisplayScalePersisted?.Invoke(Session.Profile, 0);
            }
            else if (viewportWidth >= 640 && viewportHeight >= 480 && StreamDisplaySettingsChanged is null)
                _ = macCtrl.SetAdaptResolutionAsync(true, !string.IsNullOrEmpty(normPreset) ? pw : viewportWidth, !string.IsNullOrEmpty(normPreset) ? ph : viewportHeight, StreamDisplayScalePercent > 0 ? StreamDisplayScalePercent / 100.0 : scaleFactor);
            StreamAdaptResolutionPersisted?.Invoke(Session.Profile, adaptResolution);
            StreamResolutionPresetPersisted?.Invoke(Session.Profile, normPreset);
        }

        // 启用适配或切换分辨率预设时，交由绑定视图读取真实物理视口与最佳缩放后一次性原子下发，
        // 彻底避免先发默认 1.0x 再发实际缩放触发二次虚拟显示器重建与短暂闪断。
        StreamDisplaySettingsChanged?.Invoke();
    }

    public void SetStreamDisplayScalePercent(int percent)
    {
        var norm = MacStreamProtocol.NormalizeDisplayScalePercent(percent);
        StreamDisplayScalePercent = norm;
        if (norm > 0 && !StreamAdaptResolution && Session is IMacStreamSessionControl)
        {
            // macOS 远端需经 HiDPI 虚拟屏才能调整缩放；Windows 远端支持在「远程默认」分辨率下独立调整系统 DPI 缩放
            StreamAdaptResolution = true;
            Session.Profile.Vnc.MacStream.AdaptResolution = true;
            StreamAdaptResolutionPersisted?.Invoke(Session.Profile, true);
        }

        if (Session is IWinStreamSessionControl)
            Session.Profile.Rdp.WinStreamDisplayScalePercent = norm;
        else if (Session is IMacStreamSessionControl)
            Session.Profile.Vnc.MacStream.DisplayScalePercent = norm;

        StreamDisplayScalePersisted?.Invoke(Session.Profile, norm);
        StreamDisplaySettingsChanged?.Invoke();
    }

    public void SaveCurrentQualityAsGlobalDefault()
    {
        if (IsWinStream)
            StreamDefaultQualityRequested?.Invoke(true, WinStreamQuality.ToString());
        else if (IsMacStream)
            StreamDefaultQualityRequested?.Invoke(false, MacQuality.ToString());
    }

    public void UpdateWinStreamTelemetry(WinStreamStats stats)
    {
        if (!IsWinStream) return;
        var codec = stats.IsHevc ? "HEVC" : "H.264";
        var hw = stats.IsHardwareEncode ? "硬编" : "软编";
        var mbps = (stats.BitrateKbps / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        WinStreamTransportMode = stats.TransportMode;
        ApplyFastStreamRoute(stats.TransportMode, stats.TransportEndpoint);
        WinStreamTransportBrushKey = ResolveTransportBrushKey(stats.TransportMode, stats.RttMs);
        FastStreamLatencyBrushKey = WinStreamTransportBrushKey;
        WinStreamTitleBadgeText = $"{stats.TransportMode} {stats.RttMs}ms";
        FullScreenHudRttText = $"{stats.RttMs}ms";
        FullScreenHudFpsText = $"{stats.Fps} FPS";
        FullScreenHudBitrateText = stats.BitrateKbps > 0 ? $"{mbps}M" : "--";
        FullScreenHudCodecText = codec;
        WinStreamCodecSummary = $"{codec} {hw} · WebGL2";
        WinStreamResolutionFpsText = stats.Width > 0 && stats.Height > 0 ? $"{stats.Width}×{stats.Height} · {stats.Fps} FPS" : "--";
        var latParts = new List<string>(3) { $"编 {stats.EncodeMs:0.0}ms" };
        if (_winStreamDecodeMs > 0) latParts.Add($"解 {_winStreamDecodeMs:0.0}ms");
        latParts.Add($"网 {stats.RttMs}ms");
        WinStreamLatencyBreakdownText = string.Join(" · ", latParts);
        WinStreamBitrateText = stats.BitrateKbps > 0 ? $"{mbps} Mbps" : "--";
        WinStreamDropFecText = $"丢帧 {stats.LostFrames} · FEC 修复 {stats.FecRecovered}";
        var prevRtt = WinStreamLastRttMs;
        WinStreamLastRttMs = stats.RttMs;
        WinStreamLastJitterMs = prevRtt is { } p ? Math.Abs(stats.RttMs - p) : 0;
        WinStreamLastLostFrames = stats.LostFrames;
        WinStreamLastTelemetryAt = DateTime.Now;
        var transportDisplay = (stats.TransportMode is "自有中继" or "SSH 隧道") && !string.IsNullOrWhiteSpace(stats.TransportEndpoint)
            ? $"{stats.TransportMode}（{stats.TransportEndpoint}）"
            : stats.TransportMode;
        WinStreamStatusBarSummary =
            $"{transportDisplay} · {codec} {hw} · {stats.Width}×{stats.Height}@{stats.Fps}fps · 编码 {stats.EncodeMs:0.0}ms · RTT {stats.RttMs}ms · {mbps} Mbps · FEC {stats.FecRecovered} · {VncScalingLabel}";
        WinStreamTitleToolTip = $"{Title} · {TargetAddressDisplay}\n{WinStreamStatusBarSummary}\n单击查看连接质量与流遥测";
        Quality.RefreshFromP2pTelemetryIfApplicable();
    }
}
