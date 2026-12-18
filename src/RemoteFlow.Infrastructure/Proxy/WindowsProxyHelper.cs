using System.Runtime.InteropServices;
using RemoteFlow.Infrastructure.Network;

namespace RemoteFlow.Infrastructure.Proxy;

/// <summary>
/// Windows 系统代理（WinINet）读写。把 <c>127.0.0.1:port</c> 写入当前用户的
/// Internet 设置，让浏览器与多数桌面应用走指定 SOCKS/HTTP 代理；停止时恢复原值。
/// <para>仅 Windows 平台使用（由 Windows 版的 App 注册消费，不会在 macOS 上实例化）。</para>
/// </summary>
public sealed class WindowsProxyHelper
{
    private readonly object _mutex = new();
    private string? _savedProxy;
    private string? _savedBypass;

    /// <summary>当前是否已由本对象写入代理。</summary>
    public bool IsProxySet { get; private set; }

    /// <summary>
    /// 写入系统代理。首次写入时记住原设置，供 <see cref="Restore"/> 恢复；重复写入以最新值覆盖。
    /// </summary>
    /// <param name="proxyAddress">代理地址，如 "127.0.0.1:1080"。</param>
    /// <param name="bypassRules">绕过规则（No Proxy），分号分隔；空串表示不绕过。</param>
    public void SetProxy(string proxyAddress, string bypassRules)
    {
        lock (_mutex)
        {
            if (!IsProxySet)
            {
                // 记录写之前的原设置；「原本就没开代理」时 query 返回空，Restore 会写回同样为空的状态。
                (_savedProxy, _savedBypass) = QueryProxy();
                IsProxySet = true;
            }

            WriteProxy(proxyAddress, bypassRules);
        }
    }

    /// <summary>恢复写入前的系统代理设置。未写入过时不做任何事。幂等。</summary>
    public void Restore()
    {
        lock (_mutex)
        {
            if (!IsProxySet)
            {
                return;
            }

            WriteProxy(_savedProxy ?? string.Empty, _savedBypass ?? string.Empty);
            IsProxySet = false;
            _savedProxy = null;
            _savedBypass = null;
        }
    }

    /// <summary>查询当前系统代理（代理地址, 绕过规则）。读不到时返回空串。</summary>
    private static (string proxy, string bypass) QueryProxy()
    {
        var size = Marshal.SizeOf<WinInet.INTERNET_PROXY_INFO>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!WinInet.InternetQueryOption(IntPtr.Zero, WinInet.INTERNET_OPTION_PROXY, buffer, ref size))
            {
                return (string.Empty, string.Empty);
            }

            var info = Marshal.PtrToStructure<WinInet.INTERNET_PROXY_INFO>(buffer);
            return (Marshal.PtrToStringAnsi(info.lpProxy) ?? string.Empty,
                    Marshal.PtrToStringAnsi(info.lpProxyBypass) ?? string.Empty);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>写入代理设置并通知系统刷新。</summary>
    private static void WriteProxy(string proxy, string bypass)
    {
        var proxyPtr = Marshal.StringToHGlobalAnsi(proxy);
        var bypassPtr = Marshal.StringToHGlobalAnsi(bypass);
        try
        {
            var info = new WinInet.INTERNET_PROXY_INFO
            {
                dwAccessType = WinInet.INTERNET_OPEN_TYPE_PROXY,
                lpProxy = proxyPtr,
                lpProxyBypass = bypassPtr,
            };

            var size = Marshal.SizeOf<WinInet.INTERNET_PROXY_INFO>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!WinInet.InternetSetOption(IntPtr.Zero, WinInet.INTERNET_OPTION_PROXY, buffer, size))
                {
                    throw new InvalidOperationException($"设置系统代理失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            // 通知所有窗口设置已变化，并让 WinINet 立即生效（不用等浏览器重启）。
            WinInet.InternetSetOption(IntPtr.Zero, WinInet.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            WinInet.InternetSetOption(IntPtr.Zero, WinInet.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(proxyPtr);
            Marshal.FreeHGlobal(bypassPtr);
        }
    }
}
