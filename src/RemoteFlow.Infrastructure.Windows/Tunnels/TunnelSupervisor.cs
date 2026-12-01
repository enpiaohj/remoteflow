using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>隧道服务的运行配置，安装时写进只有管理员能改的服务目录。</summary>
internal sealed record TunnelServiceConfig(string SshPath, string Arguments)
{
    public const string FileName = "service.json";

    public string ToJson() => JsonSerializer.Serialize(this);

    public static TunnelServiceConfig Load(string directory)
        => JsonSerializer.Deserialize<TunnelServiceConfig>(File.ReadAllText(Path.Combine(directory, FileName)))
           ?? throw new InvalidOperationException("服务配置为空。");
}

/// <summary>
/// 让 <c>ssh</c> 一直运行：退出后按递增间隔重新启动，稳定运行过一段时间后间隔回到最短。
/// <c>ssh</c> 的错误输出由本类写进日志，运行期间随时可读。
/// </summary>
internal sealed class TunnelSupervisor(TunnelServiceConfig config, string logPath)
{
    private const long MaxLogBytes = 1024 * 1024;

    private readonly object _logGate = new();

    public TimeSpan MinRetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>运行超过这个时长视为连接成功过，下一次从最短间隔开始。</summary>
    public TimeSpan StableAfter { get; init; } = TimeSpan.FromSeconds(60);

    internal static TimeSpan NextDelay(TimeSpan current, TimeSpan ranFor, TimeSpan min, TimeSpan max, TimeSpan stable)
        => ranFor >= stable || current <= TimeSpan.Zero
            ? min
            : TimeSpan.FromTicks(Math.Min(current.Ticks * 2, max.Ticks));

    public async Task RunAsync(CancellationToken stopping)
    {
        using var job = KillOnCloseJob.Create();
        var delay = TimeSpan.Zero;
        Write("服务已启动。");
        while (!stopping.IsCancellationRequested)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var code = await RunOnceAsync(job, stopping).ConfigureAwait(false);
                if (stopping.IsCancellationRequested)
                {
                    break;
                }

                delay = NextDelay(delay, clock.Elapsed, MinRetryDelay, MaxRetryDelay, StableAfter);
                Write($"连接已结束（退出码 {code}，持续 {(int)clock.Elapsed.TotalSeconds} 秒），{delay.TotalSeconds:0} 秒后重试。");
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                delay = NextDelay(delay, clock.Elapsed, MinRetryDelay, MaxRetryDelay, StableAfter);
                Write($"无法启动 ssh：{ex.Message}，{delay.TotalSeconds:0} 秒后重试。");
            }

            try
            {
                await Task.Delay(delay, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Write("服务已停止。");
    }

    private async Task<int> RunOnceAsync(KillOnCloseJob job, CancellationToken stopping)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(config.SshPath, config.Arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        process.ErrorDataReceived += (_, e) => Relay(e.Data);
        process.OutputDataReceived += (_, e) => Relay(e.Data);
        process.Start();
        // 服务进程无论怎样结束，ssh 都随之结束，不会留下占着中转端口的孤儿进程。
        job.Add(process);
        process.StandardInput.Close();
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        try
        {
            await process.WaitForExitAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // 已经自行退出。
            }

            throw;
        }

        process.WaitForExit();
        return process.ExitCode;
    }

    private void Relay(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            Write("ssh: " + line.TrimEnd());
        }
    }

    private void Write(string message)
    {
        lock (_logGate)
        {
            try
            {
                var file = new FileInfo(logPath);
                // 长期连不上时日志会一直增长：超过上限就轮换，只保留上一份。
                if (file.Exists && file.Length > MaxLogBytes)
                {
                    File.Move(logPath, logPath + ".old", overwrite: true);
                }

                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var bytes = Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\r\n");
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写日志失败不能影响隧道本身。
            }
        }
    }
}
