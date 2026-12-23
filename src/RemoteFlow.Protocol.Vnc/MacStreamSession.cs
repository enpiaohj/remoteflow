using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// Mac 高速画面（H.264 硬件编码）远程会话：
/// • 网络路径自动复用 <see cref="SessionRequest.Route"/>（直连局域网或经 SSH 跳转主机 / 反向隧道）；
/// • 传输层强制 TLS + 自签证书 SHA-256 指纹钉扎 + DPAPI 加密保存的 256-bit Bearer 令牌；
/// • 解密后的 H.264 Annex-B 帧经本机一次性回环 WebSocket 桥送入 WebView2 WebCodecs 硬件解码器。
/// </summary>
public sealed class MacStreamSession : IRemoteSession, IMacStreamSessionControl
{
    private const byte TypeAuthHello = 0x01;
    private const byte TypeVideoKey = 0x02;
    private const byte TypeVideoDelta = 0x03;
    private const byte TypeClientControl = 0x04;
    private const byte TypeServerEvent = 0x05;
    private const byte TypePing = 0x06;
    private const byte TypePong = 0x07;

    private readonly SessionRequest _request;
    private readonly IMacStreamSecretStore _secretStore;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly MacStreamLoopbackBridge _bridge = new();

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private MacStreamLanUdpReceiver? _udpReceiver;
    private Task? _readLoop;
    private Task? _pingLoop;
    private volatile bool _closing;
    private volatile bool _disposed;
    private int _lastRttMs;
    private long _lastIdrRequestTicks;
    private int _statSamplesLogged;

    public MacStreamSession(
        SessionRequest request,
        IMacStreamSecretStore secretStore,
        ILoggerFactory loggerFactory)
    {
        _request = request;
        _secretStore = secretStore;
        _logger = loggerFactory.CreateLogger<MacStreamSession>();
    }

    public Guid SessionId { get; } = Guid.NewGuid();
    public ProtocolType Protocol => ProtocolType.Vnc;
    public ConnectionProfile Profile => _request.Profile;
    public ConnectionState State { get; private set; } = ConnectionState.Idle;
    public ConnectionErrorCode ErrorCode { get; private set; } = ConnectionErrorCode.None;
    public string? ErrorMessage { get; private set; }
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public string BridgeWebSocketUrl => _bridge.WebSocketUrl;
    public string AgentVersion { get; private set; } = string.Empty;
    public string AgentBuild { get; private set; } = string.Empty;
    public bool IsAgentOutdated => !string.Equals(AgentBuild, MacStreamProtocol.CurrentAgentBuild, StringComparison.Ordinal);
    public bool PreferHevc { get; set; }
    public int InitialMaxWidth { get; set; }
    public int InitialMaxHeight { get; set; }
    public string ActiveCodec { get; private set; } = "h264";
    public string TransportMode { get; private set; } = "TCP";
    public bool ScreenRecordingGranted { get; private set; } = true;
    public bool AccessibilityGranted { get; private set; } = true;
    public int RemoteWidth { get; private set; } = 1440;
    public int RemoteHeight { get; private set; } = 900;
    public int PixelWidth { get; private set; } = 1440;
    public int PixelHeight { get; private set; } = 900;
    public int DisplayCount { get; private set; } = 1;
    public int ActiveDisplay { get; private set; }
    public MacStreamQuality CurrentQuality { get; private set; } = MacStreamQuality.Balanced;
    public long UdpFecRecovered => _udpReceiver?.FecRecoveredCount ?? 0;
    public long UdpLostFrames => _udpReceiver?.LostFrameCount ?? 0;

    public event Action<MacStreamStats>? StatsUpdated;
    public event Action<string>? ClipboardTextReceived;
    public event Action<string, int, int>? CursorShapeReceived;
    public event Action<string, string>? TransportUpdated;
    public event Action<int, int>? VideoSizeUpdated;
    public event Action<string, string>? AgentUpdateAvailable;
    public event Action<string>? NoticeRaised;
    public event Action<bool, bool>? PermissionsUpdated;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_closing || State is ConnectionState.Connecting or ConnectionState.Connected) return;

        var macOpts = Profile.Vnc.MacStream;
        if (!macOpts.IsDeployed)
        {
            Fail(ConnectionErrorCode.ComponentUnavailable, "此连接尚未部署 Mac 高速画面轻代理，请先通过 SSH 一键部署或改用标准 VNC 连接。");
            return;
        }

        SetState(ConnectionState.Connecting);
        CurrentQuality = macOpts.Quality;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycleCts.Token);
        var ct = linked.Token;
        var stage = "TCP 连接";

        try
        {
            var secret = await _secretStore.LoadAsync(Profile.Id, ct).ConfigureAwait(false);
            if (secret is null || string.IsNullOrWhiteSpace(secret.AuthToken))
            {
                Fail(ConnectionErrorCode.CredentialSecretMissing, "未找到此连接的 Mac 轻代理安全令牌，请重新部署 Mac 轻代理。");
                return;
            }

            // 经 SSH 跳转主机时走本地转发端口，否则直连 Mac 轻代理端口并自动检测是否局域网。
            IPAddress? lanIpv4 = null;
            if (_request.Route is null)
                lanIpv4 = await TryResolveLanIpv4Async(Profile.Host.Trim(), ct).ConfigureAwait(false);
            TransportMode = _request.Route is not null
                ? (_request.Route.JumpName.StartsWith("P2P", StringComparison.OrdinalIgnoreCase) ? _request.Route.JumpName : "跳转 TCP")
                : "TCP";

            var endpoint = _request.Route is { } route
                ? await route.OpenAsync(Profile.Host.Trim(), macOpts.StreamPort, ct).ConfigureAwait(false)
                : new RouteEndpoint(lanIpv4?.ToString() ?? Profile.Host.Trim(), macOpts.StreamPort);

            var tcp = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = 1024 * 1024,
                SendBufferSize = 256 * 1024,
            };
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(Profile.Vnc.ConnectTimeoutSeconds, 8)));
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, connectTimeout.Token).ConfigureAwait(false);
            _tcp = tcp;

            stage = "TLS 握手";
            var expectedFp = macOpts.TlsFingerprintSha256.Trim();
            var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, cert, _, _) => ValidatePinnedCertificate(cert, expectedFp));

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "remoteflow-mac.internal",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, connectTimeout.Token).ConfigureAwait(false);
            _ssl = ssl;

            // 启动本机回环二进制 WebSocket 桥：下行零拷贝送 H.264 帧，上行直接收键鼠控制（绕过 WPF UI 线程）。
            _bridge.Start(
                onClientConnected: () => _ = RequestKeyframeAsync(force: true),
                onControlText: SendControlJsonAsync,
                onFrameDropped: () => _ = RequestKeyframeAsync());

            stage = "轻代理认证握手";
            var helloPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                token = secret.AuthToken,
                quality = ToQualityWireName(CurrentQuality),
                displayIndex = ActiveDisplay,
                codec = PreferHevc ? "hevc" : "h264",
                lanUdp = lanIpv4 is not null,
                maxWidth = InitialMaxWidth > 0 ? InitialMaxWidth : (int?)null,
                maxHeight = InitialMaxHeight > 0 ? InitialMaxHeight : (int?)null,
            });
            await WritePacketAsync(TypeAuthHello, NowMicros(), helloPayload, ct).ConfigureAwait(false);

            var (respType, _, respPayload) = await ReadPacketAsync(ssl, connectTimeout.Token).ConfigureAwait(false);
            if (respType != TypeAuthHello)
                throw new InvalidOperationException("Mac 轻代理握手协议响应异常。");

            using var doc = JsonDocument.Parse(respPayload);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            bool screenOk = root.TryGetProperty("screenRecording", out var sEl) && sEl.GetBoolean();
            bool accessOk = root.TryGetProperty("accessibility", out var aEl) && aEl.GetBoolean();
            string? err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() : null;

            if (!ok)
            {
                var reason = string.IsNullOrWhiteSpace(err)
                    ? "Mac 轻代理认证失败，请右键“Mac 高速画面 → 重新接入并同步令牌”后重试。"
                    : $"{err}（请右键“Mac 高速画面 → 重新接入并同步令牌”后重试）";
                Fail(ConnectionErrorCode.AuthenticationFailed, reason);
                return;
            }

            RemoteWidth = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) && w > 0 ? w : 1440;
            RemoteHeight = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) && h > 0 ? h : 900;
            PixelWidth = root.TryGetProperty("pixelWidth", out var pwEl) && pwEl.TryGetInt32(out var pw) && pw > 0 ? pw : RemoteWidth;
            PixelHeight = root.TryGetProperty("pixelHeight", out var phEl) && phEl.TryGetInt32(out var ph) && ph > 0 ? ph : RemoteHeight;
            DisplayCount = root.TryGetProperty("displayCount", out var dEl) && dEl.TryGetInt32(out var dc) ? Math.Max(1, dc) : 1;
            AgentVersion = root.TryGetProperty("agentVersion", out var avEl) ? (avEl.GetString() ?? string.Empty) : string.Empty;
            AgentBuild = root.TryGetProperty("agentBuild", out var abEl) ? (abEl.GetString() ?? string.Empty) : string.Empty;
            ActiveCodec = root.TryGetProperty("codec", out var cEl) && string.Equals(cEl.GetString(), "hevc", StringComparison.OrdinalIgnoreCase)
                ? "hevc"
                : "h264";
            ActiveDisplay = root.TryGetProperty("activeDisplay", out var adEl) && adEl.TryGetInt32(out var ad) ? Math.Max(0, ad) : 0;
            ScreenRecordingGranted = screenOk;
            AccessibilityGranted = accessOk;

            // 若判定为局域网直连且 Mac 返回了加密 UDP 会话参数，异步探测并无感升级为内网 UDP 视频通道。
            if (lanIpv4 is not null
                && root.TryGetProperty("udpPort", out var upEl) && upEl.TryGetInt32(out var udpPort) && udpPort is > 0 and <= 65535
                && root.TryGetProperty("udpSessionId", out var sidEl) && sidEl.TryGetUInt32(out var udpSid) && udpSid != 0
                && root.TryGetProperty("udpKey", out var ukEl) && ukEl.GetString() is { Length: > 0 } udpKeyB64)
            {
                try
                {
                    var keyBytes = Convert.FromBase64String(udpKeyB64);
                    if (keyBytes.Length == 32)
                    {
                        _udpReceiver = new MacStreamLanUdpReceiver(
                            lanIpv4,
                            udpPort,
                            udpSid,
                            keyBytes,
                            onUdpActivated: () =>
                            {
                                TransportMode = "内网 UDP";
                                _logger.LogInformation("Mac 高速画面会话 {SessionId} 已升级为内网加密 UDP 视频通道（UDP {Port}）", SessionId, udpPort);
                                TransportUpdated?.Invoke(TransportMode, ActiveCodec);
                                _ = RequestKeyframeAsync(force: true);
                            },
                            onVideoFrame: (isKey, isHevc, tsUs, payload) =>
                            {
                                _bridge.EnqueueVideoFrame(isKey, tsUs, payload, isHevc);
                            },
                            onFrameLost: () => _ = RequestKeyframeAsync());
                        _udpReceiver.Start();
                    }
                }
                catch { /* UDP 初始化失败自动留在 TLS TCP */ }
            }

            SetState(ConnectionState.Connected);
            PermissionsUpdated?.Invoke(ScreenRecordingGranted, AccessibilityGranted);
            TransportUpdated?.Invoke(TransportMode, ActiveCodec);
            if (IsAgentOutdated)
                AgentUpdateAvailable?.Invoke(string.IsNullOrEmpty(AgentBuild) ? AgentVersion : AgentBuild, MacStreamProtocol.CurrentAgentBuild);

            _logger.LogInformation(
                "Mac 高速画面会话 {SessionId} 已连接（端口 {Port}，路由={Transport}，编码={Codec}，画质={Quality}，显示={DispW}×{DispH}，视频={PixW}×{PixH}，屏幕录制={ScreenOk}，辅助功能={AccessOk}）",
                SessionId, macOpts.StreamPort, TransportMode, ActiveCodec, CurrentQuality, RemoteWidth, RemoteHeight, PixelWidth, PixelHeight, screenOk, accessOk);

            _readLoop = Task.Run(() => ReadLoopAsync(ssl, _lifecycleCts.Token));
            _pingLoop = Task.Run(() => PingLoopAsync(_lifecycleCts.Token));
        }
        catch (OperationCanceledException) when (_closing || _disposed)
        {
            // 用户主动关闭
        }
        catch (AuthenticationException ex)
        {
            Fail(ConnectionErrorCode.ProtocolNegotiationFailed, "Mac 轻代理 TLS 证书指纹校验失败（可能已在 Mac 端重新部署）。请右键“Mac 高速画面 → 重新接入并同步令牌”后重试。", ex);
        }
        catch (SocketException ex)
        {
            Fail(ConnectionErrorCode.NetworkUnreachable, $"无法连接 Mac 轻代理端口 {macOpts.StreamPort}（Mac 可能处于休眠、登录界面或轻代理未启动）。可改用标准 VNC 连接。", ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException)
        {
            _logger.LogWarning(ex, "Mac 高速画面在{Stage}阶段被远端关闭（端口 {Port}）", stage, macOpts.StreamPort);
            var msg = stage == "轻代理认证握手"
                ? "Mac 轻代理在认证握手阶段关闭了连接（可能另一台设备正在同时重连，或本机认证令牌与 Mac 不一致）。请关闭其他设备上的该会话，或右键“Mac 高速画面 → 重新接入并同步令牌”后重试。"
                : $"Mac 轻代理在{stage}阶段被远端关闭（端口 {macOpts.StreamPort}，请确认轻代理正在运行且网络连接 / 跳转转发正常）。";
            Fail(ConnectionErrorCode.RemoteClosed, msg, ex);
        }
        catch (Exception ex)
        {
            Fail(ConnectionErrorCode.Unknown, ex.Message, ex);
        }
    }

    public Task SendControlJsonAsync(string json)
    {
        if (_closing || _disposed || State != ConnectionState.Connected || Profile.Vnc.ViewOnly)
        {
            // 只读模式下仍放行画质/关键帧/权限查询类控制，拦截键鼠和文本输入。
            if (!json.Contains("\"t\":\"cfg\"", StringComparison.Ordinal)
                && !json.Contains("\"t\":\"idr\"", StringComparison.Ordinal)
                && !json.Contains("\"t\":\"open_perm\"", StringComparison.Ordinal)
                && !json.Contains("\"t\":\"restart\"", StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }
        }
        // 内网加密 UDP 就绪时，高频鼠标移动直走加密 UDP（<1ms、零 TCP 队头阻塞）；点击/键盘/配置仍走可靠 TLS TCP。
        if (_udpReceiver is { IsActivated: true } udp
            && json.Contains("\"a\":\"move\"", StringComparison.Ordinal)
            && udp.TrySendControlMove(json))
        {
            return Task.CompletedTask;
        }
        var bytes = Encoding.UTF8.GetBytes(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task SendClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || !Profile.Vnc.ClipboardFromLocal || State != ConnectionState.Connected)
            return Task.CompletedTask;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "clip", s = text });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task SetQualityAsync(MacStreamQuality quality)
    {
        CurrentQuality = quality;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "cfg", quality = ToQualityWireName(quality) });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task SetViewportLimitAsync(int maxWidth, int maxHeight)
    {
        var w = Math.Max(0, maxWidth);
        var h = Math.Max(0, maxHeight);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "cfg", maxW = w, maxH = h });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task SwitchDisplayAsync(int displayIndex)
    {
        ActiveDisplay = Math.Max(0, displayIndex);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "cfg", display = ActiveDisplay });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task RequestKeyframeAsync(bool force = false)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force)
        {
            var prev = Interlocked.Read(ref _lastIdrRequestTicks);
            if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds < 300)
                return Task.CompletedTask;
        }
        Interlocked.Exchange(ref _lastIdrRequestTicks, now);
        var bytes = "{\"t\":\"idr\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task OpenMacPermissionsAsync(bool accessibility = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "open_perm", kind = accessibility ? "access" : "screen" });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task RevealMacAgentInFinderAsync()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { t = "open_perm", kind = "reveal" });
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task FallbackToH264Async()
    {
        ActiveCodec = "h264";
        TransportUpdated?.Invoke(TransportMode, ActiveCodec);
        var bytes = "{\"t\":\"cfg\",\"codec\":\"h264\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task RestartRemoteAgentAsync()
    {
        var bytes = "{\"t\":\"restart\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    private async Task ReadLoopAsync(SslStream ssl, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_closing)
            {
                var (type, tsUs, payload) = await ReadPacketAsync(ssl, ct).ConfigureAwait(false);
                switch (type)
                {
                    case TypeAuthHello:
                        HandleReconfiguredHello(payload);
                        break;
                    case TypeVideoKey:
                        _bridge.EnqueueVideoFrame(isKeyFrame: true, tsUs, payload, isHevc: ActiveCodec == "hevc");
                        break;
                    case TypeVideoDelta:
                        _bridge.EnqueueVideoFrame(isKeyFrame: false, tsUs, payload, isHevc: ActiveCodec == "hevc");
                        break;
                    case TypeServerEvent:
                        HandleServerEvent(payload);
                        break;
                    case TypePong:
                        if (payload.Length == 8)
                        {
                            var sentTicks = BinaryPrimitives.ReadInt64BigEndian(payload);
                            _lastRttMs = (int)Math.Clamp(Stopwatch.GetElapsedTime(sentTicks).TotalMilliseconds, 0, 9999);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _closing) { }
        catch (Exception ex) when (!_closing && !_disposed)
        {
            _logger.LogWarning("Mac 高速画面连接已中断：{ErrorType}", ex.GetType().Name);
            Fail(ConnectionErrorCode.RemoteClosed, "与 Mac 轻代理的连接已中断。", ex);
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            var buf = new byte[8];
            // 连接后 150ms 立即测一次真实 RTT，随后每 2 秒刷新。
            await Task.Delay(150, ct).ConfigureAwait(false);
            BinaryPrimitives.WriteInt64BigEndian(buf, Stopwatch.GetTimestamp());
            await WritePacketSafeAsync(TypePing, NowMicros(), buf).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                BinaryPrimitives.WriteInt64BigEndian(buf, Stopwatch.GetTimestamp());
                await WritePacketSafeAsync(TypePing, NowMicros(), buf).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void HandleReconfiguredHello(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) && w > 0)
                RemoteWidth = w;
            if (root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) && h > 0)
                RemoteHeight = h;
            var pixChanged = false;
            if (root.TryGetProperty("pixelWidth", out var pwEl) && pwEl.TryGetInt32(out var pw) && pw > 0 && pw != PixelWidth)
            {
                PixelWidth = pw;
                pixChanged = true;
            }
            if (root.TryGetProperty("pixelHeight", out var phEl) && phEl.TryGetInt32(out var ph) && ph > 0 && ph != PixelHeight)
            {
                PixelHeight = ph;
                pixChanged = true;
            }
            if (root.TryGetProperty("codec", out var cEl))
            {
                var nextCodec = string.Equals(cEl.GetString(), "hevc", StringComparison.OrdinalIgnoreCase) ? "hevc" : "h264";
                if (!string.Equals(nextCodec, ActiveCodec, StringComparison.Ordinal))
                {
                    ActiveCodec = nextCodec;
                    TransportUpdated?.Invoke(TransportMode, ActiveCodec);
                }
            }
            if (pixChanged)
                VideoSizeUpdated?.Invoke(PixelWidth, PixelHeight);
            _logger.LogInformation(
                "Mac 高速画面流已重配（编码={Codec}，画质={Quality}，视频={PixW}×{PixH}）",
                ActiveCodec, CurrentQuality, PixelWidth, PixelHeight);
        }
        catch { /* 忽略格式异常 */ }
    }

    private void HandleServerEvent(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var t = root.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
            switch (t)
            {
                case "clip":
                    if (Profile.Vnc.ClipboardToLocal && root.TryGetProperty("s", out var sEl))
                    {
                        var text = sEl.GetString();
                        if (!string.IsNullOrEmpty(text)) ClipboardTextReceived?.Invoke(text);
                    }
                    break;
                case "notice":
                    if (root.TryGetProperty("msg", out var mEl) && !string.IsNullOrWhiteSpace(mEl.GetString()))
                        NoticeRaised?.Invoke(mEl.GetString()!);
                    break;
                case "taken_over":
                    var takenMsg = root.TryGetProperty("msg", out var tkEl) && !string.IsNullOrWhiteSpace(tkEl.GetString())
                        ? tkEl.GetString()!
                        : "另一台设备已接管此 Mac 高速画面会话，当前会话已断开。";
                    _logger.LogInformation("Mac 高速画面会话 {SessionId} 已被另一台设备接管，停止自动重连", SessionId);
                    _closing = true;
                    ErrorMessage = takenMsg;
                    try { _lifecycleCts.Cancel(); } catch { }
                    SetState(ConnectionState.Disconnected, ConnectionErrorCode.None, takenMsg);
                    break;
                case "codec":
                    if (root.TryGetProperty("codec", out var cEl2))
                    {
                        ActiveCodec = string.Equals(cEl2.GetString(), "hevc", StringComparison.OrdinalIgnoreCase) ? "hevc" : "h264";
                        TransportUpdated?.Invoke(TransportMode, ActiveCodec);
                    }
                    break;
                case "cur":
                    if (root.TryGetProperty("b64", out var b64El))
                    {
                        var b64 = b64El.GetString();
                        var hx = root.TryGetProperty("hx", out var hxEl) && hxEl.TryGetInt32(out var hxv) ? hxv : 0;
                        var hy = root.TryGetProperty("hy", out var hyEl) && hyEl.TryGetInt32(out var hyv) ? hyv : 0;
                        if (!string.IsNullOrEmpty(b64)) CursorShapeReceived?.Invoke(b64, hx, hy);
                    }
                    break;
                case "stat":
                    var fps = root.TryGetProperty("fps", out var fEl) && fEl.TryGetDouble(out var fv) ? fv : 0;
                    var kbps = root.TryGetProperty("bitrateKbps", out var bEl) && bEl.TryGetInt32(out var bv) ? bv : 0;
                    var drop = root.TryGetProperty("dropped", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                    var encMs = root.TryGetProperty("encMs", out var eEl) && eEl.TryGetDouble(out var ev) ? ev : 0;
                    var w = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : PixelWidth;
                    var h = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : PixelHeight;
                    var sOk = root.TryGetProperty("screenRecording", out var s2) && s2.GetBoolean();
                    var aOk = root.TryGetProperty("accessibility", out var a2) && a2.GetBoolean();
                    if (w > 0 && h > 0 && (w != PixelWidth || h != PixelHeight))
                    {
                        PixelWidth = w;
                        PixelHeight = h;
                        VideoSizeUpdated?.Invoke(PixelWidth, PixelHeight);
                    }
                    if (sOk != ScreenRecordingGranted || aOk != AccessibilityGranted)
                    {
                        ScreenRecordingGranted = sOk;
                        AccessibilityGranted = aOk;
                        PermissionsUpdated?.Invoke(sOk, aOk);
                    }
                    var stats = new MacStreamStats(fps, kbps, drop, _lastRttMs, w, h, sOk, aOk, encMs);
                    if (_statSamplesLogged < 3)
                    {
                        _statSamplesLogged++;
                        _logger.LogInformation(
                            "MacStream 延迟遥测 #{Idx}：{W}×{H} {Fps:0.0}fps 编={EncMs:0.0}ms 网={Rtt}ms 码率={Kbps}kbps 丢帧={Drop} UdpFec={Fec} UdpLost={Lost}",
                            _statSamplesLogged, w, h, fps, encMs, _lastRttMs, kbps, drop,
                            _udpReceiver?.FecRecoveredCount ?? 0, _udpReceiver?.LostFrameCount ?? 0);
                    }
                    StatsUpdated?.Invoke(stats);
                    break;
            }
        }
        catch { /* 忽略畸形事件 */ }
    }

    private async Task WritePacketSafeAsync(byte type, long tsUs, byte[] payload)
    {
        if (_closing || _disposed) return;
        try { await WritePacketAsync(type, tsUs, payload, _lifecycleCts.Token).ConfigureAwait(false); }
        catch { /* 连接已关闭时忽略写入 */ }
    }

    private async Task WritePacketAsync(byte type, long tsUs, byte[] payload, CancellationToken ct)
    {
        var ssl = _ssl;
        if (ssl is null) return;

        var total = 13 + payload.Length;
        var frame = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            frame[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
            BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(5, 8), tsUs);
            payload.CopyTo(frame.AsSpan(13));

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ssl.WriteAsync(frame.AsMemory(0, total), ct).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    internal static async Task<(byte Type, long TimestampUs, byte[] Payload)> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[13];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        byte type = header[0];
        int len = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
        if (len < 0 || len > 16 * 1024 * 1024)
            throw new InvalidDataException($"无效的 Mac 画面帧长度：{len}");
        long tsUs = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(5, 8));
        var payload = len == 0 ? [] : new byte[len];
        if (len > 0)
            await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (type, tsUs, payload);
    }

    internal static bool ValidatePinnedCertificate(X509Certificate? cert, string expectedSha256Hex)
    {
        if (cert is null || string.IsNullOrWhiteSpace(expectedSha256Hex)) return false;
        var actual = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(expectedSha256Hex.Trim().ToUpperInvariant()));
    }

    private static string ToQualityWireName(MacStreamQuality q) => q switch
    {
        MacStreamQuality.Smooth => "smooth",
        MacStreamQuality.Retina => "retina",
        _ => "balanced",
    };

    private static long NowMicros() => Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;

    private static async Task<IPAddress?> TryResolveLanIpv4Async(string host, CancellationToken ct)
    {
        try
        {
            if (IPAddress.TryParse(host, out var direct))
            {
                if (direct.IsIPv4MappedToIPv6) direct = direct.MapToIPv4();
                return direct.AddressFamily == AddressFamily.InterNetwork && MacStreamLanUdpReceiver.IsLanAddress(direct)
                    ? direct
                    : null;
            }
            var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            foreach (var a in addrs)
            {
                var ip = a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
                if (ip.AddressFamily == AddressFamily.InterNetwork && MacStreamLanUdpReceiver.IsLanAddress(ip))
                    return ip;
            }
        }
        catch { /* 域名解析失败不阻断连接 */ }
        return null;
    }

    public async Task DisconnectAsync()
    {
        _closing = true;
        try { _lifecycleCts.Cancel(); } catch { }
        if (_udpReceiver is { } udp)
        {
            _udpReceiver = null;
            try { await udp.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { _ssl?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _ssl = null;
        _tcp = null;
        await _bridge.DisposeAsync().ConfigureAwait(false);
        if (_request.Route is { } route)
        {
            try { await route.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (State != ConnectionState.Closed)
            SetState(ConnectionState.Disconnected);
    }

    public void MarkClosed() => SetState(ConnectionState.Closed);

    private void Fail(ConnectionErrorCode code, string message, Exception? ex = null)
    {
        ErrorCode = code;
        ErrorMessage = message;
        SetState(ConnectionState.Failed, code, message);
    }

    private void SetState(ConnectionState next, ConnectionErrorCode errorCode = ConnectionErrorCode.None, string? message = null)
    {
        if (State == next && message is null) return;
        var prev = State;
        State = next;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(prev, next, errorCode, message));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
        _lifecycleCts.Dispose();
        _writeLock.Dispose();
    }
}
