using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using Microsoft.Extensions.Logging;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>本机 → 远端的剪贴板与文本输入。剪贴板正文可能含密码，任何分支都不写进日志。</summary>
public sealed partial class VncSession
{
    /// <summary>最近一次双向同步过的文本：避免把远端刚发来的内容原样发回去，也避免每次切换焦点都重发。</summary>
    private string? _lastSyncedClipboard;

    private int _typing;

    /// <summary>把本机剪贴板文本同步给远端（受连接开关与只读模式约束）。</summary>
    public VncClipboardResult SendLocalClipboard(string text)
    {
        if (!Profile.Vnc.ClipboardFromLocal || Profile.Vnc.ViewOnly || State != ConnectionState.Connected || _closing)
        {
            return VncClipboardResult.Skipped;
        }

        var result = VncClipboardText.TryPrepare(text, out var prepared);
        if (result != VncClipboardResult.Sent)
        {
            return result;
        }

        if (string.Equals(prepared, Volatile.Read(ref _lastSyncedClipboard), StringComparison.Ordinal)
            || !TryEnqueue(new ClientCutTextMessage(prepared)))
        {
            return VncClipboardResult.Skipped;
        }

        Volatile.Write(ref _lastSyncedClipboard, prepared);
        _logger.LogInformation("VNC 会话 {SessionId} 已发送本机剪贴板（本机 → 远端）", SessionId);
        return VncClipboardResult.Sent;
    }

    /// <summary>
    /// 把文本逐字符作为键盘输入发给远端。适用于剪贴板无法传送的字符，以及不接受剪贴板的界面（如登录屏幕）。
    /// 返回实际发送的按键数；只读模式、未连接或上一次还没发完时返回 0。
    /// </summary>
    public async Task<int> TypeTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (Profile.Vnc.ViewOnly || State != ConnectionState.Connected
            || Interlocked.Exchange(ref _typing, 1) == 1)
        {
            return 0;
        }

        try
        {
            var keys = VncClipboardText.ToKeySymbols(text);
            var sent = 0;
            foreach (var key in keys)
            {
                if (State != ConnectionState.Connected || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                SendKeyStroke(key);
                // 分批发送并稍作停顿：一次灌进大量按键时，部分服务器会丢字。
                if (++sent % 20 == 0)
                {
                    await Task.Delay(15, cancellationToken);
                }
            }

            return sent;
        }
        finally
        {
            Interlocked.Exchange(ref _typing, 0);
        }
    }
}
