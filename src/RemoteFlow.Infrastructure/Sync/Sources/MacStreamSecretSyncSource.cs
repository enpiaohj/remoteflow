using System.Security.Cryptography;
using System.Text.Json;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Infrastructure.Sync.Sources;

/// <summary>
/// macstream-secret 实体的端到端加密同步源：同步 VNC 连接关联的 Mac 轻代理认证令牌（EntityId = Connection.Id）。
/// <para>
/// 明文令牌仅在 <see cref="GetPlaintextAsync"/> / <see cref="ApplyAsync"/> 内短暂存在，
/// 上传前由 SyncCoordinator 使用 Vault Master Key 端到端加密，落地时仅存入平台安全存储
/// （<see cref="IMacStreamSecretStore"/> / Windows DPAPI），绝不写入 SQLite 或日志文件。
/// 未注册安全存储的平台自动跳过，不影响其他实体同步。
/// </para>
/// </summary>
public sealed class MacStreamSecretSyncSource(
    IConnectionRepository connections,
    IMacStreamSecretStore? secretStore = null) : ISyncEntitySource
{
    public int SchemaVersion => 1;

    public IReadOnlyList<string> EntityTypes => [SyncEntityTypes.MacStreamSecret];

    public bool Handles(string entityType) => entityType == SyncEntityTypes.MacStreamSecret;

    public async Task<IReadOnlyList<string>> ListEntityIdsAsync(string entityType, CancellationToken ct = default)
    {
        if (secretStore is null) return [];
        var all = await connections.GetAllAsync(ct).ConfigureAwait(false);
        var ids = new List<string>();
        foreach (var profile in all)
        {
            if (profile.Protocol != ProtocolType.Vnc || profile.Vmware.Enabled || !profile.Vnc.MacStream.IsDeployed)
                continue;
            var secret = await secretStore.LoadAsync(profile.Id, ct).ConfigureAwait(false);
            if (secret is not null && !string.IsNullOrWhiteSpace(secret.AuthToken))
                ids.Add(profile.Id.ToString());
        }
        return ids;
    }

    public async Task<byte[]?> GetPlaintextAsync(string entityType, string entityId, CancellationToken ct = default)
    {
        if (secretStore is null || !Guid.TryParse(entityId, out var id)) return null;
        var secret = await secretStore.LoadAsync(id, ct).ConfigureAwait(false);
        if (secret is null || string.IsNullOrWhiteSpace(secret.AuthToken)) return null;

        return SyncSerializer.Serialize(new SyncedMacStreamSecretPayload(secret.AuthToken), SchemaVersion);
    }

    public async Task ApplyAsync(
        string entityType,
        string entityId,
        byte[]? plaintext,
        bool deleted,
        int schemaVersion,
        CancellationToken ct = default)
    {
        if (secretStore is null || !Guid.TryParse(entityId, out var id)) return;

        if (deleted)
        {
            await secretStore.DeleteAsync(id, ct).ConfigureAwait(false);
            return;
        }

        if (plaintext is null) return;
        SyncedMacStreamSecretPayload payload;
        try
        {
            (_, payload) = SyncSerializer.Deserialize<SyncedMacStreamSecretPayload>(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (string.IsNullOrWhiteSpace(payload.AuthToken))
            throw new JsonException("macstream-secret payload missing required authToken.");

        await secretStore.SaveAsync(id, new MacStreamSecret(payload.AuthToken), ct).ConfigureAwait(false);
    }

    internal sealed record SyncedMacStreamSecretPayload(string AuthToken);
}
