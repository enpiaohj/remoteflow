using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Acceleration;

namespace RemoteFlow.Infrastructure.Mac.Acceleration;

/// <summary>
/// macOS 加速引擎进程管理器：查找随应用打包或本机安装的 <c>remoteflow-hy2</c> 可执行文件并托管生命周期。
/// 若未安装原生二进制，远程 SSH 部署 / 节点管理 / 分享链接导入导出仍完整可用，仅启动本地代理时给出清晰提示。
/// </summary>
public sealed class MacAccelerationEngine(ILogger<MacAccelerationEngine> logger) : IAccelerationEngine
{
    private Process? _process;
    private string? _configFile;

    public bool IsRunning => _process is { HasExited: false };
    public string? LastErrorSummary { get; private set; }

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
        await StopAsync(ct).ConfigureAwait(false);
        var bin = ResolveBinaryPath()
            ?? throw new InvalidOperationException("未找到 macOS 版 remoteflow-hy2 引擎可执行文件。");

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "RemoteFlow", "hy2");
        Directory.CreateDirectory(dir);
        _configFile = Path.Combine(dir, "client.json");
        await File.WriteAllTextAsync(_configFile, configJson, ct).ConfigureAwait(false);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(_configFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var psi = new ProcessStartInfo(bin)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(_configFile);

        LastErrorSummary = null;
        _process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 remoteflow-hy2 进程。");
        _ = Task.Run(async () =>
        {
            try
            {
                var err = await _process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    LastErrorSummary = err.Trim();
                    logger.LogWarning("remoteflow-hy2 输出: {Error}", LastErrorSummary);
                }
            }
            catch { }
        });

        await Task.Delay(350, ct).ConfigureAwait(false);
        if (_process.HasExited)
        {
            throw new InvalidOperationException($"加速引擎异常退出（代码 {_process.ExitCode}）：{LastErrorSummary}");
        }
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            _process?.Dispose();
            _process = null;
            if (_configFile is not null && File.Exists(_configFile))
            {
                try { File.Delete(_configFile); } catch { }
                _configFile = null;
            }
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        StopAsync().GetAwaiter().GetResult();
        return ValueTask.CompletedTask;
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
