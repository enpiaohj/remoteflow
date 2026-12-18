using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>SSH 系统代理（SOCKS5）：把一条在线的 SSH 连接设为本机系统代理。</summary>
public sealed partial class ConnectionsPageViewModel
{
    private readonly ISshProxyService? _proxy;

    /// <summary>代理是否处于激活 / 启动中（状态栏指示器与菜单头的判断依据）。</summary>
    public bool IsProxyActive => _proxy is { State: SocksProxyState.Active or SocksProxyState.Starting };

    /// <summary>状态栏显示的代理目标名（未启用为 null）。</summary>
    public string? ProxyTargetName { get; private set; }

    /// <summary>代理状态变化后通知（状态栏、设置页等外部消费者自行重算）。</summary>
    public event EventHandler? ProxyStateChanged;

    /// <summary>指定连接是否是当前代理目标。</summary>
    public bool IsProxyTarget(ConnectionItemViewModel? item)
        => item is not null && IsProxyActive && _settings.ProxyConnectionId == item.Id;

    /// <summary>
    /// 右键菜单「设为系统代理 / 停止系统代理」。仅 SSH 连接可用；
    /// 未连接时先自动建立 SSH 连接，连接成功后启用代理。
    /// </summary>
    [RelayCommand]
    private async Task ToggleProxyAsync(ConnectionItemViewModel? item)
    {
        if (item is null || _proxy is null)
        {
            return;
        }

        var profile = item.Profile;
        if (profile.Protocol != ProtocolType.Ssh)
        {
            return;
        }

        // 已是目标：执行停止。
        if (IsProxyTarget(item))
        {
            await StopProxyInternalAsync();
            return;
        }

        // 其他连接正在代理：先确认替换，确认后先停旧的再启新的。
        if (IsProxyActive && _settings.ProxyConnectionId is { } other && other != item.Id)
        {
            var otherName = _allItems.FirstOrDefault(i => i.Id == other)?.Name ?? other.ToString();
            var confirmed = await _dialogs.ConfirmAsync(
                "更换代理连接",
                $"“{otherName}”正在作为系统代理。要改用“{profile.Name}”吗？",
                "更换");
            if (!confirmed)
            {
                return;
            }

            await StopProxyInternalAsync();
        }

        // 系统已有代理设置（如 v2ray 等）：启用会临时替换、停止时恢复，给用户明确确认。
        var conflict = _proxy.DescribeSystemProxyConflict();
        if (conflict is not null)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "系统已有代理设置",
                $"{conflict}。\n\n"
                + $"启用“{profile.Name}”作为系统代理会临时替换该设置（停止代理时自动恢复原设置）。\n"
                + "确定继续吗？",
                "继续启用");
            if (!confirmed)
            {
                return;
            }
        }

        // 未连接：先自动建立 SSH 连接（弹主机密钥 / 凭据确认属正常流程），成功后启用代理。
        if (_sessions is null || !_sessions.HasConnectedSession(profile.Id))
        {
            var connected = await EnsureSessionConnectedAsync(profile);
            if (!connected)
            {
                return; // 连接失败 / 取消：EnsureSessionConnectedAsync 已给出提示
            }
        }

        try
        {
            await _proxy.StartAsync(profile, _settings.ProxyLocalPort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动 SSH 系统代理失败：{Name}", profile.Name);
            await _dialogs.ShowMessageAsync(
                "设为系统代理",
                $"无法通过“{profile.Name}”建立代理：{ex.Message}",
                DialogKind.Error);
        }
    }

    /// <summary>
    /// 未连接时建立会话并等待连接成功。打开会话 Tab（正常连接漏斗），轮询会话状态。
    /// </summary>
    /// <returns>true 表示会话已连接；false 表示连接失败 / 超时 / 取消（已提示，无需再报错）。</returns>
    private async Task<bool> EnsureSessionConnectedAsync(ConnectionProfile profile)
    {
        var confirmed = await _dialogs.ConfirmAsync(
            "设为系统代理",
            $"“{profile.Name}”当前未连接。要先建立 SSH 连接再启用系统代理吗？",
            "连接并启用");
        if (!confirmed)
        {
            return false;
        }

        // 走统一连接漏斗：MainViewModel 负责开会话 Tab 与交互（主机密钥 / 凭据）。
        OpenConnectionRequested?.Invoke(this, profile);

        // 等待连接：Connecting 期间出现主机密钥 / 键盘交互等弹窗属正常流程，耐心等。
        // 连接失败（Failed）立即报错；总超时 90 秒（覆盖慢速网络）。
        var deadline = TimeSpan.FromSeconds(90);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < deadline)
        {
            var state = _sessions?.GetSessionState(profile.Id);
            if (state == ConnectionState.Connected)
            {
                return true;
            }

            if (state == ConnectionState.Failed)
            {
                var error = _sessions?.GetSession(profile.Id)?.ErrorMessage;
                await _dialogs.ShowMessageAsync(
                    "设为系统代理",
                    $"连接“{profile.Name}”失败：{error ?? "连接被取消。"}",
                    DialogKind.Error);
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        await _dialogs.ShowMessageAsync(
            "设为系统代理",
            $"等待“{profile.Name}”连接超时，未启用代理。可以在连接成功后再试。",
            DialogKind.Warning);
        return false;
    }

    /// <summary>状态栏 / 设置页的「停止代理」。</summary>
    [RelayCommand]
    public async Task StopProxyAsync()
    {
        await StopProxyInternalAsync();
    }

    private async Task StopProxyInternalAsync()
    {
        if (_proxy is null)
        {
            return;
        }

        try
        {
            await _proxy.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "停止 SSH 系统代理失败");
        }
    }

    /// <summary>列表重载 / 行对象重建后，把代理目标徽标补回到对应行。</summary>
    internal void ApplyProxyRowState()
    {
        var active = IsProxyActive;
        foreach (var row in _allItems)
        {
            row.IsProxyTarget = active && row.Id == _settings.ProxyConnectionId;
        }
    }

    /// <summary>代理状态事件到达（任意线程）：marshal 后刷新展示状态。</summary>
    private void OnProxyStateChanged(object? sender, SocksProxyStateChangedEventArgs e)
    {
        if (_ui.RequeueIfNeeded(() => OnProxyStateChanged(sender, e)))
        {
            return;
        }

        var active = IsProxyActive;
        ProxyTargetName = active
            ? _allItems.FirstOrDefault(i => i.Id == _settings.ProxyConnectionId)?.Name
            : null;

        OnPropertyChanged(nameof(IsProxyActive));
        OnPropertyChanged(nameof(ProxyTargetName));
        foreach (var row in _allItems)
        {
            row.IsProxyTarget = active && row.Id == _settings.ProxyConnectionId;
        }

        ProxyStateChanged?.Invoke(this, EventArgs.Empty);
    }
}
