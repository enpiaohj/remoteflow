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
    public string FastStreamQualityShortLabel => IsMacStream ? MacQualityShortLabel : WinStreamQualityShortLabel;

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

    /// <summary>用户点击「设为所有高速设备默认画质」时通知主视图模型保存全局默认。</summary>
    public event Action<bool, string>? StreamDefaultQualityRequested;

    /// <summary>初始化 Windows 高速画面记住的默认画质（由构造函数调用）。</summary>
    private void InitializeWinStreamState()
    {
        if (!IsWinStream) return;
        WinStreamQuality = Session.Profile.Rdp.WinStreamQuality;
        WinStreamPatchStatusText = WinStreamQuality == WinStreamQuality.Smooth ? "流畅档关闭" : "自动启用";
        WinStreamTitleToolTip = $"{Title} · {TargetAddressDisplay}（单击查看连接质量与流遥测）";
    }

    /// <summary>按延迟阈值映射语义色：&lt;35ms 绿、35~85ms 琥珀、&gt;85ms 红。</summary>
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
        WinStreamPatchStatusText = quality == WinStreamQuality.Smooth ? "流畅档关闭" : "自动启用";
        _ = ctrl.SetQualityAsync(quality);
        StreamQualityPersisted?.Invoke(Session.Profile, quality.ToString());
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
        var isUdp = stats.TransportMode.Contains("UDP", StringComparison.OrdinalIgnoreCase);
        WinStreamTransportMode = stats.TransportMode;
        WinStreamTransportBrushKey = ResolveLatencyBrushKey(stats.RttMs, isUdp);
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
        WinStreamStatusBarSummary =
            $"{stats.TransportMode} · {codec} {hw} · {stats.Width}×{stats.Height}@{stats.Fps}fps · 编码 {stats.EncodeMs:0.0}ms · RTT {stats.RttMs}ms · {mbps} Mbps · FEC {stats.FecRecovered} · {VncScalingLabel}";
        WinStreamTitleToolTip = $"{Title} · {TargetAddressDisplay}\n{WinStreamStatusBarSummary}\n单击查看连接质量与流遥测";
        Quality.RefreshFromP2pTelemetryIfApplicable();
    }
}
