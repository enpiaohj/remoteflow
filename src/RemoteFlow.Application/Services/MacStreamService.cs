using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Application.Services;

/// <summary>
/// Mac 高速画面（H.264 轻代理）应用服务：
/// 负责解析 SSH 凭据与跳转主机路由、部署/接入/卸载 Mac 端轻代理，并将认证令牌加密存入平台安全存储（DPAPI）及触发云端 E2EE 同步。
/// </summary>
public sealed class MacStreamService(
    IMacStreamDeployer deployer,
    IMacStreamSecretStore secretStore,
    CredentialService credentials,
    ConnectionService connections,
    SessionRouteResolver routeResolver,
    ISshHostKeyPolicy? hostKeyPolicy,
    ISshInteractiveAuthPrompt? authPrompt,
    ILogger<MacStreamService> logger,
    ISyncChangeTracker? syncTracker = null) : IMacStreamService
{
    private readonly ISyncChangeTracker _sync = syncTracker ?? NoOpSyncChangeTracker.Instance;
    public async Task<MacStreamProbeStatus> ProbeRemoteAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 连接可用于检测或部署 Mac 轻代理。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        await using var route = await routeResolver.CreateAsync(sshProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);
        return await deployer.ProbeAsync(sshProfile, enteredCredential ?? stored!, route, ct).ConfigureAwait(false);
    }

    public async Task<MacStreamDeployResult> DeployForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        int listenPort = 15900,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (vncProfile.Protocol != ProtocolType.Vnc)
            throw new InvalidOperationException("只有 VNC 连接可绑定 Mac 高速画面轻代理。");
        if (sshProfile.Protocol != ProtocolType.Ssh)
            throw new InvalidOperationException("请选择用于连接该 Mac 的 SSH 连接。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        // 若 SSH 连接本身未设置跳转主机、但目标 VNC 连接设置了跳转主机，自动继承 VNC 的跳转路径。
        var routeProfile = sshProfile.Network.JumpConnectionId is not null ? sshProfile : vncProfile;
        await using var route = await routeResolver.CreateAsync(routeProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);

        var result = await deployer.DeployAsync(sshProfile, enteredSshCredential ?? stored!, listenPort, route, ct)
            .ConfigureAwait(false);

        await secretStore.SaveAsync(vncProfile.Id, result.Secret, ct).ConfigureAwait(false);
        await _sync.TrackUpsertAsync(SyncEntityTypes.MacStreamSecret, vncProfile.Id.ToString(), ct).ConfigureAwait(false);

        vncProfile.Vnc.MacStream.Enabled = true;
        vncProfile.Vnc.MacStream.LinkedSshProfileId = sshProfile.Id;
        vncProfile.Vnc.MacStream.StreamPort = result.ListenPort;
        vncProfile.Vnc.MacStream.CertificatePem = result.CertificatePem;
        vncProfile.Vnc.MacStream.TlsFingerprintSha256 = result.TlsFingerprintSha256;
        vncProfile.Vnc.MacStream.AgentVersion = result.AgentVersion;
        vncProfile.UpdatedAt = DateTimeOffset.Now;
        await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);

        logger.LogInformation("已为连接 {ConnectionId} 部署 Mac 高速画面轻代理（TCP {Port}）", vncProfile.Id, result.ListenPort);
        return result;
    }

    public async Task<MacStreamDeployResult> AdoptForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (vncProfile.Protocol != ProtocolType.Vnc)
            throw new InvalidOperationException("只有 VNC 连接可绑定 Mac 高速画面轻代理。");
        if (sshProfile.Protocol != ProtocolType.Ssh)
            throw new InvalidOperationException("请选择用于连接该 Mac 的 SSH 连接。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        var routeProfile = sshProfile.Network.JumpConnectionId is not null ? sshProfile : vncProfile;
        await using var route = await routeResolver.CreateAsync(routeProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);

        var result = await deployer.AdoptAsync(sshProfile, enteredSshCredential ?? stored!, route, ct)
            .ConfigureAwait(false);

        await secretStore.SaveAsync(vncProfile.Id, result.Secret, ct).ConfigureAwait(false);
        await _sync.TrackUpsertAsync(SyncEntityTypes.MacStreamSecret, vncProfile.Id.ToString(), ct).ConfigureAwait(false);

        vncProfile.Vnc.MacStream.Enabled = true;
        vncProfile.Vnc.MacStream.LinkedSshProfileId = sshProfile.Id;
        vncProfile.Vnc.MacStream.StreamPort = result.ListenPort;
        vncProfile.Vnc.MacStream.CertificatePem = result.CertificatePem;
        vncProfile.Vnc.MacStream.TlsFingerprintSha256 = result.TlsFingerprintSha256;
        vncProfile.Vnc.MacStream.AgentVersion = result.AgentVersion;
        vncProfile.UpdatedAt = DateTimeOffset.Now;
        await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);

        logger.LogInformation("已为连接 {ConnectionId} 无损接入现有 Mac 高速画面轻代理（TCP {Port}）", vncProfile.Id, result.ListenPort);
        return result;
    }

    public async Task<MacStreamProbeStatus> RestartForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 连接可用于重启 Mac 轻代理。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        var routeProfile = sshProfile.Network.JumpConnectionId is not null ? sshProfile : vncProfile;
        await using var route = await routeResolver.CreateAsync(routeProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);

        var status = await deployer.RestartAsync(sshProfile, enteredSshCredential ?? stored!, route, ct).ConfigureAwait(false);
        logger.LogInformation("已重启连接 {ConnectionId} 的 Mac 高速画面轻代理", vncProfile.Id);
        return status;
    }

    public async Task UninstallForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);

        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        var routeProfile = sshProfile.Network.JumpConnectionId is not null ? sshProfile : vncProfile;
        await using var route = await routeResolver.CreateAsync(routeProfile, hostKeyPolicy, authPrompt, ct).ConfigureAwait(false);

        await deployer.UninstallAsync(sshProfile, enteredSshCredential ?? stored!, route, ct).ConfigureAwait(false);
        await secretStore.DeleteAsync(vncProfile.Id, ct).ConfigureAwait(false);
        await _sync.TrackDeleteAsync(SyncEntityTypes.MacStreamSecret, vncProfile.Id.ToString(), ct).ConfigureAwait(false);

        vncProfile.Vnc.MacStream.Enabled = false;
        vncProfile.Vnc.MacStream.CertificatePem = string.Empty;
        vncProfile.Vnc.MacStream.TlsFingerprintSha256 = string.Empty;
        vncProfile.Vnc.MacStream.AgentVersion = string.Empty;
        vncProfile.UpdatedAt = DateTimeOffset.Now;
        await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);

        logger.LogInformation("已为连接 {ConnectionId} 卸载 Mac 高速画面轻代理", vncProfile.Id);
    }

    public async Task<bool> HasLocalSecretAsync(Guid connectionId, CancellationToken ct = default)
    {
        var secret = await secretStore.LoadAsync(connectionId, ct).ConfigureAwait(false);
        return secret is not null && !string.IsNullOrWhiteSpace(secret.AuthToken);
    }

    public async Task<bool> TryCopyLocalSecretAsync(
        Guid sourceConnectionId,
        Guid targetConnectionId,
        CancellationToken ct = default)
    {
        var secret = await secretStore.LoadAsync(sourceConnectionId, ct).ConfigureAwait(false);
        if (secret is null || string.IsNullOrWhiteSpace(secret.AuthToken))
            return false;

        await secretStore.SaveAsync(targetConnectionId, secret, ct).ConfigureAwait(false);
        await _sync.TrackUpsertAsync(SyncEntityTypes.MacStreamSecret, targetConnectionId.ToString(), ct).ConfigureAwait(false);
        return true;
    }

    private async Task<ResolvedCredential?> ResolveCredentialAsync(
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential,
        CancellationToken ct)
    {
        if (enteredCredential is not null)
        {
            enteredCredential.ThrowIfDisposed();
            return null;
        }
        if (sshProfile.CredentialId is not { } id)
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        var resolved = await credentials.ResolveAsync(id, ct).ConfigureAwait(false)
            ?? throw ConnectionException.FromCode(ConnectionErrorCode.CredentialMissing);
        resolved.ThrowIfDisposed();
        if (resolved.SecretMissing)
        {
            resolved.Dispose();
            throw ConnectionException.FromCode(ConnectionErrorCode.CredentialSecretMissing);
        }
        return resolved;
    }
}
