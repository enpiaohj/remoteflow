using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>会话意外中断后的自动重连。规则见 <see cref="AutoReconnectPolicy"/>。</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// 自动重连正在新建的会话要放回的位置。自动重连<b>不能抢走当前选中的标签</b>——
    /// 用户可能正在另一个会话里输入。
    /// </summary>
    private readonly Dictionary<(Guid ProfileId, SessionKind Kind), (int Index, bool Select, int Attempt)>
        _reconnectPlacements = [];

    private void OnSessionStateForReconnect(object? sender, SessionStateChangedAggregatedEventArgs e)
    {
        if (_ui.RequeueIfNeeded(() => OnSessionStateForReconnect(sender, e)))
        {
            return;
        }

        if (Tabs.OfType<SessionTabViewModel>().FirstOrDefault(t => t.Session.SessionId == e.SessionId) is { } tab)
        {
            ConsiderAutoReconnect(tab, e.NewState);
        }
    }

    private void ConsiderAutoReconnect(SessionTabViewModel tab, ConnectionState newState)
    {
        if (newState == ConnectionState.Connected)
        {
            tab.ConnectedAtTick = Environment.TickCount64;
            return;
        }

        if (newState is not (ConnectionState.Failed or ConnectionState.Disconnected))
        {
            return;
        }

        var connectedFor = tab.ConnectedAtTick is { } since
            ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since)
            : (TimeSpan?)null;
        tab.ConnectedAtTick = null;

        if (!_settings.AutoReconnectDroppedSessions || _temporaryProfiles.ContainsKey(tab.Profile.Id))
        {
            return;
        }

        var attempt = AutoReconnectPolicy.NextAttempt(
            tab.Session.Protocol, tab.Session.Kind, newState, tab.Session.ErrorCode,
            tab.AutoReconnectAttempt, connectedFor);

        if (attempt == 0)
        {
            if (tab.AutoReconnectAttempt >= AutoReconnectPolicy.MaxAttempts)
            {
                tab.AutoReconnectMessage = "自动重新连接未成功，请手动重新连接。";
            }

            return;
        }

        tab.ScheduleAutoReconnect(
            _timerFactory, attempt, AutoReconnectPolicy.MaxAttempts, AutoReconnectPolicy.DelayFor(attempt),
            () => AutoReconnectAsync(tab, attempt));
    }

    private async Task AutoReconnectAsync(SessionTabViewModel tab, int attempt)
    {
        var kind = tab.Session.Kind;
        var profile = tab.Session.Profile;
        var key = (profile.Id, kind);
        try
        {
            if (!Tabs.Contains(tab))
            {
                return;
            }

            if ((await _sessions.GetProfilesAsync([profile.Id])).FirstOrDefault() is { } latest)
            {
                profile = latest;
            }

            // 需要临时输入账号或密码的连接不自动重连：不在用户没操作时弹出凭据输入框。
            if (_dialogs.SupportsConnectionCredentialPrompt
                && (await _sessions.GetCredentialRequirementAsync(profile)).Prompt != ConnectionCredentialPrompt.None)
            {
                tab.AutoReconnectMessage = "此连接需要输入凭据，请手动重新连接。";
                return;
            }

            // 查询期间标签可能已被关闭。
            var index = Tabs.IndexOf(tab);
            if (index < 0)
            {
                return;
            }

            if (!_openingProfileIds.Add(key))
            {
                return;
            }

            var wasSelected = ReferenceEquals(SelectedTab, tab);
            var selected = SelectedTab;
            await CloseSessionAsync(tab.Session.SessionId);
            if (!wasSelected && selected is not null && Tabs.Contains(selected))
            {
                SelectedTab = selected;
            }

            _reconnectPlacements[key] = (index, wasSelected, attempt);
            await _sessions.CreateSessionAsync(profile, kind: kind);
        }
        catch (Exception ex)
        {
            _reconnectPlacements.Remove(key);
            _openingProfileIds.Remove(key);
            _logger.LogWarning(ex, "自动重新连接失败：{ConnectionName}", profile.Name);
            tab.AutoReconnectMessage = "自动重新连接失败，请手动重新连接。";
        }
    }

    /// <summary>把新会话的标签放进工作区。自动重连建出来的放回原位置，且不改变用户当前的选择。</summary>
    private void PlaceSessionTab(SessionTabViewModel tab)
    {
        var key = (tab.Session.Profile.Id, tab.Session.Kind);
        if (!_reconnectPlacements.Remove(key, out var placement))
        {
            Tabs.Add(tab);
            SelectedTab = tab;
            return;
        }

        tab.AutoReconnectAttempt = placement.Attempt;
        Tabs.Insert(Math.Clamp(placement.Index, 1, Tabs.Count), tab);
        if (placement.Select)
        {
            SelectedTab = tab;
        }
    }
}
