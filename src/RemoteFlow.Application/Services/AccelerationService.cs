using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Diagnostics;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 独立的高性能加速通道服务（Hysteria2 / QUIC + BBR/Brutal + 内置纯 MIT Hysteria2 系统代理引擎）。
/// SSH 仅作为控制面用于部署、检测、BBR 调优与卸载，数据流量完全不走 SSH 动态转发。
/// </summary>
public sealed class AccelerationService : IAccelerationService
{
    private readonly IAccelerationConfigBuilder configBuilder;
    private readonly IAccelerationEngine engine;
    private readonly IAccelerationSystemProxy systemProxy;
    private readonly IAccelerationSecretStore secretStore;
    private readonly IAccelerationDeployer deployer;
    private readonly CredentialService credentials;
    private readonly AppSettings settings;
    private readonly JsonSettingsStore settingsStore;
    private readonly ILogger<AccelerationService> logger;
    private readonly ISyncChangeTracker _sync;
    private readonly ProxyNodeChangeBus? _changeBus;
    private readonly Func<int, TimeSpan, CancellationToken, Task<AccelerationProbeResult>> _tunnelProbe;

    public AccelerationService(
        IAccelerationConfigBuilder configBuilder,
        IAccelerationEngine engine,
        IAccelerationSystemProxy systemProxy,
        IAccelerationSecretStore secretStore,
        IAccelerationDeployer deployer,
        CredentialService credentials,
        AppSettings settings,
        JsonSettingsStore settingsStore,
        ILogger<AccelerationService> logger,
        Func<int, TimeSpan, CancellationToken, Task<AccelerationProbeResult>>? tunnelProbe = null,
        ISyncChangeTracker? syncTracker = null,
        ProxyNodeChangeBus? changeBus = null)
    {
        this.configBuilder = configBuilder;
        this.engine = engine;
        this.systemProxy = systemProxy;
        this.secretStore = secretStore;
        this.deployer = deployer;
        this.credentials = credentials;
        this.settings = settings;
        this.settingsStore = settingsStore;
        this.logger = logger;
        _tunnelProbe = tunnelProbe ?? ProbeTunnelThroughMixedPortAsync;
        _sync = syncTracker ?? NoOpSyncChangeTracker.Instance;
        _changeBus = changeBus;
        if (_changeBus is not null)
            _changeBus.NodesChanged += OnExternalNodesChanged;
    }

    private void OnExternalNodesChanged(object? sender, EventArgs e)
        => SetState(_state, LastError, ProgressMessage);
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly ConcurrentDictionary<Guid, RemoteProxyOnlineSummary> _onlineSummaries = new();
    private readonly object _lifecycle = new();
    private CancellationTokenSource? _starting;
    private CancellationTokenSource? _watch;
    private bool _disposed;
    private volatile AccelerationState _state;

    public AccelerationState State => _state;
    public AccelerationMode Mode { get; private set; }
    public AccelerationNode? ActiveNode { get; private set; }
    public int? LocalMixedPort { get; private set; }
    public string? LastError { get; private set; }
    public string? ProgressMessage { get; private set; }
    public Guid? LastErrorNodeId { get; private set; }
    public event EventHandler<AccelerationStateChangedEventArgs>? StateChanged;
    public event EventHandler? OnlineSummariesChanged;

    public RemoteProxyOnlineSummary? GetRemoteOnlineSummary(Guid sshProfileId) =>
        _onlineSummaries.TryGetValue(sshProfileId, out var summary) ? summary : null;

    public IReadOnlyList<RemoteProxyOnlineSummary> GetAllRemoteOnlineSummaries() =>
        _onlineSummaries.Values
            .OrderBy(s => s.ServerName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string? DescribeSystemProxyConflict() => systemProxy.DescribeExistingProxy();

    public AccelerationStatusSnapshot GetSnapshot() => new(
        State, Mode, ActiveNode?.Name, LocalMixedPort, LastError);

    public AccelerationNode? FindNodeForSshProfile(Guid sshProfileId) =>
        settings.Acceleration.Nodes.FirstOrDefault(n => n.LinkedSshProfileId == sshProfileId);

    public async Task<AccelerationProbeResult> TestConnectivityAsync(CancellationToken ct = default)
    {
        if (State != AccelerationState.Active || LocalMixedPort is not { } port || ActiveNode is not { } node)
            return new AccelerationProbeResult(false, 0, "网络代理当前未运行。");
        return await _tunnelProbe(port, TimeSpan.FromSeconds(6), ct) is { } probe
            ? EnrichProbeResult(probe, node, Mode, port)
            : new AccelerationProbeResult(false, 0, "无法完成连接测试。");
    }

    private static AccelerationProbeResult EnrichProbeResult(
        AccelerationProbeResult baseResult,
        AccelerationNode node,
        AccelerationMode mode,
        int localPort)
    {
        var cc = node.UpMbps > 0 && node.DownMbps > 0
            ? $"Brutal ({node.UpMbps}/{node.DownMbps} Mbps)"
            : "BBR（自适应）";
        if (node.UseSalamanderObfs) cc += " · Salamander 混淆";
        var modeText = "系统代理（HTTP / SOCKS5h）";
        var fp = node.TlsFingerprintSha256.Length >= 16 ? node.TlsFingerprintSha256[..16] + "…" : node.TlsFingerprintSha256;

        var lines = new List<string>
        {
            $"状态：{(baseResult.Success ? "连接正常" : "连接失败")}",
            $"远程节点：{node.ServerHost}:{node.ServerPort} (UDP)",
            $"本地端口：127.0.0.1:{localPort}",
            $"代理模式：{modeText}",
            $"拥塞控制：{cc}",
        };
        if (!string.IsNullOrEmpty(fp)) lines.Add($"TLS 指纹：{fp}（已固定）");
        lines.Add(baseResult.Success
            ? $"握手延迟：{baseResult.ElapsedMs} ms"
            : $"原因：{baseResult.Message}");
        if (baseResult.Success && !string.IsNullOrWhiteSpace(baseResult.Message) && baseResult.Message.StartsWith("EXIT_IP=", StringComparison.Ordinal))
            lines.Add($"出口 IP：{baseResult.Message["EXIT_IP=".Length..]}");

        return baseResult with { Message = string.Join('\n', lines) };
    }

    // 经本地混合代理端口发一次纯 IP CONNECT + TLS 握手探针，并尝试读取出口 IP（不写日志、不发送任何用户数据）。
    internal static async Task<AccelerationProbeResult> ProbeTunnelThroughMixedPortAsync(
        int mixedPort, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, mixedPort, cts.Token).ConfigureAwait(false);
            using var stream = client.GetStream();
            var req = "CONNECT 1.1.1.1:443 HTTP/1.1\r\nHost: 1.1.1.1:443\r\nConnection: close\r\n\r\n"u8.ToArray();
            await stream.WriteAsync(req, cts.Token).ConfigureAwait(false);

            var header = new byte[512];
            int total = 0;
            while (total < header.Length)
            {
                int n = await stream.ReadAsync(header.AsMemory(total), cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (Encoding.ASCII.GetString(header, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                    break;
            }
            var resp = Encoding.ASCII.GetString(header, 0, total);
            if (!resp.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) &&
                !resp.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
            {
                return new AccelerationProbeResult(false, sw.ElapsedMilliseconds, "本地代理入口拒绝了探测连接。");
            }

            // 本地混合代理在收到首个请求时才向远程发起真实 QUIC/Hysteria2 握手；用最小 TLS 握手探测响应。
            using var ssl = new System.Net.Security.SslStream(stream, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "cloudflare-dns.com",
            }, cts.Token).ConfigureAwait(false);

            var handshakeMs = sw.ElapsedMilliseconds;
            var exitIp = await TryFetchExitIpAsync(mixedPort, cts.Token).ConfigureAwait(false);
            return new AccelerationProbeResult(
                true,
                handshakeMs,
                string.IsNullOrEmpty(exitIp) ? $"握手耗时 {handshakeMs} ms" : $"EXIT_IP={exitIp}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AccelerationProbeResult(false, sw.ElapsedMilliseconds, "QUIC 隧道握手超时。请检查远程 UDP 端口、网络安全组 (NSG) 或防火墙设置。");
        }
        catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException)
        {
            return new AccelerationProbeResult(false, sw.ElapsedMilliseconds, "QUIC 隧道连接被重置或失败。请检查远程 UDP 端口、防火墙及服务状态。");
        }
    }

    private static async Task<string?> TryFetchExitIpAsync(int mixedPort, CancellationToken ct)
    {
        try
        {
            using var ipTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ipTimeout.CancelAfter(TimeSpan.FromSeconds(2.5));
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                UseProxy = true,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2.5) };
            var text = (await http.GetStringAsync("https://api.ipify.org", ipTimeout.Token).ConfigureAwait(false)).Trim();
            return IPAddress.TryParse(text, out var ip) ? ip.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<RemoteBbrStatus> ProbeRemoteAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器可用于检测和部署代理服务。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        return await deployer.ProbeAsync(sshProfile, enteredCredential ?? stored!, ct).ConfigureAwait(false);
    }

    public async Task<AccelerationDeployResult> DeployRemoteAsync(
        ConnectionProfile sshProfile,
        AccelerationDeployOptions options,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器可用于部署代理服务。");

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is AccelerationState.Active or AccelerationState.Starting)
                throw new InvalidOperationException("请先停止当前网络代理，再部署远程服务。");

            SetState(AccelerationState.Deploying);
            try
            {
                using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
                var result = await deployer.DeployAsync(sshProfile, enteredCredential ?? stored!, options, ct)
                    .ConfigureAwait(false);

                // 先安全加密保存密钥，再持久化非敏感节点元数据（绝不向日志输出密钥）。
                await secretStore.SaveAsync(result.Node.Id, result.Secret, ct).ConfigureAwait(false);

                var replacedIds = settings.Acceleration.Nodes
                    .Where(n => n.LinkedSshProfileId == sshProfile.Id)
                    .Select(n => n.Id)
                    .ToList();
                settings.Acceleration.Nodes.RemoveAll(n => n.LinkedSshProfileId == sshProfile.Id);
                settings.Acceleration.Nodes.Add(result.Node);
                settings.Acceleration.ActiveNodeId = result.Node.Id;
                await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);

                foreach (var oldId in replacedIds)
                {
                    await secretStore.DeleteAsync(oldId, ct).ConfigureAwait(false);
                    await _sync.TrackDeleteAsync(SyncEntityTypes.ProxyNode, oldId.ToString(), ct).ConfigureAwait(false);
                }
                await _sync.TrackUpsertAsync(SyncEntityTypes.ProxyNode, result.Node.Id.ToString(), ct).ConfigureAwait(false);

                SetState(AccelerationState.Idle);
                return result;
            }
            catch (Exception ex)
            {
                logger.LogWarning("部署加速服务端失败：{ErrorType}", ex.GetType().Name);
                SetState(AccelerationState.Error, ex.Message);
                throw;
            }
        }
        finally { _mutex.Release(); }
    }

    public async Task UninstallRemoteAsync(
        ConnectionProfile sshProfile,
        bool removeBbrSysctl = false,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        var localNode = FindNodeForSshProfile(sshProfile.Id);
        if (localNode?.IsAdmin == false)
            throw new InvalidOperationException("仅管理员设备可以卸载远程代理服务；普通设备请在“管理用户”中移除本设备。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        var cred = enteredCredential ?? stored!;

        // 服务端双重校验：若远程服务存在用户列表，确认当前设备确为管理员（users[0]），防止第 2 台未接入或普通设备误卸载。
        RemoteServerUsersSnapshot? remoteSnap = null;
        try { remoteSnap = await deployer.ListUsersAsync(sshProfile, cred, ct).ConfigureAwait(false); }
        catch (Exception) { /* 远程配置已损坏或半安装状态时仍允许管理员尝试清理 */ }

        if (remoteSnap is { Users.Count: > 0 })
        {
            var adminUser = remoteSnap.Users[0];
            bool isVerifiedAdmin = false;
            if (localNode is not null)
            {
                if (!string.IsNullOrWhiteSpace(localNode.AccountName)
                    && string.Equals(localNode.AccountName, adminUser.Name, StringComparison.OrdinalIgnoreCase))
                {
                    isVerifiedAdmin = true;
                }
                else if (await MatchesLocalNodePasswordAsync(localNode.Id, adminUser.Password, ct).ConfigureAwait(false))
                {
                    isVerifiedAdmin = true;
                }
            }
            if (!isVerifiedAdmin)
                throw new InvalidOperationException("仅管理员设备可以卸载远程代理服务，以避免影响其他已连接设备。");
        }

        if (ActiveNode?.LinkedSshProfileId == sshProfile.Id)
            await StopAsync(ct).ConfigureAwait(false);

        await deployer.UninstallAsync(sshProfile, cred, removeBbrSysctl, ct).ConfigureAwait(false);

        var removed = settings.Acceleration.Nodes.Where(n => n.LinkedSshProfileId == sshProfile.Id).ToList();
        foreach (var node in removed)
        {
            await secretStore.DeleteAsync(node.Id, ct).ConfigureAwait(false);
            settings.Acceleration.Nodes.Remove(node);
            if (settings.Acceleration.ActiveNodeId == node.Id)
                settings.Acceleration.ActiveNodeId = null;
            await _sync.TrackDeleteAsync(SyncEntityTypes.ProxyNode, node.Id.ToString(), ct).ConfigureAwait(false);
        }
        await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        if (_onlineSummaries.TryRemove(sshProfile.Id, out _))
            RaiseOnlineSummariesChanged();
        SetState(State == AccelerationState.Error ? AccelerationState.Idle : State);
    }

    public async Task StartAsync(Guid nodeId, AccelerationMode? modeOverride = null, CancellationToken ct = default)
    {
        var node = settings.Acceleration.Nodes.FirstOrDefault(n => n.Id == nodeId)
            ?? throw new InvalidOperationException("未找到指定的代理节点，请先通过 SSH 一键部署。");
        var mode = AccelerationMode.SystemProxy;
        var port = settings.Acceleration.LocalMixedPort;
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(settings), "本地混合代理端口必须在 1024–65535 之间。");

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_mutex.Wait(0, ct)) throw new InvalidOperationException("网络代理操作正在进行中。");
            _starting = startup;
        }

        try
        {
            if (State is not (AccelerationState.Idle or AccelerationState.Error) || systemProxy.IsProxySet || engine.IsRunning)
                throw new InvalidOperationException("请先停止当前网络代理。");

            var token = startup.Token;
            Mode = mode;
            ActiveNode = node.Clone();
            LastErrorNodeId = null;
            SetState(AccelerationState.Starting, progress: "正在准备引擎…");

            try
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                token.ThrowIfCancellationRequested();

                engine.EnsureAvailable(mode);
                var secret = await secretStore.LoadAsync(node.Id, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("未找到此代理节点的安全密钥，请重新部署。");

                var pinned = await ResolveServerAddressesAsync(node.ServerHost, token).ConfigureAwait(false);
                var configJson = configBuilder.BuildClientConfig(
                    node, secret, mode, port, settings.Acceleration.BypassRules, pinned);

                SetState(AccelerationState.Starting, progress: "正在启动本地引擎…");
                await engine.StartAsync(configJson, mode, port, pinned, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                // 先验证远程 QUIC/Hysteria2 是否能完成握手，失败时不接管系统代理以避免断网。
                SetState(AccelerationState.Starting, progress: "正在验证连接…");
                var probe = await _tunnelProbe(port, TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
                if (!probe.Success)
                {
                    var engineDetail = engine.LastErrorSummary;
                    var reason = string.IsNullOrEmpty(engineDetail)
                        ? probe.Message
                        : $"{engineDetail}（未接管系统代理，本地网络不受影响）";
                    throw new InvalidOperationException(reason);
                }

                // 应用 Windows 系统代理（以及可选的用户级命令行代理环境变量）。
                SetState(AccelerationState.Starting, progress: "正在应用代理设置…");
                systemProxy.Apply(port, settings.Acceleration.BypassRules, settings.Acceleration.SyncCommandLineProxyEnvironment);
                settings.Acceleration.ActiveNodeId = node.Id;
                await settingsStore.SaveAsync(settings, token).ConfigureAwait(false);

                if (!engine.IsRunning)
                    throw new InvalidOperationException("代理引擎未能保持运行。");
                if (!systemProxy.IsEffective)
                    throw new InvalidOperationException("系统代理设置已被其他程序更改。");

                LocalMixedPort = port;
                SetState(AccelerationState.Active);
                _watch = new CancellationTokenSource();
                _ = WatchAsync(_watch.Token);
            }
            catch (Exception ex)
            {
                var cancelled = token.IsCancellationRequested || ex is OperationCanceledException;
                if (!cancelled) LastErrorNodeId = node.Id;
                await CleanupAsync(cancelled ? AccelerationState.Idle : AccelerationState.Error,
                    cancelled ? null : ex.Message).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw;
            }
        }
        finally
        {
            lock (_lifecycle) _starting = null;
            _mutex.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Task acquire;
        lock (_lifecycle)
        {
            ct.ThrowIfCancellationRequested();
            _starting?.CancelAsync().ObserveFault();
            acquire = _mutex.WaitAsync(ct);
        }
        await acquire.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (State == AccelerationState.Idle && !systemProxy.IsProxySet && !engine.IsRunning) return;
            LastErrorNodeId = null;
            SetState(AccelerationState.Stopping, progress: "正在停止并恢复代理设置…");
            await CleanupAsync(AccelerationState.Idle).ConfigureAwait(false);
        }
        finally { _mutex.Release(); }
    }

    public async Task DeleteNodeAsync(Guid nodeId, CancellationToken ct = default)
    {
        if (ActiveNode?.Id == nodeId)
            await StopAsync(ct).ConfigureAwait(false);
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removedSshIds = settings.Acceleration.Nodes
                .Where(n => n.Id == nodeId && n.LinkedSshProfileId is not null)
                .Select(n => n.LinkedSshProfileId!.Value)
                .ToList();
            await secretStore.DeleteAsync(nodeId, ct).ConfigureAwait(false);
            settings.Acceleration.Nodes.RemoveAll(n => n.Id == nodeId);
            if (settings.Acceleration.ActiveNodeId == nodeId)
                settings.Acceleration.ActiveNodeId = null;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            await _sync.TrackDeleteAsync(SyncEntityTypes.ProxyNode, nodeId.ToString(), ct).ConfigureAwait(false);
            bool removedSummary = false;
            foreach (var sshId in removedSshIds)
                removedSummary |= _onlineSummaries.TryRemove(sshId, out _);
            if (removedSummary) RaiseOnlineSummariesChanged();
            SetState(State == AccelerationState.Error ? AccelerationState.Idle : State);
        }
        finally { _mutex.Release(); }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try { await CheckHealthLockedAsync().ConfigureAwait(false); }
        finally { _mutex.Release(); }
    }

    public async Task<AccelerationDeployResult> AdoptRemoteAsync(
        ConnectionProfile sshProfile,
        string? preferredUserName = null,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器可用于接入现有代理服务。");

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
            var result = await deployer.AdoptExistingAsync(sshProfile, enteredCredential ?? stored!, preferredUserName, ct)
                .ConfigureAwait(false);

            await secretStore.SaveAsync(result.Node.Id, result.Secret, ct).ConfigureAwait(false);

            var replacedIds = settings.Acceleration.Nodes
                .Where(n => n.LinkedSshProfileId == sshProfile.Id)
                .Select(n => n.Id)
                .ToList();
            settings.Acceleration.Nodes.RemoveAll(n => n.LinkedSshProfileId == sshProfile.Id);
            settings.Acceleration.Nodes.Add(result.Node);
            settings.Acceleration.ActiveNodeId = result.Node.Id;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            foreach (var oldId in replacedIds)
            {
                await secretStore.DeleteAsync(oldId, ct).ConfigureAwait(false);
                await _sync.TrackDeleteAsync(SyncEntityTypes.ProxyNode, oldId.ToString(), ct).ConfigureAwait(false);
            }
            await _sync.TrackUpsertAsync(SyncEntityTypes.ProxyNode, result.Node.Id.ToString(), ct).ConfigureAwait(false);
            SetState(State == AccelerationState.Error ? AccelerationState.Idle : State);
            return result;
        }
        finally { _mutex.Release(); }
    }

    public async Task<AccelerationNode> ImportShareUriAsync(string shareUri, CancellationToken ct = default)
    {
        if (!Hysteria2Uri.TryParse(shareUri, out var parsedNode, out var parsedSecret, out var error)
            || parsedNode is null || parsedSecret is null)
            throw new InvalidOperationException(error);

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = settings.Acceleration.Nodes.FirstOrDefault(n =>
                n.LinkedSshProfileId is null &&
                string.Equals(n.ServerHost, parsedNode.ServerHost, StringComparison.OrdinalIgnoreCase) &&
                n.ServerPort == parsedNode.ServerPort &&
                string.Equals(n.Name, parsedNode.Name, StringComparison.OrdinalIgnoreCase));

            var target = existing ?? parsedNode;
            if (existing is not null)
            {
                existing.Sni = parsedNode.Sni;
                existing.CertificatePem = parsedNode.CertificatePem;
                existing.TlsFingerprintSha256 = parsedNode.TlsFingerprintSha256;
                existing.UseSalamanderObfs = parsedNode.UseSalamanderObfs;
                existing.UpMbps = parsedNode.UpMbps;
                existing.DownMbps = parsedNode.DownMbps;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            else
            {
                settings.Acceleration.Nodes.Add(parsedNode);
            }

            await secretStore.SaveAsync(target.Id, parsedSecret, ct).ConfigureAwait(false);
            settings.Acceleration.ActiveNodeId = target.Id;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            await _sync.TrackUpsertAsync(SyncEntityTypes.ProxyNode, target.Id.ToString(), ct).ConfigureAwait(false);
            return target.Clone();
        }
        finally { _mutex.Release(); }
    }

    public async Task<string> ExportShareUriAsync(Guid nodeId, CancellationToken ct = default)
    {
        var node = settings.Acceleration.Nodes.FirstOrDefault(n => n.Id == nodeId)
            ?? throw new InvalidOperationException("未找到指定的代理节点。");
        var secret = await secretStore.LoadAsync(node.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("未找到此代理节点的安全密钥，无法生成共享链接。");
        return Hysteria2Uri.BuildShareUri(node, secret);
    }

    public async Task<bool> MatchesLocalNodePasswordAsync(Guid nodeId, string candidatePassword, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(candidatePassword)) return false;
        var secret = await secretStore.LoadAsync(nodeId, ct).ConfigureAwait(false);
        return secret is not null && string.Equals(secret.Password, candidatePassword, StringComparison.Ordinal);
    }

    public async Task<RemoteServerUsersSnapshot> ListRemoteUsersAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器支持管理远程代理用户。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        try
        {
            var snap = await deployer.ListUsersAsync(sshProfile, enteredCredential ?? stored!, ct).ConfigureAwait(false);
            await TryRecordOnlineSummaryAsync(sshProfile, snap, ct).ConfigureAwait(false);
            return snap;
        }
        catch (RemoteProxyServiceNotDeployedException)
        {
            if (_onlineSummaries.TryRemove(sshProfile.Id, out _))
                RaiseOnlineSummariesChanged();
            throw;
        }
    }

    public async Task<RemoteServerUsersSnapshot> AddRemoteUserAsync(
        ConnectionProfile sshProfile,
        string userName,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器支持管理远程代理用户。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        var snap = await deployer.AddUserAsync(sshProfile, enteredCredential ?? stored!, userName, ct).ConfigureAwait(false);
        await TryRecordOnlineSummaryAsync(sshProfile, snap, ct).ConfigureAwait(false);
        return snap;
    }

    public async Task<RemoteServerUsersSnapshot> RemoveRemoteUserAsync(
        ConnectionProfile sshProfile,
        string userName,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器支持管理远程代理用户。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        var snap = await deployer.RemoveUserAsync(sshProfile, enteredCredential ?? stored!, userName, ct).ConfigureAwait(false);
        await TryRecordOnlineSummaryAsync(sshProfile, snap, ct).ConfigureAwait(false);
        return snap;
    }

    public async Task<bool> RemoveSelfDeviceAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        var localNode = FindNodeForSshProfile(sshProfile.Id);
        if (localNode is null) return false;

        bool removedRemotely = false;
        if (!string.IsNullOrWhiteSpace(localNode.AccountName))
        {
            try
            {
                await RemoveRemoteUserAsync(sshProfile, localNode.AccountName, enteredCredential, ct).ConfigureAwait(false);
                removedRemotely = true;
            }
            catch (RemoteProxyServiceNotDeployedException)
            {
                // 管理员已卸载远程服务（退出码 20）：视为远程已无此设备，继续清理本地节点。
                removedRemotely = false;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("未找到用户", StringComparison.Ordinal))
            {
                // 管理员已在远程移除当前设备：继续清理本地节点。
                removedRemotely = false;
            }
        }

        await DeleteNodeAsync(localNode.Id, ct).ConfigureAwait(false);
        return removedRemotely;
    }

    public async Task<RemoteServerUsersSnapshot> EnableRemoteOnlineMonitoringAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器支持在线用户监控。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        var snap = await deployer.EnableOnlineMonitoringAsync(sshProfile, enteredCredential ?? stored!, ct).ConfigureAwait(false);
        await TryRecordOnlineSummaryAsync(sshProfile, snap, ct).ConfigureAwait(false);
        return snap;
    }

    public async Task<RemoteServerUsersSnapshot> ClaimRemoteAdminAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 服务器支持接管远程代理管理员权限。");

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = FindNodeForSshProfile(sshProfile.Id);
            using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
            var (deployResult, snap) = await deployer.PromoteToAdminAsync(
                sshProfile,
                enteredCredential ?? stored!,
                existing?.AccountName,
                ct).ConfigureAwait(false);

            AccelerationNode target;
            if (existing is not null)
            {
                existing.Name = string.IsNullOrWhiteSpace(existing.Name) ? deployResult.Node.Name : existing.Name;
                existing.ServerHost = deployResult.Node.ServerHost;
                existing.ServerPort = deployResult.Node.ServerPort;
                existing.Sni = deployResult.Node.Sni;
                existing.CertificatePem = deployResult.Node.CertificatePem;
                existing.TlsFingerprintSha256 = deployResult.Node.TlsFingerprintSha256;
                existing.UseSalamanderObfs = deployResult.Node.UseSalamanderObfs;
                existing.UpMbps = deployResult.Node.UpMbps;
                existing.DownMbps = deployResult.Node.DownMbps;
                existing.AccountName = deployResult.Node.AccountName;
                existing.IsAdmin = true;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow;
                target = existing;
            }
            else
            {
                target = deployResult.Node;
                settings.Acceleration.Nodes.Add(target);
            }

            await secretStore.SaveAsync(target.Id, deployResult.Secret, ct).ConfigureAwait(false);
            settings.Acceleration.ActiveNodeId ??= target.Id;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            await _sync.TrackUpsertAsync(SyncEntityTypes.ProxyNode, target.Id.ToString(), ct).ConfigureAwait(false);

            if (ActiveNode?.Id == target.Id)
                ActiveNode = target.Clone();

            await TryRecordOnlineSummaryAsync(sshProfile, snap, ct).ConfigureAwait(false);
            SetState(State == AccelerationState.Error ? AccelerationState.Idle : State);
            return snap;
        }
        finally { _mutex.Release(); }
    }

    public async Task SyncNodeForEditedProfileAsync(
        ConnectionProfile editedProfile,
        string? previousName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(editedProfile);
        if (editedProfile.Protocol != RemoteFlow.Core.Models.ProtocolType.Ssh) return;

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var node = FindNodeForSshProfile(editedProfile.Id);
            if (node is null) return;

            bool changed = false;
            var newHost = editedProfile.Host.Trim();
            if (!string.IsNullOrEmpty(newHost) && !string.Equals(node.ServerHost, newHost, StringComparison.OrdinalIgnoreCase))
            {
                node.ServerHost = newHost;
                changed = true;
            }

            var expectedOldName = string.IsNullOrWhiteSpace(previousName) ? null : $"{previousName} · Hy2";
            var newNodeName = $"{editedProfile.Name} · Hy2";
            if ((string.IsNullOrWhiteSpace(node.Name) || string.Equals(node.Name, expectedOldName, StringComparison.Ordinal))
                && !string.Equals(node.Name, newNodeName, StringComparison.Ordinal))
            {
                node.Name = newNodeName;
                changed = true;
            }

            if (_onlineSummaries.TryGetValue(editedProfile.Id, out var oldSummary)
                && !string.Equals(oldSummary.ServerName, editedProfile.Name, StringComparison.Ordinal))
            {
                _onlineSummaries[editedProfile.Id] = oldSummary with { ServerName = editedProfile.Name };
                RaiseOnlineSummariesChanged();
            }

            if (!changed) return;

            node.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
            await _sync.TrackUpsertAsync(SyncEntityTypes.ProxyNode, node.Id.ToString(), ct).ConfigureAwait(false);
            if (ActiveNode?.Id == node.Id)
                ActiveNode = node.Clone();
            SetState(_state, LastError, ProgressMessage);
        }
        finally { _mutex.Release(); }
    }

    public Task RefreshAdminOnlineSummariesAsync(
        IReadOnlyList<ConnectionProfile> sshProfiles,
        CancellationToken ct = default)
        => RefreshRemoteStatesAsync(sshProfiles, includeNonAdminPresenceCheck: false, ct);

    public async Task RefreshRemoteStatesAsync(
        IReadOnlyList<ConnectionProfile> sshProfiles,
        bool includeNonAdminPresenceCheck = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfiles);
        var profileById = sshProfiles
            .Where(p => p.Protocol == RemoteFlow.Core.Models.ProtocolType.Ssh)
            .ToDictionary(p => p.Id);

        // 管理员主机探测实时在线用户与配置；普通设备仅在显式刷新（includeNonAdminPresenceCheck）时只读检查 systemd 服务是否仍在安装。
        var adminTargets = new List<(ConnectionProfile Profile, AccelerationNode Node)>();
        var nonAdminTargets = new List<(ConnectionProfile Profile, AccelerationNode Node)>();
        var validAdminSshIds = new HashSet<Guid>();
        foreach (var node in settings.Acceleration.Nodes.ToList())
        {
            if (node.LinkedSshProfileId is not { } sshId)
                continue;
            if (!profileById.TryGetValue(sshId, out var profile))
                continue;

            if (node.IsAdmin == false)
            {
                if (includeNonAdminPresenceCheck && profile.CredentialId is not null)
                    nonAdminTargets.Add((profile, node));
                continue;
            }

            validAdminSshIds.Add(sshId);
            if (profile.CredentialId is not null)
                adminTargets.Add((profile, node));
        }

        bool changed = false;
        foreach (var key in _onlineSummaries.Keys.ToList())
        {
            if (!validAdminSshIds.Contains(key))
                changed |= _onlineSummaries.TryRemove(key, out _);
        }

        if (adminTargets.Count > 0 || nonAdminTargets.Count > 0)
        {
            using var gate = new SemaphoreSlim(3, 3);

            var adminTasks = adminTargets.Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var perHostCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perHostCts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var stored = await ResolveCredentialAsync(item.Profile, null, perHostCts.Token).ConfigureAwait(false);
                    if (stored is null) return;
                    var snap = await deployer.ListUsersAsync(item.Profile, stored, perHostCts.Token).ConfigureAwait(false);
                    if (await TryRecordOnlineSummaryAsync(item.Profile, snap, perHostCts.Token, raiseEvent: false).ConfigureAwait(false))
                        changed = true;
                }
                catch (RemoteProxyServiceNotDeployedException)
                {
                    // 远程服务已被卸载（退出码 20）：自动清理本地失效节点并移除在线缓存。
                    await DeleteNodeAsync(item.Node.Id, ct).ConfigureAwait(false);
                    changed = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception) { /* 单台主机离线或暂不可达不影响其余主机与界面 */ }
                finally { gate.Release(); }
            });

            var nonAdminTasks = nonAdminTargets.Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var perHostCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perHostCts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var stored = await ResolveCredentialAsync(item.Profile, null, perHostCts.Token).ConfigureAwait(false);
                    if (stored is null) return;
                    // 只读检查 systemd 单元是否存在，绝不读取 config.json 或暴露其他用户在线状态。
                    var status = await deployer.ProbeAsync(item.Profile, stored, perHostCts.Token).ConfigureAwait(false);
                    if (!status.ServiceInstalled)
                    {
                        await DeleteNodeAsync(item.Node.Id, ct).ConfigureAwait(false);
                        changed = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception) { /* 静默忽略单台主机暂不可达 */ }
                finally { gate.Release(); }
            });

            await Task.WhenAll(adminTasks.Concat(nonAdminTasks)).ConfigureAwait(false);
        }

        if (changed)
            RaiseOnlineSummariesChanged();
    }

    private async Task<bool> TryRecordOnlineSummaryAsync(
        ConnectionProfile sshProfile,
        RemoteServerUsersSnapshot snap,
        CancellationToken ct,
        bool raiseEvent = true)
    {
        var node = FindNodeForSshProfile(sshProfile.Id);
        if (node is null || node.IsAdmin == false || snap.Users.Count == 0)
        {
            var removed = _onlineSummaries.TryRemove(sshProfile.Id, out _);
            if (removed && raiseEvent) RaiseOnlineSummariesChanged();
            return removed;
        }

        var adminUser = snap.Users[0];
        bool verifiedAdmin =
            (!string.IsNullOrWhiteSpace(node.AccountName)
                && string.Equals(node.AccountName, adminUser.Name, StringComparison.OrdinalIgnoreCase))
            || await MatchesLocalNodePasswordAsync(node.Id, adminUser.Password, ct).ConfigureAwait(false);

        if (!verifiedAdmin)
        {
            // 自愈：若本地节点实为普通用户（非 users[0]），标记 IsAdmin=false 并清理在线缓存。
            if (node.IsAdmin != false)
            {
                node.IsAdmin = false;
                try { await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false); } catch { }
            }
            var removed = _onlineSummaries.TryRemove(sshProfile.Id, out _);
            if (removed && raiseEvent) RaiseOnlineSummariesChanged();
            return removed;
        }

        var onlineUsers = (snap.Activities ?? [])
            .Where(a => a.IsOnline)
            .OrderByDescending(a => a.ActiveConnections)
            .ToList();

        var summary = new RemoteProxyOnlineSummary(
            SshProfileId: sshProfile.Id,
            NodeId: node.Id,
            ServerName: string.IsNullOrWhiteSpace(sshProfile.Name) ? node.Name : sshProfile.Name,
            ServerPort: snap.ListenPort,
            MonitoringEnabled: snap.OnlineMonitoringEnabled,
            OnlineUserCount: onlineUsers.Count,
            AuthorizedUserCount: snap.Users.Count,
            TotalActiveConnections: onlineUsers.Sum(u => u.ActiveConnections),
            OnlineUsers: onlineUsers,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        _onlineSummaries[sshProfile.Id] = summary;
        if (raiseEvent) RaiseOnlineSummariesChanged();
        return true;
    }

    private void RaiseOnlineSummariesChanged()
    {
        if (OnlineSummariesChanged is not { } handlers) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception ex) { logger.LogWarning("通知在线用户统计变更失败：{ErrorType}", ex.GetType().Name); }
        }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _mutex.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (State != AccelerationState.Active) return;
                    await CheckHealthLockedAsync().ConfigureAwait(false);
                }
                finally { _mutex.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError("加速通道巡检失败：{ErrorType}", ex.GetType().Name); }
    }

    private async Task CheckHealthLockedAsync()
    {
        if (State != AccelerationState.Active) return;
        string? error;
        try
        {
            error = !engine.IsRunning ? "代理引擎已意外退出，已停止并恢复代理设置。"
                : !systemProxy.IsEffective ? "系统代理已被其他程序更改，网络代理已停止。"
                : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("检查网络代理状态失败：{ErrorType}", ex.GetType().Name);
            error = "无法确认网络代理状态，已停止并恢复设置。";
        }
        if (error is null) return;
        SetState(AccelerationState.Stopping);
        await CleanupAsync(AccelerationState.Error, error).ConfigureAwait(false);
    }

    private async Task CleanupAsync(AccelerationState finalState, string? error = null)
    {
        _watch?.Cancel();
        _watch?.Dispose();
        _watch = null;

        Exception? failure = null;
        try { if (systemProxy.IsProxySet) systemProxy.Restore(); }
        catch (Exception ex) { failure = ex; }

        try { await engine.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { failure ??= ex; }

        ActiveNode = null;
        LocalMixedPort = null;

        if (failure is not null)
        {
            const string msg = "网络代理清理失败，请重试停止并检查 Windows 代理设置。";
            SetState(AccelerationState.Error, msg);
            throw new InvalidOperationException(msg, failure);
        }
        SetState(finalState, error);
    }

    private async Task<ResolvedCredential?> ResolveCredentialAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential,
        CancellationToken ct)
    {
        if (enteredCredential is not null)
        {
            enteredCredential.ThrowIfDisposed();
            if (enteredCredential.SecretMissing)
                throw ConnectionException.FromCode(ConnectionErrorCode.CredentialSecretMissing);
            return null;
        }
        if (sshProfile.CredentialId is not { } id)
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        var resolved = await credentials.ResolveAsync(id, ct).ConfigureAwait(false)
            ?? throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        resolved.ThrowIfDisposed();
        if (resolved.SecretMissing)
        {
            resolved.Dispose();
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialSecretMissing);
        }
        return resolved;
    }

    private static async Task<IPAddress[]> ResolveServerAddressesAsync(string serverHost, CancellationToken ct)
    {
        var host = serverHost.Trim();
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var preferred = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Concat(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6))
            .ToArray();
        if (preferred.Length == 0)
            throw new InvalidOperationException("无法解析加速节点地址。");
        return preferred;
    }

    private void SetState(AccelerationState state, string? error = null, string? progress = null)
    {
        var previous = _state;
        _state = state;
        LastError = error;
        ProgressMessage = progress;
        var args = new AccelerationStateChangedEventArgs(previous, state, error, progress);
        if (StateChanged is not { } handlers) return;
        foreach (EventHandler<AccelerationStateChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception ex) { logger.LogWarning("通知加速通道状态失败：{ErrorType}", ex.GetType().Name); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_changeBus is not null)
            _changeBus.NodesChanged -= OnExternalNodesChanged;
        lock (_lifecycle) _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
