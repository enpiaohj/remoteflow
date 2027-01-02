namespace RemoteFlow.Core.P2p;

/// <summary>STUN 探测判定的本机 NAT 映射类型。</summary>
public enum P2pNatType
{
    Unknown = 0,
    OpenInternet = 1,
    FullCone = 2,
    RestrictedCone = 3,
    PortRestrictedCone = 4,
    Symmetric = 5,
    UdpBlocked = 6,
}

/// <summary>P2P 候选传输地址类型（按直连优先级排列）。</summary>
public enum P2pCandidateType
{
    Lan = 0,
    Ipv6 = 1,
    Upnp = 2,
    ServerReflexive = 3,
    Relay = 4,
}

/// <summary>P2P 通道最终生效的传输模式。</summary>
public enum P2pTransportMode
{
    LanDirect = 0,
    Ipv6Direct = 1,
    P2pUdp = 2,
    UserRelay = 3,
}

/// <summary>通过 appscloud.cn 协调服投递的信令类型。</summary>
public enum P2pSignalKind
{
    Offer = 0,
    Answer = 1,
    Candidate = 2,
    Bye = 3,
}

/// <summary>单条 P2P 候选地址（明文仅存于客户端内存及 E2EE 密文载荷内）。</summary>
public sealed record P2pCandidate(
    P2pCandidateType Type,
    string Ip,
    int Port,
    int Priority);

/// <summary>本机向协调服上报的在线心跳数据。</summary>
public sealed record P2pPresenceUpdate(
    string DeviceName,
    string Platform,
    string AppVersion,
    string AgentMode,
    IReadOnlyList<string> Capabilities,
    P2pNatType NatType,
    bool HasIpv6,
    int ProtocolVersion = 1);

/// <summary>协调服对在线心跳的确认响应。</summary>
public sealed record P2pPresenceAck(
    Guid DeviceId,
    DateTimeOffset ServerTimeUtc,
    int TtlSeconds,
    string? ObservedIp);

/// <summary>同账号下其他在线且已批准的 P2P 设备。</summary>
public sealed record P2pPeerInfo(
    Guid DeviceId,
    string DeviceName,
    string Platform,
    string AppVersion,
    string AgentMode,
    IReadOnlyList<string> Capabilities,
    P2pNatType NatType,
    bool HasIpv6,
    int ProtocolVersion,
    DateTimeOffset LastSeenUtc,
    string ClientDeviceId = "");

/// <summary>协调服通过 SSE <c>event: peer_changed</c> 实时推送的同账号对端上下线变更。</summary>
public sealed record P2pPeerChangeEvent(
    string Action,
    Guid DeviceId,
    string ClientDeviceId,
    string DeviceName,
    string Platform,
    string AppVersion,
    string AgentMode,
    IReadOnlyList<string> Capabilities,
    P2pNatType NatType,
    bool HasIpv6,
    int ProtocolVersion,
    DateTimeOffset LastSeenUtc);

/// <summary>SSE 长连接事件条目：承载密文信令（signal）或对端实时上下线（peer_changed）。</summary>
public sealed record P2pStreamEvent(
    P2pEncryptedSignal? Signal = null,
    P2pPeerChangeEvent? PeerChange = null);

/// <summary>经 appscloud.cn 协调服投递的端到端加密信令信封（服务端零明文可见）。</summary>
public sealed record P2pEncryptedSignal(
    string SignalId,
    Guid FromDeviceId,
    Guid TargetDeviceId,
    Guid SessionId,
    P2pSignalKind Kind,
    int KeyVersion,
    string Nonce,
    string Ciphertext,
    DateTimeOffset SentAtUtc);

/// <summary>用户自有加密 UDP 中继的一次性会话参数（由控制端通过 E2EE 信令带给被控端）。</summary>
public sealed record P2pRelayOffer(
    string Host,
    int Port,
    string Token);

/// <summary>信令解密后的明文载荷（仅在两端客户端内存中短暂存在）。</summary>
public sealed record P2pSignalPayload(
    string Service,
    uint UdpSessionId,
    string SessionKeyBase64,
    P2pNatType NatType,
    IReadOnlyList<P2pCandidate> Candidates,
    int? BirthdayBasePort = null,
    P2pRelayOffer? Relay = null,
    int? PortStride = null);

/// <summary>双路 STUN 探测的结果。</summary>
public sealed record P2pStunResult(
    P2pNatType NatType,
    string? MappedAddress,
    int MappedPort,
    int? AlternatePort,
    int? PortStride,
    string? ServerUsed);

/// <summary>用户自有中继配置（不含密钥；中继共享密钥单独存入平台安全存储）。</summary>
public sealed class P2pRelayConfig
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 15910;
    public Guid? LinkedSshProfileId { get; set; }

    public bool IsConfigured =>
        Enabled && !string.IsNullOrWhiteSpace(Host) && Port is >= 1 and <= 65535;

    public P2pRelayConfig Clone() => (P2pRelayConfig)MemberwiseClone();
}

/// <summary>应用级 P2P 点对点直连与自有中继配置（非敏感元数据，中继共享密钥由安全存储独立保存）。</summary>
public sealed class P2pSettings
{
    /// <summary>是否开启本机 P2P 被控模式（默认关闭，开启后向 appscloud.cn 上报在线心跳并接受同账号已批准设备的直连）。</summary>
    public bool HostModeEnabled { get; set; }

    /// <summary>被控模式服务白名单：允许直连本机 RDP（127.0.0.1:3389）。</summary>
    public bool AllowRdp { get; set; } = true;

    /// <summary>被控模式服务白名单：允许直连本机 SSH（127.0.0.1:22）。</summary>
    public bool AllowSsh { get; set; }

    /// <summary>被控模式服务白名单：允许直连本机标准 VNC（127.0.0.1:5900）。</summary>
    public bool AllowVnc { get; set; }

    /// <summary>被控模式服务白名单：允许直连本机 Mac 高速画面轻代理（127.0.0.1:15900）。</summary>
    public bool AllowMacStream { get; set; } = true;

    /// <summary>被控模式服务白名单：允许通过 Windows 高速画面（DXGI 硬编 + 游戏鼠标模式）直连本机。</summary>
    public bool AllowWinStream { get; set; } = true;

    /// <summary>被控模式服务白名单：允许经独立 P2P 加密通道浏览与传输本机文件（免开画面 / 免 SSH）。</summary>
    public bool AllowFileTransfer { get; set; } = true;

    /// <summary>可选自定义 STUN 服务器列表（逗号或分号分隔，形如 host:port；留空使用内置多路 STUN）。</summary>
    public string CustomStunServers { get; set; } = string.Empty;

    /// <summary>用户主动在设置里卸载过锁屏与系统弹窗支持服务时置 true，之后启动不再自动弹窗重装。</summary>
    public bool SkipAutoInstallHostService { get; set; }

    /// <summary>
    /// 被控端以管理员权限运行（通过免 UAC 计划任务启动）。开启后输入注入不再被 Windows UIPI 拦截，
    /// 可正常操控以管理员身份运行的游戏 / 启动器 / 任务管理器。仅 Windows 有效。
    /// </summary>
    public bool RunElevated { get; set; }

    /// <summary>用户自有中继配置（BYO Relay，绝不经 appscloud.cn 中继流量）。</summary>
    public P2pRelayConfig Relay { get; set; } = new();

    public IReadOnlyList<string> GetAllowedServices(bool isMacOs)
    {
        var list = new List<string>();
        if (!isMacOs && AllowWinStream) list.Add(P2pServiceWhitelist.WinStream);
        if (!isMacOs && AllowRdp) list.Add(P2pServiceWhitelist.Rdp);
        if (AllowSsh) list.Add(P2pServiceWhitelist.Ssh);
        if (AllowVnc) list.Add(P2pServiceWhitelist.Vnc);
        if (isMacOs && AllowMacStream) list.Add(P2pServiceWhitelist.MacStream);
        if (AllowFileTransfer) list.Add(P2pServiceWhitelist.P2pFile);
        return list;
    }

    public P2pSettings Clone() => new()
    {
        HostModeEnabled = HostModeEnabled,
        AllowRdp = AllowRdp,
        AllowSsh = AllowSsh,
        AllowVnc = AllowVnc,
        AllowMacStream = AllowMacStream,
        AllowWinStream = AllowWinStream,
        AllowFileTransfer = AllowFileTransfer,
        CustomStunServers = CustomStunServers,
        RunElevated = RunElevated,
        Relay = (Relay ?? new P2pRelayConfig()).Clone(),
    };
}

/// <summary>P2P 连接建立后的诊断信息（供 UI 徽章、质量卡片与排障提示使用）。</summary>
public sealed record P2pConnectionDiagnostics(
    P2pTransportMode Mode,
    P2pNatType LocalNatType,
    P2pNatType RemoteNatType,
    string RemoteEndpoint,
    int RttMs,
    bool UsedBirthdayAttack,
    int CandidatesTried);
