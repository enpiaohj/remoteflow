using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Abstractions;

/// <summary>
/// SOCKS5 代理服务。通过 SSH 动态端口转发建立本地 SOCKS5 代理，
/// 并将系统 WinINet 代理指向 127.0.0.1:port，使本机所有应用流量经 SSH 服务器转发。
/// </summary>
public interface ISshProxyService : IAsyncDisposable
{
    /// <summary>当前代理状态。</summary>
    SocksProxyState State { get; }

    /// <summary>当前激活的连接配置（仅 Active/Starting 时有效）。</summary>
    ConnectionProfile? ActiveProfile { get; }

    /// <summary>本地 SOCKS5 监听端口（仅 Active 时有效）。</summary>
    int? LocalPort { get; }

    /// <summary>状态变化事件。</summary>
    event EventHandler<SocksProxyStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// 检测系统已有的代理设置（手动代理 / PAC）。启用 SSH 代理会临时替换它、停止时恢复；
    /// 返回描述文案给 UI 做启用前确认。没有冲突时返回 null。
    /// </summary>
    string? DescribeSystemProxyConflict();

    /// <summary>
    /// 启动代理。调用前须确保 SSH 连接已在线。
    /// </summary>
    /// <param name="profile">要作为代理的 SSH 连接配置。</param>
    /// <param name="localPort">本地 SOCKS5 监听端口（默认 1080）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="InvalidOperationException">连接离线或已激活其他代理。</exception>
    Task StartAsync(
        ConnectionProfile profile,
        int? localPort = null,
        CancellationToken ct = default);

    /// <summary>
    /// 停止代理，恢复系统代理设置。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    Task StopAsync(CancellationToken ct = default);

    /// <summary>
    /// 刷新代理配置（如连接断开后重新连接）。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    Task RefreshAsync(CancellationToken ct = default);
}

/// <summary>代理状态变化事件参数。</summary>
public sealed class SocksProxyStateChangedEventArgs : EventArgs
{
    public SocksProxyStateChangedEventArgs(
        SocksProxyState oldState,
        SocksProxyState newState,
        string? errorMessage = null)
    {
        OldState = oldState;
        NewState = newState;
        ErrorMessage = errorMessage;
    }

    /// <summary>原状态。</summary>
    public SocksProxyState OldState { get; }

    /// <summary>新状态。</summary>
    public SocksProxyState NewState { get; }

    /// <summary>错误信息（仅 NewState 为 Error 时有效）。</summary>
    public string? ErrorMessage { get; }
}