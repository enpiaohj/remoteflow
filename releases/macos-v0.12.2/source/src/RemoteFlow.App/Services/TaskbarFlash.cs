using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RemoteFlow.App.Services;

/// <summary>闪烁任务栏按钮提示用户查看；窗口回到前台时系统自动停止。</summary>
internal static partial class TaskbarFlash
{
    private const uint FlashTray = 0x00000002;
    private const uint FlashUntilForeground = 0x0000000C;

    public static void Flash(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == nint.Zero)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = FlashTray | FlashUntilForeground,
            Count = uint.MaxValue,
            Timeout = 0,
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashInfo info);
}
