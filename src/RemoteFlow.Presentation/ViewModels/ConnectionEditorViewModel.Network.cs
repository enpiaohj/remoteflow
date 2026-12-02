using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>连接编辑器中的跳转主机、网络唤醒与 RD 网关设置。</summary>
public sealed partial class ConnectionEditorViewModel
{
    private Func<string, Task<string?>>? _resolveMac;

    /// <summary>调用方是否提供了可选的跳转主机清单；没提供时（该平台不支持设置）原样保留已有设置。</summary>
    private bool _canEditJump;

    public IReadOnlyList<JumpOption> JumpOptions { get; private set; } = [];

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
        return true;
    }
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
