using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Tunnels;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>“反向隧道”页：管理装在本机上的隧道服务。</summary>
public sealed partial class TunnelsPageViewModel(
    ITunnelStore store,
    TunnelDeploymentService deployment,
    IConnectionRepository connections,
    IDialogService dialogs,
    ITunnelDialogService tunnelDialogs,
    ILogger<TunnelsPageViewModel> logger) : ObservableObject
{
    public ObservableCollection<TunnelItemViewModel> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    /// <summary>本机不具备条件时的说明（例如没有 OpenSSH 客户端）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnavailableReason))]
    private string _unavailableReason = string.Empty;

    public bool HasUnavailableReason => UnavailableReason.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    [ObservableProperty]
    private string _busyText = string.Empty;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        UnavailableReason = deployment.CheckAvailability() ?? string.Empty;
        var tunnels = await store.GetAllAsync(ct);
        var profiles = (await connections.GetAllAsync(ct)).ToDictionary(c => c.Id);
        Items.Clear();
        foreach (var tunnel in tunnels.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Items.Add(new TunnelItemViewModel(tunnel, profiles.GetValueOrDefault(tunnel.RelayConnectionId)));
        }

        OnPropertyChanged(nameof(IsEmpty));
        await RefreshLocalStatusAsync(ct);
    }

    /// <summary>只查本机服务状态，不登录中转服务器。</summary>
    private async Task RefreshLocalStatusAsync(CancellationToken ct)
    {
        foreach (var item in Items.ToList())
        {
            if (item.Tunnel.InstalledAt is null)
            {
                continue;
            }

            try
            {
                item.ApplyLocal(await deployment.GetLocalStatusAsync(item.Tunnel, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "查询隧道服务状态失败 {ShortId}", item.Tunnel.ShortId);
            }
        }
    }

    [RelayCommand]
    private async Task NewAsync() => await EditCoreAsync(null);

    [RelayCommand]
    private async Task EditAsync(TunnelItemViewModel? item)
    {
        if (item is not null)
        {
            await EditCoreAsync(item.Tunnel);
        }
    }

    private async Task EditCoreAsync(TunnelDefinition? existing)
    {
        if (IsBusy)
        {
            return;
        }

        var editor = new TunnelEditorViewModel(existing, await connections.GetAllAsync());
        if (await tunnelDialogs.EditTunnelAsync(editor) is { } result)
        {
            await store.SaveAsync(result);
            await LoadAsync();
        }
    }

    [RelayCommand]
    private Task InstallAsync(TunnelItemViewModel? item)
        => RunAsync(item, "正在安装…", (tunnel, progress, ct) => deployment.InstallAsync(tunnel, progress, ct));

    [RelayCommand]
    private async Task UninstallAsync(TunnelItemViewModel? item)
    {
        if (item is null || !await dialogs.ConfirmAsync(
                "卸载隧道服务",
                $"卸载后“{item.Name}”发布的服务将无法再从外部访问。\n\n将删除本机服务和中转服务器上的授权，隧道设置保留。",
                "卸载", isDanger: true))
        {
            return;
        }

        await RunAsync(item, "正在卸载…", (tunnel, progress, ct) => deployment.UninstallAsync(tunnel, progress, ct));
    }

    [RelayCommand]
    private Task StartAsync(TunnelItemViewModel? item)
        => RunAsync(item, "正在启动，请在管理员确认框中选择“是”…",
            (tunnel, _, ct) => deployment.SetRunningAsync(tunnel, true, ct), showSuccess: false);

    [RelayCommand]
    private Task StopAsync(TunnelItemViewModel? item)
        => RunAsync(item, "正在停止，请在管理员确认框中选择“是”…",
            (tunnel, _, ct) => deployment.SetRunningAsync(tunnel, false, ct), showSuccess: false);

    /// <summary>登录中转服务器核对端口是否真的在监听。</summary>
    [RelayCommand]
    private async Task CheckAsync(TunnelItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyText = "正在检查中转服务器…";
        try
        {
            var status = await deployment.GetStatusAsync(item.Tunnel, CancellationToken.None);
            item.ApplyLocal(status.Local);
            await dialogs.ShowMessageAsync(
                "隧道状态", DescribeStatus(item.Tunnel, status),
                status.ListeningPorts?.Count == item.Tunnel.Forwards.Count ? DialogKind.Info : DialogKind.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "检查隧道状态失败 {ShortId}", item.Tunnel.ShortId);
            await dialogs.ShowMessageAsync("无法检查状态", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal static string DescribeStatus(TunnelDefinition tunnel, TunnelStatus status)
    {
        var lines = new List<string> { $"本机服务：{TunnelItemViewModel.Describe(status.Local.State)}" };
        if (status.ListeningPorts is { } listening)
        {
            lines.Add("中转服务器：");
            lines.AddRange(tunnel.Forwards.Select(f =>
                $"  127.0.0.1:{f.ListenPort} → {f.TargetHost}:{f.TargetPort}　{(listening.Contains(f.ListenPort) ? "监听中" : "未监听")}"));
        }
        else
        {
            lines.Add($"无法检查中转服务器：{status.RelayError}");
        }

        if (status.ListeningPorts?.Count != tunnel.Forwards.Count && !string.IsNullOrWhiteSpace(status.Local.RecentLog))
        {
            lines.Add(string.Empty);
            lines.Add("服务日志：");
            lines.Add(status.Local.RecentLog);
        }

        return string.Join('\n', lines);
    }

    private async Task RunAsync(
        TunnelItemViewModel? item, string text,
        Func<TunnelDefinition, IProgress<string>, CancellationToken, Task<TunnelOperationResult>> operation,
        bool showSuccess = true)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyText = text;
        try
        {
            var result = await operation(
                item.Tunnel, new Progress<string>(message => BusyText = message), CancellationToken.None);
            if (!result.Cancelled && (showSuccess || !result.Succeeded))
            {
                await dialogs.ShowMessageAsync(
                    result.Succeeded ? "完成" : "未能完成", result.Message,
                    result.Succeeded ? DialogKind.Info : DialogKind.Error);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "隧道操作失败 {ShortId}", item.Tunnel.ShortId);
            await dialogs.ShowMessageAsync("未能完成", ex.Message, DialogKind.Error);
        }
        finally
        {
            IsBusy = false;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(TunnelItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        if (item.Tunnel.InstalledAt is not null)
        {
            // 删掉记录后就没有界面能卸载这个服务了。
            await dialogs.ShowMessageAsync("请先卸载", "这条隧道的服务还装在本机。请先卸载服务，再删除隧道。", DialogKind.Warning);
            return;
        }

        if (!await dialogs.ConfirmAsync("删除隧道", $"删除“{item.Name}”的设置吗？", "删除", isDanger: true))
        {
            return;
        }

        await store.DeleteAsync(item.Tunnel.Id);
        await LoadAsync();
    }

    /// <summary>
    /// 为发布的服务建立访问连接：主机是中转服务器上的回环地址，跳转主机是中转服务器。
    /// 在外部计算机上使用（经云同步或导入带过去）。
    /// </summary>
    [RelayCommand]
    private async Task CreateAccessConnectionsAsync(TunnelItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        var tunnel = item.Tunnel;
        var existing = await connections.GetAllAsync();
        if (existing.All(c => c.Id != tunnel.RelayConnectionId))
        {
            await dialogs.ShowMessageAsync("无法创建", "作为中转服务器的连接已不存在。", DialogKind.Error);
            return;
        }

        var (created, skipped) = BuildAccessConnections(tunnel, existing);
        foreach (var profile in created)
        {
            await connections.AddAsync(profile);
        }

        var lines = new List<string>
        {
            created.Count > 0
                ? $"已创建 {created.Count} 个连接：{string.Join("、", created.Select(c => c.Name))}。请在连接中指定登录目标计算机的凭据。"
                : "没有需要新建的连接。",
        };
        lines.AddRange(skipped);
        if (created.Count > 0)
        {
            lines.Add("这些连接用于在外部计算机上访问：开启云同步，或导出后在那台计算机上导入。");
        }

        await dialogs.ShowMessageAsync("访问连接", string.Join("\n\n", lines));
    }

    internal static (IReadOnlyList<ConnectionProfile> Created, IReadOnlyList<string> Skipped) BuildAccessConnections(
        TunnelDefinition tunnel, IReadOnlyList<ConnectionProfile> existing)
    {
        var created = new List<ConnectionProfile>();
        var skipped = new List<string>();
        foreach (var forward in tunnel.Forwards)
        {
            var label = string.IsNullOrWhiteSpace(forward.Description)
                ? $"{forward.TargetHost}:{forward.TargetPort}"
                : forward.Description.Trim();
            ProtocolType? protocol = forward.TargetPort switch
            {
                3389 => ProtocolType.Rdp,
                22 => ProtocolType.Ssh,
                >= 5900 and <= 5909 => ProtocolType.Vnc,
                _ => null,
            };
            if (protocol is not { } known)
            {
                skipped.Add($"“{label}”不是远程桌面、SSH 或 VNC 的默认端口，未创建。需要时请手工新建连接。");
                continue;
            }

            if (existing.Any(c => c.Network.JumpConnectionId == tunnel.RelayConnectionId
                                  && c.Port == forward.ListenPort && c.Host == "127.0.0.1"))
            {
                skipped.Add($"“{label}”已有对应的连接。");
                continue;
            }

            var profile = new ConnectionProfile
            {
                Name = label,
                Protocol = known,
                Host = "127.0.0.1",
                Port = forward.ListenPort,
                Notes = $"经反向隧道“{tunnel.Name}”访问 {forward.TargetHost}:{forward.TargetPort}。",
            };
            profile.Network.JumpConnectionId = tunnel.RelayConnectionId;
            created.Add(profile);
        }

        return (created, skipped);
    }
}

/// <summary>隧道列表中的一项。</summary>
public sealed partial class TunnelItemViewModel(TunnelDefinition tunnel, ConnectionProfile? relay) : ObservableObject
{
    public TunnelDefinition Tunnel => tunnel;

    public string Name => tunnel.Name;

    public string RelayText => relay is null ? "中转服务器连接已不存在" : $"{relay.Name}（{relay.Host}:{relay.Port}）";

    public IReadOnlyList<string> ForwardTexts => tunnel.Forwards.Select(f =>
        $"127.0.0.1:{f.ListenPort}  →  {f.TargetHost}:{f.TargetPort}"
        + (string.IsNullOrWhiteSpace(f.Description) ? string.Empty : $"　{f.Description}")).ToList();

    public bool IsInstalled => tunnel.InstalledAt is not null;

    public bool IsNotInstalled => !IsInstalled;

    /// <summary>安装之后又改过设置：服务仍按旧设置运行。</summary>
    public bool NeedsReinstall => IsInstalled && tunnel.InstalledFingerprint != tunnel.ComputeFingerprint();

    public string InstallButtonText => IsInstalled ? "重新安装" : "安装服务";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(StateBrushKey), nameof(CanStart), nameof(CanStop))]
    private LocalTunnelState _state = tunnel.InstalledAt is null ? LocalTunnelState.NotInstalled : LocalTunnelState.Unknown;

    public string StateText => Describe(State);

    public string StateBrushKey => State switch
    {
        LocalTunnelState.Running => "Status.Success",
        LocalTunnelState.Waiting => "Status.Warning",
        _ => "Status.Idle",
    };

    public bool CanStart => IsInstalled && State == LocalTunnelState.Stopped;

    public bool CanStop => IsInstalled && State is LocalTunnelState.Running or LocalTunnelState.Waiting;

    public void ApplyLocal(LocalTunnelStatus status) => State = status.State;

    // “运行中”只说明本机进程在跑，端口是否真的通要用“检查状态”到服务器上核对。
    public static string Describe(LocalTunnelState state) => state switch
    {
        LocalTunnelState.NotInstalled => "未安装",
        LocalTunnelState.Running => "正在运行",
        LocalTunnelState.Waiting => "等待重试",
        LocalTunnelState.Stopped => "已停止",
        _ => "状态未知",
    };
}
