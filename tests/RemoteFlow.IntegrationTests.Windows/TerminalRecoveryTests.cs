using System.Text;
using RemoteFlow.App.Views.Sessions;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

public sealed class TerminalRecoveryTests
{
    private static string Text(byte[] data) => Encoding.UTF8.GetString(data);

    [Fact]
    public void 回填缓冲在容量内原样返回()
    {
        var buffer = new TerminalReplayBuffer(100);
        buffer.Append("第一行\r\n"u8.ToArray());
        buffer.Append("第二行"u8.ToArray());

        Assert.Equal("第一行\r\n第二行", Text(buffer.Snapshot()));
    }

    [Fact]
    public void 超出容量时丢弃最早的内容_并从完整的一行开始()
    {
        var buffer = new TerminalReplayBuffer(16);
        buffer.Append("old-old-old\n"u8.ToArray());
        buffer.Append("keep-1\n"u8.ToArray());
        buffer.Append("keep-2\n"u8.ToArray());

        var text = Text(buffer.Snapshot());

        Assert.DoesNotContain("old", text, StringComparison.Ordinal);
        Assert.EndsWith("keep-2\n", text);
        Assert.StartsWith("keep-", text);
    }

    [Fact]
    public void 单个超大分包也只回填容量以内的尾部()
    {
        var buffer = new TerminalReplayBuffer(32);
        buffer.Append(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("line\n", 100))));

        var snapshot = buffer.Snapshot();

        Assert.True(snapshot.Length <= 32);
        Assert.StartsWith("line\n", Text(snapshot));
    }

    [Fact]
    public void 一分钟内最多自动恢复三次_过后重新放行()
    {
        long now = 0;
        var throttle = new RecoveryThrottle(() => now);

        Assert.True(throttle.TryAcquire());
        Assert.True(throttle.TryAcquire());
        Assert.True(throttle.TryAcquire());
        Assert.False(throttle.TryAcquire());

        now = RecoveryThrottle.WindowMs + 1;
        Assert.True(throttle.TryAcquire());
    }
}
