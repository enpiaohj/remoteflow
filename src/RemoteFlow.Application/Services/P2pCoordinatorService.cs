using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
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
    ILogger<P2pCoordinatorService>? logger = null) : IP2pService, IAsyncDisposable
{
    private const int MaxActiveHostSessions = 16;
    private static readonly TimeSpan OfferSkewLimit = TimeSpan.FromSeconds(90);

    private readonly ISyncChangeTracker _sync = syncTracker ?? NoOpSyncChangeTracker.Instance;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<P2pEncryptedSignal>> _pendingAnswers = new();
    private readonly ConcurrentDictionary<Guid, P2pReliableMux> _activeHostSessions = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _seenOffers = new();
    private readonly Dictionary<string, int> _localPortOverrides = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _hostCts;
    private Task? _heartbeatTask;
    private Task? _sseTask;
    private Guid _myDeviceId;
    private bool _disposed;

    public Guid CurrentDeviceId => _myDeviceId;
    public bool IsHostModeRunning => _hostCts is { IsCancellationRequested: false };
    public P2pNatType LastDetectedNatType { get; private set; } = P2pNatType.Unknown;
    public bool LastDetectedIpv6 { get; private set; }
    public string HostStatusSummary { get; private set; } = "未开启被控模式";
    public event EventHandler? StatusChanged;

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

            if (!settings.P2p.HostModeEnabled)
            {
                await StopHostLoopsLockedAsync().ConfigureAwait(false);
                SetStatus("未开启被控模式");
                return;
            }

            if (!vaultProvider.TryGetVaultContext(out _))
            {
                await StopHostLoopsLockedAsync().ConfigureAwait(false);
                SetStatus("等待登录云端账号并解锁保险库");
                return;
            }

            if (IsHostModeRunning)
            {
                // 刷新一次心跳以同步最新白名单能力。
                _ = Task.Run(() => SendPresenceOnceAsync(CancellationToken.None));
                return;
            }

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

    public async Task<IReadOnlyList<P2pPeerInfo>> GetOnlinePeersAsync(CancellationToken ct = default)
    {
        if (!vaultProvider.TryGetVaultContext(out _))
            return [];
        return await signaling.GetPeersAsync(ct).ConfigureAwait(false);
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
                BirthdayBasePort: localGather.Stun.MappedPort > 0 ? localGather.Stun.MappedPort : null,
                Relay: relayOffer);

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
                    ct: ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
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

        if (settings.P2p.Relay.IsConfigured && await HasRelaySecretAsync(ct).ConfigureAwait(false))
            await _sync.TrackUpsertAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);
        else if (!enabled)
            await _sync.TrackDeleteAsync(SyncEntityTypes.P2pRelay, P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false);

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> HasRelaySecretAsync(CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await relaySecrets.LoadAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false));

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
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(35));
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
                AppVersion: typeof(P2pCoordinatorService).Assembly.GetName().Version?.ToString(3) ?? "0.50.0",
                AgentMode: controllerProbeOnly ? "controller" : "app",
                Capabilities: caps,
                NatType: LastDetectedNatType,
                HasIpv6: LastDetectedIpv6);

            var ack = await signaling.UpdatePresenceAsync(update, ct).ConfigureAwait(false);
            _myDeviceId = ack.DeviceId;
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
            logger?.LogDebug(apiEx, "协调服尚未开启 P2P 端点（HTTP {StatusCode}）", apiEx.StatusCode);
            if (IsHostModeRunning) SetStatus($"协调服尚未启用 P2P 接口（HTTP {apiEx.StatusCode}，需升级服务端）");
            return null;
        }
        catch (CloudApiException apiEx) when (apiEx.StatusCode is 401 or 403)
        {
            logger?.LogDebug(apiEx, "P2P 在线心跳认证失败（HTTP {StatusCode}）", apiEx.StatusCode);
            if (IsHostModeRunning) SetStatus("云账号登录状态已失效，请在「云同步」重新登录");
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "P2P 在线心跳上报失败（网络离线或协调服超时）");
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
                await foreach (var sig in signaling.StreamSignalsAsync(ct).ConfigureAwait(false))
                {
                    backoffSec = 1;
                    DispatchIncomingSignal(sig);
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
            if (_activeHostSessions.TryRemove(sig.SessionId, out var mux))
                _ = mux.DisposeAsync();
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
                BirthdayBasePort: localGather.Stun.MappedPort > 0 ? localGather.Stun.MappedPort : null,
                Relay: offer.Relay);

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
                ct: ct).ConfigureAwait(false);

            // 最小权限原则：单条会话的桥接器只开放本次 Offer 协商并校验通过的那一个服务。
            var sessionAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { reqService };
            var bridge = new P2pHostBridge(sessionAllowed, _localPortOverrides.Count > 0 ? _localPortOverrides : null, logger);
            var sid = offerSignal.SessionId;
            var mux = new P2pReliableMux(
                link,
                isController: false,
                onIncomingStream: bridge.HandleIncomingStreamAsync,
                logger: logger,
                onClosed: () =>
                {
                    if (_activeHostSessions.TryRemove(sid, out var closedMux))
                        _ = Task.Run(async () => { try { await closedMux.DisposeAsync().ConfigureAwait(false); } catch { } });
                });
            _activeHostSessions[sid] = mux;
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

    private async Task StopHostLoopsLockedAsync()
    {
        if (_hostCts is null) return;
        _hostCts.Cancel();
        if (_heartbeatTask is not null) { try { await _heartbeatTask.ConfigureAwait(false); } catch { } }
        if (_sseTask is not null) { try { await _sseTask.ConfigureAwait(false); } catch { } }
        _hostCts.Dispose();
        _hostCts = null;
        _heartbeatTask = null;
        _sseTask = null;

        try { await signaling.RemovePresenceAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        foreach (var kv in _activeHostSessions)
        {
            if (_activeHostSessions.TryRemove(kv.Key, out var mux))
                await mux.DisposeAsync().ConfigureAwait(false);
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
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try { await StopHostLoopsLockedAsync().ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); _lifecycleGate.Dispose(); }
    }
}
