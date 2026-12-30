using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure.Sync;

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
    ISyncChangeTracker? syncTracker = null,
    AppsCloudClient? cloudClient = null,
    IVaultKeyStore? vaultKeyStore = null,
    IP2pVaultContextProvider? vaultProvider = null,
    AppSettings? settings = null,
    IP2pService? p2pService = null) : IMacStreamService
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
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile: null, ct).ConfigureAwait(false);
        return await deployer.ProbeAsync(sshProfile, enteredCredential ?? stored!, route, ct).ConfigureAwait(false);
    }

    public async Task<MacStreamProbeStatus> ProbeRemoteForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (sshProfile.Protocol != ProtocolType.Ssh)
            throw new InvalidOperationException("只有 SSH 连接可用于检测或部署 Mac 轻代理。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredCredential, ct).ConfigureAwait(false);
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);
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
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);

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
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);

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
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);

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
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);

        await deployer.UninstallAsync(sshProfile, enteredSshCredential ?? stored!, route, ct).ConfigureAwait(false);
        await secretStore.DeleteAsync(vncProfile.Id, ct).ConfigureAwait(false);
        await _sync.TrackDeleteAsync(SyncEntityTypes.MacStreamSecret, vncProfile.Id.ToString(), ct).ConfigureAwait(false);

        vncProfile.Vnc.MacStream.Enabled = false;
        vncProfile.Vnc.MacStream.CertificatePem = string.Empty;
        vncProfile.Vnc.MacStream.TlsFingerprintSha256 = string.Empty;
        vncProfile.Vnc.MacStream.AgentVersion = string.Empty;
        vncProfile.Network.P2pTargetDeviceId = null;
        vncProfile.Network.P2pTargetDeviceName = string.Empty;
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

    public async Task<MacStreamDeviceIdentity> EnableP2pForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        string cloudPassword,
        bool allowVnc = true,
        bool allowSsh = true,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        if (string.IsNullOrWhiteSpace(cloudPassword))
            throw new InvalidOperationException("请先输入云端账号密码以向该 Mac 签发独立设备会话令牌。");
        if (cloudClient is null || vaultKeyStore is null || vaultProvider is null || settings is null)
            throw new InvalidOperationException("当前环境未初始化云端 P2P 服务。");
        if (!vaultProvider.TryGetVaultContext(out var vault) || string.IsNullOrWhiteSpace(settings.CloudEmail) || string.IsNullOrWhiteSpace(settings.CloudBaseUrl))
            throw new InvalidOperationException("启用 Mac P2P 跨网直连前，请先在本机登录云同步账号并解锁保险库。");

        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        var sshCred = enteredSshCredential ?? stored!;
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);

        // 1. 确保 Mac 轻代理已安装/升级到支持原生 P2P + UDP/FEC + 无损补丁的最新版本（保留已有 SSH 跳转证书与令牌）。
        var listenPort = vncProfile.Vnc.MacStream.StreamPort is >= 1024 and <= 65535 ? vncProfile.Vnc.MacStream.StreamPort : 15900;
        var deployRes = await deployer.DeployAsync(sshProfile, sshCred, listenPort, route, ct).ConfigureAwait(false);
        await secretStore.SaveAsync(vncProfile.Id, deployRes.Secret, ct).ConfigureAwait(false);
        await _sync.TrackUpsertAsync(SyncEntityTypes.MacStreamSecret, vncProfile.Id.ToString(), ct).ConfigureAwait(false);
        vncProfile.Vnc.MacStream.Enabled = true;
        vncProfile.Vnc.MacStream.LinkedSshProfileId = sshProfile.Id;
        vncProfile.Vnc.MacStream.StreamPort = deployRes.ListenPort;
        vncProfile.Vnc.MacStream.CertificatePem = deployRes.CertificatePem;
        vncProfile.Vnc.MacStream.TlsFingerprintSha256 = deployRes.TlsFingerprintSha256;
        vncProfile.Vnc.MacStream.AgentVersion = deployRes.AgentVersion;
        vncProfile.UpdatedAt = DateTimeOffset.Now;
        await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);

        // 2. 读取远端 Mac 硬件唯一标识（IOPlatformUUID 派生），为该 Mac 签发独立 AppsCloud 设备令牌。
        var identity = await deployer.ReadDeviceIdentityAsync(sshProfile, sshCred, route, ct).ConfigureAwait(false);
        var remoteSession = await cloudClient.ProvisionRemoteDeviceSessionAsync(
            settings.CloudEmail,
            cloudPassword,
            new CloudDeviceInfo(vault.AppId, identity.ClientDeviceId, identity.HostName, "macos"),
            ct).ConfigureAwait(false);

        // 3. 获取本地已解锁的 32B VMK，通过加密 SSH stdin (umask 077) 写入 Mac 的 mac-p2p.json 并重启轻代理。
        var cachedKey = await vaultKeyStore.GetCachedMasterKeyAsync(ct).ConfigureAwait(false);
        if (cachedKey is null || cachedKey.MasterKey.Length != 32)
            throw new InvalidOperationException("未读取到本地缓存的保险库主密钥，请先在「设置 → 云同步」解锁保险库。");

        string vmkBase64;
        try { vmkBase64 = Convert.ToBase64String(cachedKey.MasterKey); }
        finally { CryptographicOperations.ZeroMemory(cachedKey.MasterKey); }

        var p2pCfg = new MacStreamP2pDeployConfig(
            BaseUrl: settings.CloudBaseUrl,
            UserId: vault.UserId,
            AppId: vault.AppId,
            KeyVersion: vault.KeyVersion,
            ClientDeviceId: identity.ClientDeviceId,
            RefreshToken: remoteSession.RefreshToken,
            VmkBase64: vmkBase64,
            AllowMacStream: true,
            AllowVnc: allowVnc,
            AllowSsh: allowSsh,
            CustomStunServers: string.IsNullOrWhiteSpace(settings.P2p.CustomStunServers) ? null : settings.P2p.CustomStunServers);

        await deployer.ConfigureP2pAsync(sshProfile, sshCred, p2pCfg, route, ct).ConfigureAwait(false);

        // 4. 轮询等待远端 Mac 完成 STUN 探测并上报至协调服；确认上线后直接将 P2P 通道绑定到当前 Mac 托管记录
        // （合并为同一台「托管设备」，自动优选 P2P 打洞并在不可达或离线时无感回落至局域网 / SSH 高速隧道），
        // 同时清理旧版拆出的冗余 127.0.0.1 纯 P2P 副本，杜绝同一台 Mac 出现两次。
        P2pPeerInfo? onlineMac = null;
        if (p2pService is not null)
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                if (attempt > 0) await Task.Delay(1000, ct).ConfigureAwait(false);
                try
                {
                    var peers = await p2pService.GetOnlinePeersAsync(ct).ConfigureAwait(false);
                    onlineMac = peers.FirstOrDefault(p =>
                        string.Equals(p.Platform, "macos", StringComparison.OrdinalIgnoreCase)
                        && (P2pPeerDeduplicator.IsSameDevice(p.DeviceName, p.Platform, identity.HostName, "macos")
                            || P2pPeerDeduplicator.IsSameDevice(p.DeviceName, p.Platform, vncProfile.Name, "macos")
                            || p.Capabilities.Contains(P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase)));
                    if (onlineMac is not null) break;
                }
                catch { }
            }
        }

        if (onlineMac is not null)
        {
            vncProfile.Network.P2pTargetDeviceId = onlineMac.DeviceId;
            vncProfile.Network.P2pTargetDeviceName = onlineMac.DeviceName;
            vncProfile.Vnc.MacStream.Enabled = true;
            vncProfile.UpdatedAt = DateTimeOffset.Now;
            await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);

            // 清理历史上拆出的纯 P2P 127.0.0.1 同设备副本，保持「托管设备」中一台 Mac 只出现一次。
            var all = await connections.GetAllAsync(ct).ConfigureAwait(false);
            foreach (var dup in all)
            {
                if (dup.Id == vncProfile.Id) continue;
                var isSamePeer = dup.Network.P2pTargetDeviceId == onlineMac.DeviceId
                    || (dup.Network.P2pTargetDeviceId is not null
                        && dup.Protocol == ProtocolType.Vnc
                        && P2pPeerDeduplicator.IsSameDevice(dup.Network.P2pTargetDeviceName ?? dup.Name, "macos", onlineMac.DeviceName, "macos"));
                var isStub = string.Equals(dup.Host?.Trim(), "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    && !dup.Vnc.MacStream.IsDeployed;
                if (isSamePeer && isStub)
                {
                    try { await connections.DeleteAsync(dup.Id, ct).ConfigureAwait(false); }
                    catch { }
                }
            }
        }

        var finalCode = onlineMac is not null
            ? HardwareDeviceIdentity.FormatDeviceCode(onlineMac.DeviceId)
            : identity.DeviceCode;
        var enriched = identity with
        {
            DeviceCode = finalCode,
            ServerDeviceId = onlineMac?.DeviceId,
            VerifiedOnline = onlineMac is not null,
        };
        logger.LogInformation("已为远端 Mac {Host} 合并开启 P2P 跨网通道（识别码 {Code}，已验证上线={Online}，保留 SSH 隧道自动回退）",
            enriched.HostName, enriched.DeviceCode, enriched.VerifiedOnline);
        return enriched;
    }

    public async Task DisableP2pForVncAsync(
        ConnectionProfile vncProfile,
        ConnectionProfile sshProfile,
        ResolvedCredential? enteredSshCredential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vncProfile);
        ArgumentNullException.ThrowIfNull(sshProfile);
        using var stored = await ResolveCredentialAsync(sshProfile, enteredSshCredential, ct).ConfigureAwait(false);
        await using var route = await CreateSshManagementRouteAsync(sshProfile, vncProfile, ct).ConfigureAwait(false);
        await deployer.ConfigureP2pAsync(sshProfile, enteredSshCredential ?? stored!, config: null, route, ct).ConfigureAwait(false);

        if (vncProfile.Network.P2pTargetDeviceId is not null)
        {
            vncProfile.Network.P2pTargetDeviceId = null;
            vncProfile.Network.P2pTargetDeviceName = string.Empty;
            vncProfile.UpdatedAt = DateTimeOffset.Now;
            await connections.UpdateAsync(vncProfile, ct).ConfigureAwait(false);
        }

        logger.LogInformation("已关闭并清理远端 Mac 连接 {ConnectionId} 的 P2P 跨网通道（保留局域网 / SSH 高速隧道）", vncProfile.Id);
    }

    /// <summary>
    /// 为 Mac 轻代理 SSH 控制面解析纯经典路由（绝不被 VNC 侧的 P2P 目标劫持，避免 P2P 离线/打洞超时导致无法 SSH 重启或卸载）。
    /// </summary>
    private Task<ISessionRoute?> CreateSshManagementRouteAsync(
        ConnectionProfile sshProfile,
        ConnectionProfile? vncProfile,
        CancellationToken ct)
    {
        var routeProfile = sshProfile.Network.JumpConnectionId is not null
            ? sshProfile
            : (vncProfile?.Network.JumpConnectionId is not null ? vncProfile : sshProfile);
        return routeResolver.CreateAsync(routeProfile, hostKeyPolicy, authPrompt, ct, SessionKind.MacStreamTunnel);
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
