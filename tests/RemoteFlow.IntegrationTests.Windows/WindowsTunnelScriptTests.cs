using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Tunnels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>本机隧道服务的 ssh 参数、提权脚本与监护程序。</summary>
public sealed class WindowsTunnelScriptTests
{
    private const string Root = @"C:\ProgramData\RemoteFlow\Tunnels";
    private const string Ssh = @"C:\Windows\System32\OpenSSH\ssh.exe";
    private const string ShortId = "0123456789ab";
    private const string Binaries = @"C:\Program Files\RemoteFlow\TunnelService";
    private static readonly string Hash = new('A', 64);

    private static LocalTunnelSpec Spec(
        string name = "办公室", string relay = "relay.example.com", int port = 22, IReadOnlyList<TunnelForward>? forwards = null)
        => new(
            ShortId, name, relay, port, "rftunnel", "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0",
            forwards ?? [new TunnelForward { ListenPort = 13389, TargetHost = "pc01", TargetPort = 3389 }]);

    private static string Directory_ => Path.Combine(Root, ShortId);

    [Fact]
    public void 参数固定主机密钥_只绑定回环_失败即退出()
    {
        var arguments = WindowsTunnelScripts.BuildSshArguments(Spec(), Directory_);

        foreach (var expected in new[]
        {
            "-F NUL -N -T", "-o BatchMode=yes", "-o ExitOnForwardFailure=yes", "-o StrictHostKeyChecking=yes",
            "-o GlobalKnownHostsFile=NUL", "-o IdentitiesOnly=yes -o IdentityAgent=none",
            "-R 127.0.0.1:13389:pc01:3389",
        })
        {
            Assert.Contains(expected, arguments, StringComparison.Ordinal);
        }

        Assert.EndsWith(" -l rftunnel relay.example.com", arguments, StringComparison.Ordinal);
    }

    [Fact]
    public void 没有IPv6字面地址时限定IPv4_有则不限定且加方括号()
    {
        Assert.Contains("-o AddressFamily=inet", WindowsTunnelScripts.BuildSshArguments(Spec(), Directory_), StringComparison.Ordinal);

        var ipv6 = WindowsTunnelScripts.BuildSshArguments(
            Spec(forwards: [new TunnelForward { ListenPort = 13389, TargetHost = "2001:db8::5", TargetPort = 22 }]), Directory_);

        Assert.DoesNotContain("AddressFamily", ipv6, StringComparison.Ordinal);
        Assert.Contains("-R 127.0.0.1:13389:[2001:db8::5]:22", ipv6, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "AddressFamily",
            WindowsTunnelScripts.BuildSshArguments(Spec(relay: "2001:db8::1"), Directory_), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relay.example.com", 22, "relay.example.com ssh-ed25519 ")]
    [InlineData("relay.example.com", 2200, "[relay.example.com]:2200 ssh-ed25519 ")]
    public void known_hosts行按端口写法区分(string host, int port, string prefix)
        => Assert.StartsWith(prefix, WindowsTunnelScripts.BuildKnownHostsLine(Spec(relay: host, port: port)), StringComparison.Ordinal);

    [Fact]
    public void 含注入字符的配置在生成阶段被拒绝()
    {
        Assert.Throws<ArgumentException>(() => WindowsTunnelScripts.BuildSshArguments(Spec(relay: "a -oProxyCommand=x"), Directory_));
        Assert.Throws<ArgumentException>(() => WindowsTunnelScripts.BuildSshArguments(
            Spec(forwards: [new TunnelForward { ListenPort = 13389, TargetHost = "a\"b", TargetPort = 1 }]), Directory_));
        Assert.Throws<ArgumentException>(() => WindowsTunnelScripts.BuildUninstallScript("..\\..\\x", Root, Binaries));
    }

    [Fact]
    public void 服务命令行带引号_只传隧道标识()
        => Assert.Equal(
            "\"C:\\Program Files\\RemoteFlow\\TunnelService\\x.exe\" --tunnel-service 0123456789ab",
            WindowsTunnelScripts.BuildServiceCommandLine(Binaries + @"\x.exe", ShortId));

    [Theory]
    [InlineData(new[] { "--tunnel-service", "0123456789ab" }, true)]
    [InlineData(new[] { "--startup" }, false)]
    [InlineData(new string[0], false)]
    public void 只有服务参数进入服务模式(string[] args, bool expected)
        => Assert.Equal(expected, TunnelServiceEntry.IsServiceCommand(args));

    [Theory]
    [InlineData("..\\..\\x")]
    [InlineData("0123456789AB")]
    public void 服务入口拒绝非隧道标识的参数(string argument)
        => Assert.Equal(2, TunnelServiceEntry.Run([TunnelServiceEntry.Argument, argument]));

    [Fact]
    public void 安装脚本以LocalService建系统服务_核对程序摘要_清理旧版任务()
    {
        var script = Script("install", Spec());

        foreach (var expected in new[]
        {
            "-ClassName Win32_Service -MethodName Create", "'NT AUTHORITY\\LocalService'", "StartMode = 'Automatic'",
            "Get-FileHash", Hash, "Copy-Item", "Remove-LegacyTask $name", "sc.exe\" failure $name",
            "RemoteFlow.TunnelService-aaaaaaaaaaaa.exe", "--tunnel-service " + ShortId, "service.json",
        })
        {
            Assert.Contains(expected, script, StringComparison.Ordinal);
        }

        // 摘要核对必须在创建服务之前
        Assert.True(script.IndexOf("Get-FileHash", StringComparison.Ordinal)
                    < script.IndexOf("-MethodName Create", StringComparison.Ordinal));
    }

    [Fact]
    public void 停止后重启电脑仍保持停止()
    {
        Assert.Contains("-StartupType Disabled", Script("stop", Spec()), StringComparison.Ordinal);
        Assert.Contains("-StartupType Automatic", Script("start", Spec()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("install")]
    [InlineData("uninstall")]
    [InlineData("start")]
    [InlineData("stop")]
    public void 提权脚本能被系统PowerShell解析(string kind)
    {
        // 名称里放入各种引号与可能结束 here-string 的字符
        var script = Script(kind, Spec(name: "x'@ \u2018\u2019 \"$(calc)`"));

        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        var check =
            $"$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd()));" +
            "$t=$null;$e=$null;[void][Management.Automation.Language.Parser]::ParseInput($s,[ref]$t,[ref]$e);" +
            "$e | ForEach-Object { $_.Message };exit $e.Count";
        var start = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", check })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Write(encoded);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, output);
    }

    private static string Script(string kind, LocalTunnelSpec spec) => kind switch
    {
        "install" => WindowsTunnelScripts.BuildInstallScript(
            spec, Root, Binaries, Ssh, @"C:\Users\o'brien\AppData\Local\x\id_ed25519", @"D:\apps\o'brien\RemoteFlow.exe", Hash),
        "uninstall" => WindowsTunnelScripts.BuildUninstallScript(ShortId, Root, Binaries),
        _ => WindowsTunnelScripts.BuildSetRunningScript(ShortId, Root, kind == "start"),
    };

    [Fact]
    public void 最多服务数与最长地址时提权命令行仍在系统上限内()
    {
        var longHost = string.Join('.', Enumerable.Repeat(new string('a', 40), 3));
        var forwards = Enumerable.Range(0, TunnelValidation.MaxForwards)
            .Select(i => new TunnelForward { ListenPort = 20000 + i, TargetHost = longHost, TargetPort = 3389 })
            .ToList();

        var script = Script("install", Spec(name: new string('名', 64), forwards: forwards));
        var commandLine = Convert.ToBase64String(Encoding.Unicode.GetBytes(script)).Length + 200;

        Assert.True(commandLine < 32000, $"命令行长度 {commandLine}");
    }

    [Fact]
    public void 安装脚本先防链接并收紧权限_脚本里没有私钥内容()
    {
        var script = Script("install", Spec());

        Assert.Contains("ReparsePoint", script, StringComparison.Ordinal);
        Assert.Contains("/inheritance:r", script, StringComparison.Ordinal);
        // 私钥只从暂存文件读取，不出现在脚本里
        Assert.DoesNotContain("PRIVATE KEY", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ServiceControllerStatus.Running, ServiceStartMode.Automatic, LocalTunnelState.Running)]
    [InlineData(ServiceControllerStatus.StartPending, ServiceStartMode.Automatic, LocalTunnelState.Waiting)]
    [InlineData(ServiceControllerStatus.Stopped, ServiceStartMode.Disabled, LocalTunnelState.Stopped)]
    [InlineData(ServiceControllerStatus.Stopped, ServiceStartMode.Automatic, LocalTunnelState.Stopped)]
    public void 系统服务状态的含义(ServiceControllerStatus status, ServiceStartMode start, LocalTunnelState expected)
        => Assert.Equal(expected, WindowsTunnelHost.MapState(status, start));

    // ── 监护程序（用 cmd / ping 代替 ssh） ───────────────────────

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static string ReadShared(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int seconds = 15)
    {
        for (var i = 0; i < seconds * 20; i++)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }

    [Fact]
    public async Task 监护程序在子进程退出后重新启动_运行中日志可读()
    {
        var log = Path.Combine(Path.GetTempPath(), $"rf-supervisor-{Guid.NewGuid():N}.log");
        var supervisor = new TunnelSupervisor(new TunnelServiceConfig(Cmd, "/c echo remote-forwarding-failed 1>&2 & exit 3"), log)
        {
            MinRetryDelay = TimeSpan.FromMilliseconds(50), MaxRetryDelay = TimeSpan.FromMilliseconds(100),
        };
        using var stopping = new CancellationTokenSource();
        try
        {
            var running = supervisor.RunAsync(stopping.Token);

            // 监护程序仍在运行时就能读到子进程的错误输出和重试记录
            Assert.True(
                await WaitFor(() => ReadShared(log).Split("退出码 3").Length > 3), ReadShared(log));
            Assert.Contains("ssh: remote-forwarding-failed", ReadShared(log), StringComparison.Ordinal);
            Assert.False(running.IsCompleted);

            await stopping.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("服务已停止", ReadShared(log), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(log);
        }
    }

    [Fact]
    public async Task 停止监护程序时结束正在运行的子进程()
    {
        var log = Path.Combine(Path.GetTempPath(), $"rf-supervisor-{Guid.NewGuid():N}.log");
        var marker = Path.Combine(Path.GetTempPath(), $"rf-marker-{Guid.NewGuid():N}.txt");
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        // 子进程运行约 4 秒后才会写标记文件；提前停止则标记永远不出现
        var supervisor = new TunnelSupervisor(
            new TunnelServiceConfig(Cmd, $"/c echo started 1>&2 & \"{ping}\" -n 5 127.0.0.1 >nul & echo x > \"{marker}\""), log);
        using var stopping = new CancellationTokenSource();
        try
        {
            var running = supervisor.RunAsync(stopping.Token);
            Assert.True(await WaitFor(() => ReadShared(log).Contains("ssh: started", StringComparison.Ordinal)), ReadShared(log));

            await stopping.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromSeconds(6));

            Assert.False(File.Exists(marker));
        }
        finally
        {
            File.Delete(log);
            File.Delete(marker);
        }
    }

    [Fact]
    public void 作业对象关闭时结束其中的进程()
    {
        using var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 30 127.0.0.1")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        using (var job = KillOnCloseJob.Create())
        {
            job.Add(process);
            Assert.False(process.HasExited);
        }

        Assert.True(process.WaitForExit(5000));
    }

    [Theory]
    [InlineData(0, 1, 3)]
    [InlineData(3, 1, 6)]
    [InlineData(48, 1, 60)]
    [InlineData(60, 120, 3)]
    public void 重试间隔递增到上限_稳定运行过后回到最短(int current, int ranFor, int expected)
        => Assert.Equal(
            TimeSpan.FromSeconds(expected),
            TunnelSupervisor.NextDelay(
                TimeSpan.FromSeconds(current), TimeSpan.FromSeconds(ranFor),
                TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)));
}
