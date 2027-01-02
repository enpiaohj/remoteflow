using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

public sealed partial class SettingsPageViewModel
{
    private readonly IAccelerationService? _acceleration;
    private readonly IConnectionRepository? _connectionRepository;
    private readonly IUiDispatcher? _uiDispatcher;

    /// <summary>需要交互输入凭据时回调主窗口，不将凭据留在 ViewModel 字段。</summary>
    public Func<ConnectionProfile, Task<(bool Proceed, ResolvedCredential? Credential)>>? PromptSshCredentialAsync { get; set; }

    public ObservableCollection<AccelerationNode> AccelerationNodes { get; } = [];
    public ObservableCollection<SshDeployTargetItem> SshDeployTargets { get; } = [];

    [ObservableProperty]
    private AccelerationNode? _selectedAccelerationNode;

    [ObservableProperty]
    private SshDeployTargetItem? _selectedSshTarget;

    [ObservableProperty]
    private int _accelerationLocalPort = 10808;

    [ObservableProperty]
    private bool _accelerationSyncCliEnv = true;

    [ObservableProperty]
    private string _accelerationBypassRules = "localhost;127.*;192.168.*;10.*;172.16.*;<local>";

    [ObservableProperty]
    private int _deployListenPort = 8443;

    [ObservableProperty]
    private bool _deployEnableBbr = true;

    [ObservableProperty]
    private bool _deployUseSalamanderObfs;

    [ObservableProperty]
    private int _deployUpMbps;

    [ObservableProperty]
    private int _deployDownMbps;

    [ObservableProperty]
    private string _remoteBbrStatusText = "选择一台远程 Linux SSH 服务器，然后单击“检查远程环境与 BBR”。";

    [ObservableProperty]
    private bool _isAccelerationBusy;

    [ObservableProperty]
    private bool _isSelectedSshRemoteInstalled;

    private CancellationTokenSource? _autoProbeCts;
    private CancellationTokenSource? _onlinePollCts;

    private AccelerationNode? SelectedSshLocalNode =>
        SelectedSshTarget is { } t
            ? _settings.Acceleration.Nodes.FirstOrDefault(n => n.LinkedSshProfileId == t.Profile.Id)
            : null;

    private IReadOnlyList<RemoteProxyOnlineSummary> GetOnlineAdminSummaries()
        => _acceleration?.GetAllRemoteOnlineSummaries()
            .Where(s => s.HasOnlineUsers)
            .OrderByDescending(s => s.OnlineUserCount)
            .ThenBy(s => s.ServerName, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

    private RemoteProxyOnlineSummary? GetActiveNodeOnlineSummary()
        => _acceleration is { State: AccelerationState.Active, ActiveNode: { LinkedSshProfileId: { } sid } active }
           && active.IsAdmin != false
            ? _acceleration.GetRemoteOnlineSummary(sid)
            : null;

    private RemoteProxyOnlineSummary? GetSelectedNodeOnlineSummary()
        => SelectedAccelerationNode is { LinkedSshProfileId: { } sid } selected
           && selected.IsAdmin != false
            ? _acceleration?.GetRemoteOnlineSummary(sid)
            : null;

    public bool HasSelectedSshLocalNode => SelectedSshLocalNode is not null;
    public bool IsSelectedSshLocalNonAdmin => SelectedSshLocalNode is { IsAdmin: false };
    public bool ShowAdoptAsPrimary => IsSelectedSshRemoteInstalled && !HasSelectedSshLocalNode;
    public bool ShowDeployAsPrimary => !ShowAdoptAsPrimary && !IsSelectedSshLocalNonAdmin;
    public bool CanUninstallSelectedRemote => !IsSelectedSshLocalNonAdmin && (!IsSelectedSshRemoteInstalled || HasSelectedSshLocalNode);
    public bool CanRemoveSelfFromSelectedRemote => IsSelectedSshLocalNonAdmin;
    public string DeployButtonLabel => IsSelectedSshRemoteInstalled || HasSelectedSshLocalNode ? "重新部署…" : "部署";

    public bool IsAccelerationActive =>
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Deploying };

    public bool ShowActiveAdminOnlineLink =>
        _acceleration is { State: AccelerationState.Active, ActiveNode: { LinkedSshProfileId: not null } active }
        && active.IsAdmin != false;

    public bool ShowSelectedNodeRemoteOnline =>
        _acceleration is { State: AccelerationState.Idle or AccelerationState.Error }
        && GetSelectedNodeOnlineSummary() is { HasOnlineUsers: true };

    public string SelectedNodeRemoteOnlineText
    {
        get
        {
            var summary = GetSelectedNodeOnlineSummary();
            if (summary is not { HasOnlineUsers: true }) return string.Empty;
            var names = string.Join("、", summary.OnlineUsers.Take(3).Select(u => u.Name));
            var more = summary.OnlineUsers.Count > 3 ? $" 等 {summary.OnlineUsers.Count} 人" : string.Empty;
            return $"远程在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}：{names}{more}（{summary.TotalActiveConnections} 条连接）";
        }
    }

    public bool ShowAccelerationStatus =>
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying or AccelerationState.Error }
        || GetOnlineAdminSummaries().Count > 0;

    public bool IsAccelerationTransitioning =>
        _acceleration is { State: AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying };

    public string AccelerationStatusBrushKey => _acceleration?.State switch
    {
        AccelerationState.Active => "Status.Success",
        AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying => "Status.Warning",
        AccelerationState.Error => "Status.Danger",
        _ => GetOnlineAdminSummaries().Count > 0 ? "Brand.Default" : "Status.Idle",
    };

    public string HeroStatusBrushKey => _acceleration?.State switch
    {
        AccelerationState.Active => "Status.Success",
        AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying => "Status.Warning",
        AccelerationState.Error => "Status.Danger",
        _ => ShowSelectedNodeRemoteOnline ? "Brand.Default" : "Status.Idle",
    };

    public bool CanStopAcceleration =>
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Error };

    public bool CanStartAcceleration =>
        !IsAccelerationBusy && SelectedAccelerationNode is not null &&
        _acceleration is { State: AccelerationState.Idle or AccelerationState.Error };

    public bool HasAccelerationNodes => AccelerationNodes.Count > 0;
    public bool HasNoAccelerationNodes => AccelerationNodes.Count == 0;

    public string AccelerationStatusLabel => _acceleration?.State switch
    {
        AccelerationState.Active => "代理",
        AccelerationState.Starting => "正在启动代理",
        AccelerationState.Deploying => "正在部署",
        AccelerationState.Stopping => "正在停止",
        AccelerationState.Error => "代理错误",
        _ => GetOnlineAdminSummaries().Count > 0 ? "远程在线" : "已关闭",
    } ?? "未启用";

    public string AccelerationStatusDetail => _acceleration?.State switch
    {
        AccelerationState.Error => _acceleration.LastError ?? "请查看日志或重新启动。",
        AccelerationState.Active when _acceleration.ActiveNode is { } active =>
            BuildStatusBarDetail(_acceleration.Mode, active, _acceleration.LocalMixedPort),
        AccelerationState.Starting => _acceleration.ProgressMessage ?? _acceleration.ActiveNode?.Name ?? "正在启动…",
        AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止…",
        AccelerationState.Deploying => "正在部署 Hysteria2 服务…",
        _ => BuildIdleOnlineStatusBarDetail(),
    } ?? string.Empty;

    public string AccelerationStatusTooltip => _acceleration?.State switch
    {
        AccelerationState.Active when _acceleration.ActiveNode is { } active => BuildActiveStatusTooltip(active),
        AccelerationState.Error => (_acceleration.LastError ?? "代理错误") + "\n单击打开“设置”中的“网络代理”",
        _ => BuildIdleOnlineStatusTooltip(),
    };

    private string BuildIdleOnlineStatusBarDetail()
    {
        var hosts = GetOnlineAdminSummaries();
        if (hosts.Count == 0) return string.Empty;
        if (hosts.Count == 1)
        {
            var h = hosts[0];
            return $"远程在线 {h.OnlineUserCount}/{h.AuthorizedUserCount} · {h.ServerName}";
        }
        int totalUsers = hosts.Sum(h => h.OnlineUserCount);
        return $"{hosts.Count} 台主机在线（共 {totalUsers} 人）";
    }

    private string BuildIdleOnlineStatusTooltip()
    {
        var hosts = GetOnlineAdminSummaries();
        if (hosts.Count == 0) return "单击打开“设置”中的“网络代理”";

        var lines = new List<string>();
        if (hosts.Count == 1)
        {
            var h = hosts[0];
            lines.Add($"本地未开启 · {h.ServerName}（UDP {h.ServerPort}）");
            lines.Add($"远程在线：{h.OnlineUserCount}/{h.AuthorizedUserCount}");
            AppendSummaryUserLines(lines, h, maxVisible: 6);
            lines.Add("单击查看在线用户与管理成员");
            return string.Join('\n', lines);
        }

        lines.Add($"本地未开启 · {hosts.Count} 台管理员主机当前有在线用户");
        foreach (var h in hosts.Take(5))
        {
            lines.Add($"[{h.ServerName}] UDP {h.ServerPort} · 在线 {h.OnlineUserCount}/{h.AuthorizedUserCount}");
            AppendSummaryUserLines(lines, h, maxVisible: 3);
        }
        if (hosts.Count > 5)
            lines.Add($"另有 {hosts.Count - 5} 台主机…");
        lines.Add("单击打开“设置”查看各主机状态");
        return string.Join('\n', lines);
    }

    private string BuildActiveStatusTooltip(AccelerationNode active)
    {
        var isAdmin = active.LinkedSshProfileId is not null && active.IsAdmin != false;
        var summary = GetActiveNodeOnlineSummary();
        var lines = new List<string>
        {
            $"远程：{active.ServerHost}:{active.ServerPort} (UDP)",
            $"本地：{(_acceleration?.LocalMixedPort is { } p ? $"127.0.0.1:{p} (HTTP / SOCKS5h)" : "未知")}",
        };
        if (!string.IsNullOrWhiteSpace(active.AccountName))
            lines.Add($"帐户：{active.AccountName}{(isAdmin ? "（管理员）" : string.Empty)}");
        lines.Add("模式：系统代理");
        lines.Add($"拥塞控制：{(active.UpMbps > 0 && active.DownMbps > 0 ? $"Brutal ({active.UpMbps}/{active.DownMbps} Mbps)" : "BBR（自适应）")}");

        if (isAdmin && summary is not null)
        {
            if (summary.MonitoringEnabled)
            {
                lines.Add($"在线用户：{summary.OnlineUserCount} / {summary.AuthorizedUserCount}");
                if (summary.HasOnlineUsers)
                    AppendSummaryUserLines(lines, summary, maxVisible: 6);
                else
                    lines.Add("• 当前暂无活跃传输连接");
            }
            else
            {
                lines.Add($"已授权设备/用户：{summary.AuthorizedUserCount}（单击启用实时在线监控）");
            }
        }

        var otherOnline = GetOnlineAdminSummaries()
            .Where(s => s.SshProfileId != active.LinkedSshProfileId)
            .ToList();
        if (otherOnline.Count > 0)
        {
            lines.Add($"其他管理员主机在线：{string.Join("、", otherOnline.Take(3).Select(s => $"{s.ServerName} ({s.OnlineUserCount})"))}");
        }

        lines.Add(isAdmin ? "单击查看在线用户与管理成员" : "单击打开“设置”中的“网络代理”");
        return string.Join('\n', lines);
    }

    private static void AppendSummaryUserLines(List<string> lines, RemoteProxyOnlineSummary summary, int maxVisible)
    {
        foreach (var u in summary.OnlineUsers.Take(maxVisible))
            lines.Add($"• {u.Name} · {u.ActiveConnections} 条连接 · {ProxyUsersDialogViewModel.FormatBytes(u.UploadBytes + u.DownloadBytes)}");
        if (summary.OnlineUsers.Count > maxVisible)
            lines.Add($"• 另有 {summary.OnlineUsers.Count - maxVisible} 位在线用户…");
    }

    private string BuildStatusBarDetail(AccelerationMode mode, AccelerationNode active, int? localPort)
    {
        var name = string.IsNullOrWhiteSpace(active.Name) ? active.ServerHost : active.Name;
        var baseText = localPort is { } p
            ? $"代理 · {name} · UDP {active.ServerPort} → :{p}"
            : $"代理 · {name} · UDP {active.ServerPort}";
        var summary = GetActiveNodeOnlineSummary();
        if (summary is { MonitoringEnabled: true })
            return $"{baseText} · 在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}";
        return baseText;
    }

    public string AccelerationStatusText => _acceleration?.State switch
    {
        AccelerationState.Active => "正在运行：系统代理（Hysteria2 / QUIC）",
        AccelerationState.Starting => "正在启动代理引擎",
        AccelerationState.Deploying => "正在部署远程服务",
        AccelerationState.Stopping => "正在停止并恢复代理设置",
        AccelerationState.Error => "错误",
        _ => "已关闭",
    } ?? "未启用";

    public string AccelerationTargetDisplay => _acceleration?.State switch
    {
        AccelerationState.Error => _acceleration.LastError ?? "请检查节点配置或防火墙 UDP 端口。",
        AccelerationState.Active => _acceleration.ActiveNode is { } active
            ? _acceleration.LocalMixedPort is { } p
                ? $"远程：{active.ServerHost}:{active.ServerPort} (UDP)　·　本地：127.0.0.1:{p}（HTTP / SOCKS5h）"
                : $"远程：{active.ServerHost}:{active.ServerPort} (UDP)"
            : string.Empty,
        AccelerationState.Starting => _acceleration.ProgressMessage ?? "正在启动代理引擎…",
        AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止并恢复代理设置…",
        AccelerationState.Deploying => "正在通过 SSH 控制面安装开源 sing-box Hysteria2 服务并应用 BBR 参数…",
        _ => SelectedAccelerationNode is { } selected
            ? $"远程：{selected.ServerHost}:{selected.ServerPort} (UDP)" +
              (string.IsNullOrWhiteSpace(selected.AccountName) ? string.Empty : $"　·　帐户：{selected.AccountName}") +
              $"　·　拥塞控制：{(selected.UpMbps > 0 && selected.DownMbps > 0 ? $"Brutal ({selected.UpMbps}/{selected.DownMbps} Mbps)" : "BBR")}" +
              (selected.TlsFingerprintSha256.Length >= 16 ? $"　·　指纹：{selected.TlsFingerprintSha256[..16]}…" : string.Empty)
            : AccelerationNodes.Count == 0
                ? "尚未配置代理节点。可单击右侧“导入链接…”粘贴他人共享的 hysteria2:// 链接，或在下方部署或接入远程 Linux 服务器。"
                : "选择节点后单击“启动”，或单击“共享”复制链接供其他设备导入。",
    };

    private void InitializeAcceleration()
    {
        if (_acceleration is not null)
        {
            _acceleration.StateChanged += (_, _) =>
            {
                void Refresh()
                {
                    SyncAccelerationNodes();
                    RefreshAccelerationStatus();
                    if (_acceleration.State is AccelerationState.Active or AccelerationState.Idle)
                        RestartOnlinePollLoop(initialDelayMs: 800);
                }
                if (_uiDispatcher is { IsOnUiThread: false }) _uiDispatcher.Post(Refresh);
                else Refresh();
            };
            _acceleration.OnlineSummariesChanged += (_, _) =>
            {
                void RefreshOnline()
                {
                    SyncSshDeployTargetStates();
                    RefreshAccelerationStatus();
                }
                if (_uiDispatcher is { IsOnUiThread: false }) _uiDispatcher.Post(RefreshOnline);
                else RefreshOnline();
            };
            RefreshAccelerationStatus();
            // 推迟后台管理员在线人数轮询至冷启动首帧与云同步完成后，避免启动瞬间并发拉起多条 SSH 连接争抢 CPU 与线程池。
            RestartOnlinePollLoop(initialDelayMs: 6000);
        }
    }

    private void LoadAccelerationFromSettings()
    {
        var acc = _settings.Acceleration;
        AccelerationLocalPort = Math.Clamp(acc.LocalMixedPort, 1024, 65535);
        AccelerationSyncCliEnv = acc.SyncCommandLineProxyEnvironment;
        DeployListenPort = Math.Clamp(acc.DefaultListenPort, 1, 65535);
        AccelerationBypassRules = acc.BypassRules;
        SyncAccelerationNodes();
    }

    private void SaveAccelerationToSettings()
    {
        _settings.Acceleration.Mode = AccelerationMode.SystemProxy;
        _settings.Acceleration.LocalMixedPort = Math.Clamp(AccelerationLocalPort, 1024, 65535);
        _settings.Acceleration.SyncCommandLineProxyEnvironment = AccelerationSyncCliEnv;
        _settings.Acceleration.DefaultListenPort = Math.Clamp(DeployListenPort, 1, 65535);
        _settings.Acceleration.BypassRules = AccelerationBypassRules;
    }

    private void SyncAccelerationNodes()
    {
        var currentId = SelectedAccelerationNode?.Id ?? _settings.Acceleration.ActiveNodeId;
        AccelerationNodes.Clear();
        foreach (var node in _settings.Acceleration.Nodes)
            AccelerationNodes.Add(node);
        SelectedAccelerationNode = AccelerationNodes.FirstOrDefault(n => n.Id == currentId)
            ?? AccelerationNodes.FirstOrDefault();
        OnPropertyChanged(nameof(HasAccelerationNodes));
        OnPropertyChanged(nameof(HasNoAccelerationNodes));
        SyncSshDeployTargetStates();
    }

    private void SyncSshDeployTargetStates()
    {
        var state = _acceleration?.State ?? AccelerationState.Idle;
        var activeProfileId = _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Stopping }
            ? _acceleration.ActiveNode?.LinkedSshProfileId
            : null;
        var errorNodeId = state == AccelerationState.Error ? _acceleration?.LastErrorNodeId : null;

        foreach (var target in SshDeployTargets)
        {
            var node = _settings.Acceleration.Nodes.FirstOrDefault(n => n.LinkedSshProfileId == target.Profile.Id);
            var summary = node is { IsAdmin: not false } ? _acceleration?.GetRemoteOnlineSummary(target.Profile.Id) : null;

            if (activeProfileId is { } activeId && target.Profile.Id == activeId)
            {
                target.HasAccelerationState = true;
                target.PortLabel = node is not null ? $"UDP {node.ServerPort}" : string.Empty;
                target.AccelerationBrushKey = state == AccelerationState.Active ? "Status.Success" : "Status.Warning";
                target.AccelerationTooltip = state switch
                {
                    AccelerationState.Starting => "正在启动代理…",
                    AccelerationState.Stopping => "正在停止代理…",
                    _ => BuildTargetActiveTooltip(node, _acceleration?.LocalMixedPort, summary),
                };
            }
            else if (node is not null && errorNodeId == node.Id)
            {
                target.HasAccelerationState = true;
                target.PortLabel = $"UDP {node.ServerPort}";
                target.AccelerationBrushKey = "Status.Danger";
                target.AccelerationTooltip = _acceleration?.LastError ?? "代理错误";
            }
            else if (node is not null && summary is { HasOnlineUsers: true })
            {
                target.HasAccelerationState = true;
                target.PortLabel = $"在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}";
                target.AccelerationBrushKey = "Brand.Default";
                var lines = new List<string>
                {
                    $"本地未开启 · 远程在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}（UDP {node.ServerPort}）",
                };
                AppendSummaryUserLines(lines, summary, maxVisible: 6);
                target.AccelerationTooltip = string.Join('\n', lines);
            }
            else if (node is not null)
            {
                target.HasAccelerationState = true;
                target.PortLabel = $"UDP {node.ServerPort}";
                target.AccelerationBrushKey = "Status.Idle";
                var onlineNote = summary is { MonitoringEnabled: true }
                    ? $" · 在线 0/{summary.AuthorizedUserCount}"
                    : string.Empty;
                target.AccelerationTooltip = $"已部署 Hysteria2 代理服务（UDP {node.ServerPort}{onlineNote}，本地未开启）";
            }
            else
            {
                target.HasAccelerationState = false;
                target.PortLabel = string.Empty;
                target.AccelerationBrushKey = "Status.Idle";
                target.AccelerationTooltip = "未部署代理服务";
            }
        }
    }

    private static string BuildTargetActiveTooltip(AccelerationNode? node, int? localPort, RemoteProxyOnlineSummary? summary)
    {
        var head = node is not null && localPort is { } port
            ? $"正在运行：UDP {node.ServerPort} → 127.0.0.1:{port}"
            : localPort is { } p ? $"正在运行 (127.0.0.1:{p})" : "正在运行";
        if (summary is not { MonitoringEnabled: true }) return head;
        var lines = new List<string> { head, $"在线用户：{summary.OnlineUserCount}/{summary.AuthorizedUserCount}" };
        AppendSummaryUserLines(lines, summary, maxVisible: 6);
        return string.Join('\n', lines);
    }

    public void RefreshAccelerationStatus()
    {
        OnPropertyChanged(nameof(IsAccelerationActive));
        OnPropertyChanged(nameof(ShowActiveAdminOnlineLink));
        OnPropertyChanged(nameof(ShowSelectedNodeRemoteOnline));
        OnPropertyChanged(nameof(SelectedNodeRemoteOnlineText));
        OnPropertyChanged(nameof(ShowAccelerationStatus));
        OnPropertyChanged(nameof(IsAccelerationTransitioning));
        OnPropertyChanged(nameof(AccelerationStatusBrushKey));
        OnPropertyChanged(nameof(HeroStatusBrushKey));
        OnPropertyChanged(nameof(CanStopAcceleration));
        OnPropertyChanged(nameof(CanStartAcceleration));
        OnPropertyChanged(nameof(HasAccelerationNodes));
        OnPropertyChanged(nameof(HasNoAccelerationNodes));
        OnPropertyChanged(nameof(AccelerationStatusLabel));
        OnPropertyChanged(nameof(AccelerationStatusDetail));
        OnPropertyChanged(nameof(AccelerationStatusTooltip));
        OnPropertyChanged(nameof(AccelerationStatusText));
        OnPropertyChanged(nameof(AccelerationTargetDisplay));
        OnPropertyChanged(nameof(HasSelectedSshLocalNode));
        OnPropertyChanged(nameof(IsSelectedSshLocalNonAdmin));
        OnPropertyChanged(nameof(ShowAdoptAsPrimary));
        OnPropertyChanged(nameof(ShowDeployAsPrimary));
        OnPropertyChanged(nameof(CanUninstallSelectedRemote));
        OnPropertyChanged(nameof(CanRemoveSelfFromSelectedRemote));
        OnPropertyChanged(nameof(DeployButtonLabel));
    }

    partial void OnIsSelectedSshRemoteInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAdoptAsPrimary));
        OnPropertyChanged(nameof(ShowDeployAsPrimary));
        OnPropertyChanged(nameof(CanUninstallSelectedRemote));
        OnPropertyChanged(nameof(CanRemoveSelfFromSelectedRemote));
        OnPropertyChanged(nameof(DeployButtonLabel));
    }

    partial void OnAccelerationLocalPortChanged(int value)
    {
        var clamped = Math.Clamp(value, 1024, 65535);
        if (clamped != value) { AccelerationLocalPort = clamped; return; }
        Save();
    }

    partial void OnDeployListenPortChanged(int value)
    {
        if (_syncingDeployPort) return;
        var clamped = Math.Clamp(value, 1, 65535);
        if (clamped != value) { DeployListenPort = clamped; return; }
        Save();
    }

    private bool _syncingDeployPort;

    partial void OnAccelerationSyncCliEnvChanged(bool value) => Save();
    partial void OnAccelerationBypassRulesChanged(string value) => Save();
    partial void OnSelectedAccelerationNodeChanged(AccelerationNode? value) => RefreshAccelerationStatus();

    partial void OnSelectedSshTargetChanged(SshDeployTargetItem? value)
    {
        _autoProbeCts?.Cancel();
        _autoProbeCts?.Dispose();
        _autoProbeCts = null;
        IsSelectedSshRemoteInstalled = false;

        if (value is null)
        {
            RefreshAccelerationStatus();
            return;
        }

        var deployed = _settings.Acceleration.Nodes.FirstOrDefault(n => n.LinkedSshProfileId == value.Profile.Id);
        if (deployed is not null)
        {
            _syncingDeployPort = true;
            try { DeployListenPort = deployed.ServerPort; }
            finally { _syncingDeployPort = false; }
            RemoteBbrStatusText = $"本地已保存该服务器的代理节点（UDP {deployed.ServerPort}）。可单击“检查环境”验证实时 BBR 状态。";
            RefreshAccelerationStatus();
            return;
        }

        RefreshAccelerationStatus();

        // 若该 SSH 服务器已保存凭据且本机尚未记录节点，仅当用户正在浏览「网络代理」设置页时静默探测，
        // 避免冷启动或其他标签页刷新时无故发起后台 SSH 连接。
        if (ActiveTab == SettingsTab.Proxy && _acceleration is not null && value.Profile.CredentialId is not null)
        {
            var cts = new CancellationTokenSource();
            _autoProbeCts = cts;
            _ = AutoProbeSelectedSshTargetAsync(value, cts.Token);
        }
        else
        {
            RemoteBbrStatusText = "选择一台远程 Linux SSH 服务器，然后单击“检查环境”或“接入现有服务”。";
        }
    }

    private async Task AutoProbeSelectedSshTargetAsync(SshDeployTargetItem target, CancellationToken ct, int delayMs = 250)
    {
        if (_acceleration is null) return;
        try
        {
            RemoteBbrStatusText = "正在静默检查远程是否已部署代理服务…";
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            var status = await _acceleration.ProbeRemoteAsync(target.Profile, ct: ct);
            if (ct.IsCancellationRequested || SelectedSshTarget?.Profile.Id != target.Profile.Id) return;

            IsSelectedSshRemoteInstalled = status.ServiceInstalled;
            if (status.ServiceInstalled)
            {
                if (status.ServicePort is >= 1 and <= 65535)
                {
                    _syncingDeployPort = true;
                    try { DeployListenPort = status.ServicePort.Value; }
                    finally { _syncingDeployPort = false; }
                }
                var portDesc = status.ServicePort is > 0 ? $"UDP {status.ServicePort}" : "已配置端口";
                RemoteBbrStatusText = $"检测到远程已部署网络代理服务（{portDesc}）· {status.OsPrettyName}。请直接单击“接入现有服务”，无需重复安装。";
            }
            else
            {
                RemoteBbrStatusText = $"{status.OsPrettyName}（内核 {status.KernelVersion}）\n{status.Summary}";
                if (status.Udp443Free == true && DeployListenPort == 8443)
                    DeployListenPort = 443;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && SelectedSshTarget?.Profile.Id == target.Profile.Id)
                RemoteBbrStatusText = "选择一台远程 Linux SSH 服务器，然后单击“检查环境”或“接入现有服务”。";
        }
    }

    [RelayCommand]
    private Task RefreshAccelerationListsAsync() => RefreshAccelerationListsCoreAsync(probeRemote: true);

    private async Task RefreshAccelerationListsCoreAsync(bool probeRemote)
    {
        if (_acceleration is not null)
        {
            try { await _acceleration.RefreshAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "刷新本地代理状态失败"); }
        }

        SyncAccelerationNodes();
        await RefreshSshDeployTargetsAsync();

        RefreshAccelerationStatus();

        // 手动单击“刷新”时，同步刷新当前选中 SSH 服务器的实时状态与全部已部署主机的远程状态（含检测管理员是否已卸载服务）。
        if (probeRemote && _acceleration is not null)
        {
            if (SelectedSshTarget is { Profile.CredentialId: not null } target)
            {
                _autoProbeCts?.Cancel();
                _autoProbeCts?.Dispose();
                _autoProbeCts = new CancellationTokenSource();
                _ = AutoProbeSelectedSshTargetAsync(target, _autoProbeCts.Token, delayMs: 0);
            }
            _ = RefreshAllRemoteStatesAsync(includeNonAdminPresenceCheck: true, CancellationToken.None);
        }
    }

    internal async Task RefreshSshDeployTargetsAsync()
    {
        if (_connectionRepository is null) return;
        try
        {
            var prevAccId = SelectedSshTarget?.Profile.Id;
            var prevRelayId = SelectedP2pRelaySshTarget?.Profile.Id;
            var all = await _connectionRepository.GetAllAsync();
            var sshProfiles = all.Where(p => p.Protocol == ProtocolType.Ssh).OrderBy(p => p.Name).ToList();

            void Apply()
            {
                SshDeployTargets.Clear();
                foreach (var profile in sshProfiles)
                    SshDeployTargets.Add(new SshDeployTargetItem(profile));
                SyncSshDeployTargetStates();
                SelectedSshTarget = SshDeployTargets.FirstOrDefault(p => p.Profile.Id == prevAccId)
                    ?? SshDeployTargets.FirstOrDefault();
                SyncSelectedP2pRelaySshTarget(prevRelayId);
            }

            if (_uiDispatcher is { IsOnUiThread: false })
                _uiDispatcher.Post(Apply);
            else
                Apply();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载 SSH 部署目标列表失败");
        }
    }

    [RelayCommand]
    private async Task ProbeRemoteBbrAsync()
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        IsAccelerationBusy = true;
        RemoteBbrStatusText = "正在检查远程环境与 BBR…";
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) { RemoteBbrStatusText = "已取消检查。"; return; }
            using (credential)
            {
                var status = await _acceleration.ProbeRemoteAsync(profile, credential);
                IsSelectedSshRemoteInstalled = status.ServiceInstalled;
                if (status.ServiceInstalled && status.ServicePort is >= 1 and <= 65535)
                {
                    _syncingDeployPort = true;
                    try { DeployListenPort = status.ServicePort.Value; }
                    finally { _syncingDeployPort = false; }
                }
                RemoteBbrStatusText = status.ServiceInstalled && !HasSelectedSshLocalNode
                    ? $"检测到远程已部署网络代理服务（UDP {status.ServicePort?.ToString() ?? "?"}）· {status.OsPrettyName}。\n请直接单击“接入现有服务”，无需重复安装。"
                    : $"{status.OsPrettyName}（内核 {status.KernelVersion}）\n{status.Summary}";
                if (!status.ServiceInstalled && status.Udp443Free == true && DeployListenPort == 8443)
                    DeployListenPort = 443;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "检查远程 BBR 失败");
            RemoteBbrStatusText = $"检查失败：{ex.Message}";
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task DeployRemoteAccelerationAsync()
        => await DeployRemoteCoreAsync(allowOverwriteExisting: false);

    [RelayCommand]
    private async Task ForceRedeployRemoteAccelerationAsync()
        => await DeployRemoteCoreAsync(allowOverwriteExisting: true);

    private async Task DeployRemoteCoreAsync(bool allowOverwriteExisting)
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        var port = Math.Clamp(DeployListenPort, 1, 65535);

        IsAccelerationBusy = true;
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) return;
            using (credential)
            {
                // 若本机无节点，先轻量探测远端是否已装过服务，杜绝第二台电脑误覆盖重装把第一台踢下线。
                bool remoteExists = IsSelectedSshRemoteInstalled;
                int? detectedPort = null;
                if (!allowOverwriteExisting && !HasSelectedSshLocalNode && !remoteExists)
                {
                    try
                    {
                        var probed = await _acceleration.ProbeRemoteAsync(profile, credential);
                        remoteExists = probed.ServiceInstalled;
                        detectedPort = probed.ServicePort;
                        IsSelectedSshRemoteInstalled = remoteExists;
                    }
                    catch (Exception probeEx) when (probeEx.Message.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                    {
                        await _dialogs.ShowMessageAsync("不支持的目标系统", probeEx.Message, DialogKind.Error);
                        return;
                    }
                    catch (Exception) { }
                }

                if (!allowOverwriteExisting && remoteExists && !HasSelectedSshLocalNode)
                {
                    var pText = detectedPort is > 0 ? $"UDP {detectedPort}" : "现有端口";
                    var adoptInstead = await _dialogs.ConfirmAsync(
                        "检测到远程已部署网络代理",
                        $"“{profile.Name}”({profile.Host}) 上已存在网络代理服务（{pText}）。\n\n" +
                        "• 直接接入现有服务：不重置密钥，不影响其他已连接设备（推荐）。\n" +
                        "• 如确需重置密钥并重新部署，请取消后单击“重新部署…”。\n\n" +
                        "是否直接接入现有服务？",
                        "直接接入现有服务", isDanger: false);
                    if (adoptInstead)
                    {
                        var adopted = await _acceleration.AdoptRemoteAsync(profile, enteredCredential: credential);
                        SyncAccelerationNodes();
                        SelectedAccelerationNode = AccelerationNodes.FirstOrDefault(n => n.Id == adopted.Node.Id);
                        RemoteBbrStatusText = $"{adopted.Status.OsPrettyName}（内核 {adopted.Status.KernelVersion}）\n{adopted.Status.Summary}";
                        StatusMessage = $"已接入现有节点“{adopted.Node.Name}”（UDP {adopted.Node.ServerPort}）";
                    }
                    return;
                }

                var isOverwrite = allowOverwriteExisting || remoteExists || HasSelectedSshLocalNode;
                var bbrDesc = DeployEnableBbr
                    ? "\n• 写入独立文件 /etc/sysctl.d/99-remoteflow-bbr.conf 以启用 fq、bbr、拥塞窗口保持与 16 MB UDP 缓冲区（不修改原 sysctl.conf）"
                    : "";
                var overwriteWarn = isOverwrite
                    ? "\n\n警告：重新部署将重新生成密钥并替换远程配置，此前已连接的其他设备与既有共享链接将失效。"
                    : "";
                var ok = await _dialogs.ConfirmAsync(
                    isOverwrite ? "重新部署 Hysteria2 代理服务" : "部署 Hysteria2 代理服务",
                    $"将在“{profile.Name}”({profile.Host}) 上执行以下操作：\n" +
                    $"• 安装开源 sing-box {SshAccelerationDeployer.SingBoxVersion} 至 /usr/local/lib/remoteflow-hy2/\n" +
                    $"• 创建 systemd 常驻服务 remoteflow-hy2（UDP 端口 {port}），自动生成自签名 ECDSA 证书并在此设备上固定指纹\n" +
                    $"• 随机生成高强度密钥并通过 DPAPI 加密存储在本地" + bbrDesc + overwriteWarn + "\n\n" +
                    "要求远程服务器为支持 systemd 的 Linux，且当前帐户具备 root 或免密码 sudo 权限。是否继续？",
                    isOverwrite ? "重新部署" : "部署",
                    isDanger: isOverwrite);
                if (!ok) return;

                var options = new AccelerationDeployOptions(
                    ListenPort: port,
                    EnableBbr: DeployEnableBbr,
                    UseSalamanderObfs: DeployUseSalamanderObfs,
                    UpMbps: Math.Max(0, DeployUpMbps),
                    DownMbps: Math.Max(0, DeployDownMbps));
                var result = await _acceleration.DeployRemoteAsync(profile, options, credential);
                IsSelectedSshRemoteInstalled = true;
                SyncAccelerationNodes();
                SelectedAccelerationNode = AccelerationNodes.FirstOrDefault(n => n.Id == result.Node.Id);
                RemoteBbrStatusText = $"{result.Status.OsPrettyName}（内核 {result.Status.KernelVersion}）\n{result.Status.Summary}" +
                    (string.IsNullOrWhiteSpace(result.FirewallHint) ? string.Empty : $"\n{result.FirewallHint}");
                StatusMessage = $"已部署节点“{result.Node.Name}”";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "部署 Hysteria2 服务失败");
            await _dialogs.ShowMessageAsync("部署失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task UninstallRemoteAccelerationAsync()
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        var ok = await _dialogs.ConfirmAsync(
            "卸载远程代理服务",
            $"将停止并移除“{profile.Name}”上的 remoteflow-hy2 服务、配置文件与本地对应节点，并同时移除独立文件 /etc/sysctl.d/99-remoteflow-bbr.conf。是否继续？",
            "卸载", isDanger: true);
        if (!ok) return;

        IsAccelerationBusy = true;
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) return;
            using (credential)
            {
                await _acceleration.UninstallRemoteAsync(profile, removeBbrSysctl: true, credential);
                SyncAccelerationNodes();
                RemoteBbrStatusText = "远程服务已卸载。";
                await _dialogs.ShowMessageAsync("已卸载", "远程 Hysteria2 服务及本地对应节点已移除。", DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "卸载远程加速服务失败");
            await _dialogs.ShowMessageAsync("卸载失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task StartAccelerationAsync()
    {
        if (_acceleration is null || SelectedAccelerationNode is null || IsAccelerationBusy) return;

        // 启动时会保存并在停止时完整恢复原有代理设置，单击即可启动。
        IsAccelerationBusy = true;
        try
        {
            await _acceleration.StartAsync(SelectedAccelerationNode.Id, AccelerationMode.SystemProxy);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动加速通道失败");
            await _dialogs.ShowMessageAsync("启动失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task TestAccelerationAsync()
    {
        if (_acceleration is null || IsAccelerationBusy) return;
        IsAccelerationBusy = true;
        try
        {
            var res = await _acceleration.TestConnectivityAsync();
            await _dialogs.ShowMessageAsync(
                res.Success ? "代理连接正常" : "连接测试失败",
                res.Message,
                res.Success ? DialogKind.Info : DialogKind.Warning);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task CopyAccelerationEnvAsync()
    {
        if (_acceleration?.LocalMixedPort is not { } port) return;
        var cmd = $"$env:HTTP_PROXY='socks5h://127.0.0.1:{port}'; $env:HTTPS_PROXY='socks5h://127.0.0.1:{port}'; $env:ALL_PROXY='socks5h://127.0.0.1:{port}'";
        await _dialogs.CopyToClipboardAsync(cmd);
        StatusMessage = "已复制 PowerShell 代理命令";
    }

    [RelayCommand]
    private async Task StopAccelerationAsync()
    {
        if (_acceleration is null) return;
        try
        {
            await _acceleration.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "停止加速通道失败");
            StatusMessage = "停止网络代理失败，详情请查看日志。";
        }
        finally
        {
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task DeleteAccelerationNodeAsync()
    {
        if (_acceleration is null || SelectedAccelerationNode is null || IsAccelerationBusy) return;
        var node = SelectedAccelerationNode;
        var ok = await _dialogs.ConfirmAsync(
            "删除本地节点",
            $"确定删除本地保存的节点“{node.Name}”及加密密钥？此操作不会卸载远程服务。",
            "删除", isDanger: true);
        if (!ok) return;

        await _acceleration.DeleteNodeAsync(node.Id);
        SyncAccelerationNodes();
        RefreshAccelerationStatus();
    }

    [RelayCommand]
    private async Task ImportAccelerationNodeAsync()
    {
        if (_acceleration is null || IsAccelerationBusy) return;
        var input = await _dialogs.PromptImportProxyNodeAsync();
        if (input is null) return;

        IsAccelerationBusy = true;
        try
        {
            var imported = await _acceleration.ImportShareUriAsync(input.ShareUri);
            SyncAccelerationNodes();
            SelectedAccelerationNode = AccelerationNodes.FirstOrDefault(n => n.Id == imported.Id) ?? SelectedAccelerationNode;
            StatusMessage = $"已导入节点“{imported.Name}”";

            if (input.StartImmediately)
            {
                if (_acceleration.State is AccelerationState.Active or AccelerationState.Starting)
                    await _acceleration.StopAsync();
                await _acceleration.StartAsync(imported.Id, AccelerationMode.SystemProxy);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "导入或启动代理节点失败");
            await _dialogs.ShowMessageAsync("导入失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task ShareAccelerationNodeAsync()
    {
        if (_acceleration is null || SelectedAccelerationNode is null || IsAccelerationBusy) return;
        try
        {
            var uri = await _acceleration.ExportShareUriAsync(SelectedAccelerationNode.Id);
            await _dialogs.CopyToClipboardAsync(uri);
            StatusMessage = $"已复制“{SelectedAccelerationNode.Name}”的共享链接，可在其他设备中导入使用";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "导出代理共享链接失败");
            await _dialogs.ShowMessageAsync("共享失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task AdoptRemoteAccelerationAsync()
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;

        IsAccelerationBusy = true;
        RemoteBbrStatusText = "正在读取远程已部署的代理配置…";
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) { RemoteBbrStatusText = "已取消接入。"; return; }
            using (credential)
            {
                var result = await _acceleration.AdoptRemoteAsync(profile, enteredCredential: credential);
                SyncAccelerationNodes();
                SelectedAccelerationNode = AccelerationNodes.FirstOrDefault(n => n.Id == result.Node.Id);
                RemoteBbrStatusText = $"{result.Status.OsPrettyName}（内核 {result.Status.KernelVersion}）\n{result.Status.Summary}";
                StatusMessage = $"已接入现有节点“{result.Node.Name}”（UDP {result.Node.ServerPort}），未更改远程密钥";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "接入现有远程代理服务失败");
            RemoteBbrStatusText = $"接入失败：{ex.Message}";
            await _dialogs.ShowMessageAsync("接入失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    [RelayCommand]
    private async Task ManageRemoteUsersAsync()
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
        if (!proceed) return;

        using (credential)
        {
            var localNode = _acceleration.FindNodeForSshProfile(profile.Id);
            using var vm = new ProxyUsersDialogViewModel(
                profile,
                ct => _acceleration.ListRemoteUsersAsync(profile, credential, ct),
                (userName, ct) => _acceleration.AddRemoteUserAsync(profile, userName, credential, ct),
                (userName, ct) => _acceleration.RemoveRemoteUserAsync(profile, userName, credential, ct),
                _dialogs,
                currentAccountName: localNode?.AccountName,
                matchesLocalPasswordAsync: localNode is null
                    ? null
                    : (pwd, ct) => _acceleration.MatchesLocalNodePasswordAsync(localNode.Id, pwd, ct),
                onSelfRemovedAsync: localNode is null
                    ? null
                    : async () =>
                    {
                        await _acceleration.DeleteNodeAsync(localNode.Id);
                        SyncAccelerationNodes();
                        RefreshAccelerationStatus();
                    },
                enableMonitoringAsync: ct => _acceleration.EnableRemoteOnlineMonitoringAsync(profile, credential, ct),
                claimAdminAsync: ct => _acceleration.ClaimRemoteAdminAsync(profile, credential, ct),
                onAdminClaimed: () =>
                {
                    SyncAccelerationNodes();
                    RefreshAccelerationStatus();
                });
            await _dialogs.ManageProxyUsersAsync(vm);
        }
    }

    [RelayCommand]
    private async Task OpenSelectedNodeOnlineUsersAsync()
    {
        if (_acceleration is null || _connectionRepository is null) return;
        var targetNode = _acceleration.State == AccelerationState.Active
            ? _acceleration.ActiveNode
            : SelectedAccelerationNode;
        if (targetNode?.LinkedSshProfileId is not { } sshId) return;

        await OpenProxyUsersForSshProfileAsync(sshId, targetNode, openSettingsFallback: null);
    }

    private async Task<bool> OpenProxyUsersForSshProfileAsync(Guid sshProfileId, AccelerationNode? localNode, Action? openSettingsFallback)
    {
        if (_acceleration is null || _connectionRepository is null) return false;
        var all = await _connectionRepository.GetAllAsync();
        var profile = all.FirstOrDefault(p => p.Id == sshProfileId);
        if (profile is null) return false;

        var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
        if (!proceed) return true;
        using (credential)
        {
            var resolvedNode = localNode ?? _acceleration.FindNodeForSshProfile(sshProfileId);
            using var vm = new ProxyUsersDialogViewModel(
                profile,
                ct => _acceleration.ListRemoteUsersAsync(profile, credential, ct),
                (userName, ct) => _acceleration.AddRemoteUserAsync(profile, userName, credential, ct),
                (userName, ct) => _acceleration.RemoveRemoteUserAsync(profile, userName, credential, ct),
                _dialogs,
                currentAccountName: resolvedNode?.AccountName,
                matchesLocalPasswordAsync: resolvedNode is null
                    ? null
                    : (pwd, ct) => _acceleration.MatchesLocalNodePasswordAsync(resolvedNode.Id, pwd, ct),
                onSelfRemovedAsync: resolvedNode is null
                    ? null
                    : async () =>
                    {
                        await _acceleration.DeleteNodeAsync(resolvedNode.Id);
                        SyncAccelerationNodes();
                        RefreshAccelerationStatus();
                    },
                enableMonitoringAsync: ct => _acceleration.EnableRemoteOnlineMonitoringAsync(profile, credential, ct),
                openSettingsAction: openSettingsFallback,
                claimAdminAsync: ct => _acceleration.ClaimRemoteAdminAsync(profile, credential, ct),
                onAdminClaimed: () =>
                {
                    SyncAccelerationNodes();
                    RefreshAccelerationStatus();
                });
            await _dialogs.ManageProxyUsersAsync(vm);
        }
        return true;
    }

    [RelayCommand]
    private async Task RemoveSelfFromSelectedRemoteAsync()
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        var localNode = _acceleration.FindNodeForSshProfile(profile.Id);
        if (localNode is null) return;

        var deviceLabel = string.IsNullOrWhiteSpace(localNode.AccountName) ? localNode.Name : localNode.AccountName;
        var ok = await _dialogs.ConfirmAsync(
            "移除当前设备",
            $"确定从“{profile.Name}”上移除当前设备“{deviceLabel}”？移除后将立即停止本地网络代理并删除本地节点，不会影响管理员及其他设备。",
            "移除本设备",
            isDanger: true);
        if (!ok) return;

        IsAccelerationBusy = true;
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) return;
            using (credential)
            {
                var removedRemotely = await _acceleration.RemoveSelfDeviceAsync(profile, credential);
                SyncAccelerationNodes();
                StatusMessage = removedRemotely
                    ? $"已移除当前设备“{deviceLabel}”"
                    : "远程代理服务已不存在，已清理本地节点";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "移除当前设备失败");
            var forceLocal = await _dialogs.ConfirmAsync(
                "远程移除未完成",
                $"无法从远程服务器移除当前设备：{ex.Message}\n\n是否仅停止本地代理并删除本地保存的代理节点？",
                "仅删除本地节点",
                isDanger: true);
            if (forceLocal)
            {
                await _acceleration.DeleteNodeAsync(localNode.Id);
                SyncAccelerationNodes();
                StatusMessage = "已清理本地代理节点";
            }
        }
        finally
        {
            IsAccelerationBusy = false;
            RefreshAccelerationStatus();
        }
    }

    /// <summary>
    /// 单击右下角状态栏代理信息时调用：
    /// • 本地代理运行中且为管理员主机：直接打开该主机的在线用户与成员管理窗口；
    /// • 本地未开启且仅 1 台管理员主机有在线用户：直接打开该主机的在线用户与成员管理窗口；
    /// • 其他情况（多台主机在线或普通用户）：打开“设置”中的“网络代理”页。
    /// </summary>
    public async Task OpenAccelerationStatusFromBarAsync(Action openSettingsFallback)
    {
        if (_acceleration is { State: AccelerationState.Active, ActiveNode: { LinkedSshProfileId: { } activeSshId } active }
            && active.IsAdmin != false)
        {
            if (await OpenProxyUsersForSshProfileAsync(activeSshId, active, openSettingsFallback))
                return;
        }
        else if (_acceleration is { State: AccelerationState.Idle })
        {
            var onlineHosts = GetOnlineAdminSummaries();
            if (onlineHosts.Count == 1)
            {
                var host = onlineHosts[0];
                var node = _acceleration.FindNodeForSshProfile(host.SshProfileId);
                if (await OpenProxyUsersForSshProfileAsync(host.SshProfileId, node, openSettingsFallback))
                    return;
            }
        }

        openSettingsFallback();
    }

    private void RestartOnlinePollLoop(int initialDelayMs)
    {
        if (_acceleration is null || _connectionRepository is null) return;

        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _onlinePollCts, next);
        try { prev?.Cancel(); } catch { }
        prev?.Dispose();

        _ = PollAdminOnlineSummariesLoopAsync(initialDelayMs, next.Token);
    }

    private async Task PollAdminOnlineSummariesLoopAsync(int initialDelayMs, CancellationToken ct)
    {
        try
        {
            if (initialDelayMs > 0)
                await Task.Delay(initialDelayMs, ct);

            while (!ct.IsCancellationRequested)
            {
                await RefreshAllRemoteStatesAsync(includeNonAdminPresenceCheck: false, ct);
                var interval = _acceleration?.State == AccelerationState.Active
                    ? TimeSpan.FromSeconds(10)
                    : TimeSpan.FromSeconds(30);
                await Task.Delay(interval, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 静默忽略后台在线人数轮询异常 */ }
    }

    private async Task RefreshAllRemoteStatesAsync(bool includeNonAdminPresenceCheck, CancellationToken ct)
    {
        if (_acceleration is null || _connectionRepository is null) return;
        // 未配置任何关联 SSH 的代理节点时直接跳过，避免定时轮询空查 SQLite。
        var hasLinkedNode = _settings.Acceleration.Nodes.Any(n =>
            n.LinkedSshProfileId is not null && (includeNonAdminPresenceCheck || n.IsAdmin != false));
        if (!hasLinkedNode) return;
        try
        {
            var all = await _connectionRepository.GetAllAsync(ct);
            var sshProfiles = all.Where(p => p.Protocol == ProtocolType.Ssh).ToList();
            if (sshProfiles.Count == 0) return;
            await _acceleration.RefreshRemoteStatesAsync(sshProfiles, includeNonAdminPresenceCheck, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 后台静默失败不影响代理运行 */ }
    }

    private async Task<(bool Proceed, ResolvedCredential? Credential)> ResolveInteractiveCredentialIfNeededAsync(ConnectionProfile profile)
    {
        if (profile.CredentialId is not null) return (true, null);
        if (PromptSshCredentialAsync is null) return (true, null);
        return await PromptSshCredentialAsync(profile);
    }
}

/// <summary>「远程部署与 BBR 优化 / P2P 自有中继」下拉列表项，携带加速服务部署/运行状态图标。</summary>
public sealed partial class SshDeployTargetItem(ConnectionProfile profile) : ObservableObject
{
    public ConnectionProfile Profile { get; } = profile;
    public string Name => Profile.Name;

    /// <summary>供 P2P 自有中继下拉框展示，同时呈现连接名与真实主机地址，避免误选错服务器。</summary>
    public string Display => Profile.Port == 22
        ? $"{Profile.Name}（{Profile.Host}）"
        : $"{Profile.Name}（{Profile.Host}:{Profile.Port}）";

    [ObservableProperty]
    private bool _hasAccelerationState;

    [ObservableProperty]
    private string _portLabel = string.Empty;

    [ObservableProperty]
    private string _accelerationBrushKey = "Status.Idle";

    [ObservableProperty]
    private string _accelerationTooltip = "未部署代理服务";
}
