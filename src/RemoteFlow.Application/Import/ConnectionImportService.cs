using RemoteFlow.Core.Import;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Application.Import;

/// <summary>导入前的清单：将新增哪些、跳过哪些。</summary>
public sealed record ImportPlan(
    IReadOnlyList<ConnectionImportCandidate> ToImport, IReadOnlyList<string> Skipped, IReadOnlyList<string> Warnings);

/// <summary>导入结果。</summary>
public sealed record ConnectionImportOutcome(int Imported, IReadOnlyList<string> Messages);

/// <summary>
/// 把解析出的连接写入连接库。先出清单供用户确认，再写入。
/// <para>
/// 不创建凭据：账户名能唯一对应一条已有凭据时关联它，否则写进备注由用户处理。
/// </para>
/// </summary>
public sealed class ConnectionImportService(
    IConnectionRepository connections,
    ICredentialRepository credentials,
    ILogger<ConnectionImportService> logger)
{
    public async Task<ImportPlan> PlanAsync(ImportSource source, CancellationToken ct = default)
    {
        // 外部配置里的名称随意，按「协议 + 主机 + 端口 + 账户名」判重更可靠；
        // 同一主机用不同账户的多条配置是常见写法，账户名不同视为不同连接。
        var existing = await connections.GetAllAsync(ct);
        var names = existing.Select(c => c.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var endpoints = existing.Select(c => Endpoint(c.Protocol, c.Host, c.Port)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var accepted = new List<ConnectionImportCandidate>();
        var skipped = new List<string>();
        var batch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in source.Candidates)
        {
            var endpoint = Endpoint(candidate.Protocol, candidate.Host, candidate.Port);
            if (endpoints.Contains(endpoint) && names.Contains(candidate.Name))
            {
                skipped.Add($"“{candidate.Name}”（{candidate.Host}:{candidate.Port}）已存在。");
            }
            else if (!batch.Add($"{endpoint}|{candidate.Name}|{candidate.UserName}"))
            {
                skipped.Add($"“{candidate.Name}”（{candidate.Host}:{candidate.Port}）在来源中重复。");
            }
            else
            {
                accepted.Add(candidate);
            }
        }

        return new ImportPlan(accepted, skipped, source.Warnings);
    }

    public async Task<ConnectionImportOutcome> ApplyAsync(ImportPlan plan, CancellationToken ct = default)
    {
        var messages = new List<string>();
        var allCredentials = await credentials.GetAllAsync(ct);
        var existing = await connections.GetAllAsync(ct);

        var created = new List<(ConnectionImportCandidate Candidate, ConnectionProfile Profile)>();
        foreach (var candidate in plan.ToImport)
        {
            var profile = new ConnectionProfile
            {
                Name = candidate.Name,
                Host = candidate.Host,
                Port = candidate.Port,
                Protocol = candidate.Protocol,
                Rdp = candidate.Rdp?.Clone() ?? new RdpOptions(),
            };

            var notes = new List<string>(candidate.Notes);
            if (!string.IsNullOrWhiteSpace(candidate.UserName))
            {
                var match = MatchCredential(allCredentials, candidate);
                if (match is not null)
                {
                    profile.CredentialId = match.Id;
                }
                else
                {
                    notes.Add($"导入时记录的账户名：{candidate.UserName}");
                }
            }

            profile.Notes = string.Join('\n', notes);
            created.Add((candidate, profile));
        }

        // 跳转主机可能排在使用它的连接后面：全部构建完再按名称对应。
        var byName = existing.Concat(created.Select(c => c.Profile))
            .Where(c => c.Protocol == ProtocolType.Ssh)
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var jumpUsers = created.Where(c => c.Candidate.JumpName is not null).ToList();
        foreach (var (candidate, profile) in jumpUsers)
        {
            if (!byName.TryGetValue(candidate.JumpName!, out var jump) || jump.Id == profile.Id)
            {
                Note(profile, $"原配置经由 {candidate.JumpName} 跳转，未找到同名的 SSH 连接，请手工指定跳转主机。");
                continue;
            }

            // 只支持一级：跳转主机自身（已有设置或本次也要经跳转主机）不能再有跳转主机。
            var jumpHasJump = jump.Network.JumpConnectionId is not null
                || jumpUsers.Any(u => u.Profile.Id == jump.Id);
            if (jumpHasJump)
            {
                Note(profile, $"原配置经由 {candidate.JumpName} 跳转，而它自身也经跳转主机；RemoteFlow 只支持一级跳转，未设置。");
                continue;
            }

            profile.Network.JumpConnectionId = jump.Id;
        }

        foreach (var (_, profile) in created)
        {
            await connections.AddAsync(profile, ct);
            if (profile.Notes.Length > 0)
            {
                messages.Add($"“{profile.Name}”：{profile.Notes.Replace("\n", "；", StringComparison.Ordinal)}");
            }
        }

        logger.LogInformation("已从外部配置导入 {Count} 条连接", created.Count);
        return new ConnectionImportOutcome(created.Count, messages);

        static void Note(ConnectionProfile profile, string text)
            => profile.Notes = profile.Notes.Length == 0 ? text : $"{profile.Notes}\n{text}";
    }

    /// <summary>账户名（含域）与协议都对得上的凭据恰好只有一条时返回它。</summary>
    internal static Credential? MatchCredential(IReadOnlyList<Credential> all, ConnectionImportCandidate candidate)
    {
        var (domain, user) = SplitUser(candidate.UserName!);
        domain ??= string.IsNullOrWhiteSpace(candidate.Rdp?.Domain) ? null : candidate.Rdp.Domain;
        CredentialType[] types = candidate.Protocol == ProtocolType.Ssh
            ? [CredentialType.SshPassword, CredentialType.SshPrivateKey]
            : [CredentialType.WindowsDomain, CredentialType.LocalPassword];

        var matches = all.Where(c => types.Contains(c.Type)
                && string.Equals(c.Username, user, StringComparison.OrdinalIgnoreCase)
                // 来源带域时域也要一致：不同域的同名账户是不同的账户。
                && (domain is null || string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static (string? Domain, string User) SplitUser(string userName)
    {
        var slash = userName.IndexOf('\\');
        if (slash <= 0)
        {
            return (null, userName);
        }

        var domain = userName[..slash];
        // 「.\账户」表示目标计算机的本地账户，不构成域条件。
        return (domain == "." ? null : domain, userName[(slash + 1)..]);
    }

    private static string Endpoint(ProtocolType protocol, string host, int port) => $"{protocol}|{host.Trim()}|{port}";
}
