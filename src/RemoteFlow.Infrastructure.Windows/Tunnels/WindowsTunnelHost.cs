using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>在本机安装和控制反向隧道服务（见 <see cref="WindowsTunnelScripts"/>）。</summary>
public sealed class WindowsTunnelHost(ILogger<WindowsTunnelHost> logger) : ILocalTunnelHost
{
    private const int ElevationCancelled = 1223;
    private const int LogTailLines = 12;

    private static string System32 => Environment.GetFolderPath(Environment.SpecialFolder.System);

    /// <summary>
    /// 依次查找系统自带的 OpenSSH 客户端和手动安装在 <c>Program Files\OpenSSH</c> 的版本
    /// （Windows Server 2016 等系统不自带）。只认这两个普通用户改写不了的目录，不按 PATH 查找：
    /// 找到的程序会被注册为开机运行的服务。
    /// </summary>
    internal static string ResolveOpenSshDirectory(IEnumerable<string> candidates, Func<string, bool> fileExists)
    {
        var list = candidates.ToList();
        return list.FirstOrDefault(d => fileExists(Path.Combine(d, "ssh.exe")) && fileExists(Path.Combine(d, "ssh-keygen.exe")))
               ?? list[0];
    }

    private static string OpenSshDirectory => ResolveOpenSshDirectory(
        [
            Path.Combine(System32, "OpenSSH"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenSSH"),
        ],
        File.Exists);

    internal static string SshPath => Path.Combine(OpenSshDirectory, "ssh.exe");

    private static string KeyGenPath => Path.Combine(OpenSshDirectory, "ssh-keygen.exe");

    private static string PowerShellPath => Path.Combine(System32, @"WindowsPowerShell\v1.0\powershell.exe");

    private static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteFlow", "Tunnels");

    public string? CheckAvailability()
        => File.Exists(SshPath) && File.Exists(KeyGenPath)
            ? null
            : "本机没有找到 OpenSSH 客户端。Windows 10 1809、Windows Server 2019 及更高版本：在“设置”的“可选功能”中添加“OpenSSH 客户端”。"
              + "Windows Server 2016 等更早的系统：从微软 Win32-OpenSSH 项目的发布页下载，解压到 Program Files 下的 OpenSSH 文件夹，然后重新打开本页。";

    public async Task<ITunnelKey> CreateKeyAsync(CancellationToken cancellationToken)
    {
        // 暂存目录只允许当前用户和系统访问；私钥在装进服务目录后立即删除。
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteFlow", "TunnelStaging", Guid.NewGuid().ToString("N"));
        CreatePrivateDirectory(directory);
        var path = Path.Combine(directory, "id_ed25519");
        try
        {
            var start = new ProcessStartInfo(KeyGenPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (var argument in new[] { "-q", "-t", "ed25519", "-N", "", "-C", "remoteflow", "-f", path })
            {
                start.ArgumentList.Add(argument);
            }

            var (code, _, error) = await RunAsync(start, cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                throw new InvalidOperationException($"生成密钥失败：{error.Trim()}");
            }

            var fields = (await File.ReadAllTextAsync(path + ".pub", cancellationToken).ConfigureAwait(false))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new StagedKey($"{fields[0]} {fields[1]}", path, directory);
        }
        catch
        {
            TryDelete(directory);
            throw;
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        new DirectoryInfo(path).Create(security);
    }

    private sealed class StagedKey(string publicKey, string path, string directory) : ITunnelKey
    {
        public string PublicKey => publicKey;

        public string PrivateKeyPath => path;

        public void Dispose() => TryDelete(directory);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 暂存目录只有当前用户能访问；删不掉时留给下次清理。
        }
    }

    public Task<LocalTunnelResult> InstallAsync(LocalTunnelSpec spec, ITunnelKey key, CancellationToken cancellationToken)
        => RunElevatedAsync(
            WindowsTunnelScripts.BuildInstallScript(spec, Root, SshPath, key.PrivateKeyPath),
            "安装", spec.ShortId, cancellationToken);

    public Task<LocalTunnelResult> UninstallAsync(string shortId, CancellationToken cancellationToken)
        => RunElevatedAsync(
            WindowsTunnelScripts.BuildUninstallScript(shortId, Root), "卸载", shortId, cancellationToken);

    public Task<LocalTunnelResult> SetRunningAsync(string shortId, bool running, CancellationToken cancellationToken)
        => RunElevatedAsync(
            WindowsTunnelScripts.BuildSetRunningScript(shortId, Root, running),
            running ? "启动" : "停止", shortId, cancellationToken);

    private async Task<LocalTunnelResult> RunElevatedAsync(
        string script, string verb, string shortId, CancellationToken ct)
    {
        // 脚本整段经命令行传入，不落成用户可改写的脚本文件。脚本里不含任何秘密。
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo(PowerShellPath)
        {
            Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            // 管理员确认框会阻塞启动调用，放到后台线程。
            using var process = await Task.Run(() => Process.Start(start), ct).ConfigureAwait(false);
            if (process is null)
            {
                return new LocalTunnelResult(LocalTunnelOutcome.Failed, "无法启动 PowerShell。");
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            logger.LogInformation("{Verb}隧道服务 {ShortId}，退出码 {ExitCode}", verb, shortId, process.ExitCode);
            return process.ExitCode == 0
                ? LocalTunnelResult.Done
                : new LocalTunnelResult(LocalTunnelOutcome.Failed, ReadLastError());
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ElevationCancelled)
        {
            logger.LogInformation("{Verb}隧道服务 {ShortId} 被用户取消", verb, shortId);
            return new LocalTunnelResult(LocalTunnelOutcome.Declined);
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning("无法以管理员身份启动 PowerShell：{Code}", ex.NativeErrorCode);
            return new LocalTunnelResult(LocalTunnelOutcome.Failed, $"无法以管理员身份运行（错误 {ex.NativeErrorCode}）。");
        }
    }

    private static string ReadLastError()
    {
        try
        {
            return File.ReadAllText(Path.Combine(Root, "last-error.txt")).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "没有取得错误信息。";
        }
    }

    public async Task<LocalTunnelStatus> GetStatusAsync(string shortId, CancellationToken cancellationToken)
    {
        var name = WindowsTunnelScripts.TaskName(shortId);
        var script =
            "$ErrorActionPreference = 'Stop'\n" +
            "$service = New-Object -ComObject Schedule.Service; $service.Connect()\n" +
            $"try {{ $task = $service.GetFolder('\\{WindowsTunnelScripts.TaskFolder}').GetTask('{name}') }} " +
            "catch [System.IO.FileNotFoundException] { 'missing'; exit 0 } " +
            "catch { if ($_.Exception.HResult -eq -2147024894 -or \"$($_.Exception.InnerException.HResult)\" -eq '-2147024894') { 'missing'; exit 0 } 'unknown'; exit 0 }\n" +
            "[int]$task.State";
        var start = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script))
        })
        {
            start.ArgumentList.Add(argument);
        }

        var (code, output, _) = await RunAsync(start, cancellationToken).ConfigureAwait(false);
        var state = code == 0 ? ParseState(output) : LocalTunnelState.Unknown;
        return new LocalTunnelStatus(
            state, state == LocalTunnelState.NotInstalled ? string.Empty : ReadLogTail(shortId));
    }

    /// <summary>计划任务状态值：1 已禁用，2 排队，3 就绪（当前没在运行），4 正在运行。</summary>
    internal static LocalTunnelState ParseState(string output) => output.Trim() switch
    {
        "missing" => LocalTunnelState.NotInstalled,
        "1" => LocalTunnelState.Stopped,
        "2" or "3" => LocalTunnelState.Waiting,
        "4" => LocalTunnelState.Running,
        _ => LocalTunnelState.Unknown
    };

    /// <summary>
    /// Windows 版 <c>ssh.exe</c> 运行期间独占 <c>-E</c> 指定的日志文件，此时读不到、返回空；
    /// 需要看日志的情形是连接失败，进程那时已经退出。
    /// </summary>
    private static string ReadLogTail(string shortId)
    {
        var path = Path.Combine(Root, WindowsTunnelScripts.RequireShortId(shortId), "logs", "ssh.log");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // 只读末尾一段：服务长期连不上时日志会一直增长。
            stream.Seek(-Math.Min(stream.Length, 8192), SeekOrigin.End);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join('\n', lines.TakeLast(LogTailLines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo start, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动进程。");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
