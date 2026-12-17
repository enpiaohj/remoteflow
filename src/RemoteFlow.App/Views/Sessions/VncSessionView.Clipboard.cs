using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>本机剪贴板发往 VNC 远端。剪贴板正文可能含密码，不写日志、不显示在提示里。</summary>
public sealed partial class VncSessionView
{
    /// <summary>上次因无法传送而提示过的内容摘要：同一内容反复切换焦点时只提示一次。</summary>
    private int _lastUnsendableClipboard;

    private void OnImageGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => SyncLocalClipboard();

    private void SyncLocalClipboard()
    {
        if (!_session.Profile.Vnc.ClipboardFromLocal || _session.Profile.Vnc.ViewOnly
            || ReadClipboardText() is not { } text)
        {
            return;
        }

        var result = _session.SendLocalClipboard(text);
        if (result is VncClipboardResult.UnsupportedCharacters or VncClipboardResult.TooLarge
            && _lastUnsendableClipboard != text.GetHashCode())
        {
            _lastUnsendableClipboard = text.GetHashCode();
            OnSessionNotice(result == VncClipboardResult.TooLarge
                ? "剪贴板内容过长，未发送到远端计算机。"
                : "剪贴板中有中文等字符，VNC 剪贴板无法传送，因此未发送。可在“更多会话操作”中选择“将剪贴板内容作为键盘输入发送”。");
        }
    }

    private async void TypeClipboard()
    {
        try
        {
            if (_session.Profile.Vnc.ViewOnly)
            {
                OnSessionNotice("此连接为只读模式，无法发送键盘输入。");
                return;
            }

            if (ReadClipboardText() is not { } text)
            {
                OnSessionNotice("剪贴板中没有文本。");
                return;
            }

            if (text.Length > VncClipboardText.MaxTypedLength)
            {
                OnSessionNotice($"剪贴板内容超过 {VncClipboardText.MaxTypedLength} 个字符，未发送。");
                return;
            }

            // 换行会在远端当作回车执行，多行内容先确认。
            var lines = text.ReplaceLineEndings("\n").Count(c => c == '\n');
            if (lines > 0 && !await _dialogs.ConfirmAsync(
                    "发送为键盘输入",
                    $"剪贴板内容包含 {lines} 处换行，远端计算机会把每处换行当作按下 Enter。\n\n要继续发送吗？"))
            {
                return;
            }

            _image.Focus();
            await _session.TypeTextAsync(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送键盘输入失败（会话 {SessionId}）", _session.SessionId);
        }
    }

    private static string? ReadClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() && Clipboard.GetText() is { Length: > 0 } text ? text : null;
        }
        catch (Exception)
        {
            // 剪贴板被其他进程占用：本次放弃，下次切换焦点时再试。
            return null;
        }
    }
}
