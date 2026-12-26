namespace RemoteFlow.Core.P2p;

/// <summary>
/// 在线直连（P2P）设备去重与匹配辅助（Windows / macOS 共用）：
/// 同一物理设备在重置 ID、崩溃重启或旧心跳尚未 TTL 过期时可能在协调服短暂出现多条记录，
/// 按归一化 <c>(DeviceName, Platform)</c> 归并，并剔除本机自身记录与幽灵残影，避免列表中同一台电脑出现两次。
/// </summary>
public static class P2pPeerDeduplicator
{
    /// <summary>当前运行平台标准化标识（与协调服上报的 platform 字段一致）。</summary>
    public static string CurrentPlatform =>
        OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsWindows() ? "windows"
        : "linux";

    /// <summary>归一化设备显示名（去掉历史自动生成的 <c>(P2P)</c> / <c>（P2P）</c> 后缀与首尾空白）。</summary>
    public static string NormalizeDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var s = name.Trim();
        if (s.EndsWith(" (P2P)", StringComparison.OrdinalIgnoreCase))
            s = s[..^6].Trim();
        else if (s.EndsWith("(P2P)", StringComparison.OrdinalIgnoreCase))
            s = s[..^5].Trim();
        else if (s.EndsWith("（P2P）", StringComparison.OrdinalIgnoreCase))
            s = s[..^5].Trim();
        return s;
    }

    /// <summary>构建去重键：<c>(归一化设备名, 平台)</c>。</summary>
    public static string BuildKey(string? deviceName, string? platform)
        => $"{NormalizeDeviceName(deviceName).ToLowerInvariant()}|{(platform ?? string.Empty).Trim().ToLowerInvariant()}";

    /// <summary>
    /// 判断两组 (设备名, 平台) 是否指向同一台物理设备：
    /// 归一化名称忽略大小写一致，且平台兼容（任一方平台未知/为空时仅按名称匹配）。
    /// </summary>
    public static bool IsSameDevice(string? nameA, string? platformA, string? nameB, string? platformB)
    {
        var na = NormalizeDeviceName(nameA);
        var nb = NormalizeDeviceName(nameB);
        if (string.IsNullOrEmpty(na) || string.IsNullOrEmpty(nb)) return false;
        if (!na.Equals(nb, StringComparison.OrdinalIgnoreCase)) return false;

        var pa = (platformA ?? string.Empty).Trim();
        var pb = (platformB ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(pa) || string.IsNullOrEmpty(pb)) return true;
        return pa.Equals(pb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 按 <c>(DeviceName, Platform)</c> 去重并剔除本机自身记录（含崩溃/重置 ID 后协调服暂留的旧 ID 残影）。
    /// 可选 <paramref name="maxStaleAge"/> + <paramref name="referenceUtc"/> 过滤已超过新鲜度窗口的失效心跳（快速下线感知）。
    /// 冲突优先级：最新心跳时间（&gt; 2 秒差距直接取新）→ 有开放能力 → 被控模式 <c>app</c> → 支持 <c>winstream</c>/<c>macstream</c> → 能力数量多。
    /// </summary>
    public static IReadOnlyList<P2pPeerInfo> Deduplicate(
        IEnumerable<P2pPeerInfo> peers,
        Guid excludeDeviceId = default,
        string? excludeDeviceName = null,
        string? excludePlatform = null,
        TimeSpan? maxStaleAge = null,
        DateTimeOffset? referenceUtc = null)
    {
        var cutoff = maxStaleAge is { } age && age > TimeSpan.Zero
            ? (referenceUtc ?? DateTimeOffset.UtcNow) - age
            : (DateTimeOffset?)null;

        var chosen = new Dictionary<string, P2pPeerInfo>(StringComparer.Ordinal);
        foreach (var peer in peers)
        {
            if (excludeDeviceId != Guid.Empty && peer.DeviceId == excludeDeviceId)
                continue;

            if (cutoff is { } minLastSeen && peer.LastSeenUtc != default && peer.LastSeenUtc < minLastSeen)
                continue;

            if (!string.IsNullOrWhiteSpace(excludeDeviceName)
                && IsSameDevice(peer.DeviceName, peer.Platform, excludeDeviceName, excludePlatform))
                continue;

            var nameKey = NormalizeDeviceName(peer.DeviceName);
            var key = string.IsNullOrEmpty(nameKey)
                ? $"id:{peer.DeviceId:N}"
                : BuildKey(peer.DeviceName, peer.Platform);

            if (!chosen.TryGetValue(key, out var existing) || IsBetterCandidate(peer, existing))
            {
                chosen[key] = peer;
            }
        }

        return chosen.Values
            .OrderByDescending(p => p.Capabilities.Count > 0)
            .ThenByDescending(p => p.LastSeenUtc)
            .ThenBy(p => p.DeviceName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>判断候选记录是否比既有记录更应作为该物理设备的代表。</summary>
    private static bool IsBetterCandidate(P2pPeerInfo candidate, P2pPeerInfo existing)
    {
        var dt = (candidate.LastSeenUtc - existing.LastSeenUtc).TotalSeconds;
        if (dt > 2.0) return true;
        if (dt < -2.0) return false;

        var candHasCaps = candidate.Capabilities.Count > 0;
        var existHasCaps = existing.Capabilities.Count > 0;
        if (candHasCaps != existHasCaps) return candHasCaps;

        var candIsApp = string.Equals(candidate.AgentMode, "app", StringComparison.OrdinalIgnoreCase);
        var existIsApp = string.Equals(existing.AgentMode, "app", StringComparison.OrdinalIgnoreCase);
        if (candIsApp != existIsApp) return candIsApp;

        var candHasStream = candidate.Capabilities.Contains(P2pServiceWhitelist.WinStream, StringComparer.OrdinalIgnoreCase)
                            || candidate.Capabilities.Contains(P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase);
        var existHasStream = existing.Capabilities.Contains(P2pServiceWhitelist.WinStream, StringComparer.OrdinalIgnoreCase)
                             || existing.Capabilities.Contains(P2pServiceWhitelist.MacStream, StringComparer.OrdinalIgnoreCase);
        if (candHasStream != existHasStream) return candHasStream;

        if (candidate.Capabilities.Count != existing.Capabilities.Count)
            return candidate.Capabilities.Count > existing.Capabilities.Count;

        return candidate.LastSeenUtc >= existing.LastSeenUtc;
    }

    /// <summary>返回设备 ID 的末尾 4 位大写短标识（供 UI 区分与诊断展示）。</summary>
    public static string ShortTail(Guid deviceId)
    {
        if (deviceId == Guid.Empty) return string.Empty;
        var hex = deviceId.ToString("N");
        return hex[^4..].ToUpperInvariant();
    }
}
