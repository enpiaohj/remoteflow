using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Sessions;

/// <summary>
/// 会话到达目标的网络路径（经跳转主机转发）。由会话持有：连接前打开，会话关闭时释放。
/// 直接连接的会话没有路由。
/// </summary>
public interface ISessionRoute : IAsyncDisposable
{
    /// <summary>跳转主机连接的名称，用于提示。</summary>
    string JumpName { get; }

    /// <summary>跳转主机的真实地址（如 host 或 host:port），供会话详情与状态栏展示；非跳转路由为 null。</summary>
    string? RouteAddress => null;

    /// <summary>跳转主机的主机名或 IP（不含端口），供连接质量探测使用。</summary>
    string? RouteHost => null;

    /// <summary>跳转主机的端口，供连接质量探测使用。</summary>
    int? RoutePort => null;

    /// <summary>
    /// 记录目标身份（主机密钥、证书决定）时应使用的主机名。通常就是目标地址本身；目标是回环地址时，
    /// 它指的是跳转主机自己，必须连同跳转主机一起区分，否则不同跳转主机上相同端口的目标会撞到同一条记录。
    /// </summary>
    string TrustHost(string targetHost) => targetHost;

    /// <summary>
    /// 建立到目标的转发，返回本机应当连接的地址。同一路由重复调用同一目标返回已有转发。
    /// 失败抛 <see cref="ConnectionException"/>，消息里说明是跳转主机这一段出的问题。
    /// </summary>
    Task<RouteEndpoint> OpenAsync(string targetHost, int targetPort, CancellationToken cancellationToken);
}

/// <summary>经路由连接时本机应当连接的地址。协议层的身份校验仍须以真实目标为准。</summary>
public sealed record RouteEndpoint(string Host, int Port);

/// <summary>创建经 SSH 跳转主机的路由。平台未注册时，设置了跳转主机的连接会明确报错。</summary>
public interface ISessionRouteFactory
{
    /// <param name="jump">作为跳转主机的 SSH 连接。</param>
    /// <param name="credential">跳转主机凭据；由返回的路由接管并释放。</param>
    ISessionRoute Create(
        ConnectionProfile jump, ResolvedCredential credential,
        ISshHostKeyPolicy? hostKeyPolicy, ISshInteractiveAuthPrompt? authPrompt);
}
