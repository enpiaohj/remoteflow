using System.Runtime.CompilerServices;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Core.P2p;

/// <summary>P2P 信令加解密所需的已解锁 Vault 上下文（VMK 不离开 <see cref="IVaultSession"/>）。</summary>
public sealed record P2pVaultContext(Guid UserId, string AppId, int KeyVersion, IVaultSession Session);

/// <summary>提供当前已解锁的云端 Vault 上下文（由 <c>CloudSyncService</c> 实现，单元测试可直接注入 Stub）。</summary>
public interface IP2pVaultContextProvider
{
    bool TryGetVaultContext(out P2pVaultContext context);
}

/// <summary>
/// P2P 协调信令客户端抽象（默认对接 appscloud.cn，绝不承担数据面流量中继）。
/// </summary>
public interface IP2pSignalingClient
{
    /// <summary>上报本机在线心跳与开放的服务能力。</summary>
    Task<P2pPresenceAck> UpdatePresenceAsync(P2pPresenceUpdate update, CancellationToken ct = default);

    /// <summary>主动声明本机下线（退出或关闭被控模式时调用）。</summary>
    Task RemovePresenceAsync(CancellationToken ct = default);

    /// <summary>获取同账号下当前在线的已批准设备列表。</summary>
    Task<IReadOnlyList<P2pPeerInfo>> GetPeersAsync(CancellationToken ct = default);

    /// <summary>向目标设备投递一条端到端加密的信令信封。</summary>
    Task<string> SendSignalAsync(
        Guid targetDeviceId,
        Guid sessionId,
        P2pSignalKind kind,
        int keyVersion,
        string nonceBase64,
        string ciphertextBase64,
        CancellationToken ct = default);

    /// <summary>以 SSE 长连接持续接收发往本机的加密信令流。</summary>
    IAsyncEnumerable<P2pEncryptedSignal> StreamSignalsAsync(CancellationToken ct = default);

    /// <summary>
    /// 以 SSE 长连接同时接收加密信令（<c>event: signal</c>）与对端实时上下线变更（<c>event: peer_changed</c>）。
    /// 默认桥接到 <see cref="StreamSignalsAsync"/>，兼容未重写该方法的实现与测试桩。
    /// </summary>
    async IAsyncEnumerable<P2pStreamEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var signal in StreamSignalsAsync(ct).ConfigureAwait(false))
        {
            yield return new P2pStreamEvent(Signal: signal);
        }
    }
}

/// <summary>用户自有中继共享密钥的平台安全存储（Windows DPAPI / macOS Keychain）。</summary>
public interface IP2pRelaySecretStore
{
    Task SaveAsync(string relayKey, string secret, CancellationToken ct = default);
    Task<string?> LoadAsync(string relayKey, CancellationToken ct = default);
    Task DeleteAsync(string relayKey, CancellationToken ct = default);
}

/// <summary>被控端本地服务端口映射表（严格限定 127.0.0.1，防 SSRF）。</summary>
public static class P2pServiceWhitelist
{
    public const string Rdp = "rdp";
    public const string Ssh = "ssh";
    public const string Vnc = "vnc";
    public const string MacStream = "macstream";
    public const string WinStream = "winstream";

    /// <summary>WinStream 专用可靠控制流服务名（承载 hello / 输入 / 配置 / 统计；不映射任何本地 TCP 端口）。</summary>
    public const string WinStreamControl = "winstream-ctl";

    /// <summary>WinStream 独立二进制文件流服务名（专载剪贴板大文件与拖拽文件，物理隔离控制流消除队头阻塞与 Base64 膨胀）。</summary>
    public const string WinStreamFile = "winstream-file";

    /// <summary>MacStream P2P 专用可靠控制流服务名（承载 hello / 输入 / 配置 / 统计 / 无损补丁；视频与高频鼠标走原始加密 UDP + XOR FEC）。</summary>
    public const string MacStreamControl = "macstream-ctl";

    /// <summary>MacStream P2P 独立二进制文件流服务名（专载剪贴板大文件与拖拽文件，物理隔离控制流消除队头阻塞与 Base64 膨胀）。</summary>
    public const string MacStreamFile = "macstream-file";

    /// <summary>独立 P2P 加密文件传输通道服务名（不依赖远程桌面画面/SSH/SMB，支持双端浏览、完整目录传输与断点续传）。</summary>
    public const string P2pFile = "p2p-file";

    /// <summary>解析允许的服务名到本机回环默认端口；未授权或未知服务返回 null。</summary>
    public static int? ResolveLocalPort(string service, IReadOnlyDictionary<string, int>? overrides = null)
    {
        if (string.IsNullOrWhiteSpace(service)) return null;
        var key = service.Trim().ToLowerInvariant();
        if (overrides is not null && overrides.TryGetValue(key, out var customPort) && customPort is >= 1 and <= 65535)
            return customPort;

        return key switch
        {
            Rdp => 3389,
            Ssh => 22,
            Vnc => 5900,
            MacStream => 15900,
            WinStream => 15921,
            _ => null,
        };
    }
}

/// <summary>供 <c>SessionRouteResolver</c> 在连接设置了 P2P 目标设备时创建端到端加密的 <see cref="ISessionRoute"/>。</summary>
public interface IP2pRouteFactory
{
    /// <summary>本机在协调服登记的设备 ID（未上线或未解析前为 <see cref="Guid.Empty"/>），用于拦截连接本机。</summary>
    Guid CurrentDeviceId => Guid.Empty;

    Task<ISessionRoute> CreateP2pRouteAsync(
        Guid targetDeviceId,
        string targetDeviceName,
        string serviceName,
        CancellationToken ct = default);
}

/// <summary>通过 SSH 在用户自有 Linux 服务器上一键部署或卸载极简加密 UDP 中继（BYO Relay）。</summary>
public interface IP2pRelayDeployer
{
    Task<(int ListenPort, string SharedSecret)> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        int listenPort,
        ISessionRoute? route = null,
        CancellationToken ct = default);

    Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        ISessionRoute? route = null,
        CancellationToken ct = default);
}

/// <summary>P2P 本机在线状态与自检诊断快照（不含任何密钥或明文凭据）。</summary>
public sealed record P2pDiagnosticSnapshot(
    bool HostModeEnabled,
    bool IsHostModeRunning,
    bool VaultReady,
    string DeviceId,
    string DeviceName,
    P2pNatType NatType,
    bool HasIpv6,
    IReadOnlyList<string> AllowedServices,
    DateTimeOffset? LastHeartbeatUtc,
    string? LastError,
    string StatusSummary,
    string AppVersion = "")
{
    public string DeviceIdTail => string.IsNullOrWhiteSpace(DeviceId)
        ? "未生成"
        : (DeviceId.Length <= 4 ? DeviceId : DeviceId[^4..]).ToUpperInvariant();

    /// <summary>9 位固定数字设备识别码（格式 XXX XXX XXX，由硬件锚定唯一 ID 确定性派生）。</summary>
    public string DeviceCode => HardwareDeviceIdentity.FormatDeviceCode(DeviceId);
}

/// <summary>自有中继 UDP 实测探测结果。</summary>
public sealed record P2pRelayProbeResult(
    bool Reachable,
    string? ResolvedIp,
    int RttMs,
    string Message);

/// <summary>P2P 被控端驻留、在线设备发现、NAT 探测与自有中继部署应用服务。</summary>
public interface IP2pService : IP2pRouteFactory
{
    bool IsHostModeRunning { get; }
    P2pNatType LastDetectedNatType { get; }
    bool LastDetectedIpv6 { get; }
    string HostStatusSummary { get; }
    event EventHandler? StatusChanged;

    /// <summary>按当前 <c>AppSettings.P2p.HostModeEnabled</c> 启动或停止本机被控端心跳与信令监听。</summary>
    Task SyncHostModeAsync(CancellationToken ct = default);

    /// <summary>获取本机直连在线自检诊断快照。</summary>
    P2pDiagnosticSnapshot GetDiagnostics() => new(
        HostModeEnabled: false,
        IsHostModeRunning: IsHostModeRunning,
        VaultReady: false,
        DeviceId: CurrentDeviceId == Guid.Empty ? string.Empty : CurrentDeviceId.ToString("N"),
        DeviceName: Environment.MachineName,
        NatType: LastDetectedNatType,
        HasIpv6: LastDetectedIpv6,
        AllowedServices: [],
        LastHeartbeatUtc: null,
        LastError: null,
        StatusSummary: HostStatusSummary);

    /// <summary>重置本机设备 ID 并立即重新上报上线（用于修复复制数据目录导致的设备 ID 冲突）。</summary>
    Task ResetLocalDeviceIdAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>拉取同一云账号下当前在线且已批准的其他 P2P 设备。</summary>
    Task<IReadOnlyList<P2pPeerInfo>> GetOnlinePeersAsync(CancellationToken ct = default);

    /// <summary>一键探测本机 STUN NAT 类型、公网映射地址与 IPv6 就绪状态。</summary>
    Task<(P2pStunResult Stun, bool HasGlobalIpv6)> ProbeLocalNetworkAsync(CancellationToken ct = default);

    /// <summary>保存用户手动填写的自有中继配置与共享密钥（密钥入安全存储并触发 E2EE 云同步）。</summary>
    Task SaveManualRelayAsync(bool enabled, string host, int port, string? sharedSecret, CancellationToken ct = default);

    /// <summary>读取当前自有中继是否已保存共享密钥（不返回明文给 ViewModel）。</summary>
    Task<bool> HasRelaySecretAsync(CancellationToken ct = default);

    /// <summary>通过 SSH 在用户自有 Linux 服务器上一键部署加密 UDP 中继。</summary>
    Task DeployRelayViaSshAsync(
        ConnectionProfile sshProfile,
        int listenPort = 15910,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>通过 SSH 卸载用户自有 Linux 服务器上的加密 UDP 中继并清理本地配置。</summary>
    Task UninstallRelayViaSshAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default);

    /// <summary>实测自有中继公网 UDP 端口可达性与共享密钥一致性（零服务端改动）。</summary>
    Task<P2pRelayProbeResult> ProbeRelayAsync(
        string? hostOverride = null,
        int? portOverride = null,
        string? secretOverride = null,
        CancellationToken ct = default) =>
        Task.FromResult(new P2pRelayProbeResult(false, null, 0, "当前环境不支持中继连通性探测。"));
}

