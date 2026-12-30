using System.Globalization;

namespace RemoteFlow.Core.Models;

/// <summary>网络唤醒用到的物理地址处理与唤醒数据包。</summary>
public static class WakeOnLan
{
    /// <summary>
    /// 把常见写法（<c>aa-bb-cc-dd-ee-ff</c>、<c>aa:bb:…</c>、<c>aabb.ccdd.eeff</c>、无分隔符）统一成
    /// <c>AA:BB:CC:DD:EE:FF</c>。全零、广播和组播地址不是单台计算机的网卡地址，视为无效。
    /// </summary>
    public static bool TryNormalizeMac(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var digits = new string(text.Where(c => c is not (':' or '-' or '.' or ' ')).ToArray());
        if (digits.Length != 12 || !digits.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        var bytes = Convert.FromHexString(digits);
        // 首字节最低位为 1 表示组播（广播也在内）。
        if ((bytes[0] & 1) != 0 || bytes.All(b => b == 0))
        {
            return false;
        }

        normalized = string.Join(':', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return true;
    }

    /// <summary>唤醒数据包：6 个 0xFF 后接目标物理地址重复 16 次。</summary>
    public static byte[] BuildMagicPacket(string mac)
    {
        if (!TryNormalizeMac(mac, out var normalized))
        {
            throw new ArgumentException("物理地址格式不正确。", nameof(mac));
        }

        var address = Convert.FromHexString(normalized.Replace(":", string.Empty, StringComparison.Ordinal));
        var packet = new byte[6 + (16 * 6)];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++)
        {
            address.CopyTo(packet, 6 + (i * 6));
        }

        return packet;
    }
}

/// <summary>向本地网络发送唤醒数据包。</summary>
public interface IWakeOnLanSender
{
    /// <returns>成功发出数据包的网络接口数。0 表示没有可用的网络接口。</returns>
    Task<int> SendAsync(string mac, CancellationToken cancellationToken = default);
}

/// <summary>按主机名或地址读取其网卡物理地址。只对与本机同一子网且在线的计算机有效。</summary>
public interface IMacAddressResolver
{
    /// <returns>读取不到时返回 null。</returns>
    Task<string?> ResolveAsync(string host, CancellationToken cancellationToken = default);
}
