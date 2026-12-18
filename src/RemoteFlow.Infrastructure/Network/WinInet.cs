using System.Runtime.InteropServices;

namespace RemoteFlow.Infrastructure.Network;

/// <summary>
/// WinINet P/Invoke 封装，用于操作系统级代理设置。
/// 仅 Windows 平台有效。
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

    [DllImport(WinInetDll, SetLastError = true, CharSet = CharSet.Auto)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool InternetQueryOption(
        IntPtr hInternet,
        int dwOption,
        IntPtr lpBuffer,
        ref int dwBufferLength);

    public const int INTERNET_OPTION_PROXY = 38;
    public const int INTERNET_OPTION_SETTINGS_CHANGED = 35;
    public const int INTERNET_OPTION_REFRESH = 37;

    public const int INTERNET_OPEN_TYPE_PROXY = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct INTERNET_PROXY_INFO
    {
        public int dwAccessType;
        public IntPtr lpProxy;
        public IntPtr lpProxyBypass;
    }
}