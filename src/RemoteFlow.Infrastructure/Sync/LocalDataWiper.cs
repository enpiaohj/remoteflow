using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Settings;

namespace RemoteFlow.Infrastructure.Sync;

/// <summary>
/// 「清除本地数据并从云端恢复」的落地：清空本机全部业务数据（连接 / 凭据及 Secret /
/// 分组 / 标签 / 连接历史 / 网络代理节点与密钥）+ 四张同步表，保留云会话与设备身份。
/// 与 <see cref="SqliteSyncStore.ResetAsync"/>（清同步状态、保留本地业务数据）语义相反。
/// 系统分组「未分组」保留（本机概念，不参与同步）；ssh_host_keys 为本地安全数据，不在此清除。
/// </summary>
public sealed class LocalDataWiper(
    RemoteFlowDatabase database,
    ICredentialVault vault,
    ILogger<LocalDataWiper> logger,
    AppSettings? settings = null,
    JsonSettingsStore? settingsStore = null,
    IAccelerationSecretStore? proxySecretStore = null,
    ProxyNodeChangeBus? proxyChangeBus = null,
    IMacStreamSecretStore? macStreamSecretStore = null,
    IP2pRelaySecretStore? p2pRelaySecretStore = null)
{
    /// <summary>
    /// 事务性清空。凭据的 Secret / 私钥先经平台密钥库删除（不写入 SQLite）。
    /// 成功后 sync_state 已清空 → 游标归 0，下一次同步会从云端完整拉取。
    /// </summary>
    public async Task WipeLocalDataForCloudRestoreAsync(CancellationToken ct = default)
    {
        // 先取全部凭据 Secret 引用并删除（ICredentialVault 不参与 SQLite 事务）。
        var (secretRefs, keyRefs) = await CollectCredentialReferencesAsync(ct);
        foreach (var reference in secretRefs.Concat(keyRefs))
        {
            await vault.DeleteSecretAsync(reference, ct);
        }

        // 先清除本机 Mac 高速画面令牌（DPAPI 独立存储）。
        if (macStreamSecretStore is not null)
        {
            foreach (var connId in await CollectConnectionIdsAsync(ct))
            {
                await macStreamSecretStore.DeleteAsync(connId, ct);
            }
        }

        await using var connection = database.OpenConnection();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM connection_tags;
                DELETE FROM connection_history;
                DELETE FROM connections;
                DELETE FROM credentials;
                DELETE FROM tags;
                DELETE FROM connection_groups WHERE is_system = 0;

                DELETE FROM sync_outbox;
                DELETE FROM sync_state;
                DELETE FROM sync_entity_state;
                DELETE FROM sync_conflict;
                """;
            await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }

        // 清除本机网络代理节点与 DPAPI 密钥，以便从云端干净恢复。
        if (settings is not null && settingsStore is not null && proxySecretStore is not null && settings.Acceleration.Nodes.Count > 0)
        {
            foreach (var node in settings.Acceleration.Nodes.ToList())
            {
                await proxySecretStore.DeleteAsync(node.Id, ct);
            }
            settings.Acceleration.Nodes.Clear();
            settings.Acceleration.ActiveNodeId = null;
            await settingsStore.SaveAsync(settings, ct);
            proxyChangeBus?.NotifyChanged();
        }

        // 清除本机 P2P 自有中继配置与安全密钥。
        if (settings is not null && settingsStore is not null && p2pRelaySecretStore is not null)
        {
            await p2pRelaySecretStore.DeleteAsync(Sources.P2pRelaySyncSource.DefaultEntityId, ct);
            if (settings.P2p.Relay.IsConfigured || settings.P2p.Relay.Enabled)
            {
                settings.P2p.Relay = new P2pRelayConfig();
                await settingsStore.SaveAsync(settings, ct);
            }
        }

        logger.LogInformation("已清除本地业务数据与同步状态（{SecretRefs} 个凭据 Secret 已从平台保险库删除）",
            secretRefs.Count + keyRefs.Count);
    }

    private async Task<(IReadOnlyList<string> SecretRefs, IReadOnlyList<string> KeyRefs)> CollectCredentialReferencesAsync(
        CancellationToken ct)
    {
        var secrets = new List<string>();
        var keys = new List<string>();

        await using var connection = database.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secret_reference, key_reference FROM credentials;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0) && !string.IsNullOrEmpty(reader.GetString(0)))
            {
                secrets.Add(reader.GetString(0));
            }

            if (!reader.IsDBNull(1) && !string.IsNullOrEmpty(reader.GetString(1)))
            {
                keys.Add(reader.GetString(1));
            }
        }

        return (secrets, keys);
    }

    private async Task<IReadOnlyList<Guid>> CollectConnectionIdsAsync(CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var connection = database.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM connections;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0) && Guid.TryParse(reader.GetString(0), out var id))
                ids.Add(id);
        }
        return ids;
    }
}
