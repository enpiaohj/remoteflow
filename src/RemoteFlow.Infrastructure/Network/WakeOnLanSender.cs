using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Infrastructure.Network;

/// <summary>
/// 从每个已启用的 IPv4 接口分别发送唤醒数据包：只发 255.255.255.255 时系统只会选一个接口，
/// 多网卡（含虚拟网卡）的计算机上经常发错网段。每个接口同时发子网定向广播与全局广播，端口 9。
/// </summary>
public sealed class WakeOnLanSender(ILogger<WakeOnLanSender> logger) : IWakeOnLanSender
{
    private const int DiscardPort = 9;

    public async Task<int> SendAsync(string mac, CancellationToken cancellationToken = default)
    {
        var packet = WakeOnLan.BuildMagicPacket(mac);
        var sent = 0;
        foreach (var (local, broadcast) in LocalSubnets())
        {
            try
            {
                using var socket = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                foreach (var target in new[] { broadcast, IPAddress.Broadcast })
                {
                    await socket.SendAsync(packet, new IPEndPoint(target, DiscardPort), cancellationToken);
                }

                sent++;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "从接口 {Local} 发送唤醒数据包失败", local);
            }
        }

        logger.LogInformation("已从 {Count} 个网络接口发送唤醒数据包", sent);
        return sent;
    }

    private static IEnumerable<(IPAddress Local, IPAddress Broadcast)> LocalSubnets()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up
                || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    yield return (address.Address, DirectedBroadcast(address.Address, address.IPv4Mask));
                }
            }
        }
    }

    /// <summary>子网定向广播地址：主机位全部置 1。</summary>
    internal static IPAddress DirectedBroadcast(IPAddress address, IPAddress mask)
    {
        var bytes = address.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] |= (byte)~maskBytes[i];
        }

        return new IPAddress(bytes);
    }
}
