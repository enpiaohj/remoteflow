using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Sessions;

/// <summary>经跳转主机的会话连接失败时，在错误说明后补充应当检查的方向。</summary>
public static class RouteHint
{
    /// <summary>
    /// 直接连接、跳转主机这一段的失败（消息里已说明）以及与网络无关的失败原样返回。
    /// 转发已建立后目标连不上时，协议层只看到本机端口被关闭，通用提示会把人引向错误方向。
    /// </summary>
    public static string Append(
        string message, Exception? error, ConnectionErrorCode code, ISessionRoute? route, string targetHost, int targetPort)
    {
        if (route is null
            || code is ConnectionErrorCode.Cancelled or ConnectionErrorCode.AuthenticationFailed
                or ConnectionErrorCode.HostKeyMismatch or ConnectionErrorCode.HostKeyRejected
            || (error is ConnectionException && message.Contains(route.JumpName, StringComparison.Ordinal)))
        {
            return message;
        }

        return $"{message}\n此连接经由跳转主机“{route.JumpName}”：请确认跳转主机能访问 {targetHost}:{targetPort}。";
    }
}
