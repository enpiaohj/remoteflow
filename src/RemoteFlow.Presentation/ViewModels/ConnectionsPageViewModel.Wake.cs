using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>网络唤醒：发送唤醒数据包，按用户选择在计算机可访问后自动连接。</summary>
public sealed partial class ConnectionsPageViewModel
{
    private static readonly TimeSpan WakeWaitLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan WakeProbeInterval = TimeSpan.FromSeconds(3);

    private readonly IWakeOnLanSender? _wakeSender;

    /// <summary>正在等待唤醒的连接 → 取消令牌。只在界面线程上访问。</summary>
    private readonly Dictionary<Guid, CancellationTokenSource> _wakeWaits = [];

    /// <summary>当前平台能否发送唤醒数据包。</summary>
    public bool SupportsWake => _wakeSender is not null;

    public bool IsWaitingForWake(ConnectionItemViewModel? item)
        => item is not null && _wakeWaits.ContainsKey(item.Id);

    [RelayCommand]
    private async Task WakeAsync(ConnectionItemViewModel? item)
    {
        item ??= SelectedItem;
        if (item is null || _wakeSender is null)
        {
            return;
        }

        // 正在等待时再次选择该菜单项即取消等待。
        if (_wakeWaits.Remove(item.Id, out var waiting))
        {
            await waiting.CancelAsync();
            return;
        }

        var profile = item.Profile;
        if (profile.Network.JumpConnectionId is not null)
        {
            await _dialogs.ShowMessageAsync("网络唤醒", "经跳转主机的连接无法从本机发送唤醒数据包：唤醒数据包只在本地网络内有效。");
            return;
        }

        if (!WakeOnLan.TryNormalizeMac(profile.Network.MacAddress, out var mac))
        {
            await _dialogs.ShowMessageAsync(
                "网络唤醒",
                "此连接尚未设置物理地址（MAC）。\n\n请编辑连接，在“网络”页签中填写“物理地址”；计算机在线且与本机位于同一网络时，可选择“从网络读取”。");
            return;
        }

        try
        {
            if (await _wakeSender.SendAsync(mac) == 0)
            {
                await _dialogs.ShowMessageAsync("网络唤醒", "没有可用的网络接口，唤醒数据包未发出。", DialogKind.Error);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送唤醒数据包失败");
            await _dialogs.ShowMessageAsync("网络唤醒", "发送唤醒数据包失败。", DialogKind.Error);
            return;
        }

        const string sent = "唤醒数据包已发送。目标计算机须在固件和网卡设置中启用网络唤醒，并与本机位于同一网络。";
        if (_probe is null || !profile.IsDirectlyReachable)
        {
            await _dialogs.ShowMessageAsync("网络唤醒", sent);
            return;
        }

        if (await _dialogs.ConfirmAsync(
                "网络唤醒",
                $"{sent}\n\n是否在“{profile.Name}”可访问后自动连接？最多等待 {WakeWaitLimit.TotalMinutes:0} 分钟；"
                + "再次选择该连接的“取消唤醒后连接”可取消。",
                "自动连接"))
        {
            await ConnectWhenAwakeAsync(profile);
        }
    }

    private async Task ConnectWhenAwakeAsync(ConnectionProfile profile)
    {
        using var cancellation = new CancellationTokenSource(WakeWaitLimit);
        _wakeWaits[profile.Id] = cancellation;
        try
        {
            while (true)
            {
                var state = await _probe!.ProbeAsync(
                    profile.Host, profile.Port, PresenceProbeService.DefaultTimeout, cancellation.Token);
                if (state == PresenceState.Online)
                {
                    OpenConnectionRequested?.Invoke(this, profile);
                    return;
                }

                await Task.Delay(WakeProbeInterval, cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // 仍在字典里说明是等到超时，而不是用户取消。
            if (_wakeWaits.TryGetValue(profile.Id, out var current) && ReferenceEquals(current, cancellation))
            {
                await _dialogs.ShowMessageAsync(
                    "网络唤醒", $"等待了 {WakeWaitLimit.TotalMinutes:0} 分钟，“{profile.Name}”仍无法访问。");
            }
        }
        finally
        {
            if (_wakeWaits.TryGetValue(profile.Id, out var current) && ReferenceEquals(current, cancellation))
            {
                _wakeWaits.Remove(profile.Id);
            }
        }
    }
}
