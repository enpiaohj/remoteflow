using System.Text;
using System.Text.RegularExpressions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Tunnels;

/// <summary>
/// 在中转服务器（Linux + OpenSSH 7.8 及以上）上执行的脚本。经 <c>sh -s</c> 的标准输入传入，
/// 脚本里不含任何秘密。
/// </summary>
public static partial class RelayScripts
{
    [GeneratedRegex(@"\Assh-ed25519 [A-Za-z0-9+/]{40,200}={0,2}\z")]
    private static partial Regex PublicKeyPattern();

    [GeneratedRegex(@"\A[0-9a-f]{12}\z")]
    private static partial Regex ShortIdPattern();

    private static string Marker(string shortId)
        => ShortIdPattern().IsMatch(shortId)
            ? $"remoteflow-tunnel:{shortId}"
            : throw new ArgumentException("隧道标识格式不正确。", nameof(shortId));

    /// <summary>
    /// 隧道公钥在 <c>authorized_keys</c> 中的一整行。权限收到只够反向转发指定端口：
    /// <c>restrict</c> 关掉终端、代理等一切附加能力，再单独放开端口转发；
    /// <c>restrict</c> <b>挡不住执行命令</b>，所以用强制命令让任何命令请求都只能运行 <c>/bin/false</c>
    /// （<c>ssh -N</c> 不请求会话通道，不受影响）；<c>permitlisten</c> 限定可监听的端口；
    /// <c>permitopen</c> 指向丢弃端口，使这把钥匙无法用 <c>-L</c> 访问其他地址。
    /// </summary>
    public static string BuildAuthorizedKeyLine(TunnelDefinition tunnel, string publicKey)
    {
        if (!PublicKeyPattern().IsMatch(publicKey))
        {
            throw new ArgumentException("公钥格式不正确。", nameof(publicKey));
        }

        if (TunnelValidation.Validate(tunnel) is { } problem)
        {
            throw new ArgumentException(problem, nameof(tunnel));
        }

        var options = new StringBuilder("restrict,port-forwarding,command=\"/bin/false\",permitopen=\"127.0.0.1:9\"");
        foreach (var forward in tunnel.Forwards)
        {
            options.Append(",permitlisten=\"127.0.0.1:").Append(forward.ListenPort).Append('"');
        }

        return $"{options} {publicKey} {Marker(tunnel.ShortId)}";
    }

    /// <summary>写入（或替换）本隧道的公钥行，其他内容原样保留。</summary>
    public static string BuildAuthorizeScript(TunnelDefinition tunnel, string publicKey)
        => RewriteAuthorizedKeys(tunnel.ShortId, BuildAuthorizedKeyLine(tunnel, publicKey));

    /// <summary>删除本隧道的公钥行。</summary>
    public static string BuildRevokeScript(string shortId) => RewriteAuthorizedKeys(shortId, null);

    private static string RewriteAuthorizedKeys(string shortId, string? line)
    {
        // 单引号里的内容只来自上面校验过的值与固定文本，不含单引号。
        var append = line is null ? string.Empty : $"printf '%s\n' '{line}' >> \"$tmp\"\n";
        var script = $$"""
            set -eu
            umask 077
            dir="$HOME/.ssh"
            file="$dir/authorized_keys"
            mkdir -p "$dir"
            [ -f "$file" ] || : > "$file"
            tmp="$(mktemp "$dir/.remoteflow.XXXXXX")"
            trap 'rm -f "$tmp"' EXIT
            awk -v marker=" {{Marker(shortId)}}" '{ line=$0; sub(/\r$/, "", line); at=length(line)-length(marker)+1; if (at>0 && substr(line, at)==marker) next; print }' "$file" > "$tmp"
            {{append}}cat "$tmp" > "$file"

            """;
        return script.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>列出监听中的 TCP 端口。<c>ss</c> 不存在时退回 <c>netstat</c>。</summary>
    public const string ListListeningCommand = "ss -ltn 2>/dev/null || netstat -ltn";

    /// <summary>从 <see cref="ListListeningCommand"/> 的输出里找出在回环地址上监听的端口。</summary>
    public static IReadOnlySet<int> ParseLoopbackListeningPorts(string output)
    {
        var ports = new HashSet<int>();
        foreach (Match match in LoopbackEndpointPattern().Matches(output))
        {
            if (int.TryParse(match.Groups[1].Value, out var port))
            {
                ports.Add(port);
            }
        }

        return ports;
    }

    // 也算上监听所有地址的端口：对“端口是否已被占用”的判断它们同样冲突。
    [GeneratedRegex(@"(?<=\s)(?:127\.0\.0\.1|0\.0\.0\.0|\*):(\d{1,5})(?=\s)")]
    private static partial Regex LoopbackEndpointPattern();
}
