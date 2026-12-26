using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RemoteFlow.Core.P2p;

/// <summary>
/// 硬件锚定的全球唯一设备标识（Windows / macOS / Linux 共用）：
/// • Windows：读取 <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>（64 位注册表视图）；
/// • macOS：读取系统 <c>IOPlatformUUID</c>（<c>ioreg -rd1 -c IOPlatformExpertDevice</c>）；
/// • Linux：读取 <c>/etc/machine-id</c>（兜底 <c>/var/lib/dbus/machine-id</c>）；
/// • 经应用专属域盐 SHA-256 派生为标准 RFC 4122 128 位唯一 UUID（32 位小写十六进制），
///   绝不向网络暴露系统原始硬件码，且重装软件、清空配置或跨机复制 <c>settings.json</c> 均不改变、不冲突。
/// </summary>
public static class HardwareDeviceIdentity
{
    private const string DomainSalt = "remoteflow:hardware-device:v1:";
    private static readonly Lazy<string?> CachedRawHardwareId = new(ReadRawHardwareIdSafe, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>尝试获取本机硬件锚定的全球唯一设备 ID（32 位小写十六进制 GUID）。</summary>
    public static bool TryGetStableDeviceId(out string deviceId, string? isolationScope = null)
    {
        var raw = CachedRawHardwareId.Value;
        if (string.IsNullOrWhiteSpace(raw))
        {
            deviceId = string.Empty;
            return false;
        }

        var scope = isolationScope ?? Environment.GetEnvironmentVariable("REMOTEFLOW_DATA_DIR");
        deviceId = DeriveStableUuid(P2pPeerDeduplicator.CurrentPlatform, raw, scope);
        return true;
    }

    /// <summary>从原始硬件标识确定性派生 RFC 4122（v5 布局）全球唯一 128 位 UUID（32 位小写十六进制）。</summary>
    public static string DeriveStableUuid(string platform, string rawHardwareId, string? isolationScope = null)
    {
        var normalized = rawHardwareId.Trim().ToLowerInvariant();
        var input = string.IsNullOrWhiteSpace(isolationScope)
            ? $"{DomainSalt}{platform.Trim().ToLowerInvariant()}:{normalized}"
            : $"{DomainSalt}{platform.Trim().ToLowerInvariant()}:{normalized}:iso:{isolationScope.Trim().ToLowerInvariant()}";

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> uuidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(uuidBytes);
        // 设置标准 RFC 4122 Version 5 与 Variant 10xx 位
        uuidBytes[6] = (byte)((uuidBytes[6] & 0x0F) | 0x50);
        uuidBytes[8] = (byte)((uuidBytes[8] & 0x3F) | 0x80);
        return new Guid(uuidBytes).ToString("N");
    }

    /// <summary>
    /// 从设备 UUID 确定性派生易读的 9 位固定数字识别码（格式 <c>XXX XXX XXX</c>，类似向日葵 / UU 远程），
    /// 便于在界面与自检面板快速核对设备唯一性。
    /// </summary>
    public static string FormatDeviceCode(Guid deviceId)
        => deviceId == Guid.Empty ? string.Empty : FormatDeviceCode(deviceId.ToString("N"));

    /// <summary>从设备 ID 字符串确定性派生 9 位固定数字识别码（<c>XXX XXX XXX</c>）。</summary>
    public static string FormatDeviceCode(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return "未生成";
        var normalized = Guid.TryParse(deviceId, out var g)
            ? g.ToString("N")
            : deviceId.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"remoteflow:code:v1:{normalized}"));
        var val = BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0, 8));
        // 映射到 100_000_000 .. 999_999_999（始终 9 位，无前导零）
        var num = 100_000_000UL + (val % 900_000_000UL);
        var s = num.ToString("D9");
        return $"{s[..3]} {s[3..6]} {s[6..9]}";
    }

    private static string? ReadRawHardwareIdSafe()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return ReadWindowsMachineGuid();
            if (OperatingSystem.IsMacOS())
                return ReadMacPlatformUuid();
            if (OperatingSystem.IsLinux())
                return ReadLinuxMachineId();
        }
        catch { }
        return null;
    }

    private static string? ReadWindowsMachineGuid()
    {
        const uint HkeyLocalMachine = 0x80000002;
        const uint KeyRead64 = 0x20019 | 0x0100; // KEY_READ | KEY_WOW64_64KEY
        if (RegOpenKeyExW((IntPtr)unchecked((int)HkeyLocalMachine), @"SOFTWARE\Microsoft\Cryptography", 0, KeyRead64, out var hKey) != 0)
            return null;
        try
        {
            uint type = 0;
            uint size = 256;
            var buf = new byte[size];
            if (RegQueryValueExW(hKey, "MachineGuid", IntPtr.Zero, ref type, buf, ref size) != 0 || size < 4)
                return null;
            var str = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0', ' ', '\r', '\n');
            return string.IsNullOrWhiteSpace(str) ? null : str;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static string? ReadMacPlatformUuid()
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/usr/sbin/ioreg",
            Arguments = "-rd1 -c IOPlatformExpertDevice",
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (proc is null) return null;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(2000);
        foreach (var line in output.Split('\n'))
        {
            if (!line.Contains("IOPlatformUUID", StringComparison.Ordinal)) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var val = line[(eq + 1)..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return null;
    }

    private static string? ReadLinuxMachineId()
    {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            if (!File.Exists(path)) continue;
            var text = File.ReadAllText(path).Trim();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, ref uint type, byte[] data, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
