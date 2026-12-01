using System.Text.RegularExpressions;

namespace RemoteFlow.Core.Tunnels;

/// <summary>一个要发布到中转服务器上的内网服务（对应一条 <c>ssh -R</c>）。</summary>
public sealed class TunnelForward
{
    /// <summary>显示用说明，如“财务服务器远程桌面”。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>中转服务器上监听的端口（只监听 127.0.0.1）。</summary>
    public int ListenPort { get; set; }

    /// <summary>内网目标地址，从运行隧道服务的那台机器看过去。</summary>
    public string TargetHost { get; set; } = string.Empty;

    public int TargetPort { get; set; }

    public TunnelForward Clone() => (TunnelForward)MemberwiseClone();
}

/// <summary>
/// 一条反向隧道：运行 RemoteFlow 的这台内网计算机主动连到中转服务器，把内网服务发布到中转服务器的回环端口。
/// 只引用现有的 SSH 连接（地址、端口、账号与凭据都在连接上），自身不含任何秘密。
/// </summary>
public sealed class TunnelDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    /// <summary>中转服务器（SSH 连接，须为 Linux 上的 OpenSSH）。隧道服务连到它。</summary>
    public Guid RelayConnectionId { get; set; }

    public List<TunnelForward> Forwards { get; set; } = [];

    /// <summary>上次安装成功的时间；null 表示尚未安装（或已卸载）。</summary>
    public DateTimeOffset? InstalledAt { get; set; }

    /// <summary>安装时使用的配置摘要。与当前配置不一致说明修改后还没有重新安装。</summary>
    public string? InstalledFingerprint { get; set; }

    /// <summary>用于服务名、目录名与公钥标记的短标识。</summary>
    public string ShortId => Id.ToString("N")[..12];

    public string ServiceName => $"remoteflow-tunnel-{ShortId}";

    /// <summary>决定服务内容的字段摘要；名称与说明不影响已安装的服务。</summary>
    public string ComputeFingerprint()
    {
        var text = string.Join("|",
            RelayConnectionId.ToString("N"),
            string.Join(",", Forwards.Select(f => $"{f.ListenPort}>{f.TargetHost.Trim()}:{f.TargetPort}")));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
    }

    public TunnelDefinition Clone()
    {
        var copy = (TunnelDefinition)MemberwiseClone();
        copy.Forwards = [.. Forwards.Select(f => f.Clone())];
        return copy;
    }
}

/// <summary>
/// 隧道里会进入命令行与脚本的值的校验。<b>只接受白名单字符</b>：这些值最终以 root 身份写进服务单元，
/// 任何能引入空格、引号、换行或前导连字符（会被当作 ssh 选项）的输入都必须拒绝。
/// </summary>
public static partial class TunnelValidation
{
    public const int MaxForwards = 32;

    /// <summary>中转服务器上的监听端口下限：隧道账号不是 root，无法监听 1024 以下端口。</summary>
    public const int MinListenPort = 1024;

    [GeneratedRegex(@"\A(?!-)[A-Za-z0-9._-]{1,253}\z")]
    private static partial Regex HostNamePattern();

    [GeneratedRegex(@"\A[0-9A-Fa-f:.]{2,45}\z")]
    private static partial Regex Ipv6Pattern();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9._@-]{0,63}\$?\z")]
    private static partial Regex UserPattern();

    public static bool IsValidHost(string? value)
        => value is not null && (value.Contains(':', StringComparison.Ordinal)
            ? Ipv6Pattern().IsMatch(value) && System.Net.IPAddress.TryParse(value, out _)
            : HostNamePattern().IsMatch(value));

    public static bool IsValidUserName(string? value) => value is not null && UserPattern().IsMatch(value);

    /// <summary>命令行里的地址写法：IPv6 需要方括号。</summary>
    public static string FormatHost(string host) => host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;

    /// <summary>校验隧道定义本身（不含引用的连接）。通过返回 null，否则返回可直接显示的说明。</summary>
    public static string? Validate(TunnelDefinition tunnel)
    {
        if (string.IsNullOrWhiteSpace(tunnel.Name))
        {
            return "请填写隧道名称。";
        }

        if (tunnel.Name.Trim().Length > 64 || tunnel.Name.Any(char.IsControl))
        {
            return "隧道名称最长 64 个字符，且不能包含换行等控制字符。";
        }

        if (tunnel.RelayConnectionId == Guid.Empty)
        {
            return "请选择中转服务器。";
        }

        if (tunnel.Forwards.Count == 0)
        {
            return "请至少添加一个要发布的服务。";
        }

        if (tunnel.Forwards.Count > MaxForwards)
        {
            return $"一条隧道最多发布 {MaxForwards} 个服务。";
        }

        var ports = new HashSet<int>();
        for (var i = 0; i < tunnel.Forwards.Count; i++)
        {
            var forward = tunnel.Forwards[i];
            var label = $"第 {i + 1} 个服务";
            if (!IsValidHost(forward.TargetHost.Trim()))
            {
                return $"{label}：内网地址无效。只能填写主机名或 IP 地址。";
            }

            if (forward.TargetPort is < 1 or > 65535)
            {
                return $"{label}：内网端口必须在 1~65535 之间。";
            }

            if (forward.ListenPort is < MinListenPort or > 65535)
            {
                return $"{label}：中转端口必须在 {MinListenPort}~65535 之间。";
            }

            if (!ports.Add(forward.ListenPort))
            {
                return $"中转端口 {forward.ListenPort} 重复。";
            }
        }

        return null;
    }
}
