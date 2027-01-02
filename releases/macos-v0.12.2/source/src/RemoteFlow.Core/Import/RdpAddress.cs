using System.Globalization;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Core.Import;

/// <summary>远程桌面地址的拆分。<c>.rdp</c> 文件与远程桌面连接记录用同一种写法。</summary>
public static class RdpAddress
{
    /// <summary>拆分 <c>主机</c>、<c>主机:端口</c>、<c>[IPv6]:端口</c> 或裸 IPv6 地址。没写端口时取 3389。</summary>
    public static bool TrySplit(string address, out string host, out int port)
    {
        host = address.Trim();
        port = ConnectionProfile.GetDefaultPort(ProtocolType.Rdp);
        string? portText = null;

        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            if (close + 1 < host.Length && host[close + 1] == ':')
            {
                portText = host[(close + 2)..];
            }

            host = host[1..close];
        }
        else if (host.Count(c => c == ':') == 1)
        {
            var colon = host.IndexOf(':');
            portText = host[(colon + 1)..];
            host = host[..colon];
        }

        if (portText is not null
            && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535))
        {
            return false;
        }

        return host.Length > 0 && !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }
}
