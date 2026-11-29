﻿﻿using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>首页「最近」与数字栏用到的文案和行状态（Windows S2 首页）。</summary>
public sealed class HomeOverviewTests
{
    private static readonly DateTime Today = new(2026, 11, 29);

    [Fact]
    public void 用设备最近连接时间补齐的行_显示日期_不显示时长()
    {
        var profile = new ConnectionProfile
        {
            Name = "lab-pc-01", Host = "lab-pc-01.example.com", Protocol = ProtocolType.Rdp,
            LastConnectedAt = new DateTimeOffset(2026, 11, 28, 16, 2, 0, TimeSpan.FromHours(8)),
        };

        var row = HomeRecentRow.FromDevice(profile, new ConnectionItemViewModel(profile), isLive: false);

        Assert.True(row.IsFromDevice);
        Assert.Equal(profile.LastConnectedAt!.Value.ToLocalTime().ToString("MM-dd"), row.TimeText);
        Assert.Equal(string.Empty, row.ResultText);
        Assert.Equal("远程桌面", row.ActionText);
        Assert.Equal("连接", row.ActionLabel);
        Assert.False(row.IsFailed);
    }

    [Fact]
    public void 常用设备_有记录写次数_没记录写上次连接日期()
    {
        var profile = new ConnectionProfile { Name = "web-01", Host = "web-01.example.com", Protocol = ProtocolType.Ssh };
        var item = new ConnectionItemViewModel(profile);
        var last = new DateTimeOffset(2026, 11, 27, 10, 1, 0, TimeSpan.FromHours(8));

        Assert.Equal("23 次", new HomeFrequentDevice(item, 23, last).DetailText);
        Assert.Equal(last.ToLocalTime().ToString("MM-dd"), new HomeFrequentDevice(item, 0, last).DetailText);
    }
    [Fact]
    public void 日期标题_今天昨天与更早()
    {
        Assert.Equal("今天", HomeOverviewText.DayTitle(Today, Today));
        Assert.Equal("昨天", HomeOverviewText.DayTitle(Today.AddDays(-1), Today));
        Assert.Equal("11月20日", HomeOverviewText.DayTitle(new DateTime(2026, 11, 20), Today));
        Assert.Equal("2025年12月31日", HomeOverviewText.DayTitle(new DateTime(2025, 12, 31), Today));
    }

    [Theory]
    [InlineData(20, "不到 1 分钟")]
    [InlineData(26 * 60, "26 分钟")]
    [InlineData(114 * 60, "1 小时 54 分")]
    public void 时长文案(int seconds, string expected)
        => Assert.Equal(expected, HomeOverviewText.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void 失败的记录不写原因并提供重试()
    {
        var row = new HomeRecentRow(Entry(ConnectionResult.Failed, ConnectionErrorCode.HostNotFound), Item(), isLive: false);

        Assert.Equal("Failed", row.State);
        Assert.Equal("重试", row.ActionLabel);
        // 首页只看现在连不连得上（在线状态写「离线」），不再写「找不到主机」之类的原因；
        // 这句只在在线检测关闭时兜底显示。
        Assert.Equal("连接失败", row.ResultText);
        Assert.DoesNotContain(ConnectionErrorText.Title(ConnectionErrorCode.HostNotFound), row.ResultText, StringComparison.Ordinal);
    }

    [Fact]
    public void 进行中的记录提供切换()
    {
        var entry = Entry(ConnectionResult.Success, ConnectionErrorCode.None);
        entry.EndedAt = null;
        var row = new HomeRecentRow(entry, Item(), isLive: true);

        Assert.Equal("Live", row.State);
        Assert.Equal("进行中", row.ResultText);
        Assert.Equal("切换", row.ActionLabel);
    }

    [Fact]
    public void 正常结束的记录显示时长并可重新连接()
    {
        var row = new HomeRecentRow(Entry(ConnectionResult.Success, ConnectionErrorCode.None), Item(), isLive: false);

        Assert.Equal("Normal", row.State);
        Assert.Equal("26 分钟", row.ResultText);
        Assert.Equal("连接", row.ActionLabel);
        Assert.True(row.CanAct);
    }

    [Fact]
    public void 连接已删除的记录只显示不能操作()
    {
        var row = new HomeRecentRow(Entry(ConnectionResult.Success, ConnectionErrorCode.None), item: null, isLive: false);

        Assert.False(row.CanAct);
        Assert.Equal("web-01", row.Name);
    }

    [Fact]
    public void 设备图标取连接本身的设置而不是按记录推断()
    {
        var item = Item();
        var row = new HomeRecentRow(Entry(ConnectionResult.Success, ConnectionErrorCode.None), item, isLive: false);

        Assert.Equal(item.DeviceIconKey, row.DeviceIconKey);
    }

    [Fact]
    public void PowerShell记录标注为PowerShell()
    {
        var entry = Entry(ConnectionResult.Success, ConnectionErrorCode.None);
        entry.SessionKind = SessionKind.PowerShell;
        var row = new HomeRecentRow(entry, Item(), isLive: false);

        Assert.True(row.IsPowerShell);
        Assert.Equal("PowerShell", row.ActionText);
    }

    private static ConnectionHistoryEntry Entry(ConnectionResult result, ConnectionErrorCode code)
    {
        var start = new DateTimeOffset(Today.AddHours(12), TimeSpan.FromHours(8));
        return new ConnectionHistoryEntry
        {
            ConnectionName = "web-01",
            Host = "web-01.example.com",
            Protocol = ProtocolType.Ssh,
            StartedAt = start,
            EndedAt = start.AddMinutes(26),
            Result = result,
            ErrorCode = code,
        };
    }

    private static ConnectionItemViewModel Item() => new(new ConnectionProfile
    {
        Name = "web-01",
        Host = "web-01.example.com",
        Protocol = ProtocolType.Ssh,
    });
}
