using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.P2p;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Windows.WinStream;

namespace RemoteFlow.App.Services;

/// <summary>
/// 运行在 Windows 系统服务（<c>RemoteFlowHostService</c>，Session 0 / LocalSystem）中的 24/7 常驻 P2P 被控宿主：
/// • 开机自启、关闭主界面甚至系统处于锁屏界面时持续保持本机直连在线并响应 P2P WinStream / RDP / SSH / VNC 入站；
/// • 通过仅限本机的命名管道 <c>RemoteFlow.P2pHostService.v1</c> 与主界面实行严格互斥租约：
///   主界面打开时交出 RefreshToken 并暂停信令（保留已有 UDP 媒体会话不断线），避免 RefreshToken 轮换家族吊销与重复在线；
///   主界面正常退出或异常崩溃退出后，立即在 ≤1.5 秒内接管并继续保持在线（0ms 断线交接）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsResidentP2pHostRunner : IAsyncDisposable
{
    private readonly Action<string> _log;
    private readonly string _bundleFilePath;
    private readonly string _pipeName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILoggerFactory _loggerFactory;

    private ResidentP2pHostBundle? _bundle;
    private int _guiLeasePid;
    private P2pCoordinatorService? _coordinator;
    private AppsCloudClient? _cloudClient;
    private HttpClient? _httpClient;
    private ResidentVaultContextProvider? _vaultProvider;
    private ResidentVaultContextProvider? _tcpVaultProvider;
    private WinStreamTcpListener? _tcpListener;
    private ResidentCloudTokenStore? _tokenStore;
    private ResidentRelaySecretStore? _relaySecretStore;
    private AppSettings? _settings;

    public WindowsResidentP2pHostRunner(
        Action<string> log,
        string? bundleFilePath = null,
        string? pipeName = null)
    {
        _log = log;
        _bundleFilePath = bundleFilePath ?? WindowsResidentP2pProtocol.BundleFilePath;
        _pipeName = pipeName ?? WindowsResidentP2pProtocol.PipeName;
        _loggerFactory = new DelegateLoggerFactory(log);
    }

    public static async Task RunAsync(CancellationToken ct, Action<string> log)
    {
        await using var runner = new WindowsResidentP2pHostRunner(log);
        await runner.ExecuteAsync(ct).ConfigureAwait(false);
    }

    public async Task ExecuteAsync(CancellationToken ct)
    {
        _log("常驻 P2P 被控服务子系统已启动。");

        // 优先拉起命名管道与租约巡检，确保 GUI 随时可接管；
        // 若开机/版本升级重启服务时已有交互式 RemoteFlow 主界面进程运行，严禁直接用磁盘旧 RefreshToken
        // 发起 /api/v1/auth/refresh（否则必与主界面并发刷新触发 AppsCloud 整族吊销导致掉线！）。
        var pipeTask = RunPipeServerLoopAsync(ct);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _bundle = WindowsResidentP2pProtocol.LoadEncryptedBundle(_bundleFilePath);
            if (_bundle is { Enabled: true })
            {
                await SyncTcpListenerLockedAsync().ConfigureAwait(false);
                var runningGuiPid = FindRunningInteractiveGuiPid();
                if (runningGuiPid > 0)
                {
                    _guiLeasePid = runningGuiPid;
                    _log($"服务启动时检测到交互式主界面（PID={runningGuiPid}）运行中，保持 P2P 信令租约由主界面持有，跳过后台刷新令牌。");
                }
                else
                {
                    _log("已加载已授权的常驻 P2P 被控配置，准备自动上线。");
                    await StartCoordinatorLockedAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                _log("尚未配置常驻 P2P 被控凭据（等待主界面首次同步或被控模式未开启）。");
            }
        }
        finally
        {
            _gate.Release();
        }

        var watchTask = WatchGuiLeaseLoopAsync(ct);

        try
        {
            await Task.WhenAll(pipeTask, watchTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
                await DisposeCoordinatorLockedAsync(sendOfflineNotice: true).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private async Task RunPipeServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                var security = WinStreamBrokerProtocol.CreateLocalOnlyPipeSecurity();
                pipe = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 64 * 1024,
                    outBufferSize: 64 * 1024,
                    security);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var clientPipe = pipe;
                pipe = null;
                _ = Task.Run(() => HandlePipeClientAsync(clientPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _log($"常驻 P2P 命名管道监听异常：{ex.Message}");
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(5));
                var req = await WindowsResidentP2pProtocol.ReadFrameAsync<ResidentP2pIpcRequest>(pipe, reqCts.Token).ConfigureAwait(false);
                if (req is null) return;

                var resp = await ProcessRequestAsync(req, ct).ConfigureAwait(false);
                await WindowsResidentP2pProtocol.WriteFrameAsync(pipe, resp, reqCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"处理常驻 P2P IPC 请求异常：{ex.Message}");
            }
        }
    }

    internal async Task<ResidentP2pIpcResponse> ProcessRequestAsync(ResidentP2pIpcRequest req, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            switch (req.Command)
            {
                case WindowsResidentP2pProtocol.CmdGuiAcquire:
                {
                    if (req.GuiPid > 0) _guiLeasePid = req.GuiPid;
                    // 仅暂停服务侧心跳与 SSE（绝不调用 RemovePresenceAsync，绝不切断已在进行的 UDP 媒体会话），
                    // 并等待任何在途 /api/v1/auth/refresh 完整落盘后再把最新 RefreshToken + AccessToken 交还主界面，
                    // 彻底杜绝“中途取消丢失新令牌、主界面重放旧令牌触发整族吊销”！
                    if (_coordinator is not null)
                    {
                        await _coordinator.PauseSignalingKeepSessionsAsync(ct).ConfigureAwait(false);
                    }
                    if (_cloudClient is not null)
                    {
                        try
                        {
                            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            waitCts.CancelAfter(TimeSpan.FromSeconds(4));
                            await _cloudClient.WaitPendingRefreshAsync(waitCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    var latestToken = _tokenStore?.CurrentRefreshToken ?? _bundle?.RefreshToken;
                    var (cachedAccess, cachedExpiry) = _cloudClient?.TryGetCachedAccessToken() ?? (null, DateTimeOffset.MinValue);
                    _log($"主界面（PID={_guiLeasePid}）已接管 P2P 信令租约（保留在途会话={_coordinator?.ActiveHostSessionCount ?? 0}）");
                    return new ResidentP2pIpcResponse(
                        Ok: true,
                        ResidentConfigured: _bundle is { Enabled: true },
                        ResidentActive: _coordinator?.IsHostModeRunning ?? false,
                        ActiveSessions: _coordinator?.ActiveHostSessionCount ?? 0,
                        GuiLeasePid: _guiLeasePid,
                        LatestRefreshToken: latestToken,
                        StatusSummary: _coordinator?.HostStatusSummary ?? "已由主界面托管",
                        LatestAccessToken: cachedAccess,
                        LatestAccessTokenExpiryUtc: cachedAccess is not null ? cachedExpiry : null);
                }

                case WindowsResidentP2pProtocol.CmdSyncBundle:
                {
                    if (req.GuiPid > 0) _guiLeasePid = req.GuiPid;
                    if (req.Bundle is null)
                        return new ResidentP2pIpcResponse(Ok: false, Error: "Bundle is null.");

                    if (!req.Bundle.Enabled)
                    {
                        _bundle = null;
                        WindowsResidentP2pProtocol.DeleteEncryptedBundle(_bundleFilePath);
                        await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
                        await DisposeCoordinatorLockedAsync(sendOfflineNotice: false).ConfigureAwait(false);
                        _log("主界面同步关闭了常驻被控模式，已擦除本机常驻加密凭据。");
                        return new ResidentP2pIpcResponse(Ok: true, ResidentConfigured: false, GuiLeasePid: _guiLeasePid);
                    }

                    _bundle = req.Bundle;
                    WindowsResidentP2pProtocol.SaveEncryptedBundle(req.Bundle, _bundleFilePath);
                    // 同步更新内存中的最新令牌与配置（但不启动心跳，因当前由 GUI 持有租约），同时保持 TCP 15910 高速隧道监听常驻。
                    if (_tokenStore is not null && !string.IsNullOrWhiteSpace(req.Bundle.RefreshToken))
                    {
                        _tokenStore.UpdateFromExternal(req.Bundle);
                    }
                    if (_cloudClient is not null && !string.IsNullOrWhiteSpace(req.Bundle.AccessToken)
                        && req.Bundle.AccessTokenExpiryUtc is { } syncExp)
                    {
                        _cloudClient.SeedAccessToken(req.Bundle.AccessToken, syncExp);
                    }
                    await SyncTcpListenerLockedAsync().ConfigureAwait(false);
                    return new ResidentP2pIpcResponse(
                        Ok: true,
                        ResidentConfigured: true,
                        ResidentActive: _coordinator?.IsHostModeRunning ?? false,
                        ActiveSessions: _coordinator?.ActiveHostSessionCount ?? 0,
                        GuiLeasePid: _guiLeasePid);
                }

                case WindowsResidentP2pProtocol.CmdGuiRelease:
                {
                    if (req.Bundle is not null)
                    {
                        if (req.Bundle.Enabled)
                        {
                            _bundle = req.Bundle;
                            WindowsResidentP2pProtocol.SaveEncryptedBundle(req.Bundle, _bundleFilePath);
                        }
                        else
                        {
                            _bundle = null;
                            WindowsResidentP2pProtocol.DeleteEncryptedBundle(_bundleFilePath);
                        }
                    }

                    if (req.GuiPid <= 0 || req.GuiPid == _guiLeasePid)
                        _guiLeasePid = 0;

                    var handedOff = false;
                    if (_bundle is { Enabled: true })
                    {
                        await SyncTcpListenerLockedAsync().ConfigureAwait(false);
                        await StartCoordinatorLockedAsync(ct).ConfigureAwait(false);
                        handedOff = true;
                        _log("主界面已退出，常驻 P2P 被控服务无缝接管在线（0ms 断线交接）。");
                    }
                    else
                    {
                        await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
                        await DisposeCoordinatorLockedAsync(sendOfflineNotice: true).ConfigureAwait(false);
                    }

                    return new ResidentP2pIpcResponse(
                        Ok: true,
                        HandedOff: handedOff,
                        ResidentConfigured: _bundle is { Enabled: true },
                        ResidentActive: _coordinator?.IsHostModeRunning ?? false,
                        ActiveSessions: _coordinator?.ActiveHostSessionCount ?? 0,
                        GuiLeasePid: _guiLeasePid,
                        StatusSummary: _coordinator?.HostStatusSummary);
                }

                case WindowsResidentP2pProtocol.CmdClearBundle:
                {
                    _bundle = null;
                    WindowsResidentP2pProtocol.DeleteEncryptedBundle(_bundleFilePath);
                    await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
                    await DisposeCoordinatorLockedAsync(sendOfflineNotice: _guiLeasePid == 0).ConfigureAwait(false);
                    _log("已清除常驻 P2P 被控加密凭据并停止后台驻留。");
                    return new ResidentP2pIpcResponse(Ok: true, ResidentConfigured: false, ResidentActive: false);
                }

                case WindowsResidentP2pProtocol.CmdStatus:
                {
                    return new ResidentP2pIpcResponse(
                        Ok: true,
                        ResidentConfigured: _bundle is { Enabled: true },
                        ResidentActive: _coordinator?.IsHostModeRunning ?? false,
                        ActiveSessions: _coordinator?.ActiveHostSessionCount ?? 0,
                        GuiLeasePid: _guiLeasePid,
                        StatusSummary: _coordinator?.HostStatusSummary ?? (_bundle is { Enabled: true } ? "常驻被控就绪" : "待同步云端凭据"));
                }

                default:
                    return new ResidentP2pIpcResponse(Ok: false, Error: $"Unknown command: {req.Command}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WatchGuiLeaseLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException) { break; }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_guiLeasePid > 0 && !IsProcessAlive(_guiLeasePid))
                {
                    var deadPid = _guiLeasePid;
                    _guiLeasePid = 0;
                    if (_bundle is { Enabled: true })
                    {
                        _log($"检测到主界面进程（PID={deadPid}）已退出，常驻 P2P 被控服务自动接管在线。");
                        await StartCoordinatorLockedAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static int FindRunningInteractiveGuiPid()
    {
        try
        {
            var myPid = Environment.ProcessId;
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == myPid) continue;
                    // 后台服务运行在 Session 0；任何 SessionId > 0 且进程名以 RemoteFlow 开头的均为主界面实例。
                    if (p.SessionId <= 0) continue;
                    if (p.ProcessName.StartsWith("RemoteFlow", StringComparison.OrdinalIgnoreCase))
                        return p.Id;
                }
            }
        }
        catch { }
        return 0;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private async Task StartCoordinatorLockedAsync(CancellationToken ct)
    {
        var bundle = _bundle;
        if (bundle is null || !bundle.Enabled || string.IsNullOrWhiteSpace(bundle.BaseUrl)
            || string.IsNullOrWhiteSpace(bundle.RefreshToken) || string.IsNullOrWhiteSpace(bundle.VaultMasterKeyBase64))
        {
            return;
        }

        byte[] vmk;
        try { vmk = Convert.FromBase64String(bundle.VaultMasterKeyBase64); }
        catch { return; }
        if (vmk.Length != 32)
        {
            CryptographicOperations.ZeroMemory(vmk);
            return;
        }

        // 若已有旧协调器且没有在途会话，则重建以应用最新配置与凭据；若有在途会话则仅更新配置并恢复心跳。
        if (_coordinator is not null && _coordinator.ActiveHostSessionCount == 0)
        {
            await DisposeCoordinatorLockedAsync(sendOfflineNotice: false).ConfigureAwait(false);
        }

        if (_coordinator is not null)
        {
            ApplyBundleToSettings(_settings!, bundle);
            _tokenStore?.UpdateFromExternal(bundle);
            if (!string.IsNullOrWhiteSpace(bundle.AccessToken) && bundle.AccessTokenExpiryUtc is { } exp)
                _cloudClient?.SeedAccessToken(bundle.AccessToken, exp);
            _relaySecretStore?.SetSecret(bundle.RelaySecret);
            _vaultProvider?.Update(bundle.UserId, bundle.AppId, bundle.KeyVersion, vmk);
            CryptographicOperations.ZeroMemory(vmk);
            await _coordinator.SyncHostModeAsync(ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var settings = new AppSettings();
            ApplyBundleToSettings(settings, bundle);
            _settings = settings;

            var endpoint = new CloudEndpoint { BaseUrl = bundle.BaseUrl };
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _httpClient = http;

            var tokenStore = new ResidentCloudTokenStore(bundle, updatedToken =>
            {
                if (_bundle is not null)
                {
                    _bundle = _bundle with { RefreshToken = updatedToken };
                    try { WindowsResidentP2pProtocol.SaveEncryptedBundle(_bundle, _bundleFilePath); }
                    catch (Exception ex) { _log($"保存常驻服务轮换 RefreshToken 失败：{ex.Message}"); }
                }
            });
            _tokenStore = tokenStore;

            var cloudClient = new AppsCloudClient(http, endpoint, tokenStore, _loggerFactory.CreateLogger<AppsCloudClient>());
            if (!string.IsNullOrWhiteSpace(bundle.AccessToken) && bundle.AccessTokenExpiryUtc is { } bundleExp)
            {
                cloudClient.SeedAccessToken(bundle.AccessToken, bundleExp);
            }
            _cloudClient = cloudClient;
            var signaling = new AppsCloudP2pSignalingClient(cloudClient, _loggerFactory.CreateLogger<AppsCloudP2pSignalingClient>());
            var vaultProvider = new ResidentVaultContextProvider(bundle.UserId, bundle.AppId, bundle.KeyVersion, vmk);
            _vaultProvider = vaultProvider;
            var relayStore = new ResidentRelaySecretStore(bundle.RelaySecret);
            _relaySecretStore = relayStore;

            var dummySettingsPath = Path.Combine(WindowsResidentP2pProtocol.BundleDirectory, "service-runtime-settings.json");
            var settingsStore = new JsonSettingsStore(dummySettingsPath, NullLogger<JsonSettingsStore>.Instance);
            var winStreamFactory = new WinStreamHostSessionFactory(_loggerFactory);

            _coordinator = new P2pCoordinatorService(
                signaling,
                vaultProvider,
                relayStore,
                settings,
                settingsStore,
                logger: _loggerFactory.CreateLogger<P2pCoordinatorService>(),
                winStreamHost: winStreamFactory);

            await _coordinator.SyncHostModeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vmk);
        }
    }

    private static void ApplyBundleToSettings(AppSettings settings, ResidentP2pHostBundle bundle)
    {
        settings.CloudBaseUrl = bundle.BaseUrl;
        settings.CloudDeviceId = bundle.ClientDeviceId;
        settings.P2p.HostModeEnabled = bundle.Enabled;
        settings.P2p.AllowWinStream = bundle.AllowWinStream;
        settings.P2p.AllowRdp = bundle.AllowRdp;
        settings.P2p.AllowSsh = bundle.AllowSsh;
        settings.P2p.AllowVnc = bundle.AllowVnc;
        settings.P2p.CustomStunServers = bundle.CustomStunServers ?? string.Empty;
        settings.P2p.Relay.Enabled = bundle.RelayEnabled;
        settings.P2p.Relay.Host = bundle.RelayHost ?? string.Empty;
        settings.P2p.Relay.Port = bundle.RelayPort is >= 1 and <= 65535 ? bundle.RelayPort : 15910;
    }

    private async Task SyncTcpListenerLockedAsync()
    {
        var bundle = _bundle;
        if (bundle is not { Enabled: true, AllowWinStream: true } || string.IsNullOrWhiteSpace(bundle.VaultMasterKeyBase64))
        {
            await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
            return;
        }

        byte[] vmk;
        try { vmk = Convert.FromBase64String(bundle.VaultMasterKeyBase64); }
        catch { return; }
        if (vmk.Length != 32)
        {
            CryptographicOperations.ZeroMemory(vmk);
            return;
        }

        try
        {
            if (_tcpVaultProvider is null)
            {
                _tcpVaultProvider = new ResidentVaultContextProvider(bundle.UserId, bundle.AppId, bundle.KeyVersion, vmk);
            }
            else
            {
                _tcpVaultProvider.Update(bundle.UserId, bundle.AppId, bundle.KeyVersion, vmk);
            }

            if (_tcpListener is null)
            {
                _tcpListener = new WinStreamTcpListener(
                    _tcpVaultProvider,
                    new WinStreamHostSessionFactory(_loggerFactory),
                    _loggerFactory.CreateLogger<WinStreamTcpListener>());
            }
            if (!_tcpListener.IsListening)
            {
                _tcpListener.TryStart();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vmk);
        }
    }

    private async Task DisposeTcpListenerLockedAsync()
    {
        if (_tcpListener is not null)
        {
            try { await _tcpListener.DisposeAsync().ConfigureAwait(false); } catch { }
            _tcpListener = null;
        }
        _tcpVaultProvider?.Dispose();
        _tcpVaultProvider = null;
    }

    private async Task DisposeCoordinatorLockedAsync(bool sendOfflineNotice)
    {
        if (_coordinator is not null)
        {
            _coordinator.SuppressOfflineOnDispose = !sendOfflineNotice;
            try { await _coordinator.DisposeAsync().ConfigureAwait(false); } catch { }
            _coordinator = null;
        }
        _vaultProvider?.Dispose();
        _vaultProvider = null;
        _cloudClient = null;
        _httpClient?.Dispose();
        _httpClient = null;
        _tokenStore = null;
        _relaySecretStore = null;
        _settings = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await DisposeTcpListenerLockedAsync().ConfigureAwait(false);
            await DisposeCoordinatorLockedAsync(sendOfflineNotice: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private sealed class ResidentCloudTokenStore : ICloudTokenStore
    {
        private readonly object _lock = new();
        private readonly Action<string> _onTokenRotated;
        private CloudSession? _session;

        public ResidentCloudTokenStore(ResidentP2pHostBundle bundle, Action<string> onTokenRotated)
        {
            _onTokenRotated = onTokenRotated;
            _session = new CloudSession(bundle.RefreshToken, bundle.UserId, bundle.AppId, bundle.ClientDeviceId);
        }

        public string? CurrentRefreshToken
        {
            get { lock (_lock) return _session?.RefreshToken; }
        }

        public void UpdateFromExternal(ResidentP2pHostBundle bundle)
        {
            lock (_lock)
            {
                _session = new CloudSession(bundle.RefreshToken, bundle.UserId, bundle.AppId, bundle.ClientDeviceId);
            }
        }

        public Task<CloudSession?> GetAsync(CancellationToken ct = default)
        {
            lock (_lock) return Task.FromResult(_session);
        }

        public Task SetAsync(CloudSession session, CancellationToken ct = default)
        {
            lock (_lock) _session = session;
            if (!string.IsNullOrWhiteSpace(session.RefreshToken))
                _onTokenRotated(session.RefreshToken);
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken ct = default)
        {
            lock (_lock) _session = null;
            return Task.CompletedTask;
        }
    }

    private sealed class ResidentVaultContextProvider : IP2pVaultContextProvider, IDisposable
    {
        private readonly object _lock = new();
        private Guid _userId;
        private string _appId;
        private int _keyVersion;
        private VaultSession? _session;

        public ResidentVaultContextProvider(Guid userId, string appId, int keyVersion, ReadOnlySpan<byte> masterKey)
        {
            _userId = userId;
            _appId = appId;
            _keyVersion = keyVersion;
            _session = new VaultSession(masterKey);
        }

        public void Update(Guid userId, string appId, int keyVersion, ReadOnlySpan<byte> masterKey)
        {
            lock (_lock)
            {
                _session?.Dispose();
                _userId = userId;
                _appId = appId;
                _keyVersion = keyVersion;
                _session = new VaultSession(masterKey);
            }
        }

        public bool TryGetVaultContext(out P2pVaultContext context)
        {
            lock (_lock)
            {
                if (_session is { IsUnlocked: true } s && _userId != Guid.Empty)
                {
                    context = new P2pVaultContext(_userId, _appId, _keyVersion, s);
                    return true;
                }
            }
            context = null!;
            return false;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }
    }

    private sealed class ResidentRelaySecretStore(string? initialSecret) : IP2pRelaySecretStore
    {
        private string? _secret = initialSecret;
        public void SetSecret(string? secret) => _secret = secret;
        public Task SaveAsync(string relayKey, string secret, CancellationToken ct = default) { _secret = secret; return Task.CompletedTask; }
        public Task<string?> LoadAsync(string relayKey, CancellationToken ct = default) => Task.FromResult(_secret);
        public Task DeleteAsync(string relayKey, CancellationToken ct = default) { _secret = null; return Task.CompletedTask; }
    }

    private sealed class DelegateLoggerFactory(Action<string> sink) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new DelegateLogger(categoryName, sink);
        public void Dispose() { }

        private sealed class DelegateLogger(string category, Action<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                var shortCat = category.LastIndexOf('.') is int idx and >= 0 ? category[(idx + 1)..] : category;
                var msg = formatter(state, exception);
                sink($"[{logLevel.ToString()[..3].ToUpperInvariant()}] {shortCat}: {msg}{(exception is not null ? " | " + exception.Message : string.Empty)}");
            }
        }
    }
}
