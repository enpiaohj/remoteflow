using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>连接路径（经 SSH 跳转主机或 RD 网关）的显示与在线探测目标。</summary>
public sealed partial class ConnectionItemViewModel
{
    /// <summary>本连接使用且当前可用的跳转主机；直接连接或跳转主机已不可用时为 null。</summary>
    public ConnectionProfile? Jump { get; private set; }

    /// <summary>设置了跳转主机（不论它当前是否可用）。</summary>
    public bool UsesJump => Profile.Network.JumpConnectionId is not null;

    private bool UsesGateway => Profile.Protocol == ProtocolType.Rdp && Profile.Rdp.UsesGateway;

    /// <summary>
    /// 是否提供“直接连接”：设置了跳转主机，且目标不是本机回环地址
    /// （回环目标如反向隧道发布的服务，只有经跳转主机才有意义）。跳转主机不可用时同样可以直连。
    /// </summary>
    public bool CanConnectDirect => UsesJump && !Profile.Vmware.Enabled && !IsLoopbackTarget;

    private bool IsLoopbackTarget
    {
        get
        {
            var host = Profile.Host.Trim();
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                   || (System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address));
        }
    }

    /// <summary>不是直接连接，需要在列表和详情里标出来。</summary>
    public bool HasRoute => UsesJump || UsesGateway;

    /// <summary>按本批连接解析跳转主机。条件与建立路由时一致，不满足的一律按“不可用”显示。</summary>
    public void ApplyRoute(IReadOnlyDictionary<Guid, ConnectionProfile> profiles)
    {
        Jump = Profile.Network.JumpConnectionId is { } id && id != Profile.Id
               && profiles.TryGetValue(id, out var jump)
               && jump.Protocol == ProtocolType.Ssh && jump.Network.JumpConnectionId is null
            ? jump
            : null;
        OnPropertyChanged(nameof(Jump));
        OnPropertyChanged(nameof(UsesJump));
        OnPropertyChanged(nameof(HasRoute));
        OnPropertyChanged(nameof(CanConnectDirect));
        OnPropertyChanged(nameof(IsRouteBroken));
        OnPropertyChanged(nameof(RouteIconKey));
        OnPropertyChanged(nameof(RouteBadge));
        OnPropertyChanged(nameof(RouteSummary));
        OnPropertyChanged(nameof(RouteToolTip));
    }

    /// <summary>设置了跳转主机但它已不可用：标记改用警告色。</summary>
    public bool IsRouteBroken => !UsesGateway && UsesJump && Jump is null;

    /// <summary>列表里路径标记的图标资源键。</summary>
    public string RouteIconKey => UsesGateway ? "Id.RouteGateway" : IsRouteBroken ? "Id.RouteBroken" : "Id.RouteJump";

    /// <summary>标记的名称（读屏读出的就是它）。</summary>
    public string RouteBadge => UsesGateway ? "网关" : Jump is null ? "跳转不可用" : "跳转";

    /// <summary>详情面板里的一行说明：用箭头明确展示路径与跳转/网关主机地址。</summary>
    public string RouteSummary => UsesGateway
        ? $"本机 → RD 网关 {Profile.Rdp.GatewayHost} → 目标"
        : Jump is { } jump
            ? $"本机 → SSH 跳转 {jump.Name}（{Endpoint(jump)}） → 目标"
            : "SSH 跳转主机不可用，请编辑连接后重新选择";

    /// <summary>标记的悬停详情。</summary>
    public string RouteToolTip => UsesGateway
        ? $"经 RD 网关连接\n网关服务器：{Profile.Rdp.GatewayHost}\n使用方式："
          + (Profile.Rdp.GatewayUsage == RdGatewayUsage.Always ? "始终使用" : "本地地址不使用网关")
        : Jump is { } jump
            ? $"经 SSH 跳转主机连接\n跳转主机：{jump.Name}\n地址：{Endpoint(jump)}\n目标：{Profile.Host}:{Profile.Port}"
              + "\n\n状态显示的是跳转主机能否访问；目标计算机无法从本机直接检测。"
            : "此连接设置了 SSH 跳转主机，但该跳转主机已删除或不再可用。\n不会改为直接连接；请编辑连接后重新选择。";

    /// <summary>
    /// 在线探测应当访问的地址：直接连接是目标本身，经跳转主机时是跳转主机；
    /// 经 RD 网关或跳转主机不可用时没有可探测的地址。
    /// </summary>
    public (string Host, int Port)? ProbeTarget => Profile.IsDirectlyReachable
        ? (Profile.Host, Profile.Port)
        : Jump is { } jump ? (jump.Host, jump.Port) : null;

    private static string Endpoint(ConnectionProfile profile) => $"{profile.Host}:{profile.Port}";
}
