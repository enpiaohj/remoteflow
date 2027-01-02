using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Presentation.Services;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class StabilityDataTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly RemoteFlowDatabase _database;

    public StabilityDataTests()
    {
        _database = new RemoteFlowDatabase(_workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);
        _database.Initialize();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    [Fact]
    public async Task 另一个连接持有写事务时_读取不被挡住()
    {
        using var writer = _database.OpenConnection();
        using var transaction = writer.BeginTransaction();
        using (var insert = writer.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO tags (id, name, color) VALUES ('11111111-1111-1111-1111-111111111111', 't', '#000000');";
            insert.ExecuteNonQuery();
        }

        var watch = Stopwatch.StartNew();
        // 读的必须是正在被写的那张表：共享缓存按表加锁，读别的表发现不了问题。
        var tags = await new SqliteTagRepository(_database).GetAllAsync();

        Assert.True(watch.ElapsedMilliseconds < 500, $"读取耗时 {watch.ElapsedMilliseconds} ms");
        Assert.Empty(tags); // 未提交的写入对读取不可见
        transaction.Rollback();
    }

    [Fact]
    public void 按连接查询历史使用索引_重复初始化不报错()
    {
        _database.Initialize();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "EXPLAIN QUERY PLAN SELECT * FROM connection_history WHERE connection_id = 'x' ORDER BY started_at DESC LIMIT 50;";
        using var reader = command.ExecuteReader();
        var plan = string.Empty;
        while (reader.Read())
        {
            plan += reader.GetString(3) + "\n";
        }

        Assert.Contains("idx_history_connection", plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 名字解析不响应取消时_探测仍按硬超时落定为离线()
    {
        var probe = new PresenceProbeService(null, (_, _, _) => new TaskCompletionSource().Task);

        var watch = Stopwatch.StartNew();
        var state = await probe.ProbeAsync("slow.example", 22, TimeSpan.FromMilliseconds(200), CancellationToken.None);

        Assert.Equal(PresenceState.Offline, state);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task 探测放弃的连接任务之后出错_不产生未观察的任务异常()
    {
        var marker = "probe-abandoned-" + Guid.NewGuid().ToString("N");
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception.Flatten().InnerExceptions.Any(x => x.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await ProbeThenFailAbandonedConnectAsync(marker);
            await ProbeThenFailAbandonedConnectAsync(marker, cancelBatch: true);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    // 单独成方法且不内联：返回后连接任务不再被任何栈引用，终结器才会处理它。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ProbeThenFailAbandonedConnectAsync(string marker, bool cancelBatch = false)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new PresenceProbeService(null, (_, _, _) => pending.Task);
        using var batch = new CancellationTokenSource();
        if (cancelBatch)
        {
            batch.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => probe.ProbeAsync("slow.example", 22, TimeSpan.FromSeconds(5), batch.Token));
        }
        else
        {
            var state = await probe.ProbeAsync("slow.example", 22, TimeSpan.FromMilliseconds(50), batch.Token);
            Assert.Equal(PresenceState.Offline, state);
        }

        // 相当于 TcpClient 被释放后，进行中的连接以 995 失败。
        pending.SetException(new IOException(marker));
        await Task.Delay(50);
    }
}
