using RemoteFlow.Core.Import;
using System.Text.RegularExpressions;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Application.Import;

/// <summary>
/// 读取 OpenSSH 客户端配置（<c>~/.ssh/config</c>）。按 OpenSSH 的规则取值：对每个主机别名，
/// 依文件顺序取所有匹配的 <c>Host</c> 段，同一设置以最先出现的值为准（因此 <c>Host *</c> 里的默认值生效）。
/// 只导入不含通配符的别名；不处理 <c>Match</c> 与 <c>Include</c>。
/// </summary>
public static class SshConfigParser
{
    private sealed record Block(List<string> Patterns, List<(string Key, string Value)> Settings);

    public static ImportSource Parse(string content)
    {
        var warnings = new List<string>();
        var global = new Block(["*"], []);
        var blocks = new List<Block> { global };
        var current = global;
        var skipping = false;

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var (key, value) = SplitDirective(line);
            switch (key)
            {
                case "host":
                    current = new Block([.. Tokens(value)], []);
                    blocks.Add(current);
                    skipping = false;
                    break;
                case "match":
                    skipping = true;
                    AddOnce(warnings, "配置中的 Match 段未处理。");
                    break;
                case "include":
                    AddOnce(warnings, "配置中的 Include 指向的其他文件未读取，可另行导入。");
                    break;
                default:
                    if (!skipping && value.Length > 0)
                    {
                        current.Settings.Add((key, Unquote(value)));
                    }

                    break;
            }
        }

        var candidates = new List<ConnectionImportCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alias in blocks.Skip(1).SelectMany(b => b.Patterns))
        {
            if (alias.IndexOfAny(['*', '?', '!']) >= 0 || !seen.Add(alias))
            {
                continue;
            }

            var settings = Resolve(blocks, alias);
            var host = settings.GetValueOrDefault("hostname", alias).Replace("%h", alias, StringComparison.Ordinal);
            var port = int.TryParse(settings.GetValueOrDefault("port"), out var p) && p is > 0 and <= 65535 ? p : 22;
            var notes = new List<string>();
            string? jump = null;
            if (settings.TryGetValue("proxyjump", out var proxy) && !proxy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                if (proxy.Contains(','))
                {
                    notes.Add($"原配置使用多级跳板（ProxyJump {proxy}），未自动设置；RemoteFlow 只支持一级跳板。");
                }
                else
                {
                    jump = proxy;
                }
            }

            if (settings.ContainsKey("proxycommand"))
            {
                notes.Add("原配置使用 ProxyCommand，未导入。");
            }

            if (settings.TryGetValue("identityfile", out var identity))
            {
                notes.Add($"原配置使用私钥文件 {identity}；请在凭据中添加该私钥后为此连接指定。");
            }

            candidates.Add(new ConnectionImportCandidate
            {
                Name = alias,
                Host = host,
                Port = port,
                Protocol = ProtocolType.Ssh,
                UserName = settings.GetValueOrDefault("user"),
                JumpName = jump,
                Notes = notes,
            });
        }

        return new ImportSource(candidates, warnings);
    }

    private static Dictionary<string, string> Resolve(List<Block> blocks, string alias)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in blocks.Where(b => Matches(b.Patterns, alias)))
        {
            foreach (var (key, value) in block.Settings)
            {
                result.TryAdd(key, value);
            }
        }

        return result;
    }

    // 任一否定模式匹配即整段不适用；否则至少要有一个肯定模式匹配。
    private static bool Matches(List<string> patterns, string alias)
    {
        var matched = false;
        foreach (var pattern in patterns)
        {
            var negated = pattern.StartsWith('!');
            var body = negated ? pattern[1..] : pattern;
            var regex = "^" + Regex.Escape(body).Replace(@"\*", ".*", StringComparison.Ordinal)
                .Replace(@"\?", ".", StringComparison.Ordinal) + "$";
            if (Regex.IsMatch(alias, regex, RegexOptions.None, TimeSpan.FromMilliseconds(200)))
            {
                if (negated)
                {
                    return false;
                }

                matched = true;
            }
        }

        return matched;
    }

    private static (string Key, string Value) SplitDirective(string line)
    {
        var end = line.IndexOfAny([' ', '\t', '=']);
        if (end < 0)
        {
            return (line.ToLowerInvariant(), string.Empty);
        }

        return (line[..end].ToLowerInvariant(), line[end..].TrimStart(' ', '\t', '=').Trim());
    }

    private static IEnumerable<string> Tokens(string value)
        => value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(Unquote);

    private static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private static void AddOnce(List<string> warnings, string text)
    {
        if (!warnings.Contains(text))
        {
            warnings.Add(text);
        }
    }
}
