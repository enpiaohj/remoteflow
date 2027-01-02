using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>连接编辑器中的跳转主机、网络唤醒与 RD 网关设置。</summary>
public sealed partial class ConnectionEditorViewModel
{
    private Func<string, Task<string?>>? _resolveMac;

    /// <summary>调用方是否提供了可选的跳转主机清单；没提供时（该平台不支持设置）原样保留已有设置。</summary>
    private bool _canEditJump;

    public IReadOnlyList<JumpOption> JumpOptions { get; private set; } = [];

    /// <summary>VNC 连接的「Mac 高速画面」关联 SSH 主机选项（包含已配置跳转主机的 SSH 连接）。</summary>
    public IReadOnlyList<JumpOption> MacSshOptions { get; private set; } = [];

    public IReadOnlyList<MacStreamQualityOption> MacStreamQualityOptions { get; } =
    [
        new(MacStreamQuality.Smooth, "流畅"),
        new(MacStreamQuality.Balanced, "均衡"),
        new(MacStreamQuality.Retina, "超清")
    ];

    [ObservableProperty]
    private JumpOption? _selectedMacSsh;

    [ObservableProperty]
    private MacStreamQualityOption? _selectedMacStreamQuality;

    [ObservableProperty]
    private string _macStreamPort = "15900";

    public bool IsMacStreamDeployed => _profile.Vnc.MacStream.IsDeployed;

    public IReadOnlyList<GatewayUsageOption> GatewayUsageOptions { get; } =
    [
        new(RdGatewayUsage.None, "不使用 RD 网关"),
        new(RdGatewayUsage.Always, "始终使用 RD 网关"),
        new(RdGatewayUsage.BypassLocal, "本地地址直接连接，其他使用 RD 网关")
    ];

    public IReadOnlyList<CredentialOption> GatewayCredentialOptions { get; private set; } = [];

    /// <summary>编辑器当前显示的页签。</summary>
    [ObservableProperty]
    private ConnectionEditorSection _selectedSection = ConnectionEditorSection.General;

    /// <summary>“网络”页签里是否设置了跳转主机或 RD 网关（页签上显示圆点）。</summary>
    public bool HasNetworkSettings => SelectedJump is { Id: not null } || (IsRdp && UsesRdGateway);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNetworkSettings))]
    private JumpOption? _selectedJump;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesRdGateway))]
    [NotifyPropertyChangedFor(nameof(HasNetworkSettings))]
    private GatewayUsageOption? _selectedGatewayUsage;

    [ObservableProperty]
    private CredentialOption? _selectedGatewayCredential;

    [ObservableProperty]
    private string _gatewayHost = string.Empty;

    [ObservableProperty]
    private string _macAddress = string.Empty;

    [ObservableProperty]
    private string _macStatus = string.Empty;

    public bool UsesRdGateway => SelectedGatewayUsage?.Value is { } usage && usage != RdGatewayUsage.None;

    public bool CanReadMac => _resolveMac is not null;

    public bool CanEditJump => _canEditJump;

    private void InitializeNetwork(
        IReadOnlyList<Credential> credentials,
        IReadOnlyList<ConnectionProfile>? jumpCandidates,
        Func<string, Task<string?>>? resolveMac)
    {
        _resolveMac = resolveMac;
        _canEditJump = jumpCandidates is not null;

        var options = new List<JumpOption> { new(null, "无", true, "直接连接目标，不经跳转主机") };
        options.AddRange((jumpCandidates ?? [])
            .Where(c => c.Protocol == ProtocolType.Ssh && c.Id != _profile.Id
                        && c.Network.JumpConnectionId is null && !c.Vmware.Enabled)
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new JumpOption(c.Id, c.Name, true, c.Host)));

        var current = _profile.Network.JumpConnectionId;
        var selected = options.FirstOrDefault(o => o.Id == current);
        if (selected is null)
        {
            // 原来的跳转主机已删除或不再可用：保留引用并标出来，避免保存时无声地变成直接连接。
            selected = new JumpOption(current, "原跳转主机已不可用", false, "请重新选择跳转主机");
            options.Add(selected);
        }

        JumpOptions = options;
        SelectedJump = selected;

        // Mac 高速画面关联 SSH：提供「无（不关联）」「自动匹配」与可用 SSH 连接（排除 Windows 主机，优先显示 macOS 连接）。
        var macSshList = new List<JumpOption>
        {
            new(Core.MacStream.MacStreamOptions.UnlinkedSshId, "无", true, "不长期关联 SSH 连接（仅部署/更新轻代理时按需选择或使用脱机脚本）"),
            new(null, "自动匹配", true, "按当前 VNC 主机地址自动匹配同主机 SSH 连接"),
        };
        var currentMacSsh = _profile.Vnc.MacStream.LinkedSshProfileId;
        macSshList.AddRange((jumpCandidates ?? [])
            .Where(c => c.Protocol == ProtocolType.Ssh
                        && c.Id != _profile.Id
                        && !c.Vmware.Enabled
                        && (c.DeviceType is not (DeviceType.WindowsPc or DeviceType.WindowsServer) || c.Id == currentMacSsh))
            .OrderByDescending(c => c.DeviceType == DeviceType.Mac)
            .ThenByDescending(c => c.Name.Contains("mac", StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c =>
            {
                var isWin = c.DeviceType is DeviceType.WindowsPc or DeviceType.WindowsServer;
                var label = isWin
                    ? $"{c.Name}（{c.Host}:{c.Port} · 不支持 Windows 主机）"
                    : $"{c.Name}（{c.Host}:{c.Port}）";
                return new JumpOption(c.Id, label, !isWin, c.Host);
            }));
        var selectedMacSsh = macSshList.FirstOrDefault(o => o.Id == currentMacSsh);
        if (selectedMacSsh is null && currentMacSsh is not null && currentMacSsh != Core.MacStream.MacStreamOptions.UnlinkedSshId)
        {
            selectedMacSsh = new JumpOption(currentMacSsh, "原关联 SSH 已删除（请重新选择）", false, "原关联的 SSH 连接已不存在");
            macSshList.Add(selectedMacSsh);
        }
        MacSshOptions = macSshList;
        SelectedMacSsh = selectedMacSsh ?? macSshList[1];
        SelectedMacStreamQuality = MacStreamQualityOptions.FirstOrDefault(o => o.Value == _profile.Vnc.MacStream.Quality)
                                   ?? MacStreamQualityOptions[1];
        MacStreamPort = (_profile.Vnc.MacStream.StreamPort is >= 1024 and <= 65535 ? _profile.Vnc.MacStream.StreamPort : 15900)
            .ToString(CultureInfo.InvariantCulture);

        var gateway = new List<CredentialOption> { new(null, "与远程计算机使用相同的凭据") };
        gateway.AddRange(credentials
            .Where(c => c.Type is CredentialType.WindowsDomain or CredentialType.LocalPassword)
            .Select(c => new CredentialOption(c.Id, c.Name)));
        GatewayCredentialOptions = gateway;
        SelectedGatewayCredential = gateway.FirstOrDefault(o => o.Id == _profile.Rdp.GatewayCredentialId) ?? gateway[0];
        SelectedGatewayUsage = GatewayUsageOptions.First(o => o.Value == _profile.Rdp.GatewayUsage);
        GatewayHost = _profile.Rdp.GatewayHost;
        MacAddress = _profile.Network.MacAddress;
    }

    [RelayCommand]
    private async Task ReadMacAsync()
    {
        if (_resolveMac is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            MacStatus = "请先填写主机地址。";
            return;
        }

        MacStatus = "正在读取…";
        var mac = await _resolveMac(Host);
        if (mac is null)
        {
            MacStatus = "未能读取。目标计算机须处于开机状态，并与本机位于同一子网。";
            return;
        }

        MacAddress = mac;
        MacStatus = "已从网络读取。";
    }

    /// <summary>校验并写回网络设置。失败时设置 <see cref="ValidationMessage"/> 并返回 false。</summary>
    private bool TryApplyNetwork()
    {
        var mac = string.Empty;
        if (!string.IsNullOrWhiteSpace(MacAddress) && !WakeOnLan.TryNormalizeMac(MacAddress, out mac))
        {
            SelectedSection = ConnectionEditorSection.Network;
            ValidationMessage = "物理地址格式不正确，应为 12 位十六进制数，例如 3C:52:82:1A:2B:3C。";
            return false;
        }

        if (_canEditJump && SelectedJump is { IsAvailable: false })
        {
            SelectedSection = ConnectionEditorSection.Network;
            ValidationMessage = "原跳转主机已不可用，请重新选择。";
            return false;
        }

        var usesGateway = IsRdp && UsesRdGateway;
        if (usesGateway && string.IsNullOrWhiteSpace(GatewayHost))
        {
            SelectedSection = ConnectionEditorSection.Network;
            ValidationMessage = "请填写 RD 网关服务器地址。";
            return false;
        }

        if (usesGateway && SelectedJump?.Id is not null)
        {
            SelectedSection = ConnectionEditorSection.Network;
            ValidationMessage = "不能同时使用 RD 网关和 SSH 跳转主机，请只保留一种。";
            return false;
        }

        _profile.Network.MacAddress = mac;
        _profile.Network.JumpConnectionId = SelectedJump?.Id;
        _profile.Rdp.GatewayUsage = SelectedGatewayUsage?.Value ?? RdGatewayUsage.None;
        _profile.Rdp.GatewayHost = GatewayHost.Trim();
        _profile.Rdp.GatewayCredentialId = SelectedGatewayCredential?.Id;

        if (IsVnc)
        {
            if (!int.TryParse(MacStreamPort?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var msPort)
                || msPort is < 1024 or > 65535)
            {
                SelectedSection = ConnectionEditorSection.Advanced;
                ValidationMessage = "Mac 高速画面传输端口必须在 1024–65535 之间。";
                return false;
            }
            _profile.Vnc.MacStream.StreamPort = msPort;
            _profile.Vnc.MacStream.Quality = SelectedMacStreamQuality?.Value ?? MacStreamQuality.Balanced;
            if (_canEditJump)
            {
                _profile.Vnc.MacStream.LinkedSshProfileId = SelectedMacSsh is { IsAvailable: true } ? SelectedMacSsh.Id : null;
            }
        }
        return true;
    }
}

public sealed record MacStreamQualityOption(MacStreamQuality Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>连接编辑器的页签。</summary>
public enum ConnectionEditorSection
{
    General,
    Network,
    Display,
    Resources,
    Advanced
}

/// <summary>跳转主机下拉项。</summary>
public sealed record JumpOption(Guid? Id, string Name, bool IsAvailable, string? Hint = null)
{
    public override string ToString() => Name;
}

public sealed record GatewayUsageOption(RdGatewayUsage Value, string Label)
{
    public override string ToString() => Label;
}
