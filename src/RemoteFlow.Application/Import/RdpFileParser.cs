using RemoteFlow.Core.Import;
using System.Globalization;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Application.Import;

/// <summary>读取远程桌面连接文件（<c>.rdp</c>，每行 <c>名称:类型:值</c>）。其中保存的密码一律忽略。</summary>
public static class RdpFileParser
{
    /// <param name="name">连接名称，通常取文件名。</param>
    public static ImportSource Parse(string name, string content)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in content.Split('\n'))
        {
            var parts = line.Trim().Split(':', 3);
            if (parts.Length == 3)
            {
                values[parts[0].Trim()] = parts[2].Trim();
            }
        }

        var address = values.GetValueOrDefault("full address");
        if (string.IsNullOrWhiteSpace(address))
        {
            address = values.GetValueOrDefault("alternate full address");
        }

        if (string.IsNullOrWhiteSpace(address) || !RdpAddress.TrySplit(address, out var host, out var port))
        {
            return new ImportSource([], ["文件中没有可用的计算机地址（full address）。"]);
        }

        if (Number("server port") is { } explicitPort and > 0 and <= 65535 && !HasExplicitPort(address))
        {
            port = explicitPort;
        }

        var rdp = new RdpOptions
        {
            AdminSession = Number("administrative session") == 1 || Number("connect to console") == 1,
        };
        if (Number("redirectclipboard") is { } clipboard)
        {
            rdp.RedirectClipboard = clipboard == 1;
        }

        // 0 = 在本机播放。
        if (Number("audiomode") is { } audio)
        {
            rdp.RedirectAudio = audio == 0;
        }

        if (Number("use multimon") == 1)
        {
            rdp.UseMultimon = true;
            rdp.StartFullScreen = true;
        }

        // gatewayusagemethod：1 = 始终经网关，2 = 本地地址直连；其他值视为不使用。
        var gateway = values.GetValueOrDefault("gatewayhostname");
        var usage = Number("gatewayusagemethod") switch
        {
            1 => RdGatewayUsage.Always,
            2 => RdGatewayUsage.BypassLocal,
            _ => RdGatewayUsage.None,
        };
        if (!string.IsNullOrWhiteSpace(gateway) && usage != RdGatewayUsage.None)
        {
            rdp.GatewayHost = gateway;
            rdp.GatewayUsage = usage;
        }

        var user = values.GetValueOrDefault("username");
        var domain = values.GetValueOrDefault("domain");
        if (!string.IsNullOrWhiteSpace(domain))
        {
            rdp.Domain = domain;
        }

        return new ImportSource(
            [
                new ConnectionImportCandidate
                {
                    Name = name,
                    Host = host,
                    Port = port,
                    Protocol = ProtocolType.Rdp,
                    UserName = string.IsNullOrWhiteSpace(user) ? null : user,
                    Rdp = rdp,
                }
            ],
            []);

        int? Number(string key)
            => values.TryGetValue(key, out var text)
               && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
    }

    private static bool HasExplicitPort(string address)
    {
        var text = address.Trim();
        return text.StartsWith('[') ? text.Contains("]:", StringComparison.Ordinal) : text.Count(c => c == ':') == 1;
    }
}
