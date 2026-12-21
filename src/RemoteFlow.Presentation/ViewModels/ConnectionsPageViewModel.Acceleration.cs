using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>连接列表右键菜单「加速通道」子菜单逻辑（Hysteria2 / QUIC + BBR，SSH 仅作控制面）。</summary>
public sealed partial class ConnectionsPageViewModel
{
    private readonly IAccelerationService? _acceleration;

    /// <summary>需要交互输入 SSH 凭据时由主窗口弹窗提供，凭据不保存在 ViewModel 字段。</summary>
    public Func<ConnectionProfile, Task<(bool Proceed, ResolvedCredential? Credential)>>? PromptAccelerationCredentialAsync { get; set; }

    /// <summary>用户从右键菜单请求跳转到「设置 → 加速通道」。</summary>
    public event EventHandler? OpenAccelerationSettingsRequested;

    public bool IsAccelerationAvailable => _acceleration is not null;

    public bool IsAccelerationBusy =>
        _acceleration is { State: AccelerationState.Starting or AccelerationState.Deploying or AccelerationState.Stopping };

    public AccelerationNode? GetLinkedAccelerationNode(ConnectionItemViewModel? row) =>
        row is null || _acceleration is null || row.Profile.Protocol != ProtocolType.Ssh
            ? null
            : _acceleration.FindNodeForSshProfile(row.Profile.Id);

    public bool IsAccelerationTarget(ConnectionItemViewModel? row) =>
        row is not null &&
        _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Stopping } &&
        _acceleration.ActiveNode?.LinkedSshProfileId == row.Profile.Id;

    public (string BrushKey, string Text) GetAccelerationStatusDisplay(ConnectionItemViewModel? row)
    {
        if (row is null || _acceleration is null) return ("Status.Idle", "未部署");
        var node = _acceleration.FindNodeForSshProfile(row.Profile.Id);
        if (IsAccelerationTarget(row))
        {
            return _acceleration.State switch
            {
                AccelerationState.Starting => ("Status.Warning", _acceleration.ProgressMessage ?? "正在启动系统代理…"),
                AccelerationState.Stopping => ("Status.Warning", _acceleration.ProgressMessage ?? "正在停止…"),
                _ => ("Status.Success", _acceleration.LocalMixedPort is { } port
                    ? node is not null
                        ? $"正在运行 · UDP {node.ServerPort} → 127.0.0.1:{port}"
                        : $"正在运行 · 127.0.0.1:{port}（系统代理）"
                    : "正在运行（系统代理）"),
            };
        }
        if (node is not null && _acceleration.LastErrorNodeId == node.Id && _acceleration.State == AccelerationState.Error)
            return ("Status.Danger", _acceleration.LastError ?? "代理错误");
        if (node is not null)
            return ("Status.Idle", $"已部署 · UDP {node.ServerPort}");
        return ("Status.Idle", "未部署");
    }

    private void OnAccelerationStateChanged(object? sender, AccelerationStateChangedEventArgs e)
    {
        if (_ui.IsOnUiThread) ApplyAccelerationRowState();
        else _ui.Post(ApplyAccelerationRowState);
    }

    private void ApplyAccelerationRowState()
    {
        var state = _acceleration?.State ?? AccelerationState.Idle;
        var activeProfileId = _acceleration is { State: AccelerationState.Active or AccelerationState.Starting or AccelerationState.Stopping }
            ? _acceleration.ActiveNode?.LinkedSshProfileId
            : null;
        var errorNodeId = state == AccelerationState.Error ? _acceleration?.LastErrorNodeId : null;
        const string modeLabel = "系统代理";

        foreach (var item in _allItems)
        {
            if (item.Profile.Protocol != ProtocolType.Ssh || _acceleration is null)
            {
                item.HasAccelerationState = false;
                item.IsAccelerationTransitioning = false;
                continue;
            }

            var node = _acceleration.FindNodeForSshProfile(item.Profile.Id);
            if (activeProfileId is { } activeId && item.Profile.Id == activeId)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = state is AccelerationState.Starting or AccelerationState.Stopping;
                item.AccelerationBrushKey = state == AccelerationState.Active ? "Status.Success" : "Status.Warning";
                item.AccelerationTooltip = state switch
                {
                    AccelerationState.Starting => _acceleration.ProgressMessage ?? "正在启动代理…",
                    AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止代理…",
                    _ => _acceleration.LocalMixedPort is { } port
                        ? $"正在运行：{modeLabel} (127.0.0.1:{port})"
                        : $"正在运行：{modeLabel}",
                };
            }
            else if (node is not null && errorNodeId == node.Id)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = false;
                item.AccelerationBrushKey = "Status.Danger";
                item.AccelerationTooltip = _acceleration.LastError ?? "代理错误";
            }
            else if (node is not null)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = false;
                item.AccelerationBrushKey = "Status.Idle";
                item.AccelerationTooltip = $"已部署 Hysteria2 代理服务（UDP {node.ServerPort}，已关闭）";
            }
            else
            {
                item.HasAccelerationState = false;
                item.IsAccelerationTransitioning = false;
                item.AccelerationTooltip = string.Empty;
            }
        }
    }

    [RelayCommand]
    private void OpenAccelerationSettings() => OpenAccelerationSettingsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task StartAccelerationProxyAsync(ConnectionItemViewModel? row)
        => await StartAccelerationForRowAsync(row, AccelerationMode.SystemProxy);

    private async Task StartAccelerationForRowAsync(ConnectionItemViewModel? row, AccelerationMode mode)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        var node = _acceleration.FindNodeForSshProfile(row.Profile.Id);
        if (node is null)
        {
            await _dialogs.ShowMessageAsync("尚未部署", "此服务器尚未部署代理服务。请选择“部署并启动…”。", DialogKind.Info);
            return;
        }

        if (_acceleration.State is AccelerationState.Active or AccelerationState.Starting)
        {
            await _acceleration.StopAsync();
        }

        // 启动时保留并可随时恢复原有代理设置，直接一键启动，不再弹多余确认框。
        try
        {
            await _acceleration.StartAsync(node.Id, mode);
            ApplyAccelerationRowState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从右键菜单启动加速通道失败");
            await _dialogs.ShowMessageAsync("启动失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task StopAccelerationForRowAsync()
    {
        if (_acceleration is null) return;
        try
        {
            await _acceleration.StopAsync();
            ApplyAccelerationRowState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从右键菜单停止加速通道失败");
            await _dialogs.ShowMessageAsync("停止失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task ProbeAccelerationForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
            if (!proceed) return;
            using (credential)
            {
                var status = await _acceleration.ProbeRemoteAsync(row.Profile, credential);
                var tip = status.IsOptimized
                    ? "已完成 BBR 与拥塞窗口保持调优。"
                    : "建议部署时启用 Linux BBR 调优（fq、bbr、slow_start_after_idle=0 与 16 MB 缓冲区）。";
                var portTip = status.Udp443Free switch
                {
                    true => "\nUDP 443 当前空闲，建议优先选用 443 端口。",
                    false => "\nUDP 443 已被占用，建议改用其他空闲 UDP 端口（如 8443 或高位端口）。",
                    _ => string.Empty,
                };
                await _dialogs.ShowMessageAsync(
                    $"远程环境检查：{row.Name}",
                    $"{status.OsPrettyName}（内核 {status.KernelVersion}）\n{status.Summary}\n\n{tip}{portTip}",
                    DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从右键菜单检查远程 BBR 失败");
            await _dialogs.ShowMessageAsync("检查失败", ex.Message, DialogKind.Error);
        }
    }

    // 默认部署：仅 1 次确认即可完成安装与自动启动（不再连续弹出端口框/冲突框/成功框）。
    [RelayCommand]
    private async Task DeployAccelerationForRowAsync(ConnectionItemViewModel? row)
        => await DeployCoreAsync(row, askCustomPort: false);

    // 仅在用户主动需要更换端口时弹出端口输入框。
    [RelayCommand]
    private async Task ChangePortAndRedeployAsync(ConnectionItemViewModel? row)
        => await DeployCoreAsync(row, askCustomPort: true);

    private async Task DeployCoreAsync(ConnectionItemViewModel? row, bool askCustomPort)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;

        var existing = _acceleration.FindNodeForSshProfile(row.Profile.Id);
        var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
        if (!proceed) return;

        using (credential)
        {
            int defaultPort = existing?.ServerPort ?? Math.Clamp(_settings.Acceleration.DefaultListenPort, 1, 65535);
            int port = defaultPort;
            if (askCustomPort)
            {
                RemoteBbrStatus? probed = null;
                try { probed = await _acceleration.ProbeRemoteAsync(row.Profile, credential); }
                catch (Exception probeEx) when (probeEx.Message.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                {
                    await _dialogs.ShowMessageAsync("不支持的目标系统", probeEx.Message, DialogKind.Error);
                    return;
                }
                catch (Exception) { }

                var candidate = existing?.ServerPort ?? (probed?.Udp443Free == true ? 443 : defaultPort);
                var promptLabel = probed?.Udp443Free switch
                {
                    true => "UDP 443 当前空闲（推荐）。请输入新的 UDP 端口（1–65535）：",
                    false => "UDP 443 已被占用。请输入其他空闲 UDP 端口（1–65535）：",
                    _ => "请输入 Hysteria2 监听的 UDP 端口（1–65535）：",
                };
                var input = await _dialogs.PromptTextAsync(
                    "更改端口并重新部署",
                    promptLabel,
                    candidate.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (input is null) return;
                if (!int.TryParse(input.Trim(), out port) || port is < 1 or > 65535)
                {
                    await _dialogs.ShowMessageAsync("端口无效", "请输入 1–65535 之间的 UDP 端口号。", DialogKind.Warning);
                    return;
                }

                var ok = await _dialogs.ConfirmAsync(
                    "重新部署并启动",
                    $"将在“{row.Name}”({row.Host}) 上更新 Hysteria2（UDP {port}）并启用 Linux BBR 优化，完成后立即启动。\n" +
                    $"请确保网络安全组 (NSG) 或防火墙允许入站 UDP {port}。",
                    "重新部署", isDanger: false);
                if (!ok) return;
            }
            else
            {
                var chosenPort = await _dialogs.ConfirmDeployAccelerationAsync(
                    existing is null ? "部署并启动网络代理" : "重新部署并启动",
                    $"将在“{row.Name}”({row.Host}) 上安装或更新 Hysteria2 并启用 Linux BBR 优化，完成后立即启动。请确保网络安全组 (NSG) 或防火墙允许入站对应 UDP 端口。",
                    defaultPort,
                    existing is null ? "部署并启动" : "重新部署");
                if (chosenPort is not { } p) return;
                port = p;
            }

            try
            {
                var result = await _acceleration.DeployRemoteAsync(
                    row.Profile,
                    new AccelerationDeployOptions(ListenPort: port, EnableBbr: true),
                    credential);

                await _acceleration.StartAsync(result.Node.Id, AccelerationMode.SystemProxy);
                ApplyAccelerationRowState();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "从右键菜单部署或启动网络加速失败");
                await _dialogs.ShowMessageAsync("操作未完成", ex.Message, DialogKind.Error);
            }
        }
    }

    [RelayCommand]
    private async Task TestAccelerationForRowAsync()
    {
        if (_acceleration is null) return;
        var res = await _acceleration.TestConnectivityAsync();
        await _dialogs.ShowMessageAsync(
            res.Success ? "代理连接正常" : "连接测试失败",
            res.Message,
            res.Success ? DialogKind.Info : DialogKind.Warning);
    }

    [RelayCommand]
    private async Task CopyAccelerationEnvAsync()
    {
        if (_acceleration?.LocalMixedPort is not { } port) return;
        var cmd = $"$env:HTTP_PROXY='socks5h://127.0.0.1:{port}'; $env:HTTPS_PROXY='socks5h://127.0.0.1:{port}'; $env:ALL_PROXY='socks5h://127.0.0.1:{port}'";
        await _dialogs.CopyToClipboardAsync(cmd);
        await _dialogs.ShowMessageAsync("已复制到剪贴板", $"已复制 PowerShell 代理环境变量命令。在已打开的终端中粘贴并运行即可生效：\n\n{cmd}", DialogKind.Info);
    }

    [RelayCommand]
    private async Task UninstallAccelerationForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        var ok = await _dialogs.ConfirmAsync(
            "卸载远程代理服务",
            $"将停止并移除“{row.Name}”上的 remoteflow-hy2 服务、配置文件、独立 BBR sysctl 文件以及本地对应节点。是否继续？",
            "卸载", isDanger: true);
        if (!ok) return;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
            if (!proceed) return;
            using (credential)
            {
                await _acceleration.UninstallRemoteAsync(row.Profile, removeBbrSysctl: true, credential);
                ApplyAccelerationRowState();
                await _dialogs.ShowMessageAsync("已卸载", "远程 Hysteria2 服务及本地对应节点已移除。", DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从右键菜单卸载远程加速服务失败");
            await _dialogs.ShowMessageAsync("卸载失败", ex.Message, DialogKind.Error);
        }
    }

    private async Task<(bool Proceed, ResolvedCredential? Credential)> ResolveAccelCredentialAsync(ConnectionProfile profile)
    {
        if (profile.CredentialId is not null) return (true, null);
        if (PromptAccelerationCredentialAsync is null) return (true, null);
        return await PromptAccelerationCredentialAsync(profile);
    }
}
