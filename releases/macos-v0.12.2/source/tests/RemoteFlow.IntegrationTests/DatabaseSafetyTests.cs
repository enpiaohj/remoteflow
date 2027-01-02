using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Protocol.Ssh;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class DatabaseSafetyTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _workspace.Dispose();
    }

    private RemoteFlowDatabase NewDatabase()
        => new(_workspace.DatabasePath, NullLogger<RemoteFlowDatabase>.Instance);

    [Fact]
    public void 正常数据库通过完整性检查_且全新建库不产生备份()
    {
        var database = NewDatabase();
        database.Initialize(verifyIntegrity: false);
        database.Initialize(verifyIntegrity: true);

        Assert.Null(database.IntegrityIssue);
        Assert.False(Directory.Exists(database.BackupDirectory));
    }

    [Fact]
    public void 备份副本能独立打开且内容一致()
    {
        var database = NewDatabase();
        database.Initialize();
        using var source = database.OpenConnection();
        using (var insert = source.CreateCommand())
        {
            insert.CommandText = "INSERT INTO tags (id, name, color) VALUES ('22222222-2222-2222-2222-222222222222', '备份', '#000000');";
            insert.ExecuteNonQuery();
        }

        var path = database.CreateBackup(source, "schema1");

        Assert.NotNull(path);
        using var copy = new SqliteConnection($"Data Source={path};Pooling=False");
        copy.Open();
        using var count = copy.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM tags WHERE name = '备份';";
        Assert.Equal(1L, count.ExecuteScalar());
    }

    [Fact]
    public void 迁移备份只保留最近三份()
    {
        var database = NewDatabase();
        database.Initialize();
        using var source = database.OpenConnection();

        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(database.CreateBackup(source, "schema1"));
        }

        Assert.Equal(3, Directory.GetFiles(database.BackupDirectory, "*.db").Length);
    }

    [Fact]
    public void 超时放宽请求互不覆盖_全部结束后恢复原值()
    {
        var info = new ConnectionInfo("h", "u", new PasswordAuthenticationMethod("u", "p"))
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        var write = SshOperationTimeout.Extend(info, Timeout.InfiniteTimeSpan);
        var prompt = SshOperationTimeout.Extend(info, TimeSpan.FromMinutes(2));
        Assert.Equal(Timeout.InfiniteTimeSpan, info.Timeout);

        // 文件传输连接结束：正在进行的写入仍然不限时。
        prompt.Dispose();
        prompt.Dispose();
        Assert.Equal(Timeout.InfiniteTimeSpan, info.Timeout);

        write.Dispose();
        Assert.Equal(TimeSpan.FromSeconds(15), info.Timeout);
    }
}
