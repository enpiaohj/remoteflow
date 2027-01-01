using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RemoteFlow.Infrastructure.Proxy;

internal static class CurlProxyBypass
{
    internal static string? Merge(string? existing, string rules, string? expanded = null)
    {
        // 展开值只用于比较，不把进程中展开的路径或凭据写回持久环境。
        var effective = expanded ?? existing;
        if (effective == "*") return existing;
        var seen = effective?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();
        foreach (var item in rules.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (item == "*") return "*";
            if (ConvertRule(item) is { } converted && seen.Add(converted)) additions.Add(converted);
        }
        if (additions.Count == 0) return existing;
        return (string.IsNullOrEmpty(existing) ? "" : existing + ",") + string.Join(',', additions);
    }

    private static string? ConvertRule(string item)
    {
        // 仅接受完整十进制八位组 + 末尾 .*，不猜测 127.1*、非连续掩码或带端口的规则。
        if (item.EndsWith(".*", StringComparison.Ordinal))
        {
            var parts = item[..^2].Split('.');
            if (parts.Length > 3 || !parts.All(Octet)) return null;
            return string.Join('.', parts.Concat(Enumerable.Repeat("0", 4 - parts.Length))) + "/" + (8 * parts.Length);
        }
        var slash = item.IndexOf('/');
        var host = slash < 0 ? item : item[..slash];
        if (IPAddress.TryParse(host, out var ip))
        {
            var v4 = ip.AddressFamily == AddressFamily.InterNetwork;
            if (v4 && (host.Split('.') is not { Length: 4 } parts || !parts.All(Octet))) return null;
            if (!v4 && (host.Contains('%') || host.Contains('[') || host.Contains(']'))) return null;
            if (slash < 0) return ip.ToString();
            if (!int.TryParse(item.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) ||
                prefix <= 0 || prefix > (v4 ? 32 : 128)) return null;
            return ip + "/" + prefix.ToString(CultureInfo.InvariantCulture);
        }
        // 字面主机名使用 curl 的域后缀语义。不将 *.domain、<local>、URL 或带端口的主机扩大成域或 *。
        return slash < 0 && item.Length <= 253 && item.Split('.').All(part => part.Length is > 0 and <= 63 &&
            char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1]) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ? item : null;
    }

    private static bool Octet(string part) => byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
        n.ToString(CultureInfo.InvariantCulture) == part;
}
