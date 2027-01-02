using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.WinStream;
using RemoteFlow.Infrastructure.P2p;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.P2p;

namespace RemoteFlow.Application.Services;

/// <summary>
/// P2P 点对点直连编排服务（Windows 与 macOS 共用）：
/// • 被控端模式：按 <see cref="P2pSettings.HostModeEnabled"/> 向 appscloud.cn 上报在线心跳并监听 SSE 加密信令，
///   收到同账号已批准设备的 Offer 后校验本地白名单服务、执行对称打洞并把复用流桥接到 <c>127.0.0.1</c>；
/// • 控制端模式：实现 <see cref="IP2pRouteFactory"/>，发起 E2EE Offer → 接收 Answer → 并发打洞（含单边对称 NAT
///   生日碰撞与可选用户自有中继回落）→ 返回透明的 <see cref="P2pSessionRoute"/>。
/// </summary>
public sealed class P2pCoordinatorService(
    IP2pSignalingClient signaling,
    IP2pVaultContextProvider vaultProvider,
    IP2pRelaySecretStore relaySecrets,
    AppSettings settings,
    JsonSettingsStore settingsStore,
    CredentialService? credentials = null,
    Func<SessionRouteResolver>? resolveRouteResolver = null,
    IP2pRelayDeployer? relayDeployer = null,
    ISshHostKeyPolicy? hostKeyPolicy = null,
    ISshInteractiveAuthPrompt? authPrompt = null,
    ISyncChangeTracker? syncTracker = null,
    ILogger<P2pCoordinatorService>? logger = null,
    IWinStreamHostSessionFactory? winStreamHost = null) : IP2pService, IAsyncDisposable
{
    private const int MaxActiveHostSessions = 16;
    private static readonly TimeSpan OfferSkewLimit = TimeSpan.FromSeconds(90);
    /// <summary>被控端在线心跳周期：15 秒一次（兼顾低负载与快速保活）。</summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    /// <summary>经服务端时钟校准后的在线新鲜度上限：超过 45 秒未续期即视作离线（异常崩溃/断网快速摘除）。</summary>
    internal static readonly TimeSpan MaxPeerFreshness = TimeSpan.FromSeconds(45);

    private readonly ISyncChangeTracker _sync = syncTracker ?? NoOpSyncChangeTracker.Instance;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<P2pEncryptedSignal>> _pendingAnswers = new();
    private readonly ConcurrentDictionary<Guid, HostSessionEntry> _activeHostSessions = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _seenOffers = new();
    private readonly Dictionary<string, int> _localPortOverrides = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _hostCts;
    private Task? _heartbeatTask;
    private Task? _sseTask;
    private Guid _myDeviceId;
    private DateTimeOffset? _lastHeartbeatUtc;
    private TimeSpan _serverClockOffset;
    private bool _hasServerClockOffset;
    private bool _networkHooksAttached;
    private long _lastNetworkTriggerTicks;
    private string? _lastError;
    private string? _lastWarnKey;
    private long _lastWarnTicks;
    private bool _lastVaultReady;
    private bool _disposed;

    public Guid CurrentDeviceId => _myDeviceId;
    public bool IsHostModeRunning => _hostCts is { IsCancellationRequested: false };
    public int ActiveHostSessionCount => _activeHostSessions.Count;
    /// <summary>
    /// 退出时是否已把 P2P 被控所有权无缝移交给后台常驻系统服务：
    /// 为 true 时 <see cref="DisposeAsync"/> 仅停止本进程心跳与 SSE，不向协调服发下线通知，实现 0ms 不断线交接。
    /// </summary>
    public bool SuppressOfflineOnDispose { get; set; }
    public P2pNatType LastDetectedNatType { get; private set; } = P2pNatType.Unknown;
    public bool LastDetectedIpv6 { get; private set; }
    public string HostStatusSummary { get; private set; } = "未开启被控模式";
    public event EventHandler? StatusChanged;

    public P2pDiagnosticSnapshot GetDiagnostics()
    {
        var vaultReady = vaultProvider.TryGetVaultContext(out _);
        // 优先使用协调服已确认登记的权威 DeviceId（_myDeviceId，与同账号其他设备在「直连设备」列表中看到的
        // peer.DeviceId 完全一致），确保本机「直连已上线」弹窗与对端列表显示的 9 位设备码 100% 相同；
        // 仅在尚未完成首次心跳时回退到硬件锚定 ID。
        var devId = _myDeviceId != Guid.Empty
            ? _myDeviceId.ToString("N")
            : (HardwareDeviceIdentity.TryGetStableDeviceId(out var hwId)
                ? hwId
                : (!string.IsNullOrWhiteSpace(settings.CloudDeviceId) ? settings.CloudDeviceId : string.Empty));
        return new P2pDiagnosticSnapshot(
            HostModeEnabled: settings.P2p.HostModeEnabled,
            IsHostModeRunning: IsHostModeRunning,
            VaultReady: vaultReady,
            DeviceId: devId,
            DeviceName: Environment.MachineName,
            NatType: LastDetectedNatType,
            HasIpv6: LastDetectedIpv6,
            AllowedServices: settings.P2p.GetAllowedServices(OperatingSystem.IsMacOS()),
            LastHeartbeatUtc: _lastHeartbeatUtc,
            LastError: _lastError,
            StatusSummary: HostStatusSummary,
            AppVersion: GetShortAppVersion());
    }

    public async Task ResetLocalDeviceIdAsync(CancellationToken ct = default)
    {
        // 设备 ID 已升级为硬件锚定的全球唯一不变标识：不再随机改号，仅重新同步在线心跳。
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await StopHostLoopsLockedAsync().ConfigureAwait(false);
            try { await signaling.RemovePresenceAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            if (HardwareDeviceIdentity.TryGetStableDeviceId(out var hwId)
                && !string.Equals(settings.CloudDeviceId, hwId, StringComparison.OrdinalIgnoreCase))
            {
                settings.CloudDeviceId = hwId;
                await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            }
            _myDeviceId = Guid.Empty;
            _lastHeartbeatUtc = null;
            _lastError = null;
            _lastWarnKey = null;
            logger?.LogInformation("已刷新本机硬件唯一设备 ID 绑定（识别码 {Code}），准备重新上线",
                HardwareDeviceIdentity.FormatDeviceCode(settings.CloudDeviceId));
        }
        finally
        {
            _lifecycleGate.Release();
        }
        await SyncHostModeAsync(ct).ConfigureAwait(false);
    }

    private void LogWarnRateLimited(string key, Exception? ex, string message, params object?[] args)
    {
        var now = Environment.TickCount64;
        if (_lastWarnKey == key && now - _lastWarnTicks < 120_000) return;
        _lastWarnKey = key;
        _lastWarnTicks = now;
        logger?.LogWarning(ex, message, args);
    }

    /// <summary>仅测试使用：覆写被控端本地服务端口，避免测试依赖真实 3389/22/5900 端口。</summary>
    internal void SetLocalPortOverride(string serviceName, int localPort) =>
        _localPortOverrides[serviceName.Trim().ToLowerInvariant()] = localPort;

    /// <summary>仅测试使用：跳过外网 STUN 以加速本机回环端到端测试。</summary>
    internal bool SkipStunForTesting { get; set; }

    public async Task SyncHostModeAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            var vaultReady = vaultProvider.TryGetVaultContext(out _);
            var vaultJustUnlocked = vaultReady && !_lastVaultReady;
            _lastVaultReady = vaultReady;

            if (!settings.P2p.HostModeEnabled)
            {
                await StopHostLoopsLockedAsync().ConfigureAwait(false);
                SetStatus("未开启被控模式");
                if (vaultJustUnlocked)
                    StatusChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (!vaultReady)
            {
                await StopHostLoopsLockedAsync().ConfigureAwait(false);
                SetStatus("等待登录云端账号并解锁保险库");
                return;
            }

            // macOS 互斥防抢答：当本机独立 Mac 轻代理（RemoteFlowAgent）正在运行且已配置 mac-p2p.json 时，
            // 由轻代理独占本机被控端信令流与 P2P 应答，避免客户端与轻代理双进程抢答同一个 Offer 引发打洞超时。
            if (!SkipStunForTesting && OperatingSystem.IsMacOS() && IsStandaloneMacP2pAgentActive())
            {
                await StopHostLoopsLockedAsync().ConfigureAwait(false);
                SetStatus("已由本机 Mac 轻代理托管（免冲突）");
                logger?.LogInformation("检测到本机独立 Mac 轻代理（RemoteFlowAgent）已启用 P2P 托管，本客户端自动让出被控端信令流以避免双进程抢答 Offer");
                return;
            }

            if (IsHostModeRunning)
            {
                // 刷新一次心跳以同步最新白名单能力。
                _ = Task.Run(() => SendPresenceOnceAsync(CancellationToken.None));
                return;
            }

            EnsureNetworkHooksAttached();
            _hostCts = new CancellationTokenSource();
            var token = _hostCts.Token;
            SetStatus("正在上线至协调服…");
            _heartbeatTask = Task.Run(() => PresenceHeartbeatLoopAsync(token), CancellationToken.None);
            _sseTask = Task.Run(() => SignalStreamLoopAsync(token), CancellationToken.None);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>检测 macOS 上是否已由独立轻代理（RemoteFlowAgent）接管本机 P2P 被控端。</summary>
    private static bool IsStandaloneMacP2pAgentActive()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return false;
            var cfgPath = Path.Combine(home, "Library", "Application Support", "RemoteFlow", "mac-p2p.json");
            if (!File.Exists(cfgPath)) return false;
            using (var doc = JsonDocument.Parse(File.ReadAllText(cfgPath)))
            {
                if (doc.RootElement.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False)
                    return false;
            }
            var procs = Process.GetProcessesByName("RemoteFlowAgent");
            try
            {
                return procs.Length > 0;
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private void EnsureNetworkHooksAttached()
    {
        if (_networkHooksAttached || _disposed) return;
        _networkHooksAttached = true;
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch { }
    }

    private void DetachNetworkHooks()
    {
        if (!_networkHooksAttached) return;
        _networkHooksAttached = false;
        try
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        catch { }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (_disposed) return;
        if (!e.IsAvailable)
        {
            if (IsHostModeRunning) SetStatus("网络已断开（等待恢复）");
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        TriggerNetworkRecoveryRefresh();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        TriggerNetworkRecoveryRefresh();
    }

    private void TriggerNetworkRecoveryRefresh()
    {
        var now = Environment.TickCount64;
        var prev = Volatile.Read(ref _lastNetworkTriggerTicks);
        if (now - prev < 1500) return;
        Volatile.Write(ref _lastNetworkTriggerTicks, now);

        // 网络切换/恢复后旧 NAT 探测已失效：延时 1.2s 待网卡 IP 稳定后立刻重探并上报最新在线态。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                if (_disposed) return;
                LastDetectedNatType = P2pNatType.Unknown;
                if (IsHostModeRunning)
                {
                    await SendPresenceOnceAsync(CancellationToken.None).ConfigureAwait(false);
                }
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
            catch { }
        });
    }

    /// <summary>系统即将进入睡眠/休眠：立刻尽力注销协调服在线态，避免合盖后对端仍误显在线 90 秒。</summary>
    public async Task NotifyPowerSuspendAsync()
    {
        if (_disposed || !IsHostModeRunning) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            await signaling.RemovePresenceAsync(cts.Token).ConfigureAwait(false);
            logger?.LogInformation("系统休眠前已主动下线直连在线态");
        }
        catch { }
    }

    /// <summary>系统从睡眠/休眠唤醒：立刻重置 NAT 缓存并重新上报在线态与刷新对端列表。</summary>
    public async Task NotifyPowerResumeAsync()
    {
        if (_disposed) return;
        LastDetectedNatType = P2pNatType.Unknown;
        await Task.Delay(1200).ConfigureAwait(false);
        if (_disposed) return;
        if (IsHostModeRunning)
        {
            await SendPresenceOnceAsync(CancellationToken.None).ConfigureAwait(false);
        }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<P2pPeerInfo>> GetOnlinePeersAsync(CancellationToken ct = default)
    {
        if (!vaultProvider.TryGetVaultContext(out _))
            return [];
        var raw = await signaling.GetPeersAsync(ct).ConfigureAwait(false);
        var localId = _myDeviceId;
        if (localId == Guid.Empty && Guid.TryParse(settings.CloudDeviceId, out var parsed))
            localId = parsed;

        // 经服务端时钟校准后的在线新鲜度过滤（仅在已收到过至少一次 ServerTimeUtc 校准后启用，杜绝本机时钟偏差误伤）。
        DateTimeOffset? calibratedNow = _hasServerClockOffset
            ? DateTimeOffset.UtcNow + _serverClockOffset
            : null;

        // 仅当本机开启了被控模式时才按主机名剔除本机旧 ID 残影；未开启被控模式的纯控制端不按主机名过滤。
        return P2pPeerDeduplicator.Deduplicate(
            raw,
            excludeDeviceId: localId,
            excludeDeviceName: settings.P2p.HostModeEnabled ? Environment.MachineName : null,
            excludePlatform: settings.P2p.HostModeEnabled ? P2pPeerDeduplicator.CurrentPlatform : null,
            maxStaleAge: calibratedNow.HasValue ? MaxPeerFreshness : null,
            referenceUtc: calibratedNow);
    }

    public async Task<(P2pStunResult Stun, bool HasGlobalIpv6)> ProbeLocalNetworkAsync(CancellationToken ct = default)
    {
        using var sock = P2pCandidateGatherer.CreateDualStackUdpSocket();
        var stunServers = await ResolveConfiguredStunAsync(ct).ConfigureAwait(false);
        var gather = await P2pCandidateGatherer.GatherAsync(sock, stunServers, skipStun: SkipStunForTesting, ct).ConfigureAwait(false);
        LastDetectedNatType = gather.Stun.NatType;
        LastDetectedIpv6 = gather.HasGlobalIpv6;
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return (gather.Stun, gather.HasGlobalIpv6);
    }

    public async Task<ISessionRoute> CreateP2pRouteAsync(
        Guid targetDeviceId,
        string targetDeviceName,
        string serviceName,
        CancellationToken ct = default)
    {
        if (!vaultProvider.TryGetVaultContext(out var vault))
            throw new ConnectionException(ConnectionErrorCode.AuthenticationFailed, "P2P 直连需要先登录云同步账号并解锁保险库。");

        // 确保拿到了本机 DeviceId（若未开启被控模式，仅以 controller 身份探查，不向其他设备暴露为可被控主机）。
        if (_myDeviceId == Guid.Empty)
        {
            var ack = await SendPresenceOnceAsync(ct, controllerProbeOnly: !settings.P2p.HostModeEnabled).ConfigureAwait(false);
            if (ack is not null) _myDeviceId = ack.DeviceId;
        }
        if (_myDeviceId == Guid.Empty && Guid.TryParse(settings.CloudDeviceId, out var fallbackDevId))
            _myDeviceId = fallbackDevId;

        if (_myDeviceId != Guid.Empty && targetDeviceId == _myDeviceId)
            throw new ConnectionException(
                ConnectionErrorCode.ComponentUnavailable,
                $"目标设备“{targetDeviceName}”是当前本机，无法通过 P2P 连接自己，已自动取消本次连接。");

        var sessionId = Guid.NewGuid();
        var udpSid = NextSessionId();
        var sessionKey = RandomNumberGenerator.GetBytes(32);

        var udpSocket = P2pCandidateGatherer.CreateDualStackUdpSocket();
        P2pPacketCipher? cipher = null;
        var answerTcs = new TaskCompletionSource<P2pEncryptedSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAnswers[sessionId] = answerTcs;

        // 若被控端 SSE 循环未运行，为本次握手临时打开一条 SSE 接收 Answer。
        CancellationTokenSource? tempSseCts = null;
        Task? tempSseTask = null;
        if (!IsHostModeRunning)
        {
            tempSseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tempSseTask = Task.Run(() => TempAnswerListenAsync(sessionId, tempSseCts.Token), CancellationToken.None);
        }

        try
        {
            var stunServers = await ResolveConfiguredStunAsync(ct).ConfigureAwait(false);
            var localGather = await P2pCandidateGatherer.GatherAsync(udpSocket, stunServers, skipStun: SkipStunForTesting, ct).ConfigureAwait(false);
            LastDetectedNatType = localGather.Stun.NatType;
            LastDetectedIpv6 = localGather.HasGlobalIpv6;

            var relayOffer = await BuildRelayOfferIfConfiguredAsync(ct).ConfigureAwait(false);
            var offerPayload = new P2pSignalPayload(
                Service: serviceName,
                UdpSessionId: udpSid,
                SessionKeyBase64: Convert.ToBase64String(sessionKey),
                NatType: localGather.Stun.NatType,
                Candidates: localGather.Candidates,
                BirthdayBasePort: localGather.Stun.AlternatePort ?? (localGather.Stun.MappedPort > 0 ? localGather.Stun.MappedPort : null),
                Relay: relayOffer,
                PortStride: localGather.Stun.PortStride);

            var (nonce, ciphertext) = P2pSignalCipher.Encrypt(
                vault.Session, vault.UserId, vault.AppId, vault.KeyVersion,
                _myDeviceId, targetDeviceId, sessionId, P2pSignalKind.Offer, offerPayload);

            await signaling.SendSignalAsync(
                targetDeviceId, sessionId, P2pSignalKind.Offer, vault.KeyVersion, nonce, ciphertext, ct).ConfigureAwait(false);

            // 等待被控端回复 E2EE Answer（10 秒超时）。
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(10));
            P2pEncryptedSignal answerSignal;
            try
            {
                answerSignal = await answerTcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 对端握手超时极可能是刚下线/断网：立刻触发 UI 刷新在线列表以纠正假在线状态。
                StatusChanged?.Invoke(this, EventArgs.Empty);
                throw new ConnectionException(
                    ConnectionErrorCode.Timeout,
                    $"等待“{targetDeviceName}”响应 P2P 握手超时，请确认对端设备在线且已开启“P2P 被控模式”。");
            }

            if (answerSignal.FromDeviceId != targetDeviceId)
            {
                throw new ConnectionException(
                    ConnectionErrorCode.AuthenticationFailed,
                    "收到来源设备不匹配的 P2P 握手响应，已拒绝连接。");
            }

            P2pSignalPayload answerPayload;
            try
            {
                answerPayload = P2pSignalCipher.Decrypt(vault.Session, vault.UserId, vault.AppId, answerSignal);
            }
            catch (Exception ex)
            {
                throw new ConnectionException(
                    ConnectionErrorCode.AuthenticationFailed,
                    "P2P 握手响应端到端解密校验失败，请确认两端均已使用同一云账号与主口令解锁保险库。",
                    ex);
            }

            if (answerPayload.UdpSessionId != udpSid)
            {
                throw new ConnectionException(
                    ConnectionErrorCode.AuthenticationFailed,
                    "P2P 握手响应会话标识不匹配，已拒绝连接。");
            }

            cipher = new P2pPacketCipher(udpSid, sessionKey, isController: true);

            P2pPunchedLink link;
            try
            {
                link = await P2pHolePuncher.PunchAsync(
                    udpSocket,
                    cipher,
                    localGather.Stun.NatType,
                    answerPayload.NatType,
                    answerPayload.Candidates,
                    relayOffer: relayOffer,
                    logger: logger,
                    ct: ct,
                    remoteBasePort: answerPayload.BirthdayBasePort,
                    remotePortStride: answerPayload.PortStride).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                var localSummary = string.Join(",", localGather.Candidates.Take(6).Select(c => $"{c.Type}:{c.Port}"));
                var remoteSummary = string.Join(",", answerPayload.Candidates.Take(6).Select(c => $"{c.Type}:{c.Port}"));
                logger?.LogWarning(
                    "主控端 P2P 打洞超时：目标={Target} 本地NAT={LocalNat}（候选=[{LocalCands}]，IPv6={HasIpv6}，步长={LocalStride}） 远端NAT={RemoteNat}（候选=[{RemoteCands}]，步长={RemoteStride}，中继={HasRelay}）",
                    targetDeviceName, localGather.Stun.NatType, localSummary, localGather.HasGlobalIpv6, localGather.Stun.PortStride,
                    answerPayload.NatType, remoteSummary, answerPayload.PortStride, relayOffer is not null);
                throw new ConnectionException(ConnectionErrorCode.NetworkUnreachable, ex.Message, ex);
            }

            var mux = new P2pReliableMux(link, isController: true, logger: logger);
            var modeLabel = link.Diagnostics.Mode switch
            {
                P2pTransportMode.LanDirect => $"P2P 内网直连 ({link.Diagnostics.RttMs}ms)",
                P2pTransportMode.Ipv6Direct => $"P2P IPv6 直连 ({link.Diagnostics.RttMs}ms)",
                P2pTransportMode.UserRelay => $"P2P 自有中继 ({link.Diagnostics.RttMs}ms)",
                _ => $"P2P 直连 ({link.Diagnostics.RttMs}ms)",
            };
            var desc = string.IsNullOrWhiteSpace(targetDeviceName) ? modeLabel : $"{modeLabel} · {targetDeviceName}";
            return new P2pSessionRoute(mux, serviceName, desc, logger);
        }
        catch
        {
            try { udpSocket.Dispose(); } catch { }
            cipher?.Dispose();
            throw;
        }
        finally
        {
            _pendingAnswers.TryRemove(sessionId, out _);
            if (tempSseCts is not null)
            {
                tempSseCts.Cancel();
                if (tempSseTask is not null) { try { await tempSseTask.ConfigureAwait(false); } catch { } }
                tempSseCts.Dispose();
            }
            CryptographicOperations.ZeroMemory(sessionKey);
        }
    }

    public async Task SaveManualRelayAsync(bool enabled, string host, int port, string? sharedSecret, CancellationToken ct = default)
    {
        var trimmedHost = (host ?? string.Empty).Trim();
        if (enabled && (string.IsNullOrWhiteSpace(trimmedHost) || port is < 1 or > 65535))
            throw new ArgumentException("启用自有中继时，请填写有效的主机地址和 UDP 端口（1–65535）。");

        settings.P2p.Relay.Enabled = enabled;
        settings.P2p.Relay.Host = trimmedHost;
        settings.P2p.Relay.Port = port is >= 1 and <= 65535 ? port : 15910;
        await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(sharedSecret))
        {
            await relaySecrets.SaveAsync(P2pRelaySyncSource.DefaultEntityId, sharedSecret.Trim(), ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(settings.P2p.Relay.Host) && await HasRelaySecretAsync(ct).ConfigureAwait(false))
            await _sync.TrackUpsertAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        else if (!enabled)
            await _sync.TrackDeleteAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> HasRelaySecretAsync(CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await relaySecrets.LoadAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false));

    public async Task<P2pRelayProbeResult> ProbeRelayAsync(
        string? hostOverride = null,
        int? portOverride = null,
        string? secretOverride = null,
        CancellationToken ct = default)
    {
        var host = !string.IsNullOrWhiteSpace(hostOverride) ? hostOverride.Trim() : settings.P2p.Relay.Host?.Trim() ?? string.Empty;
        var port = portOverride is >= 1 and <= 65535 ? portOverride.Value : settings.P2p.Relay.Port;
        var secret = !string.IsNullOrWhiteSpace(secretOverride)
            ? secretOverride.Trim()
            : await relaySecrets.LoadAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false) ?? string.Empty;
        return await P2pRelayProbe.ProbeAsync(host, port, secret, ct: ct).ConfigureAwait(false);
    }

    public async Task DeployRelayViaSshAsync(
        ConnectionProfile sshProfile,
        int listenPort = 15910,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        if (relayDeployer is null || credentials is null || resolveRouteResolver is null)
            throw new InvalidOperationException("当前环境未启用 SSH 中继一键部署服务。");

        using var stored = await ResolveSshCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        await using var route = await resolveRouteResolver().CreateAsync(sshProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);
        var (port, secret) = await relayDeployer.DeployAsync(sshProfile, enteredCredential ?? stored!, listenPort, route, ct).ConfigureAwait(false);

        settings.P2p.Relay.Enabled = true;
        settings.P2p.Relay.Host = sshProfile.Host.Trim();
        settings.P2p.Relay.Port = port;
        settings.P2p.Relay.LinkedSshProfileId = sshProfile.Id;
        await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        await relaySecrets.SaveAsync(P2pRelaySyncSource.DefaultEntityId, secret, ct).ConfigureAwait(false);
        await _sync.TrackUpsertAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UninstallRelayViaSshAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        if (relayDeployer is null || credentials is null || resolveRouteResolver is null)
            throw new InvalidOperationException("当前环境未启用 SSH 中继卸载服务。");

        using var stored = await ResolveSshCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        await using var route = await resolveRouteResolver().CreateAsync(sshProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);
        await relayDeployer.UninstallAsync(sshProfile, enteredCredential ?? stored!, route, ct).ConfigureAwait(false);

        await relaySecrets.DeleteAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        settings.P2p.Relay = new P2pRelayConfig();
        await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        await _sync.TrackDeleteAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── 被控端循环与入站处理 ──────────────────────────────────────

    private async Task PresenceHeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            await SendPresenceOnceAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await SendPresenceOnceAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<P2pPresenceAck?> SendPresenceOnceAsync(CancellationToken ct, bool controllerProbeOnly = false)
    {
        try
        {
            if (LastDetectedNatType == P2pNatType.Unknown && !SkipStunForTesting)
            {
                try { await ProbeLocalNetworkAsync(ct).ConfigureAwait(false); } catch { }
            }

            var isMac = OperatingSystem.IsMacOS();
            var caps = controllerProbeOnly ? Array.Empty<string>() : settings.P2p.GetAllowedServices(isMac);
            var update = new P2pPresenceUpdate(
                DeviceName: Environment.MachineName,
                Platform: isMac ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
                AppVersion: GetShortAppVersion(),
                AgentMode: controllerProbeOnly ? "controller" : "app",
                Capabilities: caps,
                NatType: LastDetectedNatType,
                HasIpv6: LastDetectedIpv6);

            var ack = await signaling.UpdatePresenceAsync(update, ct).ConfigureAwait(false);
            _myDeviceId = ack.DeviceId;
            if (ack.ServerTimeUtc != default)
            {
                _serverClockOffset = ack.ServerTimeUtc - DateTimeOffset.UtcNow;
                _hasServerClockOffset = true;
            }
            _lastHeartbeatUtc = DateTimeOffset.UtcNow;
            _lastError = null;
            _lastWarnKey = null;
            if (!controllerProbeOnly && IsHostModeRunning)
            {
                var capText = caps.Count > 0 ? string.Join(" / ", caps).ToUpperInvariant() : "无开放服务";
                SetStatus($"已上线 · 开放 {capText} · {DescribeNat(LastDetectedNatType)}");
            }
            return ack;
        }
        catch (OperationCanceledException) { return null; }
        catch (CloudApiException apiEx) when (apiEx.StatusCode is 404 or 501)
        {
            _lastError = $"协调服尚未启用直连端点（HTTP {apiEx.StatusCode}）";
            LogWarnRateLimited($"http-{apiEx.StatusCode}", apiEx, "协调服尚未开启 P2P 端点（HTTP {StatusCode}）", apiEx.StatusCode);
            if (IsHostModeRunning) SetStatus($"协调服尚未启用直连接口（HTTP {apiEx.StatusCode}，需升级服务端）");
            return null;
        }
        catch (CloudApiException apiEx) when (apiEx.StatusCode is 401 or 403)
        {
            _lastError = $"云账号登录状态已失效（HTTP {apiEx.StatusCode}）";
            LogWarnRateLimited($"auth-{apiEx.StatusCode}", apiEx, "P2P 在线心跳认证失败（HTTP {StatusCode}）", apiEx.StatusCode);
            if (IsHostModeRunning) SetStatus("云账号登录状态已失效，请在「云同步」重新登录");
            return null;
        }
        catch (Exception ex)
        {
            _lastError = $"协调服暂不可达：{ex.Message}";
            LogWarnRateLimited("net", ex, "P2P 在线心跳上报失败（网络离线或协调服超时）");
            if (IsHostModeRunning) SetStatus("协调服暂不可达（自动重试中）");
            return null;
        }
    }

    private async Task SignalStreamLoopAsync(CancellationToken ct)
    {
        var backoffSec = 1;
        while (!ct.IsCancellationRequested)
        {
            var serverUnsupported = false;
            try
            {
                await foreach (var evt in signaling.StreamEventsAsync(ct).ConfigureAwait(false))
                {
                    backoffSec = 1;
                    if (evt.Signal is not null)
                    {
                        DispatchIncomingSignal(evt.Signal);
                    }
                    else if (evt.PeerChange is not null)
                    {
                        logger?.LogDebug(
                            "收到 P2P 对端实时变更推送：{Action} 设备={DeviceName} ({DeviceId})",
                            evt.PeerChange.Action, evt.PeerChange.DeviceName, evt.PeerChange.DeviceId);
                        StatusChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (CloudApiException apiEx) when (apiEx.StatusCode is 404 or 501)
            {
                serverUnsupported = true;
                logger?.LogDebug(apiEx, "协调服尚未启用 P2P SSE 接口（HTTP {StatusCode}），60 秒后重试", apiEx.StatusCode);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "P2P SSE 信令流断开，{Sec} 秒后重连", backoffSec);
            }

            var waitSec = serverUnsupported ? 60 : backoffSec;
            try { await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            backoffSec = serverUnsupported ? 15 : Math.Min(backoffSec * 2, 15);
        }
    }

    private async Task TempAnswerListenAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await foreach (var sig in signaling.StreamSignalsAsync(ct).ConfigureAwait(false))
            {
                if (sig.Kind == P2pSignalKind.Answer && sig.SessionId == sessionId)
                {
                    if (_pendingAnswers.TryGetValue(sessionId, out var tcs))
                        tcs.TrySetResult(sig);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger?.LogDebug(ex, "临时 P2P Answer 监听结束"); }
    }

    private void DispatchIncomingSignal(P2pEncryptedSignal sig)
    {
        if (sig.Kind == P2pSignalKind.Answer)
        {
            if (_pendingAnswers.TryGetValue(sig.SessionId, out var tcs))
                tcs.TrySetResult(sig);
            return;
        }

        if (sig.Kind == P2pSignalKind.Offer && IsHostModeRunning)
        {
            _ = Task.Run(() => HandleIncomingOfferAsync(sig));
        }
        else if (sig.Kind == P2pSignalKind.Bye)
        {
            if (_activeHostSessions.TryRemove(sig.SessionId, out var entry))
                _ = Task.Run(async () => { try { await entry.CloseAsync().ConfigureAwait(false); } catch { } });
        }
    }

    private async Task HandleIncomingOfferAsync(P2pEncryptedSignal offerSignal)
    {
        if (!vaultProvider.TryGetVaultContext(out var vault)) return;
        var ct = _hostCts?.Token ?? CancellationToken.None;

        if (offerSignal.FromDeviceId == offerSignal.TargetDeviceId)
        {
            logger?.LogWarning("忽略来源与目标相同的本机自环 P2P Offer（会话 {SessionId}）", offerSignal.SessionId);
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        PruneSeenOffers(nowUtc);
        if (offerSignal.SentAtUtc != default && Math.Abs((nowUtc - offerSignal.SentAtUtc).TotalSeconds) > OfferSkewLimit.TotalSeconds)
        {
            logger?.LogWarning("忽略过期或时钟偏移过大的 P2P Offer（会话 {SessionId}）", offerSignal.SessionId);
            return;
        }
        if (!_seenOffers.TryAdd(offerSignal.SessionId, nowUtc))
        {
            logger?.LogDebug("忽略重复的 P2P Offer（会话 {SessionId}）", offerSignal.SessionId);
            return;
        }
        if (_activeHostSessions.Count >= MaxActiveHostSessions)
        {
            logger?.LogWarning("拒绝入站 P2P Offer（会话 {SessionId}）：活跃会话已达上限 {Limit}", offerSignal.SessionId, MaxActiveHostSessions);
            return;
        }

        P2pSignalPayload offer;
        try
        {
            offer = P2pSignalCipher.Decrypt(vault.Session, vault.UserId, vault.AppId, offerSignal);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "忽略无法通过 Vault E2EE 校验的 P2P Offer（会话 {SessionId}）", offerSignal.SessionId);
            return;
        }

        var allowed = new HashSet<string>(settings.P2p.GetAllowedServices(OperatingSystem.IsMacOS()), StringComparer.OrdinalIgnoreCase);
        var reqService = (offer.Service ?? string.Empty).Trim().ToLowerInvariant();
        if (!allowed.Contains(reqService))
        {
            logger?.LogWarning("拒绝未在白名单中的入站 P2P 服务请求：{Service}", reqService);
            return;
        }

        byte[] sessionKey;
        try
        {
            sessionKey = Convert.FromBase64String(offer.SessionKeyBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            logger?.LogWarning("拒绝格式无效的 P2P 会话密钥（会话 {SessionId}）", offerSignal.SessionId);
            return;
        }
        if (sessionKey.Length != 32)
        {
            CryptographicOperations.ZeroMemory(sessionKey);
            logger?.LogWarning("拒绝长度异常的 P2P 会话密钥（会话 {SessionId}，长度 {Len}）", offerSignal.SessionId, sessionKey.Length);
            return;
        }

        var udpSocket = P2pCandidateGatherer.CreateDualStackUdpSocket();
        P2pPacketCipher? cipher = null;
        try
        {
            var stunServers = await ResolveConfiguredStunAsync(ct).ConfigureAwait(false);
            var localGather = await P2pCandidateGatherer.GatherAsync(udpSocket, stunServers, skipStun: SkipStunForTesting, ct).ConfigureAwait(false);

            var answerPayload = new P2pSignalPayload(
                Service: reqService,
                UdpSessionId: offer.UdpSessionId,
                SessionKeyBase64: offer.SessionKeyBase64!,
                NatType: localGather.Stun.NatType,
                Candidates: localGather.Candidates,
                BirthdayBasePort: localGather.Stun.AlternatePort ?? (localGather.Stun.MappedPort > 0 ? localGather.Stun.MappedPort : null),
                Relay: offer.Relay,
                PortStride: localGather.Stun.PortStride);

            var (nonce, ciphertext) = P2pSignalCipher.Encrypt(
                vault.Session, vault.UserId, vault.AppId, vault.KeyVersion,
                offerSignal.TargetDeviceId, offerSignal.FromDeviceId, offerSignal.SessionId,
                P2pSignalKind.Answer, answerPayload);

            await signaling.SendSignalAsync(
                offerSignal.FromDeviceId, offerSignal.SessionId, P2pSignalKind.Answer,
                vault.KeyVersion, nonce, ciphertext, ct).ConfigureAwait(false);

            cipher = new P2pPacketCipher(offer.UdpSessionId, sessionKey, isController: false);
            var link = await P2pHolePuncher.PunchAsync(
                udpSocket,
                cipher,
                localGather.Stun.NatType,
                offer.NatType,
                offer.Candidates,
                relayOffer: offer.Relay,
                logger: logger,
                ct: ct,
                remoteBasePort: offer.BirthdayBasePort,
                remotePortStride: offer.PortStride).ConfigureAwait(false);

            // 最小权限原则：单条会话的桥接器只开放本次 Offer 协商并校验通过的那一个服务。
            var sid = offerSignal.SessionId;
            HostSessionEntry? entry = null;
            P2pReliableMux mux;
            if (string.Equals(reqService, P2pServiceWhitelist.P2pFile, StringComparison.OrdinalIgnoreCase))
            {
                // 独立 P2P 加密文件传输通道：免开远程桌面画面 / 免 SSH / 免 SMB，零 GPU 开销。
                var fileHost = new P2pFileHostHandler(logger);
                var sessionCts = new CancellationTokenSource();
                mux = new P2pReliableMux(
                    link,
                    isController: false,
                    onIncomingStream: (_, service, stream) =>
                    {
                        if (!string.Equals(service, P2pServiceWhitelist.P2pFile, StringComparison.OrdinalIgnoreCase))
                        {
                            stream.Dispose();
                            return Task.CompletedTask;
                        }
                        var _bg = Task.Run(() => fileHost.HandleStreamAsync(stream, sessionCts.Token));
                        return Task.CompletedTask;
                    },
                    logger: logger,
                    onClosed: () =>
                    {
                        try { sessionCts.Cancel(); } catch { }
                        sessionCts.Dispose();
                        if (_activeHostSessions.TryRemove(sid, out var closed))
                            _ = Task.Run(async () => { try { await closed.CloseAsync().ConfigureAwait(false); } catch { } });
                    });
                entry = new HostSessionEntry(mux);
            }
            else if (string.Equals(reqService, P2pServiceWhitelist.WinStream, StringComparison.OrdinalIgnoreCase)
                && winStreamHost is { IsSupported: true })
            {
                // Windows 高速画面：视频/鼠标走原始加密 UDP 数据报；控制/输入走控制端打开的可靠控制流；大文件走独立二进制文件流。
                Action<Stream>? controlStreamHandler = null;
                Stream? pendingControlStream = null;
                Action<Stream>? fileStreamHandler = null;
                Stream? pendingFileStream = null;
                var p2pFileHost = settings.P2p.AllowFileTransfer ? new P2pFileHostHandler(logger) : null;
                var controlGate = new object();
                mux = new P2pReliableMux(
                    link,
                    isController: false,
                    onIncomingStream: (_, service, stream) =>
                    {
                        if (string.Equals(service, P2pServiceWhitelist.WinStreamControl, StringComparison.OrdinalIgnoreCase))
                        {
                            Action<Stream>? handler;
                            lock (controlGate)
                            {
                                handler = controlStreamHandler;
                                if (handler is null) pendingControlStream = stream;
                            }
                            handler?.Invoke(stream);
                            return Task.CompletedTask;
                        }
                        if (string.Equals(service, P2pServiceWhitelist.WinStreamFile, StringComparison.OrdinalIgnoreCase))
                        {
                            Action<Stream>? handler;
                            lock (controlGate)
                            {
                                handler = fileStreamHandler;
                                if (handler is null) pendingFileStream = stream;
                            }
                            handler?.Invoke(stream);
                            return Task.CompletedTask;
                        }
                        if (p2pFileHost is not null && string.Equals(service, P2pServiceWhitelist.P2pFile, StringComparison.OrdinalIgnoreCase))
                        {
                            var _bg = Task.Run(() => p2pFileHost.HandleStreamAsync(stream, CancellationToken.None));
                            return Task.CompletedTask;
                        }
                        return Task.CompletedTask;
                    },
                    logger: logger,
                    onClosed: () =>
                    {
                        if (_activeHostSessions.TryRemove(sid, out var closed))
                            _ = Task.Run(async () => { try { await closed.CloseAsync().ConfigureAwait(false); } catch { } });
                    });
                var entryLocal = new HostSessionEntry(mux);
                entry = entryLocal;
                var mediaSession = winStreamHost.AttachHostSession(
                    sid,
                    (data, token) => mux.SendRawDatagramAsync(data, token),
                    handler => mux.RawDatagramReceived += handler,
                    onHostNotice: null,
                    subscribeControlStreams: handler =>
                    {
                        Stream? pending = null;
                        lock (controlGate)
                        {
                            controlStreamHandler = handler;
                            pending = pendingControlStream;
                            pendingControlStream = null;
                        }
                        if (pending is not null) handler(pending);
                    },
                    subscribeFileStreams: handler =>
                    {
                        Stream? pending = null;
                        lock (controlGate)
                        {
                            fileStreamHandler = handler;
                            pending = pendingFileStream;
                            pendingFileStream = null;
                        }
                        if (pending is not null) handler(pending);
                    });
                entryLocal.SetMedia(mediaSession);
            }
            else
            {
                var sessionAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { reqService };
                var bridge = new P2pHostBridge(sessionAllowed, _localPortOverrides.Count > 0 ? _localPortOverrides : null, logger);
                mux = new P2pReliableMux(
                    link,
                    isController: false,
                    onIncomingStream: bridge.HandleIncomingStreamAsync,
                    logger: logger,
                    onClosed: () =>
                    {
                        if (_activeHostSessions.TryRemove(sid, out var closed))
                            _ = Task.Run(async () => { try { await closed.CloseAsync().ConfigureAwait(false); } catch { } });
                    });
                entry = new HostSessionEntry(mux);
            }
            _activeHostSessions[sid] = entry;
            logger?.LogInformation("被控端已接受 P2P 会话 {SessionId}（服务={Service}，模式={Mode}）",
                sid, reqService, link.Diagnostics.Mode);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "被控端响应 P2P 会话 {SessionId} 失败", offerSignal.SessionId);
            try { udpSocket.Dispose(); } catch { }
            cipher?.Dispose();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sessionKey);
        }
    }

    private void PruneSeenOffers(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc - TimeSpan.FromMinutes(3);
        foreach (var kv in _seenOffers)
        {
            if (kv.Value < cutoff)
                _seenOffers.TryRemove(kv.Key, out _);
        }
    }

    private async Task<P2pRelayOffer?> BuildRelayOfferIfConfiguredAsync(CancellationToken ct)
    {
        if (!settings.P2p.Relay.IsConfigured) return null;
        var secret = await relaySecrets.LoadAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(secret)) return null;
        return new P2pRelayOffer(settings.P2p.Relay.Host.Trim(), settings.P2p.Relay.Port, secret);
    }

    private async Task<IReadOnlyList<IPEndPoint>?> ResolveConfiguredStunAsync(CancellationToken ct)
    {
        if (SkipStunForTesting) return [];
        var custom = settings.P2p.CustomStunServers?.Trim();
        if (string.IsNullOrWhiteSpace(custom)) return null;

        var parsed = new List<(string Host, int Port)>();
        foreach (var raw in custom.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = raw.LastIndexOf(':');
            if (idx > 0 && int.TryParse(raw[(idx + 1)..], out var port) && port is >= 1 and <= 65535)
                parsed.Add((raw[..idx].Trim(), port));
            else
                parsed.Add((raw.Trim(), 3478));
        }
        return parsed.Count > 0 ? await StunClient.ResolveServersAsync(parsed, ct).ConfigureAwait(false) : null;
    }

    private async Task<ResolvedCredential?> ResolveSshCredentialAsync(
        ConnectionProfile sshProfile, ResolvedCredential? entered, CancellationToken ct)
    {
        if (entered is not null) { entered.ThrowIfDisposed(); return null; }
        if (sshProfile.CredentialId is not { } id)
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        var resolved = await credentials!.ResolveAsync(id, ct).ConfigureAwait(false)
            ?? throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        if (resolved.SecretMissing)
        {
            resolved.Dispose();
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialSecretMissing);
        }
        return resolved;
    }

    /// <summary>
    /// 仅暂停本实例的心跳与 SSE 监听（不向协调服发下线、不切断已建链的 UDP 媒体会话）：
    /// 供后台常驻服务在主界面打开接管 RefreshToken 时无损交接，避免双端并行刷新令牌或踢断正在观看的远控画面。
    /// </summary>
    public async Task PauseSignalingKeepSessionsAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _hostCts is null) return;
            _hostCts.Cancel();
            var pending = new List<Task>(2);
            if (_heartbeatTask is not null) pending.Add(_heartbeatTask);
            if (_sseTask is not null) pending.Add(_sseTask);
            if (pending.Count > 0)
            {
                try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false); }
                catch { }
            }
            _hostCts.Dispose();
            _hostCts = null;
            _heartbeatTask = null;
            _sseTask = null;
            SetStatus("已交由主界面托管");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopHostLoopsLockedAsync(bool sendOfflineNotice = true)
    {
        if (_hostCts is null) return;
        _hostCts.Cancel();

        // 优先发出有界下线通知（1.8s 超时），避免退出阶段被慢会话关闭拖超时导致遗留 90 秒假在线。
        if (sendOfflineNotice)
        {
            try
            {
                using var rmCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
                await signaling.RemovePresenceAsync(rmCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        if (_heartbeatTask is not null) { try { await _heartbeatTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { } }
        if (_sseTask is not null) { try { await _sseTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { } }
        _hostCts.Dispose();
        _hostCts = null;
        _heartbeatTask = null;
        _sseTask = null;

        foreach (var kv in _activeHostSessions)
        {
            if (_activeHostSessions.TryRemove(kv.Key, out var entry))
                await entry.CloseAsync().ConfigureAwait(false);
        }
    }

    private void SetStatus(string summary)
    {
        if (HostStatusSummary == summary) return;
        HostStatusSummary = summary;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string DescribeNat(P2pNatType nat) => nat switch
    {
        P2pNatType.OpenInternet => "公网直通（Open）",
        P2pNatType.FullCone => "完全锥型 NAT（易直连）",
        P2pNatType.RestrictedCone => "受限锥型 NAT（易直连）",
        P2pNatType.PortRestrictedCone => "端口受限锥型 NAT（可直连）",
        P2pNatType.Symmetric => "对称型 NAT（建议开启 IPv6 或配置自有中继）",
        P2pNatType.UdpBlocked => "UDP 受阻（需检查防火墙）",
        _ => "未检测",
    };

    private static string GetShortAppVersion()
    {
        var info = typeof(P2pCoordinatorService).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            var clean = (plus > 0 ? info[..plus] : info).Trim();
            if (clean.Length > 0) return clean.Length > 32 ? clean[..32] : clean;
        }
        return typeof(P2pCoordinatorService).Assembly.GetName().Version?.ToString(3) ?? "0.51.0";
    }

    private static uint NextSessionId()
    {
        Span<byte> b = stackalloc byte[4];
        uint v;
        do { RandomNumberGenerator.Fill(b); v = BinaryPrimitives.ReadUInt32BigEndian(b); } while (v == 0);
        return v;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        DetachNetworkHooks();
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try { await StopHostLoopsLockedAsync(sendOfflineNotice: !SuppressOfflineOnDispose).ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); _lifecycleGate.Dispose(); }
    }

    /// <summary>
    /// 单条被控会话的唯一所有权：同时持有 mux 与媒体宿主会话，注册或关闭以原子顺序进行，
    /// 所有退出路径（Bye / 控制流关闭 / 隧道失联 / 停止被控模式）都经同一个幂等 CloseAsync 收尾，
    /// 避免「先 TryRemove 再 Dispose」漏掉媒体会话导致的采集、重试或系统状态残留。
    /// </summary>
    private sealed class HostSessionEntry
    {
        private readonly object _gate = new();
        private P2pReliableMux? _mux;
        private IAsyncDisposable? _media;
        private int _closed;

        public HostSessionEntry(P2pReliableMux mux) => _mux = mux;

        public void SetMedia(IAsyncDisposable media)
        {
            bool closeNow;
            lock (_gate)
            {
                _media = media;
                closeNow = _closed != 0;
            }
            if (closeNow) _ = media.DisposeAsync();
        }

        public async ValueTask CloseAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            IAsyncDisposable? media;
            P2pReliableMux? mux;
            lock (_gate)
            {
                media = _media;
                _media = null;
                mux = _mux;
                _mux = null;
            }
            if (media is not null)
            {
                try { await media.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (mux is not null)
            {
                try { await mux.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }
}
