using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Infrastructure.Security;

namespace RemoteFlow.Infrastructure.Sync;

/// <summary>
/// AppsCloud REST 客户端。<see cref="HttpClient.BaseAddress"/> 由组合根设置为
/// <c>https://host/appscloud/</c>（含 PathBase，末尾斜杠）。
/// </summary>
public sealed class AppsCloudClient(
    HttpClient http,
    CloudEndpoint endpoint,
    ICloudTokenStore tokenStore,
    ILogger<AppsCloudClient> logger) : ICloudClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim _authGate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiry = DateTimeOffset.MinValue;

    public async Task<bool> HasSessionAsync(CancellationToken ct = default) =>
        await tokenStore.GetAsync(ct) is not null;

    public async Task<Guid> GetUserIdAsync(CancellationToken ct = default) =>
        (await tokenStore.GetAsync(ct) ?? throw new CloudAuthRequiredException("Not signed in.")).UserId;

    // ── 账号 ────────────────────────────────────────────────────

    public async Task<CloudRegisterOutcome> RegisterAsync(string email, string password, CancellationToken ct = default)
    {
        var authKey = VaultCryptography.DeriveAuthKey(password, email);
        using var response = await SendAsync(
            HttpMethod.Post, "api/v1/auth/register",
            new { email, password = authKey }, authenticated: false, ct);
        return response.StatusCode switch
        {
            HttpStatusCode.Created => CloudRegisterOutcome.Created,
            HttpStatusCode.Conflict => CloudRegisterOutcome.AlreadyExists,
            _ => throw await ApiError(response),
        };
    }

    public async Task LoginAsync(
        string email, string password, CloudDeviceInfo device, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/auth/login", new
        {
            email,
            password = VaultCryptography.DeriveAuthKey(password, email),
            legacyPassword = VaultCryptography.DeriveLegacyAuthKey(password, email),
            appId = device.AppId,
            clientDeviceId = device.ClientDeviceId,
            deviceName = device.DeviceName,
            platform = device.Platform,
        }, authenticated: false, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }

        var tokens = await ReadAsync<TokenDto>(response, ct);
        var userId = JwtReader.ReadSubject(tokens.AccessToken);
        await tokenStore.SetAsync(
            new CloudSession(tokens.RefreshToken, userId, device.AppId, device.ClientDeviceId), ct);
        SetAccessToken(tokens);
        logger.LogInformation("已登录 AppsCloud，UserId {UserId}", userId);
    }

    /// <summary>
    /// 为远端设备（例如经 SSH 部署的 Mac 轻代理）签发独立的 AppsCloud 设备会话与 RefreshToken，
    /// 不覆盖本机的登录状态与本地 <see cref="ICloudTokenStore"/>；若账号开启了「新设备需批准」，自动通过本机已认证会话批准该远端设备。
    /// </summary>
    public async Task<CloudSession> ProvisionRemoteDeviceSessionAsync(
        string email, string password, CloudDeviceInfo remoteDevice, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/auth/login", new
        {
            email,
            password = VaultCryptography.DeriveAuthKey(password, email),
            legacyPassword = VaultCryptography.DeriveLegacyAuthKey(password, email),
            appId = remoteDevice.AppId,
            clientDeviceId = remoteDevice.ClientDeviceId,
            deviceName = remoteDevice.DeviceName,
            platform = remoteDevice.Platform,
        }, authenticated: false, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }

        var tokens = await ReadAsync<TokenDto>(response, ct);
        var userId = JwtReader.ReadSubject(tokens.AccessToken);

        // 若当前账号启用了「新设备需批准」，立即以当前已批准主控端身份批准该 Mac 轻代理设备，零额外手动步骤。
        try
        {
            var pending = await GetPendingDevicesAsync(ct);
            var target = pending.FirstOrDefault(p =>
                string.Equals(p.ClientDeviceId, remoteDevice.ClientDeviceId, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                await ApproveDeviceAsync(target.DeviceId, ct);
                logger.LogInformation("已自动批准远端 P2P 轻代理设备 {DeviceName}", remoteDevice.DeviceName);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "检查/自动批准远端 P2P 轻代理设备跳过");
        }

        return new CloudSession(tokens.RefreshToken, userId, remoteDevice.AppId, remoteDevice.ClientDeviceId);
    }

    public async Task ChangePasswordAsync(
        string email, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/auth/change-password", new
        {
            currentPassword = VaultCryptography.DeriveAuthKey(currentPassword, email),
            newPassword = VaultCryptography.DeriveAuthKey(newPassword, email),
        }, authenticated: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var session = await tokenStore.GetAsync(ct);
        if (session is not null)
        {
            try
            {
                using var _ = await SendAsync(
                    HttpMethod.Post, "api/v1/auth/logout",
                    new { refreshToken = session.RefreshToken }, authenticated: false, ct);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "云端登出请求失败，仅清除本地会话");
            }
        }

        await tokenStore.ClearAsync(ct);
        _accessToken = null;
        _accessTokenExpiry = DateTimeOffset.MinValue;
    }

    // ── Vault ───────────────────────────────────────────────────

    public async Task<CloudVaultStatus> GetVaultStatusAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "api/v1/vault/status", null, authenticated: true, ct);
        response.EnsureSuccessStatusCode();
        var dto = await ReadAsync<VaultStatusDto>(response, ct);
        return new CloudVaultStatus(
            dto.Exists, dto.CurrentKeyVersion, dto.HasPasswordEnvelope, dto.HasRecoveryEnvelope,
            dto.RequireDeviceApproval, dto.ThisDeviceApproved, dto.VaultId);
    }

    public async Task<bool> BootstrapVaultAsync(
        VaultKeyEnvelope passwordEnvelope, VaultKeyEnvelope recoveryEnvelope,
        bool requireDeviceApproval, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/vault/bootstrap", new
        {
            passwordEnvelope = ToWire(passwordEnvelope),
            recoveryEnvelope = ToWire(recoveryEnvelope),
            requireDeviceApproval,
        }, authenticated: true, ct);
        return response.StatusCode switch
        {
            HttpStatusCode.Created => true,
            HttpStatusCode.Conflict => false,
            _ => throw await ApiError(response),
        };
    }

    public async Task SetRequireApprovalAsync(bool enabled, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Put, "api/v1/vault/require-approval", new { enabled }, authenticated: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }
    }

    public async Task<IReadOnlyList<CloudPendingDevice>> GetPendingDevicesAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, "api/v1/vault/pending-devices", null, authenticated: true, ct);
        response.EnsureSuccessStatusCode();
        var dtos = await ReadAsync<List<PendingDeviceDto>>(response, ct);
        return dtos.ConvertAll(x => new CloudPendingDevice(
            x.DeviceId, x.ClientDeviceId, x.DisplayName, x.Platform, x.LastSeenAt));
    }

    public async Task ApproveDeviceAsync(Guid targetDeviceId, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post, "api/v1/vault/approve-device", new { deviceId = targetDeviceId },
            authenticated: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }
    }

    public async Task ResetVaultAsync(string email, string currentPassword, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            "api/v1/vault/reset",
            new
            {
                currentPassword = VaultCryptography.DeriveAuthKey(currentPassword, email),
                legacyCurrentPassword = VaultCryptography.DeriveLegacyAuthKey(currentPassword, email),
            },
            authenticated: true,
            ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }
    }

    /// <summary>上报本机基础系统信息（资产信息，非机密）。</summary>
    public async Task PutSystemInfoAsync(Core.Diagnostics.SystemInfo info, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Put, "api/v1/devices/system-info", new
        {
            hostName = info.HostName,
            osName = info.OsName,
            osVersion = info.OsVersion,
            architecture = info.Architecture,
            cpuModel = info.CpuModel,
            cpuPhysicalCores = info.CpuPhysicalCores,
            cpuLogicalCores = info.CpuLogicalCores,
            cpuFrequencyMhz = info.CpuFrequencyMhz,
            memoryTotalBytes = info.MemoryTotalBytes,
            memoryAvailableBytes = info.MemoryAvailableBytes,
            diskSummary = info.DiskSummary,
            disks = info.Disks.Select(d => new
            {
                name = d.Name,
                fileSystem = d.FileSystem,
                totalBytes = d.TotalBytes,
                freeBytes = d.FreeBytes,
            }).ToList(),
            primaryIpv4 = info.PrimaryIpv4,
            currentUser = info.CurrentUser,
            timeZone = info.TimeZone,
            uptimeSeconds = info.UptimeSeconds,
            screenSummary = info.ScreenSummary,
            runtimeVersion = info.RuntimeVersion,
            clientVersion = info.ClientVersion,
        }, authenticated: true, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            throw await ApiError(response);
        }
    }

    public async Task<VaultKeyEnvelope?> GetVaultEnvelopeAsync(string kind, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, $"api/v1/vault/envelope/{kind}", null, authenticated: true, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var dto = await ReadAsync<VaultEnvelopeDto>(response, ct);
        return new VaultKeyEnvelope(
            dto.Kind, dto.Algorithm, B64(dto.WrappedKey), B64(dto.Nonce), B64(dto.Salt), dto.Iterations);
    }

    public async Task PutVaultEnvelopeAsync(VaultKeyEnvelope envelope, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Put, $"api/v1/vault/envelope/{envelope.Kind}", ToWire(envelope), authenticated: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }
    }

    // ── Sync ────────────────────────────────────────────────────

    public async Task<SyncPushResponse> PushAsync(
        IReadOnlyList<SyncPushOperation> operations, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/sync/push", new
        {
            operations = operations.Select(op => new
            {
                operationId = op.OperationId,
                operationType = op.OperationType.ToString(),
                entityType = op.EntityType,
                entityId = op.EntityId,
                baseVersion = op.BaseVersion,
                keyVersion = op.KeyVersion,
                schemaVersion = op.SchemaVersion,
                ciphertext = op.Ciphertext is null ? null : Convert.ToBase64String(op.Ciphertext),
                nonce = op.Nonce is null ? null : Convert.ToBase64String(op.Nonce),
            }).ToList(),
        }, authenticated: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ApiError(response);
        }

        var dto = await ReadAsync<PushResponseDto>(response, ct);
        return new SyncPushResponse(
            dto.StreamRevision,
            dto.Results.ConvertAll(r => new SyncPushOperationResult(
                r.OperationId,
                Enum.Parse<SyncPushStatus>(r.Status),
                r.EntityType,
                r.EntityId,
                r.Version,
                r.Revision,
                r.Server is null
                    ? null
                    : new SyncServerEntity(
                        r.Server.EntityType, r.Server.EntityId, r.Server.Version, r.Server.Revision,
                        r.Server.KeyVersion, r.Server.SchemaVersion, r.Server.Deleted,
                        NullableB64(r.Server.Ciphertext), NullableB64(r.Server.Nonce)))));
    }

    public async Task<SyncPullPage> PullAsync(long cursor, int limit, CancellationToken ct = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, $"api/v1/sync/pull?cursor={cursor}&limit={limit}", null, authenticated: true, ct);
        response.EnsureSuccessStatusCode();
        var dto = await ReadAsync<PullPageDto>(response, ct);
        return new SyncPullPage(
            dto.Changes.ConvertAll(c => new SyncPulledChange(
                c.EntityType, c.EntityId, c.Version, c.Revision, c.KeyVersion, c.SchemaVersion,
                c.Deleted, NullableB64(c.Ciphertext), NullableB64(c.Nonce))),
            dto.NextCursor,
            dto.HasMore);
    }

    // ── Token 生命周期 ─────────────────────────────────────────

    internal async Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpMethod method, string path, object? body, CancellationToken ct) =>
        await SendAsync(method, path, body, authenticated: true, ct);

    internal async Task<HttpResponseMessage> SendAuthorizedStreamAsync(
        HttpMethod method, string path, CancellationToken ct)
    {
        var response = await SendStreamOnceAsync(method, path, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await RefreshAccessTokenAsync(force: true, ct);
            response = await SendStreamOnceAsync(method, path, ct);
        }
        return response;
    }

    private async Task<HttpResponseMessage> SendStreamOnceAsync(
        HttpMethod method, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(endpoint.RequireBase(), path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var token = await GetAccessTokenAsync(ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, bool authenticated, CancellationToken ct)
    {
        var response = await SendOnceAsync(method, path, body, authenticated, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized && authenticated)
        {
            response.Dispose();
            await RefreshAccessTokenAsync(force: true, ct);
            response = await SendOnceAsync(method, path, body, authenticated: true, ct);
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, string path, object? body, bool authenticated, CancellationToken ct,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(endpoint.RequireBase(), path));
        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        }

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("X-Idempotency-Key", idempotencyKey);
        }

        if (authenticated)
        {
            var token = await GetAccessTokenAsync(ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await http.SendAsync(request, ct);
    }

    /// <summary>读取当前内存缓存的 AccessToken（供 Windows 常驻服务与主界面交接免刷新复用）。</summary>
    public (string? AccessToken, DateTimeOffset ExpiresAt) TryGetCachedAccessToken()
    {
        var token = _accessToken;
        var expiry = _accessTokenExpiry;
        if (!string.IsNullOrWhiteSpace(token) && expiry > DateTimeOffset.UtcNow.AddSeconds(30))
            return (token, expiry);
        return (null, DateTimeOffset.MinValue);
    }

    /// <summary>注入对端进程移交的仍在有效期内的 AccessToken，避免主界面与后台服务交接时多余轮换 RefreshToken。</summary>
    public void SeedAccessToken(string? accessToken, DateTimeOffset expiresAt)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || expiresAt <= DateTimeOffset.UtcNow.AddSeconds(30))
            return;
        if (expiresAt > _accessTokenExpiry)
        {
            _accessToken = accessToken;
            _accessTokenExpiry = expiresAt;
        }
    }

    /// <summary>等待当前正在进行的 RefreshToken 轮换完成并落盘后再返回（交接租约前调用，绝不截断在途刷新）。</summary>
    public async Task WaitPendingRefreshAsync(CancellationToken ct = default)
    {
        await _authGate.WaitAsync(ct).ConfigureAwait(false);
        _authGate.Release();
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && _accessTokenExpiry > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            return _accessToken;
        }

        return await RefreshAccessTokenAsync(force: false, ct);
    }

    private async Task<string> RefreshAccessTokenAsync(bool force, CancellationToken ct)
    {
        await _authGate.WaitAsync(ct);
        try
        {
            if (!force && _accessToken is not null && _accessTokenExpiry > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return _accessToken;
            }

            var session = await tokenStore.GetAsync(ct)
                ?? throw new CloudAuthRequiredException("No stored AppsCloud session.");

            // 一旦进入实际刷新，使用独立的 12 秒超时令牌（不随调用方 _hostCts / 页面取消而中断），
            // 确保服务端已提交的 RefreshToken 轮换回包必定被完整接收并写入本地保险库，
            // 彻底杜绝“服务端已轮换 T1→T2、客户端中途取消丢失 T2、下次重放 T1 触发整族吊销”！
            using var refreshCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var refreshCt = refreshCts.Token;

            for (var staleRetry = 0; staleRetry < 2; staleRetry++)
            {
                // 单次刷新绑定唯一 X-Idempotency-Key：若首次请求在服务端已提交轮换但回包因弱网超时丢失，
                // 重试携带相同 Key 可命中 AppsCloud 30 秒幂等宽限窗，避免误触发刷新令牌整族吊销。
                var retryKey = Guid.NewGuid().ToString("N");
                HttpResponseMessage response;
                try
                {
                    response = await SendOnceAsync(
                        HttpMethod.Post, "api/v1/auth/refresh",
                        new { refreshToken = session.RefreshToken }, authenticated: false, refreshCt,
                        idempotencyKey: retryKey);
                }
                catch (Exception ex) when (!refreshCt.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
                {
                    await Task.Delay(300, refreshCt);
                    response = await SendOnceAsync(
                        HttpMethod.Post, "api/v1/auth/refresh",
                        new { refreshToken = session.RefreshToken }, authenticated: false, refreshCt,
                        idempotencyKey: retryKey);
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        // 自愈检查：若在本次刷新途中已有其他路径（如常驻服务交接）写入更新的 RefreshToken，
                        // 用最新令牌再试一次，切忌误删已经更新的云端会话！
                        var latest = await tokenStore.GetAsync(CancellationToken.None);
                        if (staleRetry == 0 && latest is not null
                            && !string.Equals(latest.RefreshToken, session.RefreshToken, StringComparison.Ordinal))
                        {
                            session = latest;
                            continue;
                        }

                        // 仅当存储里仍是刚才被拒的那枚旧令牌时才清理，避免覆盖并发写入的新会话。
                        if (latest is null || string.Equals(latest.RefreshToken, session.RefreshToken, StringComparison.Ordinal))
                        {
                            await tokenStore.ClearAsync(CancellationToken.None);
                        }
                        throw new CloudAuthRequiredException("AppsCloud refresh token was rejected.");
                    }

                    response.EnsureSuccessStatusCode();
                    var tokens = await ReadAsync<TokenDto>(response, refreshCt);
                    // 刷新令牌未轮换时不重写保险库：每次刷新访问令牌都整份重写 vault.dat 没有意义。
                    if (!string.Equals(tokens.RefreshToken, session.RefreshToken, StringComparison.Ordinal))
                    {
                        await tokenStore.SetAsync(session with { RefreshToken = tokens.RefreshToken }, CancellationToken.None);
                    }

                    SetAccessToken(tokens);
                    return _accessToken!;
                }
            }

            throw new CloudAuthRequiredException("AppsCloud refresh token was rejected.");
        }
        finally
        {
            _authGate.Release();
        }
    }

    private void SetAccessToken(TokenDto tokens)
    {
        _accessToken = tokens.AccessToken;
        _accessTokenExpiry = tokens.ExpiresAt;
    }

    // ── 辅助 ────────────────────────────────────────────────────

    private static object ToWire(VaultKeyEnvelope e) => new
    {
        algorithm = e.Algorithm,
        wrappedKey = Convert.ToBase64String(e.WrappedKey),
        nonce = Convert.ToBase64String(e.Nonce),
        salt = Convert.ToBase64String(e.Salt),
        iterations = e.Iterations,
    };

    private static byte[] B64(string value) => Convert.FromBase64String(value);

    private static byte[]? NullableB64(string? value) =>
        string.IsNullOrEmpty(value) ? null : Convert.FromBase64String(value);

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var json = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(json, Json)
            ?? throw new CloudApiException((int)response.StatusCode, "Empty response body.");
    }

    private static async Task<CloudApiException> ApiError(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return new CloudApiException(
            (int)response.StatusCode, ReadProblemMessage(body) ?? Truncate(body, 200));
    }

    /// <summary>
    /// 从 RFC 7807 ProblemDetails 里取一句人读的说明：优先第一条字段校验错误，其次 <c>detail</c>，
    /// 再次 <c>title</c>。解析不出则返回 null，由调用方回退到截断的原文。
    /// </summary>
    private static string? ReadProblemMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    if (field.Value.ValueKind == JsonValueKind.Array
                        && field.Value.GetArrayLength() > 0
                        && field.Value[0].GetString() is { Length: > 0 } message)
                    {
                        return message;
                    }
                }
            }

            foreach (var key in (ReadOnlySpan<string>)["detail", "title"])
            {
                if (doc.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } text)
                {
                    return text;
                }
            }
        }
        catch (JsonException)
        {
            // 不是 JSON —— 交回调用方按原文处理。
        }

        return null;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    // ── 线格 DTO ───────────────────────────────────────────────

    private sealed record TokenDto(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);
    private sealed record VaultStatusDto(
        bool Exists, int? CurrentKeyVersion, bool HasPasswordEnvelope, bool HasRecoveryEnvelope,
        bool RequireDeviceApproval, bool ThisDeviceApproved, Guid? VaultId);
    private sealed record VaultEnvelopeDto(
        string Kind, int KeyVersion, string Algorithm, string WrappedKey, string Nonce, string Salt, int Iterations);
    private sealed record PendingDeviceDto(
        Guid DeviceId, string ClientDeviceId, string DisplayName, string Platform, DateTimeOffset LastSeenAt);
    private sealed record PushResponseDto(long StreamRevision, List<PushResultDto> Results);
    private sealed record PushResultDto(
        string OperationId, string Status, string EntityType, string EntityId,
        long? Version, long? Revision, ServerEntityDto? Server);
    private sealed record ServerEntityDto(
        string EntityType, string EntityId, long Version, long Revision, int KeyVersion, int SchemaVersion,
        bool Deleted, string? Ciphertext, string? Nonce);
    private sealed record PullPageDto(List<PullChangeDto> Changes, long NextCursor, bool HasMore);
    private sealed record PullChangeDto(
        string EntityType, string EntityId, long Version, long Revision, int KeyVersion, int SchemaVersion,
        bool Deleted, string? Ciphertext, string? Nonce);
}
