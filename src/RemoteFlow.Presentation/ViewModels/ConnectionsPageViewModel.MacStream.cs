using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>VNC 连接的「Mac 高速画面 (H.264 轻代理)」部署、切换与卸载逻辑。</summary>
public sealed partial class ConnectionsPageViewModel
{
    private readonly IMacStreamService? _macStream;
    private readonly HashSet<Guid> _autoAdoptAttempted = [];

    /// <summary>请求强制以标准 VNC 协议打开指定连接（绕过 Mac H.264 轻代理，便于登录界面或首次授权）。</summary>
    public event EventHandler<ConnectionProfile>? OpenStandardVncRequested;

    /// <summary>请求强制经局域网 / SSH 跳转高速隧道（TLS 15900）打开 Mac 轻代理，绕过 P2P 打洞。</summary>
    public event EventHandler<ConnectionProfile>? OpenMacStreamTunnelRequested;

    public bool IsMacStreamAvailable => _macStream is not null;

    public bool CanConfigureMacStream(ConnectionItemViewModel? row) =>
        _macStream is not null
        && row is not null
        && !row.IsLocalSelfDevice
        && !row.IsTransientP2pPeer
        && row.Profile.Protocol == ProtocolType.Vnc
        && !row.Profile.Vmware.Enabled;

    /// <summary>返回所有可用作 Mac 轻代理控制面的 SSH 连接（包含已配置跳转主机的 SSH 连接）。</summary>
    public IReadOnlyList<ConnectionProfile> GetMacSshCandidates() =>
        _allItems
            .Where(i => i.Profile.Protocol == ProtocolType.Ssh && !i.Profile.Vmware.Enabled)
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i => i.Profile)
            .ToList();

    public async Task SetMacStreamLinkedSshForRowAsync(ConnectionItemViewModel? row, Guid? sshProfileId)
    {
        if (row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        row.Profile.Vnc.MacStream.LinkedSshProfileId = sshProfileId;
        row.Profile.UpdatedAt = DateTimeOffset.Now;
        await _connections.UpdateAsync(row.Profile);
        row.RefreshMacStreamDisplay();
    }

    private ConnectionProfile? FindSshProfileForMac(ConnectionProfile vncProfile)
    {
        if (vncProfile.Vnc.MacStream.IsSshExplicitlyUnlinked)
            return null;
        if (vncProfile.Vnc.MacStream.LinkedSshProfileId is { } linkedId)
        {
            var linked = _allItems.FirstOrDefault(i => i.Profile.Id == linkedId && i.Profile.Protocol == ProtocolType.Ssh)?.Profile;
            if (linked is not null) return linked;
        }
        var targetHost = vncProfile.Host.Trim();
        return _allItems.FirstOrDefault(i =>
            i.Profile.Protocol == ProtocolType.Ssh &&
            string.Equals(i.Profile.Host.Trim(), targetHost, StringComparison.OrdinalIgnoreCase))?.Profile;
    }

    [RelayCommand]
    private void OpenStandardVncForRow(ConnectionItemViewModel? row)
    {
        if (row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        OpenStandardVncRequested?.Invoke(this, row.Profile);
    }

    [RelayCommand]
    private void OpenMacStreamTunnelForRow(ConnectionItemViewModel? row)
    {
        if (row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        OpenMacStreamTunnelRequested?.Invoke(this, row.Profile);
    }

    [RelayCommand]
    private async Task ProbeMacStreamForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "未找到对应的 SSH 连接",
                $"请先在连接工作台为“{row.Host}”新建一条 SSH 连接（用于管理 Mac 轻代理），再执行环境检查。",
                DialogKind.Info);
            return;
        }

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                var status = await _dialogs.RunWithProgressAsync(
                    $"检查 Mac 环境：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）检查 Mac 轻代理、Swift 编译器与系统权限…",
                    (_, ct) => _macStream.ProbeRemoteAsync(ssh, credential, ct));
                var swiftTip = status.HasSwiftCompiler
                    ? "已检测到 Swift 编译器（swiftc），支持一键编译部署。"
                    : "未检测到 Swift 编译器（swiftc）。请先在 Mac 终端执行 xcode-select --install。";
                await _dialogs.ShowMessageAsync(
                    $"Mac 环境检查：{row.Name}",
                    $"{status.Summary}\n\n{swiftTip}",
                    DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "检查 Mac 高速画面环境失败");
            await _dialogs.ShowMessageAsync("检查失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task EnableMacStreamWizardForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var candidates = GetMacSshCandidates()
            .Select(p => new MacStreamSshCandidate(p.Id, p.Name, p.Host))
            .ToList();
        var currentSsh = FindSshProfileForMac(row.Profile);
        var defaultPort = row.Profile.Vnc.MacStream.StreamPort is >= 1024 and <= 65535
            ? row.Profile.Vnc.MacStream.StreamPort
            : 15900;
        var isCloudReady = _p2p?.GetDiagnostics().VaultReady == true;

        var setup = await _dialogs.PromptMacStreamSetupAsync(new MacStreamSetupPrompt(
            ConnectionName: row.Name,
            Host: row.Host,
            SshCandidates: candidates,
            PreselectedSshId: currentSsh?.Id,
            DefaultPort: defaultPort,
            DefaultIncludeP2p: row.IsP2pConnection,
            IsCloudSignedIn: isCloudReady,
            IsAlreadyDeployed: row.HasMacStreamDeployed));
        if (setup is null) return;

        var ssh = _allItems.FirstOrDefault(i => i.Profile.Id == setup.SshProfileId && i.Profile.Protocol == ProtocolType.Ssh)?.Profile;
        if (ssh is null) return;

        // 记住用户选择的管理 SSH 连接（不覆盖显式「无」之外的新选择）
        if (row.Profile.Vnc.MacStream.LinkedSshProfileId != ssh.Id)
        {
            row.Profile.Vnc.MacStream.LinkedSshProfileId = ssh.Id;
            row.Profile.Vnc.MacStream.StreamPort = setup.Port;
            row.Profile.UpdatedAt = DateTimeOffset.Now;
            await _connections.UpdateAsync(row.Profile);
        }

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                if (setup.IncludeP2p && !string.IsNullOrEmpty(setup.CloudPassword))
                {
                    var identity = await _dialogs.RunWithProgressAsync(
                        $"启用高速画面：{row.Name}",
                        $"正在经 SSH（{ssh.Name}）更新代理、配置对等直连 (P2P) 并验证上线状态…",
                        (_, ct) => _macStream.EnableP2pForVncAsync(row.Profile, ssh, setup.CloudPassword, allowVnc: true, allowSsh: true, credential, ct));
                    row.RefreshMacStreamDisplay();
                    row.NotifyP2pIdentityChanged();
                    await RefreshAsync();
                    await RefreshOnlineP2pPeersAsync();
                    await _dialogs.ShowMessageAsync(
                        identity.VerifiedOnline ? "已启用高速画面" : "配置已下发",
                        identity.VerifiedOnline
                            ? $"设备“{identity.HostName}”（识别码：{identity.DeviceCode}）已上线并支持对等直连 (P2P) 与 SSH 隧道自动回落。"
                            : $"已为“{identity.HostName}”（识别码：{identity.DeviceCode}）部署代理并写入 P2P 配置，正在等待协调服务心跳。\n在此期间可使用局域网或 SSH 隧道连接。",
                        identity.VerifiedOnline ? DialogKind.Info : DialogKind.Warning);
                    return;
                }

                // 局域网或 SSH 隧道模式：默认自动检测，已安装则无损同步凭据（不重启、不丢失系统权限）
                if (!setup.ForceDeployOrUpdate)
                {
                    var status = await _dialogs.RunWithProgressAsync(
                        $"启用高速画面：{row.Name}",
                        $"正在经 SSH（{ssh.Name}）检测远端代理状态…",
                        (_, ct) => _macStream.ProbeRemoteAsync(ssh, credential, ct));

                    if (status.AgentInstalled)
                    {
                        var adoptRes = await _dialogs.RunWithProgressAsync(
                            $"启用高速画面：{row.Name}",
                            $"已检测到现有代理，正在同步凭据…",
                            (_, ct) => _macStream.AdoptForVncAsync(row.Profile, ssh, credential, ct));
                        row.RefreshMacStreamDisplay();
                        RaiseViewCounts();
                        ApplyFilter();
                        await _dialogs.ShowMessageAsync(
                            "已启用高速画面",
                            $"已同步现有代理凭据（TCP {adoptRes.ListenPort}，未重新启动代理）。\n{adoptRes.Status.Summary}",
                            DialogKind.Info);
                        return;
                    }
                }

                var deployRes = await _dialogs.RunWithProgressAsync(
                    $"启用高速画面：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）部署并启动 Mac 轻代理…",
                    (_, ct) => _macStream.DeployForVncAsync(row.Profile, ssh, setup.Port, credential, ct));
                row.RefreshMacStreamDisplay();
                RaiseViewCounts();
                ApplyFilter();

                var permMsg = (deployRes.Status.ScreenRecordingGranted == true && deployRes.Status.AccessibilityGranted == true)
                    ? "屏幕录制与辅助功能权限已就绪。"
                    : "首次使用需在 Mac“系统设置 → 隐私与安全性”中授予“录屏与系统录音”和“辅助功能”权限。";
                await _dialogs.ShowMessageAsync(
                    "已启用高速画面",
                    $"Mac 轻代理已部署并运行（TCP {deployRes.ListenPort}）。\n{deployRes.Status.Summary}\n\n{permMsg}",
                    DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启用 Mac 高速画面失败");
            await _dialogs.ShowMessageAsync("启用失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task AdoptMacStreamForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ok = await AdoptMacStreamForProfileAsync(row.Profile, showSuccessDialog: true);
        if (ok) row.RefreshMacStreamDisplay();
    }

    /// <summary>
    /// 通过 SSH 无损接入远端 Mac 上已部署的轻代理（读取已有证书与令牌，不重编译、不重启代理、不影响其他设备）。
    /// </summary>
    public async Task<bool> AdoptMacStreamForProfileAsync(ConnectionProfile profile, bool showSuccessDialog = false)
    {
        if (_macStream is null || profile.Protocol != ProtocolType.Vnc) return false;
        var ssh = FindSshProfileForMac(profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "需要同主机的 SSH 连接",
                $"接入 Mac 上已安装的轻代理时，需要一条指向“{profile.Host}”的 SSH 连接（用于安全读取证书指纹与认证令牌）。\n\n请先新建或关联该 Mac 的 SSH 连接后重试。",
                DialogKind.Info);
            return false;
        }

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return false;
            using (credential)
            {
                var result = await _dialogs.RunWithProgressAsync(
                    $"接入 Mac 轻代理：{profile.Name}",
                    $"正在经 SSH（{ssh.Name}）无损读取 Mac 轻代理证书指纹与安全令牌…",
                    (_, ct) => _macStream.AdoptForVncAsync(profile, ssh, credential, ct));
                var row = _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id);
                row?.RefreshMacStreamDisplay();
                RaiseViewCounts();
                ApplyFilter();

                if (showSuccessDialog)
                {
                    await _dialogs.ShowMessageAsync(
                        "已接入 Mac 轻代理",
                        $"已无损绑定远端 Mac 轻代理（TCP {result.ListenPort}，未重启代理、不影响其他设备）。\n{result.Status.Summary}\n\n现在直接连接即可使用 Mac 高速画面。",
                        DialogKind.Info);
                }
                return true;
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "接入现有 Mac 高速画面轻代理失败");
            await _dialogs.ShowMessageAsync("接入失败", ex.Message, DialogKind.Error);
            return false;
        }
    }

    /// <summary>
    /// 在建立 VNC 会话前自动补齐 Mac 高速画面就绪状态（多设备 / 同主机多连接零摩擦体验）：
    /// 1. 若连接已标记为部署并启用，但本机缺少 DPAPI 令牌（例如云同步先拉取了连接、或跨机迁移库）：
    ///    优先从本机同指纹连接复用，否则静默经关联 SSH 无损拉取现有令牌；
    /// 2. 若本条 VNC 连接尚未标记部署，但本机已存在指向同一主机的已部署 Mac 高速画面连接（如另建了外网跳转连接）：
    ///    直接复用其元数据与令牌。
    /// 所有探测均静默容错，绝不阻断正常 VNC 连接。
    /// </summary>
    public async Task TryPrepareMacStreamBeforeConnectAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        if (_macStream is null || profile.Protocol != ProtocolType.Vnc || profile.Vmware.Enabled)
            return;

        try
        {
            // 情况 1：已部署且已启用，但本机缺少安全令牌 → 同指纹复用或静默经 SSH 拉取现有令牌。
            if (profile.Vnc.MacStream is { Enabled: true, IsDeployed: true })
            {
                if (await _macStream.HasLocalSecretAsync(profile.Id, ct))
                    return;

                var fp = profile.Vnc.MacStream.TlsFingerprintSha256.Trim();
                var peer = _allItems
                    .Select(i => i.Profile)
                    .FirstOrDefault(p => p.Id != profile.Id
                        && p.Protocol == ProtocolType.Vnc
                        && !p.Vmware.Enabled
                        && p.Vnc.MacStream.IsDeployed
                        && string.Equals(p.Vnc.MacStream.TlsFingerprintSha256.Trim(), fp, StringComparison.OrdinalIgnoreCase));

                if (peer is not null && await _macStream.TryCopyLocalSecretAsync(peer.Id, profile.Id, ct))
                {
                    _logger.LogInformation("已从同指纹连接 {PeerId} 复用 Mac 轻代理安全令牌至 {ConnectionId}", peer.Id, profile.Id);
                    return;
                }

                var ssh = FindSshProfileForMac(profile);
                if (ssh?.CredentialId is not null)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
                    await _macStream.AdoptForVncAsync(profile, ssh, enteredSshCredential: null, timeoutCts.Token);
                    _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id)?.RefreshMacStreamDisplay();
                    _logger.LogInformation("已静默经 SSH 为连接 {ConnectionId} 恢复 Mac 轻代理安全令牌", profile.Id);
                }
                return;
            }

            // 情况 2：尚未部署标记，但本机已有同主机已部署且启用的 VNC 连接（例如本机另建的外网跳转 VNC 连接）。
            if (!profile.Vnc.MacStream.IsDeployed)
            {
                var host = profile.Host.Trim();
                var peer = _allItems
                    .Select(i => i.Profile)
                    .FirstOrDefault(p => p.Id != profile.Id
                        && p.Protocol == ProtocolType.Vnc
                        && !p.Vmware.Enabled
                        && p.Vnc.MacStream is { IsDeployed: true, Enabled: true }
                        && string.Equals(p.Host.Trim(), host, StringComparison.OrdinalIgnoreCase));

                if (peer is not null && await _macStream.TryCopyLocalSecretAsync(peer.Id, profile.Id, ct))
                {
                    profile.Vnc.MacStream.Enabled = true;
                    profile.Vnc.MacStream.StreamPort = peer.Vnc.MacStream.StreamPort;
                    profile.Vnc.MacStream.CertificatePem = peer.Vnc.MacStream.CertificatePem;
                    profile.Vnc.MacStream.TlsFingerprintSha256 = peer.Vnc.MacStream.TlsFingerprintSha256;
                    profile.Vnc.MacStream.AgentVersion = peer.Vnc.MacStream.AgentVersion;
                    profile.Vnc.MacStream.Quality = peer.Vnc.MacStream.Quality;
                    profile.Vnc.MacStream.LinkedSshProfileId ??= peer.Vnc.MacStream.LinkedSshProfileId;
                    profile.UpdatedAt = DateTimeOffset.Now;
                    await _connections.UpdateAsync(profile, ct);
                    _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id)?.RefreshMacStreamDisplay();
                    _logger.LogInformation("已自动识别同主机已部署轻代理并绑定至连接 {ConnectionId}", profile.Id);
                    return;
                }

                // 情况 3：另一台机器新建/未同步的 VNC 连接（且本机已为该主机配置了带保存凭据的 SSH 连接）：
                // 单次 SSH 静默探测并无损接入已安装的 Mac 轻代理（非 Mac 或未安装会毫秒级返回并缓存，绝不弹窗、不拖慢普通 VNC）。
                var ssh = FindSshProfileForMac(profile);
                if (ssh?.CredentialId is not null && _autoAdoptAttempted.Add(profile.Id))
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(3500));
                    await _macStream.AdoptForVncAsync(profile, ssh, enteredSshCredential: null, timeoutCts.Token);
                    _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id)?.RefreshMacStreamDisplay();
                    _logger.LogInformation("已自动发现远端 Mac 轻代理并无损接入至连接 {ConnectionId}", profile.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "连接前自动准备 Mac 轻代理未完成，将按原路径继续：{ConnectionName}", profile.Name);
        }
    }

    /// <summary>
    /// 在 Mac 轻代理报令牌无效或证书指纹变更时，静默通过关联/同主机 SSH 无损拉取最新令牌与证书（仅在已保存 SSH 凭据时运行，绝不弹窗）。
    /// </summary>
    public async Task<bool> TrySilentRefreshMacStreamTokenAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        if (_macStream is null || profile.Protocol != ProtocolType.Vnc || profile.Vmware.Enabled)
            return false;

        var ssh = FindSshProfileForMac(profile);
        if (ssh?.CredentialId is null)
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            await _macStream.AdoptForVncAsync(profile, ssh, enteredSshCredential: null, timeoutCts.Token);
            _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id)?.RefreshMacStreamDisplay();
            _logger.LogInformation("已自动通过 SSH 刷新连接 {ConnectionId} 的 Mac 轻代理证书与令牌", profile.Id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "静默刷新 Mac 轻代理令牌未成功：{ConnectionName}", profile.Name);
            return false;
        }
    }

    /// <summary>
    /// 在标准 VNC 会话连上后静默探测远端 Mac 是否已安装高速画面轻代理（仅在存在已保存凭据的同主机 SSH 时运行，绝不弹窗）。
    /// </summary>
    public async Task<MacStreamProbeStatus?> TryDetectRemoteMacStreamSilentlyAsync(
        ConnectionProfile vncProfile,
        CancellationToken ct = default)
    {
        if (_macStream is null
            || vncProfile.Protocol != ProtocolType.Vnc
            || vncProfile.Vmware.Enabled
            || vncProfile.Vnc.MacStream.IsDeployed)
        {
            return null;
        }

        var ssh = FindSshProfileForMac(vncProfile);
        if (ssh?.CredentialId is null) return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            var status = await _macStream.ProbeRemoteAsync(ssh, enteredCredential: null, timeoutCts.Token);
            return status.AgentInstalled ? status : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台静默探测 Mac 轻代理未命中或跳过：{ConnectionName}", vncProfile.Name);
            return null;
        }
    }

    [RelayCommand]
    private async Task DeployMacStreamForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "需要同主机的 SSH 连接",
                $"通过 SSH 自动在 Mac 上部署 H.264 轻代理时，需要一条指向“{row.Host}”的 SSH 连接。\n\n请先新建该 Mac 的 SSH 连接（可沿用同一 SSH 跳转主机），然后重试部署。",
                DialogKind.Info);
            return;
        }

        var existingPort = row.Profile.Vnc.MacStream.StreamPort is >= 1024 and <= 65535
            ? row.Profile.Vnc.MacStream.StreamPort
            : 15900;
        var portText = await _dialogs.PromptTextAsync(
            row.HasMacStreamDeployed ? "重新部署 Mac 高速画面轻代理" : "部署 Mac 高速画面轻代理 (H.264)",
            $"将通过 SSH（{ssh.Name}）在 Mac 上编译并安装纯 Swift 硬件 H.264 轻代理（无需 sudo，支持经 SSH 跳转主机连接）。\n\n" +
            "首次安装后需在 Mac 上授予一次“屏幕录制”与“辅助功能”权限（可通过现有 VNC 进入授权）。\n请输入轻代理监听端口（1024–65535）：",
            existingPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (portText is null) return;
        if (!int.TryParse(portText.Trim(), out var port) || port is < 1024 or > 65535)
        {
            await _dialogs.ShowMessageAsync("端口无效", "请输入 1024–65535 之间的 TCP 端口号。", DialogKind.Warning);
            return;
        }

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                var result = await _dialogs.RunWithProgressAsync(
                    row.HasMacStreamDeployed ? $"更新 Mac 轻代理：{row.Name}" : $"部署 Mac 轻代理：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）上传源码、编译并启动 Mac 高速轻代理（约 15–30 秒）…",
                    (_, ct) => _macStream.DeployForVncAsync(row.Profile, ssh, port, credential, ct));
                row.RefreshMacStreamDisplay();
                RaiseViewCounts();
                ApplyFilter();

                var permMsg = (result.Status.ScreenRecordingGranted == true && result.Status.AccessibilityGranted == true)
                    ? "屏幕录制与辅助功能均已授权，现在直接连接即可体验 60 FPS 硬件 H.264 画面。"
                    : "首次使用需在 Mac 上授予一次“屏幕录制”和“辅助功能”权限（可直接用本连接进入标准 VNC 点击允许，之后即可畅享 60 FPS 硬件 H.264）。";
                await _dialogs.ShowMessageAsync(
                    "部署完成",
                    $"Mac 轻代理已安装并运行（TCP {result.ListenPort}，TLS 指纹已固定）。\n{result.Status.Summary}\n\n{permMsg}",
                    DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "部署 Mac 高速画面轻代理失败");
            await _dialogs.ShowMessageAsync("部署失败", ex.Message, DialogKind.Error);
        }
    }

    public async Task<bool> UpdateMacStreamForProfileAsync(ConnectionProfile profile)
    {
        if (_macStream is null || profile.Protocol != ProtocolType.Vnc) return false;
        var ssh = FindSshProfileForMac(profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "需要关联 Mac SSH 连接",
                $"无法自动更新“{profile.Name}”上的轻代理：未找到指向“{profile.Host}”的 SSH 连接。请在连接属性中关联 Mac 的 SSH 连接后重试。",
                DialogKind.Info);
            return false;
        }

        var port = profile.Vnc.MacStream.StreamPort is >= 1024 and <= 65535
            ? profile.Vnc.MacStream.StreamPort
            : 15900;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return false;
            using (credential)
            {
                await _dialogs.RunWithProgressAsync(
                    $"更新 Mac 轻代理：{profile.Name}",
                    $"正在经 SSH（{ssh.Name}）编译并升级 Mac 轻代理到最新版本（约 15–30 秒）…",
                    async (_, ct) =>
                    {
                        await _macStream.DeployForVncAsync(profile, ssh, port, credential, ct);
                        return true;
                    });
                var row = _allItems.FirstOrDefault(r => r.Profile.Id == profile.Id);
                row?.RefreshMacStreamDisplay();
                return true;
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "一键更新 Mac 轻代理失败");
            await _dialogs.ShowMessageAsync("更新 Mac 轻代理失败", ex.Message, DialogKind.Error);
            return false;
        }
    }

    [RelayCommand]
    private async Task ToggleMacStreamEnabledForRowAsync(ConnectionItemViewModel? row)
    {
        if (row is null || !row.HasMacStreamDeployed) return;
        row.Profile.Vnc.MacStream.Enabled = !row.Profile.Vnc.MacStream.Enabled;
        row.Profile.UpdatedAt = DateTimeOffset.Now;
        await _connections.UpdateAsync(row.Profile);
        row.RefreshMacStreamDisplay();
        RaiseViewCounts();
        ApplyFilter();
    }

    public async Task SetMacStreamQualityForRowAsync(ConnectionItemViewModel? row, MacStreamQuality quality)
    {
        if (row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        row.Profile.Vnc.MacStream.Quality = quality;
        row.Profile.UpdatedAt = DateTimeOffset.Now;
        await _connections.UpdateAsync(row.Profile);
        row.RefreshMacStreamDisplay();
    }

    [RelayCommand]
    private async Task RestartMacStreamForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "未找到对应的 SSH 连接",
                $"请先为“{row.Host}”配置或关联一条 SSH 连接，再通过 SSH 重启 Mac 轻代理。",
                DialogKind.Warning);
            return;
        }

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                var status = await _dialogs.RunWithProgressAsync(
                    $"重启 Mac 轻代理：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）重启远端 Mac 轻代理并校验运行状态…",
                    (_, ct) => _macStream.RestartForVncAsync(row.Profile, ssh, credential, ct));
                row.RefreshMacStreamDisplay();
                await _dialogs.ShowMessageAsync(
                    "已重启 Mac 轻代理",
                    $"Mac 高速画面轻代理已重启完成。\n{status.Summary}",
                    DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "重启 Mac 高速画面轻代理失败");
            await _dialogs.ShowMessageAsync("重启失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task UninstallMacStreamForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync("未找到对应的 SSH 连接", $"未找到指向“{row.Host}”的 SSH 连接，无法通过 SSH 卸载。", DialogKind.Warning);
            return;
        }

        var ok = await _dialogs.ConfirmAsync(
            "卸载 Mac 轻代理",
            $"将停止并移除 Mac 上的 RemoteFlowAgent.app、LaunchAgent 与配置文件，并清理本地保存的认证令牌。连接将恢复使用标准 VNC。是否继续？",
            "卸载",
            isDanger: true);
        if (!ok) return;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                await _dialogs.RunWithProgressAsync(
                    $"卸载 Mac 轻代理：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）停止并移除 Mac 轻代理及本地安全令牌…",
                    async (_, ct) =>
                    {
                        await _macStream.UninstallForVncAsync(row.Profile, ssh, credential, ct);
                        return true;
                    });
                row.RefreshMacStreamDisplay();
                row.NotifyP2pIdentityChanged();
                RaiseViewCounts();
                ApplyFilter();
                await _dialogs.ShowMessageAsync("已卸载", "Mac 高速画面轻代理及本地安全令牌已清理，该连接已回到「所有设备」。", DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "卸载 Mac 高速画面轻代理失败");
            await _dialogs.ShowMessageAsync("卸载失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task EnableMacP2pForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync(
                "未找到对应的 SSH 连接",
                $"请先为“{row.Name}”创建或关联指向同一台 Mac（{row.Host}）的 SSH 连接，RemoteFlow 将通过该 SSH 通道（含跳转主机）为 Mac 开启 P2P 跨网直连。",
                DialogKind.Warning);
            return;
        }

        var cloudPassword = await _dialogs.PromptPasswordAsync(
            "开启 Mac P2P 跨网直连",
            $"将为远程 Mac“{row.Name}”自动更新轻代理并签发独立的硬件锚定 P2P 设备令牌（保留现有 SSH 跳转连接不变，且支持 P2P 加密 UDP + XOR FEC + 无损静态补丁）。\n\n请输入当前云同步账号的登录密码以签发该 Mac 的设备令牌：",
            confirm: false);
        if (string.IsNullOrEmpty(cloudPassword)) return;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                var identity = await _dialogs.RunWithProgressAsync(
                    $"开启 Mac P2P 通道：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）升级轻代理、签发设备令牌并验证协调服上线（约 15–30 秒）…",
                    (_, ct) => _macStream.EnableP2pForVncAsync(row.Profile, ssh, cloudPassword, allowVnc: true, allowSsh: true, credential, ct));
                row.RefreshMacStreamDisplay();
                row.NotifyP2pIdentityChanged();
                await RefreshAsync();
                await RefreshOnlineP2pPeersAsync();
                if (identity.VerifiedOnline)
                {
                    await _dialogs.ShowMessageAsync(
                        "已开启 Mac 跨网 P2P 通道",
                        $"Mac“{identity.HostName}”（设备识别码：{identity.DeviceCode}）已上线并合并归入「托管设备」！\n\n"
                        + "• 双击自动优选：云端解锁且对端在线时走 P2P 加密 UDP（XOR FEC + 无损静态补丁）；\n"
                        + "• 未登录云账号或 P2P 不可达时，自动无感回落至局域网 / SSH 高速隧道，不再拆成两条重复设备。",
                        DialogKind.Info);
                }
                else
                {
                    await _dialogs.ShowMessageAsync(
                        "已下发 Mac P2P 配置（正在上线中）",
                        $"已为 Mac“{identity.HostName}”（设备识别码：{identity.DeviceCode}）升级轻代理并写入 P2P 配置，但 6 秒内尚未收到协调服心跳。\n\n"
                        + "期间双击该「托管设备」会自动走局域网 / SSH 高速隧道；若持续未上线，请在 Mac 查看日志：\n~/Library/Application Support/RemoteFlow/mac-stream.log（含 [MacP2p] 诊断记录）。",
                        DialogKind.Warning);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "为 Mac 开启 P2P 跨网直连失败");
            await _dialogs.ShowMessageAsync("开启 Mac P2P 失败", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task DisableMacP2pForRowAsync(ConnectionItemViewModel? row)
    {
        if (_macStream is null || row is null || row.Profile.Protocol != ProtocolType.Vnc) return;
        var ssh = FindSshProfileForMac(row.Profile);
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync("未找到对应的 SSH 连接", $"未找到指向“{row.Host}”的 SSH 连接。", DialogKind.Warning);
            return;
        }

        var ok = await _dialogs.ConfirmAsync(
            "关闭 Mac P2P 跨网直连",
            $"将清除远程 Mac“{row.Name}”上的 P2P 直连配置并重启轻代理（保留现有 SSH 跳转与局域网高速画面连接）。是否继续？",
            "关闭 P2P",
            isDanger: false);
        if (!ok) return;

        try
        {
            var (proceed, credential) = await ResolveAccelCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                await _dialogs.RunWithProgressAsync(
                    $"关闭 Mac P2P 通道：{row.Name}",
                    $"正在经 SSH（{ssh.Name}）清理远端 Mac 的 P2P 配置并重启轻代理…",
                    async (_, ct) =>
                    {
                        await _macStream.DisableP2pForVncAsync(row.Profile, ssh, credential, ct);
                        return true;
                    });
                row.NotifyP2pIdentityChanged();
                RaiseViewCounts();
                ApplyFilter();
                _ = RefreshOnlineP2pPeersAsync();
                await _dialogs.ShowMessageAsync("已关闭 Mac P2P 通道", "已清除远程 Mac 的 P2P 跨网配置；该 Mac 仍保留在「托管设备」中，继续通过局域网 / SSH 高速隧道连接。", DialogKind.Info);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "关闭 Mac P2P 跨网直连失败");
            await _dialogs.ShowMessageAsync("关闭失败", ex.Message, DialogKind.Error);
        }
    }
}
