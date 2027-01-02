using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Mac.Interop;

namespace RemoteFlow.Infrastructure.Security;

/// <summary>
/// 基于 macOS Keychain Services 的凭据保险库。Windows 侧 <c>DpapiCredentialVault</c> 的对等实现。
/// <para>
/// <b>存储模型：</b>
/// <code>
/// SQLite   →  Credential 元数据 + SecretReference（仅引用键）
///                     │
///                     ▼
/// Keychain →  kSecClassGenericPassword 条目
///             service = "RemoteFlow"，account = 引用键，data = Secret 明文字节
/// </code>
/// Secret 由系统钥匙串持有并受用户登录态保护，与业务数据分离。
/// 因此把 <c>remoteflow.db</c> 复制走得不到任何密码。
/// </para>
/// <para>
/// <b>与 DPAPI 版的差异：</b>Windows 版把全部密文集中写在 <c>vault.dat</c> 一个文件里，
/// 每次读写都要整文件读改写（故需信号量串行化）；本实现每个 Secret 独立成条目，
/// 天然无文件损坏风险、无并发读改写竞争，也不需要 <c>vault.dat</c>。
/// 迁移路径不受影响：跨平台迁移走 <c>.rfbackup</c>（口令派生 + AES-GCM，与平台无关）。
/// </para>
/// <para>
/// <b>本类是 macOS 侧唯一接触明文 Secret 的组件</b>，任何方法都不得把 Secret 写入日志。
/// </para>
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class KeychainCredentialVault : ICredentialVault
{
    /// <summary>钥匙串条目的 service 字段。同一 service 下按 account（引用键）区分条目。</summary>
    private const string ServiceName = "RemoteFlow";

    private readonly ILogger<KeychainCredentialVault> _logger;
    private readonly string _service;
    private readonly bool _useFileVault;
    private readonly string _vaultPath;
    private readonly string _keyPath;
    private readonly object _gate = new();
    private Dictionary<string, string>? _cache;

    /// <param name="logger">日志器。实现保证不向其写入任何 Secret。</param>
    /// <param name="serviceName">
    /// 钥匙串 service 名。默认使用本地 AES-256-GCM 加密保险库文件（0600 权限，免除系统钥匙串反复弹窗）；
    /// 测试传入独立值时仍走 Keychain Services 路径。
    /// </param>
    public KeychainCredentialVault(ILogger<KeychainCredentialVault> logger, string? serviceName = null)
    {
        _logger = logger;
        _service = string.IsNullOrWhiteSpace(serviceName) ? ServiceName : serviceName;
        _useFileVault = string.IsNullOrWhiteSpace(serviceName);

        var dataDir = Environment.GetEnvironmentVariable("REMOTEFLOW_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dataDir = Path.Combine(home, "Library", "Application Support", "RemoteFlow");
        }

        _vaultPath = Path.Combine(dataDir, "vault.mac.enc");
        _keyPath = Path.Combine(dataDir, "vault.mac.key");
    }

    /// <summary>生成一个新的引用键。使用 GUID，避免从键名反推凭据用途。</summary>
    public static string CreateReference(string purpose) => $"{purpose}:{Guid.NewGuid():N}";

    public Task<string> StoreSecretAsync(string reference, string secret, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(reference);

        if (_useFileVault)
        {
            lock (_gate)
            {
                var current = LoadFileVaultLocked();
                var next = new Dictionary<string, string>(current, StringComparer.Ordinal)
                {
                    [reference] = secret
                };
                SaveFileVaultLocked(next);
                _cache = next;
            }
            _logger.LogInformation("已保存凭据 Secret 至本地加密保险库，引用键 {Reference}", reference);
            return Task.FromResult(reference);
        }

        var secretBytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            var status = Update(reference, secretBytes);

            if (status == SecurityFramework.ErrSecItemNotFound)
            {
                status = Add(reference, secretBytes);
            }

            if (status != SecurityFramework.ErrSecSuccess)
            {
                throw new InvalidOperationException(
                    $"无法写入钥匙串条目：{SecurityFramework.DescribeStatus(status)}");
            }

            _logger.LogInformation("已保存凭据 Secret 至钥匙串，引用键 {Reference}", reference);
            return Task.FromResult(reference);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public Task<string?> RetrieveSecretAsync(string reference, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(reference))
        {
            return Task.FromResult<string?>(null);
        }

        if (_useFileVault)
        {
            lock (_gate)
            {
                var map = LoadFileVaultLocked();
                return Task.FromResult(map.TryGetValue(reference, out var val) ? val : null);
            }
        }

        byte[]? data = null;
        try
        {
            var status = CopyMatching(reference, out data);

            if (status == SecurityFramework.ErrSecItemNotFound)
            {
                return Task.FromResult<string?>(null);
            }

            if (status != SecurityFramework.ErrSecSuccess)
            {
                _logger.LogError(
                    "无法读取引用键 {Reference} 对应的 Secret：{Reason}",
                    reference, SecurityFramework.DescribeStatus(status));
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult<string?>(data is null ? null : Encoding.UTF8.GetString(data));
        }
        finally
        {
            if (data is not null)
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
    }

    public Task DeleteSecretAsync(string reference, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(reference))
        {
            return Task.CompletedTask;
        }

        if (_useFileVault)
        {
            bool removed;
            lock (_gate)
            {
                var current = LoadFileVaultLocked();
                if (!current.ContainsKey(reference))
                {
                    removed = false;
                }
                else
                {
                    var next = new Dictionary<string, string>(current, StringComparer.Ordinal);
                    removed = next.Remove(reference);
                    if (removed)
                    {
                        SaveFileVaultLocked(next);
                        _cache = next;
                    }
                }
            }
            if (removed)
            {
                _logger.LogInformation("已从本地加密保险库删除凭据 Secret，引用键 {Reference}", reference);
            }
            return Task.CompletedTask;
        }

        var status = Delete(reference);

        if (status == SecurityFramework.ErrSecSuccess)
        {
            _logger.LogInformation("已从钥匙串删除凭据 Secret，引用键 {Reference}", reference);
        }
        else if (status != SecurityFramework.ErrSecItemNotFound)
        {
            _logger.LogWarning(
                "删除引用键 {Reference} 对应的 Secret 失败：{Reason}",
                reference, SecurityFramework.DescribeStatus(status));
        }
        return Task.CompletedTask;
    }

    private byte[] GetOrCreateMasterKeyLocked()
    {
        var dir = Path.GetDirectoryName(_keyPath)!;
        Directory.CreateDirectory(dir);
        if (File.Exists(_keyPath))
        {
            var raw = File.ReadAllBytes(_keyPath);
            if (raw.Length == 32) return raw;
            if (File.Exists(_vaultPath))
            {
                throw new InvalidOperationException("本地保险库密钥文件长度异常，已中止覆写以保护既有凭据。");
            }
        }

        var key = RandomNumberGenerator.GetBytes(32);
        WritePrivateAtomic(_keyPath, key);
        return key;
    }

    private Dictionary<string, string> LoadFileVaultLocked()
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_vaultPath))
        {
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            return _cache;
        }

        try
        {
            var blob = File.ReadAllBytes(_vaultPath);
            if (blob.Length < 28)
            {
                BackupCorruptVaultFileLocked();
                _cache = new Dictionary<string, string>(StringComparer.Ordinal);
                return _cache;
            }

            var key = GetOrCreateMasterKeyLocked();
            var plain = new byte[blob.Length - 28];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain);
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
                _cache = dict is not null
                    ? new Dictionary<string, string>(dict, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                return _cache;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex)
        {
            // 先备份损坏或暂无法解密的原文件，防止后续写入直接覆盖并永久抹除历史凭据。
            BackupCorruptVaultFileLocked();
            _logger.LogError(ex, "读取本地加密保险库失败，已备份原文件并回退为空缓存");
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            return _cache;
        }
    }

    private void BackupCorruptVaultFileLocked()
    {
        try
        {
            if (!File.Exists(_vaultPath)) return;
            var backup = $"{_vaultPath}.corrupt.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            File.Copy(_vaultPath, backup, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // 备份尽力而为，不阻断恢复流程。
        }
    }

    private void SaveFileVaultLocked(Dictionary<string, string> map)
    {
        var dir = Path.GetDirectoryName(_vaultPath)!;
        Directory.CreateDirectory(dir);
        var key = GetOrCreateMasterKeyLocked();
        var plain = JsonSerializer.SerializeToUtf8Bytes(map);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag);
            var blob = new byte[28 + cipher.Length];
            Buffer.BlockCopy(nonce, 0, blob, 0, 12);
            Buffer.BlockCopy(tag, 0, blob, 12, 16);
            Buffer.BlockCopy(cipher, 0, blob, 28, cipher.Length);
            WritePrivateAtomic(_vaultPath, blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void WritePrivateAtomic(string destinationPath, byte[] bytes)
    {
        var tmp = destinationPath + ".tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var fs = new FileStream(tmp, options))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tmp, destinationPath, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destinationPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public async Task<ResolvedCredential> ResolveAsync(Credential credential, CancellationToken ct = default)
    {
        string? password = null;
        string? privateKey = null;

        if (!string.IsNullOrEmpty(credential.SecretReference))
        {
            password = await RetrieveSecretAsync(credential.SecretReference, ct);
        }

        if (!string.IsNullOrEmpty(credential.KeyReference))
        {
            privateKey = await RetrieveSecretAsync(credential.KeyReference, ct);
        }

        // 「记录里声明有、钥匙串里取不到」= 条目丢失（多半被手动删除）。
        // 这里只如实标记，是否要中止连接由调用方（SessionManager）决定。
        var secretMissing =
            (!string.IsNullOrEmpty(credential.SecretReference) && password is null)
            || (!string.IsNullOrEmpty(credential.KeyReference) && privateKey is null);

        if (secretMissing)
        {
            _logger.LogWarning(
                "凭据 {CredentialId} 声明的密钥在钥匙串中不存在，连接将被中止并提示用户重新填写",
                credential.Id);
        }

        return new ResolvedCredential
        {
            Type = credential.Type,
            Username = credential.Username,
            Domain = credential.Domain,
            Password = password,
            PrivateKey = privateKey,
            SecretMissing = secretMissing,
        };
    }

    // ── Keychain 原语 ─────────────────────────────────────────────

    /// <summary>
    /// 构造定位单个条目的查询字典：class = GenericPassword，service + account 唯一确定一条。
    /// </summary>
    private CoreFoundation.CFObject CreateQuery(
        CoreFoundation.CFObject service,
        CoreFoundation.CFObject account)
        => CoreFoundation.CreateDictionary(
            [SecurityFramework.SecClass, SecurityFramework.SecAttrService, SecurityFramework.SecAttrAccount],
            [SecurityFramework.SecClassGenericPassword, service.Handle, account.Handle]);

    private int Add(string reference, byte[] secretBytes)
    {
        using var service = CoreFoundation.CreateString(_service);
        using var account = CoreFoundation.CreateString(reference);
        using var data = CoreFoundation.CreateData(secretBytes);

        // kSecAttrAccessibleAfterFirstUnlock：登录后即可访问，避免后台重连时因
        // 钥匙串未解锁而失败；同时不降级到「始终可访问」这种更弱的等级。
        //
        // kSecAttrAccess：ACL 设为「只信任本应用」（SecAccessCreate 的 trustedlist 传 NULL
        // 就是这个语义——**不是**放开信任，早期注释在这点上写反了）。这正是我们要的安全模型：
        // 除 RemoteFlow 外任何程序读取都需用户确认。
        //
        // 前提是**应用有稳定的签名身份**：ACL 比对的是 designated requirement，
        // ad-hoc 签名的 DR 含 cdhash，每次重新编译都变 → 旧授权全部作废 → 逐条弹系统密码框。
        // 因此开发机也必须配固定证书签名（见 RemoteFlow.App.Mac.csproj 的 CodesignKey 段）。
        var access = SecurityFramework.CreateAppOnlyAccess(_service);
        try
        {
            List<nint> keys =
            [
                SecurityFramework.SecClass,
                SecurityFramework.SecAttrService,
                SecurityFramework.SecAttrAccount,
                SecurityFramework.SecValueData,
                SecurityFramework.SecAttrAccessible,
            ];
            List<nint> values =
            [
                SecurityFramework.SecClassGenericPassword,
                service.Handle,
                account.Handle,
                data.Handle,
                SecurityFramework.SecAttrAccessibleAfterFirstUnlock,
            ];
            if (access != nint.Zero)
            {
                keys.Add(SecurityFramework.SecAttrAccess);
                values.Add(access);
            }

            using var attributes = CoreFoundation.CreateDictionary([.. keys], [.. values]);
            return SecurityFramework.SecItemAdd(attributes.Handle, nint.Zero);
        }
        finally
        {
            if (access != nint.Zero)
            {
                CoreFoundation.CFRelease(access);
            }
        }
    }

    private int Update(string reference, byte[] secretBytes)
    {
        using var service = CoreFoundation.CreateString(_service);
        using var account = CoreFoundation.CreateString(reference);
        using var query = CreateQuery(service, account);
        using var data = CoreFoundation.CreateData(secretBytes);

        using var changes = CoreFoundation.CreateDictionary(
            [SecurityFramework.SecValueData],
            [data.Handle]);

        return SecurityFramework.SecItemUpdate(query.Handle, changes.Handle);
    }

    private int CopyMatching(string reference, out byte[]? secretBytes)
    {
        secretBytes = null;

        using var service = CoreFoundation.CreateString(_service);
        using var account = CoreFoundation.CreateString(reference);

        using var query = CoreFoundation.CreateDictionary(
            [
                SecurityFramework.SecClass,
                SecurityFramework.SecAttrService,
                SecurityFramework.SecAttrAccount,
                SecurityFramework.SecReturnData,
                SecurityFramework.SecMatchLimit,
            ],
            [
                SecurityFramework.SecClassGenericPassword,
                service.Handle,
                account.Handle,
                SecurityFramework.CFBooleanTrue,
                SecurityFramework.SecMatchLimitOne,
            ]);

        var status = SecurityFramework.SecItemCopyMatching(query.Handle, out var result);

        if (status == SecurityFramework.ErrSecSuccess && result != nint.Zero)
        {
            // SecItemCopyMatching 遵循 Create Rule，返回的 CFData 由调用方释放。
            using var data = new CoreFoundation.CFObject(result);
            secretBytes = CoreFoundation.ReadData(result);
        }

        return status;
    }

    private int Delete(string reference)
    {
        using var service = CoreFoundation.CreateString(_service);
        using var account = CoreFoundation.CreateString(reference);
        using var query = CreateQuery(service, account);

        return SecurityFramework.SecItemDelete(query.Handle);
    }
}
