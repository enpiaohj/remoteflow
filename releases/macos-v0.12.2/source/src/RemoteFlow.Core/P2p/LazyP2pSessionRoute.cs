using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Core.P2p;

/// <summary>
/// 延迟打洞的 P2P 路由包装（对标 SSH 跳转路由的 0ms 创建模式）：
/// <list type="bullet">
///   <item>创建会话时立即（0ms）返回本路由，让工作区像 RDP 一样立刻打开会话标签页并展示统一「正在连接」进度层与「取消连接」按钮；</item>
///   <item>真正的 STUN 探测、端到端加密信令协商与 UDP 打洞在会话 <c>ConnectAsync</c> 阶段异步执行，全程可随时取消；</item>
///   <item>对于基于 TCP 转发的 P2P RDP / SSH / VNC / MacStream，<see cref="OpenAsync"/> 自动完成底层打洞再建立本地回环监听。</item>
/// </list>
/// </summary>
public sealed class LazyP2pSessionRoute(
    IP2pRouteFactory factory,
    Guid targetDeviceId,
    string targetDeviceName,
    string serviceName,
    Func<CancellationToken, Task<ISessionRoute?>>? fallbackRouteFactory = null) : ISessionRoute
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ISessionRoute? _inner;
    private ISessionRoute? _fallbackInner;
    private volatile bool _disposed;

    public Guid TargetDeviceId => targetDeviceId;
    public string TargetDeviceName => targetDeviceName;
    public string ServiceName => serviceName;
    public string JumpName => $"P2P 直连“{targetDeviceName}”";
    /// <summary>是否存在经典局域网 / SSH 跳转高速回退通道（如合并后的混合托管 Mac 设备）。</summary>
    public bool HasClassicFallback => fallbackRouteFactory is not null;

    /// <summary>执行或复用底层 P2P 打洞，返回实际打通的 <see cref="ISessionRoute"/>。</summary>
    public async Task<ISessionRoute> ResolveAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_inner is { } ready) return ready;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_inner is not null) return _inner;
            _inner = await factory.CreateP2pRouteAsync(
                targetDeviceId, targetDeviceName, serviceName, cancellationToken).ConfigureAwait(false);
            return _inner;
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// 在 P2P 打洞不可达时按需创建并托管经典局域网（返回 null）或 SSH 跳转回退路由；
    /// 生命周期随本路由一并释放。
    /// </summary>
    public async Task<ISessionRoute?> OpenClassicFallbackRouteAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (fallbackRouteFactory is null) return null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fallbackInner is not null) return _fallbackInner;
            _fallbackInner = await fallbackRouteFactory(cancellationToken).ConfigureAwait(false);
            return _fallbackInner;
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task<RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken)
    {
        try
        {
            var inner = await ResolveAsync(cancellationToken).ConfigureAwait(false);
            return await inner.OpenAsync(targetHost, targetPort, cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested && HasClassicFallback)
        {
            var fallback = await OpenClassicFallbackRouteAsync(cancellationToken).ConfigureAwait(false);
            if (fallback is not null)
            {
                return await fallback.OpenAsync(targetHost, targetPort, cancellationToken).ConfigureAwait(false);
            }
            return new RouteEndpoint(targetHost, targetPort);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var inner = Interlocked.Exchange(ref _inner, null);
        if (inner is not null)
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }
        var fallback = Interlocked.Exchange(ref _fallbackInner, null);
        if (fallback is not null)
        {
            await fallback.DisposeAsync().ConfigureAwait(false);
        }
        _gate.Dispose();
    }
}
