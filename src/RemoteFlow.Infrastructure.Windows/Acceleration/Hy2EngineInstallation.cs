using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RemoteFlow.Infrastructure.Acceleration;

/// <summary>管理内置纯 MIT Hysteria2 系统代理引擎映像的校验、用户级私有目录解压与进程内缓存。</summary>
internal static class Hy2EngineInstallation
{
    internal const string Version = "2.14.1";
    internal const string ExeHash = "1BD42CFA2ACF83BA36E1D22739D0F880DA7B8ED23DE34B52A541DDE8799C0435";
    internal const int ExeLength = 10_147_328;
    internal const string ImageName = "remoteflow-hy2.exe";
    private const string ResourceName = "RemoteFlow.Acceleration.remoteflow-hy2.exe.gz";

    private static readonly object UserCacheLock = new();
    private static string? _cachedUserWorkspace;

    internal static void Verify()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("加速引擎当前只支持 x64 Windows 和 x64 版 RemoteFlow。");
        using var payload = OpenPayload();
        if (payload.Length == 0) throw new InvalidDataException("内置加速引擎资源为空。");
    }

    internal static Stream OpenPayload() => typeof(Hy2EngineInstallation).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidDataException("此版本未包含内置加速引擎，请检查 RemoteFlow 安装包。");

    internal static void ExtractVerified(Stream compressed, Stream image)
    {
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        byte[] block = new byte[81920];
        int length = 0, read;
        while ((read = gzip.Read(block)) > 0)
        {
            if (read > ExeLength - length) throw new InvalidDataException("内置加速引擎超过固定文件大小。");
            image.Write(block, 0, read);
            length += read;
        }
        if (length != ExeLength) throw new InvalidDataException("内置加速引擎长度不符。");
        image.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(image)).Equals(ExeHash, StringComparison.Ordinal))
            throw new InvalidDataException($"内置 Hysteria2 引擎 {Version} SHA-256 校验失败。");
    }

    internal static void ExtractNewImage(Stream payload, FileInfo image)
    {
        var file = new FileStream(image.FullName, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920);
        try { using (file) ExtractVerified(payload, file); }
        catch (Exception extractionError)
        {
            try { image.Delete(); }
            catch (Exception cleanupError) { throw new AggregateException(extractionError, cleanupError); }
            throw;
        }
    }

    internal static string MaterializeForUser(bool allowCache = true)
    {
        if (allowCache)
        {
            lock (UserCacheLock)
            {
                if (_cachedUserWorkspace is { } cached && VerifyCachedUserImage(cached))
                    return cached;
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(localAppData) || localAppData.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("无法定位当前用户的 LocalAppData 目录。");

        var root = Path.Combine(localAppData, "RemoteFlow", "Engine", "hy2-" + Version);
        Directory.CreateDirectory(root);
        var parent = new DirectoryInfo(root);
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("引擎运行目录不允许重解析点。");

        foreach (var stale in parent.EnumerateDirectories("run-*"))
        {
            if (allowCache && string.Equals(stale.FullName, _cachedUserWorkspace, StringComparison.OrdinalIgnoreCase))
                continue;
            if (stale.Name.StartsWith("run-", StringComparison.Ordinal) && Guid.TryParseExact(stale.Name[4..], "N", out _))
            {
                try { CleanupUserWorkspace(stale.FullName); }
                catch (Exception) { /* 若仍被旧进程占用则保留，不影响本次新目录 */ }
            }
        }

        var workspace = Directory.CreateDirectory(Path.Combine(parent.FullName, "run-" + Guid.NewGuid().ToString("N")));
        try
        {
            using var payload = OpenPayload();
            ExtractNewImage(payload, new FileInfo(Path.Combine(workspace.FullName, ImageName)));
            if (allowCache)
            {
                lock (UserCacheLock) _cachedUserWorkspace = workspace.FullName;
            }
            return workspace.FullName;
        }
        catch
        {
            try { CleanupUserWorkspace(workspace.FullName); } catch { /* 不覆盖主异常 */ }
            throw;
        }
    }

    private static bool VerifyCachedUserImage(string workspace)
    {
        try
        {
            var dir = new DirectoryInfo(workspace);
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var imagePath = Path.Combine(workspace, ImageName);
            var info = new FileInfo(imagePath);
            if (!info.Exists || info.Length != ExeLength || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(ExeHash, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsCachedUserWorkspace(string path)
    {
        lock (UserCacheLock)
            return _cachedUserWorkspace is { } cached && string.Equals(cached, path, StringComparison.OrdinalIgnoreCase);
    }

    internal static void CleanupUserWorkspace(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var entries = dir.GetFileSystemInfos();
        if (entries.Any(e => e is not FileInfo || e.Name != ImageName || (e.Attributes & FileAttributes.ReparsePoint) != 0)) return;
        foreach (var entry in entries) entry.Delete();
        dir.Delete(recursive: false);
    }
}
