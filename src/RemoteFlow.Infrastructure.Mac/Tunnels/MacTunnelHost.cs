using System.Diagnostics;
using System.Security;
using System.Text;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Infrastructure.Mac.Tunnels;

/// <summary>
/// macOS 反向隧道宿主：使用系统自带 OpenSSH（<c>/usr/bin/ssh</c> / <c>/usr/bin/ssh-keygen</c>）
/// 与用户级 LaunchAgent（<c>~/Library/LaunchAgents/com.remoteflow.tunnel.&lt;shortId&gt;.plist</c>）
/// 维持常驻反向端口转发，无需管理员密码即可自动重连与开机自启。
/// </summary>
public sealed class MacTunnelHost : ILocalTunnelHost
{
    private readonly string _baseDir;
    private readonly string _launchAgentsDir;

    public MacTunnelHost()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _baseDir = Path.Combine(home, "Library", "Application Support", "RemoteFlow", "tunnels");
        _launchAgentsDir = Path.Combine(home, "Library", "LaunchAgents");
    }

    public string? CheckAvailability()
    {
        if (!File.Exists("/usr/bin/ssh") || !File.Exists("/usr/bin/ssh-keygen"))
        {
            return "未找到系统 OpenSSH 客户端（/usr/bin/ssh），无法部署反向隧道。";
        }

        return null;
    }

    public async Task<ITunnelKey> CreateKeyAsync(CancellationToken cancellationToken)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "remoteflow-tk-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var keyPath = Path.Combine(tempDir, "id_ed25519");

        var (exit, _, err) = await RunProcessAsync(
            "/usr/bin/ssh-keygen",
            ["-t", "ed25519", "-N", "", "-C", "remoteflow-tunnel", "-f", keyPath],
            cancellationToken).ConfigureAwait(false);
        if (exit != 0 || !File.Exists(keyPath) || !File.Exists(keyPath + ".pub"))
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
            throw new InvalidOperationException($"生成隧道密钥失败：{err}");
        }

        var pubLine = (await File.ReadAllTextAsync(keyPath + ".pub", cancellationToken).ConfigureAwait(false)).Trim();
        var parts = pubLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var pubKey = parts.Length >= 2 ? $"{parts[0]} {parts[1]}" : pubLine;
        return new TempTunnelKey(tempDir, keyPath, pubKey);
    }

    public async Task<LocalTunnelResult> InstallAsync(LocalTunnelSpec spec, ITunnelKey key, CancellationToken cancellationToken)
    {
        try
        {
            var tunnelDir = TunnelDir(spec.ShortId);
            Directory.CreateDirectory(tunnelDir);
            Directory.CreateDirectory(_launchAgentsDir);

            var destKey = Path.Combine(tunnelDir, "id_ed25519");
            File.Copy(key.PrivateKeyPath, destKey, overwrite: true);
            if (OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(destKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var knownHosts = Path.Combine(tunnelDir, "known_hosts");
            var hostEntry = spec.RelayPort == 22
                ? $"{spec.RelayHost} {spec.RelayHostKey}\n"
                : $"[{spec.RelayHost}]:{spec.RelayPort} {spec.RelayHostKey}\n";
            await File.WriteAllTextAsync(knownHosts, hostEntry, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            var logPath = LogPath(spec.ShortId);
            var label = Label(spec.ShortId);
            var plistPath = PlistPath(spec.ShortId);

            // 先卸载旧实例（如果存在）
            await RunLaunchCtlAsync(["bootout", $"gui/{GetUid()}", plistPath], cancellationToken).ConfigureAwait(false);

            var args = new List<string>
            {
                "/usr/bin/ssh",
                "-N",
                "-T",
                "-o", "BatchMode=yes",
                "-o", "ExitOnForwardFailure=yes",
                "-o", "ServerAliveInterval=30",
                "-o", "ServerAliveCountMax=3",
                "-o", "StrictHostKeyChecking=yes",
                "-o", $"UserKnownHostsFile={knownHosts}",
                "-i", destKey,
                "-p", spec.RelayPort.ToString(),
            };
            foreach (var f in spec.Forwards)
            {
                var targetHost = string.IsNullOrWhiteSpace(f.TargetHost) ? "127.0.0.1" : TunnelValidation.FormatHost(f.TargetHost.Trim());
                args.Add("-R");
                args.Add($"127.0.0.1:{f.ListenPort}:{targetHost}:{f.TargetPort}");
            }
            args.Add($"{spec.RelayUser}@{spec.RelayHost}");

            var plist = BuildPlist(label, args, logPath);
            await File.WriteAllTextAsync(plistPath, plist, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            var (exit, _, err) = await RunLaunchCtlAsync(["bootstrap", $"gui/{GetUid()}", plistPath], cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                return new LocalTunnelResult(LocalTunnelOutcome.Failed, $"启动 LaunchAgent 失败：{err}");
            }

            return LocalTunnelResult.Done;
        }
        catch (Exception ex)
        {
            return new LocalTunnelResult(LocalTunnelOutcome.Failed, ex.Message);
        }
    }

    public async Task<LocalTunnelResult> UninstallAsync(string shortId, CancellationToken cancellationToken)
    {
        try
        {
            var plistPath = PlistPath(shortId);
            if (File.Exists(plistPath))
            {
                await RunLaunchCtlAsync(["bootout", $"gui/{GetUid()}", plistPath], cancellationToken).ConfigureAwait(false);
                File.Delete(plistPath);
            }

            var dir = TunnelDir(shortId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }

            return LocalTunnelResult.Done;
        }
        catch (Exception ex)
        {
            return new LocalTunnelResult(LocalTunnelOutcome.Failed, ex.Message);
        }
    }

    public async Task<LocalTunnelResult> SetRunningAsync(string shortId, bool running, CancellationToken cancellationToken)
    {
        var plistPath = PlistPath(shortId);
        if (!File.Exists(plistPath))
        {
            return new LocalTunnelResult(LocalTunnelOutcome.Failed, "隧道服务尚未安装。");
        }

        if (running)
        {
            var (exit, _, err) = await RunLaunchCtlAsync(["bootstrap", $"gui/{GetUid()}", plistPath], cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                var (kExit, _, kErr) = await RunLaunchCtlAsync(["kickstart", "-k", $"gui/{GetUid()}/{Label(shortId)}"], cancellationToken).ConfigureAwait(false);
                if (kExit != 0)
                {
                    var detail = !string.IsNullOrWhiteSpace(kErr) ? kErr.Trim() : err.Trim();
                    return new LocalTunnelResult(LocalTunnelOutcome.Failed, $"启动隧道服务失败：{detail}");
                }
            }
            return LocalTunnelResult.Done;
        }
        else
        {
            var (exit, _, err) = await RunLaunchCtlAsync(["bootout", $"gui/{GetUid()}", plistPath], cancellationToken).ConfigureAwait(false);
            // launchctl bootout 在服务已处于未加载状态时可能返回 3/5/113，按已停止处理；其余错误反馈给用户。
            if (exit != 0 && exit is not (3 or 5 or 113) && !string.IsNullOrWhiteSpace(err)
                && !err.Contains("Could not find service", StringComparison.OrdinalIgnoreCase))
            {
                return new LocalTunnelResult(LocalTunnelOutcome.Failed, $"停止隧道服务失败：{err.Trim()}");
            }
            return LocalTunnelResult.Done;
        }
    }

    public async Task<LocalTunnelStatus> GetStatusAsync(string shortId, CancellationToken cancellationToken)
    {
        var plistPath = PlistPath(shortId);
        if (!File.Exists(plistPath))
        {
            return new LocalTunnelStatus(LocalTunnelState.NotInstalled);
        }

        var (exit, output, _) = await RunLaunchCtlAsync(["print", $"gui/{GetUid()}/{Label(shortId)}"], cancellationToken).ConfigureAwait(false);
        var recentLog = ReadRecentLog(LogPath(shortId));
        if (exit != 0)
        {
            return new LocalTunnelStatus(LocalTunnelState.Stopped, recentLog);
        }

        var state = output.Contains("state = running", StringComparison.OrdinalIgnoreCase)
            ? LocalTunnelState.Running
            : LocalTunnelState.Waiting;
        return new LocalTunnelStatus(state, recentLog);
    }

    private string Label(string shortId) => $"com.remoteflow.tunnel.{shortId}";
    private string TunnelDir(string shortId) => Path.Combine(_baseDir, shortId);
    private string PlistPath(string shortId) => Path.Combine(_launchAgentsDir, $"{Label(shortId)}.plist");
    private string LogPath(string shortId) => Path.Combine(TunnelDir(shortId), "tunnel.log");

    private static string ReadRecentLog(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            // tunnel.log 由 launchd 长期追加无轮转，只读取末尾 16 KB 以避免每次轮询全文件扫描。
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int tailBytes = 16 * 1024;
            var truncated = fs.Length > tailBytes;
            if (truncated)
            {
                fs.Seek(-tailBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: !truncated);
            if (truncated)
            {
                // 丢弃可能截断的首行残片。
                _ = reader.ReadLine();
            }

            var ring = new Queue<string>(8);
            while (reader.ReadLine() is { } line)
            {
                if (ring.Count == 8) ring.Dequeue();
                ring.Enqueue(line);
            }
            return string.Join(Environment.NewLine, ring);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string BuildPlist(string label, IReadOnlyList<string> args, string logPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");
        sb.AppendLine($"  <key>Label</key><string>{SecurityElement.Escape(label)}</string>");
        sb.AppendLine("  <key>ProgramArguments</key>");
        sb.AppendLine("  <array>");
        foreach (var a in args)
        {
            sb.AppendLine($"    <string>{SecurityElement.Escape(a)}</string>");
        }
        sb.AppendLine("  </array>");
        sb.AppendLine("  <key>RunAtLoad</key><true/>");
        sb.AppendLine("  <key>KeepAlive</key><true/>");
        sb.AppendLine("  <key>ThrottleInterval</key><integer>5</integer>");
        sb.AppendLine($"  <key>StandardOutPath</key><string>{SecurityElement.Escape(logPath)}</string>");
        sb.AppendLine($"  <key>StandardErrorPath</key><string>{SecurityElement.Escape(logPath)}</string>");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    private static uint GetUid() => (uint)getuid();

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int getuid();

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunLaunchCtlAsync(
        IReadOnlyList<string> args, CancellationToken ct)
        => RunProcessAsync("/bin/launchctl", args, ct);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {fileName}");
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private sealed class TempTunnelKey(string dir, string keyPath, string publicKey) : ITunnelKey
    {
        public string PublicKey { get; } = publicKey;
        public string PrivateKeyPath { get; } = keyPath;
        public void Dispose()
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
