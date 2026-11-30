using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// 发往远端的数据与窗口尺寸变更都经队列由后台线程按顺序发送：远端暂停接收时写入会长时间阻塞，
/// 不能发生在调用方（界面）线程上。
/// </summary>
public sealed partial class SshSession
{
    private Channel<Outbound>? _outbound;

    /// <summary>一条待发送项：<see cref="Data"/> 非空为输入，否则为窗口尺寸变更。</summary>
    private readonly record struct Outbound(byte[]? Data, uint Columns, uint Rows, uint Width, uint Height);

    private void StartWriter(ShellStream shell, ConnectionInfo info, TimeSpan connectTimeout)
    {
        var channel = Channel.CreateUnbounded<Outbound>(new UnboundedChannelOptions { SingleReader = true });
        _outbound = channel;
        _ = Task.Run(() => WriteLoopAsync(shell, info, connectTimeout, channel.Reader), CancellationToken.None);
    }

    private async Task WriteLoopAsync(
        ShellStream shell, ConnectionInfo info, TimeSpan connectTimeout, ChannelReader<Outbound> reader)
    {
        await foreach (var item in reader.ReadAllAsync())
        {
            if (_closing || _disposed)
            {
                return;
            }

            try
            {
                if (item.Data is { } data)
                {
                    // 远端暂停接收时 SSH.NET 按 ConnectionInfo.Timeout 放弃写入，而缓冲区里已发出的部分
                    // 下次会再发一遍（实测：发 4 MB，对端收到多出约 16 KB）。因此写入期间不设时限；
                    // 链路断开或会话关闭时写入会立即返回，不会一直挂着。
                    info.Timeout = Timeout.InfiniteTimeSpan;
                    try
                    {
                        shell.Write(data, 0, data.Length);
                        shell.Flush();
                    }
                    finally
                    {
                        info.Timeout = connectTimeout;
                    }
                }
                else
                {
                    shell.ChangeWindowSize(item.Columns, item.Rows, item.Width, item.Height);
                }
            }
            catch (Exception ex)
            {
                if (_closing || _disposed)
                {
                    return;
                }

                // 单次发送失败不在这里改会话状态；连接中断由错误事件处理。
                _logger.LogWarning(ex, "SSH 会话 {SessionId} 发送数据失败", SessionId);
            }
        }
    }
}
