using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Acceleration;

/// <summary>纯函数生成 Hysteria2 客户端 JSON 配置（与 Windows 版完全对齐）。</summary>
public sealed class MacAccelerationConfigBuilder : IAccelerationConfigBuilder
{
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

        var dialHost = pinnedServerAddresses.Count > 0
            ? FormatHost(NormalizeIp(pinnedServerAddresses[0]))
            : !string.IsNullOrWhiteSpace(node.ServerHost)
                ? FormatHostString(node.ServerHost.Trim())
                : throw new ArgumentException("缺少节点服务器地址。", nameof(node));

        var sni = string.IsNullOrWhiteSpace(node.Sni) ? node.ServerHost.Trim() : node.Sni.Trim();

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
        };

        return JsonSerializer.Serialize(config, JsonOptions);
    }

    private static IPAddress NormalizeIp(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : new IPAddress(address.GetAddressBytes());

    private static string FormatHost(IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();

    private static string FormatHostString(string host) =>
        IPAddress.TryParse(host, out var ip) ? FormatHost(NormalizeIp(ip)) : host;
}
