using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.P2p;

namespace RemoteFlow.Infrastructure.P2p;

/// <summary>
/// 基于现有 Vault Master Key（<see cref="IVaultSession"/>）的 P2P 信令端到端加解密器：
/// 将 <c>userId</c>、<c>fromDeviceId</c>、<c>targetDeviceId</c>、<c>sessionId</c>、<c>kind</c> 全部绑定至
/// <see cref="PayloadContext"/> 规范化 AAD 与派生密钥中，确保协调服零明文可见且无法跨会话/跨方向重放。
/// </summary>
public static class P2pSignalCipher
{
    public const int SchemaVersion = 1;
    private const string SignalEntityType = "p2p-signal";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static (string NonceBase64, string CiphertextBase64) Encrypt(
        IVaultSession vault,
        Guid userId,
        string appId,
        int keyVersion,
        Guid fromDeviceId,
        Guid targetDeviceId,
        Guid sessionId,
        P2pSignalKind kind,
        P2pSignalPayload payload)
    {
        var context = BuildContext(userId, appId, keyVersion, fromDeviceId, targetDeviceId, sessionId, kind);
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        try
        {
            var enc = vault.Encrypt(context, plain);
            return (Convert.ToBase64String(enc.Nonce), Convert.ToBase64String(enc.Ciphertext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static P2pSignalPayload Decrypt(
        IVaultSession vault,
        Guid userId,
        string appId,
        P2pEncryptedSignal signal)
    {
        var context = BuildContext(
            userId, appId, signal.KeyVersion,
            signal.FromDeviceId, signal.TargetDeviceId, signal.SessionId, signal.Kind);

        var encrypted = new EncryptedPayload(
            Convert.FromBase64String(signal.Ciphertext),
            Convert.FromBase64String(signal.Nonce),
            signal.KeyVersion,
            SchemaVersion);

        var plain = vault.Decrypt(context, encrypted);
        try
        {
            return JsonSerializer.Deserialize<P2pSignalPayload>(plain, JsonOptions)
                ?? throw new JsonException("P2P 信令载荷反序列化为空。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static PayloadContext BuildContext(
        Guid userId,
        string appId,
        int keyVersion,
        Guid fromDeviceId,
        Guid targetDeviceId,
        Guid sessionId,
        P2pSignalKind kind) =>
        new(
            UserId: userId,
            AppId: appId,
            EntityType: SignalEntityType,
            EntityId: $"{fromDeviceId:D}|{targetDeviceId:D}|{sessionId:D}|{kind.ToString().ToLowerInvariant()}",
            SchemaVersion: SchemaVersion,
            KeyVersion: keyVersion);
}
