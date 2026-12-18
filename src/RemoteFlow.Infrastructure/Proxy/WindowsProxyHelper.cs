using Microsoft.Win32;
using RemoteFlow.Infrastructure.Network;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Proxy;

/// <summary>
/// Windows 系统代理（WinINet / Internet Settings）读写。
/// <para>
/// 直接读写注册表 <c>HKCU\...\Internet Settings</c>（v2rayN 等代理工具同款做法），
/// 再用 WinINet 的 SETTINGS_CHANGED / REFRESH 通知运行中的应用立即重读。
/// 不用 InternetQueryOption 读 INTERNET_OPTION_PROXY：它要求调用方按文档分配
/// 「结构体 + 字符串」的大缓冲区，分配不足时读出的原值是坏的（v0.47.0-rc.1 恢复
/// 失败、Win32 错误 87 的根因）。
/// </para>
/// <para>
/// 兼容性约定：启用前先保存原状态（ProxyEnable / ProxyServer / ProxyOverride /
/// AutoConfigURL），停止时逐项写回。绕过列表与原有列表<b>合并</b>（不替换），
/// 公司域名等既有直连规则不受影响；存在 PAC 脚本时临时移除 AutoConfigURL
/// （否则手动代理被浏览器忽略），停止时写回。
/// </para>
/// <para>仅 Windows 平台使用（由 Windows 版 App 注册消费，不会在 macOS 上实例化）。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProxyHelper
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>启用前的系统代理状态快照。仅成功保存过时非 null。</summary>
    private SavedProxy? _saved;

    /// <summary>当前是否已由本对象写入代理。</summary>
    public bool IsProxySet => _saved is not null;

    /// <summary>检测当前系统是否已有生效的代理设置（手动代理或 PAC）。
    /// 启用 SSH 代理会临时替换它，停止时恢复；返回给 UI 做启用前确认。</summary>
    public static string? DescribeExistingProxy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey);
        if (key is null)
        {
            return null;
        }

        var enabled = key.GetValue("ProxyEnable") is int on && on == 1;
        var server = key.GetValue("ProxyServer") as string;
        if (enabled && !string.IsNullOrWhiteSpace(server))
        {
            return $"系统已启用手动代理（{server}）";
        }

        if (key.GetValue("AutoConfigURL") is string pac && !string.IsNullOrWhiteSpace(pac))
        {
            return $"系统配置了自动代理脚本（PAC）：{pac}";
        }

        return null;
    }

    /// <summary>
    /// 启用系统代理。首次调用保存原状态，停止时 <see cref="Restore"/> 逐项写回。
    /// </summary>
    /// <param name="proxyAddress">代理地址，如 "socks=127.0.0.1:1080"（裸 host:port 是 HTTP 代理语义，不能用于 SOCKS 服务）。</param>
    /// <param name="noProxyRules">用户 No Proxy 规则（分号分隔），与原有绕过列表合并。</param>
    public void SetProxy(string proxyAddress, string noProxyRules)
    {
        var original = ReadCurrent();
        if (original is null)
        {
            throw new InvalidOperationException("无法读取系统代理设置（注册表不可用）。");
        }

        _saved ??= original;

        // 绕过列表 = 原有列表 ∪ 用户规则；去重、保序、大小写不敏感。
        var merged = MergeRules(original.ProxyOverride, noProxyRules);

        Write(new ProxyState(1, proxyAddress, merged));

        // PAC 存在时手动代理会被浏览器忽略：临时移除，恢复时写回。
        if (!string.IsNullOrWhiteSpace(original.AutoConfigUrl))
        {
            DeleteValue("AutoConfigURL");
        }

        NotifyChanged();
    }

    /// <summary>恢复启用前的系统代理设置。未启用过时不做任何事。幂等。</summary>
    public void Restore()
    {
        if (_saved is not { } saved)
        {
            return;
        }

        var state = new ProxyState(
            saved.EnableState ?? 0,
            saved.ProxyServer,
            saved.ProxyOverride);
        Write(state);
        if (saved.AutoConfigUrlHadValue)
        {
            WriteValue("AutoConfigURL", saved.AutoConfigUrl!);
        }

        _saved = null;
        NotifyChanged();
    }

    /// <summary>读取当前系统代理状态；注册表不可读时返回 null。</summary>
    private static SavedProxy? ReadCurrent()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey);
        if (key is null)
        {
            return null;
        }

        var enable = key.GetValue("ProxyEnable");
        var server = key.GetValue("ProxyServer");
        var bypass = key.GetValue("ProxyOverride");
        var pac = key.GetValue("AutoConfigURL");
        return new SavedProxy(
            EnableState: enable is int i ? i : null,
            EnableExisted: enable is not null,
            ProxyServer: server as string,
            ProxyServerExisted: server is not null,
            ProxyOverride: bypass as string,
            ProxyOverrideExisted: bypass is not null,
            AutoConfigUrl: pac as string,
            AutoConfigUrlHadValue: pac is not null && !string.IsNullOrWhiteSpace(pac as string));
    }

    private static void Write(ProxyState state)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? throw new InvalidOperationException("无法打开系统代理设置（注册表不可写）。");

        key.SetValue("ProxyEnable", state.Enable, RegistryValueKind.DWord);
        if (string.IsNullOrEmpty(state.ProxyServer))
        {
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("ProxyServer", state.ProxyServer, RegistryValueKind.String);
        }

        if (string.IsNullOrEmpty(state.ProxyOverride))
        {
            key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("ProxyOverride", state.ProxyOverride, RegistryValueKind.String);
        }
    }

    private static void WriteValue(string name, string value)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? throw new InvalidOperationException("无法打开系统代理设置（注册表不可写）。");
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void DeleteValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    /// <summary>通知 WinINet 设置已变化：让浏览器与桌面应用立即重读，无需重启。</summary>
    private static void NotifyChanged()
    {
        WinInet.InternetSetOption(IntPtr.Zero, WinInet.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        WinInet.InternetSetOption(IntPtr.Zero, WinInet.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }

    /// <summary>合并原有绕过列表与用户 No Proxy 规则：去重（大小写不敏感）、保序。</summary>
    private static string MergeRules(string? existing, string? userRules)
    {
        var merged = new List<string>();
        foreach (var rule in (existing ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                     .Concat((userRules ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            if (!merged.Contains(rule, StringComparer.OrdinalIgnoreCase))
            {
                merged.Add(rule);
            }
        }

        return string.Join(';', merged);
    }

    /// <summary>一次写入所需的注册表状态。</summary>
    private readonly record struct ProxyState(int Enable, string? ProxyServer, string? ProxyOverride);

    /// <summary>启用前的原状态快照（含「值原本是否存在」）。</summary>
    private sealed record SavedProxy(
        int? EnableState,
        bool EnableExisted,
        string? ProxyServer,
        bool ProxyServerExisted,
        string? ProxyOverride,
        bool ProxyOverrideExisted,
        string? AutoConfigUrl,
        bool AutoConfigUrlHadValue);
}
