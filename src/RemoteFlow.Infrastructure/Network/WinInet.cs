using Microsoft.Win32;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Network;

[Flags]
internal enum ProxyFlags : uint { Direct = 1, Proxy = 2, AutoConfigUrl = 4, AutoDetect = 8 }

internal sealed record LanProxyState(ProxyFlags Flags, string? Server, string? Bypass, string? PacUrl);

internal interface ILanProxySettings
{
    LanProxyState Read();
    bool TryWrite(LanProxyState expected, LanProxyState desired);
    void NotifyChanged();
}

/// <summary>仅操作当前用户的默认 LAN 连接（pszConnection = NULL），不打开 Internet 会话。</summary>
[SupportedOSPlatform("windows")]
internal class WinInet : ILanProxySettings
{
    private const uint PerConnectionOption = 75, SettingsChanged = 39, Refresh = 37;
    private const uint Flags = 1, Server = 2, Bypass = 3, PacUrl = 4, FlagsUi = 10;

    // 原生 union 包含 FILETIME：即使在 x86 上也有 8 字节，但 x86 对齐为 4 字节。
    [StructLayout(LayoutKind.Explicit)]
    internal struct OptionValue
    {
        [FieldOffset(0)] internal uint Number;
        [FieldOffset(0)] internal IntPtr Text;
        [FieldOffset(0)] internal FILETIME Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Option
    {
        internal uint Id;
        internal OptionValue Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OptionList
    {
        internal uint Size;
        internal IntPtr Connection;
        internal uint Count;
        internal uint Error;
        internal IntPtr Options;
    }

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool InternetQueryOptionW(IntPtr handle, uint option, ref OptionList list, ref uint size);

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool InternetQueryOptionA(IntPtr handle, uint option, ref OptionList list, ref uint size);

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool InternetSetOptionW(IntPtr handle, uint option, ref OptionList list, uint size);

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool InternetSetOptionA(IntPtr handle, uint option, ref OptionList list, uint size);

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool InternetSetOptionW(IntPtr handle, uint option, IntPtr buffer, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GlobalFree(IntPtr memory);

    // 将原生边界收束在这里，ABI 和选项列表可用内存中的 WinINet 替身验证。
    internal virtual bool Query(uint option, ref OptionList list, ref uint size, bool ansi = false) => ansi
        ? InternetQueryOptionA(IntPtr.Zero, option, ref list, ref size)
        : InternetQueryOptionW(IntPtr.Zero, option, ref list, ref size);
    internal virtual bool Set(uint option, ref OptionList list, bool ansi) => ansi
        ? InternetSetOptionA(IntPtr.Zero, option, ref list, list.Size)
        : InternetSetOptionW(IntPtr.Zero, option, ref list, list.Size);
    internal virtual bool Notify(uint option) => InternetSetOptionW(IntPtr.Zero, option, IntPtr.Zero, 0);
    internal virtual void FreeResult(IntPtr text) => GlobalFree(text);
    internal virtual void EnsureUserScope()
    {
        using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings");
        if (policy?.GetValue("ProxySettingsPerUser") is 0)
            throw new InvalidOperationException("系统策略要求使用计算机级代理，无法仅更改当前用户的代理设置。");
    }

    // 仅在 W 查询绕过字段失败时用 Unicode 镜像交叉核对；从不通过注册表写代理。
    internal virtual string? ReadBypassMirror()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        return key?.GetValue("ProxyOverride", null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            string value => value,
            _ => throw new InvalidOperationException("无法核对系统代理绕过规则的原始文本，未更改设置。")
        };
    }

    public LanProxyState Read()
    {
        // WinINet 可能在 WPAD 探测失败后从 FLAGS 隐去 AUTO_DETECT。FLAGS_UI 才是用户设置。
        try
        {
            return QueryOptions([FlagsUi, Server, Bypass, PacUrl], false, o => new LanProxyState(
                (ProxyFlags)o[0].Value.Number, Wide(o[1]), Wide(o[2]), Wide(o[3])));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 87)
        {
            // 部分 Windows 11 系统的 W 入口在默认连接含绕过列表时返回 ERROR_INVALID_PARAMETER，
            // dwOptionError 甚至会是 0。仍从 NULL 句柄读默认连接，不能拿会话句柄的设置冒充 LAN。
            var state = QueryOptions([FlagsUi, Server, PacUrl], false, o => new LanProxyState(
                (ProxyFlags)o[0].Value.Number, Wide(o[1]), null, Wide(o[2])));
            var bypass = QueryOptions([Bypass], true, o => Marshal.PtrToStringAnsi(o[0].Value.Text));
            // ANSI 可能把代码页之外的原字符转换为 '?' 或近似字符。即使全是 ASCII 也不猜测：
            // 只接受与当前用户 Unicode 镜像逐字一致的 API 结果；不一致时宁可拒绝接管。
            if (!string.Equals(bypass, ReadBypassMirror(), StringComparison.Ordinal))
                throw new InvalidOperationException("无法无损核对系统代理绕过规则，请检查 Windows 代理设置。");
            return state with { Bypass = bypass };
        }

        static string? Wide(Option option) => Marshal.PtrToStringUni(option.Value.Text);
    }

    private T QueryOptions<T>(uint[] ids, bool ansi, Func<Option[], T> copy)
    {
        var options = Array.ConvertAll(ids, id => new Option { Id = id });
        var pin = GCHandle.Alloc(options, GCHandleType.Pinned);
        try
        {
            var list = MakeList(pin, options.Length);
            var size = list.Size;
            if (!Query(PerConnectionOption, ref list, ref size, ansi))
                throw NativeError("读取", list.Error);
            return copy(options);
        }
        finally
        {
            // 查询字符串由 WinINet 分配；即使查询中途失败，也释放已返回的指针。
            foreach (var option in options)
                if (option.Id != FlagsUi && option.Value.Text != IntPtr.Zero) FreeResult(option.Value.Text);
            pin.Free();
        }
    }

    public bool TryWrite(LanProxyState expected, LanProxyState desired)
    {
        EnsureUserScope();
        bool setFailed = false;
        try
        {
            return WriteOptions(expected, desired, ansi: false, out setFailed);
        }
        catch (Win32Exception ex) when (setFailed && ex.NativeErrorCode == 87)
        {
            // 失败并不保证完全没有落盘。已写入不重放；混合状态交给上层按所有权回滚。
            var current = Read();
            if (current == desired) return true;
            if (current != expected) throw new InvalidOperationException("WinINet 写入返回 87，且系统代理状态已变化，未重试覆盖。", ex);
            EnsureUserScope();
            return WriteOptions(expected, desired, ansi: true, out _);
        }
    }

    private bool WriteOptions(LanProxyState expected, LanProxyState desired, bool ansi, out bool setFailed)
    {
        setFailed = false;
        // 不写未改变的字段，特别是不删除被标志禁用的 PAC URL。
        var options = new Option[4];
        var count = 0;
        var pin = GCHandle.Alloc(options, GCHandleType.Pinned);
        try
        {
            if (expected.Flags != desired.Flags)
                options[count++] = new() { Id = Flags, Value = new() { Number = (uint)desired.Flags } };
            AddText(Server, expected.Server, desired.Server);
            AddText(Bypass, expected.Bypass, desired.Bypass);
            AddText(PacUrl, expected.PacUrl, desired.PacUrl);
            var list = MakeList(pin, count);
            // WinINet 无原子 compare-and-set；在单次批量写入前的最后一刻比对整个快照。
            if (Read() != expected) return false;
            if (count != 0 && !Set(PerConnectionOption, ref list, ansi))
            {
                setFailed = true;
                throw NativeError(ansi ? "兼容写入" : "写入", list.Error);
            }
            return true;
        }
        finally
        {
            for (var i = 0; i < count; i++)
                if (options[i].Id != Flags) Marshal.FreeHGlobal(options[i].Value.Text);
            pin.Free();
        }

        void AddText(uint id, string? before, string? after)
        {
            if (before == after) return;
            if (ansi)
            {
                // 原值也必须可无损写回，否则接管成功后可能无法恢复。
                Marshal.FreeHGlobal(ToAnsiExact(before));
            }
            var text = ansi ? ToAnsiExact(after) : Marshal.StringToHGlobalUni(after);
            options[count++] = new() { Id = id, Value = new() { Text = text } };
        }

        static IntPtr ToAnsiExact(string? value)
        {
            var text = Marshal.StringToHGlobalAnsi(value);
            if (Marshal.PtrToStringAnsi(text) == value) return text;
            Marshal.FreeHGlobal(text);
            throw new InvalidOperationException("现有或目标代理配置无法用本机字符集无损写入，已取消兼容写入。");
        }
    }

    public void NotifyChanged()
    {
        if (!Notify(SettingsChanged)) throw NativeError("通知设置变更");
        if (!Notify(Refresh)) throw NativeError("刷新");
    }

    private static OptionList MakeList(GCHandle pin, int count) => new()
    {
        Size = (uint)Marshal.SizeOf<OptionList>(), Count = (uint)count, Options = pin.AddrOfPinnedObject()
    };

    private static Win32Exception NativeError(string operation, uint? optionIndex = null)
    {
        var error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"WinINet {operation}失败（Win32 {error}"
            + (optionIndex is null ? "）。" : $"，选项索引 {optionIndex}）。"));
    }
}
