namespace RemoteFlow.Core.MacStream;

/// <summary>Mac 高速画面轻代理协议常量。</summary>
public static class MacStreamProtocol
{
    /// <summary>轻代理对外语义版本号（遵循 v0.1.0 起步规则）。</summary>
    public const string AgentVersion = "0.1.0";

    /// <summary>
    /// 轻代理内置构建修订标识：每次修改 RemoteFlowMacAgent.swift 或图标后递增，
    /// 会话握手时与远端 Mac 轻代理回报的 agentBuild 比对，落后时在会话顶部提醒一键更新。
    /// </summary>
    public const string CurrentAgentBuild = "0.1.0-r5";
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
    /// <summary>是否默认启用 Mac 高速画面（H.264）。关闭或未部署时走标准 VNC。</summary>
    public bool Enabled { get; set; }

    /// <summary>用于 SSH 控制面部署 / 检测 / 卸载轻代理的关联 SSH 连接 Id（可为空，连接本身不依赖它）。</summary>
    public Guid? LinkedSshProfileId { get; set; }

    /// <summary>Mac 轻代理监听的 TLS TCP 端口（默认 15900，支持直连与 SSH 跳转主机转发）。</summary>
    public int StreamPort { get; set; } = 15900;

    /// <summary>默认画质与带宽档位。</summary>
    public MacStreamQuality Quality { get; set; } = MacStreamQuality.Balanced;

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
    bool? AccessibilityGranted)
{
    public bool IsAppleSilicon => string.Equals(Architecture, "arm64", StringComparison.OrdinalIgnoreCase);

    public string Summary
    {
        get
        {
            var parts = new List<string> { $"{OsVersion} ({Architecture})" };
            parts.Add(AgentRunning ? $"轻代理运行中 (TCP {ListenPort?.ToString() ?? "?"})"
                : AgentInstalled ? "轻代理已安装未运行"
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
