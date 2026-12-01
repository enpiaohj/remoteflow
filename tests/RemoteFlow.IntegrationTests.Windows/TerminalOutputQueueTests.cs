using RemoteFlow.App.Views.Sessions;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

public sealed class TerminalOutputQueueTests
{
    [Fact]
    public void 大块输出按批切分_确认后全部送达且字节顺序不变()
    {
        var queue = new TerminalOutputQueue(() => 0);
        var source = new byte[(3 * TerminalOutputQueue.MaxInFlightBytes) + 123];
        new Random(1).NextBytes(source);
        queue.Enqueue(source[..1000]);
        queue.Enqueue(source[1000..]);

        var received = new List<byte>();
        while (queue.TakeBatch() is { } batch)
        {
            Assert.True(batch.Length <= TerminalOutputQueue.MaxBatchBytes);
            received.AddRange(batch);
            queue.Acknowledge(batch.Length);
        }

        Assert.Equal(source, received);
    }

    [Fact]
    public void 页面没跟上时暂缓发送_确认后继续()
    {
        var queue = new TerminalOutputQueue(() => 0);
        queue.Enqueue(new byte[2 * TerminalOutputQueue.MaxInFlightBytes]);

        var inFlight = 0;
        while (queue.TakeBatch() is { } batch)
        {
            inFlight += batch.Length;
        }

        Assert.Equal(TerminalOutputQueue.MaxInFlightBytes, inFlight);

        queue.Acknowledge(TerminalOutputQueue.MaxBatchBytes);
        Assert.NotNull(queue.TakeBatch());
    }

    [Fact]
    public void 长时间收不到确认不会永远停住()
    {
        long now = 0;
        var queue = new TerminalOutputQueue(() => now);
        queue.Enqueue(new byte[2 * TerminalOutputQueue.MaxInFlightBytes]);
        while (queue.TakeBatch() is not null)
        {
        }

        now = TerminalOutputQueue.AcknowledgeTimeoutMs;

        Assert.NotNull(queue.TakeBatch());
    }

    [Fact]
    public void 休眠后有新数据要求唤醒_积压未发完时不允许休眠()
    {
        var queue = new TerminalOutputQueue(() => 0);

        Assert.True(queue.Enqueue([1]));
        Assert.False(queue.Enqueue([2]));      // 已经醒着
        Assert.False(queue.TrySleep());        // 还有积压

        Assert.NotNull(queue.TakeBatch());
        Assert.True(queue.TrySleep());
        Assert.True(queue.Enqueue([3]));       // 睡下之后的新数据必须唤醒
    }

    [Fact]
    public void 空数据与空队列不产生批次()
    {
        var queue = new TerminalOutputQueue(() => 0);
        queue.Enqueue([]);

        Assert.Null(queue.TakeBatch());
    }
}
