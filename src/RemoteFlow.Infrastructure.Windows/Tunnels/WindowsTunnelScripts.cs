using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>
/// 本机隧道服务的内容：<c>ssh.exe</c> 参数、计划任务定义和提权执行的脚本。全部是纯字符串生成。
/// <para>
/// “服务”用开机启动的计划任务实现：以低权限的 LOCAL SERVICE 运行系统自带、有微软签名的
/// <c>ssh.exe</c>，无需登录；进程退出后由每分钟一次的触发器拉起。不引入需要分发和更新的自有服务程序。
/// </para>
/// </summary>
internal static partial class WindowsTunnelScripts
{
    public const string TaskFolder = "RemoteFlow";

    private const string AdminsSid = "*S-1-5-32-544";
    private const string SystemSid = "*S-1-5-18";
    private const string LocalServiceSid = "*S-1-5-19";
    private const string UsersSid = "*S-1-5-32-545";

    /// <summary>任务权限：管理员和系统可管理；已登录用户只读，界面不提权也能查状态。</summary>
    private const string TaskSddl = "D:(A;;FA;;;BA)(A;;FA;;;SY)(A;;GR;;;AU)";

    [GeneratedRegex(@"\A[0-9a-f]{12}\z")]
    private static partial Regex ShortIdPattern();

    [GeneratedRegex(@"\Assh-[A-Za-z0-9@._-]+ [A-Za-z0-9+/]+={0,2}\z|\Aecdsa-sha2-[A-Za-z0-9@._-]+ [A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex HostKeyPattern();

    public static string RequireShortId(string shortId)
        => ShortIdPattern().IsMatch(shortId)
            ? shortId
            : throw new ArgumentException("隧道标识格式不正确。", nameof(shortId));

    public static string TaskName(string shortId) => $"remoteflow-tunnel-{RequireShortId(shortId)}";

    private static void Check(LocalTunnelSpec spec)
    {
        RequireShortId(spec.ShortId);
        var valid = TunnelValidation.IsValidHost(spec.RelayHost)
            && TunnelValidation.IsValidUserName(spec.RelayUser)
            && spec.RelayPort is > 0 and <= 65535
            && HostKeyPattern().IsMatch(spec.RelayHostKey)
            && spec.Forwards.Count is > 0 and <= TunnelValidation.MaxForwards
            && spec.Forwards.All(f => TunnelValidation.IsValidHost(f.TargetHost.Trim())
                && f.TargetPort is > 0 and <= 65535
                && f.ListenPort is >= TunnelValidation.MinListenPort and <= 65535);
        if (!valid)
        {
            throw new ArgumentException("隧道配置含有不允许的值。", nameof(spec));
        }
    }

    /// <summary>known_hosts 里固定中转服务器公钥的一行。</summary>
    public static string BuildKnownHostsLine(LocalTunnelSpec spec)
    {
        Check(spec);
        var name = spec.RelayPort == 22 ? spec.RelayHost : $"[{spec.RelayHost}]:{spec.RelayPort}";
        return $"{name} {spec.RelayHostKey}";
    }

    /// <summary><c>ssh.exe</c> 的完整参数。<paramref name="directory"/> 是本隧道的数据目录。</summary>
    public static string BuildSshArguments(LocalTunnelSpec spec, string directory)
    {
        Check(spec);
        string File(string name) => Path.Combine(directory, name);

        // UserKnownHostsFile 按空格分隔多个文件，路径含空格时要在引号里再套一层引号。
        var arguments = new StringBuilder()
            .Append("-F NUL -N -T")
            .Append(" -E \"").Append(File(@"logs\ssh.log")).Append('"')
            .Append(" -o BatchMode=yes")
            .Append(" -o ExitOnForwardFailure=yes")
            .Append(" -o ServerAliveInterval=30 -o ServerAliveCountMax=3")
            .Append(" -o ConnectTimeout=20")
            .Append(" -o StrictHostKeyChecking=yes")
            .Append(" -o UserKnownHostsFile=\"\\\"").Append(File("known_hosts")).Append("\\\"\"")
            .Append(" -o GlobalKnownHostsFile=NUL")
            .Append(" -o IdentitiesOnly=yes -o IdentityAgent=none")
            .Append(" -i \"").Append(File("id_ed25519")).Append('"')
            .Append(" -p ").Append(spec.RelayPort);
        // Windows 版 ssh.exe 连接转发目标时，若名称先解析出 IPv6 地址而服务只监听 IPv4，
        // 它会在连接尚未完成时就报告成功并随即关闭通道，也不再尝试 IPv4（实测 9.5p2，目标填 localhost 即复现）。
        // 内网计算机名常先解析出 IPv6，因此只要没有任何地方直接填写 IPv6 地址，就限定使用 IPv4。
        if (!spec.RelayHost.Contains(':') && spec.Forwards.All(f => !f.TargetHost.Contains(':')))
        {
            arguments.Append(" -o AddressFamily=inet");
        }

        foreach (var forward in spec.Forwards)
        {
            arguments.Append(" -R 127.0.0.1:").Append(forward.ListenPort)
                .Append(':').Append(TunnelValidation.FormatHost(forward.TargetHost.Trim()))
                .Append(':').Append(forward.TargetPort);
        }

        // 用户名单独用 -l 传：域账号形式的用户名自身可能带 @。
        return arguments.Append(" -l ").Append(spec.RelayUser).Append(' ').Append(spec.RelayHost).ToString();
    }

    public static string BuildTaskXml(LocalTunnelSpec spec, string sshPath, string directory)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement Element(string name, params object[] content) => new(ns + name, content);

        // 两个触发器都每分钟重复：开机触发覆盖重启之后；时间触发让刚安装好的任务不用等重启就能自动拉起。
        XElement Repetition() => Element("Repetition", Element("Interval", "PT1M"), Element("StopAtDurationEnd", "false"));

        var task = Element("Task",
            new XAttribute("version", "1.4"),
            Element("RegistrationInfo",
                Element("Description", $"RemoteFlow 反向隧道“{spec.DisplayName}”。请在 RemoteFlow 中管理。")),
            Element("Triggers",
                Element("BootTrigger", Repetition(), Element("Enabled", "true")),
                Element("TimeTrigger", Repetition(), Element("StartBoundary", "2026-01-01T00:00:00"), Element("Enabled", "true"))),
            Element("Principals",
                Element("Principal", new XAttribute("id", "Author"),
                    Element("UserId", "S-1-5-19"), Element("RunLevel", "LeastPrivilege"))),
            Element("Settings",
                Element("MultipleInstancesPolicy", "IgnoreNew"),
                Element("DisallowStartIfOnBatteries", "false"),
                Element("StopIfGoingOnBatteries", "false"),
                Element("AllowHardTerminate", "true"),
                Element("StartWhenAvailable", "true"),
                Element("RunOnlyIfNetworkAvailable", "false"),
                Element("IdleSettings", Element("StopOnIdleEnd", "false"), Element("RestartOnIdle", "false")),
                Element("AllowStartOnDemand", "true"),
                Element("Enabled", "true"),
                Element("RunOnlyIfIdle", "false"),
                Element("ExecutionTimeLimit", "PT0S"),
                Element("Priority", "7")),
            Element("Actions", new XAttribute("Context", "Author"),
                Element("Exec",
                    Element("Command", sshPath),
                    Element("Arguments", BuildSshArguments(spec, directory)))));
        return task.ToString();
    }

    /// <summary>PowerShell 单引号字符串。单引号写两个；弯引号在 PowerShell 里同样算引号，一并处理。</summary>
    internal static string Quote(string value)
    {
        var builder = new StringBuilder("'");
        foreach (var c in value)
        {
            builder.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                builder.Append(c);
            }
        }

        return builder.Append('\'').ToString();
    }

    /// <summary>
    /// 提权脚本的公共开头。ProgramData 下普通用户默认可以建目录，因此动手前先拒绝链接、
    /// 接管所有权并重置权限，避免事先放好的目录或链接把管理员的写入引到别处。
    /// 失败原因写到受保护目录里的 <c>last-error.txt</c>，不写到用户可控的路径。
    /// </summary>
    private static string Preamble(string root) => $$"""
        $ErrorActionPreference = 'Stop'
        $root = {{Quote(root)}}
        function Assert-Plain($path) {
            if (Test-Path -LiteralPath $path) {
                if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "目录是链接，已中止：$path" }
            }
        }
        function Invoke-Icacls {
            & "$env:SystemRoot\System32\icacls.exe" @args | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "设置权限失败（icacls $LASTEXITCODE）" }
        }
        function Protect($path, [string[]]$grants) {
            Assert-Plain $path
            Invoke-Icacls $path /setowner '{{AdminsSid}}'
            Invoke-Icacls $path /reset
            Invoke-Icacls $path /inheritance:r /grant:r @grants
        }
        function Get-TaskFolder([switch]$Create) {
            $service = New-Object -ComObject Schedule.Service
            $service.Connect()
            try { return $service.GetFolder('\{{TaskFolder}}') }
            catch { if ($Create) { return $service.GetFolder('\').CreateFolder('{{TaskFolder}}') } return $null }
        }
        function Remove-TunnelTask($name) {
            $folder = Get-TaskFolder
            if ($null -eq $folder) { return }
            try { $task = $folder.GetTask($name) } catch { return }
            $task.Enabled = $false
            $task.Stop(0)
            $folder.DeleteTask($name, 0)
        }
        function Stop-TunnelProcess($directory) {
            $marker = [Management.Automation.WildcardPattern]::Escape($directory + '\')
            for ($i = 0; $i -lt 20; $i++) {
                $left = @(Get-CimInstance Win32_Process -Filter "Name='ssh.exe'" | Where-Object { $_.CommandLine -like "*$marker*" })
                if ($left.Count -eq 0) { return }
                $left | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
                Start-Sleep -Milliseconds 250
            }
        }
        function Initialize-Root {
            $parent = Split-Path $root -Parent
            # 父目录也要接管：谁拥有父目录，谁就能把下面的目录改名换掉。
            foreach ($path in $parent, $root) {
                Assert-Plain $path
                if (-not (Test-Path -LiteralPath $path)) { New-Item -ItemType Directory -Path $path | Out-Null }
                Protect $path @('{{AdminsSid}}:(OI)(CI)F', '{{SystemSid}}:(OI)(CI)F', '{{LocalServiceSid}}:(RX)', '{{UsersSid}}:(RX)')
            }
        }

        """;

    private static string Wrap(string body) => $$"""
        try {
        {{body}}
            exit 0
        }
        catch {
            try { Set-Content -LiteralPath (Join-Path $root 'last-error.txt') -Value $_.Exception.Message -Encoding UTF8 } catch { }
            exit 1
        }
        """;

    public static string BuildInstallScript(
        LocalTunnelSpec spec, string root, string sshPath, string stagedPrivateKeyPath)
    {
        var directory = Path.Combine(root, spec.ShortId);
        var name = TaskName(spec.ShortId);
        var xml = BuildTaskXml(spec, sshPath, directory);
        var body = $$"""
                Initialize-Root
                $directory = {{Quote(directory)}}
                $name = {{Quote(name)}}
                Remove-TunnelTask $name
                Assert-Plain $directory
                if (Test-Path -LiteralPath $directory) {
                    Stop-TunnelProcess $directory
                    Remove-Item -LiteralPath $directory -Recurse -Force
                }
                New-Item -ItemType Directory -Path $directory | Out-Null
                Protect $directory @('{{AdminsSid}}:(OI)(CI)F', '{{SystemSid}}:(OI)(CI)F', '{{LocalServiceSid}}:(OI)(CI)RX')
                # 重新写出文件内容而不是移动文件：新文件继承上面的权限，不带暂存目录里的旧权限。
                [IO.File]::WriteAllBytes((Join-Path $directory 'id_ed25519'), [IO.File]::ReadAllBytes({{Quote(stagedPrivateKeyPath)}}))
                [IO.File]::WriteAllText((Join-Path $directory 'known_hosts'), {{Quote(BuildKnownHostsLine(spec))}} + "`n", [Text.Encoding]::ASCII)
                Invoke-Icacls (Join-Path $directory 'id_ed25519') /setowner '{{AdminsSid}}'
                $logs = Join-Path $directory 'logs'
                New-Item -ItemType Directory -Path $logs | Out-Null
                Invoke-Icacls $logs /grant '{{LocalServiceSid}}:(OI)(CI)M' '{{UsersSid}}:(OI)(CI)RX'
                $xml = @'
            {{"\n"}}{{xml}}
            '@
                $folder = Get-TaskFolder -Create
                $task = $folder.RegisterTask($name, $xml.Trim(), 6, 'S-1-5-19', $null, 5, '{{TaskSddl}}')
                $task.Run($null) | Out-Null
            """;
        return Preamble(root) + Wrap(body);
    }

    public static string BuildUninstallScript(string shortId, string root)
    {
        var directory = Path.Combine(root, RequireShortId(shortId));
        var body = $$"""
                Remove-TunnelTask {{Quote(TaskName(shortId))}}
                $directory = {{Quote(directory)}}
                Assert-Plain $root
                Assert-Plain $directory
                if (Test-Path -LiteralPath $directory) {
                    Stop-TunnelProcess $directory
                    Remove-Item -LiteralPath $directory -Recurse -Force
                }
            """;
        return Preamble(root) + Wrap(body);
    }

    public static string BuildSetRunningScript(string shortId, string root, bool running)
    {
        var directory = Path.Combine(root, RequireShortId(shortId));
        var action = running
            ? "    $task.Enabled = $true\n    $task.Run($null) | Out-Null"
            : $"    $task.Enabled = $false\n    $task.Stop(0)\n    Stop-TunnelProcess {Quote(directory)}";
        var body = $$"""
                $folder = Get-TaskFolder
                if ($null -eq $folder) { throw '服务未安装。' }
                $task = $folder.GetTask({{Quote(TaskName(shortId))}})
            {{action}}
            """;
        return Preamble(root) + Wrap(body);
    }
}
