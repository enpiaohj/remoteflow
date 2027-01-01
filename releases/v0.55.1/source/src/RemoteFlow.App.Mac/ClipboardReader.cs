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
    internal static async Task<StreamClipboardSyncTracker.Payload?> ReadAsync(nint count, CancellationToken token)
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "..", "Helpers", "RemoteFlowClipboard");
        var start = new ProcessStartInfo(path)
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
            await child.StandardOutput.BaseStream.CopyToAsync(data, token).ConfigureAwait(false);
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            if (child.ExitCode != 0) return null;
            data.Position = 0;
            return JsonSerializer.Deserialize(data, ClipboardJson.Default.Payload);
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(); } catch (InvalidOperationException) { }
            }
        }
    }
}

[JsonSerializable(typeof(StreamClipboardSyncTracker.Payload))]
internal partial class ClipboardJson : JsonSerializerContext;
