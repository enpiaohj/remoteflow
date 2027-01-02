using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteFlow.Core.Diagnostics;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>创建经 SSH 跳转主机的路由。</summary>
public sealed class SshJumpRouteFactory(ILoggerFactory loggerFactory) : ISessionRouteFactory
{
    public ISessionRoute Create(
        ConnectionProfile jump, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt)
        => new SshJumpRoute(jump, credential, hostKeyPolicy, authPrompt, loggerFactory.CreateLogger<SshJumpRoute>());
}

/// <summary>
/// 登录跳转主机并建立到目标的本地端口转发（等同 <c>ssh -L</c>）。每个会话独占一条跳转连接。
/// <para>
/// 跳转主机的主机密钥按<b>跳转主机自己的</b>「主机:端口」校验，与终端会话同一套两轮确认。
/// 目标的身份校验由目标协议完成，且必须以真实目标地址为准，与这里返回的本机地址无关。
/// </para>
/// <para>
/// 转发端口只监听本机回环地址；会话存续期间本机其他进程同样能连到它，这与 <c>ssh -L</c> 一致。
/// </para>
/// </summary>
internal sealed class SshJumpRoute : ISessionRoute
{
    private readonly ConnectionProfile _jump;
    private readonly ISshHostKeyPolicy? _hostKeyPolicy;
    private readonly ISshInteractiveAuthPrompt? _authPrompt;
    private readonly ILogger _logger;
    private readonly Guid _id = Guid.NewGuid();
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, (ForwardedPortLocal Port, RouteEndpoint Endpoint)> _forwards =
        new(StringComparer.OrdinalIgnoreCase);

    private ResolvedCredential? _credential;
    private SshClient? _client;
    private int _disposed;

    public SshJumpRoute(
        ConnectionProfile jump, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt, ILogger logger)
    {
        _jump = jump;
        _credential = credential;
        _hostKeyPolicy = hostKeyPolicy;
        _authPrompt = authPrompt;
        _logger = logger;
    }

    public string JumpName => _jump.Name;

    public string? RouteAddress => _jump.Port == 22
        ? _jump.Host.Trim()
        : $"{_jump.Host.Trim()}:{_jump.Port}";

    public string? RouteHost => _jump.Host.Trim();

    public int? RoutePort => _jump.Port;

    public string TrustHost(string targetHost) => TrustHostFor(targetHost, _jump.Host, _jump.Port);

    internal static string TrustHostFor(string targetHost, string jumpHost, int jumpPort)
    {
        var host = targetHost.Trim();
        var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address));
        return loopback ? $"{targetHost}（经 {jumpHost.Trim()}:{jumpPort}）" : targetHost;
    }

    public async Task<RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        await _mutex.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var key = $"{targetHost}:{targetPort}";
            if (_forwards.TryGetValue(key, out var existing) && _client is { IsConnected: true })
            {
                return existing.Endpoint;
            }

            var client = _client is { IsConnected: true } connected
                ? connected
                : await ConnectAsync(linked.Token).ConfigureAwait(false);

            var (port, endpoint) = StartForward(client, targetHost, targetPort);
            _forwards[key] = (port, endpoint);
            _logger.LogInformation(
                "跳转路由 {RouteId} 已建立转发：经 {JumpHost}:{JumpPort} 到 {TargetHost}:{TargetPort}（本机 {LocalHost}:{LocalPort}）",
                _id, _jump.Host, _jump.Port, targetHost, targetPort, endpoint.Host, endpoint.Port);
            return endpoint;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task<SshClient> ConnectAsync(CancellationToken ct)
    {
        var gate = new SshHostKeyGate(_hostKeyPolicy, _jump.Host, _jump.Port, _logger, _id);

        // 最多两轮：首轮若因主机密钥未信任被我方中止（凭据尚未发送），确认后再来一轮。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            gate.Reset();
            SshClient? client = null;
            SshInteractiveAuth? interactive = null;
            try
            {
                interactive = SshConnectionInfoFactory.CreateInteractiveAuth(
                    _jump.Host, _jump.Port, _credential, _authPrompt, _logger);
                var info = SshConnectionInfoFactory.Build(
                    _jump.Host, _jump.Port, _credential, _jump.Ssh.ConnectTimeoutSeconds, _jump.Ssh.Encoding, interactive);

                client = new SshClient(info);
                client.HostKeyReceived += gate.OnHostKeyReceived;
                // 跳转链路静默中断时要靠保活发现，否则经它的会话会一直显示已连接。
                client.KeepAliveInterval = TimeSpan.FromSeconds(
                    _jump.Ssh.KeepAliveSeconds > 0 ? _jump.Ssh.KeepAliveSeconds : 30);

                using (interactive?.Prepare(client, info, ct))
                {
                    var connecting = client;
                    await Task.Run(() => connecting.ConnectAsync(ct), ct).ConfigureAwait(false);
                }

                client.HostKeyReceived -= gate.OnHostKeyReceived;
                client.ErrorOccurred += OnJumpError;
                _client = client;

                // 认证已完成，凭据不再需要。
                _credential?.Dispose();
                _credential = null;
                return client;
            }
            catch (Exception ex)
            {
                if (client is not null)
                {
                    client.HostKeyReceived -= gate.OnHostKeyReceived;
                    client.Dispose();
                }

                if (ex is OperationCanceledException)
                {
                    throw;
                }

                if (interactive?.UserCancelled == true)
                {
                    throw ConnectionException.FromCode(ConnectionErrorCode.Cancelled, ex);
                }

                if (attempt == 0 && gate.PendingHostKey is { } pending && _hostKeyPolicy is { } policy)
                {
                    var accepted = await policy.ConfirmAndRememberAsync(pending, ct).ConfigureAwait(false);
                    gate.ClearPending();
                    if (accepted)
                    {
                        continue;
                    }

                    throw Fail(
                        pending.IsMismatch ? ConnectionErrorCode.HostKeyMismatch : ConnectionErrorCode.HostKeyRejected, ex);
                }

                _logger.LogError(ex, "跳转路由 {RouteId} 登录跳转主机 {JumpHost}:{JumpPort} 失败", _id, _jump.Host, _jump.Port);
                throw Fail(SshErrorMapper.Map(ex, gate.Failure), ex);
            }
        }

        throw Fail(ConnectionErrorCode.HostKeyRejected, null);
    }

    private ConnectionException Fail(ConnectionErrorCode code, Exception? inner)
    {
        var detail = inner is ConnectionException known ? known.Message : ConnectionException.Describe(code);
        var message = $"无法经由跳转主机“{_jump.Name}”连接：{detail}";
        return inner is null ? new ConnectionException(code, message) : new ConnectionException(code, message, inner);
    }

    private (ForwardedPortLocal, RouteEndpoint) StartForward(SshClient client, string targetHost, int targetPort)
    {
        var preferred = LoopbackAddressFor(TrustHost(targetHost), targetPort);
        foreach (var address in new[] { preferred, "127.0.0.1" })
        {
            var forward = new ForwardedPortLocal(address, targetHost, (uint)targetPort);
            forward.Exception += OnForwardError;
            try
            {
                client.AddForwardedPort(forward);
                forward.Start();
                return (forward, new RouteEndpoint(address, (int)forward.BoundPort));
            }
            catch (Exception ex) when (ex is SocketException or SshException)
            {
                forward.Exception -= OnForwardError;
                TryRemove(client, forward);
                if (address == "127.0.0.1")
                {
                    throw Fail(ConnectionErrorCode.NetworkUnreachable, ex);
                }

                _logger.LogDebug(ex, "跳转路由 {RouteId} 无法监听 {Address}，改用 127.0.0.1", _id, address);
            }
        }

        throw Fail(ConnectionErrorCode.NetworkUnreachable, null);
    }

    /// <summary>
    /// 按目标派生的回环地址（127.x.y.z，避开 127.0.0.1）。同一目标每次相同、不同目标不同：
    /// Windows 远程桌面按服务器地址记住「不再询问」的证书决定，共用一个地址会让各目标的决定混在一起。
    /// </summary>
    internal static string LoopbackAddressFor(string targetHost, int targetPort)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{targetHost.Trim().ToLowerInvariant()}:{targetPort}"));
        return $"127.{hash[0]}.{hash[1]}.{2 + (hash[2] % 253)}";
    }

    private void OnForwardError(object? sender, ExceptionEventArgs e)
        => _logger.LogWarning(
            "跳转路由 {RouteId} 转发出错（请确认跳转主机能访问目标）：{Error}", _id, e.Exception.Message);

    // 跳转连接中断时停掉转发，让经它的会话立刻看到连接断开，而不是挂着没有响应。
    private void OnJumpError(object? sender, ExceptionEventArgs e)
    {
        _logger.LogWarning("跳转路由 {RouteId} 与跳转主机的连接出错：{Error}", _id, e.Exception.Message);
        // 事件在协议库线程上触发，收尾放到线程池。
        _ = Task.Run(async () =>
        {
            await _mutex.WaitAsync().ConfigureAwait(false);
            try
            {
                CloseConnection();
            }
            finally
            {
                _mutex.Release();
            }
        });
    }

    private static void TryRemove(SshClient client, ForwardedPortLocal forward)
    {
        try
        {
            client.RemoveForwardedPort(forward);
        }
        catch (Exception)
        {
            // 尚未加入或连接已断开：无需处理。
        }

        forward.Dispose();
    }

    private void CloseConnection()
    {
        var client = _client;
        _client = null;
        if (client is null)
        {
            return;
        }

        client.ErrorOccurred -= OnJumpError;
        foreach (var (forward, _) in _forwards.Values)
        {
            try
            {
                forward.Exception -= OnForwardError;
                if (forward.IsStarted)
                {
                    forward.Stop();
                }

                TryRemove(client, forward);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "跳转路由 {RouteId} 停止转发时出现异常", _id);
            }
        }

        _forwards.Clear();
        try
        {
            client.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "跳转路由 {RouteId} 释放跳转连接时出现异常", _id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 先取消在途的登录，再等它退出后收尾。
        await _lifetime.CancelAsync().ConfigureAwait(false);

        // 断开是同步阻塞调用，链路异常时可能拖延：放到线程池并设上限，不拖住会话关闭。
        var close = Task.Run(async () =>
        {
            await _mutex.WaitAsync().ConfigureAwait(false);
            try
            {
                CloseConnection();
                _credential?.Dispose();
                _credential = null;
            }
            finally
            {
                _mutex.Release();
            }
        });
        await Task.WhenAny(close, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        close.ObserveFault();
    }
}
