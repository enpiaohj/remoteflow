using Microsoft.Extensions.Logging;
using Renci.SshNet;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Proxy;
using RemoteFlow.Infrastructure.Settings;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace RemoteFlow.Application.Services;

/// <summary>
/// SSH 系统代理服务：把一条在线的 SSH 连接变成 SOCKS5 代理，并把 Windows 系统代理（WinINet）
/// 指向 127.0.0.1:端口，让本机所有走系统代理的应用经该 SSH 服务器转发流量。
/// <para>
/// 代理复用工作台里已连接会话的 SSH 连接（<see cref="ForwardedPortDynamic"/> 动态端口转发），
/// 不新建 SSH 连接。SSH 会话断开时自动停止代理并恢复系统代理设置。
/// 代理目标（<see cref="AppSettings.ProxyConnectionId"/>）由本服务负责持久化：
/// 启动成功写入，停止 / 断线自动停止时清除。
/// </para>
/// <para>依赖 Windows 注册表代理读写，仅 Windows 版注册与使用。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SshProxyService : ISshProxyService
{
    private const string LoopbackHost = "127.0.0.1";

    private readonly SessionManager _sessions;
    private readonly WindowsProxyHelper _systemProxy = new();
    private readonly AppSettings _settings;
    private readonly JsonSettingsStore _settingsStore;
    private readonly ILogger<SshProxyService> _logger;

    /// <summary>串行化 Start / Stop / Refresh，避免并发启动出两个转发端口。</summary>
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private ForwardedPortDynamic? _forwardedPort;
    private SshClient? _sshClient;

    public SocksProxyState State { get; private set; } = SocksProxyState.Idle;

    public ConnectionProfile? ActiveProfile { get; private set; }

    public int? LocalPort { get; private set; }

    public event EventHandler<SocksProxyStateChangedEventArgs>? StateChanged;

    /// <inheritdoc/>
    public string? DescribeSystemProxyConflict() => WindowsProxyHelper.DescribeExistingProxy();

    public SshProxyService(
        SessionManager sessions,
        AppSettings settings,
        JsonSettingsStore settingsStore,
        ILogger<SshProxyService> logger)
    {
        _sessions = sessions;
        _settings = settings;
        _settingsStore = settingsStore;
        _logger = logger;

        // 任意会话状态跳变（含 SSH 断开）都检查一次代理是否仍有效；断线自动停止。
        // 事件可能在任意线程触发，RefreshAsync 内部有互斥锁保护。
        _sessions.SessionsChanged += OnSessionsChanged;
    }

    private void OnSessionsChanged(object? sender, EventArgs e)
        => _ = RefreshSafeAsync();

    private async Task RefreshSafeAsync()
    {
        try
        {
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "检查 SSH 系统代理状态失败");
        }
    }

    /// <summary>启动代理。目标连接必须存在已连接的 SSH 会话。</summary>
    public async Task StartAsync(ConnectionProfile profile, int? localPort = null, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is not (SocksProxyState.Idle or SocksProxyState.Error))
            {
                throw new InvalidOperationException("已有代理在运行，请先停止当前的代理。");
            }

            var port = localPort ?? _settings.ProxyLocalPort;
            SetState(SocksProxyState.Starting);
            ActiveProfile = profile;

            try
            {
                var session = _sessions.GetSession(profile.Id);
                if (session is not ITransportSession transport
                    || transport.GetTransportClient() is not SshClient client
                    || !client.IsConnected)
                {
                    throw new InvalidOperationException("该 SSH 连接当前未连接，无法作为代理。");
                }

                _sshClient = client;
                _forwardedPort = new ForwardedPortDynamic(LoopbackHost, (uint)port);
                client.AddForwardedPort(_forwardedPort);
                try
                {
                    _forwardedPort.Start();
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    throw new InvalidOperationException(
                        $"本地端口 {port} 已被其他程序占用。可在「设置 › 代理」中更换本地端口后重试。");
                }

                LocalPort = port;

                // 代理地址用 socks= 前缀：裸 host:port 在系统代理里是 HTTP 代理语义，
                // 浏览器会发 HTTP CONNECT 到 SOCKS5 服务，全部失败（v0.47.0-rc.1 教训）。
                _systemProxy.SetProxy(
                    $"socks={LoopbackHost}:{port}",
                    _settings.ProxyNoProxyRules);

                // 先持久化目标 Id 再广播 Active：指示器在事件到达时读 ProxyConnectionId
                // 取目标名，先广播后写会导致目标名空白（v0.47.0-rc.1 教训）。
                _settings.ProxyConnectionId = profile.Id;
                await PersistProxyTargetAsync().ConfigureAwait(false);
                SetState(SocksProxyState.Active);
                _logger.LogInformation(
                    "SSH 系统代理已启动：{Name} → socks={Host}:{Port}（绕过规则已与原有列表合并）",
                    profile.Name, LoopbackHost, port);
            }
            catch (Exception)
            {
                // 部分创建的资源全部回收；系统代理仅在已写入时恢复。
                CleanupForwardedPort();
                _systemProxy.Restore();
                LocalPort = null;
                ActiveProfile = null;
                _sshClient = null;
                SetState(SocksProxyState.Error);
                throw;
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>停止代理并恢复系统代理设置。幂等。</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is SocksProxyState.Idle or SocksProxyState.Error)
            {
                return;
            }

            SetState(SocksProxyState.Stopping);
            await StopCoreAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("SSH 系统代理已停止，系统代理设置已恢复");
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// 会话状态变化后的巡检：目标会话不再连接 / 转发端口失效时自动停止。
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SocksProxyState.Active || ActiveProfile is null)
            {
                return;
            }

            var session = _sessions.GetSession(ActiveProfile.Id);
            if (session is not ITransportSession transport
                || transport.GetTransportClient() is not SshClient client
                || !client.IsConnected)
            {
                // 目标会话已经断开（或被关闭重建中）：停止代理，用户重连后再手动开启。
                SetState(SocksProxyState.Stopping);
                await StopCoreAsync(ct).ConfigureAwait(false);
                _logger.LogWarning("SSH 会话已断开，系统代理已自动停止");
                return;
            }

            // 同一条 SSH 连接上重建过的客户端（自动重连会换 SshClient 实例）：
            // 客户端实例换了就迁到新的，端口保持不变，系统代理无需改动。
            if (!ReferenceEquals(_sshClient, client))
            {
                var port = LocalPort ?? _settings.ProxyLocalPort;
                CleanupForwardedPort();
                _sshClient = client;
                _forwardedPort = new ForwardedPortDynamic(LoopbackHost, (uint)port);
                client.AddForwardedPort(_forwardedPort);
                _forwardedPort.Start();
                _logger.LogInformation("SSH 连接已重建，系统代理已迁移到新连接（端口 {Port} 不变）", port);
            }
            else if (_forwardedPort is null || !_forwardedPort.IsStarted)
            {
                var port = LocalPort ?? _settings.ProxyLocalPort;
                CleanupForwardedPort();
                _forwardedPort = new ForwardedPortDynamic(LoopbackHost, (uint)port);
                _sshClient.AddForwardedPort(_forwardedPort);
                _forwardedPort.Start();
                _logger.LogInformation("SOCKS5 转发失效，已在原连接上重建（端口 {Port}）", port);
            }
        }
        catch (Exception ex)
        {
            // 巡检失败按最保守处理：把代理停掉，避免系统代理指向一个不受控的状态。
            _logger.LogWarning(ex, "SSH 系统代理巡检失败，自动停止");
            try
            {
                SetState(SocksProxyState.Stopping);
                await StopCoreAsync(ct).ConfigureAwait(false);
            }
            catch (Exception stopEx)
            {
                _logger.LogError(stopEx, "SSH 系统代理自动停止失败");
                SetState(SocksProxyState.Error, stopEx.Message);
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>停止的实际动作（调用方须已持有互斥锁）。幂等。</summary>
    private async Task StopCoreAsync(CancellationToken ct)
    {
        try
        {
            _systemProxy.Restore();
        }
        finally
        {
            CleanupForwardedPort();
            _sshClient = null;
            LocalPort = null;
            ActiveProfile = null;
            SetState(SocksProxyState.Idle);
            _settings.ProxyConnectionId = null;
            await PersistProxyTargetAsync().ConfigureAwait(false);
        }
    }

    private void CleanupForwardedPort()
    {
        try
        {
            if (_forwardedPort is null)
            {
                return;
            }

            if (_forwardedPort.IsStarted)
            {
                _forwardedPort.Stop();
            }

            _sshClient?.RemoveForwardedPort(_forwardedPort);
            _forwardedPort.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理 SOCKS5 转发端口失败");
        }
        finally
        {
            _forwardedPort = null;
        }
    }

    private async Task PersistProxyTargetAsync()
    {
        try
        {
            await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存代理目标设置失败");
        }
    }

    private void SetState(SocksProxyState newState, string? errorMessage = null)
    {
        var oldState = State;
        State = newState;
        StateChanged?.Invoke(this, new SocksProxyStateChangedEventArgs(oldState, newState, errorMessage));
    }

    public async ValueTask DisposeAsync()
    {
        _sessions.SessionsChanged -= OnSessionsChanged;
        await StopAsync().ConfigureAwait(false);
        _mutex.Dispose();
    }
}
