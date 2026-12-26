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
    bool CursorHiddenHint);

/// <summary>Windows 高速画面协议常量与默认参数。</summary>
public static class WinStreamProtocol
{
    public const int ProtocolVersion = 1;
    public const int DefaultMaxPayloadBytes = 1260;

    public static (int MaxWidth, int MaxHeight, int TargetFps, int BitrateKbps) GetQualityProfile(WinStreamQuality quality) =>
        quality switch
        {
            WinStreamQuality.Smooth => (1280, 720, 60, 6_000),
            // Balanced 默认对齐当下主流 2.5K/1440p 桌面与局域网直连带宽：此前 1920×1080@10Mbps 会把
            // 2558×1288 原生屏压到 1920×966，观感明显发糊。弱网/中继仍可手动切到 Smooth。
            WinStreamQuality.Balanced => (2560, 1440, 60, 28_000),
            WinStreamQuality.Ultra => (3840, 2160, 60, 50_000),
            _ => (2560, 1440, 60, 28_000),
        };
}
