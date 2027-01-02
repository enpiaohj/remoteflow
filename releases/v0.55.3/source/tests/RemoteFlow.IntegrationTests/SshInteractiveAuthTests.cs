using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>键盘交互认证的应答规则，以及非 UTF-8 编码的转换。</summary>
public sealed class SshInteractiveAuthTests
{
    private sealed class FakePrompt(string? reply) : ISshInteractiveAuthPrompt
    {
        public List<SshAuthChallenge> Asked { get; } = [];

        public Task<string?> PromptAsync(SshAuthChallenge challenge, CancellationToken cancellationToken)
        {
            Asked.Add(challenge);
            return Task.FromResult(reply);
        }
    }

    private static SshInteractiveAuth Create(string? password, ISshInteractiveAuthPrompt? prompt)
        => new("h", 22, "u", password, prompt, NullLogger.Instance);

    [Theory]
    [InlineData("Password: ", true)]
    [InlineData("u@h's password:", true)]
    [InlineData("请输入密码：", true)]
    [InlineData("(current) UNIX password:", true)]
    [InlineData("One-time password:", false)]
    [InlineData("Verification code: ", false)]
    [InlineData("OTP password:", false)]
    [InlineData("New password:", false)]
    [InlineData("Retype password:", false)]
    [InlineData("动态密码：", false)]
    [InlineData("请输入新密码：", false)]
    [InlineData("Passcode or option (1-3):", false)]
    public void 只有明确在问当前密码的提示才算密码提示(string request, bool expected)
        => Assert.Equal(expected, SshInteractiveAuth.IsPasswordPrompt(request));

    [Fact]
    public void 已保存的密码只自动回答一次_再次询问交给用户()
    {
        var prompt = new FakePrompt("typed");
        var auth = Create("saved", prompt);

        Assert.Equal("saved", auth.Answer(null, "Password: "));
        Assert.Empty(prompt.Asked);
        Assert.Equal("typed", auth.Answer(null, "Password: "));
        Assert.Single(prompt.Asked);
    }

    [Fact]
    public void 验证码提示交给用户_不发送已保存的密码()
    {
        var prompt = new FakePrompt("123456");

        Assert.Equal("123456", Create("saved", prompt).Answer("二次验证", "Verification code: "));
        Assert.Equal("Verification code: ", Assert.Single(prompt.Asked).Prompt);
    }

    [Fact]
    public void 没有提示提供者时认不出的问题留空()
        => Assert.Equal(string.Empty, Create("saved", null).Answer(null, "Verification code: "));

    [Fact]
    public void 用户取消后记录下来且不再追问()
    {
        var prompt = new FakePrompt(null);
        var auth = Create(null, prompt);

        Assert.Equal(string.Empty, auth.Answer(null, "Verification code: "));
        Assert.True(auth.UserCancelled);
        auth.Answer(null, "Verification code: ");
        Assert.Single(prompt.Asked);
    }

    [Fact]
    public void 私钥口令不会拿去回答服务器的密码提示()
    {
        using var credential = new ResolvedCredential
        {
            Type = CredentialType.SshPrivateKey, Username = "u", Password = "key-passphrase", PrivateKey = "x"
        };

        var auth = SshConnectionInfoFactory.CreateInteractiveAuth("h", 22, credential, null, NullLogger.Instance);

        Assert.Equal(string.Empty, auth!.Answer(null, "Password: "));
    }

    [Fact]
    public void 带交互应答时连接信息包含键盘交互认证()
    {
        using var credential = new ResolvedCredential
        {
            Type = CredentialType.SshPassword, Username = "u", Password = "p"
        };
        var auth = SshConnectionInfoFactory.CreateInteractiveAuth("h", 22, credential, null, NullLogger.Instance)!;

        var info = SshConnectionInfoFactory.Build("h", 22, credential, 15, "UTF-8", auth);

        Assert.Equal(["password", "keyboard-interactive"], info.AuthenticationMethods.Select(m => m.Name));
    }

    [Fact]
    public void 弹窗文字写明服务器并去掉控制字符()
    {
        var message = InteractiveSshAuthPrompt.BuildMessage(new SshAuthChallenge(
            "host.example", 22, "deploy", "\u001b[31m" + new string('a', 500), "Code:\r\n"));

        Assert.StartsWith("服务器 deploy@host.example:22 要求输入：\n", message);
        Assert.DoesNotContain('\u001b', message);
        Assert.DoesNotContain('\r', message);
        Assert.EndsWith("Code:", message);
        Assert.True(message.Length < 300);
    }

    [Theory]
    [InlineData("GBK", 936)]
    [InlineData("GB18030", 54936)]
    [InlineData("Big5", 950)]
    public void 中文代码页编码能取到(string name, int codePage)
        => Assert.Equal(codePage, SshConnectionInfoFactory.ResolveEncoding(name).CodePage);

    [Fact]
    public void UTF8不做转换()
        => Assert.Null(SshTerminalTranscoder.Create(Encoding.UTF8));

    [Fact]
    public void GBK输出被分包切开也能拼出完整汉字()
    {
        var gbk = SshConnectionInfoFactory.ResolveEncoding("GBK");
        var transcoder = SshTerminalTranscoder.Create(gbk)!;
        var bytes = gbk.GetBytes("中文");

        var text = new StringBuilder();
        foreach (var b in bytes)
        {
            text.Append(Encoding.UTF8.GetString(transcoder.ToTerminal([b])));
        }

        Assert.Equal("中文", text.ToString());
        Assert.Equal(bytes, transcoder.ToRemote(Encoding.UTF8.GetBytes("中文")));
    }
}
