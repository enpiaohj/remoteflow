using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 后台常驻 P2P 被控服务的加密凭据与配置载荷（仅通过本机 Named Pipe 传递，
/// 落盘时由 LocalSystem 服务经 DPAPI <c>LocalMachine</c> + 应用域熵加密保存在仅 SYSTEM/Administrators 可读的目录）。
/// </summary>
public sealed record ResidentP2pHostBundle(
    bool Enabled,
    string BaseUrl,
    Guid UserId,
    string AppId,
    int KeyVersion,
    string ClientDeviceId,
    string RefreshToken,
    string VaultMasterKeyBase64,
    bool AllowWinStream,
    bool AllowRdp,
    bool AllowSsh,
    bool AllowVnc,
    string CustomStunServers,
    bool RelayEnabled,
    string RelayHost,
    int RelayPort,
    string? RelaySecret,
    string? AccessToken = null,
    DateTimeOffset? AccessTokenExpiryUtc = null);

public sealed record ResidentP2pIpcRequest(
    string Command,
    int GuiPid = 0,
    ResidentP2pHostBundle? Bundle = null);

public sealed record ResidentP2pIpcResponse(
    bool Ok,
    bool HandedOff = false,
    bool ResidentConfigured = false,
    bool ResidentActive = false,
    int ActiveSessions = 0,
    int GuiLeasePid = 0,
    string? LatestRefreshToken = null,
    string? StatusSummary = null,
    string? Error = null,
    string? LatestAccessToken = null,
    DateTimeOffset? LatestAccessTokenExpiryUtc = null);

/// <summary>
/// 本机常驻被控服务的 DPAPI <c>LocalMachine</c> 加密存储与本机 Named Pipe 协议工具。
/// 严格拒绝 Network SID，禁止明文落盘。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsResidentP2pProtocol
{
    public const string PipeName = "RemoteFlow.P2pHostService.v1";

    public const string CmdGuiAcquire = "gui_acquire";
    public const string CmdSyncBundle = "sync_bundle";
    public const string CmdGuiRelease = "gui_release";
    public const string CmdClearBundle = "clear_bundle";
    public const string CmdStatus = "status";

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("RemoteFlow/WindowsResidentP2pHost/v1");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string BundleDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteFlow", "HostService");

    public static string BundleFilePath => Path.Combine(BundleDirectory, "p2p-host.dat");

    /// <summary>将常驻被控配置以 DPAPI LocalMachine + 域熵加密落盘，并确保目录仅 SYSTEM / Administrators 可读写。</summary>
    public static void SaveEncryptedBundle(ResidentP2pHostBundle bundle, string? filePath = null)
    {
        var path = filePath ?? BundleFilePath;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        TryHardenDirectoryAcl(dir);

        var plain = JsonSerializer.SerializeToUtf8Bytes(bundle, Json);
        try
        {
            var cipher = ProtectedData.Protect(plain, DpapiEntropy, DataProtectionScope.LocalMachine);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>读取并解密 DPAPI LocalMachine 保护的常驻被控配置；不存在或损坏时返回 null。</summary>
    public static ResidentP2pHostBundle? LoadEncryptedBundle(string? filePath = null)
    {
        var path = filePath ?? BundleFilePath;
        if (!File.Exists(path)) return null;
        byte[]? plain = null;
        try
        {
            var cipher = File.ReadAllBytes(path);
            if (cipher.Length == 0) return null;
            plain = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize<ResidentP2pHostBundle>(plain, Json);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>安全擦除并删除常驻被控加密文件（登出云账号 / 关闭被控模式 / 卸载服务时调用）。</summary>
    public static void DeleteEncryptedBundle(string? filePath = null)
    {
        var path = filePath ?? BundleFilePath;
        try
        {
            if (!File.Exists(path)) return;
            var len = new FileInfo(path).Length;
            if (len is > 0 and <= 1024 * 1024)
            {
                File.WriteAllBytes(path, new byte[len]);
            }
            File.Delete(path);
        }
        catch { }
    }

    /// <summary>将目录权限收紧为仅 SYSTEM 与 BUILTIN\Administrators 完全控制（仅在 SYSTEM / 管理员服务进程中执行，避免普通用户测试进程把自身锁定在目录外）。</summary>
    public static void TryHardenDirectoryAcl(string directoryPath)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var isSystem = identity.IsSystem;
            var isAdmin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            if (!isSystem && !isAdmin) return;

            var di = new DirectoryInfo(directoryPath);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            di.SetAccessControl(acl);
        }
        catch
        {
            // 受限环境跳过 ACL 收紧。
        }
    }

    public static async Task<ResidentP2pIpcResponse?> SendRequestAsync(
        ResidentP2pIpcRequest request,
        int timeoutMs = 1500,
        CancellationToken ct = default,
        string? pipeName = null)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(timeoutMs);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            await WriteFrameAsync(pipe, request, connectCts.Token).ConfigureAwait(false);
            return await ReadFrameAsync<ResidentP2pIpcResponse>(pipe, connectCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public static async Task WriteFrameAsync<T>(Stream stream, T payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        try
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static async Task<T?> ReadFrameAsync<T>(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return default;
        var len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len is <= 0 or > 256 * 1024)
            return default;

        var body = new byte[len];
        try
        {
            if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false))
                return default;
            return JsonSerializer.Deserialize<T>(body, Json);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }
}
