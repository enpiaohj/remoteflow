using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>管理内置纯 MIT Hysteria2 系统代理引擎进程（免管理员权限、私有运行目录、kill-on-close 作业）。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAccelerationEngine : IAccelerationEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _status = new();
    private readonly TimeSpan _startup = TimeSpan.FromSeconds(15);
    private readonly TimeSpan _poll = TimeSpan.FromMilliseconds(50);

    private Hy2EngineProcess? _child;
    private CancellationTokenSource? _starting;
    private bool _ready;
    private string? _lastError;

    public string? LastErrorSummary => _child?.LastErrorSummary ?? _lastError;

    public bool IsRunning
    {
        get
        {
            lock (_status)
                return _ready && _child is { Exited: false };
        }
    }

    public void EnsureAvailable(AccelerationMode mode)
    {
        Hy2EngineInstallation.Verify();
    }

    public async Task StartAsync(
        string configJson,
        AccelerationMode mode,
        int localMixedPort,
        IReadOnlyList<IPAddress> pinnedServerAddresses,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configJson);
        if (localMixedPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(localMixedPort));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_child is not null)
                throw new InvalidOperationException("上一次加速引擎尚未停止或清理完成。");

            using var deadline = new CancellationTokenSource(_startup);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            lock (_status) _starting = lifetime;
            var token = lifetime.Token;

            try
            {
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    EnsureAvailable(mode);
                    token.ThrowIfCancellationRequested();
                    _child = Hy2EngineProcess.Start(configJson);
                }, token).ConfigureAwait(false);

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (_child!.Exited)
                    {
                        _lastError = _child.LastErrorSummary;
                        var detail = string.IsNullOrEmpty(_lastError) ? string.Empty : $"：{_lastError}";
                        throw new InvalidOperationException($"加速引擎在端口就绪前退出{detail}");
                    }

                    var ready = _child.Started && await IsLoopbackPortOpenAsync(localMixedPort, token).ConfigureAwait(false);
                    if (ready)
                    {
                        token.ThrowIfCancellationRequested();
                        lock (_status)
                        {
                            _ready = !_child.Exited;
                            if (_ready) return;
                        }
                    }

                    await Task.Delay(_poll, token).ConfigureAwait(false);
                }
            }
            catch (Exception startupError)
            {
                _lastError = _child?.LastErrorSummary ?? _lastError;
                try { await CleanupAsync().ConfigureAwait(false); }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("加速引擎启动失败，且未能确认清理完成。", startupError, cleanupError);
                }
                if (startupError is OperationCanceledException && deadline.IsCancellationRequested && !ct.IsCancellationRequested)
                    throw new TimeoutException("等待加速引擎就绪超时，请检查本地端口是否被占用。", startupError);
                throw;
            }
            finally { lock (_status) _starting = null; }
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        lock (_status) _starting?.Cancel();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await CleanupAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task CleanupAsync()
    {
        lock (_status) _ready = false;

        if (_child is not null)
        {
            await _child.StopAsync().ConfigureAwait(false);
            _child.Dispose();
            _child = null;
        }
    }

    private static async Task<bool> IsLoopbackPortOpenAsync(int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, probe.Token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
