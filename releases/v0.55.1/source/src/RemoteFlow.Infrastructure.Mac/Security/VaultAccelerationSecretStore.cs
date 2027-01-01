using System.Text.Json;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Security;

/// <summary>
/// 基于 macOS Keychain（<see cref="ICredentialVault"/>）的加速节点密钥存储。
/// </summary>
public sealed class VaultAccelerationSecretStore(ICredentialVault vault) : IAccelerationSecretStore
{
    private static string KeyFor(Guid nodeId) => $"accel:secret:{nodeId:N}";

    public Task SaveAsync(Guid nodeId, AccelerationSecret secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var json = JsonSerializer.Serialize(secret);
        return vault.StoreSecretAsync(KeyFor(nodeId), json, ct);
    }

    public async Task<AccelerationSecret?> LoadAsync(Guid nodeId, CancellationToken ct = default)
    {
        var raw = await vault.RetrieveSecretAsync(KeyFor(nodeId), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AccelerationSecret>(raw);
        }
        catch
        {
            return null;
        }
    }

    public Task DeleteAsync(Guid nodeId, CancellationToken ct = default)
        => vault.DeleteSecretAsync(KeyFor(nodeId), ct);
}
