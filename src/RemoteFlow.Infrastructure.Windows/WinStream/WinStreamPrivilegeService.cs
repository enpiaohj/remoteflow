using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面特权系统服务（<c>RemoteFlowHostService</c>，以 <c>LocalSystem</c> 运行在 Session 0）：
/// • 监控 <c>WTSGetActiveConsoleSessionId()</c> 与系统会话切换事件，在当前物理控制台会话中拉起
///   <c>RemoteFlowHostService.exe --winstream-worker</c>；
/// • 彻底解决 RDP 断开后物理屏锁屏、普通锁屏（Win+L）、UAC 安全桌面与管理员窗口 UIPI 拦截问题。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WinStreamServiceEntry
{
    public const string ServiceName = "RemoteFlowHostService";
    public const string ServiceDisplayName = "RemoteFlow 后台被控与锁屏支持服务";
    public const string ServiceDescription = "为 RemoteFlow 提供关闭主界面后 24/7 后台直连在线、开机自启被控、锁屏解锁及管理员弹窗操作支持（仅限本机通信）。";

    public const string ServiceArgument = "--winstream-service";
    public const string WorkerArgument = "--winstream-worker";
    public const string InstallArgument = "--winstream-install";
    public const string UninstallArgument = "--winstream-uninstall";

    /// <summary>系统服务安装目录（位于 Program Files，仅管理员/SYSTEM 可写，杜绝本地提权 LPE 风险）。</summary>
    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteFlow", "HostService");

    public static string InstalledExePath => Path.Combine(InstallDirectory, "RemoteFlowHostService.exe");

    public static string LogFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteFlow", "HostService", "service.log");

    public static bool IsWinStreamServiceCommand(string[] args)
        => args.Length > 0 && args[0] is ServiceArgument or WorkerArgument or InstallArgument or UninstallArgument;

    public static int Run(string[] args, Func<CancellationToken, Action<string>, Task>? residentP2pRunner = null)
    {
        if (args.Length == 0) return 1;
        return args[0] switch
        {
            ServiceArgument => RunWindowsService(residentP2pRunner),
            WorkerArgument => WinStreamConsoleWorker.Run(AppendLog),
            InstallArgument => RunInstallCommand(args.Length > 1 ? args[1] : null),
            UninstallArgument => RunUninstallCommand(),
            _ => 1,
        };
    }

    private static int RunWindowsService(Func<CancellationToken, Action<string>, Task>? residentP2pRunner)
    {
        if (Environment.UserInteractive) return 3;
        ServiceBase.Run(new WinStreamWindowsService(residentP2pRunner));
        return 0;
    }

    /// <summary>查询服务安装、运行与版本同步状态（普通用户权限也可安全调用）。</summary>
    public static (bool IsInstalled, bool IsRunning) GetStatus()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            var status = sc.Status;
            return (true, status == ServiceControllerStatus.Running);
        }
        catch (InvalidOperationException)
        {
            return (false, false);
        }
        catch
        {
            return (false, false);
        }
    }

    /// <summary>
    /// 判断服务是否尚未安装、未运行或已安装的二进制与当前 RemoteFlow 版本不一致（用于启动时无感一次性安装/升级）。
    /// </summary>
    public static bool NeedsInstallOrUpdate()
    {
        var (installed, running) = GetStatus();
        if (!installed || !running) return true;
        try
        {
            var curPath = Environment.ProcessPath;
            var dstPath = InstalledExePath;
            if (string.IsNullOrWhiteSpace(curPath) || !File.Exists(curPath) || !File.Exists(dstPath))
                return true;
            if (string.Equals(Path.GetFullPath(curPath), Path.GetFullPath(dstPath), StringComparison.OrdinalIgnoreCase))
                return false;
            var curVer = FileVersionInfo.GetVersionInfo(curPath).ProductVersion ?? string.Empty;
            var dstVer = FileVersionInfo.GetVersionInfo(dstPath).ProductVersion ?? string.Empty;
            if (!string.Equals(curVer, dstVer, StringComparison.Ordinal))
                return true;
            return new FileInfo(curPath).Length != new FileInfo(dstPath).Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>一键安装（或更新）并启动系统服务：当前已管理员则直接执行，否则弹一次 UAC 提权执行。</summary>
    public static async Task<(bool Ok, string Message)> InstallOrUpdateAsync(CancellationToken ct = default)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            return (false, "无法定位当前 RemoteFlow 可执行文件路径。");

        if (IsCurrentProcessElevated())
        {
            var code = await Task.Run(() => RunInstallCommand(currentExe), ct).ConfigureAwait(false);
            return code == 0
                ? (true, "锁屏与系统弹窗支持服务已安装并启动。")
                : (false, $"服务安装失败（退出码 {code}），详见日志 {LogFilePath}");
        }

        return await RunElevatedSelfAsync($"{InstallArgument} \"{currentExe}\"", ct).ConfigureAwait(false);
    }

    /// <summary>一键停止并卸载系统服务。</summary>
    public static async Task<(bool Ok, string Message)> UninstallAsync(CancellationToken ct = default)
    {
        if (IsCurrentProcessElevated())
        {
            var code = await Task.Run(RunUninstallCommand, ct).ConfigureAwait(false);
            return code == 0
                ? (true, "锁屏与系统弹窗支持服务已卸载。")
                : (false, $"服务卸载失败（退出码 {code}）。");
        }

        return await RunElevatedSelfAsync(UninstallArgument, ct).ConfigureAwait(false);
    }

    private static async Task<(bool Ok, string Message)> RunElevatedSelfAsync(string arguments, CancellationToken ct)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return (false, "无法定位当前程序路径。");
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (proc is null) return (false, "未能启动管理员提权进程。");
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return proc.ExitCode == 0
                ? (true, "操作成功。")
                : (false, $"服务操作失败（退出码 {proc.ExitCode}）。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            return (false, "已取消管理员授权。");
        }
        catch (Exception ex)
        {
            return (false, $"请求管理员权限失败：{ex.Message}");
        }
    }

    private static int RunInstallCommand(string? sourceExePath)
    {
        try
        {
            var src = !string.IsNullOrWhiteSpace(sourceExePath) && File.Exists(sourceExePath)
                ? sourceExePath
                : Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
            {
                AppendLog("安装失败：未找到源可执行文件。");
                return 11;
            }

            // 1. 若旧服务正在运行，先停止以释放原 EXE 文件锁。
            StopServiceIfRunning();

            // 2. 复制单文件 EXE 至仅管理员可写的 Program Files 目录（避免普通用户篡改引发本地提权）。
            Directory.CreateDirectory(InstallDirectory);
            var dst = InstalledExePath;
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(src, dst, overwrite: true);
            }

            // 3. 注册或更新 Windows 服务（LocalSystem，自动启动，异常自动重启）。
            var binPath = $"\"{dst}\" {ServiceArgument}";
            var (installed, _) = GetStatus();
            if (!installed)
            {
                var r = RunScCreate(ServiceName, binPath, ServiceDisplayName);
                if (r != 0)
                {
                    AppendLog($"sc create 失败：code={r}");
                    return 12;
                }
            }
            else
            {
                RunScConfig(ServiceName, binPath, ServiceDisplayName);
            }

            RunSc($"description {ServiceName} \"{ServiceDescription}\"");
            RunSc($"failure {ServiceName} reset= 86400 actions= restart/3000/restart/5000/restart/10000");

            // 允许 LocalSystem 服务通过 SendSAS(false) 向锁屏发送 Ctrl+Alt+Del（仅在未开启时设为 1，保留已有更高值 3）。
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
                if (key is not null)
                {
                    var cur = key.GetValue("SoftwareSASGeneration") is int v ? v : 0;
                    if (cur < 1) key.SetValue("SoftwareSASGeneration", 1, Microsoft.Win32.RegistryValueKind.DWord);
                }
            }
            catch { }

            // 4. 静默预安装 SignPath 签名的 IddCx 虚拟显示驱动（默认保持禁用、零幽灵屏，合盖远控时秒级启用），
            //    以及 EV 签名的 FakerInput 虚拟 HID 键鼠驱动（向 DirectInput / 游戏提供硬件级键鼠注入，对标 UU 远程）。
            WinStreamVirtualDisplayManager.EnsureInstalled(AppendLog);
            WinStreamVirtualHidManager.EnsureInstalled(AppendLog);

            // 4.5 放行 Windows 高速画面 TCP 隧道端口（15910），供局域网直连或经 SSH 跳转主机高速转发。
            EnsureWinStreamFirewallRule(allow: true);

            // 5. 启动服务并等待进入 Running 状态。
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }
            AppendLog("RemoteFlowHostService 安装并启动成功。");
            return 0;
        }
        catch (Exception ex)
        {
            AppendLog($"安装服务异常：{ex}");
            return 19;
        }
    }

    private static int RunUninstallCommand()
    {
        try
        {
            EnsureWinStreamFirewallRule(allow: false);
            WindowsResidentP2pProtocol.DeleteEncryptedBundle();
            WinStreamVirtualDisplayManager.Uninstall(AppendLog);
            WinStreamVirtualHidManager.Uninstall(AppendLog);
            StopServiceIfRunning();
            RunSc($"delete {ServiceName}");
            // 稍等 SCM 释放进程句柄后再清理目录。
            Thread.Sleep(500);
            try
            {
                if (Directory.Exists(InstallDirectory))
                    Directory.Delete(InstallDirectory, recursive: true);
            }
            catch { }
            AppendLog("RemoteFlowHostService 已卸载。");
            return 0;
        }
        catch (Exception ex)
        {
            AppendLog($"卸载服务异常：{ex}");
            return 29;
        }
    }

    private static void StopServiceIfRunning()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
            }
        }
        catch { }
    }

    private static void EnsureWinStreamFirewallRule(bool allow)
    {
        try
        {
            const string ruleName = "RemoteFlow WinStream TCP";
            RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
            if (allow)
            {
                RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={RemoteFlow.P2p.WinStreamTcpChannel.DefaultTcpPort}");
            }
        }
        catch { }
    }

    private static void RunNetsh(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        p?.WaitForExit(8_000);
    }

    private static int RunSc(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (p is null) return -1;
        p.WaitForExit(15_000);
        return p.ExitCode;
    }

    private static int RunScCreate(string name, string binPath, string displayName)
    {
        using var p = new Process();
        p.StartInfo.FileName = "sc.exe";
        p.StartInfo.UseShellExecute = false;
        p.StartInfo.CreateNoWindow = true;
        p.StartInfo.ArgumentList.Add("create");
        p.StartInfo.ArgumentList.Add(name);
        p.StartInfo.ArgumentList.Add("binPath=");
        p.StartInfo.ArgumentList.Add(binPath);
        p.StartInfo.ArgumentList.Add("start=");
        p.StartInfo.ArgumentList.Add("auto");
        p.StartInfo.ArgumentList.Add("DisplayName=");
        p.StartInfo.ArgumentList.Add(displayName);
        p.Start();
        p.WaitForExit(15_000);
        return p.ExitCode;
    }

    private static int RunScConfig(string name, string binPath, string displayName)
    {
        using var p = new Process();
        p.StartInfo.FileName = "sc.exe";
        p.StartInfo.UseShellExecute = false;
        p.StartInfo.CreateNoWindow = true;
        p.StartInfo.ArgumentList.Add("config");
        p.StartInfo.ArgumentList.Add(name);
        p.StartInfo.ArgumentList.Add("binPath=");
        p.StartInfo.ArgumentList.Add(binPath);
        p.StartInfo.ArgumentList.Add("start=");
        p.StartInfo.ArgumentList.Add("auto");
        p.StartInfo.ArgumentList.Add("DisplayName=");
        p.StartInfo.ArgumentList.Add(displayName);
        p.Start();
        p.WaitForExit(15_000);
        return p.ExitCode;
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    internal static void AppendLog(string message)
    {
        try
        {
            var path = LogFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
            {
                File.Move(path, path + ".1", overwrite: true);
            }
            File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {message}{Environment.NewLine}");
        }
        catch { }
    }

    private sealed class WinStreamWindowsService : ServiceBase
    {
        private readonly Func<CancellationToken, Action<string>, Task>? _residentP2pRunner;
        private CancellationTokenSource? _cts;
        private Task? _supervisorTask;
        private Task? _residentP2pTask;
        private readonly AutoResetEvent _sessionSignal = new(false);
        private readonly object _workerLock = new();
        private Process? _workerProc;
        private uint _workerSessionId = 0xFFFFFFFF;
        private long _pauseSpawnUntilTicks;

        public WinStreamWindowsService(Func<CancellationToken, Action<string>, Task>? residentP2pRunner = null)
        {
            _residentP2pRunner = residentP2pRunner;
            ServiceName = WinStreamServiceEntry.ServiceName;
            CanHandleSessionChangeEvent = true;
            CanShutdown = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            AppendLog("RemoteFlowHostService 正在启动…");
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _supervisorTask = Task.Run(() => SuperviseConsoleWorkerAsync(ct), CancellationToken.None);
            if (_residentP2pRunner is not null)
            {
                _residentP2pTask = Task.Run(async () =>
                {
                    try
                    {
                        await _residentP2pRunner(ct, AppendLog).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        AppendLog($"常驻 P2P 被控服务异常退出：{ex}");
                    }
                }, CancellationToken.None);
            }
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            AppendLog($"收到系统会话事件：{changeDescription.Reason} (session={changeDescription.SessionId})");
            // 关键防 LSM 死锁：控制台断开/注销/登录/解锁切换瞬间立刻终止旧 Worker 并暂停 800ms，
            // 让 Windows 本地会话管理器（LSM）无任何外部句柄干扰地完成 Session 切换，然后再在目标控制台拉起新 Worker。
            if (changeDescription.Reason is SessionChangeReason.ConsoleDisconnect
                or SessionChangeReason.SessionLogoff
                or SessionChangeReason.SessionLogon
                or SessionChangeReason.SessionUnlock
                or SessionChangeReason.ConsoleConnect)
            {
                KillWorkerLocked();
                Volatile.Write(ref _pauseSpawnUntilTicks, Environment.TickCount64 + 800);
            }
            // 安全红线：严禁在 Session 0 的 RemoteConnect 回调中异步调用 CM_Disable_DevNode(MttVDD)！
            // 否则在 RDP 接管会话瞬间抽走虚拟显示适配器会触发 Win32k/LSM Event ID 20 (0xD0000001) 4 分钟登录阻塞。
            _sessionSignal.Set();
        }

        protected override void OnStop()
        {
            // 仅在物理屏在线（未合盖）时安全休眠虚拟屏；合盖停止服务不抽空控制台唯一显示输出。
            WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(AppendLog);
            StopSupervisor();
        }

        protected override void OnShutdown()
        {
            WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(AppendLog);
            StopSupervisor();
        }

        private void KillWorkerLocked()
        {
            Process? procToKill;
            lock (_workerLock)
            {
                procToKill = _workerProc;
                _workerProc = null;
                _workerSessionId = 0xFFFFFFFF;
            }
            if (procToKill is null) return;
            try
            {
                if (!procToKill.HasExited)
                {
                    procToKill.Kill(entireProcessTree: true);
                    // 等待旧 Worker 完全退出释放命名管道与桌面句柄，杜绝新 Worker 启动后出现「所有的管道范例都在使用中」。
                    procToKill.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                try { procToKill.Dispose(); } catch { }
            }
        }

        private void CleanupOrphanWorkers(string exePath)
        {
            var myPid = Environment.ProcessId;
            var procName = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrWhiteSpace(procName)) return;
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (p.Id == myPid) continue;
                        // 仅清理同样以 SYSTEM 运行在不同/残留会话上的孤儿 Worker（服务自身在 Session 0，Worker 在控制台会话 >= 1）。
                        if (p.SessionId <= 0) continue;
                        string? pPath = null;
                        try { pPath = p.MainModule?.FileName; } catch { }
                        if (!string.Equals(pPath, exePath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!p.HasExited)
                        {
                            AppendLog($"清理残留孤儿 Worker（PID={p.Id}，session={p.SessionId}）以释放命名管道");
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(1000);
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }
        }

        private void StopSupervisor()
        {
            AppendLog("RemoteFlowHostService 正在停止…");
            _cts?.Cancel();
            KillWorkerLocked();
            _sessionSignal.Set();
            try { _residentP2pTask?.Wait(TimeSpan.FromSeconds(5)); } catch { }
            try { _supervisorTask?.Wait(TimeSpan.FromSeconds(8)); } catch { }
            _cts?.Dispose();
            _cts = null;
        }

        private async Task SuperviseConsoleWorkerAsync(CancellationToken ct)
        {
            try
            {
                var exePath = Environment.ProcessPath ?? InstalledExePath;
                while (!ct.IsCancellationRequested)
                {
                    var pauseUntil = Volatile.Read(ref _pauseSpawnUntilTicks);
                    var now = Environment.TickCount64;
                    if (pauseUntil > now)
                    {
                        var waitMs = (int)Math.Min(pauseUntil - now, 500);
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    var consoleSid = WTSGetActiveConsoleSessionId();
                    if (consoleSid == 0xFFFFFFFF)
                    {
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        continue;
                    }

                    bool needSpawn;
                    lock (_workerLock)
                    {
                        var alive = _workerProc is not null && !_workerProc.HasExited;
                        needSpawn = !alive || _workerSessionId != consoleSid;
                    }

                    if (needSpawn)
                    {
                        KillWorkerLocked();
                        CleanupOrphanWorkers(exePath);
                        if (TrySpawnSystemProcessInSession(exePath, $"\"{exePath}\" {WorkerArgument}", consoleSid, out var pid))
                        {
                            try
                            {
                                lock (_workerLock)
                                {
                                    _workerProc = Process.GetProcessById(pid);
                                    _workerSessionId = consoleSid;
                                }
                                AppendLog($"已在物理控制台会话 {consoleSid} 拉起 SYSTEM Worker（PID={pid}）");
                            }
                            catch (Exception ex)
                            {
                                AppendLog($"绑定 Worker PID={pid} 失败：{ex.Message}");
                            }
                        }
                        else
                        {
                            AppendLog($"在会话 {consoleSid} 拉起 SYSTEM Worker 失败（err={Marshal.GetLastWin32Error()}），2 秒后重试");
                            await Task.Delay(2000, ct).ConfigureAwait(false);
                            continue;
                        }
                    }

                    // 每 1 秒巡检一次或收到 OnSessionChange 立即唤醒。
                    _sessionSignal.WaitOne(1000);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppendLog($"服务监护循环异常：{ex}");
            }
            finally
            {
                KillWorkerLocked();
            }
        }
    }

    private static bool TrySpawnSystemProcessInSession(string exePath, string commandLine, uint sessionId, out int processId)
    {
        processId = 0;
        IntPtr selfToken = IntPtr.Zero;
        IntPtr dupToken = IntPtr.Zero;
        try
        {
            const uint TokenAllAccess = 0xF01FF;
            const int SecurityIdentification = 1;
            const int TokenPrimary = 1;
            const int TokenSessionId = 12;
            const uint CreateNoWindow = 0x08000000;
            const uint CreateUnicodeEnvironment = 0x00000400;

            if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out selfToken))
                return false;

            if (!DuplicateTokenEx(selfToken, TokenAllAccess, IntPtr.Zero, SecurityIdentification, TokenPrimary, out dupToken))
                return false;

            if (!SetTokenInformation(dupToken, TokenSessionId, ref sessionId, sizeof(uint)))
                return false;

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
            };

            if (!CreateProcessAsUserW(
                dupToken,
                exePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CreateNoWindow | CreateUnicodeEnvironment,
                IntPtr.Zero,
                Path.GetDirectoryName(exePath),
                ref si,
                out var pi))
            {
                return false;
            }

            processId = (int)pi.dwProcessId;
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        finally
        {
            if (dupToken != IntPtr.Zero) CloseHandle(dupToken);
            if (selfToken != IntPtr.Zero) CloseHandle(selfToken);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, ref uint tokenInformation, uint tokenInformationLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken, string? lpApplicationName, string? lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
