using System.Security.Cryptography;
using System.Text.Json;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Infrastructure.Sync.Sources;

/// <summary>
/// proxy-node 实体的端到端加密同步源：同步网络代理节点元数据与密钥。
/// <para>
/// 明文密钥仅在 <see cref="GetPlaintextAsync"/> / <see cref="ApplyAsync"/> 内短暂存在，
/// 上传前由 SyncCoordinator 使用 Vault Master Key 端到端加密，落地时密钥仅存入平台安全存储
/// （<see cref="IAccelerationSecretStore"/> / DPAPI），绝不写入 settings.json 或 SQLite。
/// 未注册安全存储的平台（如尚未实现代理的 macOS）自动跳过，不影响其他实体同步。
/// </para>
/// </summary>
public sealed class ProxyNodeSyncSource(
    AppSettings? settings = null,
    JsonSettingsStore? settingsStore = null,
    IAccelerationSecretStore? secretStore = null,
    ProxyNodeChangeBus? changeBus = null) : ISyncEntitySource
{
    public int SchemaVersion => 1;

    public IReadOnlyList<string> EntityTypes => [SyncEntityTypes.ProxyNode];

    public bool Handles(string entityType) => entityType == SyncEntityTypes.ProxyNode;

    private bool IsEnabled => settings is not null && settingsStore is not null && secretStore is not null;

    public Task<IReadOnlyList<string>> ListEntityIdsAsync(string entityType, CancellationToken ct = default)
    {
        if (!IsEnabled) return Task.FromResult<IReadOnlyList<string>>([]);
        IReadOnlyList<string> ids = [.. settings!.Acceleration.Nodes.Select(n => n.Id.ToString())];
        return Task.FromResult(ids);
    }

    public async Task<byte[]?> GetPlaintextAsync(string entityType, string entityId, CancellationToken ct = default)
    {
        if (!IsEnabled || !Guid.TryParse(entityId, out var id)) return null;
        var node = settings!.Acceleration.Nodes.FirstOrDefault(n => n.Id == id);
        if (node is null) return null;

        var secret = await secretStore!.LoadAsync(id, ct).ConfigureAwait(false);
        if (secret is null || string.IsNullOrWhiteSpace(secret.Password)) return null;

        return SyncSerializer.Serialize(new SyncedProxyNodePayload(
            node.Clone(),
            secret.Password,
            secret.ObfsPassword), SchemaVersion);
    }

    public async Task ApplyAsync(
        string entityType,
        string entityId,
        byte[]? plaintext,
        bool deleted,
        int schemaVersion,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !Guid.TryParse(entityId, out var id)) return;

        if (deleted)
        {
            await secretStore!.DeleteAsync(id, ct).ConfigureAwait(false);
            var removed = settings!.Acceleration.Nodes.RemoveAll(n => n.Id == id);
            if (settings.Acceleration.ActiveNodeId == id)
                settings.Acceleration.ActiveNodeId = settings.Acceleration.Nodes.FirstOrDefault()?.Id;
            if (removed > 0)
            {
                await settingsStore!.SaveAsync(settings, ct).ConfigureAwait(false);
                changeBus?.NotifyChanged();
            }
            return;
        }

        if (plaintext is null) return;
        SyncedProxyNodePayload payload;
        try
        {
            (_, payload) = SyncSerializer.Deserialize<SyncedProxyNodePayload>(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (payload.Node is null || string.IsNullOrWhiteSpace(payload.Password))
            throw new JsonException("proxy-node payload missing required node or password.");

        var incoming = payload.Node.Clone();
        incoming.Id = id;

        var nodes = settings!.Acceleration.Nodes;
        var existingIndex = nodes.FindIndex(n => n.Id == id);
        if (existingIndex < 0 && incoming.LinkedSshProfileId is { } incomingSshId)
        {
            // 防护：本机已作为管理员持有该 SSH 服务器的节点时，绝不被另一台普通设备同步上来的非管理员节点覆盖降权。
            var existingLocalAdmin = nodes.FirstOrDefault(n =>
                n.LinkedSshProfileId == incomingSshId && n.Id != id && n.IsAdmin == true);
            if (existingLocalAdmin is not null && incoming.IsAdmin == false)
                return;
        }

        await secretStore!.SaveAsync(id, new AccelerationSecret(payload.Password, payload.ObfsPassword), ct)
            .ConfigureAwait(false);

        if (existingIndex >= 0)
        {
            nodes[existingIndex] = incoming;
        }
        else
        {
            // 若同 SSH 服务器在本机已有未同步的旧节点，替换之以避免同服务器出现两个重复项。
            if (incoming.LinkedSshProfileId is { } sshId)
            {
                var dupIds = nodes.Where(n => n.LinkedSshProfileId == sshId && n.Id != id).Select(n => n.Id).ToList();
                foreach (var dupId in dupIds)
                {
                    await secretStore.DeleteAsync(dupId, ct).ConfigureAwait(false);
                    nodes.RemoveAll(n => n.Id == dupId);
                }
            }
            nodes.Add(incoming);
        }

        settings.Acceleration.ActiveNodeId ??= id;
        await settingsStore!.SaveAsync(settings, ct).ConfigureAwait(false);
        changeBus?.NotifyChanged();
    }

    internal sealed record SyncedProxyNodePayload(
        AccelerationNode Node,
        string Password,
        string? ObfsPassword);
}
