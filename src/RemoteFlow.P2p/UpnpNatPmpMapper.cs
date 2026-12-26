using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace RemoteFlow.P2p;

/// <summary>UPnP IGD / NAT-PMP 自动端口映射结果（将任意 NAT 下的本地 UDP 端口直接提升为可直入公网端口）。</summary>
public sealed record NatPortMapping(
    string ExternalIp,
    int ExternalPort,
    int InternalPort,
    string ProtocolName);

/// <summary>
/// 轻量零依赖路由器自动端口映射器（NAT-PMP RFC 6886 + UPnP IGD v1/v2）：
/// <list type="bullet">
///   <item>与 STUN 探测并发执行，默认严格限时 450ms，路由器不支持时 0 副作用、绝不拖慢打洞；</item>
///   <item>只要通信任意一端位于支持 UPnP / NAT-PMP 的家用或办公路由器下，即可把对称 NAT 降维成可直入映射口，实现 1-RTT 秒连。</item>
/// </list>
/// </summary>
public static partial class UpnpNatPmpMapper
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMilliseconds(400) };

    public static async Task<NatPortMapping?> TryMapUdpPortAsync(
        int localPort,
        int leaseSeconds = 3600,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (localPort is < 1 or > 65535) return null;
        var budget = timeout ?? TimeSpan.FromMilliseconds(450);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);

        var (localIp, gatewayIp) = FindDefaultIpv4AndGateway();
        if (localIp is null) return null;

        var natPmpTask = gatewayIp is not null
            ? TryNatPmpAsync(gatewayIp, localPort, leaseSeconds, cts.Token)
            : Task.FromResult<NatPortMapping?>(null);
        var upnpTask = TryUpnpIgdAsync(localIp, localPort, leaseSeconds, cts.Token);

        var first = await Task.WhenAny(natPmpTask, upnpTask).ConfigureAwait(false);
        try
        {
            if (await first.ConfigureAwait(false) is { } mapped)
                return mapped;
        }
        catch { }

        var second = ReferenceEquals(first, natPmpTask) ? upnpTask : natPmpTask;
        try
        {
            return await second.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>RFC 6886 NAT-PMP：向默认网关 UDP 5351 请求外网地址 + UDP 端口映射。</summary>
    internal static async Task<NatPortMapping?> TryNatPmpAsync(
        IPAddress gatewayIp,
        int localPort,
        int leaseSeconds,
        CancellationToken ct)
    {
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            var gwEp = new IPEndPoint(gatewayIp, 5351);
            var any = new IPEndPoint(IPAddress.Any, 0);
            var buf = new byte[64];

            // 1. Opcode 0: 查询网关公网 IPv4
            await sock.SendToAsync(new byte[] { 0, 0 }, SocketFlags.None, gwEp, ct).ConfigureAwait(false);
            var r1 = await sock.ReceiveFromAsync(buf, SocketFlags.None, any, ct).ConfigureAwait(false);
            if (r1.ReceivedBytes < 12 || buf[0] != 0 || buf[1] != 128) return null;
            if (BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2)) != 0) return null;
            var extIp = new IPAddress(buf.AsSpan(8, 4));
            if (IsPrivateOrLoopbackIpv4(extIp)) return null;

            // 2. Opcode 1: 映射 UDP 端口
            var mapReq = new byte[12];
            mapReq[0] = 0; // version
            mapReq[1] = 1; // UDP
            BinaryPrimitives.WriteUInt16BigEndian(mapReq.AsSpan(4, 2), (ushort)localPort);
            BinaryPrimitives.WriteUInt16BigEndian(mapReq.AsSpan(6, 2), (ushort)localPort);
            BinaryPrimitives.WriteUInt32BigEndian(mapReq.AsSpan(8, 4), (uint)Math.Clamp(leaseSeconds, 60, 7200));

            await sock.SendToAsync(mapReq, SocketFlags.None, gwEp, ct).ConfigureAwait(false);
            var r2 = await sock.ReceiveFromAsync(buf, SocketFlags.None, any, ct).ConfigureAwait(false);
            if (r2.ReceivedBytes < 16 || buf[0] != 0 || buf[1] != 129) return null;
            if (BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2)) != 0) return null;
            var extPort = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(10, 2));
            if (extPort == 0) return null;

            return new NatPortMapping(extIp.ToString(), extPort, localPort, "NAT-PMP");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>UPnP IGD v1/v2：SSDP 组播发现网关 → 读取控制 URL → SOAP AddPortMapping + GetExternalIPAddress。</summary>
    internal static async Task<NatPortMapping?> TryUpnpIgdAsync(
        IPAddress localIp,
        int localPort,
        int leaseSeconds,
        CancellationToken ct)
    {
        try
        {
            var locationUrl = await DiscoverIgdLocationAsync(localIp, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(locationUrl) || !Uri.TryCreate(locationUrl, UriKind.Absolute, out var descUri))
                return null;

            var xml = await SharedHttp.GetStringAsync(descUri, ct).ConfigureAwait(false);
            var (serviceType, controlPath) = ParseWanIpConnectionService(xml);
            if (string.IsNullOrEmpty(serviceType) || string.IsNullOrEmpty(controlPath))
                return null;

            var controlUri = new Uri(descUri, controlPath);

            // 1. 先查外网 IP，若路由器本身在 CGNAT 私网后则无需无谓映射
            var extIpXml = await SendSoapAsync(
                controlUri,
                serviceType,
                "GetExternalIPAddress",
                $"<u:GetExternalIPAddress xmlns:u=\"{serviceType}\"/>",
                ct).ConfigureAwait(false);
            var ipMatch = ExternalIpRegex().Match(extIpXml ?? string.Empty);
            if (!ipMatch.Success || !IPAddress.TryParse(ipMatch.Groups[1].Value.Trim(), out var extIp) || IsPrivateOrLoopbackIpv4(extIp))
                return null;

            // 2. 添加临时 UDP 映射（租期 ≤ 1 小时）
            var addBody =
                $"<u:AddPortMapping xmlns:u=\"{serviceType}\">" +
                "<NewRemoteHost></NewRemoteHost>" +
                $"<NewExternalPort>{localPort}</NewExternalPort>" +
                "<NewProtocol>UDP</NewProtocol>" +
                $"<NewInternalPort>{localPort}</NewInternalPort>" +
                $"<NewInternalClient>{localIp}</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>RemoteFlow P2P</NewPortMappingDescription>" +
                $"<NewLeaseDuration>{Math.Clamp(leaseSeconds, 60, 7200)}</NewLeaseDuration>" +
                "</u:AddPortMapping>";

            var addResp = await SendSoapAsync(controlUri, serviceType, "AddPortMapping", addBody, ct).ConfigureAwait(false);
            if (addResp is null) return null;

            return new NatPortMapping(extIp.ToString(), localPort, localPort, "UPnP");
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> DiscoverIgdLocationAsync(IPAddress localIp, CancellationToken ct)
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.Bind(new IPEndPoint(localIp, 0));
        var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);

        const string search =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 1\r\n" +
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
        var reqBytes = Encoding.ASCII.GetBytes(search);
        await sock.SendToAsync(reqBytes, SocketFlags.None, multicast, ct).ConfigureAwait(false);

        var buf = new byte[2048];
        var any = new IPEndPoint(IPAddress.Any, 0);
        var res = await sock.ReceiveFromAsync(buf, SocketFlags.None, any, ct).ConfigureAwait(false);
        var text = Encoding.ASCII.GetString(buf, 0, res.ReceivedBytes);
        var locMatch = LocationHeaderRegex().Match(text);
        return locMatch.Success ? locMatch.Groups[1].Value.Trim() : null;
    }

    internal static (string? ServiceType, string? ControlUrl) ParseWanIpConnectionService(string xml)
    {
        foreach (Match m in ServiceBlockRegex().Matches(xml))
        {
            var block = m.Value;
            var stMatch = ServiceTypeRegex().Match(block);
            if (!stMatch.Success) continue;
            var st = stMatch.Groups[1].Value.Trim();
            if (!st.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase)
                && !st.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase))
                continue;
            var ctrlMatch = ControlUrlRegex().Match(block);
            if (ctrlMatch.Success)
                return (st, ctrlMatch.Groups[1].Value.Trim());
        }
        return (null, null);
    }

    private static async Task<string?> SendSoapAsync(
        Uri controlUri,
        string serviceType,
        string action,
        string bodyInnerXml,
        CancellationToken ct)
    {
        var envelope =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" + bodyInnerXml + "</s:Body></s:Envelope>";

        using var req = new HttpRequestMessage(HttpMethod.Post, controlUri)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");
        using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static (IPAddress? LocalIp, IPAddress? GatewayIp) FindDefaultIpv4AndGateway()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                var gw = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a));
                if (gw is null) continue;
                var local = props.UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
                if (local is not null) return (local, gw);
            }
        }
        catch { }
        return (null, null);
    }

    internal static bool IsPrivateOrLoopbackIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return true;
        var b = ip.GetAddressBytes();
        if (b[0] is 0 or 10 or 127) return true;
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return true; // RFC 6598 CGNAT 100.64.0.0/10
        if (b[0] == 169 && b[1] == 254) return true;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    [GeneratedRegex(@"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LocationHeaderRegex();

    [GeneratedRegex(@"<service>.*?</service>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ServiceBlockRegex();

    [GeneratedRegex(@"<serviceType>\s*([^<]+?)\s*</serviceType>", RegexOptions.IgnoreCase)]
    private static partial Regex ServiceTypeRegex();

    [GeneratedRegex(@"<controlURL>\s*([^<]+?)\s*</controlURL>", RegexOptions.IgnoreCase)]
    private static partial Regex ControlUrlRegex();

    [GeneratedRegex(@"<NewExternalIPAddress>\s*([^<]+?)\s*</NewExternalIPAddress>", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalIpRegex();
}
