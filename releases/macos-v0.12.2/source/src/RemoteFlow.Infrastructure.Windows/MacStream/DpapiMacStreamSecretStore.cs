using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using RemoteFlow.Core.MacStream;

namespace RemoteFlow.Infrastructure.MacStream;

/// <summary>使用 Windows DPAPI（CurrentUser）安全持久化 Mac 高速画面认证令牌，不写入连接库或日志。</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiMacStreamSecretStore : IMacStreamSecretStore
{
    private static readonly byte[] Entropy = "RemoteFlow.MacStream.Secrets.v1"u8.ToArray();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;

    public DpapiMacStreamSecretStore()
        : this(ResolveDefaultPath())
    {
    }

    internal DpapiMacStreamSecretStore(string path) => _path = path;

    private static string ResolveDefaultPath()
    {
        var overrideDir = Environment.GetEnvironmentVariable("REMOTEFLOW_DATA_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteFlow");
        return Path.Combine(baseDir, "macstream-secrets.dat");
    }

    public async Task SaveAsync(Guid connectionId, MacStreamSecret secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (connectionId == Guid.Empty) throw new ArgumentException("连接 Id 无效。", nameof(connectionId));
        if (string.IsNullOrEmpty(secret.AuthToken)) throw new ArgumentException("认证令牌不能为空。", nameof(secret));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            map[connectionId] = secret.AuthToken;
            await SaveAllLockedAsync(map, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<MacStreamSecret?> LoadAsync(Guid connectionId, CancellationToken ct = default)
    {
        if (connectionId == Guid.Empty) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            return map.TryGetValue(connectionId, out var token) && !string.IsNullOrEmpty(token)
                ? new MacStreamSecret(token)
                : null;
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(Guid connectionId, CancellationToken ct = default)
    {
        if (connectionId == Guid.Empty) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = await LoadAllLockedAsync(ct).ConfigureAwait(false);
            if (!map.Remove(connectionId)) return;
            if (map.Count == 0 && File.Exists(_path))
            {
                File.Delete(_path);
                return;
            }
            await SaveAllLockedAsync(map, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<Dictionary<Guid, string>> LoadAllLockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return [];
        var cipher = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
        if (cipher.Length == 0) return [];
        var plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, string>>(plain) ?? [];
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task SaveAllLockedAsync(Dictionary<Guid, string> map, CancellationToken ct)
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
                try { File.Delete(temp); } catch { }
            }
        }
    }
}
