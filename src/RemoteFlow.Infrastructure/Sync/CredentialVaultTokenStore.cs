using System.Text.Json;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Cloud;

namespace RemoteFlow.Infrastructure.Sync;

/// <summary><see cref="ICloudTokenStore"/> 把整个 <see cref="CloudSession"/> 序列化后经保险库保护落盘。</summary>
public sealed class CredentialVaultTokenStore(ICredentialVault vault) : ICloudTokenStore
{
    private const string Reference = "cloud:session";

    /// <summary>每次登录或 RefreshToken 轮换后触发（供 Windows 常驻被控服务同步最新刷新令牌）。</summary>
    public event Action<CloudSession>? SessionUpdated;

    /// <summary>退出登录清除本地会话时触发。</summary>
    public event Action? SessionCleared;

    public async Task<CloudSession?> GetAsync(CancellationToken ct = default)
    {
        var json = await vault.RetrieveSecretAsync(Reference, ct);
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CloudSession>(json);
    }

    public async Task SetAsync(CloudSession session, CancellationToken ct = default)
    {
        await vault.StoreSecretAsync(Reference, JsonSerializer.Serialize(session), ct);
        SessionUpdated?.Invoke(session);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await vault.DeleteSecretAsync(Reference, ct);
        SessionCleared?.Invoke();
    }
}
