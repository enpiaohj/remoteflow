namespace RemoteFlow.Core.MacStream;

/// <summary>Mac 高速画面轻代理协议常量。</summary>
public static class MacStreamProtocol
{
    /// <summary>轻代理对外语义版本号（遵循 Semantic Versioning 三段正式版本号）。</summary>
    public const string AgentVersion = "0.2.12";

    /// <summary>
    /// 轻代理内置正式版本号：会话握手时与远端 Mac 轻代理回报的 agentBuild 比对，
    /// 落后时在会话顶部提醒一键更新。
    /// </summary>
    public const string CurrentAgentBuild = "0.2.12";

    /// <summary>归一化高速画面远程显示缩放比例（0 = 自动跟随本地显示器，其余支持 100 / 125 / 150 / 175 / 200%）。</summary>
    public static int NormalizeDisplayScalePercent(int percent) => percent switch
    {
        <= 0 => 0,
        < 113 => 100,
        < 138 => 125,
        < 163 => 150,
        < 188 => 175,
        _ => 200,
    };

    /// <summary>解析远程分辨率预设字符串（如 <c>"1920x1080"</c>）；为空或无效返回 false。</summary>
    public static bool TryParseResolutionPreset(string? preset, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(preset)) return false;
        var sep = preset.IndexOfAny(['x', 'X', '×']);
        if (sep <= 0 || sep >= preset.Length - 1) return false;
        if (!int.TryParse(preset[..sep].Trim(), out var w) || !int.TryParse(preset[(sep + 1)..].Trim(), out var h))
            return false;
        if (w < 800 || w > 5120 || h < 480 || h > 2880)
            return false;
        width = w & ~1;
        height = h & ~1;
        return true;
    }

    /// <summary>标准系统缩放档位（与 Windows 11 显示设置 / macOS HiDPI 常用比例对齐）。</summary>
    private static readonly int[] StandardScaleTiers = [100, 125, 150, 175, 200];

    /// <summary>
    /// 基于光学密度守恒与远程桌面人因工程计算「自动（推荐）」的最佳远程缩放百分比：
    /// <list type="number">
    ///   <item>光学守恒：结合本地显示器缩放比例 <paramref name="localDpiScale"/> 与目标分辨率在本地画布内的等比缩放比，确保远程文字物理尺寸与本地一致；</item>
    ///   <item>档位对齐：量化至标准系统缩放档位（100% / 125% / 150% / 175% / 200%）；</item>
    ///   <item>舒适工作区下限（≥ 1440 × 850 逻辑像素）：防止窗口模式（叠加本地标签栏与远程菜单栏/任务栏）或较小预设被过度放大导致画面局促；</item>
    ///   <item>超高分辨率上限保护（&gt; 2560 × 1440 逻辑像素）：防止未开启缩放的 4K/5K 画面文字过小，自动提升至 2560×1440 级舒适密度（不误触 3440×1440 带鱼屏）。</item>
    /// </list>
    /// </summary>
    public static int ResolveOptimalDisplayScalePercent(
        int targetWidth,
        int targetHeight,
        int canvasPhysicalWidth,
        int canvasPhysicalHeight,
        double localDpiScale)
    {
        if (targetWidth <= 0 || targetHeight <= 0) return 100;
        var clampedLocalScale = double.IsFinite(localDpiScale) ? Math.Clamp(localDpiScale, 1.0, 3.0) : 1.0;

        double fitRatio = 1.0;
        if (canvasPhysicalWidth > 0 && canvasPhysicalHeight > 0)
        {
            fitRatio = Math.Clamp(
                Math.Min((double)canvasPhysicalWidth / targetWidth, (double)canvasPhysicalHeight / targetHeight),
                0.25,
                4.0);
        }

        var opticalPercent = Math.Clamp((clampedLocalScale / fitRatio) * 100.0, 100.0, 200.0);

        var tierIdx = 0;
        var bestDist = double.MaxValue;
        for (var i = 0; i < StandardScaleTiers.Length; i++)
        {
            var dist = Math.Abs(StandardScaleTiers[i] - opticalPercent);
            if (dist < bestDist)
            {
                bestDist = dist;
                tierIdx = i;
            }
        }

        const double MinComfortableLogicalWidth = 1440.0;
        const double MinComfortableLogicalHeight = 850.0;
        while (tierIdx > 0)
        {
            var s = StandardScaleTiers[tierIdx] / 100.0;
            if (targetWidth / s >= MinComfortableLogicalWidth && targetHeight / s >= MinComfortableLogicalHeight)
                break;
            tierIdx--;
        }

        const double MaxComfortableLogicalWidth = 2560.0;
        const double MaxComfortableLogicalHeight = 1440.0;
        while (tierIdx < StandardScaleTiers.Length - 1)
        {
            var s = StandardScaleTiers[tierIdx] / 100.0;
            var logW = targetWidth / s;
            var logH = targetHeight / s;
            if (!(logW > MaxComfortableLogicalWidth && logH > MaxComfortableLogicalHeight))
                break;
            var nextS = StandardScaleTiers[tierIdx + 1] / 100.0;
            if (targetWidth / nextS < MinComfortableLogicalWidth || targetHeight / nextS < MinComfortableLogicalHeight)
                break;
            tierIdx++;
        }

        return StandardScaleTiers[tierIdx];
    }

    /// <summary>将配置缩放（0 = 自动）解析为实际应用的缩放百分比。</summary>
    public static int ResolveEffectiveDisplayScalePercent(
        int configuredScalePercent,
        int targetWidth,
        int targetHeight,
        int canvasPhysicalWidth,
        int canvasPhysicalHeight,
        double localDpiScale)
    {
        var norm = NormalizeDisplayScalePercent(configuredScalePercent);
        return norm > 0
            ? norm
            : ResolveOptimalDisplayScalePercent(targetWidth, targetHeight, canvasPhysicalWidth, canvasPhysicalHeight, localDpiScale);
    }

    /// <summary>将标准分辨率预设字符串格式化为微软风格显示标签（如 <c>"2560x1440"</c> → <c>"2560 × 1440"</c>）。</summary>
    public static string FormatResolutionPresetLabel(string? preset)
        => TryParseResolutionPreset(preset, out var w, out var h) ? $"{w} × {h}" : string.Empty;

    /// <summary>归一化 Mac 高速画面目标刷新率：0 = 自动跟随远端屏幕，其余支持 60 / 90 / 120 FPS。</summary>
    public static int NormalizeRefreshRate(int fps) => fps switch
    {
        <= 0 => 0,
        < 75 => 60,
        < 105 => 90,
        _ => 120,
    };

    /// <summary>解析轻代理旧式修订号（如 <c>0.2.0-r40</c> → 40）；不匹配返回 0。</summary>
    public static int ParseRevisionNumber(string? build)
    {
        if (string.IsNullOrWhiteSpace(build)) return 0;
        var idx = build.LastIndexOf("-r", StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + 2 >= build.Length) return 0;
        return int.TryParse(build[(idx + 2)..], out var rev) ? rev : 0;
    }

    /// <summary>解析主.次.补丁三段语义版本号，失败返回 null。</summary>
    public static Version? ParseCoreVersion(string? build)
    {
        if (string.IsNullOrWhiteSpace(build)) return null;
        var s = build.Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash];
        return Version.TryParse(s, out var v) ? v : null;
    }

    /// <summary>判断远端 Mac 轻代理版本号是否落后于当前客户端内置版本。</summary>
    public static bool IsAgentBuildOutdated(string? reportedBuild)
    {
        if (string.IsNullOrWhiteSpace(reportedBuild)) return false;
        var curVer = ParseCoreVersion(CurrentAgentBuild);
        var repVer = ParseCoreVersion(reportedBuild);
        if (curVer is not null && repVer is not null)
        {
            var cmp = repVer.CompareTo(curVer);
            if (cmp != 0) return cmp < 0;
            var curRev = ParseRevisionNumber(CurrentAgentBuild);
            var repRev = ParseRevisionNumber(reportedBuild);
            if (curRev > 0 && repRev > 0) return repRev < curRev;
            if (curRev == 0 && repRev > 0) return true;
            if (curRev > 0 && repRev == 0) return false;
            return false;
        }

        var fallbackCurRev = ParseRevisionNumber(CurrentAgentBuild);
        var fallbackRepRev = ParseRevisionNumber(reportedBuild);
        if (fallbackCurRev > 0 && fallbackRepRev > 0) return fallbackRepRev < fallbackCurRev;
        return !string.Equals(reportedBuild.Trim(), CurrentAgentBuild, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Mac 高速画面（H.264 硬件编码）画质与带宽档位。</summary>
public enum MacStreamQuality
{
    /// <summary>流畅（外网 / SSH 跳转推荐）：1x 逻辑分辨率（≤1440px）、30 FPS、4 Mbps。</summary>
    Smooth = 0,

    /// <summary>均衡（默认）：最高 1920px、60 FPS、8 Mbps。</summary>
    Balanced = 1,

    /// <summary>高清 Retina：原生 2x（最高 3840px）、60 FPS、16 Mbps。</summary>
    Retina = 2,
}

/// <summary>
/// 挂在 VNC 连接下的 Mac 高速画面（H.264 轻代理）元数据。
/// 不保存认证令牌；令牌由 <see cref="IMacStreamSecretStore"/>（Windows DPAPI）加密独立存储。
/// </summary>
public sealed class MacStreamOptions
{
    /// <summary>表示用户显式选择「无（不关联）」Mac SSH 连接的哨兵值（与 null「自动匹配」区分，零迁移兼容云同步）。</summary>
    public static readonly Guid UnlinkedSshId = Guid.Empty;

    /// <summary>是否默认启用 Mac 高速画面（H.264）。关闭或未部署时走标准 VNC。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 用于 SSH 控制面部署 / 检测 / 卸载轻代理的关联 SSH 连接 Id：
    /// <list type="bullet">
    ///   <item><c>null</c>：按主机地址自动匹配同主机 SSH 连接；</item>
    ///   <item><see cref="UnlinkedSshId"/>（<see cref="Guid.Empty"/>）：显式「无（不关联）」，仅在安装/维护代理时按需选择；</item>
    ///   <item>具体连接 Guid：显式绑定该 SSH 连接。</item>
    /// </list>
    /// </summary>
    public Guid? LinkedSshProfileId { get; set; }

    /// <summary>用户是否显式选择了「无（不关联）」Mac SSH 连接。</summary>
    public bool IsSshExplicitlyUnlinked => LinkedSshProfileId == UnlinkedSshId;

    /// <summary>Mac 轻代理监听的 TLS TCP 端口（默认 15900，支持直连与 SSH 跳转主机转发）。</summary>
    public int StreamPort { get; set; } = 15900;

    /// <summary>默认画质与带宽档位。</summary>
    public MacStreamQuality Quality { get; set; } = MacStreamQuality.Balanced;

    /// <summary>目标刷新率（0 = 自动跟随远端屏幕，支持 60 / 90 / 120 FPS）。</summary>
    public int TargetFps { get; set; }

    /// <summary>是否启用单层高刷真彩模式（提高硬件编码码率与质量权重并禁用静态 PNG 图层切换，实现动静零闪屏）。</summary>
    public bool SingleLayerHighRefresh { get; set; }

    /// <summary>是否自动匹配本地显示分辨率（默认开启；优先切换物理显示模式，无匹配时启用原生虚拟显示器并镜像，关闭或断开后自动恢复原始显示设置）。</summary>
    public bool AdaptResolution { get; set; } = true;

    /// <summary>指定远程目标分辨率预设（空字符串 = 遵循 <see cref="AdaptResolution"/>；如 <c>"1920x1080"</c>、<c>"2560x1440"</c>、<c>"3840x2160"</c>）。</summary>
    public string ResolutionPreset { get; set; } = string.Empty;

    /// <summary>远程显示缩放百分比（0 = 自动跟随本地显示器缩放，支持 100 / 125 / 150 / 175 / 200）。</summary>
    public int DisplayScalePercent { get; set; }

    /// <summary>Mac 轻代理自签 ECDSA 公钥证书 PEM（客户端强制钉扎指纹）。</summary>
    public string CertificatePem { get; set; } = string.Empty;

    /// <summary>证书 DER 的 SHA-256 十六进制指纹。</summary>
    public string TlsFingerprintSha256 { get; set; } = string.Empty;

    /// <summary>最近部署的轻代理版本号。</summary>
    public string AgentVersion { get; set; } = string.Empty;

    public bool IsDeployed =>
        StreamPort is >= 1 and <= 65535 &&
        !string.IsNullOrWhiteSpace(TlsFingerprintSha256);

    public MacStreamOptions Clone() => (MacStreamOptions)MemberwiseClone();
}

/// <summary>Mac 轻代理认证令牌（仅保存在平台安全存储，绝不写入连接库或日志）。</summary>
public sealed record MacStreamSecret(string AuthToken);

/// <summary>通过 SSH 只读检查远端 Mac 环境、轻代理与 TCC 权限的状态结果。</summary>
public sealed record MacStreamProbeStatus(
    string OsVersion,
    string Architecture,
    bool HasSwiftCompiler,
    bool AgentInstalled,
    bool AgentRunning,
    int? ListenPort,
    bool? ScreenRecordingGranted,
    bool? AccessibilityGranted,
    string? AgentBuild = null)
{
    public bool IsAppleSilicon => string.Equals(Architecture, "arm64", StringComparison.OrdinalIgnoreCase);

    public string Summary
    {
        get
        {
            var verTag = string.IsNullOrWhiteSpace(AgentBuild) ? string.Empty : $" v{AgentBuild}";
            var parts = new List<string> { $"{OsVersion} ({Architecture})" };
            parts.Add(AgentRunning ? $"轻代理{verTag}运行中 (TCP {ListenPort?.ToString() ?? "?"})"
                : AgentInstalled ? $"轻代理{verTag}已安装未运行"
                : "尚未部署轻代理");
            if (ScreenRecordingGranted is not null)
                parts.Add(ScreenRecordingGranted.Value ? "屏幕录制已授权" : "待授权屏幕录制");
            if (AccessibilityGranted is not null)
                parts.Add(AccessibilityGranted.Value ? "辅助功能已授权" : "待授权辅助功能");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>通过 SSH 部署 Mac 轻代理后的返回结果。</summary>
public sealed record MacStreamDeployResult(
    int ListenPort,
    string CertificatePem,
    string TlsFingerprintSha256,
    string AgentVersion,
    MacStreamSecret Secret,
    MacStreamProbeStatus Status);

/// <summary>Mac 高速画面会话的实时遥测统计。</summary>
public sealed record MacStreamStats(
    double Fps,
    int BitrateKbps,
    int DroppedFrames,
    int RttMs,
    int Width,
    int Height,
    bool ScreenRecordingGranted,
    bool AccessibilityGranted,
    double EncodeMs = 0);

/// <summary>远端 Mac 的硬件锚定全球唯一设备身份信息（基于 IOPlatformUUID）。</summary>
public sealed record MacStreamDeviceIdentity(
    string ClientDeviceId,
    string DeviceCode,
    string HostName,
    Guid? ServerDeviceId = null,
    bool VerifiedOnline = false,
    string? DiagnosticNote = null);

/// <summary>推送至远端 Mac 轻代理的 P2P 跨网直连配置（经 SSH stdin umask 077 安全落盘，绝不记日志）。</summary>
public sealed record MacStreamP2pDeployConfig(
    string BaseUrl,
    Guid UserId,
    string AppId,
    int KeyVersion,
    string ClientDeviceId,
    string RefreshToken,
    string VmkBase64,
    bool AllowMacStream = true,
    bool AllowVnc = true,
    bool AllowSsh = true,
    string? CustomStunServers = null);
