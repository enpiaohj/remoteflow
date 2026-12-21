using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>纯函数生成内置纯 MIT Hysteria2 系统代理引擎（remoteflow-hy2）的 JSON 客户端配置。</summary>
public sealed class AccelerationConfigBuilder : IAccelerationConfigBuilder
{
    public const string EngineVersion = Hy2EngineInstallation.Version;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string BuildClientConfig(
        AccelerationNode node,
        AccelerationSecret secret,
        AccelerationMode mode,
        int localMixedPort,
        string bypassRules,
        IReadOnlyList<IPAddress> pinnedServerAddresses)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(bypassRules);
        ArgumentNullException.ThrowIfNull(pinnedServerAddresses);
        if (localMixedPort is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localMixedPort), "本地混合代理端口必须在 1024–65535 之间。");
        if (node.ServerPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(node), "节点 UDP 端口必须在 1–65535 之间。");
        if (string.IsNullOrWhiteSpace(secret.Password))
            throw new ArgumentException("缺少 Hysteria2 认证密钥。", nameof(secret));
        if (node.UseSalamanderObfs && string.IsNullOrWhiteSpace(secret.ObfsPassword))
            throw new ArgumentException("已启用 Salamander 混淆，但缺少混淆密钥。", nameof(secret));

        var dialHost = pinnedServerAddresses.Count > 0
            ? FormatHost(NormalizeIp(pinnedServerAddresses[0]))
            : !string.IsNullOrWhiteSpace(node.ServerHost)
                ? FormatHostString(node.ServerHost.Trim())
                : throw new ArgumentException("缺少节点服务器地址。", nameof(node));

        var sni = string.IsNullOrWhiteSpace(node.Sni) ? node.ServerHost.Trim() : node.Sni.Trim();
        var (ipCidrs, exactDomains, domainSuffixes, localHostnames) = ParseBypass(bypassRules);

        var config = new Dictionary<string, object?>
        {
            ["listen"] = $"127.0.0.1:{localMixedPort.ToString(CultureInfo.InvariantCulture)}",
            ["server"] = $"{dialHost}:{node.ServerPort.ToString(CultureInfo.InvariantCulture)}",
            ["sni"] = sni,
            ["auth"] = secret.Password,
            ["cert_pem"] = string.IsNullOrWhiteSpace(node.CertificatePem) ? null : node.CertificatePem.Trim(),
            ["cert_sha256"] = string.IsNullOrWhiteSpace(node.TlsFingerprintSha256) ? null : node.TlsFingerprintSha256.Trim(),
            ["obfs_type"] = node.UseSalamanderObfs ? "salamander" : null,
            ["obfs_password"] = node.UseSalamanderObfs ? secret.ObfsPassword : null,
            ["up_mbps"] = node.UpMbps > 0 && node.DownMbps > 0 ? node.UpMbps : null,
            ["down_mbps"] = node.UpMbps > 0 && node.DownMbps > 0 ? node.DownMbps : null,
            ["bypass"] = new
            {
                ip_cidrs = ipCidrs.Count > 0 ? ipCidrs.ToArray() : null,
                domains = exactDomains.Count > 0 ? exactDomains.ToArray() : null,
                domain_suffixes = domainSuffixes.Count > 0 ? domainSuffixes.ToArray() : null,
                local_hostnames = localHostnames,
            },
        };

        return JsonSerializer.Serialize(config, JsonOptions);
    }

    internal static IPAddress NormalizeIp(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : new IPAddress(address.GetAddressBytes());

    private static string FormatHost(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();

    private static string FormatHostString(string host) =>
        IPAddress.TryParse(host, out var ip) ? FormatHost(NormalizeIp(ip)) : host;

    internal static (SortedSet<string> IpCidrs, SortedSet<string> Domains, SortedSet<string> DomainSuffixes, bool LocalHostnames) ParseBypass(string text)
    {
        var ip = new SortedSet<string>(StringComparer.Ordinal);
        var exact = new SortedSet<string>(StringComparer.Ordinal);
        var suffix = new SortedSet<string>(StringComparer.Ordinal);
        bool local = false;
        foreach (var item in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (item.Equals("<local>", StringComparison.OrdinalIgnoreCase)) { local = true; continue; }
            if (item.EndsWith(".*", StringComparison.Ordinal))
            {
                var octets = item[..^2].Split('.');
                if (octets.Length is 0 or > 3 || !octets.All(IsOctet)) throw InvalidRule(item);
                ip.Add(string.Join('.', octets.Concat(Enumerable.Repeat("0", 4 - octets.Length))) + "/" + (8 * octets.Length));
                continue;
            }
            var parts = item.Split('/');
            if (IPAddress.TryParse(parts[0], out var address))
            {
                if (parts[0].Contains('%') || parts[0].Contains('[') || address.IsIPv4MappedToIPv6 ||
                    (address.AddressFamily == AddressFamily.InterNetwork && parts[0] != address.ToString())) throw InvalidRule(item);
                if (parts.Length == 1) ip.Add(HostPrefix(address));
                else if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) &&
                    prefix > 0 && IPNetwork.TryParse(item, out var network) && network.BaseAddress.Equals(address)) ip.Add(network.ToString());
                else throw InvalidRule(item);
                continue;
            }
            bool wildcard = item.StartsWith("*.", StringComparison.Ordinal);
            var host = (wildcard ? item[2..] : item).ToLowerInvariant();
            if (host.Length is 0 or > 253 || host.All(c => c == '.' || char.IsAsciiDigit(c)) ||
                !host.Split('.').All(label => label.Length is > 0 and <= 63 &&
                    char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
                    label.All(c => c == '-' || char.IsAsciiLetterOrDigit(c))))
                throw InvalidRule(item);
            if (wildcard) suffix.Add("." + host);
            else exact.Add(host);
        }
        return (ip, exact, suffix, local);
    }

    private static bool IsOctet(string value) =>
        byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
        n.ToString(CultureInfo.InvariantCulture) == value;

    private static string HostPrefix(IPAddress ip) => ip + (ip.AddressFamily == AddressFamily.InterNetwork ? "/32" : "/128");
    private static ArgumentException InvalidRule(string rule) =>
        new($"不支持此旁路规则“{rule}”；请使用分号分隔的完整 IP、CIDR、IPv4 末尾 .*、主机名、*.域名或 <local>。", "bypassRules");
}
