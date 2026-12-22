namespace RemoteFlow.Core.Acceleration;

/// <summary>加速通道本机流量接管模式。</summary>
public enum AccelerationMode
{
    /// <summary>免管理员权限：内置纯 MIT Hysteria2 混合（HTTP + SOCKS5h）本地入口 + 系统代理与用户命令行环境变量 + 旁路分流。</summary>
    SystemProxy = 0,

    /// <summary>保留枚举值（兼容旧配置文件；当前版本统一使用系统代理模式）。</summary>
    TunGlobal = 1,
}

/// <summary>加速通道生命周期状态。</summary>
public enum AccelerationState
{
    Idle = 0,
    Deploying = 1,
    Starting = 2,
    Active = 3,
    Stopping = 4,
    Error = 5,
}

/// <summary>
/// 独立的 Hysteria2（QUIC + BBR/Brutal）加速节点元数据。
/// 不保存任何密码或混淆密钥；敏感凭据统一由 <see cref="IAccelerationSecretStore"/> 加密存取。
/// </summary>
public sealed class AccelerationNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string ServerHost { get; set; } = string.Empty;
    public int ServerPort { get; set; } = 8443;
    public string Sni { get; set; } = "localhost";

    /// <summary>远端自签 ECDSA 公钥证书 PEM（非私钥）。客户端强制固定验证此证书，不禁用 TLS 校验。</summary>
    public string CertificatePem { get; set; } = string.Empty;

    /// <summary>证书 DER 的 SHA-256 十六进制指纹，用于展示与一致性核验。</summary>
    public string TlsFingerprintSha256 { get; set; } = string.Empty;

    /// <summary>是否启用开源 Salamander 混淆（密码存于安全存储）。</summary>
    public bool UseSalamanderObfs { get; set; }

    /// <summary>可选 Brutal 上行带宽提示（Mbps）。0 表示使用 QUIC BBR 自适应拥塞控制。</summary>
    public int UpMbps { get; set; }

    /// <summary>可选 Brutal 下行带宽提示（Mbps）。0 表示使用 QUIC BBR 自适应拥塞控制。</summary>
    public int DownMbps { get; set; }

    /// <summary>关联的 SSH 控制面连接 Id（仅用于远端检测、一键部署、BBR 调优与卸载，不参与流量转发）。</summary>
    public Guid? LinkedSshProfileId { get; set; }

    /// <summary>节点所属的代理用户名（仅展示用途，如 DESKTOP-A、alice；为空表示旧版未命名或外部导入）。</summary>
    public string? AccountName { get; set; }

    /// <summary>当前设备是否为该远程代理服务的管理员（true = 首次部署者/云同步主设备；false = 普通接入设备或共享链接导入；null = 旧版兼容）。</summary>
    public bool? IsAdmin { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public AccelerationNode Clone() => (AccelerationNode)MemberwiseClone();
}

/// <summary>加速节点敏感凭据（仅在内存短暂持有，使用后清零或丢弃）。</summary>
public sealed record AccelerationSecret(string Password, string? ObfsPassword = null);

/// <summary>加速通道持久化设置（随 AppSettings 保存，不含任何明文密钥）。</summary>
public sealed class AccelerationSettings
{
    public AccelerationMode Mode { get; set; } = AccelerationMode.SystemProxy;

    /// <summary>本地混合代理监听端口（同端口支持 HTTP CONNECT / HTTP 与 SOCKS5h）。</summary>
    public int LocalMixedPort { get; set; } = 10808;

    /// <summary>新建远程部署时默认选用的 Hysteria2 服务端 UDP 端口。</summary>
    public int DefaultListenPort { get; set; } = 8443;

    /// <summary>是否同步写入当前用户命令行环境变量（HTTP_PROXY / HTTPS_PROXY / ALL_PROXY / NO_PROXY）。默认开启，使浏览器与命令行工具均遵守绕过规则并通过代理转发。</summary>
    public bool SyncCommandLineProxyEnvironment { get; set; } = true;

    /// <summary>直连绕过规则（分号分隔）。默认放行回环与私有内网。</summary>
    public string BypassRules { get; set; } = "localhost;127.*;192.168.*;10.*;172.16.*;<local>";

    /// <summary>当前选中的加速节点 Id。</summary>
    public Guid? ActiveNodeId { get; set; }

    /// <summary>已配置的加速节点列表。</summary>
    public List<AccelerationNode> Nodes { get; set; } = [];

    public AccelerationSettings Clone() => new()
    {
        Mode = Mode,
        LocalMixedPort = LocalMixedPort,
        DefaultListenPort = DefaultListenPort,
        SyncCommandLineProxyEnvironment = SyncCommandLineProxyEnvironment,
        BypassRules = BypassRules,
        ActiveNodeId = ActiveNodeId,
        Nodes = Nodes.Select(n => n.Clone()).ToList(),
    };
}

/// <summary>远端 Linux 服务器只读环境与 BBR 状态检测结果。</summary>
public sealed record RemoteBbrStatus(
    string OsPrettyName,
    string Architecture,
    string KernelVersion,
    string CongestionControl,
    string DefaultQdisc,
    int? SlowStartAfterIdle,
    int? MtuProbing,
    long? RmemMax,
    long? WmemMax,
    bool ServiceInstalled,
    bool ServiceActive,
    int? ServicePort,
    bool? Udp443Free = null)
{
    public bool IsBbrActive => string.Equals(CongestionControl, "bbr", StringComparison.OrdinalIgnoreCase);
    public bool IsFqActive => string.Equals(DefaultQdisc, "fq", StringComparison.OrdinalIgnoreCase);
    public bool IsOptimized => IsBbrActive && IsFqActive && SlowStartAfterIdle == 0;

    public string Summary =>
        $"{Architecture} · {CongestionControl}/{DefaultQdisc}" +
        (SlowStartAfterIdle == 0 ? " · 保持窗口" : "") +
        (ServiceActive ? $" · 服务运行中 (UDP {ServicePort?.ToString() ?? "?"})"
            : ServiceInstalled ? " · 服务已安装未运行"
            : " · 服务未安装") +
        (Udp443Free == true ? " · UDP 443 空闲" : Udp443Free == false ? " · UDP 443 已占用" : "");
}

/// <summary>通过 SSH 控制面一键部署 Hysteria2 服务端（可选 Linux BBR 调优）的参数。</summary>
public sealed record AccelerationDeployOptions(
    int ListenPort = 8443,
    bool EnableBbr = true,
    bool UseSalamanderObfs = false,
    int UpMbps = 0,
    int DownMbps = 0,
    string? NodeName = null);

/// <summary>远端部署完成后的非敏感元数据与新生成的密钥（立即加密入库，不得记录日志）。</summary>
public sealed record AccelerationDeployResult(
    AccelerationNode Node,
    AccelerationSecret Secret,
    RemoteBbrStatus Status,
    string? FirewallHint);

/// <summary>状态变更事件载荷（不含密码、URL 或流量内容）。</summary>
public sealed class AccelerationStateChangedEventArgs(
    AccelerationState previousState,
    AccelerationState newState,
    string? errorMessage = null,
    string? progressMessage = null) : EventArgs
{
    public AccelerationState PreviousState { get; } = previousState;
    public AccelerationState NewState { get; } = newState;
    public string? ErrorMessage { get; } = errorMessage;
    public string? ProgressMessage { get; } = progressMessage;
}

/// <summary>加速通道运行时只读快照，供状态栏和设置页展示。</summary>
public sealed record AccelerationStatusSnapshot(
    AccelerationState State,
    AccelerationMode Mode,
    string? ActiveNodeName,
    int? LocalMixedPort,
    string? ErrorMessage);

/// <summary>加速通道本机端到端隧道探测结果。</summary>
public sealed record AccelerationProbeResult(bool Success, long ElapsedMs, string Message);

/// <summary>远程 Hysteria2 服务端上的单个代理用户（密钥仅在管理/分享期间短暂驻留内存，绝不落盘或记日志）。</summary>
public sealed record RemoteProxyUser(string Name, string Password);

/// <summary>远程代理服务单个用户的实时在线活动统计（不含目标域名/URL，仅聚合连接数与流量）。</summary>
public sealed record RemoteProxyUserActivity(
    string Name,
    int ActiveConnections,
    long UploadBytes,
    long DownloadBytes,
    int ClientIpCount)
{
    public bool IsOnline => ActiveConnections > 0;
}

/// <summary>单台管理员主机的实时在线用户汇总快照（按 SshProfileId 隔离，互不串台）。</summary>
public sealed record RemoteProxyOnlineSummary(
    Guid SshProfileId,
    Guid NodeId,
    string ServerName,
    int ServerPort,
    bool MonitoringEnabled,
    int OnlineUserCount,
    int AuthorizedUserCount,
    int TotalActiveConnections,
    IReadOnlyList<RemoteProxyUserActivity> OnlineUsers,
    DateTimeOffset UpdatedAtUtc)
{
    public bool HasOnlineUsers => MonitoringEnabled && OnlineUserCount > 0;
}

/// <summary>远程服务器上未部署或已卸载 RemoteFlow 网络代理服务（配置不存在，退出码 20）。</summary>
public sealed class RemoteProxyServiceNotDeployedException(string message) : InvalidOperationException(message);

/// <summary>远程 Hysteria2 服务端的配置、多用户与实时在线状态快照。</summary>
public sealed record RemoteServerUsersSnapshot(
    string ServerHost,
    int ListenPort,
    string Sni,
    string CertificatePem,
    string TlsFingerprintSha256,
    bool UseSalamanderObfs,
    string? ObfsPassword,
    int UpMbps,
    int DownMbps,
    IReadOnlyList<RemoteProxyUser> Users,
    IReadOnlyList<RemoteProxyUserActivity>? Activities = null,
    bool OnlineMonitoringEnabled = false);
