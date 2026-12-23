using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.P2p;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

public sealed partial class SettingsPageViewModel
{
    private readonly IP2pService? _p2p;

    public bool IsP2pAvailable => _p2p is not null;

    [ObservableProperty]
    private bool _p2pHostModeEnabled;

    [ObservableProperty]
    private bool _p2pAllowRdp = true;

    [ObservableProperty]
    private bool _p2pAllowSsh;

    [ObservableProperty]
    private bool _p2pAllowVnc;

    [ObservableProperty]
    private bool _p2pAllowMacStream = true;

    [ObservableProperty]
    private string _p2pCustomStunServers = string.Empty;

    [ObservableProperty]
    private string _p2pHostStatusText = "未开启被控模式";

    [ObservableProperty]
    private string _p2pHostStatusBrushKey = "Status.Idle";

    [ObservableProperty]
    private string _p2pNatDiagnosticText = "单击“检测本机 NAT 类型”查看当前网络的 IPv6 与 P2P 直连能力。";

    [ObservableProperty]
    private bool _p2pRelayEnabled;

    [ObservableProperty]
    private string _p2pRelayHost = string.Empty;

    [ObservableProperty]
    private int _p2pRelayPort = 15910;

    [ObservableProperty]
    private string _p2pRelaySecretInput = string.Empty;

    [ObservableProperty]
    private string _p2pRelayStatusText = "未配置自有中继（仅在双对称 NAT 等极端网络下需要）。";

    [ObservableProperty]
    private SshDeployTargetItem? _selectedP2pRelaySshTarget;

    [ObservableProperty]
    private bool _isP2pBusy;

    private void InitializeP2p()
    {
        var prevLoading = _isLoading;
        _isLoading = true;
        try
        {
            var p = _settings.P2p ?? new P2pSettings();
            P2pHostModeEnabled = p.HostModeEnabled;
            P2pAllowRdp = p.AllowRdp;
            P2pAllowSsh = p.AllowSsh;
            P2pAllowVnc = p.AllowVnc;
            P2pAllowMacStream = p.AllowMacStream;
            P2pCustomStunServers = p.CustomStunServers ?? string.Empty;

            var r = p.Relay ?? new P2pRelayConfig();
            P2pRelayEnabled = r.Enabled;
            P2pRelayHost = r.Host ?? string.Empty;
            P2pRelayPort = r.Port is >= 1 and <= 65535 ? r.Port : 15910;
        }
        finally
        {
            _isLoading = prevLoading;
        }

        if (_p2p is not null)
        {
            _p2p.StatusChanged += (_, _) => DispatchP2pStatusRefresh();
            RefreshP2pStatusDisplay();
            _ = RefreshP2pRelayStatusAsync();
        }
    }

    private void DispatchP2pStatusRefresh()
    {
        if (_uiDispatcher is not null)
            _uiDispatcher.Post(RefreshP2pStatusDisplay);
        else
            RefreshP2pStatusDisplay();
    }

    private void RefreshP2pStatusDisplay()
    {
        if (_p2p is null) return;
        P2pHostStatusText = _p2p.HostStatusSummary;
        P2pHostStatusBrushKey = _p2p.IsHostModeRunning
            ? (_p2p.HostStatusSummary.Contains("已上线") ? "Status.Success" : "Status.Warning")
            : "Status.Idle";
    }

    private async Task RefreshP2pRelayStatusAsync()
    {
        if (_p2p is null) return;
        var hasSecret = await _p2p.HasRelaySecretAsync();
        var r = _settings.P2p.Relay;
        P2pRelayStatusText = r.IsConfigured && hasSecret
            ? $"已配置自有中继：{r.Host}:{r.Port}（共享密钥已加密保存，仅在直连失败时回落）"
            : r.Enabled && !hasSecret
                ? "已填写中继地址，但尚未保存共享密钥。"
                : "未配置自有中继（仅在双对称 NAT 等极端网络下需要）。";
    }

    partial void OnP2pHostModeEnabledChanged(bool value) => PersistAndSyncP2pHost();
    partial void OnP2pAllowRdpChanged(bool value) => PersistAndSyncP2pHost();
    partial void OnP2pAllowSshChanged(bool value) => PersistAndSyncP2pHost();
    partial void OnP2pAllowVncChanged(bool value) => PersistAndSyncP2pHost();
    partial void OnP2pAllowMacStreamChanged(bool value) => PersistAndSyncP2pHost();
    partial void OnP2pCustomStunServersChanged(string value) => PersistAndSyncP2pHost();

    private void PersistAndSyncP2pHost()
    {
        if (_isLoading) return;
        _settings.P2p.HostModeEnabled = P2pHostModeEnabled;
        _settings.P2p.AllowRdp = P2pAllowRdp;
        _settings.P2p.AllowSsh = P2pAllowSsh;
        _settings.P2p.AllowVnc = P2pAllowVnc;
        _settings.P2p.AllowMacStream = P2pAllowMacStream;
        _settings.P2p.CustomStunServers = (P2pCustomStunServers ?? string.Empty).Trim();
        Save();
        if (_p2p is not null)
            _ = _p2p.SyncHostModeAsync();
    }

    [RelayCommand]
    private async Task ProbeP2pNatAsync()
    {
        if (_p2p is null || IsP2pBusy) return;
        IsP2pBusy = true;
        P2pNatDiagnosticText = "正在通过双路 STUN 与网卡探测 NAT 类型和 IPv6…";
        try
        {
            var (stun, hasIpv6) = await _p2p.ProbeLocalNetworkAsync();
            var natDesc = P2pCoordinatorService.DescribeNat(stun.NatType);
            var mapped = !string.IsNullOrWhiteSpace(stun.MappedAddress) ? $"{stun.MappedAddress}:{stun.MappedPort}" : "未获取到外网映射";
            var ipv6Text = hasIpv6 ? "已具备公网 IPv6（直连成功率极高）" : "未检测到公网 IPv6";
            var strideText = stun.PortStride is > 0 or < 0 ? $" · 端口步长 {stun.PortStride:+0;-0}" : string.Empty;
            P2pNatDiagnosticText = $"{natDesc}{strideText} · 外网映射 {mapped} · {ipv6Text}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "P2P NAT 探测失败");
            P2pNatDiagnosticText = $"探测失败：{ex.Message}";
        }
        finally
        {
            IsP2pBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveP2pRelayAsync()
    {
        if (_p2p is null || IsP2pBusy) return;
        IsP2pBusy = true;
        try
        {
            await _p2p.SaveManualRelayAsync(P2pRelayEnabled, P2pRelayHost, P2pRelayPort, P2pRelaySecretInput);
            P2pRelaySecretInput = string.Empty; // 安全红线：保存后立即清空 ViewModel 内存中的明文密钥。
            await RefreshP2pRelayStatusAsync();
            await _dialogs.ShowMessageAsync("已保存", "P2P 自有中继配置已保存（密钥已加密存入本机保险库并同步至云端）。", DialogKind.Info);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("保存失败", ex.Message, DialogKind.Warning);
        }
        finally
        {
            IsP2pBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeployP2pRelayViaSshAsync()
    {
        if (_p2p is null || IsP2pBusy) return;
        var ssh = SelectedP2pRelaySshTarget?.Profile ?? SelectedSshTarget?.Profile;
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync("请选择 Linux SSH 服务器", "请先在下拉列表中选择一台可用于部署自有中继的 Linux SSH 服务器。", DialogKind.Info);
            return;
        }

        var port = P2pRelayPort is >= 1024 and <= 65535 ? P2pRelayPort : 15910;
        IsP2pBusy = true;
        try
        {
            var (proceed, credential) = await ResolveRelaySshCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                await _p2p.DeployRelayViaSshAsync(ssh, port, credential);
                P2pRelayEnabled = _settings.P2p.Relay.Enabled;
                P2pRelayHost = _settings.P2p.Relay.Host;
                P2pRelayPort = _settings.P2p.Relay.Port;
                P2pRelaySecretInput = string.Empty;
                await RefreshP2pRelayStatusAsync();
                await _dialogs.ShowMessageAsync(
                    "自有中继部署完成",
                    $"已在 {P2pRelayHost} 部署加密 UDP 中继（UDP {P2pRelayPort}）。\n中继仅盲转发密文、零明文可见，配置与密钥已端到端同步至你的其他设备。",
                    DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "一键部署 P2P 自有中继失败");
            await _dialogs.ShowMessageAsync("部署失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsP2pBusy = false;
        }
    }

    [RelayCommand]
    private async Task UninstallP2pRelayViaSshAsync()
    {
        if (_p2p is null || IsP2pBusy) return;
        var ssh = SelectedP2pRelaySshTarget?.Profile ?? SelectedSshTarget?.Profile;
        if (ssh is null)
        {
            await _dialogs.ShowMessageAsync("请选择 Linux SSH 服务器", "请先选择部署了中继服务的 Linux SSH 服务器。", DialogKind.Info);
            return;
        }

        var ok = await _dialogs.ConfirmAsync(
            "卸载 P2P 自有中继",
            $"将停止并移除 {ssh.Host} 上的 remoteflow-p2p-relay 服务并清理本地及云端中继配置。是否继续？",
            "卸载",
            isDanger: true);
        if (!ok) return;

        IsP2pBusy = true;
        try
        {
            var (proceed, credential) = await ResolveRelaySshCredentialAsync(ssh);
            if (!proceed) return;
            using (credential)
            {
                await _p2p.UninstallRelayViaSshAsync(ssh, credential);
                P2pRelayEnabled = false;
                P2pRelayHost = string.Empty;
                P2pRelayPort = 15910;
                P2pRelaySecretInput = string.Empty;
                await RefreshP2pRelayStatusAsync();
                await _dialogs.ShowMessageAsync("已卸载", "P2P 自有中继服务与本地密钥已清理。", DialogKind.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "卸载 P2P 自有中继失败");
            await _dialogs.ShowMessageAsync("卸载失败", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsP2pBusy = false;
        }
    }

    private async Task<(bool Proceed, RemoteFlow.Core.Models.ResolvedCredential? Credential)> ResolveRelaySshCredentialAsync(
        RemoteFlow.Core.Models.ConnectionProfile ssh)
    {
        if (ssh.CredentialId is not null) return (true, null);
        if (PromptSshCredentialAsync is null)
        {
            await _dialogs.ShowMessageAsync("缺少 SSH 凭据", $"请先为“{ssh.Name}”关联已保存的 SSH 凭据。", DialogKind.Warning);
            return (false, null);
        }
        return await PromptSshCredentialAsync(ssh);
    }
}
