using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteFlow.Infrastructure.Proxy;

internal static partial class ProxyEnvironmentNotification
{
    // HWND_BROADCAST 的 timeout 是「每个窗口」而非总时限。优先通知 Explorer，再在剩余预算内通知其他窗口。
    internal static void Broadcast()
    {
        var timer = Stopwatch.StartNew();
        var shell = GetShellWindow();
        if (shell != 0) Send(shell);
        EnumWindows((window, _) =>
        {
            if (window != shell) Send(window);
            return timer.ElapsedMilliseconds < 1000;
        }, 0);

        void Send(nint window)
        {
            var remaining = 1000 - timer.ElapsedMilliseconds;
            // 同一线程的窗口会直接调用 WndProc，Windows 对它不执行超时。本进程不必重新继承环境。
            GetWindowThreadProcessId(window, out var pid);
            if (remaining > 0 && pid != Environment.ProcessId)
                SendMessageTimeoutW(window, 0x001A, 0, "Environment", 0x0003 /* SMTO_BLOCK | SMTO_ABORTIFHUNG */,
                    (uint)Math.Min(remaining, 100), out _);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial nint GetShellWindow();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint pid);
    private delegate bool EnumProc(nint window, nint data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, nint data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint win, uint msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);
}
