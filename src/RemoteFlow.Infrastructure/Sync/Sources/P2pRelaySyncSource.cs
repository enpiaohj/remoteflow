using System.Security.Cryptography;
using System.Text.Json;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Infrastructure.Sync.Sources;

/// <summary>
/// p2p-relay 实体的端到端加密同步源：同步用户自有 P2P 中继（BYO Relay）配置与共享密钥。
/// 明文密钥仅在加解密瞬间短暂存在，落地仅存平台安全保险库（DPAPI / Keychain）。
/// </summary>
public sealed class P2pRelaySyncSource(
    AppSettings? settings = null,
    JsonSettingsStore? settingsStore = null,
    IP2pRelaySecretStore? secretStore = null) : ISyncEntitySource
{
    public const string DefaultEntityId = "default";

    public int SchemaVersion => 1;

    public IReadOnlyList<string> EntityTypes => [SyncEntityTypes.P2pRelay];

    public bool Handles(string entityType) => entityType == SyncEntityTypes.P2pRelay;

    private bool IsEnabled => settings is not null && settingsStore is not null && secretStore is not null;

    private bool HasSavedConfig =>
        !string.IsNullOrWhiteSpace(settings!.P2p.Relay.Host)
        && settings.P2p.Relay.Port is >= 1 and <= 65535;

    public async Task<IReadOnlyList<string>> ListEntityIdsAsync(string entityType, CancellationToken ct = default)
    {
        if (!IsEnabled || !HasSavedConfig) return [];
        var secret = await secretStore!.LoadAsync(DefaultEntityId, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(secret) ? [] : [DefaultEntityId];
    }

    public async Task<byte[]?> GetPlaintextAsync(string entityType, string entityId, CancellationToken ct = default)
    {
        if (!IsEnabled || !string.Equals(entityId, DefaultEntityId, StringComparison.Ordinal)) return null;
        if (!HasSavedConfig) return null;
        var secret = await secretStore!.LoadAsync(DefaultEntityId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(secret)) return null;

        return SyncSerializer.Serialize(new SyncedP2pRelayPayload(settings!.P2p.Relay.Clone(), secret), SchemaVersion);
    }

    public async Task ApplyAsync(
        string entityType,
        string entityId,
        byte[]? plaintext,
        bool deleted,
        int schemaVersion,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !string.Equals(entityId, DefaultEntityId, StringComparison.Ordinal)) return;

        if (deleted)
        {
            await secretStore!.DeleteAsync(DefaultEntityId, ct).ConfigureAwait(false);
            settings!.P2p.Relay = new P2pRelayConfig();
            await settingsStore!.SaveAsync(settings, ct).ConfigureAwait(false);
            return;
        }

        if (plaintext is null) return;
        SyncedP2pRelayPayload payload;
        try
        {
            (_, payload) = SyncSerializer.Deserialize<SyncedP2pRelayPayload>(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (payload.Relay is null || string.IsNullOrWhiteSpace(payload.SharedSecret))
            throw new JsonException("p2p-relay payload missing required relay or secret.");

        await secretStore!.SaveAsync(DefaultEntityId, payload.SharedSecret, ct).ConfigureAwait(false);
        settings!.P2p.Relay = payload.Relay.Clone();
        await settingsStore!.SaveAsync(settings, ct).ConfigureAwait(false);
    }

    internal sealed record SyncedP2pRelayPayload(P2pRelayConfig Relay, string SharedSecret);
}
