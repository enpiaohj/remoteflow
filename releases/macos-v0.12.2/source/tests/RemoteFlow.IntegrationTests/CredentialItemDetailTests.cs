using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>凭据页详情用到的行属性（Windows 主从视图）。</summary>
public sealed class CredentialItemDetailTests
{
    private static CredentialItemViewModel Item(CredentialType type, int daysAgo)
        => new(new Credential
        {
            Name = "部署账号",
            Type = type,
            Username = "deploy",
            UpdatedAt = DateTimeOffset.Now.AddDays(-daysAgo).AddMinutes(-1),
        }, usageCount: 3);

    [Theory]
    [InlineData(0, "今天更新")]
    [InlineData(1, "昨天更新")]
    [InlineData(38, "更新于 38 天前")]
    public void 更新时间文案(int daysAgo, string expected)
        => Assert.Equal(expected, Item(CredentialType.SshPassword, daysAgo).UpdatedDisplay);

    [Theory]
    [InlineData(179, false)]
    [InlineData(181, true)]
    public void 超过180天才提醒更新(int daysAgo, bool stale)
        => Assert.Equal(stale, Item(CredentialType.LocalPassword, daysAgo).IsStale);

    [Theory]
    [InlineData(CredentialType.SshPrivateKey, "私钥")]
    [InlineData(CredentialType.SshPassword, "口令")]
    [InlineData(CredentialType.VncPassword, "口令")]
    [InlineData(CredentialType.WindowsDomain, "密码")]
    [InlineData(CredentialType.LocalPassword, "密码")]
    public void 密钥一栏的标题随类型(CredentialType type, string label)
        => Assert.Equal(label, Item(type, 0).SecretLabel);
}
