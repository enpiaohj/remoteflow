using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.Infrastructure.P2p;

/// <summary>
/// 基于平台安全保险库（Windows DPAPI / macOS Keychain）的 P2P 自有中继共享密钥存储，
/// 密钥绝不写入 settings.json、SQLite 或日志。
/// </summary>
public sealed class VaultP2pRelaySecretStore(ICredentialVault vault) : IP2pRelaySecretStore
{
    private static string KeyFor(string relayKey) =>
        $"p2p:relay:{(string.IsNullOrWhiteSpace(relayKey) ? "default" : relayKey.Trim())}";

    public Task SaveAsync(string relayKey, string secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(secret))
            throw new ArgumentException("中继共享密钥不能为空。", nameof(secret));
        return vault.StoreSecretAsync(KeyFor(relayKey), secret, ct);
    }

    public Task<string?> LoadAsync(string relayKey, CancellationToken ct = default) =>
        vault.RetrieveSecretAsync(KeyFor(relayKey), ct);

    public Task DeleteAsync(string relayKey, CancellationToken ct = default) =>
        vault.DeleteSecretAsync(KeyFor(relayKey), ct);
}
