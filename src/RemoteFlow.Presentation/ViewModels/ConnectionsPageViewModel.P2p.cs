using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>工作台「在线 P2P 设备」条目的只读展示模型。</summary>
public sealed record P2pOnlinePeerItem(
    Guid DeviceId,
    string DeviceName,
    string Platform,
    IReadOnlyList<string> Capabilities,
    P2pNatType NatType,
    bool HasIpv6)
{
    public string PlatformLabel => Platform.Equals("macos", StringComparison.OrdinalIgnoreCase)
        ? "macOS"
        : Platform.Equals("windows", StringComparison.OrdinalIgnoreCase)
            ? "Windows"
            : Platform;

    public string BadgeText => HasIpv6
        ? "IPv6"
        : NatType == P2pNatType.Symmetric ? "对称 NAT" : "P2P";

    public string CapabilitiesText => Capabilities.Count > 0
        ? string.Join(" / ", Capabilities).ToUpperInvariant()
        : "待开放服务";

    public ProtocolType PreferredProtocol =>
        Capabilities.Contains(P2pServiceWhitelist.Rdp, StringComparer.OrdinalIgnoreCase) ? ProtocolType.Rdp
        : Capabilities.Contains(P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase) ? ProtocolType.Vnc
        : Capabilities.Contains(P2pServiceWhitelist.Vnc, StringComparer.OrdinalIgnoreCase) ? ProtocolType.Vnc
        : ProtocolType.Ssh;

    public DeviceType PreferredDeviceType =>
        Platform.Equals("macos", StringComparison.OrdinalIgnoreCase) ? DeviceType.Mac
        : Platform.Equals("windows", StringComparison.OrdinalIgnoreCase) ? DeviceType.WindowsPc
        : DeviceType.Linux;
}

public sealed partial class ConnectionsPageViewModel
{
    private readonly IP2pService? _p2p;

    public ObservableCollection<P2pOnlinePeerItem> OnlineP2pPeers { get; } = [];

    public bool HasOnlineP2pPeers => OnlineP2pPeers.Count > 0;

    [RelayCommand]
    public async Task RefreshOnlineP2pPeersAsync()
    {
        if (_p2p is null) return;
        try
        {
            var peers = await _p2p.GetOnlinePeersAsync();
            _ui.Post(() =>
            {
                OnlineP2pPeers.Clear();
                foreach (var p in peers)
                {
                    OnlineP2pPeers.Add(new P2pOnlinePeerItem(
                        p.DeviceId, p.DeviceName, p.Platform, p.Capabilities, p.NatType, p.HasIpv6));
                }
                OnPropertyChanged(nameof(HasOnlineP2pPeers));
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "刷新在线 P2P 设备列表跳过或失败");
        }
    }

    [RelayCommand]
    private async Task ConnectP2pPeerAsync(P2pOnlinePeerItem? peer)
    {
        if (peer is null) return;
        // 优先复用工作台里已保存绑定到该 P2P 设备的连接（保留凭据与画质设置）。
        var existing = _allItems.FirstOrDefault(i => i.Profile.Network.P2pTargetDeviceId == peer.DeviceId);
        if (existing is not null)
        {
            await ConnectAsync(existing);
            return;
        }

        var profile = BuildProfileForP2pPeer(peer);
        OpenConnectionRequested?.Invoke(this, profile);
    }

    [RelayCommand]
    private async Task PinP2pPeerAsConnectionAsync(P2pOnlinePeerItem? peer)
    {
        if (peer is null) return;
        if (_allItems.Any(i => i.Profile.Network.P2pTargetDeviceId == peer.DeviceId))
        {
            await _dialogs.ShowMessageAsync("已存在连接", $"工作台中已存在指向 P2P 设备“{peer.DeviceName}”的连接。", DialogKind.Info);
            return;
        }

        var profile = BuildProfileForP2pPeer(peer);
        await _connections.CreateAsync(profile);
        await RefreshAsync();
        await _dialogs.ShowMessageAsync(
            "已保存为连接",
            $"已将 P2P 设备“{peer.DeviceName}”添加到连接工作台（可编辑补充凭据以便一键登录）。",
            DialogKind.Info);
    }

    private static ConnectionProfile BuildProfileForP2pPeer(P2pOnlinePeerItem peer)
    {
        var proto = peer.PreferredProtocol;
        var profile = new ConnectionProfile
        {
            Name = $"{peer.DeviceName} (P2P)",
            Host = "127.0.0.1",
            Port = ConnectionProfile.GetDefaultPort(proto),
            Protocol = proto,
            DeviceType = peer.PreferredDeviceType,
        };
        profile.Network.P2pTargetDeviceId = peer.DeviceId;
        profile.Network.P2pTargetDeviceName = peer.DeviceName;
        return profile;
    }
}
