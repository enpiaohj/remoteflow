using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RemoteFlow.App.Services;

/// <summary>
/// 进程即将因未处理异常终止时，在本机写一个最小转储，便于定位崩溃位置。
/// <para>
/// 只用最小转储类型（线程栈与模块列表），<b>不包含堆内存</b>，避免把密码等数据写进文件；
/// 线程栈里仍可能残留少量运行时数据，因此转储只留在本机、不自动上传，最多保留 <see cref="MaxDumps"/> 份。
/// 原生代码直接终止进程的崩溃不经过托管异常处理，这里捕获不到。
/// </para>
/// </summary>
internal static class CrashDumpWriter
{
    internal const int MaxDumps = 3;
    private const string Prefix = "RemoteFlow-crash-";

    // MiniDumpNormal | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules
    private const uint DumpType = 0x00000000 | 0x00001000 | 0x00000020;

    /// <summary>命令行开关：本程序作为辅助进程为另一个实例写转储。</summary>
    public const string HelperArgument = "--write-crash-dump";

    private static readonly TimeSpan HelperTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 崩溃进程调用：启动辅助进程为自己写转储并限时等待。<b>不能在本进程内直接写自己的转储</b>——
    /// 写转储要暂停全部线程，对自己这样做会死锁（实测测试进程挂死、转储为 0 字节），
    /// 崩溃就会变成卡死。任何失败都返回 false，不阻碍进程退出。
    /// </summary>
    public static bool RequestFromHelper(string directory)
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } executable)
            {
                return false;
            }

            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(HelperArgument);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(directory);
            using var helper = Process.Start(start);
            if (helper is null)
            {
                return false;
            }

            if (!helper.WaitForExit(HelperTimeout))
            {
                helper.Kill();
                return false;
            }

            return helper.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>辅助进程入口：返回进程退出码。只为与本程序同名的进程写转储。</summary>
    public static int RunHelper(string[] arguments)
    {
        using var self = Process.GetCurrentProcess();
        return arguments.Length == 3 && int.TryParse(arguments[1], out var processId)
               && TryWrite(processId, arguments[2], self.ProcessName) is not null
            ? 0
            : 1;
    }

    /// <summary>为<b>另一个</b>进程写转储，成功返回文件路径。</summary>
    internal static string? TryWrite(int processId, string directory, string expectedProcessName)
    {
        try
        {
            if (processId == Environment.ProcessId)
            {
                return null;
            }

            using var process = Process.GetProcessById(processId);
            if (!string.Equals(process.ProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{Prefix}{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
            bool written;
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                written = MiniDumpWriteDump(
                    process.Handle, (uint)process.Id, file.SafeFileHandle, DumpType,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (!written)
            {
                File.Delete(path);
                return null;
            }

            Prune(directory);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>只清理本类生成的转储，保留最新的几份。</summary>
    internal static void Prune(string directory)
    {
        foreach (var old in Directory.GetFiles(directory, Prefix + "*.dmp")
                     .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                     .Skip(MaxDumps))
        {
            File.Delete(old);
        }
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process, uint processId, SafeFileHandle file, uint dumpType,
        IntPtr exception, IntPtr userStream, IntPtr callback);
}

/// <summary>同一个错误短时间内反复出现时只弹一次窗，其余只记日志。</summary>
internal sealed class ErrorDialogThrottle(Func<long>? milliseconds = null)
{
    internal const int WindowMs = 60_000;

    private readonly Func<long> _now = milliseconds ?? (() => Environment.TickCount64);
    private readonly Dictionary<string, long> _shown = [];
    private bool _open;

    /// <summary>应弹窗时返回 true；弹窗关闭后调用 <see cref="Closed"/>。已有弹窗开着时一律不再弹。</summary>
    public bool TryOpen(Exception exception)
    {
        var key = exception.GetType().FullName + "|" + exception.Message;
        var now = _now();
        if (_open || (_shown.TryGetValue(key, out var last) && now - last < WindowMs))
        {
            return false;
        }

        _shown[key] = now;
        _open = true;
        return true;
    }

    public void Closed() => _open = false;

    /// <summary>进程状态已不可信的异常：不再吞掉继续运行。</summary>
    public static bool IsFatal(Exception exception)
        => exception is OutOfMemoryException or AccessViolationException or InsufficientExecutionStackException;
}
