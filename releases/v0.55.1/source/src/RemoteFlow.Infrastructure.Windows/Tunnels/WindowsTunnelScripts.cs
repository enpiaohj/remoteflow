using System.Text;
using System.Text.RegularExpressions;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>
/// 本机隧道服务的内容：<c>ssh.exe</c> 参数和提权执行的脚本。全部是纯字符串生成。
/// <para>
/// 隧道是一个 Windows 系统服务，以低权限的 LOCAL SERVICE 运行放在 <c>Program Files</c> 里的主程序副本
/// （<see cref="TunnelServiceEntry"/>），由它启动并监护系统自带的 <c>ssh.exe</c>。
/// </para>
/// </summary>
internal static partial class WindowsTunnelScripts
{
    public const string TaskFolder = "RemoteFlow";

    private const string AdminsSid = "*S-1-5-32-544";
    private const string SystemSid = "*S-1-5-18";
    private const string LocalServiceSid = "*S-1-5-19";
    private const string UsersSid = "*S-1-5-32-545";

    [GeneratedRegex(@"\A[0-9a-f]{12}\z")]
    private static partial Regex ShortIdPattern();

    [GeneratedRegex(@"\A[0-9A-Fa-f]{64}\z")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"\Assh-[A-Za-z0-9@._-]+ [A-Za-z0-9+/]+={0,2}\z|\Aecdsa-sha2-[A-Za-z0-9@._-]+ [A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex HostKeyPattern();

    public static bool IsShortId(string? value) => value is not null && ShortIdPattern().IsMatch(value);

    public static string RequireShortId(string shortId)
        => IsShortId(shortId)
            ? shortId
            : throw new ArgumentException("隧道标识格式不正确。", nameof(shortId));

    /// <summary>服务名；早期开发版的计划任务也用同一个名字。</summary>
    public static string ServiceName(string shortId) => $"remoteflow-tunnel-{RequireShortId(shortId)}";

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
        function Stop-TunnelProcess($directory) {
            $marker = [Management.Automation.WildcardPattern]::Escape($directory + '\')
            for ($i = 0; $i -lt 20; $i++) {
                $left = @(Get-CimInstance Win32_Process -Filter "Name='ssh.exe'" | Where-Object { $_.CommandLine -like "*$marker*" })
                if ($left.Count -eq 0) { return }
                $left | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
                Start-Sleep -Milliseconds 250
            }
        }
        # 早期开发版用计划任务实现，安装和卸载时一并清掉。
        function Remove-LegacyTask($name) {
            $service = New-Object -ComObject Schedule.Service
            $service.Connect()
            try { $folder = $service.GetFolder('\{{TaskFolder}}'); $task = $folder.GetTask($name) } catch { return }
            $task.Enabled = $false
            $task.Stop(0)
            $folder.DeleteTask($name, 0)
        }
        function Remove-TunnelService($name) {
            if (-not (Get-Service -Name $name -ErrorAction SilentlyContinue)) { return }
            Stop-Service -Name $name -Force -ErrorAction SilentlyContinue
            & "$env:SystemRoot\System32\sc.exe" delete $name | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "删除服务失败（sc $LASTEXITCODE）" }
            # 删除是异步的：等它真正消失，否则紧接着用同名创建会失败。
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Service -Name $name -ErrorAction SilentlyContinue)) { return }
                Start-Sleep -Milliseconds 500
            }
            throw '旧服务还没有删除完成。请关闭“服务”管理窗口后重试。'
        }
        # 没有任何隧道服务还在用的程序副本才删除。
        function Remove-UnusedBinaries($binaries) {
            if (-not (Test-Path -LiteralPath $binaries)) { return }
            $used = @(Get-CimInstance Win32_Service -Filter "Name LIKE 'remoteflow-tunnel-%'" | ForEach-Object { $_.PathName })
            Get-ChildItem -LiteralPath $binaries -Filter '*.exe' | ForEach-Object {
                $file = $_.FullName
                if (-not ($used | Where-Object { $_.IndexOf($file, [StringComparison]::OrdinalIgnoreCase) -ge 0 })) {
                    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
                }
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

    /// <summary>
    /// 服务程序副本的文件名带内容摘要：不同版本并存，更新时不用停掉其他隧道去覆盖正在运行的文件。
    /// </summary>
    public static string ServiceBinaryName(string sourceSha256)
        => Sha256Pattern().IsMatch(sourceSha256)
            ? $"RemoteFlow.TunnelService-{sourceSha256[..12].ToLowerInvariant()}.exe"
            : throw new ArgumentException("程序摘要格式不正确。", nameof(sourceSha256));

    /// <summary>服务的启动命令行。路径可能含空格，必须带引号。</summary>
    public static string BuildServiceCommandLine(string binaryPath, string shortId)
        => $"\"{binaryPath}\" {TunnelServiceEntry.Argument} {RequireShortId(shortId)}";

    public static string BuildInstallScript(
        LocalTunnelSpec spec, string root, string binaries, string sshPath, string stagedPrivateKeyPath,
        string sourceExecutable, string sourceSha256)
    {
        var directory = Path.Combine(root, spec.ShortId);
        var name = ServiceName(spec.ShortId);
        var binary = Path.Combine(binaries, ServiceBinaryName(sourceSha256));
        var config = new TunnelServiceConfig(sshPath, BuildSshArguments(spec, directory)).ToJson();
        var body = $$"""
                Initialize-Root
                $directory = {{Quote(directory)}}
                $name = {{Quote(name)}}
                $binaries = {{Quote(binaries)}}
                $binary = {{Quote(binary)}}

                # 服务程序放在 Program Files：普通用户改写不了。复制后核对摘要，与发起安装的程序必须是同一份。
                Assert-Plain $binaries
                if (-not (Test-Path -LiteralPath $binaries)) { New-Item -ItemType Directory -Path $binaries -Force | Out-Null }
                if (-not (Test-Path -LiteralPath $binary)) { Copy-Item -LiteralPath {{Quote(sourceExecutable)}} -Destination $binary }
                if ((Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash -ne {{Quote(sourceSha256.ToUpperInvariant())}}) {
                    Remove-Item -LiteralPath $binary -Force
                    throw '服务程序的内容与发起安装的程序不一致，已中止。'
                }

                Remove-LegacyTask $name
                Remove-TunnelService $name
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
                [IO.File]::WriteAllText((Join-Path $directory '{{TunnelServiceConfig.FileName}}'), {{Quote(config)}}, (New-Object Text.UTF8Encoding($false)))
                Invoke-Icacls (Join-Path $directory 'id_ed25519') /setowner '{{AdminsSid}}'
                $logs = Join-Path $directory 'logs'
                New-Item -ItemType Directory -Path $logs | Out-Null
                Invoke-Icacls $logs /grant '{{LocalServiceSid}}:(OI)(CI)M' '{{UsersSid}}:(OI)(CI)RX'

                $created = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
                    Name = $name
                    DisplayName = {{Quote($"RemoteFlow 反向隧道（{spec.DisplayName}）")}}
                    PathName = {{Quote(BuildServiceCommandLine(binary, spec.ShortId))}}
                    ServiceType = [byte]16
                    ErrorControl = [byte]1
                    StartMode = 'Automatic'
                    DesktopInteract = $false
                    StartName = 'NT AUTHORITY\LocalService'
                    StartPassword = ''
                    ServiceDependencies = [string[]]@('Tcpip', 'Dnscache')
                }
                if ($created.ReturnValue -ne 0) { throw "创建服务失败（返回值 $($created.ReturnValue)）" }
                Set-Service -Name $name -Description '由 RemoteFlow 管理的反向 SSH 隧道。请在 RemoteFlow 的“反向隧道”页中启停和卸载。'
                # 服务进程自身异常退出时由系统拉起；ssh 断开后的重连由服务程序负责。
                & "$env:SystemRoot\System32\sc.exe" failure $name reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
                Start-Service -Name $name
                Remove-UnusedBinaries $binaries
            """;
        return Preamble(root) + Wrap(body);
    }

    public static string BuildUninstallScript(string shortId, string root, string binaries)
    {
        var directory = Path.Combine(root, RequireShortId(shortId));
        var body = $$"""
                $name = {{Quote(ServiceName(shortId))}}
                Remove-LegacyTask $name
                Remove-TunnelService $name
                $directory = {{Quote(directory)}}
                Assert-Plain $root
                Assert-Plain $directory
                if (Test-Path -LiteralPath $directory) {
                    Stop-TunnelProcess $directory
                    Remove-Item -LiteralPath $directory -Recurse -Force
                }
                Assert-Plain {{Quote(binaries)}}
                Remove-UnusedBinaries {{Quote(binaries)}}
            """;
        return Preamble(root) + Wrap(body);
    }

    public static string BuildSetRunningScript(string shortId, string root, bool running)
    {
        // “停止”要在重启电脑后依然有效，因此同时改启动类型。
        var action = running
            ? "    Set-Service -Name $name -StartupType Automatic\n    Start-Service -Name $name"
            : "    Stop-Service -Name $name -Force\n    Set-Service -Name $name -StartupType Disabled";
        var body = $$"""
                $name = {{Quote(ServiceName(shortId))}}
                if (-not (Get-Service -Name $name -ErrorAction SilentlyContinue)) { throw '系统服务未安装。请点“重新安装”。' }
            {{action}}
            """;
        return Preamble(root) + Wrap(body);
    }
}
