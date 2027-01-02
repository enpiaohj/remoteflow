using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 延迟提供的剪贴板内容可能长时间等待其他应用。仅在序号变化或主动粘贴时启动，
/// 由独立进程的 AppKit 主线程读取，数据只经过父子进程间的管道。
/// </summary>
internal static class ClipboardReader
{
    private const int MaxPayloadBytes = 4 * 1024 * 1024;

    internal static string HelperPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "..", "Helpers", "RemoteFlowClipboard");

    internal static bool IsAvailable() => File.Exists(HelperPath);

    internal enum ReadStatus
    {
        Ok,
        ChangeCountMismatch,
        Oversized,
        Failed,
    }

    internal readonly record struct ReadResult(ReadStatus Status, StreamClipboardSyncTracker.Payload? Payload);

    internal static async Task<ReadResult> ReadAsync(nint count, CancellationToken token)
    {
        var start = new ProcessStartInfo(HelperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            using (var input = new BinaryWriter(child.StandardInput.BaseStream))
                input.Write((long)count);
            await using var data = new MemoryStream();
            var buf = new byte[16 * 1024];
            var stdout = child.StandardOutput.BaseStream;
            while (true)
            {
                var n = await stdout.ReadAsync(buf, token).ConfigureAwait(false);
                if (n <= 0) break;
                if (data.Length + n > MaxPayloadBytes)
                    return new ReadResult(ReadStatus.Oversized, null);
                data.Write(buf, 0, n);
            }
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            if (child.ExitCode == 2) return new ReadResult(ReadStatus.ChangeCountMismatch, null);
            if (child.ExitCode != 0) return new ReadResult(ReadStatus.Failed, null);
            data.Position = 0;
            var payload = JsonSerializer.Deserialize(data, ClipboardJson.Default.Payload);
            return payload is not null
                ? new ReadResult(ReadStatus.Ok, payload)
                : new ReadResult(ReadStatus.Failed, null);
        }
        finally
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(500);
                }
            }
            catch
            {
                // 子进程已在竞态中退出或无权限（ESRCH/EPERM），不掩盖原始取消/超时异常。
            }
        }
    }
}

[JsonSerializable(typeof(StreamClipboardSyncTracker.Payload))]
internal partial class ClipboardJson : JsonSerializerContext;
