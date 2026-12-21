using RemoteFlow.Infrastructure.Network;
using RemoteFlow.Infrastructure.Proxy;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>只使用内存中的 WinINet 边界，不读取或修改真实系统设置，不发起网络请求。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProxyHelperTests
{
    private const string Socks = "socks=127.0.0.1:1080";
    private static readonly LanProxyState Original = new(ProxyFlags.Direct | ProxyFlags.Proxy | ProxyFlags.AutoConfigUrl | ProxyFlags.AutoDetect,
        "http=example.test:8080", " *.example.test ;<local>", "https://example.test/proxy.pac");

    [Theory]
    [InlineData(Socks)]
    [InlineData("http=127.0.0.1:32567;https=127.0.0.1:32567")]
    public void 默认连接启用回环代理_合并绕过列表_逐字恢复全部原值(string server)
    {
        var api = new FakeWinInet(Original);
        ISystemProxyController sut = new WindowsProxyHelper(api);
        var conflict = sut.DescribeExistingProxy();
        Assert.Contains("手动代理", conflict);
        Assert.Contains("PAC", conflict);
        Assert.Contains("WPAD", conflict);
        Assert.DoesNotContain("example.test", conflict);
        sut.SetProxy(server, "*.EXAMPLE.test; LOCALHOST; <LOCAL>");
        Assert.Equal(new(ProxyFlags.Direct | ProxyFlags.Proxy, server, "*.example.test;<local>;LOCALHOST", Original.PacUrl), api.State);
        Assert.True(sut.IsProxySet);
        Assert.True(sut.IsEffective);
        sut.Restore();
        Assert.False(sut.IsEffective);
        sut.Restore();
        Assert.Equal(Original, api.State);
        Assert.False(sut.IsProxySet);
        Assert.Equal(2, api.Writes);
        Assert.Equal(new uint[] {39, 37, 39, 37}, api.Notifications);
        Assert.Empty(api.OutstandingStrings);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", null)]
    public void 禁用的残留脚本不报冲突_恢复区分空串与不存在(string? server, string? bypass)
    {
        var original = new LanProxyState(ProxyFlags.Direct, server, bypass, Original.PacUrl);
        var api = new FakeWinInet(original);
        ISystemProxyController sut = new WindowsProxyHelper(api);
        Assert.Null(sut.DescribeExistingProxy());
        sut.SetProxy(Socks, "x.test");
        sut.Restore();
        Assert.Equal(original, api.State);
    }

    [Theory]
    [InlineData("127.0.0.1:1080")]
    [InlineData("http=127.0.0.1:1080;https=example.test:1080")]
    [InlineData("http=127.0.0.1:1080;https=127.0.0.1:1081")]
    [InlineData("http=127.0.0.1:1080;https=127.0.0.1:1080;socks=example.test:80")]
    [InlineData("socks=127.0.0.1:0")]
    [InlineData("socks=127.0.0.1:65536")]
    [InlineData("socks=127.0.0.1:1080;http=example.test:80")]
    public void 非法地址不会触及系统设置(string address)
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<ArgumentException>(() => sut.SetProxy(address, ""));
        Assert.Equal(0, api.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void 外部接管路由时不写_仅更改绕过或脚本时保留外部值且不遗留死端口(int field)
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        sut.SetProxy(Socks, "extra.test");
        api.State = field switch
        {
            1 => api.State with { Flags = ProxyFlags.AutoDetect },
            2 => api.State with { Server = "other.test:8080" },
            3 => api.State with { Bypass = "other.test" },
            _ => api.State with { PacUrl = null }
        };
        var external = api.State;
        Assert.False(sut.IsEffective);
        sut.Restore();
        var expected = field switch
        {
            3 => Original with { Bypass = external.Bypass },
            4 => Original with { PacUrl = external.PacUrl },
            _ => external
        };
        Assert.Equal(expected, api.State);
        Assert.False(sut.IsProxySet);
        Assert.Equal(field <= 2 ? 1 : 2, api.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 写前检测到竞争时拒绝启用或重新合并恢复(bool duringApply)
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        if (!duringApply) sut.SetProxy(Socks, "");
        var expectedWrites = api.Writes;
        var trigger = api.Reads + 2;
        api.BeforeRead = n => { if (n == trigger) api.State = api.State with { Bypass = "external" }; };
        if (duringApply) Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        else sut.Restore();
        Assert.Equal("external", api.State.Bypass);
        Assert.Equal(expectedWrites + (duringApply ? 0 : 1), api.Writes);
        Assert.Equal(Original.Server, api.State.Server);
        Assert.False(sut.IsProxySet);
    }

    [Fact]
    public void 启用回读发现未知状态时拒绝成功且不盲目回滚()
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        api.AfterWrite = () => api.State = api.State with { Flags = ProxyFlags.AutoDetect };
        Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        Assert.Equal(ProxyFlags.AutoDetect, api.State.Flags);
        Assert.False(sut.IsProxySet);
        Assert.Equal(1, api.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 写入后报告失败或通知失败仅回滚已确认属于本实例的状态(bool setFails)
    {
        var api = new FakeWinInet(Original) { FailNextSet = setFails, FailNextNotify = !setFails };
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<Win32Exception>(() => sut.SetProxy(Socks, ""));
        Assert.Equal(Original, api.State);
        Assert.False(sut.IsProxySet);
        Assert.Equal(2, api.Writes);
    }

    [Fact]
    public void 恢复通知失败时保留可重试状态但不重复写入()
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        sut.SetProxy(Socks, "");
        api.FailNextNotify = true;
        Assert.Throws<Win32Exception>(sut.Restore);
        Assert.True(sut.IsProxySet);
        Assert.Equal(Original, api.State);
        sut.Restore();
        Assert.False(sut.IsProxySet);
        Assert.Equal(2, api.Writes);
        Assert.Equal(new uint[] {39, 37, 39, 39, 37}, api.Notifications);
    }

    [Fact]
    public void 启用回滚未能确认时拒绝覆盖快照并允许重试恢复()
    {
        var api = new FakeWinInet(Original) { FailNextSet = true, FailNextNotify = true };
        var sut = new WindowsProxyHelper(api);
        var error = Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        Assert.IsType<AggregateException>(error.InnerException);
        Assert.True(sut.IsProxySet);
        Assert.False(sut.IsEffective);
        Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        sut.Restore();
        Assert.Equal(Original, api.State);
        Assert.False(sut.IsProxySet);
        Assert.Equal(2, api.Writes);
    }

    [Fact]
    public void 恢复回读不一致不报成功_再次停止不覆盖接管设置()
    {
        var api = new FakeWinInet(Original);
        var sut = new WindowsProxyHelper(api);
        sut.SetProxy(Socks, "");
        api.AfterWrite = () => api.State = api.State with { Server = "new.test:8080" };
        Assert.Throws<InvalidOperationException>(sut.Restore);
        sut.Restore();
        Assert.False(sut.IsProxySet);
        Assert.Equal("new.test:8080", api.State.Server);
        Assert.Equal(2, api.Writes);
    }

    [Fact]
    public void 机器级策略不允许更改时不写系统代理()
    {
        var api = new FakeWinInet(Original) { PerMachine = true };
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        Assert.False(sut.IsProxySet);
        Assert.Equal(0, api.Writes);
        Assert.Empty(api.Notifications);
    }

    [Fact]
    public void 查询中途失败释放所有返回字符串且不写入()
    {
        var api = new FakeWinInet(Original) { FailNextRead = true };
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<Win32Exception>(() => sut.SetProxy(Socks, ""));
        Assert.Empty(api.OutstandingStrings);
        Assert.Equal(0, api.Writes);
        Assert.False(sut.IsProxySet);
    }

    [Fact]
    public void Windows11默认连接W版绕过查询报87时仅绕过字段回退且释放内存()
    {
        var api = new FakeWinInet(Original with { Server = "http=例.test:80" }) { UnicodeBypassFails = true };
        var original = api.State;
        var sut = new WindowsProxyHelper(api);
        Assert.Equal(original, api.Read());
        sut.SetProxy(Socks, "new.test");
        Assert.True(sut.IsEffective);
        sut.Restore();
        Assert.Equal(original, api.State);
        Assert.Empty(api.OutstandingStrings);
    }

    [Theory]
    [InlineData("?.test")]
    [InlineData("A.test")]
    public void ANSI替换或近似字符与Unicode原值不一致时拒绝接管(string lossy)
    {
        var original = Original with { Bypass = "例.test" };
        var api = new FakeWinInet(original) { UnicodeBypassFails = true, AnsiBypass = lossy };
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, "new.test"));
        Assert.Equal(0, api.Writes);
        Assert.Empty(api.Notifications);
        Assert.Empty(api.OutstandingStrings);
        Assert.Equal(original, api.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 仅当W写入报87且没有落盘时以A重试_停止精确恢复(bool committed)
    {
        var api = new FakeWinInet(Original) { WideWriteError = 87, CommitBeforeError = committed };
        var sut = new WindowsProxyHelper(api);
        sut.SetProxy(Socks, "localhost;*.test");
        Assert.True(sut.IsEffective);
        sut.Restore();
        Assert.Equal(Original, api.State);
        Assert.Equal(committed ? new[] { false, false } : new[] { false, true, false, true }, api.WriteModes);
    }

    [Fact]
    public void W写入报87但其他软件已接管时不发起A重试()
    {
        var external = Original with { Server = "other.test:8080" };
        var api = new FakeWinInet(Original) { WideWriteError = 87 };
        api.BeforeWideError = () => api.State = external;
        var sut = new WindowsProxyHelper(api);
        Assert.Throws<InvalidOperationException>(() => sut.SetProxy(Socks, ""));
        Assert.Equal(external, api.State);
        Assert.Equal(new[] { false }, api.WriteModes);
    }

    [Fact]
    public void 兼容路径不能无损表示目标字符串时不进行A写入()
    {
        var api = new FakeWinInet(Original) { WideWriteError = 87 };
        // 孤立代理项无法经任何 Windows ANSI 代码页无损往返（包括 UTF-8 ACP）。
        Assert.Throws<InvalidOperationException>(() => new WindowsProxyHelper(api).SetProxy(Socks, "x\ud800.test"));
        Assert.Equal(new[] { false }, api.WriteModes);
        Assert.Equal(Original, api.State);
    }

    [Fact]
    public void 拒绝访问不尝试兼容写入()
    {
        var api = new FakeWinInet(Original) { WideWriteError = 5 };
        Assert.Equal(5, Assert.Throws<Win32Exception>(() => new WindowsProxyHelper(api).SetProxy(Socks, "")).NativeErrorCode);
        Assert.Equal(new[] { false }, api.WriteModes);
        Assert.Equal(Original, api.State);
    }

    private sealed class FakeWinInet(LanProxyState original) : WinInet
    {
        internal LanProxyState State = original;
        internal int Writes, Reads;
        internal bool FailNextRead, FailNextNotify, FailNextSet, PerMachine, UnicodeBypassFails;
        internal readonly List<uint> Notifications = [];
        internal readonly HashSet<IntPtr> OutstandingStrings = [];
        internal Action<int>? BeforeRead;
        internal Action? AfterWrite;
        internal string? AnsiBypass;

        internal override string? ReadBypassMirror() => State.Bypass;
        internal override void EnsureUserScope()
        {
            if (PerMachine) throw new InvalidOperationException("机器级策略");
        }
        internal override void FreeResult(IntPtr p)
        {
            Assert.True(OutstandingStrings.Remove(p));
            Marshal.FreeHGlobal(p);
        }

        private static void CheckList(uint option, OptionList list)
        {
            Assert.Equal(75u, option);
            Assert.Equal((uint)(IntPtr.Size == 8 ? 32 : 20), list.Size);
            Assert.Equal(IntPtr.Zero, list.Connection);
            Assert.Equal(IntPtr.Size == 8 ? 16 : 12, Marshal.SizeOf<Option>());
        }
        private static IntPtr Entry(OptionList list, int i) => list.Options + i * (IntPtr.Size == 8 ? 16 : 12);

        internal override bool Query(uint option, ref OptionList list, ref uint size, bool ansi = false)
        {
            CheckList(option, list);
            Assert.Equal(list.Size, size);
            int[] ids = list.Count switch { 4 => [10, 2, 3, 4], 3 => [10, 2, 4], 1 => [3], _ => [] };
            Assert.Equal((uint)ids.Length, list.Count);
            Assert.Equal(list.Count == 1, ansi);
            BeforeRead?.Invoke(Reads + 1);
            Reads++;
            for (var i = 0; i < list.Count; i++)
            {
                var p = Entry(list, i);
                var id = Marshal.ReadInt32(p);
                Assert.Equal(ids[i], id); // 读 FLAGS_UI，而非缓存中的 FLAGS。
                if (id == 10) Marshal.WriteInt32(p, IntPtr.Size, (int)State.Flags);
                else
                {
                    var value = id == 2 ? State.Server : id == 3 ? State.Bypass : State.PacUrl;
                    var text = ansi ? Marshal.StringToHGlobalAnsi(AnsiBypass ?? value) : Marshal.StringToHGlobalUni(value);
                    if (text != IntPtr.Zero) OutstandingStrings.Add(text);
                    Marshal.WriteIntPtr(p, IntPtr.Size, text);
                }
            }
            if (UnicodeBypassFails && !ansi && ids.Contains(3))
            {
                Marshal.SetLastPInvokeError(87);
                return false;
            }
            if (!FailNextRead) return true;
            FailNextRead = false;
            Marshal.SetLastPInvokeError(5);
            return false;
        }

        internal int WideWriteError;
        internal bool CommitBeforeError;
        internal Action? BeforeWideError;
        internal readonly List<bool> WriteModes = [];
        internal override bool Set(uint option, ref OptionList list, bool ansi)
        {
            CheckList(option, list);
            WriteModes.Add(ansi);
            var fail = !ansi && WideWriteError != 0;
            bool Refuse()
            {
                BeforeWideError?.Invoke();
                Marshal.SetLastPInvokeError(WideWriteError);
                return false;
            }
            if (fail && !CommitBeforeError) return Refuse();
            string? Text(IntPtr p) => ansi ? Marshal.PtrToStringAnsi(p) : Marshal.PtrToStringUni(p);
            Writes++;
            for (var i = 0; i < list.Count; i++)
            {
                var p = Entry(list, i);
                State = Marshal.ReadInt32(p) switch
                {
                    1 => State with { Flags = (ProxyFlags)Marshal.ReadInt32(p, IntPtr.Size) },
                    2 => State with { Server = Text(Marshal.ReadIntPtr(p, IntPtr.Size)) },
                    3 => State with { Bypass = Text(Marshal.ReadIntPtr(p, IntPtr.Size)) },
                    _ => throw new InvalidOperationException("不应写 FLAGS_UI 或清除未修改的 PAC 地址。")
                };
            }
            AfterWrite?.Invoke();
            if (fail) return Refuse();
            if (!FailNextSet) return true;
            FailNextSet = false;
            Marshal.SetLastPInvokeError(5);
            return false;
        }

        internal override bool Notify(uint option)
        {
            Notifications.Add(option);
            if (!FailNextNotify) return true;
            FailNextNotify = false;
            return false;
        }
    }
}
