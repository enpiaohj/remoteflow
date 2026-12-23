using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>
/// 远程 Hysteria2 代理多用户与实时在线状态管理对话框视图模型（密钥仅在对话框打开期间短暂驻留内存，关闭即清空）。
/// 权限分级：第 1 个用户（服务端 <c>users[0]</c>）为管理员，可查看所有在线用户、添加成员、共享并移除所有其他设备/用户；
/// 第 2 个及以后接入的设备仅可复制本设备共享链接或移除本设备。
/// </summary>
public sealed partial class ProxyUsersDialogViewModel : ObservableObject, IDisposable
{
    private readonly ConnectionProfile _sshProfile;
    private readonly Func<CancellationToken, Task<RemoteServerUsersSnapshot>> _listAsync;
    private readonly Func<string, CancellationToken, Task<RemoteServerUsersSnapshot>> _addAsync;
    private readonly Func<string, CancellationToken, Task<RemoteServerUsersSnapshot>> _removeAsync;
    private readonly IDialogService _dialogs;
    private string? _currentAccountName;
    private readonly Func<string, CancellationToken, Task<bool>>? _matchesLocalPasswordAsync;
    private readonly Func<Task>? _onSelfRemovedAsync;
    private readonly Func<CancellationToken, Task<RemoteServerUsersSnapshot>>? _enableMonitoringAsync;
    private readonly Func<CancellationToken, Task<RemoteServerUsersSnapshot>>? _claimAdminAsync;
    private readonly Action? _onAdminClaimed;
    private readonly Action? _openSettingsAction;
    private RemoteServerUsersSnapshot? _snapshot;

    public ProxyUsersDialogViewModel(
        ConnectionProfile sshProfile,
        Func<CancellationToken, Task<RemoteServerUsersSnapshot>> listAsync,
        Func<string, CancellationToken, Task<RemoteServerUsersSnapshot>> addAsync,
        Func<string, CancellationToken, Task<RemoteServerUsersSnapshot>> removeAsync,
        IDialogService dialogs,
        string? currentAccountName = null,
        Func<string, CancellationToken, Task<bool>>? matchesLocalPasswordAsync = null,
        Func<Task>? onSelfRemovedAsync = null,
        Func<CancellationToken, Task<RemoteServerUsersSnapshot>>? enableMonitoringAsync = null,
        Action? openSettingsAction = null,
        Func<CancellationToken, Task<RemoteServerUsersSnapshot>>? claimAdminAsync = null,
        Action? onAdminClaimed = null)
    {
        _sshProfile = sshProfile;
        _listAsync = listAsync;
        _addAsync = addAsync;
        _removeAsync = removeAsync;
        _dialogs = dialogs;
        _currentAccountName = currentAccountName;
        _matchesLocalPasswordAsync = matchesLocalPasswordAsync;
        _onSelfRemovedAsync = onSelfRemovedAsync;
        _enableMonitoringAsync = enableMonitoringAsync;
        _openSettingsAction = openSettingsAction;
        _claimAdminAsync = claimAdminAsync;
        _onAdminClaimed = onAdminClaimed;
    }

    public string ServerTitle => $"代理用户 · {_sshProfile.Name}";
    public ObservableCollection<ProxyUserRow> Users { get; } = [];
    public bool ShowOpenSettingsLink => _openSettingsAction is not null;

    [ObservableProperty]
    private string _subtitle = "正在读取远程服务器已授权设备与在线状态…";

    [ObservableProperty]
    private string _newUserName = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isCurrentUserAdmin;

    [ObservableProperty]
    private bool _needsEnableMonitoring;

    [ObservableProperty]
    private string _roleNoticeText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isStatusError;

    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);
    public bool ShowRoleNotice => !IsCurrentUserAdmin && !string.IsNullOrEmpty(RoleNoticeText);
    public bool CanAddUser => IsCurrentUserAdmin && !IsBusy && !string.IsNullOrWhiteSpace(NewUserName);
    public bool CanClaimAdmin => !IsCurrentUserAdmin && !IsBusy && _claimAdminAsync is not null && _snapshot is { Users.Count: > 0 };

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAddUser));
        OnPropertyChanged(nameof(CanClaimAdmin));
        RefreshRowGuards();
    }

    partial void OnIsCurrentUserAdminChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAddUser));
        OnPropertyChanged(nameof(ShowRoleNotice));
        OnPropertyChanged(nameof(CanClaimAdmin));
    }

    partial void OnRoleNoticeTextChanged(string value) => OnPropertyChanged(nameof(ShowRoleNotice));
    partial void OnNewUserNameChanged(string value) => OnPropertyChanged(nameof(CanAddUser));
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = string.Empty;
        IsStatusError = false;
        try
        {
            await ApplySnapshotAsync(await _listAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            Subtitle = $"{_sshProfile.Host} · 读取失败";
            IsCurrentUserAdmin = false;
            NeedsEnableMonitoring = false;
            RoleNoticeText = string.Empty;
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task EnableMonitoringAsync()
    {
        if (!IsCurrentUserAdmin || _enableMonitoringAsync is null || IsBusy) return;
        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var updated = await _enableMonitoringAsync(CancellationToken.None);
            await ApplySnapshotAsync(updated);
            SetStatus("已启用本机回环在线监控（仅 127.0.0.1 可访问，不对外开放端口，未更改任何用户密钥）。", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenSettings() => _openSettingsAction?.Invoke();

    [RelayCommand]
    private async Task ClaimAdminAsync()
    {
        if (IsCurrentUserAdmin || _claimAdminAsync is null || _snapshot is not { Users.Count: > 0 } || IsBusy)
            return;

        var oldAdmin = _snapshot.Users[0].Name;
        var currentLabel = string.IsNullOrWhiteSpace(_currentAccountName) ? "当前设备" : $"当前设备“{_currentAccountName}”";
        var ok = await _dialogs.ConfirmAsync(
            "设为管理员设备",
            $"当前远程代理管理员为“{oldAdmin}”。如因修改计算机名、重装系统或更换设备导致管理权变更，可通过已验证的 SSH 权限将{currentLabel}设为管理员。\n\n" +
            $"• 接管后，本机将获得成员管理、在线用户监控、重新部署与卸载远程服务权限；\n" +
            $"• 原管理员“{oldAdmin}”将保留为普通授权设备，所有既有设备密钥均不重置且不断线。\n\n是否继续？",
            "设为管理员",
            isDanger: false);
        if (!ok) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var updated = await _claimAdminAsync(CancellationToken.None);
            if (updated.Users.Count > 0)
                _currentAccountName = updated.Users[0].Name;
            _onAdminClaimed?.Invoke();
            await ApplySnapshotAsync(updated);
            SetStatus($"已将“{_currentAccountName ?? "当前设备"}”设为管理员；原管理员“{oldAdmin}”已保留为普通授权设备。", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddUserAsync()
    {
        var name = NewUserName.Trim();
        if (!IsCurrentUserAdmin || string.IsNullOrEmpty(name) || IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var updated = await _addAsync(name, CancellationToken.None);
            await ApplySnapshotAsync(updated);
            NewUserName = string.Empty;

            var added = updated.Users.FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
            if (added is not null)
            {
                var uri = BuildUserUri(updated, added);
                await _dialogs.CopyToClipboardAsync(uri);
                SetStatus($"已添加用户“{added.Name}”并复制其专属共享链接，对方粘贴导入即可使用（无需 SSH 权限）。", isError: false);
            }
            else
            {
                SetStatus($"已添加用户“{name}”。", isError: false);
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyShareUriAsync(ProxyUserRow? row)
    {
        if (row is null || _snapshot is null || !row.CanCopyLink) return;
        var user = _snapshot.Users.FirstOrDefault(u => string.Equals(u.Name, row.Name, StringComparison.OrdinalIgnoreCase));
        if (user is null) return;

        var uri = BuildUserUri(_snapshot, user);
        await _dialogs.CopyToClipboardAsync(uri);
        SetStatus($"已复制用户“{user.Name}”的专属共享链接（含固定证书指纹），对方导入即可使用。", isError: false);
    }

    [RelayCommand]
    private async Task RemoveUserAsync(ProxyUserRow? row)
    {
        if (row is null || IsBusy || !row.CanRemove || row.IsAdmin) return;
        var isSelf = row.IsCurrentDevice;
        var title = isSelf ? "移除当前设备" : "移除代理用户";
        var message = isSelf
            ? $"确定移除当前设备“{row.Name}”？移除后将立即停止本地网络代理并删除本地对应节点，其他设备不受影响。"
            : $"确定移除用户“{row.Name}”？移除后该用户的共享链接将立即失效，其他设备与用户不受影响。";
        var confirmLabel = isSelf ? "移除本设备" : "移除";

        var ok = await _dialogs.ConfirmAsync(title, message, confirmLabel, isDanger: true);
        if (!ok) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var updated = await _removeAsync(row.Name, CancellationToken.None);
            if (isSelf)
            {
                _currentAccountName = null;
                if (_onSelfRemovedAsync is not null)
                    await _onSelfRemovedAsync();
            }
            await ApplySnapshotAsync(updated);
            SetStatus(
                isSelf ? $"已移除当前设备“{row.Name}”并清理本地节点。" : $"已移除用户“{row.Name}”，远程服务已更新。",
                isError: false);
        }
        catch (RemoteProxyServiceNotDeployedException) when (isSelf)
        {
            _currentAccountName = null;
            if (_onSelfRemovedAsync is not null)
                await _onSelfRemovedAsync();
            Users.Clear();
            SetStatus("远程代理服务已不存在，已停止本地代理并清理本地节点。", isError: false);
        }
        catch (InvalidOperationException ex) when (isSelf && ex.Message.Contains("未找到用户", StringComparison.Ordinal))
        {
            _currentAccountName = null;
            if (_onSelfRemovedAsync is not null)
                await _onSelfRemovedAsync();
            SetStatus("当前设备已不在远程用户列表中，已清理本地节点。", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplySnapshotAsync(RemoteServerUsersSnapshot snapshot)
    {
        _snapshot = snapshot;
        int currentIndex = await ResolveCurrentDeviceIndexAsync(snapshot);
        bool isAdmin = currentIndex == 0;
        IsCurrentUserAdmin = isAdmin;
        NeedsEnableMonitoring = isAdmin && !snapshot.OnlineMonitoringEnabled && _enableMonitoringAsync is not null;

        if (isAdmin)
        {
            RoleNoticeText = string.Empty;
        }
        else if (currentIndex > 0)
        {
            RoleNoticeText = "当前设备为普通授权设备，仅可复制本设备共享链接或移除本设备；查看在线用户、管理成员及卸载服务请在管理员设备上操作。";
        }
        else
        {
            RoleNoticeText = "本地尚未接入此服务器（当前为只读视图）。请先接入现有服务，或在管理员设备上管理成员。";
        }

        var activityMap = (snapshot.Activities ?? [])
            .ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

        int onlineUsers = 0;
        int totalConnections = 0;
        Users.Clear();
        for (int i = 0; i < snapshot.Users.Count; i++)
        {
            var u = snapshot.Users[i];
            bool rowIsAdmin = i == 0;
            bool rowIsCurrent = i == currentIndex;
            bool canCopy = isAdmin || rowIsCurrent;
            bool canRemove = !rowIsAdmin && !IsBusy && (isAdmin || rowIsCurrent);
            string removeLabel = !isAdmin && rowIsCurrent ? "移除本设备" : "移除";
            string copyTip = canCopy ? "复制该用户的专属共享链接" : "仅管理员可复制其他设备的共享链接";
            string removeTip = rowIsAdmin
                ? "管理员帐户不可移除"
                : canRemove
                    ? (rowIsCurrent ? "从远程服务移除本设备并清理本地节点" : "从远程服务移除此用户并立即失效其密钥")
                    : "仅管理员可移除其他设备与用户";

            activityMap.TryGetValue(u.Name, out var act);
            bool isOnline = act is { IsOnline: true };
            if (isOnline)
            {
                onlineUsers++;
                totalConnections += act!.ActiveConnections;
            }

            // 仅管理员可查看所有用户的实时在线连接与流量信息；普通用户只看自身状态。
            string onlineText = string.Empty;
            if (snapshot.OnlineMonitoringEnabled && (isAdmin || rowIsCurrent))
            {
                onlineText = isOnline
                    ? $"在线 · {act!.ActiveConnections} 条连接 · {FormatBytes(act.UploadBytes + act.DownloadBytes)}"
                    : "空闲";
            }

            Users.Add(new ProxyUserRow(
                Name: u.Name,
                IsAdmin: rowIsAdmin,
                IsCurrentDevice: rowIsCurrent,
                IsOnline: snapshot.OnlineMonitoringEnabled && (isAdmin || rowIsCurrent) && isOnline,
                OnlineText: onlineText,
                CanCopyLink: canCopy,
                CanRemove: canRemove,
                RemoveLabel: removeLabel,
                CopyTooltip: copyTip,
                RemoveTooltip: removeTip));
        }

        Subtitle = snapshot.OnlineMonitoringEnabled && isAdmin
            ? $"{snapshot.ServerHost}:{snapshot.ListenPort} (UDP) · 在线 {onlineUsers} / 已授权 {snapshot.Users.Count}（当前活跃连接 {totalConnections} 条）"
            : $"{snapshot.ServerHost}:{snapshot.ListenPort} (UDP) · 共 {snapshot.Users.Count} 个已授权设备/用户（每人独立密钥，互不影响）";
        OnPropertyChanged(nameof(CanClaimAdmin));
    }

    private async Task<int> ResolveCurrentDeviceIndexAsync(RemoteServerUsersSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(_currentAccountName))
        {
            for (int i = 0; i < snapshot.Users.Count; i++)
            {
                if (string.Equals(snapshot.Users[i].Name, _currentAccountName.Trim(), StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        if (_matchesLocalPasswordAsync is not null)
        {
            for (int i = 0; i < snapshot.Users.Count; i++)
            {
                if (await _matchesLocalPasswordAsync(snapshot.Users[i].Password, CancellationToken.None))
                    return i;
            }
        }

        return -1;
    }

    private void RefreshRowGuards()
    {
        foreach (var row in Users)
            row.CanRemove = !row.IsAdmin && !IsBusy && (IsCurrentUserAdmin || row.IsCurrentDevice);
    }

    private string BuildUserUri(RemoteServerUsersSnapshot snapshot, RemoteProxyUser user)
    {
        var label = string.Equals(user.Name, "default", StringComparison.OrdinalIgnoreCase)
            ? $"{_sshProfile.Name} · Hy2"
            : $"{_sshProfile.Name} ({user.Name})";
        return Hysteria2Uri.BuildShareUri(
            snapshot.ServerHost,
            snapshot.ListenPort,
            user.Password,
            snapshot.Sni,
            snapshot.TlsFingerprintSha256,
            snapshot.UseSalamanderObfs,
            snapshot.ObfsPassword,
            snapshot.UpMbps,
            snapshot.DownMbps,
            label);
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{(bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture)} MB";
        return $"{(bytes / (1024.0 * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture)} GB";
    }

    private void SetStatus(string message, bool isError)
    {
        IsStatusError = isError;
        StatusMessage = message;
    }

    public void Dispose()
    {
        _snapshot = null;
        Users.Clear();
    }
}

public sealed partial class ProxyUserRow(
    string Name,
    bool IsAdmin,
    bool IsCurrentDevice,
    bool IsOnline,
    string OnlineText,
    bool CanCopyLink,
    bool CanRemove,
    string RemoveLabel,
    string CopyTooltip,
    string RemoveTooltip) : ObservableObject
{
    public string Name { get; } = Name;
    public bool IsAdmin { get; } = IsAdmin;
    public bool IsCurrentDevice { get; } = IsCurrentDevice;
    public bool IsOnline { get; } = IsOnline;
    public string OnlineText { get; } = OnlineText;
    public bool HasOnlineText => !string.IsNullOrEmpty(OnlineText);
    public bool CanCopyLink { get; } = CanCopyLink;
    public string RemoveLabel { get; } = RemoveLabel;
    public string CopyTooltip { get; } = CopyTooltip;
    public string RemoveTooltip { get; } = RemoveTooltip;

    [ObservableProperty]
    private bool _canRemove = CanRemove;
}
