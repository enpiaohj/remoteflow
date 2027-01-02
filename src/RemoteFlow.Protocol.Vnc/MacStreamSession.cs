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
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.P2p;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// Mac 高速画面（H.264 硬件编码）远程会话：
/// • 网络路径自动复用 <see cref="SessionRequest.Route"/>（直连局域网或经 SSH 跳转主机 / 反向隧道）；
/// • 传输层强制 TLS + 自签证书 SHA-256 指纹钉扎 + DPAPI 加密保存的 256-bit Bearer 令牌；
/// • 解密后的 H.264 Annex-B 帧经本机一次性回环 WebSocket 桥送入 WebView2 WebCodecs 硬件解码器。
/// </summary>
public sealed class MacStreamSession : IRemoteSession, IMacStreamSessionControl, IConnectNoticeSource
{
    private const byte TypeAuthHello = 0x01;
    private const byte TypeVideoKey = 0x02;
    private const byte TypeVideoDelta = 0x03;
    private const byte TypeClientControl = 0x04;
    private const byte TypeServerEvent = 0x05;
    private const byte TypePing = 0x06;
    private const byte TypePong = 0x07;
    private const byte TypeAudioFrame = 0x08;
    private const byte TypeMicAudioFrame = 0x09;

    private readonly SessionRequest _request;
    private readonly IMacStreamSecretStore? _secretStore;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _fileWriteLock = new(1, 1);
    private readonly object _tcpMoveLock = new();
    private string? _pendingTcpMoveJson;
    private bool _tcpMoveDraining;
    private readonly MacStreamLoopbackBridge _bridge = new();
    private readonly ClipboardFileBatchReceiver _clipFiles = new();
    private readonly WinStreamWireCodec.VideoFrameAssembler _p2pAssembler = new();
    private readonly TaskCompletionSource<bool> _p2pHelloAckTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private MacStreamLanUdpReceiver? _udpReceiver;
    private P2pSessionRoute? _p2pNativeRoute;
    private P2pReliableMux.P2pMuxStream? _p2pCtlStream;
    private P2pReliableMux.P2pMuxStream? _p2pFileStream;
    private Task? _readLoop;
    private Task? _fileReadLoop;
    private Task? _pingLoop;
    private string? _p2pFallbackReason;
    private volatile bool _closing;
    private volatile bool _disposed;
    private int _lastRttMs;
    private long _lastIdrRequestTicks;
    private int _statSamplesLogged;
    private uint _fastInputSeq;
    private bool _supportsFastInputSeq;
    private bool _p2pWaitingForVideoKey = true;

    public MacStreamSession(
        SessionRequest request,
        IMacStreamSecretStore? secretStore,
        ILoggerFactory loggerFactory)
    {
        _request = request;
        _secretStore = secretStore;
        _logger = loggerFactory.CreateLogger<MacStreamSession>();
        _clipFiles.ProgressChanged += msg => FileTransferNoticeReceived?.Invoke(msg);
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
    public int ClientViewportWidth { get; private set; }
    public int ClientViewportHeight { get; private set; }
    public double ClientScaleFactor { get; private set; } = 1.0;
    public string ActiveCodec { get; private set; } = "h264";
    public string TransportMode { get; private set; } = "TCP";
    public string? TransportEndpoint { get; private set; }
    public bool ScreenRecordingGranted { get; private set; } = true;
    public bool AccessibilityGranted { get; private set; } = true;
    public int RemoteWidth { get; private set; } = 1440;
    public int RemoteHeight { get; private set; } = 900;
    public int PixelWidth { get; private set; } = 1440;
    public int PixelHeight { get; private set; } = 900;
    public int DisplayCount { get; private set; } = 1;
    public int ActiveDisplay { get; private set; }
    public MacStreamQuality CurrentQuality { get; private set; } = MacStreamQuality.Balanced;
    public int TargetFps { get; private set; }
    /// <summary>仅限制本次会话协商的采集帧率，保留连接配置中的自动档或用户选择。</summary>
    public int ClientMaxFps { get; set; }
    internal int RequestedFps => ClientMaxFps > 0 && (TargetFps == 0 || TargetFps > ClientMaxFps)
        ? ClientMaxFps : TargetFps;
    /// <summary>远端 Mac 轻代理实际协商的采集帧率上限（受物理屏幕刷新率夹紧，如 60Hz 屏返回 60）。</summary>
    public int NegotiatedMaxFps { get; private set; }
    public bool SingleLayerHighRefresh { get; private set; }
    public bool AdaptResolution { get; private set; } = true;
    public long UdpFecRecovered => (_udpReceiver?.FecRecoveredCount ?? 0) + _p2pAssembler.FecRecoveredCount;
    public long UdpLostFrames => (_udpReceiver?.LostFrameCount ?? 0) + _p2pAssembler.LostFrameCount;

    public event Action<MacStreamStats>? StatsUpdated;
    public event Action<string>? ClipboardTextReceived;
    public event Action<byte[]>? ClipboardImageReceived;
    public event Action<IReadOnlyList<string>>? ClipboardFilesReceived;
    public event Action<string>? FileTransferNoticeReceived;
    /// <summary>远端 Mac 桌面实时音频包（0x51 48kHz 立体声 IMA-ADPCM 20ms 帧）。</summary>
    public event Action<ReadOnlyMemory<byte>>? AudioPacketReceived;
    public bool IsAudioMuted { get; private set; }
    public bool IsMicEnabled { get; private set; }
    /// <summary>远端 Mac 虚拟麦克风状态回执（ready, canInstall, deviceName, message）。</summary>
    public event Action<bool, bool, string, string>? MicStatusChanged;
    /// <summary>远端 Mac 一键安装虚拟麦克风驱动完成回执（ok, deviceName, message）。</summary>
    public event Action<bool, string, string>? MicInstallCompleted;
    public event Action<string, int, int>? CursorShapeReceived;
    public event Action<string, string>? TransportUpdated;
    public event Action<int, int>? VideoSizeUpdated;
    public event Action<string, string>? AgentUpdateAvailable;
    public event Action<string>? NoticeRaised;
    public event Action<bool, bool>? PermissionsUpdated;
    /// <summary>无损 RGB 静态补丁控制消息原始 JSON（"patch" / "patch_clear" / "patch_erase"），直通前端 WebGL2 补丁层。</summary>
    public event Action<string>? PatchMessageReceived;

    private string _connectNotice = string.Empty;
    public string ConnectNotice => _connectNotice;
    public event EventHandler? ConnectNoticeChanged;

    private void SetConnectNotice(string notice)
    {
        if (string.Equals(_connectNotice, notice, StringComparison.Ordinal)) return;
        _connectNotice = notice;
        ConnectNoticeChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_closing || State is ConnectionState.Connecting or ConnectionState.Connected) return;

        var macOpts = Profile.Vnc.MacStream;
        var isP2pRouteRequest = _request.Route is LazyP2pSessionRoute or P2pSessionRoute;
        if (!macOpts.IsDeployed && !isP2pRouteRequest)
        {
            Fail(ConnectionErrorCode.ComponentUnavailable, "此连接尚未部署 Mac 高速画面轻代理，请先通过 SSH 一键部署或改用标准 VNC 连接。");
            return;
        }

        SetState(ConnectionState.Connecting);
        CurrentQuality = macOpts.Quality;
        TargetFps = MacStreamProtocol.NormalizeRefreshRate(macOpts.TargetFps);
        SingleLayerHighRefresh = macOpts.SingleLayerHighRefresh;
        AdaptResolution = macOpts.AdaptResolution;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycleCts.Token);
        var ct = linked.Token;
        var stage = "TCP 连接";
        ISessionRoute? classicRoute = _request.Route;

        try
        {
            // ── 路径 A：原生 P2P 加密 UDP + XOR FEC + 可靠控制流（macstream-ctl）──
            // 绕过 TCP-over-UDP 队头阻塞，且无需额外证书钉扎/令牌（由同账号 Vault E2EE 端到端认证保护）。
            if (isP2pRouteRequest)
            {
                var p2pConnected = await TryConnectNativeP2pAsync(macOpts, ct).ConfigureAwait(false);
                if (p2pConnected || _closing || _disposed || State is ConnectionState.Failed or ConnectionState.Disconnected)
                    return;

                // 混合托管 Mac：若 P2P 打洞暂不可达（离线 / 双对称 NAT / 未登录），自动无感切至局域网 / SSH 跳转高速通道。
                if (_request.Route is LazyP2pSessionRoute { HasClassicFallback: true } hybridRoute && macOpts.IsDeployed)
                {
                    SetConnectNotice("P2P 直连暂不可达，正在自动切换至 SSH 隧道 / 内网高速通道…");
                    classicRoute = await hybridRoute.OpenClassicFallbackRouteAsync(ct).ConfigureAwait(false);
                }
                else if (!macOpts.IsDeployed)
                {
                    Fail(ConnectionErrorCode.ProtocolNegotiationFailed, "远端 Mac 轻代理版本较旧，请先通过 SSH 更新 Mac 轻代理到最新版本，或改用标准 VNC。");
                    return;
                }
            }

            var secret = _secretStore is not null ? await _secretStore.LoadAsync(Profile.Id, ct).ConfigureAwait(false) : null;
            if (secret is null || string.IsNullOrWhiteSpace(secret.AuthToken))
            {
                Fail(ConnectionErrorCode.CredentialSecretMissing, "未找到此连接的 Mac 轻代理安全令牌，请重新部署 Mac 轻代理。");
                return;
            }

            // 经 SSH 跳转主机 / P2P 直连时走本地转发端口，否则直连 Mac 轻代理端口并自动检测是否局域网。
            IPAddress? lanIpv4 = null;
            var isP2pRoute = classicRoute is Core.P2p.LazyP2pSessionRoute
                || (classicRoute?.JumpName.StartsWith("P2P", StringComparison.OrdinalIgnoreCase) ?? false);
            if (classicRoute is null)
            {
                SetConnectNotice("正在连接 Mac 高速画面轻代理…");
                lanIpv4 = await TryResolveLanIpv4Async(Profile.Host.Trim(), ct).ConfigureAwait(false);
            }
            else if (isP2pRoute)
            {
                SetConnectNotice("正在建立点对点加密通道…");
            }
            else
            {
                SetConnectNotice($"正在经“{classicRoute.JumpName}”建立高速隧道…");
            }

            TransportMode = classicRoute is not null
                ? (isP2pRoute ? "P2P 加密" : "SSH 隧道")
                : "内网直连";
            TransportEndpoint = classicRoute is not null
                ? (string.IsNullOrWhiteSpace(classicRoute.RouteAddress) ? classicRoute.JumpName : $"{classicRoute.JumpName}（{classicRoute.RouteAddress}）")
                : $"{(lanIpv4?.ToString() ?? Profile.Host.Trim())}:{macOpts.StreamPort}";

            var endpoint = classicRoute is { } route
                ? await route.OpenAsync(Profile.Host.Trim(), macOpts.StreamPort, ct).ConfigureAwait(false)
                : new RouteEndpoint(lanIpv4?.ToString() ?? Profile.Host.Trim(), macOpts.StreamPort);

            var tcp = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = 1024 * 1024,
                SendBufferSize = 256 * 1024,
            };
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // 若刚经历 P2P 直连失败回落到私网直连（未配 SSH 跳转），局域网正常 <5ms 即达，用 3 秒快速失败避免干等 15 秒。
            var effectiveTimeoutSec = (!string.IsNullOrEmpty(_p2pFallbackReason) && classicRoute is null && lanIpv4 is not null)
                ? 3
                : Math.Max(Profile.Vnc.ConnectTimeoutSeconds, 8);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, connectTimeout.Token).ConfigureAwait(false);
            _tcp = tcp;

            stage = "TLS 握手";
            SetConnectNotice("正在建立 TLS 加密连接…");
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
            SetConnectNotice("正在与 Mac 轻代理握手画面…");
            var helloPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                token = secret.AuthToken,
                quality = ToQualityWireName(CurrentQuality),
                displayIndex = ActiveDisplay,
                codec = PreferHevc ? "hevc" : "h264",
                lanUdp = lanIpv4 is not null,
                fps = RequestedFps,
                singleLayer = SingleLayerHighRefresh,
                adaptRes = AdaptResolution,
                vpW = ClientViewportWidth > 0 ? ClientViewportWidth : (int?)null,
                vpH = ClientViewportHeight > 0 ? ClientViewportHeight : (int?)null,
                scale = Math.Round(ClientScaleFactor, 2),
                maxWidth = InitialMaxWidth > 0 ? InitialMaxWidth : (int?)null,
                maxHeight = InitialMaxHeight > 0 ? InitialMaxHeight : (int?)null,
            });
            await WritePacketAsync(TypeAuthHello, NowMicros(), helloPayload, ct).ConfigureAwait(false);

            // 兼容旧版轻代理（0.2.0-r15/r16）在极速 M 系列 Mac 上 startCapture 首帧视频/音频抢在 authHello 前发出的竞态：
            // 在超时预算内跳过抢跑的非握手帧（视频/音频/事件），等待真正的 TypeAuthHello 响应。
            byte respType = 0;
            byte[] respPayload = [];
            for (int attempt = 0; attempt < 64; attempt++)
            {
                (respType, _, respPayload) = await ReadPacketAsync(ssl, connectTimeout.Token).ConfigureAwait(false);
                if (respType == TypeAuthHello)
                    break;
                if (respType is TypeVideoKey or TypeVideoDelta or TypeServerEvent or TypePong or TypeAudioFrame)
                {
                    _logger.LogDebug("Mac 轻代理握手阶段跳过抢跑帧 0x{FrameType:X2}（第 {Attempt} 次）", respType, attempt + 1);
                    continue;
                }
                break;
            }
            if (respType != TypeAuthHello)
            {
                _logger.LogWarning("Mac 轻代理握手收到异常报文类型：0x{FrameType:X2}（载荷 {Len} 字节）", respType, respPayload.Length);
                throw new InvalidOperationException("Mac 轻代理握手协议响应异常。");
            }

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
                                // 切换至内网 UDP 前排空旧 TLS 通道的在途 P 帧并强制等待首个 UDP IDR，防止跨通道参考错位花屏。
                                _bridge.ResetForKeyframe();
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

            SetConnectNotice(string.Empty);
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
        catch (OperationCanceledException) when (_closing || _disposed || cancellationToken.IsCancellationRequested)
        {
            // 用户主动关闭或取消
        }
        catch (OperationCanceledException ex)
        {
            var timeoutSec = (!string.IsNullOrEmpty(_p2pFallbackReason) && classicRoute is null)
                ? 3
                : Math.Max(Profile.Vnc.ConnectTimeoutSeconds, 8);
            string msg;
            if (!string.IsNullOrEmpty(_p2pFallbackReason) && classicRoute is null)
            {
                msg = $"{_p2pFallbackReason}\n（自动回落局域网直连 {Profile.Host}:{macOpts.StreamPort} 亦未连通，当前未配置 SSH 跳转主机。）";
            }
            else if (classicRoute is null)
            {
                msg = $"连接 Mac 轻代理 {Profile.Host}:{macOpts.StreamPort} 超时（{timeoutSec} 秒）。当前未配置 SSH 跳转主机；若不在同一局域网，请在连接设置中指定跳转主机，或开启跨网 P2P 自动优选直连。";
            }
            else
            {
                msg = $"经“{classicRoute.JumpName}”在{stage}阶段连接 Mac 轻代理超时（{timeoutSec} 秒），请确认 Mac 未休眠且轻代理运行中。";
            }
            Fail(ConnectionErrorCode.Timeout, msg, ex);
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
        // 原生 P2P 模式：高频鼠标移动、滚轮与关键帧请求直走原始加密 UDP (0x53) 零队头阻塞；
        // Mac 轻代理 >= 0.2.0-r26 支持 _s 幂等去重时，鼠标点击（down/up）采用「UDP 0x53 极速通道 + ctlStream 可靠兜底」双发；
        // 键盘事件（"t":"key"）严格单走可靠有序控制流 ctlStream，杜绝公网 UDP 抖动/乱序把 Shift 与标点（？/?）颠倒引发百度等输入法状态错乱。
        if (_p2pNativeRoute is not null && _p2pCtlStream is not null)
        {
            if (json.Contains("\"a\":\"move\"", StringComparison.Ordinal)
                || json.Contains("\"t\":\"wheel\"", StringComparison.Ordinal)
                || json.Contains("\"t\":\"idr\"", StringComparison.Ordinal))
            {
                return SendP2pRawControlMoveAsync(json);
            }
            if (_supportsFastInputSeq && json.Contains("\"t\":\"mouse\"", StringComparison.Ordinal))
            {
                var seq = Interlocked.Increment(ref _fastInputSeq);
                if (seq == 0) seq = Interlocked.Increment(ref _fastInputSeq);
                var tagged = InjectInputSeq(json, seq);
                _ = SendP2pRawControlMoveAsync(tagged);
                return WriteP2pControlLineSafeAsync(tagged);
            }
            return WriteP2pControlLineSafeAsync(json);
        }

        // 内网加密 UDP 就绪时，高频鼠标移动直走加密 UDP（<1ms、零 TCP 队头阻塞）；点击/键盘/配置仍走可靠 TLS TCP。
        var isMouseMove = json.Contains("\"a\":\"move\"", StringComparison.Ordinal);
        if (_udpReceiver is { IsActivated: true } udp
            && isMouseMove
            && udp.TrySendControlMove(json))
        {
            return Task.CompletedTask;
        }
        // SSH 隧道 / 纯 TLS TCP 下对高频鼠标移动做最新坐标合并（Coalescing）：
        // 绝不让上百个历史 move 包排队占满 _writeLock / SSH 窗口而拖慢随后的右键点击！
        if (isMouseMove)
        {
            var startDrain = false;
            lock (_tcpMoveLock)
            {
                _pendingTcpMoveJson = json;
                if (!_tcpMoveDraining)
                {
                    _tcpMoveDraining = true;
                    startDrain = true;
                }
            }
            if (startDrain)
                _ = DrainCoalescedTcpMovesAsync();
            return Task.CompletedTask;
        }
        // 点击 / 键盘 / 滚轮优先直发：顺带清空尚未发出的陈旧 move（down/up/wheel 本身已携带最新精确坐标）。
        lock (_tcpMoveLock) { _pendingTcpMoveJson = null; }
        var bytes = Encoding.UTF8.GetBytes(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    private async Task DrainCoalescedTcpMovesAsync()
    {
        try
        {
            while (!_closing && !_disposed)
            {
                string? next;
                lock (_tcpMoveLock)
                {
                    next = _pendingTcpMoveJson;
                    _pendingTcpMoveJson = null;
                    if (next is null)
                    {
                        _tcpMoveDraining = false;
                        return;
                    }
                }
                await WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(next)).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_tcpMoveLock)
            {
                _tcpMoveDraining = false;
                if (_pendingTcpMoveJson is not null && !_closing && !_disposed)
                {
                    _tcpMoveDraining = true;
                    _ = DrainCoalescedTcpMovesAsync();
                }
            }
        }
    }

    public Task SendClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || Profile.Vnc.ViewOnly || State != ConnectionState.Connected)
            return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { t = "clip", s = text });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SendClipboardTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > 256 * 1024
            || Profile.Vnc.ViewOnly || State != ConnectionState.Connected)
            return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { t = "clip", s = text });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SendClipboardImagePngAsync(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > 2 * 1024 * 1024
            || Profile.Vnc.ViewOnly || State != ConnectionState.Connected)
            return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { t = "clip_img", d = Convert.ToBase64String(pngBytes) });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SendClipboardFilesAsync(IReadOnlyList<string> filePaths, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (Profile.Vnc.ViewOnly || State != ConnectionState.Connected || filePaths is not { Count: > 0 })
            return Task.CompletedTask;
        if (_p2pFileStream is { } fileStream)
            return ClipboardFileStreamCodec.SendFilesBinaryAsync(filePaths, fileStream, _fileWriteLock, onProgress, ct);
        return ClipboardFileSender.SendFilesAsync(filePaths, (obj, token) =>
        {
            var json = JsonSerializer.Serialize(obj);
            if (_p2pCtlStream is not null) return WriteP2pControlLineReliableAsync(json, token);
            return WritePacketReliableAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json), token);
        }, onProgress, ct);
    }

    public async Task SendFileToRemoteDesktopAsync(string filePath, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (Profile.Vnc.ViewOnly || State != ConnectionState.Connected || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var info = new FileInfo(filePath);
        const long maxSize = 2L * 1024 * 1024 * 1024;
        if (info.Length > maxSize)
        {
            onProgress?.Invoke($"文件“{info.Name}”超过 2 GB 上限，请改用「文件传输」窗口发送。");
            return;
        }

        Task SendJsonAsync(object obj, CancellationToken token)
        {
            var json = JsonSerializer.Serialize(obj);
            if (_p2pCtlStream is not null) return WriteP2pControlLineReliableAsync(json, token);
            return WritePacketReliableAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json), token);
        }

        var id = Guid.NewGuid().ToString("N")[..12];
        onProgress?.Invoke($"正在发送“{info.Name}”到 Mac 桌面…");
        await SendJsonAsync(new { t = "file_begin", id, name = info.Name, size = info.Length }, ct).ConfigureAwait(false);

        var buf = new byte[96 * 1024];
        long sent = 0;
        var lastPct = -1;
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        while (!ct.IsCancellationRequested && !_closing && !_disposed)
        {
            var n = await fs.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) break;
            var b64 = Convert.ToBase64String(buf, 0, n);
            await SendJsonAsync(new { t = "file_chunk", id, d = b64 }, ct).ConfigureAwait(false);
            sent += n;
            if (info.Length > 256 * 1024)
            {
                var pct = (int)(sent * 100 / Math.Max(1, info.Length));
                if (pct >= lastPct + 15)
                {
                    lastPct = pct;
                    onProgress?.Invoke($"正在发送“{info.Name}”：{pct}%");
                }
            }
        }
        await SendJsonAsync(new { t = "file_end", id }, ct).ConfigureAwait(false);
    }

    public Task SetQualityAsync(MacStreamQuality quality)
    {
        CurrentQuality = quality;
        var json = JsonSerializer.Serialize(new { t = "cfg", quality = ToQualityWireName(quality) });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SetRefreshRateAsync(int targetFps)
    {
        TargetFps = MacStreamProtocol.NormalizeRefreshRate(targetFps);
        Profile.Vnc.MacStream.TargetFps = TargetFps;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { t = "cfg", fps = RequestedFps });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SetSingleLayerHighRefreshAsync(bool enabled)
    {
        SingleLayerHighRefresh = enabled;
        Profile.Vnc.MacStream.SingleLayerHighRefresh = enabled;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new { t = "cfg", singleLayer = enabled });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SetAdaptResolutionAsync(bool enabled, int targetWidth = 0, int targetHeight = 0, double scaleFactor = 1.0)
    {
        AdaptResolution = enabled;
        Profile.Vnc.MacStream.AdaptResolution = enabled;
        if (targetWidth >= 640 && targetHeight >= 480)
        {
            ClientViewportWidth = targetWidth;
            ClientViewportHeight = targetHeight;
        }
        if (scaleFactor >= 0.5 && scaleFactor <= 4.0)
            ClientScaleFactor = scaleFactor;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new
        {
            t = "cfg",
            adaptRes = enabled,
            vpW = ClientViewportWidth,
            vpH = ClientViewportHeight,
            scale = Math.Round(ClientScaleFactor, 2),
        });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SetClientViewportAsync(int width, int height, double scaleFactor = 1.0)
    {
        if (width < 640 || height < 480) return Task.CompletedTask;
        ClientViewportWidth = width;
        ClientViewportHeight = height;
        if (scaleFactor >= 0.5 && scaleFactor <= 4.0)
            ClientScaleFactor = scaleFactor;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(new
        {
            t = "vp",
            w = width,
            h = height,
            scale = Math.Round(ClientScaleFactor, 2),
            adaptRes = AdaptResolution,
        });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SetViewportLimitAsync(int maxWidth, int maxHeight)
    {
        var w = Math.Max(0, maxWidth);
        var h = Math.Max(0, maxHeight);
        var json = JsonSerializer.Serialize(new { t = "cfg", maxW = w, maxH = h });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task SwitchDisplayAsync(int displayIndex)
    {
        ActiveDisplay = Math.Max(0, displayIndex);
        var json = JsonSerializer.Serialize(new { t = "cfg", display = ActiveDisplay });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task RequestKeyframeAsync(bool force = false)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force)
        {
            var prev = Interlocked.Read(ref _lastIdrRequestTicks);
            // 110ms 激进丢帧恢复（缩短弱网/中继丢包后画面恢复等待）
            if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds < 110)
                return Task.CompletedTask;
        }
        Interlocked.Exchange(ref _lastIdrRequestTicks, now);
        if (_p2pNativeRoute is not null) return SendP2pRawControlMoveAsync("{\"t\":\"idr\"}");
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync("{\"t\":\"idr\"}");
        var bytes = "{\"t\":\"idr\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task OpenMacPermissionsAsync(bool accessibility = false)
    {
        var json = JsonSerializer.Serialize(new { t = "open_perm", kind = accessibility ? "access" : "screen" });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task RevealMacAgentInFinderAsync()
    {
        var json = JsonSerializer.Serialize(new { t = "open_perm", kind = "reveal" });
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync(json);
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), Encoding.UTF8.GetBytes(json));
    }

    public Task FallbackToH264Async()
    {
        ActiveCodec = "h264";
        TransportUpdated?.Invoke(TransportMode, ActiveCodec);
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync("{\"t\":\"cfg\",\"codec\":\"h264\"}");
        var bytes = "{\"t\":\"cfg\",\"codec\":\"h264\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    public Task RestartRemoteAgentAsync()
    {
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync("{\"t\":\"restart\"}");
        var bytes = "{\"t\":\"restart\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    /// <summary>请求远端 Mac 轻代理触发提权安装开源虚拟麦克风驱动（BlackHole 2ch）。</summary>
    public Task RequestInstallVirtualMicAsync()
    {
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        if (_p2pCtlStream is not null) return WriteP2pControlLineSafeAsync("{\"t\":\"mic_install\"}");
        var bytes = "{\"t\":\"mic_install\"}"u8.ToArray();
        return WritePacketSafeAsync(TypeClientControl, NowMicros(), bytes);
    }

    // ── 原生 P2P 加密 UDP + XOR FEC + macstream-ctl 控制流路径 ────

    private async Task<bool> TryConnectNativeP2pAsync(MacStreamOptions macOpts, CancellationToken ct)
    {
        P2pSessionRoute p2pRoute;
        if (_request.Route is P2pSessionRoute ready)
        {
            p2pRoute = ready;
        }
        else if (_request.Route is LazyP2pSessionRoute lazy)
        {
            SetConnectNotice("正在建立点对点加密通道…");
            try
            {
                var resolved = await lazy.ResolveAsync(ct).ConfigureAwait(false);
                if (resolved is not P2pSessionRoute r) return false;
                p2pRoute = r;
            }
            catch (OperationCanceledException) when (_closing || _disposed)
            {
                return false;
            }
            catch (ConnectionException ex) when (lazy.HasClassicFallback && macOpts.IsDeployed)
            {
                _p2pFallbackReason = ex.Message;
                _logger.LogInformation(
                    "Mac 托管设备“{Name}”P2P 直连暂不可用（{ErrorCode}: {Reason}），自动回落至局域网 / SSH 高速隧道",
                    Profile.Name, ex.ErrorCode, ex.Message);
                return false;
            }
            catch (ConnectionException ex)
            {
                Fail(ex.ErrorCode, ex.Message, ex);
                return false;
            }
            catch (Exception ex) when (lazy.HasClassicFallback && macOpts.IsDeployed)
            {
                _p2pFallbackReason = ex.Message;
                _logger.LogInformation(ex,
                    "Mac 托管设备“{Name}”P2P 直连异常，自动回落至局域网 / SSH 高速隧道", Profile.Name);
                return false;
            }
            catch (Exception ex)
            {
                Fail(ConnectionErrorCode.NetworkUnreachable, ex.Message, ex);
                return false;
            }
        }
        else
        {
            return false;
        }

        if (_closing || _disposed) return false;

        TransportMode = p2pRoute.Mux.Link.Diagnostics.Mode switch
        {
            P2pTransportMode.LanDirect => "内网 UDP",
            P2pTransportMode.Ipv6Direct => "IPv6 UDP",
            P2pTransportMode.UserRelay => "自有中继",
            _ => "P2P UDP",
        };
        TransportEndpoint = p2pRoute.Mux.Link.Diagnostics.RemoteEndpoint;
        _lastRttMs = p2pRoute.Mux.Link.Diagnostics.RttMs;
        SetConnectNotice($"已打通 {TransportMode}（{Math.Max(1, _lastRttMs)}ms），正在握手 Mac 高速画面…");

        P2pReliableMux.P2pMuxStream ctlStream;
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(TimeSpan.FromSeconds(4));
            ctlStream = await p2pRoute.Mux.OpenStreamAsync(P2pServiceWhitelist.MacStreamControl, openCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !_closing && !_disposed)
        {
            _logger.LogWarning(ex, "MacStream 原生 P2P 控制流 macstream-ctl 打开失败，检查是否回落 TLS-over-P2P");
            // 对端可能未启用 macstream-ctl，允许调用方按需回落 TLS-over-P2P。
            return false;
        }

        _p2pNativeRoute = p2pRoute;
        _p2pCtlStream = ctlStream;
        _p2pWaitingForVideoKey = true;

        _bridge.Start(
            onClientConnected: () => _ = RequestKeyframeAsync(force: true),
            onControlText: SendControlJsonAsync,
            onFrameDropped: () => _ = RequestKeyframeAsync());

        p2pRoute.Mux.RawDatagramReceived += OnP2pRawDatagram;
        _readLoop = Task.Run(() => P2pControlReadLoopAsync(ctlStream, _lifecycleCts.Token));

        var helloJson = JsonSerializer.Serialize(new
        {
            t = "hello",
            quality = ToQualityWireName(CurrentQuality),
            displayIndex = ActiveDisplay,
            codec = PreferHevc ? "hevc" : "h264",
            fps = RequestedFps,
            singleLayer = SingleLayerHighRefresh,
            adaptRes = AdaptResolution,
            vpW = ClientViewportWidth > 0 ? ClientViewportWidth : (int?)null,
            vpH = ClientViewportHeight > 0 ? ClientViewportHeight : (int?)null,
            scale = Math.Round(ClientScaleFactor, 2),
            maxWidth = InitialMaxWidth > 0 ? InitialMaxWidth : (int?)null,
            maxHeight = InitialMaxHeight > 0 ? InitialMaxHeight : (int?)null,
        });
        await WriteP2pControlLineSafeAsync(helloJson).ConfigureAwait(false);

        bool ack;
        using (var ackCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ackCts.CancelAfter(TimeSpan.FromSeconds(5));
            try { ack = await _p2pHelloAckTcs.Task.WaitAsync(ackCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { ack = false; }
        }

        if (!ack)
        {
            p2pRoute.Mux.RawDatagramReceived -= OnP2pRawDatagram;
            _p2pCtlStream = null;
            _p2pNativeRoute = null;
            try { ctlStream.Dispose(); } catch { }
            if (!_closing && !_disposed && !ct.IsCancellationRequested && !macOpts.IsDeployed)
            {
                Fail(ConnectionErrorCode.Timeout, "Mac 轻代理未返回画面握手信息，请确认远端轻代理正在运行并已升级到最新版本。");
            }
            return false;
        }

        SetConnectNotice(string.Empty);
        SetState(ConnectionState.Connected);
        PermissionsUpdated?.Invoke(ScreenRecordingGranted, AccessibilityGranted);
        TransportUpdated?.Invoke(TransportMode, ActiveCodec);
        if (IsAgentOutdated)
            AgentUpdateAvailable?.Invoke(string.IsNullOrEmpty(AgentBuild) ? AgentVersion : AgentBuild, MacStreamProtocol.CurrentAgentBuild);

        _logger.LogInformation(
            "Mac 高速画面（原生 P2P UDP + XOR FEC）会话 {SessionId} 已连接（路由={Transport}，编码={Codec}，画质={Quality}，显示={DispW}×{DispH}，视频={PixW}×{PixH}）",
            SessionId, TransportMode, ActiveCodec, CurrentQuality, RemoteWidth, RemoteHeight, PixelWidth, PixelHeight);

        _ = Task.Run(() => TryOpenP2pFileStreamAsync(p2pRoute, _lifecycleCts.Token));
        _pingLoop = Task.Run(() => P2pPingLoopAsync(_lifecycleCts.Token));
        return true;
    }

    /// <summary>后台打开独立二进制文件流（macstream-file），与控制流物理隔离；旧版 Mac Agent 不支持时静默回退控制流。</summary>
    private async Task TryOpenP2pFileStreamAsync(P2pSessionRoute p2pRoute, CancellationToken ct)
    {
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(TimeSpan.FromSeconds(3));
            var fs = await p2pRoute.Mux.OpenStreamAsync(P2pServiceWhitelist.MacStreamFile, openCts.Token).ConfigureAwait(false);
            if (_closing || _disposed || ct.IsCancellationRequested)
            {
                try { fs.Dispose(); } catch { }
                return;
            }
            _p2pFileStream = fs;
            _logger.LogInformation("MacStream 独立二进制文件流 macstream-file 已就绪（会话 {SessionId}）", SessionId);
            _fileReadLoop = Task.Run(() => P2pFileReadLoopAsync(fs, ct));
        }
        catch (Exception ex) when (!_closing && !_disposed)
        {
            _logger.LogDebug(ex, "MacStream 独立文件流 macstream-file 未开启，将兼容回退至控制流传输文件");
        }
    }

    private async Task P2pFileReadLoopAsync(P2pReliableMux.P2pMuxStream fileStream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_closing && !_disposed)
            {
                var frame = await ClipboardFileStreamCodec.ReadFrameAsync(fileStream, ct).ConfigureAwait(false);
                if (frame is null) break;
                var (frameType, payload) = frame.Value;
                if (frameType == ClipboardFileStreamCodec.FrameRawChunk)
                {
                    if (ClipboardFileStreamCodec.TryParseRawChunkPayload(payload, out var fileId, out var data))
                        _clipFiles.AppendRawChunk(fileId, data);
                }
                else if (frameType == ClipboardFileStreamCodec.FrameJson && payload.Length > 0)
                {
                    HandleServerEvent(payload);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MacStream 独立文件流读取结束（会话 {SessionId}）", SessionId);
        }
        finally
        {
            if (ReferenceEquals(_p2pFileStream, fileStream))
                _p2pFileStream = null;
        }
    }

    public Task SetAudioMutedAsync(bool muted, CancellationToken ct = default)
    {
        IsAudioMuted = muted;
        if (State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(JsonSerializer.Serialize(new { t = "audio", on = !muted }));
    }

    public Task SetMicEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        IsMicEnabled = enabled;
        if (State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(JsonSerializer.Serialize(new { t = "mic", on = enabled }));
    }

    public Task SendMicAudioPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!IsMicEnabled || _closing || _disposed || State != ConnectionState.Connected || packet.IsEmpty)
            return Task.CompletedTask;
        if (_p2pNativeRoute is { } p2p)
            return p2p.Mux.SendRawDatagramAsync(packet, ct).AsTask();
        if (_ssl is not null)
            return WritePacketSafeAsync(TypeMicAudioFrame, NowMicros(), packet.ToArray());
        return Task.CompletedTask;
    }

    private void OnP2pRawDatagram(byte packetType, ReadOnlyMemory<byte> datagram)
    {
        if (_closing || _disposed) return;
        if (packetType == (byte)P2pPacketType.MediaAudioChunk)
        {
            if (!IsAudioMuted && datagram.Length >= WinStreamAudioCodec.HeaderBytes + 1)
                AudioPacketReceived?.Invoke(datagram);
            return;
        }
        if (packetType == (byte)P2pPacketType.MediaControl && datagram.Length > 2)
        {
            // 原始 UDP 快通道控制通知（如 patch_clear / patch_show）：0ms 绕过控制流中排队的静态 PNG 补丁包，瞬间显现右键菜单！
            var fastJson = Encoding.UTF8.GetString(datagram.Span[1..]);
            if (fastJson.Contains("\"patch_clear\"", StringComparison.Ordinal)
                || fastJson.Contains("\"patch_show\"", StringComparison.Ordinal))
                PatchMessageReceived?.Invoke(fastJson);
            return;
        }
        if (packetType != (byte)P2pPacketType.MediaVideoChunk) return;
        var prevLost = _p2pAssembler.LostFrameCount;
        var completed = _p2pAssembler.TryPushChunk(datagram.Span, out var frame);
        if (_p2pAssembler.TryDequeuePendingNack(out var nackFid, out var nackChunks))
        {
            var nackJson = JsonSerializer.Serialize(new { t = "nack", f = nackFid, c = nackChunks });
            _ = SendP2pRawControlMoveAsync(nackJson);
        }
        if (!completed) return;
        if (_p2pAssembler.LostFrameCount > prevLost && !frame.IsKeyFrame)
        {
            _p2pWaitingForVideoKey = true;
            _ = RequestKeyframeAsync();
            return;
        }
        if (_p2pWaitingForVideoKey)
        {
            if (!frame.IsKeyFrame)
            {
                _ = RequestKeyframeAsync();
                return;
            }
            _p2pWaitingForVideoKey = false;
        }
        _bridge.EnqueueVideoFrame(frame.IsKeyFrame, (long)frame.TimestampMs * 1000L, frame.Payload, frame.IsHevc);
    }

    private async Task P2pControlReadLoopAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        var discardUntilNewline = false;
        var closeReason = "unknown";
        Exception? readEx = null;
        try
        {
            while (!ct.IsCancellationRequested && !_closing)
            {
                int n;
                try { n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false); }
                catch (OperationCanceledException ex) { closeReason = "cancelled"; readEx = ex; break; }
                catch (ObjectDisposedException ex) { closeReason = "disposed"; readEx = ex; break; }
                catch (IOException ex) { closeReason = $"io_error({ex.InnerException?.GetType().Name ?? ex.GetType().Name}: {ex.Message})"; readEx = ex; break; }
                if (n <= 0)
                {
                    closeReason = "eof";
                    break;
                }

                var offset = 0;
                if (discardUntilNewline)
                {
                    var nlInBuf = Array.IndexOf(buf, (byte)'\n', 0, n);
                    if (nlInBuf < 0) continue;
                    discardUntilNewline = false;
                    offset = nlInBuf + 1;
                }
                if (offset < n)
                    ms.Write(buf, offset, n - offset);

                var arr = ms.GetBuffer();
                var len = (int)ms.Length;
                while (true)
                {
                    var nl = Array.IndexOf(arr, (byte)'\n', 0, len);
                    if (nl < 0) break;
                    if (nl > 0)
                    {
                        var lineBytes = new byte[nl];
                        Buffer.BlockCopy(arr, 0, lineBytes, 0, nl);
                        HandleServerEvent(lineBytes);
                    }
                    var remain = len - nl - 1;
                    if (remain > 0) Buffer.BlockCopy(arr, nl + 1, arr, 0, remain);
                    ms.SetLength(remain);
                    len = remain;
                }
                if (ms.Length > 4 * 1024 * 1024)
                {
                    _logger.LogWarning("MacStream P2P 控制消息单行超过 4MB，已丢弃当前超长帧");
                    ms.SetLength(0);
                    discardUntilNewline = true;
                }
            }
        }
        catch (Exception ex) when (!_closing && !_disposed)
        {
            closeReason = $"exception({ex.GetType().Name}: {ex.Message})";
            readEx = ex;
        }

        if (!_closing && !_disposed && State == ConnectionState.Connected)
        {
            _logger.LogWarning(readEx,
                "MacStream P2P 控制连接异常结束：reason={Reason} transport={Transport} rtt={RttMs}ms",
                closeReason, TransportMode, _lastRttMs);
            Fail(ConnectionErrorCode.RemoteClosed, "与远端 Mac 的点对点控制连接已中断。", readEx);
        }
    }

    private async Task P2pPingLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            await WriteP2pControlLineSafeAsync(JsonSerializer.Serialize(new { t = "ping", ts = Stopwatch.GetTimestamp() })).ConfigureAwait(false);
            var tick = 0;
            var minRtt = int.MaxValue;
            // 250ms 极速网络反馈节拍（原 500ms）：拥塞/丢包响应提速一倍，快速稳住 FEC 与非超清动态帧率。
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                tick++;
                var rtt = _lastRttMs;
                if (rtt > 0 && rtt < minRtt) minRtt = rtt;
                var jitter = minRtt < int.MaxValue ? Math.Max(0, rtt - minRtt) : 0;
                var (lossRate, bytes) = _p2pAssembler.ConsumeWindowStats();
                var recvKbps = (int)(bytes * 8 / 250);
                var isLan = TransportMode.Contains("内网", StringComparison.Ordinal);
                var isRelay = TransportMode.Contains("中继", StringComparison.Ordinal);
                var fbJson = JsonSerializer.Serialize(new
                {
                    t = "net_fb",
                    loss = Math.Round(lossRate, 4),
                    rtt,
                    jitter,
                    kbps = recvKbps,
                    lan = isLan,
                    relay = isRelay,
                });
                await SendP2pRawControlMoveAsync(fbJson).ConfigureAwait(false);

                if ((tick & 7) == 0)
                {
                    await WriteP2pControlLineSafeAsync(JsonSerializer.Serialize(new { t = "ping", ts = Stopwatch.GetTimestamp() })).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendP2pRawControlMoveAsync(string json)
    {
        var route = _p2pNativeRoute;
        if (route is null || _closing || _disposed) return;
        try
        {
            var utf8 = Encoding.UTF8.GetBytes(json);
            var buf = new byte[1 + utf8.Length];
            buf[0] = (byte)P2pPacketType.MediaControl;
            Buffer.BlockCopy(utf8, 0, buf, 1, utf8.Length);
            await route.Mux.SendRawDatagramAsync(buf, _lifecycleCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task WriteP2pControlLineSafeAsync(string json)
    {
        var stream = _p2pCtlStream;
        if (stream is null || _closing || _disposed) return;
        try
        {
            var line = Encoding.UTF8.GetBytes(json + "\n");
            await _writeLock.WaitAsync(_lifecycleCts.Token).ConfigureAwait(false);
            try { await stream.WriteAsync(line, _lifecycleCts.Token).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }
        catch { }
    }

    private async Task WriteP2pControlLineReliableAsync(string json, CancellationToken ct)
    {
        var stream = _p2pCtlStream;
        if (stream is null || _closing || _disposed)
            throw new IOException("MacStream P2P 控制流已关闭。");
        var line = Encoding.UTF8.GetBytes(json + "\n");
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, ct);
        await _writeLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
        try
        {
            // 持锁期间必须用会话生命周期 token 原子写完一整行，避免中途取消撕裂控制字节流。
            await stream.WriteAsync(line, _lifecycleCts.Token).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    private async Task WritePacketReliableAsync(byte type, long tsUs, byte[] payload, CancellationToken ct)
    {
        if (_closing || _disposed || _ssl is null)
            throw new IOException("MacStream TLS 连接已关闭。");
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, ct);
        var total = 13 + payload.Length;
        var frame = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            frame[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
            BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(5, 8), tsUs);
            payload.CopyTo(frame.AsSpan(13));

            await _writeLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
            try
            {
                await _ssl.WriteAsync(frame.AsMemory(0, total), _lifecycleCts.Token).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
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
                    case TypeAudioFrame:
                        if (!IsAudioMuted && payload.Length >= WinStreamAudioCodec.HeaderBytes + 1)
                            AudioPacketReceived?.Invoke(payload);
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
                case "hello_ack":
                    if (root.TryGetProperty("ok", out var ackOkEl) && !ackOkEl.GetBoolean())
                    {
                        var ackErr = root.TryGetProperty("error", out var aeEl) ? aeEl.GetString() : "Mac 轻代理握手失败";
                        _p2pHelloAckTcs.TrySetResult(false);
                        Fail(ConnectionErrorCode.ProtocolNegotiationFailed, ackErr ?? "Mac 轻代理握手失败");
                        return;
                    }
                    RemoteWidth = root.TryGetProperty("width", out var awEl) && awEl.TryGetInt32(out var aw) && aw > 0 ? aw : RemoteWidth;
                    RemoteHeight = root.TryGetProperty("height", out var ahEl) && ahEl.TryGetInt32(out var ah) && ah > 0 ? ah : RemoteHeight;
                    var prevPixW = PixelWidth;
                    var prevPixH = PixelHeight;
                    PixelWidth = root.TryGetProperty("pixelWidth", out var apwEl) && apwEl.TryGetInt32(out var apw) && apw > 0 ? apw : RemoteWidth;
                    PixelHeight = root.TryGetProperty("pixelHeight", out var aphEl) && aphEl.TryGetInt32(out var aph) && aph > 0 ? aph : RemoteHeight;
                    DisplayCount = root.TryGetProperty("displayCount", out var adcEl) && adcEl.TryGetInt32(out var adc) ? Math.Max(1, adc) : DisplayCount;
                    ActiveDisplay = root.TryGetProperty("activeDisplay", out var aadEl) && aadEl.TryGetInt32(out var aad) ? Math.Max(0, aad) : ActiveDisplay;
                    if (root.TryGetProperty("agentVersion", out var aavEl) && aavEl.GetString() is { } avStr) AgentVersion = avStr;
                    if (root.TryGetProperty("agentBuild", out var aabEl) && aabEl.GetString() is { } abStr)
                    {
                        AgentBuild = abStr;
                        _supportsFastInputSeq = IsAgentBuildAtLeast(abStr, minRevision: 26);
                    }
                    if (root.TryGetProperty("screenRecording", out var asrEl)) ScreenRecordingGranted = asrEl.GetBoolean();
                    if (root.TryGetProperty("accessibility", out var aacEl)) AccessibilityGranted = aacEl.GetBoolean();
                    if (root.TryGetProperty("codec", out var acEl))
                    {
                        var nextCodec = string.Equals(acEl.GetString(), "hevc", StringComparison.OrdinalIgnoreCase) ? "hevc" : "h264";
                        if (!string.Equals(nextCodec, ActiveCodec, StringComparison.Ordinal))
                        {
                            ActiveCodec = nextCodec;
                            TransportUpdated?.Invoke(TransportMode, ActiveCodec);
                        }
                    }
                    if (root.TryGetProperty("maxFps", out var mfEl) && mfEl.TryGetInt32(out var mf) && mf > 0)
                        NegotiatedMaxFps = mf;
                    if (_p2pHelloAckTcs.Task.IsCompleted && (PixelWidth != prevPixW || PixelHeight != prevPixH))
                    {
                        VideoSizeUpdated?.Invoke(PixelWidth, PixelHeight);
                    }
                    _p2pHelloAckTcs.TrySetResult(true);
                    break;
                case "pong":
                    if (root.TryGetProperty("ts", out var ptsEl) && ptsEl.TryGetInt64(out var sentTs))
                    {
                        _lastRttMs = (int)Math.Clamp(Stopwatch.GetElapsedTime(sentTs).TotalMilliseconds, 0, 9999);
                    }
                    break;
                case "patch":
                case "patch_clear":
                case "patch_erase":
                case "patch_show":
                    PatchMessageReceived?.Invoke(Encoding.UTF8.GetString(payload));
                    break;
                case "clip":
                    if (root.TryGetProperty("s", out var sEl))
                    {
                        var text = sEl.GetString();
                        if (!string.IsNullOrEmpty(text)) ClipboardTextReceived?.Invoke(text);
                    }
                    break;
                case "clip_img":
                    if (root.TryGetProperty("d", out var imgEl) && imgEl.GetString() is { Length: > 32 } clipImgB64)
                    {
                        try
                        {
                            var png = Convert.FromBase64String(clipImgB64);
                            if (png.Length <= 2 * 1024 * 1024) ClipboardImageReceived?.Invoke(png);
                        }
                        catch { }
                    }
                    break;
                case "clip_file_begin":
                    if (root.TryGetProperty("batch", out var cfb) && root.TryGetProperty("id", out var cfi)
                        && root.TryGetProperty("name", out var cfn) && root.TryGetProperty("size", out var cfs)
                        && root.TryGetProperty("count", out var cfc))
                    {
                        _clipFiles.Begin(cfb.GetString() ?? "", cfi.GetString() ?? "", cfn.GetString() ?? "", cfs.GetInt64(), cfc.GetInt32());
                    }
                    break;
                case "clip_file_chunk":
                    if (root.TryGetProperty("id", out var cfci) && root.TryGetProperty("d", out var cfcd))
                    {
                        _clipFiles.AppendChunk(cfci.GetString() ?? "", cfcd.GetString() ?? "");
                    }
                    break;
                case "clip_file_end":
                    if (root.TryGetProperty("id", out var cfei))
                    {
                        var bid = root.TryGetProperty("batch", out var cfeb) ? (cfeb.GetString() ?? "") : "";
                        var completed = _clipFiles.End(bid, cfei.GetString() ?? "");
                        if (completed is { Count: > 0 }) ClipboardFilesReceived?.Invoke(completed);
                    }
                    break;
                case "file_done":
                    if (root.TryGetProperty("msg", out var fdEl) && fdEl.GetString() is { Length: > 0 } fdText)
                        FileTransferNoticeReceived?.Invoke(fdText);
                    break;
                case "notice":
                    if (root.TryGetProperty("msg", out var mEl) && !string.IsNullOrWhiteSpace(mEl.GetString()))
                        NoticeRaised?.Invoke(mEl.GetString()!);
                    break;
                case "mic_status":
                {
                    var ready = root.TryGetProperty("ready", out var micReadyEl) && micReadyEl.GetBoolean();
                    var canInstall = root.TryGetProperty("canInstall", out var micCanEl) && micCanEl.GetBoolean();
                    var dev = root.TryGetProperty("device", out var micDevEl) ? (micDevEl.GetString() ?? string.Empty) : string.Empty;
                    var msg = root.TryGetProperty("msg", out var micMsgEl) ? (micMsgEl.GetString() ?? string.Empty) : string.Empty;
                    if (!ready)
                        IsMicEnabled = false;
                    MicStatusChanged?.Invoke(ready, canInstall, dev, msg);
                    break;
                }
                case "mic_install_done":
                {
                    var ok = root.TryGetProperty("ok", out var miOkEl) && miOkEl.GetBoolean();
                    var dev = root.TryGetProperty("device", out var miDevEl) ? (miDevEl.GetString() ?? string.Empty) : string.Empty;
                    var msg = root.TryGetProperty("msg", out var miMsgEl) ? (miMsgEl.GetString() ?? string.Empty) : string.Empty;
                    MicInstallCompleted?.Invoke(ok, dev, msg);
                    break;
                }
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
                    if (root.TryGetProperty("maxFps", out var smfEl) && smfEl.TryGetInt32(out var smf) && smf > 0)
                        NegotiatedMaxFps = smf;
                    var stats = new MacStreamStats(fps, kbps, drop, _lastRttMs, w, h, sOk, aOk, encMs);
                    if (_statSamplesLogged < 6)
                    {
                        _statSamplesLogged++;
                        _logger.LogInformation(
                            "MacStream 延迟遥测 #{Idx}：{W}×{H} {Fps:0.0}fps 编={EncMs:0.0}ms 网={Rtt}ms 码率={Kbps}kbps 丢帧={Drop} UdpFec={Fec} UdpLost={Lost}",
                            _statSamplesLogged, w, h, fps, encMs, _lastRttMs, kbps, drop,
                            _udpReceiver?.FecRecoveredCount ?? _p2pAssembler.FecRecoveredCount,
                            _udpReceiver?.LostFrameCount ?? _p2pAssembler.LostFrameCount);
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

    internal static bool IsAgentBuildAtLeast(string? agentBuild, int minRevision)
    {
        if (string.IsNullOrWhiteSpace(agentBuild)) return false;
        var coreVer = MacStreamProtocol.ParseCoreVersion(agentBuild);
        if (coreVer is not null)
        {
            // 0.2.1+ 正式语义版本全部内建 _s 幂等双发去重（原 0.2.0-r26 引入）
            if (coreVer.Major > 0 || coreVer.Minor > 2 || (coreVer.Major == 0 && coreVer.Minor == 2 && coreVer.Build >= 1))
                return true;
        }
        var idx = agentBuild.LastIndexOf("-r", StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + 2 >= agentBuild.Length) return false;
        return int.TryParse(agentBuild.AsSpan(idx + 2), out var rev) && rev >= minRevision;
    }

    internal static string InjectInputSeq(string json, uint seq)
    {
        var closeIdx = json.LastIndexOf('}');
        if (closeIdx <= 0) return json;
        return string.Concat(json.AsSpan(0, closeIdx), ",\"_s\":", seq.ToString(System.Globalization.CultureInfo.InvariantCulture), "}");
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
        if (_p2pNativeRoute is { } p2pRoute)
        {
            p2pRoute.Mux.RawDatagramReceived -= OnP2pRawDatagram;
            _p2pNativeRoute = null;
        }
        if (_p2pFileStream is { } fStream)
        {
            _p2pFileStream = null;
            try { await fStream.CloseGracefullyAsync().ConfigureAwait(false); } catch { }
            try { fStream.Dispose(); } catch { }
        }
        if (_p2pCtlStream is { } ctl)
        {
            _p2pCtlStream = null;
            try { await ctl.CloseGracefullyAsync().ConfigureAwait(false); } catch { }
            try { ctl.Dispose(); } catch { }
        }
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
        _logger.LogWarning(ex, "Mac 高速画面会话 {SessionId} 失败（{Code}）：{Message}", SessionId, code, message);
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
        _clipFiles.Dispose();
        _lifecycleCts.Dispose();
        _fileWriteLock.Dispose();
        _writeLock.Dispose();
    }
}
