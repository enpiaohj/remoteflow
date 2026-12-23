using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Services;

/// <summary>
/// 通过现有 SSH 控制面（含 TOFU 主机密钥校验）对远端 Linux 服务器执行：
/// 只读环境与 BBR 检测、开源 Hysteria2（sing-box）systemd 一键部署、独立 BBR sysctl 调优与卸载回滚。
/// </summary>
public sealed class SshAccelerationDeployer(
    IRemoteShellFactory shellFactory,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<SshAccelerationDeployer> logger) : IAccelerationDeployer
{
    public const string SingBoxVersion = "1.14.9";
    public const string LoopbackClashController = "127.0.0.1:19090";
    private const string CertBegin = "===RF_CERT_BEGIN===";
    private const string CertEnd = "===RF_CERT_END===";
    private const string ConfigBegin = "===RF_CONFIG_BEGIN===";
    private const string ConfigEnd = "===RF_CONFIG_END===";
    private const string ConnBegin = "===RF_CONN_BEGIN===";
    private const string ConnEnd = "===RF_CONN_END===";
    private const string StatusBegin = "===RF_STATUS_BEGIN===";
    private const string StatusEnd = "===RF_STATUS_END===";
    private const string FirewallPrefix = "RF_FIREWALL=";

    public async Task<RemoteBbrStatus> ProbeAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildProbeScript()), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程环境检查失败", result.ExitCode, result.Error));

        return ParseStatus(result.Output);
    }

    public async Task<AccelerationDeployResult> DeployAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        AccelerationDeployOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ListenPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "监听 UDP 端口必须在 1–65535 之间。");

        var host = sshProfile.Host.Trim();
        var sni = IPAddress.TryParse(host, out _) ? "remoteflow.internal" : SanitizeHost(host);
        var san = IPAddress.TryParse(host, out var ip) ? $"IP:{ip}" : $"DNS:{sni}";
        var password = GenerateSecret();
        var obfsPassword = options.UseSalamanderObfs ? GenerateSecret() : null;
        var initialUserName = GetDefaultDeviceUserName();
        var serverConfigJson = BuildServerConfigJson(options, password, obfsPassword, initialUserName);
        var script = ToUnixLf(BuildDeployScript(options, sni, san, serverConfigJson));

        logger.LogInformation("开始通过 SSH 控制面部署 Hysteria2 服务端（端口 UDP {Port}，BBR 调优={Bbr}）",
            options.ListenPort, options.EnableBbr);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", script, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程部署失败", result.ExitCode, result.Error));

        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("部署完成但未收到服务端 TLS 公钥证书。");
        var fingerprint = ComputeCertFingerprintSha256(certPem);
        var status = ParseStatus(result.Output);
        var firewallHint = ExtractLineValue(result.Output, FirewallPrefix);
        if (string.IsNullOrWhiteSpace(firewallHint))
            firewallHint = $"如使用云服务器（如 Azure、阿里云、腾讯云或 AWS），请在网络安全组 (NSG) 或防火墙中允许入站 UDP {options.ListenPort}。";

        var node = new AccelerationNode
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(options.NodeName)
                ? $"{sshProfile.Name} · Hy2"
                : options.NodeName.Trim(),
            ServerHost = host,
            ServerPort = options.ListenPort,
            Sni = sni,
            CertificatePem = certPem.Trim(),
            TlsFingerprintSha256 = fingerprint,
            UseSalamanderObfs = options.UseSalamanderObfs,
            UpMbps = Math.Max(0, options.UpMbps),
            DownMbps = Math.Max(0, options.DownMbps),
            LinkedSshProfileId = sshProfile.Id,
            AccountName = initialUserName,
            IsAdmin = true,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        return new AccelerationDeployResult(
            node,
            new AccelerationSecret(password, obfsPassword),
            status,
            string.IsNullOrWhiteSpace(firewallHint) ? null : firewallHint);
    }

    public async Task UninstallAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        bool removeBbrSysctl,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildUninstallScript(removeBbrSysctl)), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("远程卸载失败", result.ExitCode, result.Error));
    }

    public async Task<AccelerationDeployResult> AdoptExistingAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string? preferredUserName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildReadExistingScript()), ct).ConfigureAwait(false);
        if (result.ExitCode == 20)
            throw new RemoteProxyServiceNotDeployedException(DescribeRemoteFailure("读取远程代理配置失败", result.ExitCode, result.Error));
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("读取远程代理配置失败", result.ExitCode, result.Error));

        var configJson = ExtractBlock(result.Output, ConfigBegin, ConfigEnd)
            ?? throw new InvalidOperationException("未读取到远程代理配置文件，请先在此服务器上部署服务。");
        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("未读取到远程服务端 TLS 公钥证书。");
        var status = ParseStatus(result.Output);
        var snapshot = ParseServerSnapshot(sshProfile.Host.Trim(), configJson, certPem);

        RemoteProxyUser chosen;
        bool isAdminAccount;
        if (!string.IsNullOrWhiteSpace(preferredUserName))
        {
            chosen = snapshot.Users.FirstOrDefault(u => string.Equals(u.Name, preferredUserName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"远程服务上未找到用户“{preferredUserName.Trim()}”。");
            isAdminAccount = snapshot.Users.Count > 0 && string.Equals(snapshot.Users[0].Name, chosen.Name, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // 一机一密：为新接入设备按当前计算机名分配独立密钥（追加到 users[] 末尾，保留 users[0] 管理员及既有成员不变）。
            var deviceUserName = AllocateUniqueDeviceUserName(snapshot.Users, GetDefaultDeviceUserName());
            chosen = new RemoteProxyUser(deviceUserName, GenerateSecret());
            isAdminAccount = false;
            var updatedUsers = snapshot.Users.Append(chosen).ToList();
            var updatedConfigJson = RewriteConfigUsers(configJson, updatedUsers, ensureClashApi: true);

            var apply = await shell.RunAsync("sh -s", ToUnixLf(BuildUpdateConfigScript(updatedConfigJson)), ct).ConfigureAwait(false);
            if (apply.ExitCode != 0)
                throw new InvalidOperationException(DescribeRemoteFailure("为当前设备分配独立密钥失败", apply.ExitCode, apply.Error));

            logger.LogInformation("已为当前设备分配独立代理密钥（远程当前共 {Count} 个授权设备/用户）", updatedUsers.Count);
        }

        var node = new AccelerationNode
        {
            Id = Guid.NewGuid(),
            Name = $"{sshProfile.Name} · Hy2",
            ServerHost = snapshot.ServerHost,
            ServerPort = snapshot.ListenPort,
            Sni = snapshot.Sni,
            CertificatePem = snapshot.CertificatePem,
            TlsFingerprintSha256 = snapshot.TlsFingerprintSha256,
            UseSalamanderObfs = snapshot.UseSalamanderObfs,
            UpMbps = snapshot.UpMbps,
            DownMbps = snapshot.DownMbps,
            LinkedSshProfileId = sshProfile.Id,
            AccountName = chosen.Name,
            IsAdmin = isAdminAccount,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        return new AccelerationDeployResult(
            node,
            new AccelerationSecret(chosen.Password, snapshot.UseSalamanderObfs ? snapshot.ObfsPassword : null),
            status,
            FirewallHint: null);
    }

    public async Task<RemoteServerUsersSnapshot> ListUsersAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var (snapshot, _) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<RemoteServerUsersSnapshot> AddUserAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string userName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        var cleanName = NormalizeUserName(userName);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var (snapshot, rawConfigJson) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        if (snapshot.Users.Any(u => string.Equals(u.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"用户“{cleanName}”已存在，请使用其他名称。");

        var newUser = new RemoteProxyUser(cleanName, GenerateSecret());
        var updatedUsers = snapshot.Users.Append(newUser).ToList();
        var updatedConfigJson = RewriteConfigUsers(rawConfigJson, updatedUsers, ensureClashApi: true);

        var apply = await shell.RunAsync("sh -s", ToUnixLf(BuildUpdateConfigScript(updatedConfigJson)), ct).ConfigureAwait(false);
        if (apply.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("更新远程代理用户失败", apply.ExitCode, apply.Error));

        logger.LogInformation("已在远程代理服务上新增用户（当前共 {Count} 名）", updatedUsers.Count);
        return snapshot with { Users = updatedUsers, OnlineMonitoringEnabled = true };
    }

    public async Task<RemoteServerUsersSnapshot> RemoveUserAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string userName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);
        var cleanName = NormalizeUserName(userName);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var (snapshot, rawConfigJson) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        if (snapshot.Users.Count > 0 && string.Equals(snapshot.Users[0].Name, cleanName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能移除管理员帐户。如需彻底停用代理服务，请执行卸载远程服务。");
        var remaining = snapshot.Users.Where(u => !string.Equals(u.Name, cleanName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (remaining.Count == snapshot.Users.Count)
            throw new InvalidOperationException($"未找到用户“{cleanName}”。");
        if (remaining.Count == 0)
            throw new InvalidOperationException("远程代理服务至少需要保留一名用户；如需彻底停用，请卸载远程服务。");

        var updatedConfigJson = RewriteConfigUsers(rawConfigJson, remaining, ensureClashApi: true);
        var apply = await shell.RunAsync("sh -s", ToUnixLf(BuildUpdateConfigScript(updatedConfigJson)), ct).ConfigureAwait(false);
        if (apply.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("移除远程代理用户失败", apply.ExitCode, apply.Error));

        logger.LogInformation("已从远程代理服务移除一名用户（剩余 {Count} 名）", remaining.Count);
        return snapshot with { Users = remaining, OnlineMonitoringEnabled = true };
    }

    public async Task<RemoteServerUsersSnapshot> EnableOnlineMonitoringAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var (snapshot, rawConfigJson) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        if (snapshot.OnlineMonitoringEnabled) return snapshot;

        var updatedConfigJson = RewriteConfigUsers(rawConfigJson, snapshot.Users, ensureClashApi: true);
        var apply = await shell.RunAsync("sh -s", ToUnixLf(BuildUpdateConfigScript(updatedConfigJson)), ct).ConfigureAwait(false);
        if (apply.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("启用在线用户监控失败", apply.ExitCode, apply.Error));

        var (refreshed, _) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        return refreshed;
    }

    public async Task<(AccelerationDeployResult DeployResult, RemoteServerUsersSnapshot Snapshot)> PromoteToAdminAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential credential,
        string? existingAccountName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        ArgumentNullException.ThrowIfNull(credential);

        await using var shell = await shellFactory.ConnectAsync(sshProfile, credential, hostKeyPolicy, authPrompt, ct)
            .ConfigureAwait(false);
        var (snapshot, rawConfigJson) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);

        RemoteProxyUser promoted;
        List<RemoteProxyUser> reordered;

        var existingIdx = !string.IsNullOrWhiteSpace(existingAccountName)
            ? snapshot.Users.ToList().FindIndex(u => string.Equals(u.Name, existingAccountName.Trim(), StringComparison.OrdinalIgnoreCase))
            : -1;

        if (existingIdx == 0)
        {
            promoted = snapshot.Users[0];
            reordered = snapshot.Users.ToList();
        }
        else if (existingIdx > 0)
        {
            promoted = snapshot.Users[existingIdx];
            reordered = new List<RemoteProxyUser>(snapshot.Users.Count) { promoted };
            for (int i = 0; i < snapshot.Users.Count; i++)
            {
                if (i != existingIdx) reordered.Add(snapshot.Users[i]);
            }
        }
        else
        {
            var deviceUserName = AllocateUniqueDeviceUserName(snapshot.Users, GetDefaultDeviceUserName());
            promoted = new RemoteProxyUser(deviceUserName, GenerateSecret());
            reordered = new List<RemoteProxyUser>(snapshot.Users.Count + 1) { promoted };
            reordered.AddRange(snapshot.Users);
        }

        if (existingIdx != 0 || !snapshot.OnlineMonitoringEnabled)
        {
            var updatedConfigJson = RewriteConfigUsers(rawConfigJson, reordered, ensureClashApi: true);
            var apply = await shell.RunAsync("sh -s", ToUnixLf(BuildUpdateConfigScript(updatedConfigJson)), ct).ConfigureAwait(false);
            if (apply.ExitCode != 0)
                throw new InvalidOperationException(DescribeRemoteFailure("接管远程代理管理员权限失败", apply.ExitCode, apply.Error));
            logger.LogInformation("已通过 SSH 将当前设备提升为远程代理管理员（远程共 {Count} 个授权设备/用户）", reordered.Count);
        }

        var (refreshed, _) = await ReadExistingConfigLockedAsync(shell, sshProfile.Host.Trim(), ct).ConfigureAwait(false);
        var probeRes = await shell.RunAsync("sh -s", ToUnixLf(BuildProbeScript()), ct).ConfigureAwait(false);
        var status = ParseStatus(probeRes.Output);

        var node = new AccelerationNode
        {
            Id = Guid.NewGuid(),
            Name = $"{sshProfile.Name} · Hy2",
            ServerHost = sshProfile.Host.Trim(),
            ServerPort = refreshed.ListenPort,
            Sni = refreshed.Sni,
            CertificatePem = refreshed.CertificatePem,
            TlsFingerprintSha256 = refreshed.TlsFingerprintSha256,
            UseSalamanderObfs = refreshed.UseSalamanderObfs,
            UpMbps = refreshed.UpMbps,
            DownMbps = refreshed.DownMbps,
            LinkedSshProfileId = sshProfile.Id,
            AccountName = promoted.Name,
            IsAdmin = true,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var deployResult = new AccelerationDeployResult(
            node,
            new AccelerationSecret(promoted.Password, refreshed.ObfsPassword),
            status,
            FirewallHint: null);
        return (deployResult, refreshed);
    }

    private static async Task<(RemoteServerUsersSnapshot Snapshot, string RawConfigJson)> ReadExistingConfigLockedAsync(
        IRemoteShell shell,
        string serverHost,
        CancellationToken ct)
    {
        var result = await shell.RunAsync("sh -s", ToUnixLf(BuildReadExistingScript()), ct).ConfigureAwait(false);
        if (result.ExitCode == 20)
            throw new RemoteProxyServiceNotDeployedException(DescribeRemoteFailure("读取远程代理配置失败", result.ExitCode, result.Error));
        if (result.ExitCode != 0)
            throw new InvalidOperationException(DescribeRemoteFailure("读取远程代理配置失败", result.ExitCode, result.Error));

        var configJson = ExtractBlock(result.Output, ConfigBegin, ConfigEnd)
            ?? throw new InvalidOperationException("未读取到远程代理配置文件，请先在此服务器上部署服务。");
        var certPem = ExtractBlock(result.Output, CertBegin, CertEnd)
            ?? throw new InvalidOperationException("未读取到远程服务端 TLS 公钥证书。");
        var connectionsJson = ExtractBlock(result.Output, ConnBegin, ConnEnd);
        return (ParseServerSnapshot(serverHost, configJson, certPem, connectionsJson), configJson);
    }

    internal static string NormalizeUserName(string userName)
    {
        var trimmed = (userName ?? string.Empty).Trim();
        if (trimmed.Length is < 1 or > 32)
            throw new ArgumentException("用户名长度必须在 1–32 个字符之间。", nameof(userName));
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("用户名不能包含控制字符。", nameof(userName));
        return trimmed;
    }

    internal static RemoteServerUsersSnapshot ParseServerSnapshot(
        string serverHost,
        string configJson,
        string certPem,
        string? connectionsJson = null)
    {
        using var doc = JsonDocument.Parse(configJson);
        if (!doc.RootElement.TryGetProperty("inbounds", out var inbounds) || inbounds.ValueKind != JsonValueKind.Array || inbounds.GetArrayLength() == 0)
            throw new InvalidOperationException("远程配置文件格式无效：缺少 inbounds 定义。");

        JsonElement inbound = default;
        bool found = false;
        foreach (var item in inbounds.EnumerateArray())
        {
            if (item.TryGetProperty("type", out var t) && string.Equals(t.GetString(), "hysteria2", StringComparison.OrdinalIgnoreCase))
            {
                inbound = item;
                found = true;
                break;
            }
        }
        if (!found)
            throw new InvalidOperationException("远程配置文件中未找到 hysteria2 入口。");

        int port = inbound.TryGetProperty("listen_port", out var pEl) && pEl.TryGetInt32(out var pVal) && pVal is >= 1 and <= 65535
            ? pVal
            : throw new InvalidOperationException("远程配置文件缺少有效的 listen_port。");

        var users = new List<RemoteProxyUser>();
        if (inbound.TryGetProperty("users", out var usersEl) && usersEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var u in usersEl.EnumerateArray())
            {
                var pwd = u.TryGetProperty("password", out var pwdEl) ? pwdEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(pwd)) continue;
                var name = u.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(name))
                    name = idx == 0 ? "default" : $"user-{idx + 1}";
                users.Add(new RemoteProxyUser(name, pwd));
                idx++;
            }
        }
        if (users.Count == 0)
            throw new InvalidOperationException("远程配置文件中没有任何有效用户密钥。");

        bool useObfs = false;
        string? obfsPassword = null;
        if (inbound.TryGetProperty("obfs", out var obfsEl) && obfsEl.ValueKind == JsonValueKind.Object)
        {
            var obfsType = obfsEl.TryGetProperty("type", out var ot) ? ot.GetString() : null;
            if (string.Equals(obfsType, "salamander", StringComparison.OrdinalIgnoreCase))
            {
                useObfs = true;
                obfsPassword = obfsEl.TryGetProperty("password", out var op) ? op.GetString() : null;
            }
        }

        int upMbps = inbound.TryGetProperty("up_mbps", out var upEl) && upEl.TryGetInt32(out var upVal) ? Math.Max(0, upVal) : 0;
        int downMbps = inbound.TryGetProperty("down_mbps", out var dnEl) && dnEl.TryGetInt32(out var dnVal) ? Math.Max(0, dnVal) : 0;

        bool hasClashApi = doc.RootElement.TryGetProperty("experimental", out var expEl)
            && expEl.ValueKind == JsonValueKind.Object
            && expEl.TryGetProperty("clash_api", out var apiEl)
            && apiEl.ValueKind == JsonValueKind.Object
            && apiEl.TryGetProperty("external_controller", out var ctrlEl)
            && !string.IsNullOrWhiteSpace(ctrlEl.GetString());

        bool hasAuthUserRules = doc.RootElement.TryGetProperty("route", out var routeEl)
            && routeEl.ValueKind == JsonValueKind.Object
            && routeEl.TryGetProperty("rules", out var rulesEl)
            && rulesEl.ValueKind == JsonValueKind.Array
            && rulesEl.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("auth_user", out _));

        // 必须同时具备本机回环 Clash API 与按 auth_user 归属的路由规则，才能在 sing-box v1.14.9 中精确按人统计在线连接。
        bool monitoringEnabled = hasClashApi && hasAuthUserRules;

        var activities = ParseOnlineActivities(connectionsJson, users);

        var trimmedCert = certPem.Trim();
        var fingerprint = ComputeCertFingerprintSha256(trimmedCert);
        var sni = ExtractSniFromCertOrHost(trimmedCert, serverHost);

        return new RemoteServerUsersSnapshot(
            ServerHost: serverHost,
            ListenPort: port,
            Sni: sni,
            CertificatePem: trimmedCert,
            TlsFingerprintSha256: fingerprint,
            UseSalamanderObfs: useObfs,
            ObfsPassword: obfsPassword,
            UpMbps: upMbps,
            DownMbps: downMbps,
            Users: users,
            Activities: activities,
            OnlineMonitoringEnabled: monitoringEnabled);
    }

    /// <summary>聚合 Clash API /connections 中的实时连接与流量（按用户汇总，不记录任何目标域名或 URL）。</summary>
    internal static IReadOnlyList<RemoteProxyUserActivity> ParseOnlineActivities(
        string? connectionsJson,
        IReadOnlyList<RemoteProxyUser> users)
    {
        var stats = new Dictionary<string, (int Count, long Up, long Down, HashSet<string> Ips)>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users)
            stats[u.Name] = (0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(connectionsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(connectionsJson);
                if (doc.RootElement.TryGetProperty("connections", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var conn in arr.EnumerateArray())
                    {
                        string? userName = null;
                        string? sourceIp = null;

                        // sing-box v1.14.9 Clash API 的 /connections 通过 rule 字段返回 "auth_user=<name> => route(direct)"。
                        if (conn.TryGetProperty("rule", out var ruleEl) && ruleEl.ValueKind == JsonValueKind.String)
                            userName = ExtractAuthUserFromRule(ruleEl.GetString());

                        if (conn.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                        {
                            if (string.IsNullOrEmpty(userName))
                            {
                                if (meta.TryGetProperty("inboundUser", out var iu) && !string.IsNullOrWhiteSpace(iu.GetString()))
                                    userName = iu.GetString()!.Trim();
                                else if (meta.TryGetProperty("user", out var u) && !string.IsNullOrWhiteSpace(u.GetString()))
                                    userName = u.GetString()!.Trim();
                            }
                            if (meta.TryGetProperty("sourceIP", out var ip) && !string.IsNullOrWhiteSpace(ip.GetString()))
                                sourceIp = ip.GetString()!.Trim();
                        }

                        // 绝不把无法归属用户的连接错误计入管理员（users[0]）。
                        if (string.IsNullOrEmpty(userName))
                            continue;

                        long up = conn.TryGetProperty("upload", out var upEl) && upEl.TryGetInt64(out var uVal) ? Math.Max(0, uVal) : 0;
                        long down = conn.TryGetProperty("download", out var dnEl) && dnEl.TryGetInt64(out var dVal) ? Math.Max(0, dVal) : 0;

                        if (!stats.TryGetValue(userName, out var entry))
                            entry = (0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        if (!string.IsNullOrEmpty(sourceIp)) entry.Ips.Add(sourceIp);
                        stats[userName] = (entry.Count + 1, entry.Up + up, entry.Down + down, entry.Ips);
                    }
                }
            }
            catch (JsonException) { /* 忽略无法解析的回环响应，不影响用户列表读取 */ }
        }

        return stats.Select(kv => new RemoteProxyUserActivity(
            Name: kv.Key,
            ActiveConnections: kv.Value.Count,
            UploadBytes: kv.Value.Up,
            DownloadBytes: kv.Value.Down,
            ClientIpCount: kv.Value.Ips.Count)).ToList();
    }

    internal static string? ExtractAuthUserFromRule(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return null;
        const string prefix = "auth_user=";
        var idx = rule.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = rule[(idx + prefix.Length)..];
        var arrow = rest.IndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0) rest = rest[..arrow];
        var name = rest.Trim().Trim('[', ']').Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    internal static string RewriteConfigUsers(
        string rawConfigJson,
        IReadOnlyList<RemoteProxyUser> users,
        bool ensureClashApi = false)
    {
        var root = JsonNode.Parse(rawConfigJson) as JsonObject
            ?? throw new InvalidOperationException("远程配置文件不是有效的 JSON 对象。");
        var inbounds = root["inbounds"] as JsonArray
            ?? throw new InvalidOperationException("远程配置文件缺少 inbounds。");

        JsonObject? hy2 = null;
        foreach (var item in inbounds)
        {
            if (item is JsonObject obj && string.Equals(obj["type"]?.GetValue<string>(), "hysteria2", StringComparison.OrdinalIgnoreCase))
            {
                hy2 = obj;
                break;
            }
        }
        if (hy2 is null)
            throw new InvalidOperationException("远程配置文件中未找到 hysteria2 入口。");

        var arr = new JsonArray();
        foreach (var u in users)
        {
            arr.Add(new JsonObject
            {
                ["name"] = u.Name,
                ["password"] = u.Password,
            });
        }
        hy2["users"] = arr;

        if (ensureClashApi)
        {
            var exp = root["experimental"] as JsonObject ?? new JsonObject();
            var api = exp["clash_api"] as JsonObject;
            if (api is null || string.IsNullOrWhiteSpace(api["external_controller"]?.GetValue<string>()))
            {
                exp["clash_api"] = new JsonObject
                {
                    ["external_controller"] = LoopbackClashController,
                    ["secret"] = GenerateSecret(),
                };
                root["experimental"] = exp;
            }
        }

        // 始终同步每名用户的 auth_user 路由归属规则，确保 Clash API /connections 精确区分每台设备。
        var route = root["route"] as JsonObject ?? new JsonObject();
        var rules = new JsonArray();
        foreach (var u in users)
        {
            rules.Add(new JsonObject
            {
                ["auth_user"] = new JsonArray(u.Name),
                ["action"] = "route",
                ["outbound"] = "direct",
            });
        }
        route["rules"] = rules;
        route["final"] = "direct";
        root["route"] = route;

        return root.ToJsonString();
    }

    internal static string BuildReadExistingScript() => ToUnixLf("""
        set -eu
        if [ "$(id -u)" -eq 0 ]; then
          SUDO=""
        elif command -v sudo >/dev/null 2>&1; then
          if ! sudo -n true 2>/dev/null; then
            echo "当前 SSH 帐户不是 root，且 sudo 需要输入密码。请改用 root 或免密码 sudo 帐户后重试。" >&2
            exit 10
          fi
          SUDO="sudo -n"
        else
          echo "需要 root 或免密码 sudo 权限以读取远程代理配置。" >&2
          exit 10
        fi
        CONF_DIR="/etc/remoteflow-hy2"
        if ! $SUDO test -s "$CONF_DIR/config.json" || ! $SUDO test -s "$CONF_DIR/cert.pem"; then
          echo "远程服务器上尚未部署 RemoteFlow 网络代理服务，请先执行“部署并启动”。" >&2
          exit 20
        fi
        CFG_CONTENT=$($SUDO cat "$CONF_DIR/config.json")
        echo "===RF_CONFIG_BEGIN==="
        printf '%s\n' "$CFG_CONTENT"
        echo "===RF_CONFIG_END==="
        echo "===RF_CERT_BEGIN==="
        $SUDO cat "$CONF_DIR/cert.pem"
        echo ""
        echo "===RF_CERT_END==="
        API_ADDR=$(printf '%s' "$CFG_CONTENT" | sed -n 's/.*"external_controller"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)
        API_SECRET=$(printf '%s' "$CFG_CONTENT" | sed -n 's/.*"clash_api"[^}]*"secret"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)
        if [ -n "$API_ADDR" ]; then
          echo "===RF_CONN_BEGIN==="
          if command -v curl >/dev/null 2>&1; then
            if [ -n "$API_SECRET" ]; then
              curl -fsS --max-time 2 -H "Authorization: Bearer $API_SECRET" "http://${API_ADDR}/connections" 2>/dev/null || true
            else
              curl -fsS --max-time 2 "http://${API_ADDR}/connections" 2>/dev/null || true
            fi
          elif command -v wget >/dev/null 2>&1; then
            if [ -n "$API_SECRET" ]; then
              wget -q -T 2 -O - --header="Authorization: Bearer $API_SECRET" "http://${API_ADDR}/connections" 2>/dev/null || true
            else
              wget -q -T 2 -O - "http://${API_ADDR}/connections" 2>/dev/null || true
            fi
          fi
          echo ""
          echo "===RF_CONN_END==="
        fi
        """) + "\n" + BuildProbeScript();

    internal static string BuildUpdateConfigScript(string updatedConfigJson)
    {
        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            if [ "$(id -u)" -eq 0 ]; then
              SUDO=""
            elif command -v sudo >/dev/null 2>&1; then
              if ! sudo -n true 2>/dev/null; then
                echo "当前 SSH 帐户不是 root，且 sudo 需要输入密码。请改用 root 或免密码 sudo 帐户后重试。" >&2
                exit 10
              fi
              SUDO="sudo -n"
            else
              echo "需要 root 或免密码 sudo 权限以更新远程代理配置。" >&2
              exit 10
            fi
            BIN="/usr/local/lib/remoteflow-hy2/sing-box"
            CONF_DIR="/etc/remoteflow-hy2"
            $SUDO test -x "$BIN" || { echo "远程服务器上未找到已安装的代理服务端，请先执行部署。" >&2; exit 21; }
            TMP_CFG=$(mktemp)
            trap 'rm -f "$TMP_CFG"' EXIT
            cat > "$TMP_CFG" <<'EOF_RF_CFG'
            """);
        sb.AppendLine(updatedConfigJson);
        sb.AppendLine("""
            EOF_RF_CFG
            $SUDO "$BIN" check -c "$TMP_CFG"
            $SUDO install -m 0600 "$TMP_CFG" "$CONF_DIR/config.json"
            $SUDO systemctl restart remoteflow-hy2.service
            """);
        return ToUnixLf(sb.ToString());
    }

    private static string ExtractSniFromCertOrHost(string certPem, string serverHost)
    {
        try
        {
            using var cert = X509Certificate2.CreateFromPem(certPem);
            var cn = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false)?.Trim();
            if (!string.IsNullOrEmpty(cn) && !IPAddress.TryParse(cn, out _))
                return cn;
        }
        catch { /* 忽略证书解析异常，回退默认 SNI */ }

        return IPAddress.TryParse(serverHost, out _) ? "remoteflow.internal" : SanitizeHost(serverHost);
    }

    internal static string GetDefaultDeviceUserName()
    {
        var raw = (Environment.MachineName ?? string.Empty).Trim();
        var clean = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (string.IsNullOrEmpty(clean)) return "device";
        return clean.Length > 28 ? clean[..28] : clean;
    }

    internal static string AllocateUniqueDeviceUserName(IReadOnlyList<RemoteProxyUser> existing, string baseName)
    {
        var seed = NormalizeUserName(baseName);
        if (!existing.Any(u => string.Equals(u.Name, seed, StringComparison.OrdinalIgnoreCase)))
            return seed;
        var prefix = seed.Length > 28 ? seed[..28] : seed;
        for (int i = 2; i < 1000; i++)
        {
            var candidate = $"{prefix}-{i.ToString(CultureInfo.InvariantCulture)}";
            if (!existing.Any(u => string.Equals(u.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
        return $"{prefix}-{Guid.NewGuid().ToString("N")[..4]}";
    }

    internal static string BuildServerConfigJson(
        AccelerationDeployOptions options,
        string password,
        string? obfsPassword,
        string initialUserName = "default")
    {
        var userName = NormalizeUserName(initialUserName);
        var inbound = new Dictionary<string, object?>
        {
            ["type"] = "hysteria2",
            ["tag"] = "hy2-in",
            ["listen"] = "::",
            ["listen_port"] = options.ListenPort,
            ["users"] = new[] { new { name = userName, password } },
            ["tls"] = new
            {
                enabled = true,
                certificate_path = "/etc/remoteflow-hy2/cert.pem",
                key_path = "/etc/remoteflow-hy2/key.pem",
                alpn = new[] { "h3" },
            },
        };
        if (options.UseSalamanderObfs && !string.IsNullOrEmpty(obfsPassword))
            inbound["obfs"] = new { type = "salamander", password = obfsPassword };
        if (options.UpMbps > 0 && options.DownMbps > 0)
        {
            inbound["up_mbps"] = options.UpMbps;
            inbound["down_mbps"] = options.DownMbps;
        }

        return JsonSerializer.Serialize(new
        {
            log = new { level = "warn" },
            experimental = new
            {
                clash_api = new
                {
                    external_controller = LoopbackClashController,
                    secret = GenerateSecret(),
                },
            },
            inbounds = new[] { inbound },
            outbounds = new[] { new { type = "direct", tag = "direct" } },
            route = new
            {
                rules = new[]
                {
                    new { auth_user = new[] { userName }, action = "route", outbound = "direct" },
                },
                final = "direct",
            },
        });
    }

    internal static string ToUnixLf(string script) => script.Replace("\r\n", "\n").Replace('\r', '\n');

    internal static string BuildProbeScript() => ToUnixLf("""
        set -eu
        echo "===RF_STATUS_BEGIN==="
        os_name="unknown"
        if [ -r /etc/os-release ]; then
          os_name=$(set +u; . /etc/os-release 2>/dev/null && printf '%s' "${PRETTY_NAME:-unknown}" || printf 'unknown')
        fi
        printf 'os=%s\n' "$os_name"
        printf 'arch=%s\n' "$(uname -m)"
        printf 'kernel=%s\n' "$(uname -r)"
        printf 'cc=%s\n' "$(sysctl -n net.ipv4.tcp_congestion_control 2>/dev/null || echo unknown)"
        printf 'qdisc=%s\n' "$(sysctl -n net.core.default_qdisc 2>/dev/null || echo unknown)"
        printf 'ssai=%s\n' "$(sysctl -n net.ipv4.tcp_slow_start_after_idle 2>/dev/null || echo '')"
        printf 'mtu=%s\n' "$(sysctl -n net.ipv4.tcp_mtu_probing 2>/dev/null || echo '')"
        printf 'rmem=%s\n' "$(sysctl -n net.core.rmem_max 2>/dev/null || echo '')"
        printf 'wmem=%s\n' "$(sysctl -n net.core.wmem_max 2>/dev/null || echo '')"
        if [ -f /etc/systemd/system/remoteflow-hy2.service ]; then
          printf 'installed=1\n'
        else
          printf 'installed=0\n'
        fi
        if command -v systemctl >/dev/null 2>&1 && systemctl is-active --quiet remoteflow-hy2.service; then
          printf 'active=1\n'
        else
          printf 'active=0\n'
        fi
        port=""
        if [ -r /etc/remoteflow-hy2/port ]; then
          port=$(cat /etc/remoteflow-hy2/port 2>/dev/null || echo '')
        elif [ "$(id -u)" -ne 0 ] && command -v sudo >/dev/null 2>&1; then
          port=$(sudo -n cat /etc/remoteflow-hy2/port 2>/dev/null || echo '')
        fi
        printf 'port=%s\n' "$port"
        udp443=""
        if command -v ss >/dev/null 2>&1; then
          if ss -lun 2>/dev/null | awk '{print $4}' | grep -Eq '(:|\])443$'; then
            udp443="0"
          else
            udp443="1"
          fi
        fi
        printf 'udp443=%s\n' "$udp443"
        echo "===RF_STATUS_END==="
        """);

    internal static string BuildDeployScript(
        AccelerationDeployOptions options,
        string sni,
        string san,
        string serverConfigJson)
    {
        var bbrBlock = options.EnableBbr
            ? """
              cat > /etc/sysctl.d/99-remoteflow-bbr.conf <<'EOF_BBR'
              net.core.default_qdisc = fq
              net.ipv4.tcp_congestion_control = bbr
              net.ipv4.tcp_slow_start_after_idle = 0
              net.ipv4.tcp_mtu_probing = 1
              net.core.rmem_max = 16777216
              net.core.wmem_max = 16777216
              net.core.rmem_default = 262144
              net.core.wmem_default = 262144
              EOF_BBR
              $SUDO chmod 0644 /etc/sysctl.d/99-remoteflow-bbr.conf
              $SUDO modprobe tcp_bbr 2>/dev/null || true
              $SUDO sysctl -p /etc/sysctl.d/99-remoteflow-bbr.conf >/dev/null 2>&1 || true
              """
            : "";

        var sb = new StringBuilder();
        sb.AppendLine("set -eu");
        sb.AppendLine("umask 077");
        sb.AppendLine("""
            if [ "$(id -u)" -eq 0 ]; then
              SUDO=""
            elif command -v sudo >/dev/null 2>&1; then
              if ! sudo -n true 2>/dev/null; then
                echo "当前 SSH 帐户不是 root，且 sudo 需要输入密码。请改用 root 或免密码 sudo 帐户后重试。" >&2
                exit 10
              fi
              SUDO="sudo -n"
            else
              echo "需要 root 或免密码 sudo 权限以安装系统服务与 BBR 参数。" >&2
              exit 10
            fi
            command -v openssl >/dev/null 2>&1 || { echo "缺少 openssl，请先安装。" >&2; exit 11; }
            command -v systemctl >/dev/null 2>&1 || { echo "当前系统无 systemd，暂不支持一键常驻部署。" >&2; exit 12; }
            ARCH=$(uname -m)
            case "$ARCH" in
              x86_64|amd64) SB_ARCH="amd64" ;;
              aarch64|arm64) SB_ARCH="arm64" ;;
              *) echo "暂不支持的 CPU 架构: $ARCH" >&2; exit 13 ;;
            esac
            """);
        sb.AppendLine($"VER=\"{SingBoxVersion}\"");
        sb.AppendLine($"PORT=\"{options.ListenPort.ToString(CultureInfo.InvariantCulture)}\"");
        sb.AppendLine("""
            INSTALL_DIR="/usr/local/lib/remoteflow-hy2"
            CONF_DIR="/etc/remoteflow-hy2"
            BIN="$INSTALL_DIR/sing-box"
            $SUDO mkdir -p "$INSTALL_DIR" "$CONF_DIR"
            $SUDO chmod 0755 "$INSTALL_DIR"
            $SUDO chmod 0700 "$CONF_DIR"
            NEED_DL=1
            if [ -x "$BIN" ] && "$BIN" version 2>/dev/null | grep -q "$VER"; then
              NEED_DL=0
            fi
            if [ "$NEED_DL" -eq 1 ]; then
              TMP=$(mktemp -d)
              trap 'rm -rf "$TMP"' EXIT
              URL="https://github.com/SagerNet/sing-box/releases/download/v${VER}/sing-box-${VER}-linux-${SB_ARCH}.tar.gz"
              if command -v curl >/dev/null 2>&1; then
                curl -fsSL --retry 2 --connect-timeout 10 --max-time 45 "$URL" -o "$TMP/sb.tar.gz"
              elif command -v wget >/dev/null 2>&1; then
                wget -q --timeout=15 --tries=2 -O "$TMP/sb.tar.gz" "$URL"
              else
                echo "缺少 curl 或 wget，无法下载 sing-box 服务端。" >&2
                exit 14
              fi
              tar -xzf "$TMP/sb.tar.gz" -C "$TMP"
              FOUND=$(find "$TMP" -type f -name sing-box | head -n 1)
              [ -n "$FOUND" ] || { echo "压缩包中未找到 sing-box 可执行文件。" >&2; exit 15; }
              $SUDO install -m 0755 "$FOUND" "$BIN"
            fi
            if ! $SUDO test -s "$CONF_DIR/cert.pem" || ! $SUDO test -s "$CONF_DIR/key.pem"; then
              TMP_CERT=$(mktemp -d)
              openssl ecparam -name prime256v1 -genkey -noout -out "$TMP_CERT/key.pem"
            """);
        sb.AppendLine($"  openssl req -new -x509 -days 3650 -key \"$TMP_CERT/key.pem\" -out \"$TMP_CERT/cert.pem\" -subj \"/CN={sni}\" -addext \"subjectAltName={san}\" 2>/dev/null || openssl req -new -x509 -days 3650 -key \"$TMP_CERT/key.pem\" -out \"$TMP_CERT/cert.pem\" -subj \"/CN={sni}\" 2>/dev/null");
        sb.AppendLine("""
              $SUDO install -m 0644 "$TMP_CERT/cert.pem" "$CONF_DIR/cert.pem"
              $SUDO install -m 0600 "$TMP_CERT/key.pem" "$CONF_DIR/key.pem"
              rm -rf "$TMP_CERT"
            fi
            TMP_CFG=$(mktemp)
            cat > "$TMP_CFG" <<'EOF_RF_CFG'
            """);
        sb.AppendLine(serverConfigJson);
        sb.AppendLine("""
            EOF_RF_CFG
            $SUDO install -m 0600 "$TMP_CFG" "$CONF_DIR/config.json"
            rm -f "$TMP_CFG"
            printf '%s\n' "$PORT" | $SUDO tee "$CONF_DIR/port" >/dev/null
            $SUDO chmod 0644 "$CONF_DIR/port"
            $SUDO "$BIN" check -c "$CONF_DIR/config.json"
            TMP_UNIT=$(mktemp)
            cat > "$TMP_UNIT" <<'EOF_RF_UNIT'
            [Unit]
            Description=RemoteFlow Hysteria2 Acceleration Server (sing-box)
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart=/usr/local/lib/remoteflow-hy2/sing-box run -c /etc/remoteflow-hy2/config.json
            Restart=on-failure
            RestartSec=3
            LimitNOFILE=1048576
            NoNewPrivileges=yes
            ProtectSystem=strict
            PrivateTmp=yes
            ReadOnlyPaths=/etc/remoteflow-hy2

            [Install]
            WantedBy=multi-user.target
            EOF_RF_UNIT
            $SUDO install -m 0644 "$TMP_UNIT" /etc/systemd/system/remoteflow-hy2.service
            rm -f "$TMP_UNIT"
            $SUDO systemctl daemon-reload
            $SUDO systemctl enable --now remoteflow-hy2.service
            $SUDO systemctl restart remoteflow-hy2.service
            """);
        if (!string.IsNullOrEmpty(bbrBlock))
            sb.AppendLine(bbrBlock.Replace("cat > /etc/sysctl.d/99-remoteflow-bbr.conf", "$SUDO tee /etc/sysctl.d/99-remoteflow-bbr.conf >/dev/null", StringComparison.Ordinal));
        sb.AppendLine("""
            FW=""
            if command -v ufw >/dev/null 2>&1 && $SUDO ufw status 2>/dev/null | grep -qi "Status: active"; then
              FW="检测到 ufw 已启用，请放行 UDP ${PORT}：sudo ufw allow ${PORT}/udp"
            elif command -v firewall-cmd >/dev/null 2>&1 && $SUDO firewall-cmd --state 2>/dev/null | grep -qi "running"; then
              FW="检测到 firewalld 已启用，请放行 UDP ${PORT}：sudo firewall-cmd --permanent --add-port=${PORT}/udp && sudo firewall-cmd --reload"
            fi
            printf 'RF_FIREWALL=%s\n' "$FW"
            echo "===RF_CERT_BEGIN==="
            $SUDO cat "$CONF_DIR/cert.pem"
            echo "===RF_CERT_END==="
            """);
        sb.AppendLine(BuildProbeScript());
        return ToUnixLf(sb.ToString());
    }

    internal static string BuildUninstallScript(bool removeBbrSysctl) => ToUnixLf($$"""
        set -eu
        if [ "$(id -u)" -eq 0 ]; then
          SUDO=""
        elif command -v sudo >/dev/null 2>&1; then
          SUDO="sudo -n"
        else
          echo "需要 root 或免密码 sudo 权限以卸载服务。" >&2
          exit 10
        fi
        if command -v systemctl >/dev/null 2>&1; then
          $SUDO systemctl disable --now remoteflow-hy2.service 2>/dev/null || true
        fi
        $SUDO rm -f /etc/systemd/system/remoteflow-hy2.service
        $SUDO rm -rf /usr/local/lib/remoteflow-hy2 /etc/remoteflow-hy2
        {{(removeBbrSysctl ? "$SUDO rm -f /etc/sysctl.d/99-remoteflow-bbr.conf && $SUDO sysctl --system >/dev/null 2>&1 || true" : "")}}
        if command -v systemctl >/dev/null 2>&1; then
          $SUDO systemctl daemon-reload
        fi
        """);

    internal static RemoteBbrStatus ParseStatus(string output)
    {
        var block = ExtractBlock(output, StatusBegin, StatusEnd) ?? output;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in block.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq > 0) map[line[..eq]] = line[(eq + 1)..].Trim();
        }
        static int? ParseInt(Dictionary<string, string> m, string k) =>
            m.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        static long? ParseLong(Dictionary<string, string> m, string k) =>
            m.TryGetValue(k, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

        return new RemoteBbrStatus(
            OsPrettyName: map.GetValueOrDefault("os", "unknown"),
            Architecture: map.GetValueOrDefault("arch", "unknown"),
            KernelVersion: map.GetValueOrDefault("kernel", "unknown"),
            CongestionControl: map.GetValueOrDefault("cc", "unknown"),
            DefaultQdisc: map.GetValueOrDefault("qdisc", "unknown"),
            SlowStartAfterIdle: ParseInt(map, "ssai"),
            MtuProbing: ParseInt(map, "mtu"),
            RmemMax: ParseLong(map, "rmem"),
            WmemMax: ParseLong(map, "wmem"),
            ServiceInstalled: map.GetValueOrDefault("installed") == "1",
            ServiceActive: map.GetValueOrDefault("active") == "1",
            ServicePort: ParseInt(map, "port"),
            Udp443Free: map.GetValueOrDefault("udp443") switch
            {
                "1" => true,
                "0" => false,
                _ => null,
            });
    }

    internal static string ComputeCertFingerprintSha256(string certPem)
    {
        using var cert = X509Certificate2.CreateFromPem(certPem);
        return Convert.ToHexString(SHA256.HashData(cert.RawData));
    }

    private static string? ExtractBlock(string text, string begin, string end)
    {
        var i = text.IndexOf(begin, StringComparison.Ordinal);
        if (i < 0) return null;
        i += begin.Length;
        var j = text.IndexOf(end, i, StringComparison.Ordinal);
        return j < 0 ? null : text[i..j].Trim();
    }

    private static string? ExtractLineValue(string text, string prefix)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return line[prefix.Length..].Trim();
        }
        return null;
    }

    private static string GenerateSecret()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string SanitizeHost(string host)
    {
        var ok = host.Length is > 0 and <= 253 &&
                 host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
        return ok ? host.ToLowerInvariant() : "remoteflow.internal";
    }

    internal static string DescribeRemoteFailure(string action, int exitCode, string stderr)
    {
        if (stderr.Contains("'sh' is not recognized", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("不是内部或外部命令", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("operable program or batch file", StringComparison.OrdinalIgnoreCase))
        {
            return $"{action}：检测到目标 SSH 主机是 Windows（默认 shell 为 cmd.exe），一键部署 Hysteria2 与 Linux BBR 当前仅支持带 systemd 的 Linux 服务器。请改选一台 Linux SSH 服务器重试。";
        }
        return $"{action}（退出码 {exitCode}）：{TrimError(stderr)}";
    }

    private static string TrimError(string stderr)
    {
        var text = stderr.Trim();
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}
