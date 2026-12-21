using RemoteFlow.Infrastructure.Network;
using System.Globalization;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Proxy;

public interface ISystemProxyController
{
    string? DescribeExistingProxy();
    void SetProxy(string proxyAddress, string noProxyRules);
    void Restore();
    bool IsProxySet { get; }
    bool IsEffective { get; }
}

/// <summary>临时接管当前用户默认 LAN 连接，不改 VPN/拨号连接。仅恢复仍属于本次操作的设置。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProxyHelper : ISystemProxyController
{
    private readonly ILanProxySettings _lan;
    private readonly object _gate = new();
    private sealed record Lease(LanProxyState Original, LanProxyState Applied);
    private Lease? _lease;
    private LanProxyState? _restoreTarget;

    public WindowsProxyHelper() : this(new WinInet()) { }
    internal WindowsProxyHelper(ILanProxySettings lan) => _lan = lan;

    /// <summary>还有本实例负责的设置（包括需要重试恢复的状态）。</summary>
    public bool IsProxySet { get { lock (_gate) return _lease is not null; } }

    /// <summary>核对全部用户配置，不把“本实例有快照”误报为“代理仍生效”。查询失败向调用方报告。</summary>
    public bool IsEffective
    {
        get { lock (_gate) return _lease is { } lease && _restoreTarget is null && _lan.Read() == lease.Applied; }
    }

    public static string? DescribeExistingProxy() => Describe(new WinInet().Read());
    string? ISystemProxyController.DescribeExistingProxy() => Describe(_lan.Read());

    private static string? Describe(LanProxyState state)
    {
        // 不把可能包含凭据、域名或 URL 参数的原始配置传给 UI / 日志。
        var modes = new List<string>();
        if (state.Flags.HasFlag(ProxyFlags.Proxy)) modes.Add("手动代理");
        if (state.Flags.HasFlag(ProxyFlags.AutoConfigUrl)) modes.Add("自动代理脚本（PAC）");
        if (state.Flags.HasFlag(ProxyFlags.AutoDetect)) modes.Add("自动检测代理（WPAD）");
        return modes.Count == 0 ? null : "系统已启用" + string.Join("、", modes);
    }

    public void SetProxy(string proxyAddress, string noProxyRules)
    {
        var server = ValidateLoopbackProxy(proxyAddress);
        if (noProxyRules?.Contains('\0') == true)
            throw new ArgumentException("代理绕过规则含有无效字符。", nameof(noProxyRules));

        lock (_gate)
        {
            if (_lease is not null) throw new InvalidOperationException("请先恢复上一次的系统代理设置。");
            var original = _lan.Read();
            var desired = original with
            {
                Flags = ProxyFlags.Direct | ProxyFlags.Proxy,
                Server = server,
                Bypass = MergeRules(original.Bypass, noProxyRules)
            };
            _lease = new(original, desired);
            _restoreTarget = null;
            try
            {
                if (!_lan.TryWrite(original, desired))
                {
                    _lease = null;
                    throw new InvalidOperationException("系统代理已被其他程序更改，未启用 SSH 代理。");
                }
                _lan.NotifyChanged();
                if (_lan.Read() != desired)
                    throw new InvalidOperationException("系统代理回读不匹配，未能确认 SSH 代理已启用。");
            }
            catch (Exception applyError)
            {
                // API 或通知失败不代表尚未落盘。按端点所有权撤销，并保留第三方已改动的字段。
                bool restored;
                try { restored = RestoreCore(); }
                catch (Exception restoreError)
                {
                    throw new InvalidOperationException("系统代理启用失败，恢复也未能确认；请重试停止代理并检查 Windows 代理设置。",
                        new AggregateException(applyError, restoreError));
                }
                if (!restored)
                    throw new InvalidOperationException("系统代理启用失败，当前设置与本次写入值不同。为避免覆盖其他更改，未强制还原；请检查 Windows 代理设置。", applyError);
                throw;
            }
        }
    }

    public void Restore()
    {
        lock (_gate) RestoreCore();
    }

    private bool RestoreCore()
    {
        if (_lease is not { } lease) return true;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = _lan.Read();
            if (current == _restoreTarget || current == lease.Original)
            {
                // 上次恢复可能已落盘，只是通知或回读失败。只补通知，不重写任何字段。
                if (_restoreTarget is not null) _lan.NotifyChanged();
                return Release(true);
            }
            if (current.Server != lease.Applied.Server || current.Flags != lease.Applied.Flags)
            {
                // 模式或端点已被接管，不用旧模式启用/禁用第三方的路由。
                return Release(false);
            }
            // 端点仍是本实例的：即便第三方调整了绕过规则或 PAC，也不能留下即将停用的端口。
            // PAC 从未被改写；绕过规则只在仍与我们写入的一致时恢复，其他字段按读取值保留。
            var target = current with
            {
                Server = lease.Original.Server, Flags = lease.Original.Flags,
                Bypass = current.Bypass == lease.Applied.Bypass ? lease.Original.Bypass : current.Bypass
            };
            _restoreTarget = target;
            if (!_lan.TryWrite(current, target))
            {
                _restoreTarget = null;
                continue;
            }
            _lan.NotifyChanged();
            if (_lan.Read() != target)
                throw new InvalidOperationException("系统代理恢复后回读不匹配，请检查 Windows 代理设置。");
            return Release(true);
        }
        throw new InvalidOperationException("系统代理正在被其他程序更改；未强制写入，请重试恢复。");

        bool Release(bool restored)
        {
            _lease = null;
            _restoreTarget = null;
            return restored;
        }
    }

    // 仅允许本地生成的两种表述，不把任意字符串或附加目的地写入系统设置。
    private static string ValidateLoopbackProxy(string address)
    {
        const string socks = "socks=127.0.0.1:";
        const string http = "http=127.0.0.1:";
        static bool Port(ReadOnlySpan<char> text, out ushort port) => ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port != 0;
        ArgumentNullException.ThrowIfNull(address);
        if (address.StartsWith(socks, StringComparison.OrdinalIgnoreCase) && Port(address.AsSpan(socks.Length), out var socksPort))
            return socks + socksPort.ToString(CultureInfo.InvariantCulture);
        var end = address.IndexOf(';');
        if (address.StartsWith(http, StringComparison.OrdinalIgnoreCase) && end > http.Length &&
            Port(address.AsSpan(http.Length, end - http.Length), out var webPort))
        {
            var endpoint = "127.0.0.1:" + webPort.ToString(CultureInfo.InvariantCulture);
            var canonical = $"http={endpoint};https={endpoint}";
            if (string.Equals(address, canonical, StringComparison.OrdinalIgnoreCase)) return canonical;
        }
        throw new ArgumentException("需要有效的本机回环代理地址。", nameof(address));
    }

    private static string? MergeRules(string? existing, string? userRules)
    {
        if (string.IsNullOrWhiteSpace(userRules)) return existing;
        var split = StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries;
        var rules = (existing ?? string.Empty).Split(';', split).Concat(userRules.Split(';', split));
        return string.Join(';', rules.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
