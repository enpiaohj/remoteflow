using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>新建 / 编辑反向隧道。</summary>
public sealed partial class TunnelEditorViewModel : ObservableObject
{
    private readonly TunnelDefinition _tunnel;

    /// <summary>常见服务的快捷添加项。</summary>
    public static IReadOnlyList<TunnelServicePreset> Presets { get; } =
    [
        new("远程桌面", 3389),
        new("SSH", 22),
        new("VNC", 5900),
        new("HTTPS", 443),
        new("自定义", 0),
    ];

    public TunnelEditorViewModel(TunnelDefinition? existing, IReadOnlyList<ConnectionProfile> connections)
    {
        _tunnel = existing?.Clone() ?? new TunnelDefinition();
        Title = existing is null ? "新建反向隧道" : "编辑反向隧道";

        // 隧道服务直接连中转服务器，用不上跳转设置，因此只列直接连接的 SSH 连接。
        RelayOptions = connections
            .Where(c => c.Protocol == ProtocolType.Ssh && c.Network.JumpConnectionId is null && !c.Vmware.Enabled)
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new TunnelRelayOption(c.Id, c.Name, $"{c.Host}:{c.Port}"))
            .ToList();
        SelectedRelay = RelayOptions.FirstOrDefault(o => o.Id == _tunnel.RelayConnectionId);

        Name = _tunnel.Name;
        foreach (var forward in _tunnel.Forwards)
        {
            Forwards.Add(new TunnelForwardRow(forward));
        }
    }

    public string Title { get; }

    public IReadOnlyList<TunnelRelayOption> RelayOptions { get; }

    public bool HasNoRelayOptions => RelayOptions.Count == 0;

    public ObservableCollection<TunnelForwardRow> Forwards { get; } = [];

    public bool HasNoForwards => Forwards.Count == 0;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private TunnelRelayOption? _selectedRelay;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationMessage))]
    private string _validationMessage = string.Empty;

    public bool HasValidationMessage => ValidationMessage.Length > 0;

    [RelayCommand]
    private void AddForward(TunnelServicePreset? preset)
    {
        var targetPort = preset?.Port ?? 0;
        Forwards.Add(new TunnelForwardRow(new TunnelForward
        {
            TargetPort = targetPort,
            ListenPort = SuggestListenPort(targetPort),
        }));
        OnPropertyChanged(nameof(HasNoForwards));
    }

    [RelayCommand]
    private void RemoveForward(TunnelForwardRow? row)
    {
        if (row is not null && Forwards.Remove(row))
        {
            OnPropertyChanged(nameof(HasNoForwards));
        }
    }

    /// <summary>中转端口建议值：10000 加内网端口（便于对应），已用过就顺延。</summary>
    internal int SuggestListenPort(int targetPort)
    {
        var used = Forwards.Select(f => f.ParsedListenPort).ToHashSet();
        var candidate = targetPort is > 0 and <= 55535 ? targetPort + 10000 : 20000;
        while (used.Contains(candidate))
        {
            candidate++;
        }

        return candidate;
    }

    /// <summary>校验并生成结果。失败时返回 null 并设置 <see cref="ValidationMessage"/>。</summary>
    public TunnelDefinition? Build()
    {
        var result = _tunnel.Clone();
        result.Name = Name.Trim();
        result.RelayConnectionId = SelectedRelay?.Id ?? Guid.Empty;
        result.Forwards = Forwards.Select(row => row.ToForward()).ToList();
        ValidationMessage = TunnelValidation.Validate(result) ?? string.Empty;
        return ValidationMessage.Length == 0 ? result : null;
    }
}

/// <summary>编辑器里的一行服务。端口用文本绑定，便于边输入边保留内容。</summary>
public sealed partial class TunnelForwardRow : ObservableObject
{
    public TunnelForwardRow(TunnelForward forward)
    {
        Description = forward.Description;
        TargetHost = forward.TargetHost;
        TargetPortText = forward.TargetPort > 0 ? forward.TargetPort.ToString() : string.Empty;
        ListenPortText = forward.ListenPort > 0 ? forward.ListenPort.ToString() : string.Empty;
    }

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _targetHost = string.Empty;

    [ObservableProperty]
    private string _targetPortText = string.Empty;

    [ObservableProperty]
    private string _listenPortText = string.Empty;

    public int ParsedListenPort => Parse(ListenPortText);

    private static int Parse(string text) => int.TryParse(text.Trim(), out var value) ? value : 0;

    public TunnelForward ToForward() => new()
    {
        Description = Description.Trim(),
        TargetHost = TargetHost.Trim(),
        TargetPort = Parse(TargetPortText),
        ListenPort = ParsedListenPort,
    };
}

public sealed record TunnelRelayOption(Guid Id, string Name, string? Hint = null)
{
    public override string ToString() => Name;
}

public sealed record TunnelServicePreset(string Label, int Port)
{
    public override string ToString() => Label;
}
