using Microsoft.Win32;
using RemoteFlow.Core.Import;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Infrastructure.Import;

/// <summary>读取 Windows「远程桌面连接」(mstsc) 记录的计算机与账户名。只读注册表，不读取任何已保存的密码。</summary>
public sealed class RdpHistoryReader : IRdpHistorySource
{
    private const string Root = @"Software\Microsoft\Terminal Server Client";

    public ImportSource Read()
    {
        using var root = Registry.CurrentUser.OpenSubKey(Root);
        if (root is null)
        {
            return new ImportSource([], []);
        }

        var addresses = new List<string>();

        // Default 下的 MRU0、MRU1… 是最近使用列表；Servers 下是登录过的计算机（含账户名提示）。
        using (var recent = root.OpenSubKey("Default"))
        {
            if (recent is not null)
            {
                addresses.AddRange(recent.GetValueNames()
                    .Where(n => n.StartsWith("MRU", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => int.TryParse(n.AsSpan(3), out var i) ? i : int.MaxValue)
                    .Select(n => recent.GetValue(n) as string)
                    .OfType<string>());
            }
        }

        var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var servers = root.OpenSubKey("Servers"))
        {
            foreach (var server in servers?.GetSubKeyNames() ?? [])
            {
                using var key = servers!.OpenSubKey(server);
                if (key?.GetValue("UsernameHint") is string hint && hint.Length > 0)
                {
                    hints[server] = hint;
                }

                addresses.Add(server);
            }
        }

        var candidates = new List<ConnectionImportCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var address in addresses)
        {
            if (!RdpAddress.TrySplit(address, out var host, out var port) || !seen.Add($"{host}:{port}"))
            {
                continue;
            }

            candidates.Add(new ConnectionImportCandidate
            {
                Name = port == 3389 ? host : $"{host}:{port}",
                Host = host,
                Port = port,
                Protocol = ProtocolType.Rdp,
                // 账户名提示按不带端口的计算机名保存。
                UserName = hints.GetValueOrDefault(address) ?? hints.GetValueOrDefault(host),
            });
        }

        return new ImportSource(candidates, []);
    }
}
