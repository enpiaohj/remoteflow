using System.Runtime.InteropServices;

namespace RemoteFlow.Infrastructure.Network;

/// <summary>
/// WinINet P/Invoke 声明。仅用于在改写系统代理注册表后广播设置变化，
/// 让运行中的浏览器与桌面应用立即重读（注册表读写本身见 WindowsProxyHelper）。
/// </summary>
internal static class WinInet
{
    private const string WinInetDll = "wininet.dll";

    [DllImport(WinInetDll, SetLastError = true, CharSet = CharSet.Auto)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool InternetSetOption(
        IntPtr hInternet,
        int dwOption,
        IntPtr lpBuffer,
        int dwBufferLength);

    /// <summary>通知所有应用「Internet 设置已变化」（写注册表后调用）。</summary>
    public const int INTERNET_OPTION_SETTINGS_CHANGED = 35;

    /// <summary>让 WinINet 立即重读设置（与 SETTINGS_CHANGED 配套）。</summary>
    public const int INTERNET_OPTION_REFRESH = 37;
}
