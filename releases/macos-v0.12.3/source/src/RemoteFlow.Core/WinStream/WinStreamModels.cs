namespace RemoteFlow.Core.WinStream;

/// <summary>Windows 高速画面画质档位。</summary>
public enum WinStreamQuality
{
    /// <summary>流畅优先（最高 1280×720 / 60 FPS，低码率适配手机热点/弱网）。</summary>
    Smooth = 0,

    /// <summary>高清均衡（最高 1920×1080 / 60 FPS，默认）。</summary>
    Balanced = 1,

    /// <summary>超清原画（原生分辨率 / 60 FPS，高码率适合局域网与 3D/游戏）。</summary>
    Ultra = 2,
}

/// <summary>鼠标控制模式（桌面绝对定位 vs 游戏相对位移）。</summary>
public enum WinStreamMouseMode
{
    /// <summary>标准桌面模式（绝对坐标，光标自由进出窗口）。</summary>
    DesktopAbsolute = 0,

    /// <summary>游戏鼠标模式（Win32 Raw Input 相对位移 + 指针锁定，按 Ctrl+Alt+G 退出）。</summary>
    GameRelative = 1,
}

/// <summary>高速画面实时遥测统计快照。</summary>
public sealed record WinStreamStats(
    int Width,
    int Height,
    int Fps,
    int BitrateKbps,
    int RttMs,
    double EncodeMs,
    bool IsHevc,
    bool IsHardwareEncode,
    string EncoderName,
    string TransportMode,
    long FecRecovered,
    long LostFrames,
    bool CursorHiddenHint,
    string? TransportEndpoint = null);

/// <summary>Windows 高速画面协议常量与默认参数。</summary>
public static class WinStreamProtocol
{
    public const int ProtocolVersion = 1;
    public const int DefaultMaxPayloadBytes = 1260;

    /// <summary>归一化用户选择的刷新率档位：0 = 自动跟随远端屏幕，其余支持 60 / 90 / 120 / 144 FPS。</summary>
    public static int NormalizeRefreshRate(int fps) => fps switch
    {
        <= 0 => 0,
        < 75 => 60,
        < 105 => 90,
        < 132 => 120,
        _ => 144,
    };

    public static (int MaxWidth, int MaxHeight, int TargetFps, int BitrateKbps) GetQualityProfile(WinStreamQuality quality) =>
        quality switch
        {
            // 流畅优先：极速低延迟档（720p60 / 4.5 Mbps，无静态补丁，弱网动态降帧保跟手）。
            WinStreamQuality.Smooth => (1280, 720, 60, 4_500),
            // Balanced 默认对齐当下主流 2.5K/1440p 桌面与局域网直连带宽：此前 1920×1080@10Mbps 会把
            // 2558×1288 原生屏压到 1920×966，观感明显发糊。弱网/中继自动平滑控码与动态帧率。
            WinStreamQuality.Balanced => (2560, 1440, 60, 24_000),
            // 超清原画：原生 4K / 60fps / 50 Mbps 完整保真（绝不主动降分辨率或降帧率）。
            WinStreamQuality.Ultra => (3840, 2160, 60, 50_000),
            _ => (2560, 1440, 60, 24_000),
        };

    /// <summary>
    /// 按画质档位、目标刷新率（60 / 90 / 120 / 144 FPS）与「单层高刷真彩（零切换）」模式计算有效码率与上限，
    /// 保证高刷下每帧拥有充足码率预算，清晰度零折损。
    /// </summary>
    public static (int MaxWidth, int MaxHeight, int TargetFps, int BitrateKbps) ComputeEffectiveProfile(
        WinStreamQuality quality,
        int requestedFps,
        int displayRefreshHz,
        bool singleLayerHighRefresh)
    {
        var (maxW, maxH, baseFps, baseKbps) = GetQualityProfile(quality);
        var normalizedReq = NormalizeRefreshRate(requestedFps);
        var monitorHz = displayRefreshHz is >= 60 and <= 240 ? displayRefreshHz : 60;
        var effectiveFps = normalizedReq > 0
            ? normalizedReq
            : (monitorHz >= 140 ? 144 : monitorHz >= 115 ? 120 : monitorHz >= 85 ? 90 : baseFps);

        // 流畅优先档以低延迟带宽效率优先，最高封顶 90 FPS；高清均衡与超清原画完整放开至 144 FPS。
        if (quality == WinStreamQuality.Smooth && effectiveFps > 90)
            effectiveFps = 90;

        // 按刷新率线性增配码率（亚线性 0.85 次方近似编码冗余收益），高刷单层真彩再叠加 +25% 压低 QP。
        var fpsScale = effectiveFps <= 60 ? 1.0 : Math.Pow(effectiveFps / 60.0, 0.85);
        var singleLayerBoost = singleLayerHighRefresh ? 1.25 : 1.0;
        var capKbps = quality == WinStreamQuality.Smooth ? 12_000 : (quality == WinStreamQuality.Balanced ? 68_000 : 120_000);
        var bitrateKbps = (int)Math.Clamp(Math.Round(baseKbps * fpsScale * singleLayerBoost), baseKbps, capKbps);
        return (maxW, maxH, effectiveFps, bitrateKbps);
    }
}
