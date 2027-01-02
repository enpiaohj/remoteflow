using MarcusW.VncClient;
using RemoteFlow.Protocol.Vnc;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class VncClipboardTextTests
{
    [Fact]
    public void Latin1文本可发送_换行统一为LF()
    {
        var result = VncClipboardText.TryPrepare("ssh admin@host\r\ncafé", out var prepared);

        Assert.Equal(VncClipboardResult.Sent, result);
        Assert.Equal("ssh admin@host\ncafé", prepared);
    }

    [Theory]
    [InlineData("部署完成")]
    [InlineData("ok ✓")]
    public void 协议无法承载的字符不发送(string text)
        => Assert.Equal(VncClipboardResult.UnsupportedCharacters, VncClipboardText.TryPrepare(text, out _));

    [Fact]
    public void 空内容与超长内容不发送()
    {
        Assert.Equal(VncClipboardResult.Empty, VncClipboardText.TryPrepare(string.Empty, out _));
        Assert.Equal(
            VncClipboardResult.TooLarge,
            VncClipboardText.TryPrepare(new string('a', VncClipboardText.MaxClipboardLength + 1), out _));
    }

    [Fact]
    public void 按键序列_换行制表符与Unicode键值()
    {
        var keys = VncClipboardText.ToKeySymbols("A\r\n\té中\U0001F600\u0007\u007F");

        Assert.Equal(
            [
                (KeySymbol)'A', KeySymbol.Return, KeySymbol.Tab, (KeySymbol)0xE9,
                (KeySymbol)(0x01000000 + 0x4E2D), (KeySymbol)(0x01000000 + 0x1F600),
            ],
            keys);
    }
}
