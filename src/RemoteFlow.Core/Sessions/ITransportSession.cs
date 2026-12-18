using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Sessions;

/// <summary>
/// 传输层会话接口，暴露底层网络连接以支持高级功能（如 SOCKS5 代理）。
/// <para>仅 SSH 协议实现此接口。</para>
/// </summary>
public interface ITransportSession : IRemoteSession
{
    /// <summary>
    /// 底层 SSH 客户端实例（如果会话已连接）。
    /// <para>返回 <see langword="null"/> 表示未连接或不支持。</para>
    /// </summary>
    object? GetTransportClient();
}