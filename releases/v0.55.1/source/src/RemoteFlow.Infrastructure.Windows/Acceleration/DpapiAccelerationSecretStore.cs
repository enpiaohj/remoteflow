using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>使用 Windows DPAPI（CurrentUser）安全持久化加速节点密码与混淆密钥，不写入明文设置或日志。</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiAccelerationSecretStore : IAccelerationSecretStore
{
    private static readonly byte[] Entropy = "RemoteFlow.Acceleration.Secrets.v1"u8.ToArray();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;

    public DpapiAccelerationSecretStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteFlow", "acceleration-secrets.dat"))
    {
    }

    internal DpapiAccelerationSecretStore(string path) => _path = path;

    public async Task SaveAsync(Guid nodeId, AccelerationSecret secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (nodeId == Guid.Empty) throw new ArgumentException("节点 Id 无效。", nameof(nodeId));
        if (string.IsNullOrEmpty(secret.Password)) throw new ArgumentException("认证密码不能为空。", nameof(secret));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            map[nodeId] = new StoredEntry(secret.Password, secret.ObfsPassword);
            await SaveAllLockedAsync(map, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<AccelerationSecret?> LoadAsync(Guid nodeId, CancellationToken ct = default)
    {
        if (nodeId == Guid.Empty) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            return map.TryGetValue(nodeId, out var entry)
                ? new AccelerationSecret(entry.Password, entry.ObfsPassword)
                : null;
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(Guid nodeId, CancellationToken ct = default)
    {
        if (nodeId == Guid.Empty) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            if (!map.Remove(nodeId)) return;
            if (map.Count == 0 && File.Exists(_path))
            {
                File.Delete(_path);
                return;
            }
            await SaveAllLockedAsync(map, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<Dictionary<Guid, StoredEntry>> LoadAllLockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return [];
        var cipher = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
        if (cipher.Length == 0) return [];
        var plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, StoredEntry>>(plain) ?? [];
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task SaveAllLockedAsync(Dictionary<Guid, StoredEntry> map, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(map);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }

        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, cipher, ct).ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 清理临时文件失败不覆盖主异常 */ }
            }
        }
    }

    private sealed record StoredEntry(string Password, string? ObfsPassword);
}
