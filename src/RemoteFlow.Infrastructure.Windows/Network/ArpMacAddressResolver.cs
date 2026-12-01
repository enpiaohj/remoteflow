using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Infrastructure.Network;

/// <summary>
/// 用 ARP 读取同一子网内计算机的物理地址。跨路由器的目标读到的会是网关或直接失败，
/// 因此只接受位于本机某个直连子网内的 IPv4 地址。
/// </summary>
public sealed class ArpMacAddressResolver(ILogger<ArpMacAddressResolver> logger) : IMacAddressResolver
{
    public async Task<string?> ResolveAsync(string host, CancellationToken cancellationToken = default)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host.Trim(), cancellationToken);
            var target = addresses.FirstOrDefault(
                a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && IsOnLink(a));
            if (target is null)
            {
                return null;
            }

            // SendARP 是阻塞调用，目标不在线时要等几秒。
            return await Task.Run(() => Query(target), cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            logger.LogDebug(ex, "读取物理地址失败");
            return null;
        }
    }

    private static string? Query(IPAddress target)
    {
        var buffer = new byte[8];
        var length = buffer.Length;
        var destination = BitConverter.ToUInt32(target.GetAddressBytes(), 0);
        return SendARP(destination, 0, buffer, ref length) == 0 && length == 6
               && WakeOnLan.TryNormalizeMac(Convert.ToHexString(buffer, 0, 6), out var mac)
            ? mac
            : null;
    }

    private static bool IsOnLink(IPAddress target)
    {
        var bytes = target.GetAddressBytes();
        return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(a => a.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(a => a.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address))
            .Any(u =>
            {
                var local = u.Address.GetAddressBytes();
                var mask = u.IPv4Mask.GetAddressBytes();
                return mask.Any(m => m != 0) && Enumerable.Range(0, 4).All(i => (local[i] & mask[i]) == (bytes[i] & mask[i]));
            });
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destination, uint source, byte[] macAddress, ref int macAddressLength);
}
