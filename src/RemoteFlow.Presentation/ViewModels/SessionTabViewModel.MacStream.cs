using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

public sealed partial class SessionTabViewModel
{
    /// <summary>是否为 Mac 高速画面（纯 Swift 硬件编解码轻代理）会话。</summary>
    public bool IsMacStream => Session is IMacStreamSessionControl;

    /// <summary>是否为标准 VNC 会话（排除 Mac 高速画面）。</summary>
    public bool IsStandardVnc => ToolProtocol == ProtocolType.Vnc && !IsMacStream;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MacQualityLabel))]
    private MacStreamQuality _macQuality = MacStreamQuality.Balanced;

    public string MacQualityLabel => MacQuality switch
    {
        MacStreamQuality.Smooth => "标清流畅",
        MacStreamQuality.Retina => "超清原画",
        _ => "高清均衡",
    };

    [ObservableProperty]
    private bool _macCtrlToCmd = true;

    [ObservableProperty]
    private string _macTransportMode = "TCP";

    [ObservableProperty]
    private string _macTransportBrushKey = "Text.Secondary";

    [ObservableProperty]
    private string _macTitleBadgeText = string.Empty;

    [ObservableProperty]
    private string _macTitleToolTip = string.Empty;

    [ObservableProperty]
    private string _macStatusBarSummary = string.Empty;

    [ObservableProperty]
    private string _macCodecSummary = "--";

    [ObservableProperty]
    private string _macResolutionFpsText = "--";

    [ObservableProperty]
    private string _macLatencyBreakdownText = "--";

    [ObservableProperty]
    private string _macBitrateText = "--";

    [ObservableProperty]
    private string _macDropFecText = "0 / 0";

    [ObservableProperty]
    private string _macAgentVersionText = "--";

    public event Action<bool>? MacCtrlToCmdChanged;
    public event Action<string, int>? MacShortcutRequested;
    public event Action? MacRestartAgentRequested;
    public event Action? MacOpenStandardVncRequested;

    partial void OnMacCtrlToCmdChanged(bool value) => MacCtrlToCmdChanged?.Invoke(value);

    /// <summary>初始化 Mac 高速画面默认档位（由构造函数调用）。</summary>
    private void InitializeMacStreamState()
    {
        if (!IsMacStream) return;
        MacQuality = Session.Profile.Vnc.MacStream.Quality;
        MacTitleToolTip = $"{Profile.Name} · {Profile.Host}（单击查看连接质量与流遥测）";
    }

    /// <summary>切换 Mac 高速画面画质档位（标题栏 / 全屏药丸 / 标签右键菜单共用）。</summary>
    public void SetMacQuality(MacStreamQuality quality)
    {
        if (Session is not IMacStreamSessionControl ctrl) return;
        MacQuality = quality;
        Session.Profile.Vnc.MacStream.Quality = quality;
        _ = ctrl.SetQualityAsync(quality);
    }

    public void ToggleMacCtrlToCmd() => MacCtrlToCmd = !MacCtrlToCmd;

    public void SendMacShortcut(string code, int mods) => MacShortcutRequested?.Invoke(code, mods);

    public void RequestMacRestartAgent() => MacRestartAgentRequested?.Invoke();

    public void RequestMacOpenStandardVnc() => MacOpenStandardVncRequested?.Invoke();

    /// <summary>由 MacStreamSessionView 在 UI 线程推送实时视频流与编解码遥测。</summary>
    public void UpdateMacTelemetry(
        string transportMode,
        bool isHevc,
        bool isHardwareDecode,
        string rendererName,
        int width,
        int height,
        int fps,
        double encodeMs,
        double decodeMs,
        int rttMs,
        int bitrateKbps,
        int droppedFrames,
        long udpFecRecovered,
        long udpLostFrames,
        string agentVersion,
        string agentBuild)
    {
        if (!IsMacStream) return;

        var isUdp = string.Equals(transportMode, "内网 UDP", StringComparison.Ordinal);
        MacTransportMode = transportMode;
        MacTransportBrushKey = isUdp ? "Status.Success" : "Text.Secondary";

        var shortTransport = isUdp ? "UDP" : transportMode;
        MacTitleBadgeText = rttMs > 0 ? $"{shortTransport} {rttMs}ms" : shortTransport;

        var codecLabel = isHevc ? "HEVC" : "H.264";
        var decMode = isHardwareDecode ? "硬解" : "软解";
        MacCodecSummary = $"{codecLabel} {decMode} · {rendererName}";

        var hasVideo = width > 0 && height > 0;
        MacResolutionFpsText = hasVideo ? $"{width}×{height} · {fps} FPS" : "--";

        var latParts = new List<string>(3);
        if (encodeMs > 0) latParts.Add($"编 {encodeMs:0.0}ms");
        if (decodeMs > 0) latParts.Add($"解 {decodeMs:0.0}ms");
        latParts.Add($"网 {rttMs}ms");
        MacLatencyBreakdownText = string.Join(" · ", latParts);

        var mbps = (bitrateKbps / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        MacBitrateText = bitrateKbps > 0 ? $"{mbps} Mbps" : "--";
        MacDropFecText = isUdp
            ? $"丢帧 {droppedFrames} · FEC 修复 {udpFecRecovered} / 失帧 {udpLostFrames}"
            : $"丢帧 {droppedFrames}";

        MacAgentVersionText = !string.IsNullOrWhiteSpace(agentBuild)
            ? $"v{agentBuild}"
            : (!string.IsNullOrWhiteSpace(agentVersion) ? $"v{agentVersion}" : "--");

        var summaryParts = new List<string>
        {
            transportMode,
            $"{codecLabel} {decMode}",
        };
        if (hasVideo) summaryParts.Add($"{width}×{height}");
        if (fps > 0) summaryParts.Add($"{fps} FPS");
        if (encodeMs > 0) summaryParts.Add($"编 {encodeMs:0.0}ms");
        if (decodeMs > 0) summaryParts.Add($"解 {decodeMs:0.0}ms");
        summaryParts.Add($"网 {rttMs}ms");
        if (bitrateKbps > 0) summaryParts.Add($"{mbps} Mbps");
        if (droppedFrames > 0) summaryParts.Add($"丢帧 {droppedFrames}");

        MacStatusBarSummary = string.Join(" · ", summaryParts);
        MacTitleToolTip = $"{Profile.Name} · {Profile.Host}\n{MacStatusBarSummary}\n单击查看连接质量与流遥测";
    }
}
