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
        {
            var summary = node.IsAdmin != false ? _acceleration.GetRemoteOnlineSummary(row.Profile.Id) : null;
            if (summary is { HasOnlineUsers: true })
                return ("Brand.Default", $"远程在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount} · UDP {node.ServerPort}");
            return ("Status.Idle", $"已部署 · UDP {node.ServerPort}");
        }
        return ("Status.Idle", "未部署");
    }

    private void OnAccelerationStateChanged(object? sender, AccelerationStateChangedEventArgs e)
    {
        if (_ui.IsOnUiThread) ApplyAccelerationRowState();
        else _ui.Post(ApplyAccelerationRowState);
    }

    private void OnAccelerationOnlineSummariesChanged(object? sender, EventArgs e)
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
                item.IsAccelerationRunning = false;
                item.AccelerationStatusTitle = string.Empty;
                item.AccelerationSummaryText = string.Empty;
                continue;
            }

            var node = _acceleration.FindNodeForSshProfile(item.Profile.Id);
            var isAdmin = node is null || node.IsAdmin != false;
            var summary = node is { IsAdmin: not false } ? _acceleration.GetRemoteOnlineSummary(item.Profile.Id) : null;
            item.IsAccelerationAdmin = isAdmin;

            if (activeProfileId is { } activeId && item.Profile.Id == activeId)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = state is AccelerationState.Starting or AccelerationState.Stopping;
                item.IsAccelerationRunning = state == AccelerationState.Active;
                item.AccelerationBrushKey = state == AccelerationState.Active ? "Status.Success" : "Status.Warning";
                item.AccelerationStatusTitle = state switch
                {
                    AccelerationState.Starting => "正在启动…",
                    AccelerationState.Stopping => "正在停止…",
                    _ => "正在运行",
                };
                item.AccelerationSummaryText = state switch
                {
                    AccelerationState.Starting => _acceleration.ProgressMessage ?? "正在启动系统代理…",
                    AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止并恢复代理设置…",
                    _ => BuildActiveDetailSummary(node, _acceleration.LocalMixedPort, summary),
                };
                item.AccelerationTooltip = state switch
                {
                    AccelerationState.Starting => _acceleration.ProgressMessage ?? "正在启动代理…",
                    AccelerationState.Stopping => _acceleration.ProgressMessage ?? "正在停止代理…",
                    _ => BuildActiveRowTooltip(modeLabel, _acceleration.LocalMixedPort, summary) + "\n单击停止网络代理",
                };
            }
            else if (node is not null && errorNodeId == node.Id)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = false;
                item.IsAccelerationRunning = false;
                item.AccelerationBrushKey = "Status.Danger";
                item.AccelerationStatusTitle = "代理错误";
                item.AccelerationSummaryText = _acceleration.LastError ?? "请重试启动或检查远程端口与防火墙。";
                item.AccelerationTooltip = (_acceleration.LastError ?? "代理错误") + "\n单击重试启动网络代理";
            }
            else if (node is not null && summary is { HasOnlineUsers: true })
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = false;
                item.IsAccelerationRunning = false;
                item.AccelerationBrushKey = "Brand.Default";
                item.AccelerationStatusTitle = $"远程在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}";
                item.AccelerationSummaryText = BuildRemoteOnlineDetailSummary(node, summary);
                item.AccelerationTooltip = BuildRemoteOnlineTooltip(node, summary) + "\n单击启动网络代理";
            }
            else if (node is not null)
            {
                item.HasAccelerationState = true;
                item.IsAccelerationTransitioning = false;
                item.IsAccelerationRunning = false;
                item.AccelerationBrushKey = "Status.Idle";
                var acct = string.IsNullOrWhiteSpace(node.AccountName) ? string.Empty : $" · 帐户 {node.AccountName}";
                var onlineNote = summary is { MonitoringEnabled: true }
                    ? $" · 在线 0/{summary.AuthorizedUserCount}"
                    : string.Empty;
                item.AccelerationStatusTitle = "已关闭";
                item.AccelerationSummaryText = $"UDP {node.ServerPort}{acct}{onlineNote}";
                item.AccelerationTooltip = $"已部署 Hysteria2 代理服务（UDP {node.ServerPort}{acct}{onlineNote}，本地未开启）\n单击启动网络代理";
            }
            else
            {
                item.HasAccelerationState = false;
                item.IsAccelerationTransitioning = false;
                item.IsAccelerationRunning = false;
                item.AccelerationStatusTitle = string.Empty;
                item.AccelerationSummaryText = string.Empty;
                item.AccelerationTooltip = string.Empty;
            }
            item.NotifyAccelerationToggleSynced();
        }
    }

    private static string BuildActiveDetailSummary(AccelerationNode? node, int? localPort, RemoteProxyOnlineSummary? summary)
    {
        var head = node is not null && localPort is { } port
            ? $"UDP {node.ServerPort} → 127.0.0.1:{port}"
            : localPort is { } p ? $"127.0.0.1:{p}（系统代理）" : "系统代理运行中";
        if (summary is { MonitoringEnabled: true })
            return $"{head} · 在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}";
        return head;
    }

    private static string BuildRemoteOnlineDetailSummary(AccelerationNode node, RemoteProxyOnlineSummary summary)
    {
        var names = string.Join("、", summary.OnlineUsers.Take(2).Select(u => u.Name));
        var more = summary.OnlineUsers.Count > 2 ? $" 等 {summary.OnlineUsers.Count} 人" : string.Empty;
        return $"UDP {node.ServerPort} · {names}{more}（{summary.TotalActiveConnections} 条连接）";
    }

    private static string BuildActiveRowTooltip(string modeLabel, int? localPort, RemoteProxyOnlineSummary? summary)
    {
        var head = localPort is { } port
            ? $"正在运行：{modeLabel} (127.0.0.1:{port})"
            : $"正在运行：{modeLabel}";
        if (summary is not { MonitoringEnabled: true })
            return head;

        var lines = new List<string> { head, $"在线用户：{summary.OnlineUserCount}/{summary.AuthorizedUserCount}" };
        AppendOnlineUsers(lines, summary);
        return string.Join('\n', lines);
    }

    private static string BuildRemoteOnlineTooltip(AccelerationNode node, RemoteProxyOnlineSummary summary)
    {
        var lines = new List<string>
        {
            $"本地未开启 · 远程在线 {summary.OnlineUserCount}/{summary.AuthorizedUserCount}（UDP {node.ServerPort}）",
        };
        AppendOnlineUsers(lines, summary);
        return string.Join('\n', lines);
    }

    private static void AppendOnlineUsers(List<string> lines, RemoteProxyOnlineSummary summary)
    {
        const int maxVisible = 6;
        foreach (var u in summary.OnlineUsers.Take(maxVisible))
        {
            lines.Add($"• {u.Name} · {u.ActiveConnections} 条连接 · {ProxyUsersDialogViewModel.FormatBytes(u.UploadBytes + u.DownloadBytes)}");
        }
        if (summary.OnlineUsers.Count > maxVisible)
            lines.Add($"• 另有 {summary.OnlineUsers.Count - maxVisible} 位在线用户…");
    }

    [RelayCommand]
    private void OpenAccelerationSettings() => OpenAccelerationSettingsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task StartAccelerationProxyAsync(ConnectionItemViewModel? row)
        => await StartAccelerationForRowAsync(row, AccelerationMode.SystemProxy);

    /// <summary>单击列表行代理图标或属性面板开关：本机正在运行该主机代理则停止，否则立即启动（自动切换其他运行中节点）。</summary>
    [RelayCommand]
    private async Task ToggleAccelerationForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh)
            return;
        if (IsAccelerationBusy)
        {
            row.NotifyAccelerationToggleSynced();
            return;
        }

        try
        {
            if (IsAccelerationTarget(row))
                await StopAccelerationForRowAsync();
            else
                await StartAccelerationForRowAsync(row, AccelerationMode.SystemProxy);
        }
        finally
        {
            ApplyAccelerationRowState();
            row.NotifyAccelerationToggleSynced();
        }
    }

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
                // 首次在本机部署时，先轻量探测远端是否已装过服务，避免在第二台电脑上误覆盖密钥把第一台踢下线。
                if (existing is null)
                {
                    RemoteBbrStatus? probed = null;
                    try { probed = await _acceleration.ProbeRemoteAsync(row.Profile, credential); }
                    catch (Exception probeEx) when (probeEx.Message.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                    {
                        await _dialogs.ShowMessageAsync("不支持的目标系统", probeEx.Message, DialogKind.Error);
                        return;
                    }
                    catch (Exception) { }

                    if (probed?.ServiceInstalled == true)
                    {
                        var detectedPort = probed.ServicePort is > 0 ? $"UDP {probed.ServicePort}" : "现有端口";
                        var adopt = await _dialogs.ConfirmAsync(
                            "检测到远程已部署网络代理",
                            $"“{row.Name}”({row.Host}) 上已安装网络代理服务（{detectedPort}）。\n\n" +
                            "直接接入现有服务不会重置密钥，也不会影响其他已连接的设备。是否直接接入并启动？",
                            "直接接入并启动",
                            isDanger: false);
                        if (!adopt) return;

                        try
                        {
                            if (_acceleration.State is AccelerationState.Active or AccelerationState.Starting)
                                await _acceleration.StopAsync();
                            var adopted = await _acceleration.AdoptRemoteAsync(row.Profile, enteredCredential: credential);
                            await _acceleration.StartAsync(adopted.Node.Id, AccelerationMode.SystemProxy);
                            ApplyAccelerationRowState();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "从右键菜单接入并启动已有网络代理失败");
                            await _dialogs.ShowMessageAsync("接入失败", ex.Message, DialogKind.Error);
                        }
                        return;
                    }
                }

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
    private async Task AdoptAccelerationForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
        if (!proceed) return;

        using (credential)
        {
            try
            {
                if (_acceleration.State is AccelerationState.Active or AccelerationState.Starting)
                    await _acceleration.StopAsync();
                var adopted = await _acceleration.AdoptRemoteAsync(row.Profile, enteredCredential: credential);
                await _acceleration.StartAsync(adopted.Node.Id, AccelerationMode.SystemProxy);
                ApplyAccelerationRowState();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "从右键菜单接入已有网络代理服务失败");
                await _dialogs.ShowMessageAsync("接入失败", ex.Message, DialogKind.Error);
            }
        }
    }

    [RelayCommand]
    private async Task ShareAccelerationForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null) return;
        var node = _acceleration.FindNodeForSshProfile(row.Profile.Id);
        if (node is null)
        {
            await _dialogs.ShowMessageAsync("尚未配置", "本地尚未保存此服务器的代理节点，请先部署或接入现有服务。", DialogKind.Info);
            return;
        }
        try
        {
            var uri = await _acceleration.ExportShareUriAsync(node.Id);
            await _dialogs.CopyToClipboardAsync(uri);
            await _dialogs.ShowMessageAsync(
                "已复制共享链接",
                $"已复制“{node.Name}”的 hysteria2:// 共享链接。\n\n其他设备可在“设置” > “网络代理”中单击“导入…”粘贴该链接并直接启用，无需服务器 SSH 权限。\n\n如需为每位成员分配独立密钥并可单独撤销，请使用“管理用户…”。",
                DialogKind.Info);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "复制代理共享链接失败");
            await _dialogs.ShowMessageAsync("共享失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task ManageAccelerationUsersForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
        if (!proceed) return;

        using (credential)
        {
            var localNode = _acceleration.FindNodeForSshProfile(row.Profile.Id);
            using var vm = new ProxyUsersDialogViewModel(
                row.Profile,
                ct => _acceleration.ListRemoteUsersAsync(row.Profile, credential, ct),
                (userName, ct) => _acceleration.AddRemoteUserAsync(row.Profile, userName, credential, ct),
                (userName, ct) => _acceleration.RemoveRemoteUserAsync(row.Profile, userName, credential, ct),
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
                        ApplyAccelerationRowState();
                    },
                enableMonitoringAsync: ct => _acceleration.EnableRemoteOnlineMonitoringAsync(row.Profile, credential, ct),
                claimAdminAsync: ct => _acceleration.ClaimRemoteAdminAsync(row.Profile, credential, ct),
                onAdminClaimed: ApplyAccelerationRowState);
            await _dialogs.ManageProxyUsersAsync(vm);
        }
    }

    [RelayCommand]
    private async Task RemoveSelfDeviceForRowAsync(ConnectionItemViewModel? row)
    {
        if (_acceleration is null || row is null || row.Profile.Protocol != ProtocolType.Ssh) return;
        var localNode = _acceleration.FindNodeForSshProfile(row.Profile.Id);
        if (localNode is null) return;

        var deviceLabel = string.IsNullOrWhiteSpace(localNode.AccountName) ? localNode.Name : localNode.AccountName;
        var ok = await _dialogs.ConfirmAsync(
            "移除当前设备",
            $"确定从“{row.Name}”上移除当前设备“{deviceLabel}”？移除后将立即停止本地网络代理并删除本地节点，不会影响管理员及其他设备。",
            "移除本设备",
            isDanger: true);
        if (!ok) return;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(row.Profile);
            if (!proceed) return;
            using (credential)
            {
                var removedRemotely = await _acceleration.RemoveSelfDeviceAsync(row.Profile, credential);
                ApplyAccelerationRowState();
                var msg = removedRemotely
                    ? $"已移除当前设备“{deviceLabel}”并清理本地节点。"
                    : "远程代理服务已不存在或当前设备已被移除，已停止本地代理并清理本地节点。";
                await _dialogs.ShowMessageAsync("已移除", msg, DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从右键菜单移除当前设备失败");
            var forceLocal = await _dialogs.ConfirmAsync(
                "远程移除未完成",
                $"无法从远程服务器移除当前设备：{ex.Message}\n\n是否仅停止本地代理并删除本地保存的代理节点？",
                "仅删除本地节点",
                isDanger: true);
            if (forceLocal)
            {
                await _acceleration.DeleteNodeAsync(localNode.Id);
                ApplyAccelerationRowState();
                await _dialogs.ShowMessageAsync("已清理", "已停止本地代理并清理本地节点。", DialogKind.Info);
            }
        }
    }

    internal async Task RefreshAccelerationOnUserRefreshAsync()
    {
        if (_acceleration is null) return;
        try { await _acceleration.RefreshAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "刷新网络代理状态失败"); }
        ApplyAccelerationRowState();

        var sshProfiles = _allItems
            .Where(i => i.Profile.Protocol == ProtocolType.Ssh)
            .Select(i => i.Profile)
            .ToList();
        if (sshProfiles.Count > 0)
        {
            try
            {
                await _acceleration.RefreshRemoteStatesAsync(sshProfiles, includeNonAdminPresenceCheck: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "刷新远程代理状态失败");
            }
            ApplyAccelerationRowState();
        }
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
