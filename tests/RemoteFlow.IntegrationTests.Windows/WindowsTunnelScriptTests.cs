using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Tunnels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>本机隧道服务的 ssh 参数、计划任务定义与提权脚本。</summary>
public sealed class WindowsTunnelScriptTests
{
    private const string Root = @"C:\ProgramData\RemoteFlow\Tunnels";
    private const string Ssh = @"C:\Windows\System32\OpenSSH\ssh.exe";
    private const string ShortId = "0123456789ab";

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
        Assert.Throws<ArgumentException>(() => WindowsTunnelScripts.BuildUninstallScript("..\\..\\x", Root));
    }

    [Fact]
    public void 计划任务以LocalService开机运行_不限时长_每分钟拉起()
    {
        var xml = XElement.Parse(WindowsTunnelScripts.BuildTaskXml(Spec(name: "a<b>&'\"c"), Ssh, Directory_));
        XNamespace ns = xml.Name.Namespace;
        string Value(string name) => xml.Descendants(ns + name).First().Value;

        Assert.Equal("S-1-5-19", Value("UserId"));
        Assert.Equal("LeastPrivilege", Value("RunLevel"));
        Assert.Equal("PT0S", Value("ExecutionTimeLimit"));
        Assert.Equal("IgnoreNew", Value("MultipleInstancesPolicy"));
        Assert.Equal("false", Value("StopIfGoingOnBatteries"));
        Assert.Single(xml.Descendants(ns + "BootTrigger"));
        Assert.Equal(2, xml.Descendants(ns + "Interval").Count(e => e.Value == "PT1M"));
        Assert.Equal(Ssh, Value("Command"));
        Assert.Contains("a<b>&'\"c", Value("Description"), StringComparison.Ordinal);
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
        "install" => WindowsTunnelScripts.BuildInstallScript(spec, Root, Ssh, @"C:\Users\o'brien\AppData\Local\x\id_ed25519"),
        "uninstall" => WindowsTunnelScripts.BuildUninstallScript(ShortId, Root),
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
    public void 安装脚本先防链接并收紧权限_here字符串结束标记顶格()
    {
        var script = Script("install", Spec()).Replace("\r\n", "\n");

        Assert.Contains("ReparsePoint", script, StringComparison.Ordinal);
        Assert.Contains("/inheritance:r", script, StringComparison.Ordinal);
        Assert.Contains("\n'@\n", script, StringComparison.Ordinal);
        Assert.Contains("'S-1-5-19', $null, 5", script, StringComparison.Ordinal);
        // 私钥只从暂存文件读取，不出现在脚本里
        Assert.DoesNotContain("PRIVATE KEY", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { @"C:\sys", @"C:\pf" }, @"C:\sys")]
    [InlineData(new[] { @"C:\pf" }, @"C:\pf")]
    [InlineData(new string[0], @"C:\sys")]
    public void 优先用系统自带OpenSSH_其次用ProgramFiles里的(string[] installed, string expected)
        => Assert.Equal(expected, WindowsTunnelHost.ResolveOpenSshDirectory(
            [@"C:\sys", @"C:\pf"], file => installed.Contains(Path.GetDirectoryName(file))));

    [Fact]
    public void 终端初始化失败只在缺少运行时时让用户安装运行时()
    {
        var missing = RemoteFlow.App.Views.Sessions.TerminalSessionView.DescribeInitializationFailure(
            new Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException());
        var other = RemoteFlow.App.Views.Sessions.TerminalSessionView.DescribeInitializationFailure(
            new UnauthorizedAccessException("拒绝访问。"));

        Assert.Contains("未安装", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("未安装", other, StringComparison.Ordinal);
        Assert.Contains("拒绝访问。", other, StringComparison.Ordinal);
        Assert.Contains("0x80070005", other, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", LocalTunnelState.NotInstalled)]
    [InlineData("1", LocalTunnelState.Stopped)]
    [InlineData("3\r\n", LocalTunnelState.Waiting)]
    [InlineData("4", LocalTunnelState.Running)]
    [InlineData("", LocalTunnelState.Unknown)]
    public void 计划任务状态值的含义(string output, LocalTunnelState expected)
        => Assert.Equal(expected, WindowsTunnelHost.ParseState(output));
}
