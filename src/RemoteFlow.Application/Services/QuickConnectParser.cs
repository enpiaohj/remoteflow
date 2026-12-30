using System.Net;
using System.Text.RegularExpressions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 快速连接输入解析出的目标：主机、可选端口、可选协议与用户名。
/// 不保存任何密码；用户名只用于预填连接时的账号输入框。
/// </summary>
public sealed record QuickConnectTarget(
    string Host,
    int? Port,
    ProtocolType? Protocol,
    SessionKind Kind,
    string? Username)
{
    /// <summary>输入里写明了协议（前缀或 scheme）。</summary>
    public bool HasExplicitProtocol => Protocol is not null || Kind == SessionKind.PowerShell;

    /// <summary>按「写明的协议 → 端口推断 → 调用方给的默认」确定协议。</summary>
    public ProtocolType ResolveProtocol(ProtocolType fallback)
        => Protocol ?? (Port is { } port ? QuickConnectParser.ProtocolForPort(port) : null) ?? fallback;

    /// <summary>界面显示用：<c>user@host:port</c>。</summary>
    public string Display => $"{(string.IsNullOrEmpty(Username) ? string.Empty : Username + "@")}{Host}{(Port is { } p ? ":" + p : string.Empty)}";
}

/// <summary>
/// 把命令面板 / 首页快速连接框里的输入解析成连接目标。
/// <list type="bullet">
/// <item><c>192.0.2.10</c>、<c>web-01.example.com</c>、<c>host:2222</c></item>
/// <item><c>ssh deploy@web-01</c>、<c>rdp dc-01</c>、<c>vnc imac:5901</c>、<c>ps files-01</c></item>
/// <item><c>ssh://deploy@web-01:22</c>、<c>rdp://dc-01</c>、<c>vnc://imac</c></item>
/// </list>
/// 不带协议、端口、<c>@</c> 也没有点号的单个词（如 <c>web</c>）不算地址，留给搜索。
/// </summary>
public static partial class QuickConnectParser
{
    [GeneratedRegex(@"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$")]
    private static partial Regex HostNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._\\-]{1,128}$")]
    private static partial Regex UserNameRegex();

    public static QuickConnectTarget? Parse(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        ProtocolType? protocol = null;
        var kind = SessionKind.Default;
        var explicitProtocol = false;

        // scheme 形式：ssh://、rdp://、vnc://
        var schemeIndex = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex > 0)
        {
            if (!TryProtocolWord(text[..schemeIndex], out protocol, out kind))
            {
                return null;
            }

            explicitProtocol = true;
            text = text[(schemeIndex + 3)..].TrimEnd('/');
        }
        else
        {
            // 前缀形式：「ssh 主机」
            var space = text.IndexOf(' ');
            if (space > 0 && TryProtocolWord(text[..space], out protocol, out kind))
            {
                explicitProtocol = true;
                text = text[(space + 1)..].Trim();
            }
        }

        if (text.Length == 0 || text.Contains(' '))
        {
            return null;
        }

        string? user = null;
        var at = text.LastIndexOf('@');
        if (at >= 0)
        {
            user = text[..at];
            text = text[(at + 1)..];
            if (!UserNameRegex().IsMatch(user))
            {
                return null;
            }
        }

        int? port = null;
        string host;
        if (text.StartsWith('['))
        {
            // [IPv6] 或 [IPv6]:port
            var close = text.IndexOf(']');
            if (close < 0)
            {
                return null;
            }

            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !TryPort(rest[1..], out var p))
                {
                    return null;
                }

                port = p;
            }

            if (!IPAddress.TryParse(host, out var v6) || v6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return null;
            }
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon >= 0)
            {
                if (text.IndexOf(':') != colon)
                {
                    // 不带方括号的多个冒号：只接受纯 IPv6 地址。
                    if (!IPAddress.TryParse(text, out var raw6) || raw6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                    {
                        return null;
                    }

                    host = text;
                }
                else
                {
                    if (!TryPort(text[(colon + 1)..], out var p))
                    {
                        return null;
                    }

                    port = p;
                    host = text[..colon];
                }
            }
            else
            {
                host = text;
            }

            if (host.Length == 0 || (!IsIPv4(host) && !host.Contains(':') && !HostNameRegex().IsMatch(host)))
            {
                return null;
            }

            // 单个词（如 web）没有任何地址特征时留给搜索。
            if (!explicitProtocol && port is null && user is null && !host.Contains('.') && !host.Contains(':'))
            {
                return null;
            }
        }

        return new QuickConnectTarget(host, port, protocol, kind, user);
    }

    /// <summary>常见端口对应的协议；不认识的端口返回 null。</summary>
    public static ProtocolType? ProtocolForPort(int port) => port switch
    {
        22 => ProtocolType.Ssh,
        3389 => ProtocolType.Rdp,
        >= 5900 and <= 5999 => ProtocolType.Vnc,
        _ => null
    };

    private static bool TryProtocolWord(string word, out ProtocolType? protocol, out SessionKind kind)
    {
        kind = SessionKind.Default;
        protocol = word.ToLowerInvariant() switch
        {
            "ssh" => ProtocolType.Ssh,
            "rdp" or "mstsc" => ProtocolType.Rdp,
            "vnc" => ProtocolType.Vnc,
            _ => null
        };
        if (protocol is not null)
        {
            return true;
        }

        if (word.Equals("ps", StringComparison.OrdinalIgnoreCase) || word.Equals("powershell", StringComparison.OrdinalIgnoreCase))
        {
            // PowerShell 远程挂在 Windows 主机（RDP 连接）上。
            protocol = ProtocolType.Rdp;
            kind = SessionKind.PowerShell;
            return true;
        }

        return false;
    }

    private static bool TryPort(string text, out int port)
        => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
           && port is >= 1 and <= 65535;

    private static bool IsIPv4(string host)
        => IPAddress.TryParse(host, out var ip)
           && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
           && host.Count(c => c == '.') == 3;
}
