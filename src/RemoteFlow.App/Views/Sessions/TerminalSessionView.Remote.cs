using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging;
using RemoteFlow.Presentation.Terminal;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 内容由远端决定的终端请求：打开链接、写剪贴板（OSC 52）、提醒（响铃 / OSC 9 / OSC 777）。
/// 远端服务器不可信，逐项经 <see cref="TerminalRemoteRequest"/> 校验；日志不记录内容。
/// </summary>
public sealed partial class TerminalSessionView
{
    private Window? _attentionWindow;

    /// <summary>重建终端页面后回填历史输出期间，其中的复制与提醒是旧的，不再执行。</summary>
    private long _ignoreRemoteEffectsUntil;

    /// <summary>用户此刻正看着这个终端：标签已选中且应用程序窗口在前台。</summary>
    private bool IsBeingViewed => IsVisible && Window.GetWindow(this) is { IsActive: true };

    private void OpenRemoteLink(JsonElement message)
    {
        if (!TerminalRemoteRequest.TryGetOpenableLink(message.GetProperty("url").GetString(), out var link))
        {
            _logger.LogInformation("终端链接不是网页地址，已忽略（会话 {SessionId}）", _session.SessionId);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开终端链接失败（会话 {SessionId}）", _session.SessionId);
        }
    }

    private void WriteRemoteClipboard(JsonElement message)
    {
        // 只允许正在查看的会话写入：后台会话悄悄改掉剪贴板，用户下一次粘贴就会贴出意料之外的内容。
        if (!_settings.SshAllowRemoteClipboard || Environment.TickCount64 < _ignoreRemoteEffectsUntil
            || !IsBeingViewed
            || !TerminalRemoteRequest.TryDecodeClipboard(message.GetProperty("data").GetString(), out var text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入远端复制的内容失败（会话 {SessionId}）", _session.SessionId);
        }
    }

    private void HandleRemoteNotify(JsonElement message)
    {
        if (!_settings.TerminalAttentionAlerts || Environment.TickCount64 < _ignoreRemoteEffectsUntil || IsBeingViewed)
        {
            return;
        }

        _viewModel.RequestAttention(TerminalRemoteRequest.SanitizeNotification(message.GetProperty("text").GetString()));
    }

    // 会话回到用户眼前（切到标签，或应用程序回到前台）时清除提醒。
    private void WatchWindowActivation()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _attentionWindow))
        {
            return;
        }

        UnwatchWindowActivation();
        _attentionWindow = window;
        if (window is not null)
        {
            window.Activated += OnWindowActivated;
        }
    }

    private void UnwatchWindowActivation()
    {
        if (_attentionWindow is not null)
        {
            _attentionWindow.Activated -= OnWindowActivated;
            _attentionWindow = null;
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e) => ClearAttentionIfViewed();

    private void ClearAttentionIfViewed()
    {
        if (!_disposed && IsBeingViewed)
        {
            _viewModel.ClearAttention();
        }
    }
}
