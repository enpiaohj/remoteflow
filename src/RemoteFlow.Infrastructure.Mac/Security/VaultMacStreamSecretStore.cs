using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.MacStream;

namespace RemoteFlow.Infrastructure.Mac.Security;

/// <summary>
/// 基于 macOS Keychain（<see cref="ICredentialVault"/>）的 Mac 高速画面轻代理认证令牌存储。
/// 密钥绝不写入 SQLite、settings.json 或日志。
/// </summary>
public sealed class VaultMacStreamSecretStore(ICredentialVault vault) : IMacStreamSecretStore
{
    private static string KeyFor(Guid connectionId) => $"macstream:token:{connectionId:N}";

    public Task SaveAsync(Guid connectionId, MacStreamSecret secret, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(secret.AuthToken))
        {
            throw new ArgumentException("Mac 轻代理认证令牌不能为空。", nameof(secret));
        }

        return vault.StoreSecretAsync(KeyFor(connectionId), secret.AuthToken, ct);
    }

    public async Task<MacStreamSecret?> LoadAsync(Guid connectionId, CancellationToken ct = default)
    {
        var token = await vault.RetrieveSecretAsync(KeyFor(connectionId), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(token) ? null : new MacStreamSecret(token);
    }

    public Task DeleteAsync(Guid connectionId, CancellationToken ct = default)
        => vault.DeleteSecretAsync(KeyFor(connectionId), ct);
}
