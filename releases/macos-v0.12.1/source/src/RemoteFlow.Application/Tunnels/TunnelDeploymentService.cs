using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Application.Tunnels;

/// <summary>一次安装、卸载或启停的结果。<see cref="Message"/> 可直接显示给用户。</summary>
public sealed record TunnelOperationResult(bool Succeeded, string Message, bool Cancelled = false);

/// <summary>隧道当前状态：本机服务状态，加上中转服务器上实际监听到的端口。</summary>
/// <param name="ListeningPorts">中转服务器上监听中的本隧道端口；没能查询到时为 null。</param>
/// <param name="RelayError">查询中转服务器失败的原因。</param>
public sealed record TunnelStatus(
    LocalTunnelStatus Local, IReadOnlySet<int>? ListeningPorts, string? RelayError = null);

/// <summary>安装、卸载与查询反向隧道。</summary>
public sealed class TunnelDeploymentService(
    ITunnelStore store,
    IConnectionRepository connections,
    CredentialService credentials,
    IRemoteShellFactory shells,
    ILocalTunnelHost host,
    ISshHostKeyPolicy? hostKeyPolicy = null,
    ISshInteractiveAuthPrompt? authPrompt = null)
{
    /// <summary>安装后等待端口在中转服务器上出现的最长时间。</summary>
    public TimeSpan VerifyTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan VerifyInterval { get; init; } = TimeSpan.FromSeconds(2);

    public string? CheckAvailability() => host.CheckAvailability();

    public async Task<TunnelOperationResult> InstallAsync(
        TunnelDefinition tunnel, IProgress<string>? progress, CancellationToken ct)
    {
        if (TunnelValidation.Validate(tunnel) is { } problem)
        {
            return Failed(problem);
        }

        if (host.CheckAvailability() is { } unavailable)
        {
            return Failed(unavailable);
        }

        var saved = (await store.GetAllAsync(ct)).FirstOrDefault(t => t.Id == tunnel.Id);

        progress?.Report("正在登录中转服务器…");
        await using var relay = await OpenRelayAsync(tunnel, ct);

        // 首次安装时端口不应已有人监听；重新安装时本隧道原有的端口正在监听是正常的。
        var listening = await ReadListeningAsync(relay.Shell, ct);
        HashSet<int> own = saved?.InstalledAt is null ? [] : [.. saved.Forwards.Select(f => f.ListenPort)];
        var busy = tunnel.Forwards.Select(f => f.ListenPort).Where(p => listening.Contains(p) && !own.Contains(p)).ToList();
        if (busy.Count > 0)
        {
            return Failed($"中转服务器上端口 {string.Join("、", busy)} 已被占用，请更换中转端口。");
        }

        progress?.Report("正在生成隧道专用密钥…");
        using var key = await host.CreateKeyAsync(ct);

        progress?.Report("正在把公钥写入中转服务器…");
        var authorized = await relay.Shell.RunAsync(
            "sh -s", RelayScripts.BuildAuthorizeScript(tunnel, key.PublicKey), ct);
        if (!authorized.Succeeded)
        {
            return Failed($"无法在中转服务器上写入公钥：{Brief(authorized)}");
        }

        progress?.Report("正在安装本机服务，请在管理员确认框中选择“是”…");
        var installed = await host.InstallAsync(
            new LocalTunnelSpec(
                tunnel.ShortId, tunnel.Name.Trim(), relay.Profile.Host.Trim(), relay.Profile.Port, relay.UserName,
                relay.Shell.HostKey, tunnel.Forwards),
            key, ct);
        if (installed.Outcome != LocalTunnelOutcome.Done)
        {
            // 本机没装上：撤回刚写入的公钥，不在服务器上留下用不到的授权。
            // 重新安装时旧公钥已被这次的替换掉，撤回后旧服务不能再登录，需要如实说明。
            await relay.Shell.RunAsync("sh -s", RelayScripts.BuildRevokeScript(tunnel.ShortId), CancellationToken.None);
            var note = saved?.InstalledAt is null ? string.Empty : "原有服务的授权已被撤回，请重新安装。";
            return installed.Outcome == LocalTunnelOutcome.Declined
                ? new TunnelOperationResult(false, "已取消安装。" + note, Cancelled: true)
                : Failed($"本机服务安装失败：{installed.Message}{note}");
        }

        tunnel.InstalledAt = DateTimeOffset.Now;
        tunnel.InstalledFingerprint = tunnel.ComputeFingerprint();
        await store.SaveAsync(tunnel, CancellationToken.None);

        progress?.Report("正在等待隧道建立…");
        var expected = tunnel.Forwards.Select(f => f.ListenPort).ToHashSet();
        var deadline = DateTime.UtcNow + VerifyTimeout;
        while (true)
        {
            await Task.Delay(VerifyInterval, ct);
            if (expected.IsSubsetOf(await ReadListeningAsync(relay.Shell, ct)))
            {
                return new TunnelOperationResult(true, "服务已安装，隧道已建立。");
            }

            if (DateTime.UtcNow >= deadline)
            {
                var status = await host.GetStatusAsync(tunnel.ShortId, ct);
                var log = string.IsNullOrWhiteSpace(status.RecentLog) ? string.Empty : $"\n\n服务日志：\n{status.RecentLog}";
                return Failed(
                    "服务已安装，但中转服务器上没有出现监听端口。服务会每分钟自动重试。" +
                    "请检查本机到中转服务器的网络，以及服务器是否允许远程端口转发（AllowTcpForwarding）。" + log);
            }
        }
    }

    /// <summary>
    /// 先卸载本机服务，再删除中转服务器上的授权。服务器此时连不上不阻止卸载，但会如实说明授权还在。
    /// </summary>
    public async Task<TunnelOperationResult> UninstallAsync(
        TunnelDefinition tunnel, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("正在卸载本机服务，请在管理员确认框中选择“是”…");
        var removed = await host.UninstallAsync(tunnel.ShortId, ct);
        if (removed.Outcome != LocalTunnelOutcome.Done)
        {
            return removed.Outcome == LocalTunnelOutcome.Declined
                ? new TunnelOperationResult(false, "已取消卸载。", Cancelled: true)
                : Failed($"本机服务卸载失败：{removed.Message}");
        }

        tunnel.InstalledAt = null;
        tunnel.InstalledFingerprint = null;
        if ((await store.GetAllAsync(CancellationToken.None)).Any(t => t.Id == tunnel.Id))
        {
            await store.SaveAsync(tunnel, CancellationToken.None);
        }

        progress?.Report("正在删除中转服务器上的授权…");
        try
        {
            await using var relay = await OpenRelayAsync(tunnel, ct);
            var revoked = await relay.Shell.RunAsync("sh -s", RelayScripts.BuildRevokeScript(tunnel.ShortId), ct);
            return revoked.Succeeded
                ? new TunnelOperationResult(true, "服务已卸载，中转服务器上的授权已删除。")
                : Failed(RevokeReminder(tunnel, Brief(revoked)));
        }
        catch (Exception ex) when (ex is ConnectionException or InvalidOperationException)
        {
            return Failed(RevokeReminder(tunnel, ex.Message));
        }
    }

    private static string RevokeReminder(TunnelDefinition tunnel, string reason)
        => $"本机服务已卸载，但未能删除中转服务器上的授权：{reason}\n" +
           $"请在服务器的 ~/.ssh/authorized_keys 中删除以“remoteflow-tunnel:{tunnel.ShortId}”结尾的一行。";

    public async Task<TunnelOperationResult> SetRunningAsync(TunnelDefinition tunnel, bool running, CancellationToken ct)
    {
        var result = await host.SetRunningAsync(tunnel.ShortId, running, ct);
        return result.Outcome switch
        {
            LocalTunnelOutcome.Done => new TunnelOperationResult(true, running ? "服务已启动。" : "服务已停止。"),
            LocalTunnelOutcome.Declined => new TunnelOperationResult(false, "已取消。", Cancelled: true),
            _ => Failed(result.Message)
        };
    }

    public Task<LocalTunnelStatus> GetLocalStatusAsync(TunnelDefinition tunnel, CancellationToken ct)
        => host.GetStatusAsync(tunnel.ShortId, ct);

    /// <summary>本机状态加上中转服务器上的实际监听情况（需要登录服务器）。</summary>
    public async Task<TunnelStatus> GetStatusAsync(TunnelDefinition tunnel, CancellationToken ct)
    {
        var local = await host.GetStatusAsync(tunnel.ShortId, ct);
        try
        {
            await using var relay = await OpenRelayAsync(tunnel, ct);
            var listening = await ReadListeningAsync(relay.Shell, ct);
            return new TunnelStatus(
                local, tunnel.Forwards.Select(f => f.ListenPort).Where(listening.Contains).ToHashSet());
        }
        catch (Exception ex) when (ex is ConnectionException or InvalidOperationException)
        {
            return new TunnelStatus(local, null, ex.Message);
        }
    }

    private static async Task<IReadOnlySet<int>> ReadListeningAsync(IRemoteShell shell, CancellationToken ct)
    {
        var result = await shell.RunAsync(RelayScripts.ListListeningCommand, null, ct);
        return result.Succeeded
            ? RelayScripts.ParseLoopbackListeningPorts(result.Output)
            : throw new InvalidOperationException(
                $"无法在中转服务器上查询监听端口（中转服务器须为 Linux，且有 ss 或 netstat）：{Brief(result)}");
    }

    private sealed record Relay(IRemoteShell Shell, ConnectionProfile Profile, string UserName) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Shell.DisposeAsync();
    }

    private async Task<Relay> OpenRelayAsync(TunnelDefinition tunnel, CancellationToken ct)
    {
        var profile = await connections.GetByIdAsync(tunnel.RelayConnectionId, ct)
            ?? throw new InvalidOperationException("作为中转服务器的连接已不存在，请重新选择。");
        if (profile.Protocol != ProtocolType.Ssh)
        {
            throw new InvalidOperationException($"中转服务器连接“{profile.Name}”不是 SSH 连接。");
        }

        if (profile.Network.JumpConnectionId is not null)
        {
            // 隧道服务是直接连过去的，用不上 RemoteFlow 里的跳转设置。
            throw new InvalidOperationException(
                $"中转服务器连接“{profile.Name}”设置了跳转主机。隧道服务只能直接连接中转服务器。");
        }

        if (!TunnelValidation.IsValidHost(profile.Host.Trim()))
        {
            throw new InvalidOperationException($"中转服务器连接“{profile.Name}”的主机地址含有不支持的字符。");
        }

        if (profile.CredentialId is not { } credentialId)
        {
            throw new InvalidOperationException($"请先为中转服务器连接“{profile.Name}”指定已保存的凭据。");
        }

        using var credential = await credentials.ResolveAsync(credentialId, ct)
            ?? throw new InvalidOperationException($"中转服务器连接“{profile.Name}”引用的凭据已不存在。");
        if (credential.SecretMissing
            || (string.IsNullOrEmpty(credential.Password) && string.IsNullOrEmpty(credential.PrivateKey)))
        {
            throw new InvalidOperationException($"中转服务器连接“{profile.Name}”的凭据没有保存密码或私钥。");
        }

        var user = credential.Username?.Trim() ?? string.Empty;
        if (!TunnelValidation.IsValidUserName(user))
        {
            throw new InvalidOperationException("中转服务器的用户名为空，或含有隧道服务不支持的字符。");
        }

        var shell = await shells.ConnectAsync(profile, credential, hostKeyPolicy, authPrompt, ct);
        return new Relay(shell, profile, user);
    }

    private static string Brief(RemoteCommandResult result)
    {
        var text = (string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error).Trim();
        return text.Length == 0 ? $"退出码 {result.ExitCode}" : text.Length <= 300 ? text : text[^300..];
    }

    private static TunnelOperationResult Failed(string message) => new(false, message);
}
