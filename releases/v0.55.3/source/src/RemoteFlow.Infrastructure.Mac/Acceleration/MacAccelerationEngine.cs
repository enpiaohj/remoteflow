using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Acceleration;

/// <summary>
/// macOS 加速引擎进程管理器：查找随应用打包或本机安装的 <c>remoteflow-hy2</c> 可执行文件并托管生命周期。
/// 若未安装原生二进制，远程 SSH 部署 / 节点管理 / 分享链接导入导出仍完整可用，仅启动本地代理时给出清晰提示。
/// </summary>
public sealed class MacAccelerationEngine(ILogger<MacAccelerationEngine> logger) : IAccelerationEngine
{
    private const int MaxStderrLines = 16;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _errLock = new();
    private Process? _process;
    private string? _configFile;
    private volatile string? _lastErrorSummary;

    public bool IsRunning
    {
        get
        {
            var proc = Volatile.Read(ref _process);
            try { return proc is { HasExited: false }; }
            catch { return false; }
        }
    }

    public string? LastErrorSummary => _lastErrorSummary;

    public void EnsureAvailable(AccelerationMode mode)
    {
        if (ResolveBinaryPath() is null)
        {
            throw new InvalidOperationException(
                "未找到 macOS 版 Hysteria2 引擎二进制（remoteflow-hy2）。请先在 native/hy2 目录编译 macOS 二进制放入应用目录或 PATH，远程部署与节点管理仍可正常使用。");
        }
    }

    public async Task StartAsync(
        string configJson,
        AccelerationMode mode,
        int localMixedPort,
        IReadOnlyList<IPAddress> pinnedServerAddresses,
        CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StopLocked();
            var bin = ResolveBinaryPath()
                ?? throw new InvalidOperationException("未找到 macOS 版 remoteflow-hy2 引擎可执行文件。");

            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "RemoteFlow", "hy2");
            Directory.CreateDirectory(dir);
            var configPath = Path.Combine(dir, "client.json");
            await WritePrivateTextAsync(configPath, configJson, ct).ConfigureAwait(false);
            _configFile = configPath;

            var psi = new ProcessStartInfo(bin)
            {
                // 仅重定向 stderr（并逐行排空）；不重定向未消费的 stdout，避免 64 KB 管道写满导致引擎永久阻塞。
                RedirectStandardError = true,
                RedirectStandardOutput = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-config");
            psi.ArgumentList.Add(configPath);

            _lastErrorSummary = null;
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 remoteflow-hy2 进程。");
            Volatile.Write(ref _process, proc);

            _ = Task.Run(async () =>
            {
                var ring = new Queue<string>(MaxStderrLines);
                try
                {
                    while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0) continue;
                        string summary;
                        lock (_errLock)
                        {
                            if (ring.Count >= MaxStderrLines) ring.Dequeue();
                            ring.Enqueue(trimmed);
                            summary = string.Join('\n', ring);
                            _lastErrorSummary = summary;
                        }
                        logger.LogWarning("remoteflow-hy2 输出: {Error}", trimmed);
                    }
                }
                catch { }
            }, CancellationToken.None);

            try
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                if (proc.HasExited)
                {
                    var code = proc.ExitCode;
                    var err = _lastErrorSummary;
                    StopLocked();
                    throw new InvalidOperationException($"加速引擎异常退出（代码 {code}）：{err}");
                }
            }
            catch
            {
                StopLocked();
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            StopLocked();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void StopLocked()
    {
        var proc = Interlocked.Exchange(ref _process, null);
        try
        {
            if (proc is { HasExited: false })
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            proc?.Dispose();
            if (_configFile is not null)
            {
                try
                {
                    if (File.Exists(_configFile)) File.Delete(_configFile);
                }
                catch { }
                _configFile = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }

    private static async Task WritePrivateTextAsync(string path, string content, CancellationToken ct)
    {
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

        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? ResolveBinaryPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "remoteflow-hy2"),
            Path.Combine(AppContext.BaseDirectory, "..", "Resources", "remoteflow-hy2"),
            "/usr/local/bin/remoteflow-hy2",
            "/opt/homebrew/bin/remoteflow-hy2",
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
