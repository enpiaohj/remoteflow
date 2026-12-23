using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Core.P2p;
using RemoteFlow.Infrastructure.Sync;

namespace RemoteFlow.Infrastructure.P2p;

/// <summary>
/// 对接 appscloud.cn 的 P2P 协调信令客户端：
/// 仅负责设备在线心跳、在线设备发现与 E2EE 加密信令投递/SSE 接收，绝不经手数据面流量。
/// </summary>
public sealed class AppsCloudP2pSignalingClient(
    AppsCloudClient cloudClient,
    ILogger<AppsCloudP2pSignalingClient> logger) : IP2pSignalingClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<P2pPresenceAck> UpdatePresenceAsync(P2pPresenceUpdate update, CancellationToken ct = default)
    {
        using var response = await cloudClient.SendAuthorizedAsync(
            HttpMethod.Put,
            "api/v1/p2p/presence",
            new
            {
                deviceName = update.DeviceName,
                platform = update.Platform,
                appVersion = update.AppVersion,
                agentMode = update.AgentMode,
                capabilities = update.Capabilities,
                natType = update.NatType.ToString(),
                hasIpv6 = update.HasIpv6,
                protocolVersion = update.ProtocolVersion,
            },
            ct).ConfigureAwait(false);

        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var dto = await ReadJsonAsync<PresenceAckDto>(response, ct).ConfigureAwait(false);
        return new P2pPresenceAck(dto.DeviceId, dto.ServerTimeUtc, dto.TtlSeconds, dto.ObservedIp);
    }

    public async Task RemovePresenceAsync(CancellationToken ct = default)
    {
        using var response = await cloudClient.SendAuthorizedAsync(
            HttpMethod.Delete, "api/v1/p2p/presence", body: null, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && (int)response.StatusCode != 404)
        {
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<P2pPeerInfo>> GetPeersAsync(CancellationToken ct = default)
    {
        using var response = await cloudClient.SendAuthorizedAsync(
            HttpMethod.Get, "api/v1/p2p/peers", body: null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var dto = await ReadJsonAsync<PeersResponseDto>(response, ct).ConfigureAwait(false);
        return
        [
            .. dto.Peers.Select(p => new P2pPeerInfo(
                p.DeviceId,
                p.DeviceName,
                p.Platform,
                p.AppVersion,
                p.AgentMode,
                p.Capabilities ?? [],
                Enum.TryParse<P2pNatType>(p.NatType, ignoreCase: true, out var nat) ? nat : P2pNatType.Unknown,
                p.HasIpv6,
                p.ProtocolVersion,
                p.LastSeenUtc))
        ];
    }

    public async Task<string> SendSignalAsync(
        Guid targetDeviceId,
        Guid sessionId,
        P2pSignalKind kind,
        int keyVersion,
        string nonceBase64,
        string ciphertextBase64,
        CancellationToken ct = default)
    {
        using var response = await cloudClient.SendAuthorizedAsync(
            HttpMethod.Post,
            "api/v1/p2p/signals",
            new
            {
                targetDeviceId,
                sessionId,
                kind = kind.ToString().ToLowerInvariant(),
                keyVersion,
                nonce = nonceBase64,
                ciphertext = ciphertextBase64,
            },
            ct).ConfigureAwait(false);

        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        var dto = await ReadJsonAsync<SendSignalAckDto>(response, ct).ConfigureAwait(false);
        return dto.SignalId;
    }

    public async IAsyncEnumerable<P2pEncryptedSignal> StreamSignalsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        using var response = await cloudClient.SendAuthorizedStreamAsync(
            HttpMethod.Get, "api/v1/p2p/signals/stream", ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        string? currentEvent = null;
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0)
            {
                currentEvent = null;
                continue;
            }
            if (line.StartsWith(':')) continue; // SSE keepalive 注释行

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                currentEvent = line["event:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                && (currentEvent is null || string.Equals(currentEvent, "signal", StringComparison.OrdinalIgnoreCase)))
            {
                var json = line["data:".Length..].Trim();
                if (TryParseSignalEvent(json, out var signal))
                {
                    yield return signal!;
                }
                else
                {
                    logger.LogDebug("忽略无法解析的 P2P SSE 信令帧");
                }
            }
        }
    }

    internal static bool TryParseSignalEvent(string json, out P2pEncryptedSignal? signal)
    {
        signal = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var dto = JsonSerializer.Deserialize<SignalEventDto>(json, Json);
            if (dto is null || string.IsNullOrWhiteSpace(dto.Ciphertext) || string.IsNullOrWhiteSpace(dto.Nonce))
                return false;
            if (!Enum.TryParse<P2pSignalKind>(dto.Kind, ignoreCase: true, out var kind))
                return false;

            signal = new P2pEncryptedSignal(
                dto.SignalId ?? string.Empty,
                dto.FromDeviceId,
                dto.TargetDeviceId,
                dto.SessionId,
                kind,
                dto.KeyVersion,
                dto.Nonce,
                dto.Ciphertext,
                dto.SentAtUtc);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var truncated = body.Length <= 200 ? body : body[..200];
        throw new CloudApiException((int)response.StatusCode, truncated);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(json, Json)
            ?? throw new CloudApiException((int)response.StatusCode, "Empty response body.");
    }

    private sealed record PresenceAckDto(Guid DeviceId, DateTimeOffset ServerTimeUtc, int TtlSeconds, string? ObservedIp);
    private sealed record PeersResponseDto(List<PeerDto> Peers);
    private sealed record PeerDto(
        Guid DeviceId, string DeviceName, string Platform, string AppVersion, string AgentMode,
        List<string>? Capabilities, string NatType, bool HasIpv6, int ProtocolVersion, DateTimeOffset LastSeenUtc);
    private sealed record SendSignalAckDto(string SignalId, bool Delivered);
    private sealed record SignalEventDto(
        string? SignalId, Guid FromDeviceId, Guid TargetDeviceId, Guid SessionId,
        string Kind, int KeyVersion, string Nonce, string Ciphertext, DateTimeOffset SentAtUtc);
}
