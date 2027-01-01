using RemoteFlow.Application.Services;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using Xunit;

namespace RemoteFlow.Core.Tests;

public sealed class QuickConnectParserTests
{
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.10", null, null, null)]
    [InlineData("web-01.example.com", "web-01.example.com", null, null, null)]
    [InlineData("host.example.com:2222", "host.example.com", 2222, null, null)]
    [InlineData("192.0.2.10:3389", "192.0.2.10", 3389, null, null)]
    [InlineData("ssh deploy@web-01", "web-01", null, ProtocolType.Ssh, "deploy")]
    [InlineData("SSH root@192.0.2.10:22", "192.0.2.10", 22, ProtocolType.Ssh, "root")]
    [InlineData("rdp dc-01", "dc-01", null, ProtocolType.Rdp, null)]
    [InlineData("vnc imac:5901", "imac", 5901, ProtocolType.Vnc, null)]
    [InlineData("ssh://deploy@web-01:22", "web-01", 22, ProtocolType.Ssh, "deploy")]
    [InlineData("rdp://dc-01/", "dc-01", null, ProtocolType.Rdp, null)]
    [InlineData("deploy@web-01", "web-01", null, null, "deploy")]
    [InlineData("[2001:db8::1]:22", "2001:db8::1", 22, null, null)]
    [InlineData("2001:db8::1", "2001:db8::1", null, null, null)]
    public void 能解析常见写法(string input, string host, int? port, ProtocolType? protocol, string? user)
    {
        var t = QuickConnectParser.Parse(input);

        Assert.NotNull(t);
        Assert.Equal(host, t.Host);
        Assert.Equal(port, t.Port);
        Assert.Equal(protocol, t.Protocol);
        Assert.Equal(user, t.Username);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("web")]                 // 单个词留给搜索
    [InlineData("db primary")]          // 带空格的搜索词
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    [InlineData("ftp://host")]          // 不支持的 scheme
    [InlineData("-bad.example.com")]
    [InlineData("a b@host")]
    public void 不是地址的输入返回空(string input) => Assert.Null(QuickConnectParser.Parse(input));

    [Fact]
    public void 带协议前缀的单个词也当作地址()
    {
        var t = QuickConnectParser.Parse("rdp files01");

        Assert.NotNull(t);
        Assert.Equal("files01", t.Host);
        Assert.True(t.HasExplicitProtocol);
    }

    [Fact]
    public void PowerShell前缀挂在远程桌面协议上()
    {
        var t = QuickConnectParser.Parse("ps files-01.example.com");

        Assert.NotNull(t);
        Assert.Equal(SessionKind.PowerShell, t.Kind);
        Assert.Equal(ProtocolType.Rdp, t.Protocol);
    }

    [Theory]
    [InlineData("host.example.com:22", ProtocolType.Ssh)]
    [InlineData("host.example.com:3389", ProtocolType.Rdp)]
    [InlineData("host.example.com:5905", ProtocolType.Vnc)]
    [InlineData("host.example.com:8080", ProtocolType.Rdp)]   // 不认识的端口用调用方的默认
    [InlineData("host.example.com", ProtocolType.Rdp)]
    public void 没写协议时按端口推断(string input, ProtocolType expected)
    {
        var t = QuickConnectParser.Parse(input);

        Assert.NotNull(t);
        Assert.Equal(expected, t.ResolveProtocol(ProtocolType.Rdp));
    }

    [Fact]
    public void 显示文本包含用户名与端口()
        => Assert.Equal("deploy@web-01:2222", QuickConnectParser.Parse("ssh deploy@web-01:2222")!.Display);
}
