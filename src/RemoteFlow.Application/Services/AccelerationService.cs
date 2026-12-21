using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Diagnostics;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 独立的高性能加速通道服务（Hysteria2 / QUIC + BBR/Brutal + 内置纯 MIT Hysteria2 系统代理引擎）。
/// SSH 仅作为控制面用于部署、检测、BBR 调优与卸载，数据流量完全不走 SSH 动态转发。
/// </summary>
public sealed class AccelerationService(
    IAccelerationConfigBuilder configBuilder,
    IAccelerationEngine engine,
    IAccelerationSystemProxy systemProxy,
    IAccelerationSecretStore secretStore,
    IAccelerationDeployer deployer,
    CredentialService credentials,
    AppSettings settings,
    JsonSettingsStore settingsStore,
    ILogger<AccelerationService> logger,
    Func<int, TimeSpan, CancellationToken, Task<AccelerationProbeResult>>? tunnelProbe = null) : IAccelerationService
{
    private readonly Func<int, TimeSpan, CancellationToken, Task<AccelerationProbeResult>> _tunnelProbe =
        tunnelProbe ?? ProbeTunnelThroughMixedPortAsync;
    private readonly SemaphoreSlim _mutex = new(1, 1);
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

                settings.Acceleration.Nodes.RemoveAll(n => n.LinkedSshProfileId == sshProfile.Id);
                settings.Acceleration.Nodes.Add(result.Node);
                settings.Acceleration.ActiveNodeId = result.Node.Id;
                await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);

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
        if (ActiveNode?.LinkedSshProfileId == sshProfile.Id)
            await StopAsync(ct).ConfigureAwait(false);

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        await deployer.UninstallAsync(sshProfile, enteredCredential ?? stored!, removeBbrSysctl, ct).ConfigureAwait(false);

        var removed = settings.Acceleration.Nodes.Where(n => n.LinkedSshProfileId == sshProfile.Id).ToList();
        foreach (var node in removed)
        {
            await secretStore.DeleteAsync(node.Id, ct).ConfigureAwait(false);
            settings.Acceleration.Nodes.Remove(node);
            if (settings.Acceleration.ActiveNodeId == node.Id)
                settings.Acceleration.ActiveNodeId = null;
        }
        await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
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
            await secretStore.DeleteAsync(nodeId, ct).ConfigureAwait(false);
            settings.Acceleration.Nodes.RemoveAll(n => n.Id == nodeId);
            if (settings.Acceleration.ActiveNodeId == nodeId)
                settings.Acceleration.ActiveNodeId = null;
            await settingsStore.SaveAsync(settings, ct).ConfigureAwait(false);
        }
        finally { _mutex.Release(); }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try { await CheckHealthLockedAsync().ConfigureAwait(false); }
        finally { _mutex.Release(); }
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
        lock (_lifecycle) _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
