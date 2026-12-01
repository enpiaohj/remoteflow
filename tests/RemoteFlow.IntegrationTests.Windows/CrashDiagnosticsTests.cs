using RemoteFlow.App.Services;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

public sealed class CrashDiagnosticsTests
{
    [Fact]
    public void 同一错误一分钟内只弹一次_弹窗开着时不叠加()
    {
        long now = 0;
        var throttle = new ErrorDialogThrottle(() => now);

        Assert.True(throttle.TryOpen(new InvalidOperationException("甲")));
        Assert.False(throttle.TryOpen(new InvalidOperationException("乙"))); // 已有弹窗开着
        throttle.Closed();
        Assert.False(throttle.TryOpen(new InvalidOperationException("甲")));
        Assert.True(throttle.TryOpen(new InvalidOperationException("乙")));
        throttle.Closed();

        now = ErrorDialogThrottle.WindowMs + 1;
        Assert.True(throttle.TryOpen(new InvalidOperationException("甲")));
    }

    [Fact]
    public void 内存耗尽视为致命异常()
    {
        Assert.True(ErrorDialogThrottle.IsFatal(new OutOfMemoryException()));
        Assert.False(ErrorDialogThrottle.IsFatal(new InvalidOperationException()));
    }

    [Fact]
    public void 能为另一个进程写转储_且只保留最近三份()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rf-dump-" + Guid.NewGuid().ToString("N"));
        using var target = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            })!;
        try
        {
            Directory.CreateDirectory(directory);
            for (var i = 1; i <= 4; i++)
            {
                File.WriteAllText(Path.Combine(directory, $"RemoteFlow-crash-2020010{i}-000000.dmp"), "old");
            }

            var path = CrashDumpWriter.TryWrite(target.Id, directory, "ping");

            Assert.NotNull(path);
            Assert.True(new FileInfo(path).Length > 10_000);
            Assert.Equal(CrashDumpWriter.MaxDumps, Directory.GetFiles(directory, "*.dmp").Length);
            Assert.True(File.Exists(path));
        }
        finally
        {
            target.Kill();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void 拒绝给自己和其他名字的进程写转储()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rf-dump-" + Guid.NewGuid().ToString("N"));

        Assert.Null(CrashDumpWriter.TryWrite(Environment.ProcessId, directory, "testhost"));
        Assert.Null(CrashDumpWriter.TryWrite(4, directory, "RemoteFlow"));
        Assert.False(Directory.Exists(directory));
    }
}
