using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Sync.Sources;
using RemoteFlow.Infrastructure.Windows.WinStream;

namespace RemoteFlow.App.Services;

/// <summary>
/// 主界面进程侧的 Windows 常驻 P2P 服务桥接器：
/// • 启动阶段（早于云同步刷新 RefreshToken）向 <c>RemoteFlowHostService</c> 申请接管租约，回收服务侧可能轮换过的最新 RefreshToken；
/// • 运行期间在保险库解锁、RefreshToken 轮换或 P2P 被控设置变更时，将最新配置同步给后台常驻服务（由服务以 DPAPI LocalMachine 加密落盘）；
/// • 退出阶段将最新 RefreshToken 与被控配置无损移交给后台常驻服务，令主进程跳过协调服下线通知，实现关窗后 24/7 不断线常驻。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsResidentP2pSyncBridge : IDisposable
{
    private readonly AppSettings _settings;
    private readonly ICloudTokenStore _tokenStore;
    private readonly AppsCloudClient? _cloudClient;
    private readonly IVaultKeyStore _vaultKeyStore;
    private readonly IP2pVaultContextProvider _vaultProvider;
    private readonly IP2pRelaySecretStore _relaySecretStore;
    private readonly P2pCoordinatorService _p2p;
    private readonly ILogger<WindowsResidentP2pSyncBridge> _logger;
    private readonly bool _isIsolated;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private bool _disposed;

    public WindowsResidentP2pSyncBridge(
        AppSettings settings,
        ICloudTokenStore tokenStore,
        IVaultKeyStore vaultKeyStore,
        IP2pVaultContextProvider vaultProvider,
        IP2pRelaySecretStore relaySecretStore,
        P2pCoordinatorService p2p,
        ILogger<WindowsResidentP2pSyncBridge> logger,
        bool isIsolated,
        AppsCloudClient? cloudClient = null)
    {
        _settings = settings;
        _tokenStore = tokenStore;
        _cloudClient = cloudClient;
        _vaultKeyStore = vaultKeyStore;
        _vaultProvider = vaultProvider;
        _relaySecretStore = relaySecretStore;
        _p2p = p2p;
        _logger = logger;
        _isIsolated = isIsolated;

        if (!_isIsolated)
        {
            _p2p.StatusChanged += OnP2pStatusChanged;
            if (_tokenStore is CredentialVaultTokenStore cvts)
            {
                cvts.SessionUpdated += OnCloudSessionUpdated;
                cvts.SessionCleared += OnCloudSessionCleared;
            }
        }
    }

    /// <summary>
    /// 启动早期调用（必须在 <c>CloudSyncAutoRunner.Start</c> 之前）：
    /// 通知后台常驻服务暂停信令并回收其期间可能轮换过的最新 RefreshToken，防止双端争抢刷新导致令牌家族失效。
    /// </summary>
    public async Task AcquireFromResidentServiceOnStartupAsync(CancellationToken ct = default)
    {
        if (_isIsolated || !WinStreamServiceEntry.GetStatus().IsRunning) return;

        try
        {
            // 留足 5 秒等待后台服务完成任何在途 RefreshToken 轮换并落盘，避免超时截断导致双端令牌分叉。
            var resp = await WindowsResidentP2pProtocol.SendRequestAsync(
                new ResidentP2pIpcRequest(WindowsResidentP2pProtocol.CmdGuiAcquire, GuiPid: Environment.ProcessId),
                timeoutMs: 5000,
                ct: ct).ConfigureAwait(false);
            if (resp is not { Ok: true }) return;

            if (!string.IsNullOrWhiteSpace(resp.LatestRefreshToken))
            {
                var local = await _tokenStore.GetAsync(ct).ConfigureAwait(false);
                if (local is not null && !string.Equals(local.RefreshToken, resp.LatestRefreshToken, StringComparison.Ordinal))
                {
                    await _tokenStore.SetAsync(local with { RefreshToken = resp.LatestRefreshToken }, ct).ConfigureAwait(false);
                    _logger.LogInformation("已从后台常驻 P2P 服务同步最新轮换的云端会话令牌");
                }
            }
            if (_cloudClient is not null && !string.IsNullOrWhiteSpace(resp.LatestAccessToken)
                && resp.LatestAccessTokenExpiryUtc is { } accessExp)
            {
                _cloudClient.SeedAccessToken(resp.LatestAccessToken, accessExp);
            }
            _logger.LogInformation("主界面已接管后台常驻 P2P 服务信令租约（服务在途会话={Sessions}）", resp.ActiveSessions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动时与后台常驻 P2P 服务协调租约跳过");
        }
    }

    /// <summary>将当前 P2P 被控凭据与设置同步给后台常驻服务（服务侧以 DPAPI LocalMachine 加密落盘）。</summary>
    public async Task SyncBundleToServiceAsync(CancellationToken ct = default)
    {
        if (_isIsolated || _disposed || !WinStreamServiceEntry.GetStatus().IsRunning) return;

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bundle = await BuildBundleAsync(ct).ConfigureAwait(false);
            if (bundle is null)
            {
                if (!_settings.P2p.HostModeEnabled)
                {
                    await WindowsResidentP2pProtocol.SendRequestAsync(
                        new ResidentP2pIpcRequest(WindowsResidentP2pProtocol.CmdClearBundle, GuiPid: Environment.ProcessId),
                        timeoutMs: 1200,
                        ct: ct).ConfigureAwait(false);
                }
                return;
            }

            await WindowsResidentP2pProtocol.SendRequestAsync(
                new ResidentP2pIpcRequest(WindowsResidentP2pProtocol.CmdSyncBundle, GuiPid: Environment.ProcessId, Bundle: bundle),
                timeoutMs: 1500,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "同步常驻 P2P 被控配置到后台服务跳过");
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// 退出前把最新 RefreshToken 与被控模式移交给后台常驻服务。
    /// 若服务确认接管成功，返回 true（调用方应设置 <see cref="P2pCoordinatorService.SuppressOfflineOnDispose"/> = true）。
    /// </summary>
    public async Task<bool> TryHandOffToServiceOnExitAsync(CancellationToken ct = default)
    {
        if (_isIsolated || !_settings.P2p.HostModeEnabled || !WinStreamServiceEntry.GetStatus().IsRunning)
            return false;

        try
        {
            var bundle = await BuildBundleAsync(ct).ConfigureAwait(false);
            if (bundle is null || !bundle.Enabled) return false;

            var resp = await WindowsResidentP2pProtocol.SendRequestAsync(
                new ResidentP2pIpcRequest(WindowsResidentP2pProtocol.CmdGuiRelease, GuiPid: Environment.ProcessId, Bundle: bundle),
                timeoutMs: 1800,
                ct: ct).ConfigureAwait(false);

            if (resp is { Ok: true, HandedOff: true })
            {
                _logger.LogInformation("主界面退出前已将 P2P 被控在线无缝移交后台常驻服务（0ms 断线交接）");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "退出移交常驻 P2P 服务失败，将按常规路径下线");
        }
        return false;
    }

    private async Task<ResidentP2pHostBundle?> BuildBundleAsync(CancellationToken ct)
    {
        if (!_settings.P2p.HostModeEnabled) return null;
        if (!_vaultProvider.TryGetVaultContext(out var vault)) return null;
        var session = await _tokenStore.GetAsync(ct).ConfigureAwait(false);
        if (session is null || string.IsNullOrWhiteSpace(session.RefreshToken)) return null;
        var cachedKey = await _vaultKeyStore.GetCachedMasterKeyAsync(ct).ConfigureAwait(false);
        if (cachedKey is null || cachedKey.MasterKey.Length != 32) return null;

        string vmkBase64;
        try
        {
            vmkBase64 = Convert.ToBase64String(cachedKey.MasterKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cachedKey.MasterKey);
        }

        var relaySecret = _settings.P2p.Relay.IsConfigured
            ? await _relaySecretStore.LoadAsync(P2pRelaySyncSource.DefaultEntityId, ct).ConfigureAwait(false)
            : null;

        var deviceId = HardwareDeviceIdentity.TryGetStableDeviceId(out var hwId)
            ? hwId
            : (!string.IsNullOrWhiteSpace(_settings.CloudDeviceId) ? _settings.CloudDeviceId : session.ClientDeviceId);

        var (cachedAccess, cachedExpiry) = _cloudClient?.TryGetCachedAccessToken() ?? (null, DateTimeOffset.MinValue);

        return new ResidentP2pHostBundle(
            Enabled: _settings.P2p.HostModeEnabled,
            BaseUrl: _settings.CloudBaseUrl,
            UserId: vault.UserId,
            AppId: vault.AppId,
            KeyVersion: vault.KeyVersion,
            ClientDeviceId: deviceId,
            RefreshToken: session.RefreshToken,
            VaultMasterKeyBase64: vmkBase64,
            AllowWinStream: _settings.P2p.AllowWinStream,
            AllowRdp: _settings.P2p.AllowRdp,
            AllowSsh: _settings.P2p.AllowSsh,
            AllowVnc: _settings.P2p.AllowVnc,
            CustomStunServers: _settings.P2p.CustomStunServers,
            RelayEnabled: _settings.P2p.Relay.Enabled,
            RelayHost: _settings.P2p.Relay.Host,
            RelayPort: _settings.P2p.Relay.Port,
            RelaySecret: relaySecret,
            AccessToken: cachedAccess,
            AccessTokenExpiryUtc: cachedAccess is not null ? cachedExpiry : null);
    }

    private void OnP2pStatusChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = Task.Run(() => SyncBundleToServiceAsync(CancellationToken.None));
    }

    private void OnCloudSessionUpdated(CloudSession session)
    {
        if (_disposed) return;
        _ = Task.Run(() => SyncBundleToServiceAsync(CancellationToken.None));
    }

    private void OnCloudSessionCleared()
    {
        if (_disposed || _isIsolated) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await WindowsResidentP2pProtocol.SendRequestAsync(
                    new ResidentP2pIpcRequest(WindowsResidentP2pProtocol.CmdClearBundle, GuiPid: Environment.ProcessId),
                    timeoutMs: 1200).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _p2p.StatusChanged -= OnP2pStatusChanged;
        if (_tokenStore is CredentialVaultTokenStore cvts)
        {
            cvts.SessionUpdated -= OnCloudSessionUpdated;
            cvts.SessionCleared -= OnCloudSessionCleared;
        }
        _syncGate.Dispose();
    }
}
