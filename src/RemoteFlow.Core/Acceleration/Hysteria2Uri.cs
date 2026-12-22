using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteFlow.Core.Acceleration;

/// <summary>
/// 标准 Hysteria2 分享链接（<c>hysteria2://</c> / <c>hy2://</c>）的构造与解析工具。
/// 纯函数实现、无副作用；不记录任何密钥日志，且拒绝无证书指纹固定（<c>pinSHA256</c>）的不安全自签名链接。
/// </summary>
public static class Hysteria2Uri
{
    public static string BuildShareUri(
        string serverHost,
        int serverPort,
        string password,
        string? sni,
        string? tlsFingerprintSha256,
        bool useSalamanderObfs,
        string? obfsPassword,
        int upMbps,
        int downMbps,
        string? displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (serverPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(serverPort), "服务器 UDP 端口必须在 1–65535 之间。");

        var host = FormatUriHost(serverHost.Trim());
        var query = new List<string>();
        var trimmedSni = string.IsNullOrWhiteSpace(sni) ? serverHost.Trim() : sni.Trim();
        query.Add("sni=" + Uri.EscapeDataString(trimmedSni));

        var fp = NormalizeFingerprint(tlsFingerprintSha256);
        if (!string.IsNullOrEmpty(fp))
        {
            query.Add("pinSHA256=" + fp);
            query.Add("insecure=1");
        }

        if (useSalamanderObfs && !string.IsNullOrEmpty(obfsPassword))
        {
            query.Add("obfs=salamander");
            query.Add("obfs-password=" + Uri.EscapeDataString(obfsPassword));
        }

        if (upMbps > 0 && downMbps > 0)
        {
            query.Add("upmbps=" + upMbps.ToString(CultureInfo.InvariantCulture));
            query.Add("downmbps=" + downMbps.ToString(CultureInfo.InvariantCulture));
        }

        var sb = new StringBuilder();
        sb.Append("hysteria2://");
        sb.Append(Uri.EscapeDataString(password));
        sb.Append('@');
        sb.Append(host);
        sb.Append(':');
        sb.Append(serverPort.ToString(CultureInfo.InvariantCulture));
        sb.Append("/?");
        sb.Append(string.Join('&', query));

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            sb.Append('#');
            sb.Append(Uri.EscapeDataString(displayName.Trim()));
        }

        return sb.ToString();
    }

    public static string BuildShareUri(AccelerationNode node, AccelerationSecret secret, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(secret);
        return BuildShareUri(
            node.ServerHost,
            node.ServerPort,
            secret.Password,
            node.Sni,
            node.TlsFingerprintSha256,
            node.UseSalamanderObfs,
            secret.ObfsPassword,
            node.UpMbps,
            node.DownMbps,
            displayName ?? node.Name);
    }

    public static bool TryParse(
        string? raw,
        out AccelerationNode? node,
        out AccelerationSecret? secret,
        out string error)
    {
        node = null;
        secret = null;
        error = string.Empty;

        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            error = "请粘贴 hysteria2:// 共享链接。";
            return false;
        }

        string normalized;
        if (text.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase))
            normalized = "https://" + text["hysteria2://".Length..];
        else if (text.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
            normalized = "https://" + text["hy2://".Length..];
        else
        {
            error = "链接必须以 hysteria2:// 或 hy2:// 开头。";
            return false;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            error = "共享链接格式无效，请检查是否复制完整。";
            return false;
        }

        var host = uri.Host.Trim('[', ']').Trim();
        if (string.IsNullOrEmpty(host))
        {
            error = "链接缺少服务器地址。";
            return false;
        }

        var port = uri.IsDefaultPort ? 443 : uri.Port;
        if (port is < 1 or > 65535)
        {
            error = "服务器 UDP 端口必须在 1–65535 之间。";
            return false;
        }

        var userInfo = uri.UserInfo;
        if (string.IsNullOrEmpty(userInfo))
        {
            error = "链接缺少认证密钥。";
            return false;
        }

        var password = Uri.UnescapeDataString(userInfo);
        if (string.IsNullOrWhiteSpace(password))
        {
            error = "链接中的认证密钥为空。";
            return false;
        }

        var query = ParseQuery(uri.Query);
        var sni = query.GetValueOrDefault("sni")?.Trim();
        if (string.IsNullOrEmpty(sni)) sni = host;

        var rawPin = query.GetValueOrDefault("pinsha256");
        var fp = NormalizeFingerprint(rawPin);
        if (!string.IsNullOrEmpty(rawPin) && !IsValidSha256Hex(fp))
        {
            error = "链接中的 pinSHA256 证书指纹格式无效（应为 64 位十六进制字符）。";
            return false;
        }

        var insecureRaw = query.GetValueOrDefault("insecure");
        var isInsecure = string.Equals(insecureRaw, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(insecureRaw, "true", StringComparison.OrdinalIgnoreCase);
        if (isInsecure && string.IsNullOrEmpty(fp))
        {
            error = "为保证传输安全，自签名证书必须包含 pinSHA256 证书指纹，不支持无指纹跳过校验。";
            return false;
        }

        var obfsType = query.GetValueOrDefault("obfs")?.Trim();
        var obfsPassword = query.GetValueOrDefault("obfs-password");
        bool useSalamander = false;
        if (!string.IsNullOrEmpty(obfsType))
        {
            if (!string.Equals(obfsType, "salamander", StringComparison.OrdinalIgnoreCase))
            {
                error = $"暂不支持混淆类型“{obfsType}”（当前仅支持 salamander）。";
                return false;
            }
            if (string.IsNullOrEmpty(obfsPassword) || obfsPassword.Length < 4)
            {
                error = "链接启用了 salamander 混淆，但缺少有效的 obfs-password。";
                return false;
            }
            useSalamander = true;
        }

        int upMbps = ParseNonNegativeInt(query.GetValueOrDefault("upmbps"));
        int downMbps = ParseNonNegativeInt(query.GetValueOrDefault("downmbps"));

        var fragment = uri.Fragment.TrimStart('#');
        var name = !string.IsNullOrWhiteSpace(fragment)
            ? Uri.UnescapeDataString(fragment).Trim()
            : $"{host} · Hy2";
        if (string.IsNullOrWhiteSpace(name))
            name = $"{host} · Hy2";

        node = new AccelerationNode
        {
            Id = Guid.NewGuid(),
            Name = name,
            ServerHost = host,
            ServerPort = port,
            Sni = sni,
            CertificatePem = string.Empty,
            TlsFingerprintSha256 = fp.ToUpperInvariant(),
            UseSalamanderObfs = useSalamander,
            UpMbps = upMbps,
            DownMbps = downMbps,
            LinkedSshProfileId = null,
            AccountName = null,
            IsAdmin = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        secret = new AccelerationSecret(password, useSalamander ? obfsPassword : null);
        return true;
    }

    public static string NormalizeFingerprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim().Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
    }

    private static bool IsValidSha256Hex(string hex) =>
        hex.Length == 64 && hex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static int ParseNonNegativeInt(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : 0;

    private static string FormatUriHost(string host) =>
        IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : host;

    private static Dictionary<string, string> ParseQuery(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = queryString.TrimStart('?');
        if (string.IsNullOrEmpty(trimmed)) return result;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq]).Trim();
            var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
            result[k] = v;
        }
        return result;
    }
}
