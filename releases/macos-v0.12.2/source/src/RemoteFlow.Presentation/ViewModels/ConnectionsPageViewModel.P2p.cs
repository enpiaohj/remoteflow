using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>直连设备上下线或连接进度实时提示载荷。</summary>
public sealed record P2pPresenceNotice(string Message, bool IsOnline, string? BrushKey = null);

/// <summary>工作台「在线 P2P 设备」条目的只读展示模型。</summary>
public sealed record P2pOnlinePeerItem(
    Guid DeviceId,
    string DeviceName,
    string Platform,
    IReadOnlyList<string> Capabilities,
    P2pNatType NatType,
    bool HasIpv6,
    string AppVersion = "",
    string AgentMode = "")
{
    public string AgentVersionDisplay => string.IsNullOrWhiteSpace(AppVersion)
        ? string.Empty
        : (AppVersion.StartsWith('v') || AppVersion.StartsWith('V') ? AppVersion : $"v{AppVersion}");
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

    public bool SupportsWinStream =>
        Capabilities.Contains(P2pServiceWhitelist.WinStream, StringComparer.OrdinalIgnoreCase);

    public bool SupportsMacStream =>
        Capabilities.Contains(P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase);

    public string DirectConnectLabel => SupportsWinStream ? "RDP" : "直连";

    public ProtocolType PreferredProtocol =>
        Capabilities.Contains(P2pServiceWhitelist.Rdp, StringComparer.OrdinalIgnoreCase) ? ProtocolType.Rdp
        : Capabilities.Contains(P2pServiceWhitelist.WinStream, StringComparer.OrdinalIgnoreCase) ? ProtocolType.Rdp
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
    private readonly List<ConnectionItemViewModel> _transientP2pItems = [];
    private ConnectionItemViewModel? _localSelfP2pItem;
    private CancellationTokenSource? _p2pAutoRefreshCts;
    private int _p2pRefreshInFlight;
    private long _lastP2pRefreshTicks;
    private List<P2pOnlinePeerItem>? _lastObservedOnlinePeers;

    /// <summary>同账号直连设备上线或离线时触发（用于状态栏与非打扰浮层实时提示，无需手工刷新）。</summary>
    public event EventHandler<P2pPresenceNotice>? P2pPresenceNoticeRaised;

    /// <summary>
    /// 请求打开「本机点对点直连诊断」弹窗（详情面板或本机展示行点击「查看本机直连诊断」时触发）。
    /// </summary>
    public event EventHandler? OpenDirectDiagnosticsRequested;

    public void RequestOpenDirectDiagnostics() => OpenDirectDiagnosticsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 0ms 立即切换指定连接行的「连接中」过渡态（用于 P2P 打洞 / 会话建连耗时期间的即时视觉反馈）。
    /// </summary>
    public void SetProfileOpening(Guid profileId, bool isOpening)
    {
        if (profileId == Guid.Empty) return;
        void Apply()
        {
            if (_allItems is not null)
            {
                foreach (var item in _allItems)
                {
                    if (item.Id == profileId)
                        item.IsOpeningConnection = isOpening;
                }
            }
            if (_transientP2pItems is not null)
            {
                foreach (var item in _transientP2pItems)
                {
                    if (item.Id == profileId)
                        item.IsOpeningConnection = isOpening;
                }
            }
        }
        if (_ui is null) Apply();
        else _ui.Post(Apply);
    }

    /// <summary>双击发起托管设备连接时立即在状态栏与浮层给出非阻塞进度提示。</summary>
    public void NotifyDirectConnecting(string deviceName)
    {
        var clean = P2pPeerDeduplicator.NormalizeDeviceName(deviceName);
        if (string.IsNullOrWhiteSpace(clean)) clean = deviceName;
        var notice = new P2pPresenceNotice($"正在连接托管设备 {clean}…", IsOnline: true, BrushKey: "Status.Info");
        _ui.Post(() => P2pPresenceNoticeRaised?.Invoke(this, notice));
    }

    public ObservableCollection<P2pOnlinePeerItem> OnlineP2pPeers { get; } = [];

    public bool HasOnlineP2pPeers => OnlineP2pPeers.Count > 0;
    public bool HasP2pService => _p2p is not null;

    /// <summary>
    /// 判断连接项是否属于固定分组「托管设备」：
    /// 统一收纳所有接入 RemoteFlow 高速画面托管引擎的设备（本机托管状态行、Windows/Mac P2P 跨网托管设备，
    /// 以及已部署启用 MacStream 轻代理的局域网 / SSH 隧道 Mac 托管设备）；
    /// 普通 RDP / SSH / VNC / 跳板机继续保留在「所有设备」及用户分组中。
    /// </summary>
    public static bool IsDirectFastItem(ConnectionItemViewModel? item) =>
        item is not null && (
            item.IsLocalSelfDevice
            || item.IsTransientP2pPeer
            || item.Profile.Network.P2pTargetDeviceId is not null
            || (item.Profile.Protocol == ProtocolType.Vnc
                && !item.Profile.Vmware.Enabled
                && item.Profile.Vnc.MacStream is { Enabled: true, IsDeployed: true }));

    private readonly Dictionary<string, ConnectionItemViewModel> _transientP2pCache = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _manuallyUnboundRowIds = [];

    private static string InferPlatformForSavedItem(ConnectionItemViewModel item) =>
        item.Profile.DeviceType == DeviceType.Mac || item.Profile.Protocol == ProtocolType.Vnc && item.Profile.Vnc.MacStream.Enabled
            ? "macos"
            : item.Profile.DeviceType is DeviceType.WindowsPc or DeviceType.WindowsServer || item.Profile.Protocol == ProtocolType.Rdp
                ? "windows"
                : string.Empty;

    private static string ResolveDirectDeviceName(ConnectionItemViewModel item) =>
        !string.IsNullOrWhiteSpace(item.Profile.Network.P2pTargetDeviceName)
            ? item.Profile.Network.P2pTargetDeviceName
            : item.Profile.Name;

    /// <summary>判断一条已保存的 P2P 直连记录是否指向当前本机（多台电脑经云同步互相拉取后会携带指向自己的记录）。</summary>
    internal bool IsSelfP2pRow(ConnectionItemViewModel item)
    {
        if (item.Profile.Network.P2pTargetDeviceId is not { } tid) return false;
        if (_p2p is not null && _p2p.CurrentDeviceId != Guid.Empty && tid == _p2p.CurrentDeviceId)
            return true;
        var targetName = ResolveDirectDeviceName(item);
        return P2pPeerDeduplicator.IsSameDevice(
            targetName, InferPlatformForSavedItem(item),
            Environment.MachineName, P2pPeerDeduplicator.CurrentPlatform);
    }

    /// <summary>创建或同步置顶于「直连设备」首行的本机状态展示项（不含凭据，不入库，不可自环连接）。</summary>
    private ConnectionItemViewModel? EnsureLocalSelfDirectRow()
    {
        if (_p2p is null) return null;
        var diag = _p2p.GetDiagnostics();
        if (_localSelfP2pItem is null)
        {
            var isMac = OperatingSystem.IsMacOS();
            var profile = new ConnectionProfile
            {
                Name = string.IsNullOrWhiteSpace(diag.DeviceName) ? Environment.MachineName : diag.DeviceName,
                Host = "127.0.0.1",
                Port = isMac ? 5900 : 3389,
                Protocol = isMac ? ProtocolType.Vnc : ProtocolType.Rdp,
                DeviceType = isMac ? DeviceType.Mac : DeviceType.WindowsPc,
            };
            _localSelfP2pItem = new ConnectionItemViewModel(profile)
            {
                IsLocalSelfDevice = true,
                GroupName = "托管设备",
                GroupPath = "托管设备",
            };
        }
        _localSelfP2pItem.ApplyLocalSelfDiagnostics(diag);
        return _localSelfP2pItem;
    }

    /// <summary>
    /// 构建「直连设备」分组展示列表（计数与列表严格同源）：
    /// 1. 将本机状态行置顶于索引 0，方便用户直观确认本机在线状态与 9 位识别码；
    /// 2. 过滤云同步带回的指向本机的 P2P 自环条目；
    /// 3. 合并同一物理设备（同 DeviceId 或同归一化设备名+平台），防止云同步重复保存或双条并存。
    /// </summary>
    internal List<ConnectionItemViewModel> GetDirectDisplayItems()
    {
        var candidates = _transientP2pItems
            .Concat(_allItems.Where(IsDirectFastItem))
            .Where(i => !i.IsLocalSelfDevice && !IsSelfP2pRow(i));

        var result = new List<ConnectionItemViewModel>();
        if (EnsureLocalSelfDirectRow() is { } selfRow)
        {
            result.Add(selfRow);
        }
        foreach (var item in candidates)
        {
            var matchIdx = FindSameDirectRowIndex(result, item);
            if (matchIdx < 0)
            {
                result.Add(item);
            }
            else if (!result[matchIdx].IsLocalSelfDevice && IsBetterDirectRow(item, result[matchIdx]))
            {
                result[matchIdx] = item;
            }
        }
        return result;
    }

    private static int FindSameDirectRowIndex(List<ConnectionItemViewModel> list, ConnectionItemViewModel candidate)
    {
        var candId = candidate.Profile.Network.P2pTargetDeviceId;
        var candName = ResolveDirectDeviceName(candidate);
        var candPlat = InferPlatformForSavedItem(candidate);

        for (int i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            if (existing.IsLocalSelfDevice) continue;
            if (candId is { } cid && existing.Profile.Network.P2pTargetDeviceId is { } eid)
            {
                if (cid == eid) return i;
                // 两台均已在线且拥有不同硬件 DeviceId 的真实物理设备绝不因主机名相同而错误合并！
                if (candidate.IsP2pOnline && existing.IsP2pOnline) continue;
            }

            var existName = ResolveDirectDeviceName(existing);
            var existPlat = InferPlatformForSavedItem(existing);
            if (P2pPeerDeduplicator.IsSameDevice(candName, candPlat, existName, existPlat))
                return i;
        }
        return -1;
    }

    private static bool IsRichHybridMacRow(ConnectionItemViewModel item) =>
        item.Profile.Protocol == ProtocolType.Vnc
        && item.Profile.Vnc.MacStream is { Enabled: true, IsDeployed: true }
        && !string.IsNullOrWhiteSpace(item.Profile.Host)
        && !item.Profile.Host.Trim().Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        && !item.Profile.Host.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static bool IsBetterDirectRow(ConnectionItemViewModel candidate, ConnectionItemViewModel existing)
    {
        if (candidate.HasActiveSession != existing.HasActiveSession)
            return candidate.HasActiveSession;
        // 优先保留同时具备 P2P + 局域网/SSH 隧道回退能力的混合 Mac 托管记录，避免被纯 127.0.0.1 P2P 副本顶替。
        var candHybrid = IsRichHybridMacRow(candidate);
        var existHybrid = IsRichHybridMacRow(existing);
        if (candHybrid != existHybrid)
            return candHybrid;
        if (candidate.IsP2pOnline != existing.IsP2pOnline)
            return candidate.IsP2pOnline;
        if (candidate.IsTransientP2pPeer != existing.IsTransientP2pPeer)
            return !candidate.IsTransientP2pPeer; // 优先保留已保存连接（带凭据与设置）
        return (candidate.LastConnectedAt ?? DateTimeOffset.MinValue) > (existing.LastConnectedAt ?? DateTimeOffset.MinValue);
    }

    /// <summary>顶部本机托管状态胶囊（专注表达本机托管服务就绪态；在线数量由左树「托管设备」InfoBadge 承接）。</summary>
    public string DirectCapsuleText
    {
        get
        {
            if (_p2p is null) return string.Empty;
            var diag = _p2p.GetDiagnostics();
            if (!diag.VaultReady) return "托管 · 待解锁";
            if (!diag.HostModeEnabled) return "托管 · 仅主控";
            if (!string.IsNullOrEmpty(diag.LastError)) return "托管 · 需自检";
            return "本机托管就绪";
        }
    }

    public string DirectCapsuleBrushKey
    {
        get
        {
            if (_p2p is null) return "Text.Tertiary";
            var diag = _p2p.GetDiagnostics();
            if (!diag.VaultReady || (diag.HostModeEnabled && !string.IsNullOrEmpty(diag.LastError)))
                return "Status.Warning";
            return diag.IsHostModeRunning ? "Status.Success" : "Text.Secondary";
        }
    }

    public P2pDiagnosticSnapshot? GetP2pDiagnostics() => _p2p?.GetDiagnostics();

    public async Task ResetLocalP2pDeviceIdAsync()
    {
        if (_p2p is null) return;
        await _p2p.ResetLocalDeviceIdAsync();
        await RefreshOnlineP2pPeersAsync();
    }

    private void StartP2pPeerAutoRefreshLoop()
    {
        _p2pAutoRefreshCts?.Cancel();
        _p2pAutoRefreshCts = new CancellationTokenSource();
        var ct = _p2pAutoRefreshCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                // 持续低开销后台同步（与手动刷新按钮完全解耦）：
                // 浏览「直连设备」时每 5 秒同步，其他页面或会话中也每 10 秒同步并主动触发上下线提示。
                while (!ct.IsCancellationRequested)
                {
                    var intervalSec = Filter == ConnectionFilter.Direct ? 5 : 10;
                    await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                    await RefreshOnlineP2pPeersAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    /// <summary>切入「直连设备」视图或主窗口重新激活时立即刷新一次（2 秒防抖），确保在线状态始终最新。</summary>
    public void RefreshOnlineP2pPeersIfStale()
    {
        if (_p2p is null) return;
        if (Environment.TickCount64 - Volatile.Read(ref _lastP2pRefreshTicks) < 2000) return;
        _ = RefreshOnlineP2pPeersAsync();
    }

    /// <summary>计算前后两次在线设备快照的上下线增量（按 DeviceId 与归一化设备名+平台双重去重，防重绑误报）。</summary>
    public static (IReadOnlyList<P2pOnlinePeerItem> WentOnline, IReadOnlyList<P2pOnlinePeerItem> WentOffline) ComputePresenceDelta(
        IReadOnlyCollection<P2pOnlinePeerItem> previous,
        IReadOnlyCollection<P2pOnlinePeerItem> current)
    {
        var prevIds = new HashSet<Guid>(previous.Select(p => p.DeviceId));
        var prevKeys = new HashSet<string>(previous.Select(p => P2pPeerDeduplicator.BuildKey(p.DeviceName, p.Platform)), StringComparer.Ordinal);
        var currIds = new HashSet<Guid>(current.Select(p => p.DeviceId));
        var currKeys = new HashSet<string>(current.Select(p => P2pPeerDeduplicator.BuildKey(p.DeviceName, p.Platform)), StringComparer.Ordinal);

        var wentOnline = current
            .Where(p => !prevIds.Contains(p.DeviceId) && !prevKeys.Contains(P2pPeerDeduplicator.BuildKey(p.DeviceName, p.Platform)))
            .ToList();
        var wentOffline = previous
            .Where(p => !currIds.Contains(p.DeviceId) && !currKeys.Contains(P2pPeerDeduplicator.BuildKey(p.DeviceName, p.Platform)))
            .ToList();
        return (wentOnline, wentOffline);
    }

    public static P2pPresenceNotice? BuildPresenceNotice(
        IReadOnlyList<P2pOnlinePeerItem> wentOnline,
        IReadOnlyList<P2pOnlinePeerItem> wentOffline)
    {
        if (wentOnline.Count > 0)
        {
            var first = P2pPeerDeduplicator.NormalizeDeviceName(wentOnline[0].DeviceName);
            var text = wentOnline.Count == 1
                ? $"{first} 已上线（托管可用）"
                : $"{first} 等 {wentOnline.Count} 台托管设备已上线";
            return new P2pPresenceNotice(text, IsOnline: true);
        }
        if (wentOffline.Count > 0)
        {
            var first = P2pPeerDeduplicator.NormalizeDeviceName(wentOffline[0].DeviceName);
            var text = wentOffline.Count == 1
                ? $"{first} 已离线"
                : $"{first} 等 {wentOffline.Count} 台托管设备已离线";
            return new P2pPresenceNotice(text, IsOnline: false);
        }
        return null;
    }

    [ObservableProperty]
    private bool _isRediscoveringP2p;

    /// <summary>
    /// 用户显式触发「重新发现托管设备」：同步本机在线状态、清空临时发现缓存、重新向协调服务拉取全量在线设备并重新匹配保存的连接。
    /// </summary>
    [RelayCommand]
    public async Task RediscoverP2pPeersAsync()
    {
        if (_p2p is null) return;
        if (IsRediscoveringP2p) return;
        IsRediscoveringP2p = true;
        try
        {
            var diag = _p2p.GetDiagnostics();
            if (!diag.VaultReady)
            {
                await _dialogs.ShowMessageAsync(
                    "无法发现托管设备",
                    "当前尚未登录云账号或未解锁保险库。请先在「设置 → 云同步」登录并解锁保险库后再试。",
                    DialogKind.Warning);
                return;
            }

            try { await _p2p.SyncHostModeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "重新发现前同步本机托管状态跳过"); }

            _ui.Post(() =>
            {
                _transientP2pCache.Clear();
                _lastObservedOnlinePeers = null;
            });

            await RefreshOnlineP2pPeersAsync();

            var found = OnlineP2pPeers.ToList();
            if (found.Count == 0)
            {
                await _dialogs.ShowMessageAsync(
                    "重新发现完成",
                    "已从云端协调服务重新拉取列表，当前未发现其他在线托管设备。\n\n请确认目标 Windows / Mac 设备已登录同一云账号，且已开启“被控模式”或正在运行 Mac 轻代理。",
                    DialogKind.Info);
            }
            else
            {
                var summaryLines = found.Select(p =>
                {
                    var ver = string.IsNullOrWhiteSpace(p.AgentVersionDisplay) ? string.Empty : $" · {p.AgentVersionDisplay}";
                    return $"• {p.DeviceName}（{p.PlatformLabel}{ver} · 识别码 {Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(p.DeviceId)}）";
                });
                await _dialogs.ShowMessageAsync(
                    "重新发现完成",
                    $"共发现 {found.Count} 台在线托管设备，列表与设备信息已刷新：\n\n{string.Join("\n", summaryLines)}",
                    DialogKind.Info);
            }
        }
        finally
        {
            IsRediscoveringP2p = false;
        }
    }

    /// <summary>解除已保存连接的托管设备 (P2P) 绑定并立即重新发现，用于修复历史错绑或更换设备后的重新匹配。</summary>
    [RelayCommand]
    public async Task UnbindP2pTargetForRowAsync(ConnectionItemViewModel? row)
    {
        row ??= SelectedItem;
        if (row is null || !row.CanUnbindP2pTarget) return;

        var ok = await _dialogs.ConfirmAsync(
            "解除托管设备绑定",
            $"将清除“{row.Name}”本地保存的对等直连 (P2P) 目标设备 ID（不删除该连接，也不影响远端代理），并立即重新发现当前在线设备。\n\n适用于设备重装、更换主机或两台设备错误绑定时重置关联。是否继续？",
            "解除绑定",
            isDanger: false);
        if (!ok) return;

        _manuallyUnboundRowIds.Add(row.Profile.Id);
        row.Profile.Network.P2pTargetDeviceId = null;
        row.Profile.Network.P2pTargetDeviceName = string.Empty;
        row.Profile.UpdatedAt = DateTimeOffset.Now;
        await _connections.UpdateAsync(row.Profile);
        row.P2pReportedDeviceName = string.Empty;
        row.NotifyP2pIdentityChanged();
        row.RefreshMacStreamDisplay();

        _transientP2pCache.Clear();
        _lastObservedOnlinePeers = null;
        await RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshOnlineP2pPeersAsync()
    {
        if (_p2p is null) return;
        if (Interlocked.Exchange(ref _p2pRefreshInFlight, 1) != 0) return;
        try
        {
            Volatile.Write(ref _lastP2pRefreshTicks, Environment.TickCount64);
            var rawPeers = await _p2p.GetOnlinePeersAsync();
            var localId = _p2p.CurrentDeviceId;
            var hostModeOn = _p2p.GetDiagnostics().HostModeEnabled;
            var peers = P2pPeerDeduplicator.Deduplicate(
                rawPeers,
                excludeDeviceId: localId,
                excludeDeviceName: hostModeOn ? Environment.MachineName : null,
                excludePlatform: hostModeOn ? P2pPeerDeduplicator.CurrentPlatform : null);
            _ui.Post(() =>
            {
                var nextItems = peers.Select(p => new P2pOnlinePeerItem(
                    p.DeviceId, p.DeviceName, p.Platform, p.Capabilities, p.NatType, p.HasIpv6, p.AppVersion, p.AgentMode)).ToList();

                P2pPresenceNotice? notice = null;
                if (_lastObservedOnlinePeers is not null)
                {
                    var (wentOnline, wentOffline) = ComputePresenceDelta(_lastObservedOnlinePeers, nextItems);
                    notice = BuildPresenceNotice(wentOnline, wentOffline);
                }
                _lastObservedOnlinePeers = nextItems;

                OnlineP2pPeers.Clear();
                foreach (var item in nextItems)
                {
                    OnlineP2pPeers.Add(item);
                }
                SyncP2pOnlineFlagsToRows(reapplyFilter: true);
                RaiseViewCounts();
                RaiseEmptyState();
                OnPropertyChanged(nameof(HasOnlineP2pPeers));
                OnPropertyChanged(nameof(DirectCapsuleText));
                OnPropertyChanged(nameof(DirectCapsuleBrushKey));
                if (notice is not null)
                {
                    P2pPresenceNoticeRaised?.Invoke(this, notice);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "刷新在线直连设备列表跳过或失败");
            _ui.Post(() =>
            {
                EnsureLocalSelfDirectRow();
                OnPropertyChanged(nameof(DirectCapsuleText));
                OnPropertyChanged(nameof(DirectCapsuleBrushKey));
            });
        }
        finally
        {
            Volatile.Write(ref _p2pRefreshInFlight, 0);
        }
    }

    internal void SyncP2pOnlineFlagsToRows(bool reapplyFilter = false)
    {
        var map = new Dictionary<Guid, P2pOnlinePeerItem>();
        var peersByKey = new Dictionary<string, P2pOnlinePeerItem>(StringComparer.Ordinal);
        foreach (var peer in OnlineP2pPeers)
        {
            map[peer.DeviceId] = peer;
            var key = P2pPeerDeduplicator.BuildKey(peer.DeviceName, peer.Platform);
            if (!peersByKey.ContainsKey(key))
                peersByKey[key] = peer;
        }

        var claimedPeerIds = new HashSet<Guid>();
        var unmatchedSavedP2p = new List<ConnectionItemViewModel>();

        // 第一轮：按精确 DeviceId 匹配已保存的托管设备（优先让具备局域网/SSH 隧道能力的混合 Mac 记录先匹配）。
        foreach (var item in _allItems.OrderByDescending(IsRichHybridMacRow))
        {
            if (item.Profile.Network.P2pTargetDeviceId is { } tid)
            {
                if (map.TryGetValue(tid, out var peer))
                {
                    claimedPeerIds.Add(tid);
                    if (!string.IsNullOrWhiteSpace(peer.DeviceName)
                        && !string.Equals(item.Profile.Network.P2pTargetDeviceName, peer.DeviceName, StringComparison.Ordinal))
                    {
                        item.Profile.Network.P2pTargetDeviceName = peer.DeviceName;
                    }
                    ApplyPeerStateToRow(item, peer);
                }
                else
                {
                    item.IsP2pOnline = false;
                    item.IsP2pWinStreamReady = false;
                    item.HasP2pCapabilities = true;
                    item.P2pAgentVersion = string.Empty;
                    item.P2pAgentMode = string.Empty;
                    item.P2pPlatform = string.Empty;
                    item.P2pReportedDeviceName = string.Empty;
                    item.P2pNatType = P2pNatType.Unknown;
                    item.P2pHasIpv6 = false;
                    item.P2pCapabilitiesText = string.Empty;
                    unmatchedSavedP2p.Add(item);
                }
            }
            else
            {
                item.IsP2pOnline = false;
                item.IsP2pWinStreamReady = false;
                item.HasP2pCapabilities = true;
                item.P2pAgentVersion = string.Empty;
                item.P2pAgentMode = string.Empty;
                item.P2pPlatform = string.Empty;
                item.P2pReportedDeviceName = string.Empty;
                item.P2pNatType = P2pNatType.Unknown;
                item.P2pHasIpv6 = false;
                item.P2pCapabilitiesText = string.Empty;
            }
        }

        // 第二轮：对端重置 ID 或重装后旧 DeviceId 离线时，按 (设备名, 平台) 自动重绑到当前在线的新 ID，
        // 避免同一台电脑在「托管设备」里同时出现一条离线旧记录和一条在线新记录。
        foreach (var item in unmatchedSavedP2p)
        {
            if (IsSelfP2pRow(item)) continue;
            var savedName = ResolveDirectDeviceName(item);
            var savedPlat = InferPlatformForSavedItem(item);
            var livePeer = OnlineP2pPeers.FirstOrDefault(p =>
                !claimedPeerIds.Contains(p.DeviceId)
                && (P2pPeerDeduplicator.IsSameDevice(savedName, savedPlat, p.DeviceName, p.Platform)
                    || P2pPeerDeduplicator.IsSameDevice(item.Profile.Name, savedPlat, p.DeviceName, p.Platform)));

            if (livePeer is not null && claimedPeerIds.Add(livePeer.DeviceId))
            {
                var oldId = item.Profile.Network.P2pTargetDeviceId;
                item.Profile.Network.P2pTargetDeviceId = livePeer.DeviceId;
                item.Profile.Network.P2pTargetDeviceName = livePeer.DeviceName;
                ApplyPeerStateToRow(item, livePeer);
                item.NotifyP2pIdentityChanged();
                _logger.LogInformation(
                    "托管设备“{Name}”目标 ID 已自动重绑到最新在线实例（{OldTail} → {NewTail}）",
                    item.Name,
                    oldId is { } oid ? P2pPeerDeduplicator.ShortTail(oid) : "----",
                    P2pPeerDeduplicator.ShortTail(livePeer.DeviceId));
                _ = PersistReboundP2pProfileAsync(item.Profile);
            }
        }

        // 第三轮：已部署 Mac 高速画面的混合托管设备（尚未绑定 P2pTargetDeviceId 时）仅按名称匹配认领同设备在线 macOS P2P 对端，
        // 严禁在存在多台 Mac 时跨设备盲绑导致两台 Mac 错绑为同一设备/同一名称，亦不重新回绑用户刚显式「解除绑定」的记录！
        var unboundHybridMacs = _allItems
            .Where(i => IsRichHybridMacRow(i)
                        && i.Profile.Network.P2pTargetDeviceId is null
                        && !_manuallyUnboundRowIds.Contains(i.Profile.Id))
            .ToList();
        var totalMacRows = _allItems.Count(IsRichHybridMacRow);
        var onlineMacPeers = OnlineP2pPeers
            .Where(p => string.Equals(p.Platform, "macos", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var item in unboundHybridMacs)
        {
            var liveMac = onlineMacPeers.FirstOrDefault(p =>
                !claimedPeerIds.Contains(p.DeviceId)
                && P2pPeerDeduplicator.IsSameDevice(item.Profile.Name, "macos", p.DeviceName, p.Platform));

            // 仅当账号下只有唯一 1 台保存的 Mac 且只有唯一 1 台未认领的在线 Mac 时，才允许无名兜底合并。
            if (liveMac is null && totalMacRows == 1 && onlineMacPeers.Count == 1)
            {
                var single = onlineMacPeers[0];
                if (!claimedPeerIds.Contains(single.DeviceId) && single.SupportsMacStream)
                    liveMac = single;
            }

            if (liveMac is not null)
            {
                claimedPeerIds.Add(liveMac.DeviceId);
                item.Profile.Network.P2pTargetDeviceId = liveMac.DeviceId;
                item.Profile.Network.P2pTargetDeviceName = liveMac.DeviceName;
                ApplyPeerStateToRow(item, liveMac);
                item.NotifyP2pIdentityChanged();
                _logger.LogInformation(
                    "已将 Mac 托管设备“{Name}”自动合并绑定 P2P 在线实例（{Tail}），支持 P2P + SSH 隧道自动优选",
                    item.Name, P2pPeerDeduplicator.ShortTail(liveMac.DeviceId));
                _ = PersistReboundP2pProfileAsync(item.Profile);
            }
        }

        // 未保存到主机列表的同账号在线托管设备：按 (设备名, 平台) 复用缓存行，保持 Profile.Id 在 30s 刷新间稳定，
        // 不丢失选中态、打开的会话标签关联或历史记录。
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        _transientP2pItems.Clear();
        foreach (var peer in OnlineP2pPeers)
        {
            if (claimedPeerIds.Contains(peer.DeviceId)) continue;
            var key = P2pPeerDeduplicator.BuildKey(peer.DeviceName, peer.Platform);
            if (!activeKeys.Add(key)) continue;

            if (!_transientP2pCache.TryGetValue(key, out var row))
            {
                var profile = BuildProfileForP2pPeer(peer);
                if (peer.SupportsWinStream && profile.Protocol == ProtocolType.Rdp)
                {
                    profile.Rdp.PreferWinStream = true;
                }
                row = new ConnectionItemViewModel(profile)
                {
                    IsTransientP2pPeer = true,
                    GroupName = "托管设备",
                    GroupPath = "托管设备",
                };
                _transientP2pCache[key] = row;
            }
            else
            {
                // 同步最新在线实例参数（保留既有 Profile.Id 不变）
                var proto = peer.PreferredProtocol;
                row.Profile.Name = P2pPeerDeduplicator.NormalizeDeviceName(peer.DeviceName);
                row.Profile.Network.P2pTargetDeviceId = peer.DeviceId;
                row.Profile.Network.P2pTargetDeviceName = peer.DeviceName;
                if (row.Profile.Protocol != proto && peer.Capabilities.Count > 0)
                {
                    row.Profile.Protocol = proto;
                    row.Profile.Port = ConnectionProfile.GetDefaultPort(proto);
                }
                row.Profile.Rdp.PreferWinStream = peer.SupportsWinStream && row.Profile.Protocol == ProtocolType.Rdp;
                if (peer.SupportsMacStream && row.Profile.Protocol == ProtocolType.Vnc)
                {
                    row.Profile.Vnc.MacStream.Enabled = true;
                }
            }

            ApplyPeerStateToRow(row, peer);
            ApplyRealtimeState(row);
            row.NotifyP2pIdentityChanged();
            _transientP2pItems.Add(row);
        }

        // 清理已离线的缓存条目
        foreach (var staleKey in _transientP2pCache.Keys.Where(k => !activeKeys.Contains(k)).ToList())
        {
            _transientP2pCache.Remove(staleKey);
        }

        if (reapplyFilter)
        {
            if (UiHold.IsActive)
            {
                ApplyFilterWhenIdle(CancellationToken.None);
            }
            else
            {
                ApplyFilter();
            }
        }
    }

    private static void ApplyPeerStateToRow(ConnectionItemViewModel item, P2pOnlinePeerItem peer)
    {
        if (item.Profile.DeviceType == DeviceType.Unknown)
        {
            item.Profile.DeviceType = peer.PreferredDeviceType;
        }
        item.IsP2pOnline = true;
        item.IsP2pWinStreamReady = peer.SupportsWinStream;
        item.HasP2pCapabilities = peer.Capabilities.Count > 0;
        item.P2pAgentVersion = peer.AppVersion ?? string.Empty;
        item.P2pAgentMode = peer.AgentMode ?? string.Empty;
        item.P2pPlatform = peer.Platform ?? string.Empty;
        item.P2pReportedDeviceName = peer.DeviceName ?? string.Empty;
        item.P2pNatType = peer.NatType;
        item.P2pHasIpv6 = peer.HasIpv6;
        item.P2pCapabilitiesText = peer.CapabilitiesText;
        item.RefreshMacStreamDisplay();
    }

    private async Task PersistReboundP2pProfileAsync(ConnectionProfile profile)
    {
        try
        {
            await _connections.UpdateAsync(profile).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "后台持久化直连设备重绑 ID 失败：{Name}", profile.Name);
        }
    }

    public async Task SaveTransientP2pItemAsync(ConnectionItemViewModel? item)
    {
        if (item is null || !item.IsTransientP2pPeer) return;
        var targetId = item.Profile.Network.P2pTargetDeviceId;
        var targetName = ResolveDirectDeviceName(item);
        var targetPlat = InferPlatformForSavedItem(item);

        var existing = _allItems.FirstOrDefault(i =>
            (targetId is not null && i.Profile.Network.P2pTargetDeviceId == targetId)
            || (i.Profile.Network.P2pTargetDeviceId is not null
                && P2pPeerDeduplicator.IsSameDevice(ResolveDirectDeviceName(i), InferPlatformForSavedItem(i), targetName, targetPlat)));
        if (existing is not null)
        {
            if (targetId is not null && existing.Profile.Network.P2pTargetDeviceId != targetId)
            {
                existing.Profile.Network.P2pTargetDeviceId = targetId;
                existing.Profile.Network.P2pTargetDeviceName = targetName;
                await _connections.UpdateAsync(existing.Profile);
            }
            await RefreshAsync();
            return;
        }
        await _connections.CreateAsync(item.Profile);
        await RefreshAsync();
    }

    public event EventHandler<ConnectionProfile>? OpenWinStreamRequested;
    public event EventHandler<ConnectionProfile>? OpenWinStreamTunnelRequested;
    public event EventHandler<ConnectionProfile>? OpenStandardRdpRequested;

    [RelayCommand]
    private void OpenWinStreamTunnelForRow(ConnectionItemViewModel? row)
    {
        row ??= SelectedItem;
        if (row?.CanConnectWinStreamTunnel == true)
        {
            OpenWinStreamTunnelRequested?.Invoke(this, row.Profile);
        }
    }

    public bool CanOpenWinStream(ConnectionItemViewModel? item) =>
        item is not null
        && item.Profile.Protocol == ProtocolType.Rdp
        && !item.Profile.Vmware.Enabled
        && item.Profile.Network.P2pTargetDeviceId is not null;

    public void OpenWinStreamForItem(ConnectionItemViewModel? item)
    {
        if (!CanOpenWinStream(item)) return;
        OpenWinStreamRequested?.Invoke(this, item!.Profile);
    }

    public void OpenStandardRdpForItem(ConnectionItemViewModel? item)
    {
        if (item is null || item.Profile.Protocol != ProtocolType.Rdp) return;
        OpenStandardRdpRequested?.Invoke(this, item.Profile);
    }

    public void OpenStandardRdpForProfile(ConnectionProfile profile)
    {
        if (profile.Protocol != ProtocolType.Rdp) return;
        OpenStandardRdpRequested?.Invoke(this, profile);
    }

    public async Task TogglePreferWinStreamAsync(ConnectionItemViewModel? item)
    {
        if (!CanOpenWinStream(item)) return;
        item!.Profile.Rdp.PreferWinStream = !item.Profile.Rdp.PreferWinStream;
        if (item.IsTransientP2pPeer)
        {
            // 自动发现条目切换默认方式时自动保存进主机列表，避免下次刷新丢失偏好。
            await _connections.CreateAsync(item.Profile);
            await RefreshAsync();
            return;
        }
        await _connections.UpdateAsync(item.Profile);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ConnectP2pPeerAsync(P2pOnlinePeerItem? peer)
    {
        if (peer is null) return;
        if (peer.Capabilities.Count == 0)
        {
            await _dialogs.ShowMessageAsync(
                "对端尚未开放服务",
                $"设备“{peer.DeviceName}”已上线，但尚未勾选可被控服务。请在对方「设置 → P2P 直连」中勾选高速画面、RDP、SSH 或 VNC 后重试。",
                DialogKind.Warning);
            return;
        }

        // 优先复用工作台里已保存绑定到该直连设备的连接。
        var existing = _allItems.FirstOrDefault(i => i.Profile.Network.P2pTargetDeviceId == peer.DeviceId);
        if (existing is not null)
        {
            if (existing.IsWindowsDirectConnection || peer.SupportsWinStream)
                OpenWinStreamRequested?.Invoke(this, existing.Profile);
            else
                await ConnectAsync(existing);
            return;
        }

        var profile = BuildProfileForP2pPeer(peer);
        if (peer.SupportsWinStream)
        {
            profile.Rdp.PreferWinStream = true;
            OpenWinStreamRequested?.Invoke(this, profile);
        }
        else
        {
            OpenConnectionRequested?.Invoke(this, profile);
        }
    }

    [RelayCommand]
    private void ConnectP2pWinStream(P2pOnlinePeerItem? peer)
    {
        if (peer is null || !peer.SupportsWinStream) return;
        var existing = _allItems.FirstOrDefault(i => i.Profile.Network.P2pTargetDeviceId == peer.DeviceId);
        var profile = existing?.Profile ?? BuildProfileForP2pPeer(peer);
        OpenWinStreamRequested?.Invoke(this, profile);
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
        // 与 Mac 高速画面统一体验：保存支持高速画面的 Windows P2P 设备时默认启用高速画面直连，双击即连，右键可切回标准 RDP。
        if (peer.SupportsWinStream && profile.Protocol == ProtocolType.Rdp)
        {
            profile.Rdp.PreferWinStream = true;
        }
        await _connections.CreateAsync(profile);
        await RefreshAsync();
        await _dialogs.ShowMessageAsync(
            "已保存为连接",
            peer.SupportsWinStream
                ? $"已将 P2P 设备“{peer.DeviceName}”添加到连接工作台（默认双击即进入 Windows 高速画面，右键可切换标准 RDP）。"
                : $"已将 P2P 设备“{peer.DeviceName}”添加到连接工作台（可编辑补充凭据以便一键登录）。",
            DialogKind.Info);
    }

    private static ConnectionProfile BuildProfileForP2pPeer(P2pOnlinePeerItem peer)
    {
        var isMac = peer.Platform.Equals("macos", StringComparison.OrdinalIgnoreCase);
        var proto = isMac ? ProtocolType.Vnc : peer.PreferredProtocol;
        var cleanName = P2pPeerDeduplicator.NormalizeDeviceName(peer.DeviceName);
        var profile = new ConnectionProfile
        {
            Name = string.IsNullOrEmpty(cleanName) ? peer.DeviceName : cleanName,
            Host = "127.0.0.1",
            Port = ConnectionProfile.GetDefaultPort(proto),
            Protocol = proto,
            DeviceType = isMac ? DeviceType.Mac : peer.PreferredDeviceType,
        };
        profile.Network.P2pTargetDeviceId = peer.DeviceId;
        profile.Network.P2pTargetDeviceName = peer.DeviceName;
        if ((peer.SupportsMacStream || isMac) && proto == ProtocolType.Vnc)
        {
            profile.Vnc.MacStream.Enabled = true;
        }
        return profile;
    }
}
