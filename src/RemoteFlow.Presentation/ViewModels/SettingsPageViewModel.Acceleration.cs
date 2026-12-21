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

    public bool IsAccelerationActive =>
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Deploying };

    public bool ShowAccelerationStatus =>
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying or AccelerationState.Error };

    public bool IsAccelerationTransitioning =>
        _acceleration is { State: AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying };

    public string AccelerationStatusBrushKey => _acceleration?.State switch
    {
        AccelerationState.Active => "Status.Success",
        AccelerationState.Starting or AccelerationState.Stopping or AccelerationState.Deploying => "Status.Warning",
        AccelerationState.Error => "Status.Danger",
        _ => "Status.Idle",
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
        _ => "已关闭",
    } ?? "未启用";

    public string AccelerationStatusDetail => _acceleration?.State switch
    {
        AccelerationState.Error => _acceleration.LastError ?? "请查看日志或重新启动。",
        AccelerationState.Active when _acceleration.ActiveNode is { } active =>
            BuildStatusBarDetail(_acceleration.Mode, active, _acceleration.LocalMixedPort),
        AccelerationState.Starting => _acceleration.ProgressMessage ?? _acceleration.ActiveNode?.Name ?? "正在启动…",
        AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止…",
        AccelerationState.Deploying => "正在部署 Hysteria2 服务…",
        _ => string.Empty,
    } ?? string.Empty;

    public string AccelerationStatusTooltip => _acceleration?.State switch
    {
        AccelerationState.Active when _acceleration.ActiveNode is { } active =>
            $"远程：{active.ServerHost}:{active.ServerPort} (UDP)\n" +
            $"本地：{(_acceleration.LocalMixedPort is { } p ? $"127.0.0.1:{p} (HTTP / SOCKS5h)" : "未知")}\n" +
            "模式：系统代理\n" +
            $"拥塞控制：{(active.UpMbps > 0 && active.DownMbps > 0 ? $"Brutal ({active.UpMbps}/{active.DownMbps} Mbps)" : "BBR（自适应）")}\n" +
            "单击打开“设置”中的“网络代理”",
        AccelerationState.Error => (_acceleration.LastError ?? "代理错误") + "\n单击打开“设置”中的“网络代理”",
        _ => "单击打开“设置”中的“网络代理”",
    };

    private static string BuildStatusBarDetail(AccelerationMode mode, AccelerationNode active, int? localPort)
    {
        var name = string.IsNullOrWhiteSpace(active.Name) ? active.ServerHost : active.Name;
        return localPort is { } p
            ? $"代理 · {name} · UDP {active.ServerPort} → :{p}"
            : $"代理 · {name} · UDP {active.ServerPort}";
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
            ? $"远程：{selected.ServerHost}:{selected.ServerPort} (UDP)　·　拥塞控制：{(selected.UpMbps > 0 && selected.DownMbps > 0 ? $"Brutal ({selected.UpMbps}/{selected.DownMbps} Mbps)" : "BBR")}" +
              (selected.TlsFingerprintSha256.Length >= 16 ? $"　·　指纹：{selected.TlsFingerprintSha256[..16]}…" : string.Empty)
            : AccelerationNodes.Count == 0
                ? "尚未部署节点。请在连接列表中右键单击远程 Linux SSH 服务器选择“网络代理” > “部署并启动…”，或在下方部署。"
                : "选择节点后单击“启动”，或在连接列表中右键单击对应服务器快速操作。",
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
                }
                if (_uiDispatcher is { IsOnUiThread: false }) _uiDispatcher.Post(Refresh);
                else Refresh();
            };
            RefreshAccelerationStatus();
        }
        _ = RefreshAccelerationListsAsync();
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
            if (activeProfileId is { } activeId && target.Profile.Id == activeId)
            {
                target.HasAccelerationState = true;
                target.PortLabel = node is not null ? $"UDP {node.ServerPort}" : string.Empty;
                target.AccelerationBrushKey = state == AccelerationState.Active ? "Status.Success" : "Status.Warning";
                target.AccelerationTooltip = state switch
                {
                    AccelerationState.Starting => "正在启动代理…",
                    AccelerationState.Stopping => "正在停止代理…",
                    _ => node is not null && _acceleration?.LocalMixedPort is { } port
                        ? $"正在运行：UDP {node.ServerPort} → 127.0.0.1:{port}"
                        : _acceleration?.LocalMixedPort is { } p ? $"正在运行 (127.0.0.1:{p})" : "正在运行",
                };
            }
            else if (node is not null && errorNodeId == node.Id)
            {
                target.HasAccelerationState = true;
                target.PortLabel = $"UDP {node.ServerPort}";
                target.AccelerationBrushKey = "Status.Danger";
                target.AccelerationTooltip = _acceleration?.LastError ?? "代理错误";
            }
            else if (node is not null)
            {
                target.HasAccelerationState = true;
                target.PortLabel = $"UDP {node.ServerPort}";
                target.AccelerationBrushKey = "Status.Idle";
                target.AccelerationTooltip = $"已部署 Hysteria2 代理服务（UDP {node.ServerPort}）";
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

    public void RefreshAccelerationStatus()
    {
        OnPropertyChanged(nameof(IsAccelerationActive));
        OnPropertyChanged(nameof(ShowAccelerationStatus));
        OnPropertyChanged(nameof(IsAccelerationTransitioning));
        OnPropertyChanged(nameof(AccelerationStatusBrushKey));
        OnPropertyChanged(nameof(CanStopAcceleration));
        OnPropertyChanged(nameof(CanStartAcceleration));
        OnPropertyChanged(nameof(HasAccelerationNodes));
        OnPropertyChanged(nameof(HasNoAccelerationNodes));
        OnPropertyChanged(nameof(AccelerationStatusLabel));
        OnPropertyChanged(nameof(AccelerationStatusDetail));
        OnPropertyChanged(nameof(AccelerationStatusTooltip));
        OnPropertyChanged(nameof(AccelerationStatusText));
        OnPropertyChanged(nameof(AccelerationTargetDisplay));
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
        if (value is null) return;
        var deployed = _settings.Acceleration.Nodes.FirstOrDefault(n => n.LinkedSshProfileId == value.Profile.Id);
        if (deployed is not null)
        {
            _syncingDeployPort = true;
            try { DeployListenPort = deployed.ServerPort; }
            finally { _syncingDeployPort = false; }
        }
    }

    [RelayCommand]
    private async Task RefreshAccelerationListsAsync()
    {
        SyncAccelerationNodes();
        if (_connectionRepository is null) return;
        try
        {
            var prevId = SelectedSshTarget?.Profile.Id;
            var all = await _connectionRepository.GetAllAsync();
            SshDeployTargets.Clear();
            foreach (var profile in all.Where(p => p.Protocol == ProtocolType.Ssh).OrderBy(p => p.Name))
                SshDeployTargets.Add(new SshDeployTargetItem(profile));
            SyncSshDeployTargetStates();
            SelectedSshTarget = SshDeployTargets.FirstOrDefault(p => p.Profile.Id == prevId)
                ?? SshDeployTargets.FirstOrDefault();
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
                RemoteBbrStatusText = $"{status.OsPrettyName}（内核 {status.KernelVersion}）\n{status.Summary}";
                if (status.Udp443Free == true && DeployListenPort == 8443)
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
    {
        if (_acceleration is null || SelectedSshTarget is null || IsAccelerationBusy) return;
        var profile = SelectedSshTarget.Profile;
        var port = Math.Clamp(DeployListenPort, 1, 65535);
        var bbrDesc = DeployEnableBbr
            ? "\n• 写入独立文件 /etc/sysctl.d/99-remoteflow-bbr.conf 以启用 fq、bbr、拥塞窗口保持与 16 MB UDP 缓冲区（不修改原 sysctl.conf）"
            : "";
        var ok = await _dialogs.ConfirmAsync(
            "部署 Hysteria2 代理服务",
            $"将在“{profile.Name}”({profile.Host}) 上执行以下操作：\n" +
            $"• 安装开源 sing-box {SshAccelerationDeployer.SingBoxVersion} 至 /usr/local/lib/remoteflow-hy2/\n" +
            $"• 创建 systemd 常驻服务 remoteflow-hy2（UDP 端口 {port}），自动生成自签名 ECDSA 证书并在此设备上固定指纹\n" +
            $"• 随机生成高强度密钥并通过 DPAPI 加密存储在本地" + bbrDesc + "\n\n" +
            "要求远程服务器为支持 systemd 的 Linux，且当前帐户具备 root 或免密码 sudo 权限。是否继续？",
            "部署", isDanger: false);
        if (!ok) return;

        IsAccelerationBusy = true;
        try
        {
            var (proceed, credential) = await ResolveInteractiveCredentialIfNeededAsync(profile);
            if (!proceed) return;
            using (credential)
            {
                var options = new AccelerationDeployOptions(
                    ListenPort: port,
                    EnableBbr: DeployEnableBbr,
                    UseSalamanderObfs: DeployUseSalamanderObfs,
                    UpMbps: Math.Max(0, DeployUpMbps),
                    DownMbps: Math.Max(0, DeployDownMbps));
                var result = await _acceleration.DeployRemoteAsync(profile, options, credential);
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
            "删除本机节点",
            $"确定删除本地保存的节点“{node.Name}”及加密密钥？此操作不会卸载远程服务。",
            "删除", isDanger: true);
        if (!ok) return;

        await _acceleration.DeleteNodeAsync(node.Id);
        SyncAccelerationNodes();
        RefreshAccelerationStatus();
    }

    private async Task<(bool Proceed, ResolvedCredential? Credential)> ResolveInteractiveCredentialIfNeededAsync(ConnectionProfile profile)
    {
        if (profile.CredentialId is not null) return (true, null);
        if (PromptSshCredentialAsync is null) return (true, null);
        return await PromptSshCredentialAsync(profile);
    }
}

/// <summary>「远程部署与 BBR 优化」下拉列表项，携带加速服务部署/运行状态图标。</summary>
public sealed partial class SshDeployTargetItem(ConnectionProfile profile) : ObservableObject
{
    public ConnectionProfile Profile { get; } = profile;
    public string Name => Profile.Name;

    [ObservableProperty]
    private bool _hasAccelerationState;

    [ObservableProperty]
    private string _portLabel = string.Empty;

    [ObservableProperty]
    private string _accelerationBrushKey = "Status.Idle";

    [ObservableProperty]
    private string _accelerationTooltip = "未部署代理服务";
}
