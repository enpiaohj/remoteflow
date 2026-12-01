using System.Text;
using RemoteFlow.Presentation.Terminal;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class TerminalRemoteRequestTests
{
    [Theory]
    [InlineData("tmux attach", "tmux attach\r")]
    [InlineData("tmux attach\n", "tmux attach\r")]
    [InlineData("cd /srv\r\nls\r\n", "cd /srv\rls\r")]
    [InlineData("cd /srv\nls", "cd /srv\rls\r")]
    public void 初始命令按回车结尾发送(string command, string expected)
        => Assert.Equal(expected, SshInitialCommand.ToTerminalInput(command));

    [Theory]
    [InlineData("https://example.com/auth?code=a%20b#x", true)]
    [InlineData("http://127.0.0.1:1455/callback", true)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData(@"\\server\share\run.exe", false)]
    [InlineData(@"C:\Windows\notepad.exe", false)]
    [InlineData("ms-settings:defaultapps", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("mailto:a@example.com", false)]
    [InlineData("https://example.com/a\r\nb", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    public void 只放行网页链接(string text, bool expected)
        => Assert.Equal(expected, TerminalRemoteRequest.TryGetOpenableLink(text, out _));

    [Fact]
    public void 远端剪贴板内容按UTF8解出()
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("部署完成\nok"));

        Assert.True(TerminalRemoteRequest.TryDecodeClipboard(encoded, out var text));
        Assert.Equal("部署完成\nok", text);
    }

    [Theory]
    [InlineData("?")]
    [InlineData("")]
    [InlineData("not base64!!")]
    [InlineData("//4=")] // 非法 UTF-8
    [InlineData("YQBi")] // 含 NUL
    public void 读取请求与坏数据不写剪贴板(string payload)
        => Assert.False(TerminalRemoteRequest.TryDecodeClipboard(payload, out _));

    [Fact]
    public void 超过上限的远端剪贴板内容被拒绝()
    {
        var encoded = Convert.ToBase64String(new byte[TerminalRemoteRequest.MaxClipboardBytes + 1]);

        Assert.False(TerminalRemoteRequest.TryDecodeClipboard(encoded, out _));
    }

    [Fact]
    public void 提醒文字去掉控制字符并截断()
    {
        var text = TerminalRemoteRequest.SanitizeNotification("  需要确认\u001b[31m\r\n\u202E后缀  ");
        Assert.DoesNotContain(text, c => char.IsControl(c) || c == '\u202E');
        Assert.StartsWith("需要确认", text, StringComparison.Ordinal);

        Assert.Equal(201, TerminalRemoteRequest.SanitizeNotification(new string('a', 500)).Length);
    }
}
