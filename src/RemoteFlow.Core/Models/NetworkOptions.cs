namespace RemoteFlow.Core.Models;

/// <summary>远程桌面网关的使用方式。</summary>
public enum RdGatewayUsage
{
    None = 0,

    /// <summary>始终经网关连接。</summary>
    Always = 1,

    /// <summary>本地网络地址直接连接，其余经网关。</summary>
    BypassLocal = 2
}

/// <summary>
/// 与协议无关的网络参数。随连接以 JSON 保存，不需要数据库结构迁移；
/// 旧版本读取时忽略它，在旧版本里保存该连接会丢掉这些设置。
/// </summary>
public sealed class NetworkOptions
{
    /// <summary>经由哪一条 SSH 连接（跳转主机）到达本机器；null 表示直接连接。只支持一级。</summary>
    public Guid? JumpConnectionId { get; set; }

    /// <summary>P2P 直连目标设备 Id（来自 appscloud.cn 同一账号已批准设备）；非空时优先通过加密 P2P UDP 隧道连接。</summary>
    public Guid? P2pTargetDeviceId { get; set; }

    /// <summary>P2P 目标设备显示名（用于标题栏徽章与断线提示，不作为路由凭据）。</summary>
    public string P2pTargetDeviceName { get; set; } = string.Empty;

    /// <summary>网卡物理地址，用于网络唤醒。格式 <c>AA:BB:CC:DD:EE:FF</c>，空表示未设置。</summary>
    public string MacAddress { get; set; } = string.Empty;

    public NetworkOptions Clone() => (NetworkOptions)MemberwiseClone();
}
