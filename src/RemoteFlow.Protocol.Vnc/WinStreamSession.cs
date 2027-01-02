using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.WinStream;
using RemoteFlow.P2p;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// Windows 高速画面（WinStream）远程会话：
/// • 直接运行在已打通的 <see cref="P2pSessionRoute"/> 原始加密 UDP 链路（<see cref="P2pReliableMux.SendRawDatagramAsync"/>）上，
///   绕过有序流队头阻塞；
/// • 接收 <c>0x50</c> 视频分片经 XOR FEC 0ms 无重传恢复后，送入复用的 <see cref="MacStreamLoopbackBridge"/> → WebView2 WebCodecs 硬件解码；
/// • 主控端普通鼠标与游戏鼠标（Win32 Raw Input 相对位移）统一经 12 字节二进制 <c>0x52</c> 数据报极速发送。
/// </summary>
public sealed class WinStreamSession : IRemoteSession, IWinStreamSessionControl, IConnectNoticeSource
{
    private readonly SessionRequest _request;
    private readonly ILogger _logger;
    private readonly IP2pVaultContextProvider? _vaultProvider;
    private readonly MacStreamLoopbackBridge _bridge = new();
    private readonly ClipboardFileBatchReceiver _clipFiles = new();
    private readonly WinStreamWireCodec.VideoFrameAssembler _assembler = new();
    private readonly CancellationTokenSource _lifecycleCts = new();

    private P2pSessionRoute? _p2pRoute;
    private WinStreamTcpChannel? _tcpChannel;
    private Stream? _controlStream;
    private bool HasActiveTransport => _p2pRoute is not null || _tcpChannel is not null;
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
    private readonly TaskCompletionSource<bool> _helloAckTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _pingLoop;
    private Task? _controlReadLoop;
    private volatile bool _closing;
    private volatile bool _disposed;
    private ushort _mouseSeq;
    private readonly SemaphoreSlim _fileWriteLock = new(1, 1);
    private P2pReliableMux.P2pMuxStream? _p2pFileStream;
    private Task? _fileReadLoop;
    private byte _desktopButtonMask;
    private long _lastIdrRequestTicks;
    private long _lastIncomingTicks;
    private int _lastRttMs;
    private int _minRttMs = int.MaxValue;
    private int _lastJitterMs;
    private bool _lastCursorHiddenHint;
    private bool _loggedFirstAssembledFrame;
    private bool _loggedFirstAudioFrame;
    private bool _waitingForVideoKey = true;
    private long _assembledFrameCount;

    /// <summary>仅查看：主控端不发送任何键鼠输入（被控端还会依据 hello 的 viewOnly 在本地再拒绝一层）。</summary>
    private bool IsViewOnly => _request.Profile.Vnc.ViewOnly;

    public WinStreamSession(SessionRequest request, ILoggerFactory loggerFactory, IP2pVaultContextProvider? vaultProvider = null)
    {
        _request = request;
        _logger = loggerFactory.CreateLogger<WinStreamSession>();
        _vaultProvider = vaultProvider;
        CurrentQuality = request.Profile.Rdp.WinStreamQuality;
        TargetFps = WinStreamProtocol.NormalizeRefreshRate(request.Profile.Rdp.WinStreamTargetFps);
        SingleLayerHighRefresh = request.Profile.Rdp.WinStreamSingleLayerHighRefresh;
        AdaptResolution = request.Profile.Rdp.WinStreamAdaptResolution;
        _clipFiles.ProgressChanged += msg => FileTransferNoticeReceived?.Invoke(msg);
    }

    public Guid SessionId { get; } = Guid.NewGuid();
    public ProtocolType Protocol => _request.Profile.Protocol;
    public ConnectionProfile Profile => _request.Profile;
    public SessionKind Kind => _request.Kind == SessionKind.WinStreamTunnel ? SessionKind.WinStreamTunnel : SessionKind.WinStream;
    public ConnectionState State { get; private set; } = ConnectionState.Idle;
    public ConnectionErrorCode ErrorCode { get; private set; } = ConnectionErrorCode.None;
    public string? ErrorMessage { get; private set; }
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public string BridgeWebSocketUrl => _bridge.WebSocketUrl;
    public WinStreamQuality CurrentQuality { get; private set; } = WinStreamQuality.Balanced;
    public WinStreamMouseMode MouseMode { get; private set; } = WinStreamMouseMode.DesktopAbsolute;
    public string TransportMode { get; private set; } = "P2P UDP";
    public string? TransportEndpoint { get; private set; }
    public bool PreferHevc { get; set; }
    public int ClientViewportWidth { get; private set; }
    public int ClientViewportHeight { get; private set; }
    public double ClientScaleFactor { get; private set; } = 1.0;
    public string ActiveCodec { get; private set; } = "h264";
    public string EncoderName { get; private set; } = "Media Foundation";
    public bool IsHardwareEncode { get; private set; }
    public int RemoteWidth { get; private set; } = 1920;
    public int RemoteHeight { get; private set; } = 1080;
    public int DisplayCount { get; private set; } = 1;
    public int ActiveDisplay { get; private set; }
    public long UdpFecRecovered => _assembler.FecRecoveredCount;
    public long UdpLostFrames => _assembler.LostFrameCount;

    public event Action<WinStreamStats>? StatsUpdated;
    public event Action<WinStreamMouseMode>? MouseModeChanged;
    public event Action<bool>? RemoteCursorHiddenHintChanged;
    public event Action<string>? NoticeRaised;
    public event Action? NoticeCleared;
    public event Action<int, int>? VideoSizeChanged;
    /// <summary>无损 RGB 静态补丁控制消息原始 JSON（"patch" / "patch_clear"），直通前端播放器零重序列化。</summary>
    public event Action<string>? PatchMessageReceived;
    /// <summary>远端 DXGI 硬件光标形状与坐标更新（"cur" / "cur_pos"），供游戏鼠标模式精确呈现游戏指针。</summary>
    public event Action<string>? CursorMessageReceived;
    /// <summary>远端 Windows 剪贴板文本更新。</summary>
    public event Action<string>? ClipboardTextReceived;
    /// <summary>远端 Windows 剪贴板图片（PNG）更新。</summary>
    public event Action<byte[]>? ClipboardImageReceived;
    /// <summary>远端 Windows 剪贴板文件批次已落盘到本地暂存目录。</summary>
    public event Action<IReadOnlyList<string>>? ClipboardFilesReceived;
    /// <summary>会话内拖拽传文件完成或失败提示。</summary>
    public event Action<string>? FileTransferNoticeReceived;
    /// <summary>远端桌面实时音频包（0x51 48kHz 立体声 IMA-ADPCM 20ms 帧）。</summary>
    public event Action<ReadOnlyMemory<byte>>? AudioPacketReceived;
    public bool IsAudioMuted { get; private set; }
    public bool IsMicEnabled { get; private set; }
    /// <summary>远程 Windows 虚拟音频输入设备状态回执（ready, canInstall, deviceName, message）。</summary>
    public event Action<bool, bool, string, string>? MicStatusChanged;
    /// <summary>远程 Windows 安装虚拟音频驱动程序完成回执（ok, deviceName, message）。</summary>
    public event Action<bool, string, string>? MicInstallCompleted;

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
        if (_closing || State is ConnectionState.Connecting or ConnectionState.Connected)
            return;

        // 0ms 立即进入 Connecting，驱动会话标签页展示与 RDP 完全一致的「正在连接」进度遮罩与「取消连接」出口。
        SetState(ConnectionState.Connecting);

        if (_request.Kind == SessionKind.WinStreamTunnel
            || _request.Route is not (P2pSessionRoute or LazyP2pSessionRoute))
        {
            await ConnectViaTcpTunnelAsync(_request.Route, cancellationToken).ConfigureAwait(false);
            return;
        }

        P2pSessionRoute? p2pRoute = null;
        if (_request.Route is P2pSessionRoute readyRoute)
        {
            p2pRoute = readyRoute;
        }
        else if (_request.Route is LazyP2pSessionRoute lazyRoute)
        {
            SetConnectNotice("正在建立点对点加密通道…");
            try
            {
                using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
                var resolved = await lazyRoute.ResolveAsync(resolveCts.Token).ConfigureAwait(false);
                if (resolved is not P2pSessionRoute resolvedP2p)
                {
                    Fail(ConnectionErrorCode.ComponentUnavailable, "未获取到有效的 P2P 直连路由。");
                    return;
                }
                p2pRoute = resolvedP2p;
            }
            catch (OperationCanceledException) when (_closing || _disposed || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (lazyRoute.HasClassicFallback && !_closing && !_disposed)
            {
                _logger.LogInformation("Windows 托管设备“{Name}”P2P 直连暂不可用（{Message}），自动回落至 SSH 高速隧道",
                    Profile.Name, ex.Message);
                SetConnectNotice("P2P 暂不可用，正在切换至 SSH 高速隧道…");
                try
                {
                    using var fbCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
                    var fallbackRoute = await lazyRoute.OpenClassicFallbackRouteAsync(fbCts.Token).ConfigureAwait(false);
                    await ConnectViaTcpTunnelAsync(fallbackRoute, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_closing || _disposed || cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (ConnectionException fbEx)
                {
                    if (!_closing && !_disposed) Fail(fbEx.ErrorCode, fbEx.Message);
                }
                catch (Exception fbEx)
                {
                    if (!_closing && !_disposed) Fail(ConnectionErrorCode.NetworkUnreachable, fbEx.Message);
                }
                return;
            }
            catch (ConnectionException ex)
            {
                if (!_closing && !_disposed)
                    Fail(ex.ErrorCode, ex.Message);
                return;
            }
            catch (Exception ex)
            {
                if (!_closing && !_disposed)
                    Fail(ConnectionErrorCode.NetworkUnreachable, ex.Message);
                return;
            }
        }

        if (p2pRoute is null || _closing || _disposed || cancellationToken.IsCancellationRequested)
            return;

        _p2pRoute = p2pRoute;
        // 从发起握手时刻起计时：ping 循环的 10 秒失联判定不再因“从未收到任何包”而失效。
        Volatile.Write(ref _lastIncomingTicks, Environment.TickCount64);
        TransportMode = p2pRoute.Mux.Link.Diagnostics.Mode switch
        {
            P2pTransportMode.LanDirect => "内网 UDP",
            P2pTransportMode.Ipv6Direct => "IPv6 UDP",
            P2pTransportMode.UserRelay => "自有中继",
            _ => "P2P UDP",
        };
        TransportEndpoint = p2pRoute.Mux.Link.Diagnostics.RemoteEndpoint;
        _lastRttMs = p2pRoute.Mux.Link.Diagnostics.RttMs;
        SetConnectNotice($"已打通 {TransportMode}（{Math.Max(1, _lastRttMs)}ms），正在握手画面…");

        StartBridge();
        p2pRoute.Mux.RawDatagramReceived += OnIncomingRawDatagram;

        // 阶段一：打开可靠控制流（有序、去重、重传）。旧版被控端不会接入控制流也不会回 hello_ack，下面会明确超时。
        P2pReliableMux.P2pMuxStream stream;
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
            openCts.CancelAfter(TimeSpan.FromSeconds(4));
            stream = await p2pRoute.Mux.OpenStreamAsync(P2pServiceWhitelist.WinStreamControl, openCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_closing && !_disposed)
        {
            Fail(ConnectionErrorCode.Timeout, "被控端未响应 WinStream 控制握手（两端版本不一致或控制通道被阻断）。");
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_closing && !_disposed)
                Fail(ConnectionErrorCode.NetworkUnreachable, $"建立 WinStream 控制通道失败：{ex.Message}");
            return;
        }

        if (_closing || _disposed || cancellationToken.IsCancellationRequested)
        {
            try { stream.Dispose(); } catch { }
            return;
        }

        _controlStream = stream;
        _controlReadLoop = Task.Run(() => ControlStreamReadLoopAsync(stream, _lifecycleCts.Token));
        await CompleteHelloHandshakeAsync(cancellationToken).ConfigureAwait(false);
    }

    private void StartBridge()
    {
        _bridge.Start(
            onClientConnected: () =>
            {
                _logger.LogInformation("WinStream 播放器桥已连接（回环 WebSocket），请求关键帧");
                _ = RequestKeyFrameAsync();
            },
            onControlText: HandleFrontendControlJsonAsync,
            onFrameDropped: RequestKeyFrameThrottled);
    }

    private async Task ConnectViaTcpTunnelAsync(ISessionRoute? route, CancellationToken cancellationToken)
    {
        if (_vaultProvider is null || !_vaultProvider.TryGetVaultContext(out var vault))
        {
            Fail(ConnectionErrorCode.AuthenticationFailed,
                "Windows 高速隧道需要双方登录同一云账号并解锁保险库（端到端加密认证），请先在「设置 → 云同步」解锁后再试。");
            return;
        }

        var targetHost = (Profile.Host ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(targetHost)
            || targetHost.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || targetHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || targetHost.Equals("::1", StringComparison.OrdinalIgnoreCase))
        {
            Fail(ConnectionErrorCode.ComponentUnavailable,
                $"连接“{Profile.Name}”尚未设置目标内网 IP 或主机名，无法通过 SSH 高速隧道直达。");
            return;
        }

        string connectHost = targetHost;
        int connectPort = WinStreamTcpChannel.DefaultTcpPort;
        if (route is not null)
        {
            SetConnectNotice($"正在经 SSH 跳转主机“{route.JumpName}”建立高速隧道…");
            try
            {
                using var routeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
                var endpoint = await route.OpenAsync(targetHost, WinStreamTcpChannel.DefaultTcpPort, routeCts.Token).ConfigureAwait(false);
                connectHost = endpoint.Host;
                connectPort = endpoint.Port;
            }
            catch (OperationCanceledException) when (_closing || _disposed || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (ConnectionException ex)
            {
                if (!_closing && !_disposed) Fail(ex.ErrorCode, ex.Message);
                return;
            }
            catch (Exception ex)
            {
                if (!_closing && !_disposed) Fail(ConnectionErrorCode.NetworkUnreachable, $"建立 SSH 跳转隧道失败：{ex.Message}");
                return;
            }
        }
        else
        {
            SetConnectNotice($"正在直连 {targetHost}:{WinStreamTcpChannel.DefaultTcpPort}…");
        }

        TcpClient? tcp = null;
        try
        {
            var rttWatch = Stopwatch.StartNew();
            tcp = new TcpClient { NoDelay = true };
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
            connCts.CancelAfter(TimeSpan.FromSeconds(12));
            await tcp.ConnectAsync(connectHost, connectPort, connCts.Token).ConfigureAwait(false);
            _lastRttMs = (int)Math.Clamp(rttWatch.ElapsedMilliseconds, 1, 9999);

            SetConnectNotice("正在执行端到端加密身份认证…");
            var channel = await WinStreamTcpChannel.AuthenticateAsClientAsync(
                tcp.GetStream(), vault, connCts.Token, tcp).ConfigureAwait(false);
            tcp = null; // 生命周期已移交给 channel

            if (_closing || _disposed || cancellationToken.IsCancellationRequested)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _tcpChannel = channel;
            Volatile.Write(ref _lastIncomingTicks, Environment.TickCount64);
            TransportMode = route is not null ? "SSH 隧道" : "内网 TCP";
            TransportEndpoint = route is not null
                ? (string.IsNullOrWhiteSpace(route.RouteAddress) ? route.JumpName : $"{route.JumpName}（{route.RouteAddress}）")
                : $"{targetHost}:{WinStreamTcpChannel.DefaultTcpPort}";
            SetConnectNotice($"已接入 {TransportMode}（{Math.Max(1, _lastRttMs)}ms），正在握手画面…");

            StartBridge();
            channel.RawDatagramReceived += OnIncomingRawDatagram;
            _controlStream = channel.ControlStream;
            _controlReadLoop = Task.Run(() => ControlStreamReadLoopAsync(channel.ControlStream, _lifecycleCts.Token));
            channel.Start();

            await CompleteHelloHandshakeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing || _disposed || cancellationToken.IsCancellationRequested)
        {
            tcp?.Dispose();
        }
        catch (OperationCanceledException)
        {
            tcp?.Dispose();
            var hint = route is not null
                ? $"经 SSH 跳转主机“{route.JumpName}”连接目标 {targetHost}:{WinStreamTcpChannel.DefaultTcpPort} 超时。请确认对端 Windows 已更新至最新版 RemoteFlow 并开启被控模式（TCP 15910 已放行）。"
                : $"连接 {targetHost}:{WinStreamTcpChannel.DefaultTcpPort} 超时。若不在同一局域网，请右键该设备选择「SSH 跳转主机」，并确认对端 Windows 已开启被控模式。";
            Fail(ConnectionErrorCode.Timeout, hint);
        }
        catch (CryptographicException ex)
        {
            tcp?.Dispose();
            if (!_closing && !_disposed)
                Fail(ConnectionErrorCode.AuthenticationFailed, ex.Message);
        }
        catch (Exception ex)
        {
            tcp?.Dispose();
            if (!_closing && !_disposed)
                Fail(ConnectionErrorCode.NetworkUnreachable, $"连接 Windows 高速隧道失败：{ex.Message}");
        }
    }

    private async Task CompleteHelloHandshakeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("WinStream 控制通道已建立（{Mode}），发送 hello（hevc={Hevc}，会话 {SessionId}）",
            TransportMode, PreferHevc, SessionId);

        // 阶段二：hello → hello_ack（含编码尺寸与能力）。hello_ack 可经控制流或原始数据报送达。
        // 若首轮超时再重发一次 hello（被控端收到 hello 会补发握手信息），覆盖首包丢失的竞态。
        bool ack = false;
        for (var attempt = 0; attempt < 2 && !ack; attempt++)
        {
            await SendControlJsonAsync(new
            {
                t = "hello",
                version = WinStreamProtocol.ProtocolVersion,
                viewOnly = IsViewOnly,
                hevc = PreferHevc,
                vpW = ClientViewportWidth,
                vpH = ClientViewportHeight,
                scale = Math.Round(ClientScaleFactor, 2),
                adaptRes = AdaptResolution,
                fps = TargetFps,
                trueColor = SingleLayerHighRefresh,
            }, cancellationToken).ConfigureAwait(false);
            using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
            ackCts.CancelAfter(TimeSpan.FromSeconds(attempt == 0 ? 4 : 3));
            try { ack = await _helloAckTcs.Task.WaitAsync(ackCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { ack = false; }
            if (!ack && attempt == 0 && !_closing && !_disposed)
                _logger.LogWarning("WinStream 首次握手无响应，重发 hello（会话 {SessionId}）", SessionId);
        }
        if (!ack)
        {
            if (!_closing && !_disposed && !cancellationToken.IsCancellationRequested)
                Fail(ConnectionErrorCode.Timeout, "被控端未返回画面握手信息（可能版本不匹配或未开始采集）。");
            return;
        }

        SetConnectNotice(string.Empty);
        SetState(ConnectionState.Connected);
        _ = RequestKeyFrameAsync();
        if (_p2pRoute is { } p2pRoute)
            _ = Task.Run(() => TryOpenP2pFileStreamAsync(p2pRoute, _lifecycleCts.Token));
        _pingLoop = Task.Run(() => PingLoopAsync(_lifecycleCts.Token));
    }

    /// <summary>后台打开独立二进制文件流（winstream-file），与控制流物理隔离；旧版被控端不支持时静默回退控制流。</summary>
    private async Task TryOpenP2pFileStreamAsync(P2pSessionRoute p2pRoute, CancellationToken ct)
    {
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(TimeSpan.FromSeconds(3));
            var fs = await p2pRoute.Mux.OpenStreamAsync(P2pServiceWhitelist.WinStreamFile, openCts.Token).ConfigureAwait(false);
            if (_closing || _disposed || ct.IsCancellationRequested)
            {
                try { fs.Dispose(); } catch { }
                return;
            }
            _p2pFileStream = fs;
            _logger.LogInformation("WinStream 独立二进制文件流 winstream-file 已就绪（会话 {SessionId}）", SessionId);
            _fileReadLoop = Task.Run(() => P2pFileReadLoopAsync(fs, ct));
        }
        catch (Exception ex) when (!_closing && !_disposed)
        {
            _logger.LogDebug(ex, "WinStream 独立文件流 winstream-file 未开启，将兼容回退至控制流传输文件");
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
                    HandleRemoteControlJsonText(Encoding.UTF8.GetString(payload));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinStream 独立文件流读取结束（会话 {SessionId}）", SessionId);
        }
        finally
        {
            if (ReferenceEquals(_p2pFileStream, fileStream))
                _p2pFileStream = null;
        }
    }

    /// <summary>逐行读取可靠控制流上的被控端消息（hello_ack / pong / stats / notice）。流结束即视为被控端离开。</summary>
    private async Task ControlStreamReadLoopAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (IOException) { break; }
                if (n <= 0) break;

                ms.Write(buf, 0, n);
                var arr = ms.GetBuffer();
                int len = (int)ms.Length;
                while (true)
                {
                    int nl = Array.IndexOf(arr, (byte)'\n', 0, len);
                    if (nl < 0) break;
                    var line = Encoding.UTF8.GetString(arr, 0, nl);
                    int remain = len - nl - 1;
                    if (remain > 0) Buffer.BlockCopy(arr, nl + 1, arr, 0, remain);
                    ms.SetLength(remain);
                    len = remain;
                    if (!string.IsNullOrWhiteSpace(line)) HandleRemoteControlJsonText(line);
                }
                if (ms.Length > 4 * 1024 * 1024) ms.SetLength(0);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinStream 控制流读取循环异常");
        }

        if (!_closing && !_disposed)
        {
            Fail(ConnectionErrorCode.NetworkUnreachable, "被控端已关闭 WinStream 控制通道，连接中断。");
        }
    }

    public Task SetQualityAsync(WinStreamQuality quality, CancellationToken ct = default)
    {
        CurrentQuality = quality;
        return SendControlJsonAsync(new { t = "quality", q = (int)quality }, ct);
    }

    public int TargetFps { get; private set; }
    public bool SingleLayerHighRefresh { get; private set; }
    public bool AdaptResolution { get; private set; } = true;

    public Task SetRefreshRateAsync(int targetFps, CancellationToken ct = default)
    {
        TargetFps = WinStreamProtocol.NormalizeRefreshRate(targetFps);
        Profile.Rdp.WinStreamTargetFps = TargetFps;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "fps", v = TargetFps }, ct);
    }

    public Task SetSingleLayerHighRefreshAsync(bool enabled, CancellationToken ct = default)
    {
        SingleLayerHighRefresh = enabled;
        Profile.Rdp.WinStreamSingleLayerHighRefresh = enabled;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "truecolor", on = enabled }, ct);
    }

    public Task SetAdaptResolutionAsync(bool enabled, int targetWidth = 0, int targetHeight = 0, double scaleFactor = 1.0, CancellationToken ct = default)
    {
        AdaptResolution = enabled;
        Profile.Rdp.WinStreamAdaptResolution = enabled;
        if (targetWidth >= 640 && targetHeight >= 480)
        {
            ClientViewportWidth = targetWidth;
            ClientViewportHeight = targetHeight;
        }
        if (scaleFactor >= 0.5 && scaleFactor <= 4.0)
            ClientScaleFactor = scaleFactor;
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        return SendControlJsonAsync(new
        {
            t = "adapt_res",
            on = enabled,
            w = enabled ? ClientViewportWidth : 0,
            h = enabled ? ClientViewportHeight : 0,
            scale = Math.Round(ClientScaleFactor, 2),
        }, ct);
    }

    /// <summary>在保持远程默认分辨率不变的前提下，仅调整远程 Windows 系统 DPI 缩放比例（传 0 表示还原原始缩放）。</summary>
    public Task SetDisplayScaleOnlyAsync(double scaleFactor, CancellationToken ct = default)
    {
        var sendScale = 0.0;
        if (scaleFactor >= 0.5 && scaleFactor <= 4.0)
        {
            ClientScaleFactor = scaleFactor;
            sendScale = Math.Round(ClientScaleFactor, 2);
        }
        if (State != ConnectionState.Connected) return Task.CompletedTask;
        return SendControlJsonAsync(new
        {
            t = "adapt_res",
            on = true,
            scaleOnly = true,
            w = 0,
            h = 0,
            scale = sendScale,
        }, ct);
    }

    public void SetMouseMode(WinStreamMouseMode mode)
    {
        if (MouseMode == mode) return;
        MouseMode = mode;
        ReleaseAllInputs();
        MouseModeChanged?.Invoke(mode);
    }

    public Task RequestKeyFrameAsync(CancellationToken ct = default)
        => SendControlJsonAsync(new { t = "idr" }, ct);

    /// <summary>向远端 Windows 注入 Unicode 文本（用于中文输入法下的标点符号与已上屏汉字，不受远端中/英状态干扰）。</summary>
    public Task SendUnicodeTextAsync(string text, CancellationToken ct = default)
    {
        if (IsViewOnly || string.IsNullOrEmpty(text)) return Task.CompletedTask;
        var clipped = text.Length > 256 ? text[..256] : text;
        return SendControlJsonAsync(new { t = "text", s = clipped }, ct);
    }

    public Task SendClipboardTextAsync(string text, CancellationToken ct = default)
    {
        if (IsViewOnly || string.IsNullOrEmpty(text) || State != ConnectionState.Connected) return Task.CompletedTask;
        if (Encoding.UTF8.GetByteCount(text) > 256 * 1024) return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "clip", s = text }, ct);
    }

    public Task SendClipboardImagePngAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        if (IsViewOnly || pngBytes is null || pngBytes.Length < 32 || pngBytes.Length > 2 * 1024 * 1024 || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "clip_img", d = Convert.ToBase64String(pngBytes) }, ct);
    }

    public Task SendClipboardFilesAsync(IReadOnlyList<string> filePaths, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (IsViewOnly || State != ConnectionState.Connected || filePaths is not { Count: > 0 })
            return Task.CompletedTask;
        if (_p2pFileStream is { } fileStream)
            return ClipboardFileStreamCodec.SendFilesBinaryAsync(filePaths, fileStream, _fileWriteLock, onProgress, ct);
        return ClipboardFileSender.SendFilesAsync(filePaths, (obj, token) => SendReliableControlJsonAsync(obj, token), onProgress, ct);
    }

    /// <summary>经当前端到端加密可靠控制流将本地文件分块发送到远端桌面（单文件上限 2 GB）。</summary>
    public async Task SendFileToRemoteDesktopAsync(string filePath, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (IsViewOnly || State != ConnectionState.Connected || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var info = new FileInfo(filePath);
        const long maxSize = 2L * 1024 * 1024 * 1024;
        if (info.Length > maxSize)
        {
            onProgress?.Invoke($"文件“{info.Name}”超过 2 GB 上限，请改用「文件传输」窗口发送。");
            return;
        }

        var id = Guid.NewGuid().ToString("N")[..12];
        onProgress?.Invoke($"正在发送“{info.Name}”到远端桌面…");
        await SendReliableControlJsonAsync(new { t = "file_begin", id, name = info.Name, size = info.Length }, ct).ConfigureAwait(false);

        var buf = new byte[96 * 1024];
        long sent = 0;
        var lastPct = -1;
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        while (!ct.IsCancellationRequested && !_closing && !_disposed)
        {
            var n = await fs.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) break;
            var b64 = Convert.ToBase64String(buf, 0, n);
            await SendReliableControlJsonAsync(new { t = "file_chunk", id, d = b64 }, ct).ConfigureAwait(false);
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
        await SendReliableControlJsonAsync(new { t = "file_end", id }, ct).ConfigureAwait(false);
    }

    /// <summary>把客户端视口上限（物理像素）转发给被控端；被控端编码尺寸取画质档位与该上限的较小者。</summary>
    public Task SetViewportLimitAsync(int maxWidth, int maxHeight, CancellationToken ct = default)
        => SendControlJsonAsync(new { t = "cfg", maxW = Math.Max(0, maxWidth), maxH = Math.Max(0, maxHeight) }, ct);

    /// <summary>
    /// 上报主控端窗口/全屏物理像素视口（与 1:1 缩放上限解耦）：
    /// 当被控端启用按需虚拟显示器时，可直接把虚拟屏分辨率自适应匹配到此尺寸（实现 1:1 零滚条零模糊）。
    /// </summary>
    public Task SetClientViewportAsync(int width, int height, double scaleFactor = 1.0, CancellationToken ct = default)
    {
        if (width < 640 || height < 480) return Task.CompletedTask;
        ClientViewportWidth = width;
        ClientViewportHeight = height;
        if (scaleFactor >= 0.5 && scaleFactor <= 4.0)
            ClientScaleFactor = scaleFactor;
        if (_controlStream is not null && !_closing && !_disposed)
            return SendControlJsonAsync(new { t = "vp", w = width, h = height, scale = Math.Round(ClientScaleFactor, 2), adaptRes = AdaptResolution }, ct);
        return Task.CompletedTask;
    }

    public Task FallbackToH264Async(CancellationToken ct = default)
    {
        PreferHevc = false;
        ActiveCodec = "h264";
        return SendControlJsonAsync(new { t = "fallback_h264" }, ct);
    }

    /// <summary>播放器 WebCodecs 能力探测完成后上报 HEVC 硬解支持（可能晚于 hello 握手到达）。</summary>
    public Task SetPreferHevcAsync(bool preferHevc, CancellationToken ct = default)
    {
        PreferHevc = preferHevc;
        if (_controlStream is not null && !_closing && !_disposed)
            return SendControlJsonAsync(new { t = "codec", hevc = preferHevc }, ct);
        return Task.CompletedTask;
    }

    public Task SwitchDisplayAsync(int displayIndex, CancellationToken ct = default)
    {
        ActiveDisplay = Math.Max(0, displayIndex);
        return SendControlJsonAsync(new { t = "display", idx = ActiveDisplay }, ct);
    }

    public void SendRelativeMouseDelta(short dx, short dy, byte buttonMask = 0, byte buttonEdge = 0, short wheelDelta = 0)
    {
        if (IsViewOnly || !HasActiveTransport || State != ConnectionState.Connected) return;
        var seq = unchecked(++_mouseSeq);
        var pkt = WinStreamWireCodec.EncodeMousePacket(new WinStreamMousePacket(
            IsRelative: true,
            HasButtons: buttonEdge != 0,
            HasWheel: wheelDelta != 0,
            IsMouseMove: dx != 0 || dy != 0,
            XOrDx: dx,
            YOrDy: dy,
            WheelDelta: wheelDelta,
            ButtonMask: buttonMask,
            ButtonEdge: buttonEdge,
            Sequence: seq));
        _ = SendRawSafeAsync(pkt);
    }

    public void SendAbsoluteMouse(double normX, double normY, byte buttonMask, byte buttonEdge, short wheelDelta = 0)
        => SendAbsoluteMouseCore(normX, normY, buttonMask, buttonEdge, wheelDelta, isMove: true);

    /// <summary>发送纯滚轮数据报（不置位 IsMouseMove，避免光标瞬移）；水平滚轮经独立标志位与垂直滚轮共用 WheelDelta 字段。</summary>
    private void SendWheelPacket(short wheelDelta, bool horizontal)
    {
        if (IsViewOnly || !HasActiveTransport || State != ConnectionState.Connected || wheelDelta == 0) return;
        var seq = unchecked(++_mouseSeq);
        var pkt = WinStreamWireCodec.EncodeMousePacket(new WinStreamMousePacket(
            IsRelative: false,
            HasButtons: false,
            HasWheel: true,
            IsMouseMove: false,
            XOrDx: 0,
            YOrDy: 0,
            WheelDelta: wheelDelta,
            ButtonMask: _desktopButtonMask,
            ButtonEdge: 0,
            Sequence: seq,
            IsWheelHorizontal: horizontal));
        _ = SendRawSafeAsync(pkt);
    }

    private void SendAbsoluteMouseCore(double normX, double normY, byte buttonMask, byte buttonEdge, short wheelDelta, bool isMove)
    {
        if (IsViewOnly || !HasActiveTransport || State != ConnectionState.Connected) return;
        var seq = unchecked(++_mouseSeq);
        var x = (short)Math.Round(Math.Clamp(normX, 0.0, 1.0) * 32767.0);
        var y = (short)Math.Round(Math.Clamp(normY, 0.0, 1.0) * 32767.0);
        var pkt = WinStreamWireCodec.EncodeMousePacket(new WinStreamMousePacket(
            IsRelative: false,
            HasButtons: buttonEdge != 0,
            HasWheel: wheelDelta != 0,
            IsMouseMove: isMove,
            XOrDx: x,
            YOrDy: y,
            WheelDelta: wheelDelta,
            ButtonMask: buttonMask,
            ButtonEdge: buttonEdge,
            Sequence: seq));
        _ = SendRawSafeAsync(pkt);
    }

    public void SendKeyboardEvent(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (IsViewOnly || !HasActiveTransport || State != ConnectionState.Connected || scanCode == 0) return;
        _ = SendControlJsonAsync(new { t = "key", sc = (int)scanCode, ext = isExtended, up = isKeyUp });
    }

    public void ReleaseAllInputs()
    {
        if (!HasActiveTransport || State != ConnectionState.Connected) return;
        _ = SendControlJsonAsync(new { t = "release_all" });
    }

    public Task SendCtrlAltDelAsync(CancellationToken ct = default)
    {
        if (IsViewOnly || !HasActiveTransport || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "cad" }, ct);
    }

    public Task SetAudioMutedAsync(bool muted, CancellationToken ct = default)
    {
        IsAudioMuted = muted;
        if (!HasActiveTransport || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "audio", on = !muted }, ct);
    }

    public Task SetMicEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        IsMicEnabled = enabled;
        if (!HasActiveTransport || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "mic", on = enabled }, ct);
    }

    public Task SendMicAudioPacketAsync(byte[] packet, CancellationToken ct = default)
    {
        if (!IsMicEnabled || _closing || _disposed || !HasActiveTransport || State != ConnectionState.Connected
            || packet.Length < WinStreamAudioCodec.MicEncodedPacketBytes)
        {
            return Task.CompletedTask;
        }
        return SendRawSafeAsync(packet);
    }

    public Task RequestInstallVirtualMicAsync(CancellationToken ct = default)
    {
        if (!HasActiveTransport || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "mic_install" }, ct);
    }

    public Task NotifyGameModeActiveAsync(bool active, CancellationToken ct = default)
    {
        if (!HasActiveTransport || State != ConnectionState.Connected)
            return Task.CompletedTask;
        return SendControlJsonAsync(new { t = "game_mode", on = active }, ct);
    }

    private void OnIncomingRawDatagram(byte packetType, ReadOnlyMemory<byte> datagram)
    {
        if (_closing || _disposed) return;
        Volatile.Write(ref _lastIncomingTicks, Environment.TickCount64);

        if (packetType == (byte)P2pPacketType.MediaVideoChunk)
        {
            var prevLost = _assembler.LostFrameCount;
            var completed = _assembler.TryPushChunk(datagram.Span, out var frame);
            if (_assembler.TryDequeuePendingNack(out var nackFid, out var nackChunks))
            {
                var nackUtf8 = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "nack", f = nackFid, c = nackChunks }));
                var nackBuf = new byte[1 + nackUtf8.Length];
                nackBuf[0] = (byte)P2pPacketType.MediaControl;
                nackUtf8.CopyTo(nackBuf.AsSpan(1));
                _ = SendRawSafeAsync(nackBuf);
            }
            if (completed)
            {
                Interlocked.Increment(ref _assembledFrameCount);
                if (!_loggedFirstAssembledFrame)
                {
                    _loggedFirstAssembledFrame = true;
                    _logger.LogInformation(
                        "WinStream 收到首个完整视频帧：frameId={FrameId} key={IsKey} bytes={Bytes} hevc={IsHevc} lost={Lost}",
                        frame.FrameId, frame.IsKeyFrame, frame.Payload.Length, frame.IsHevc, _assembler.LostFrameCount);
                }
                if (_assembler.LostFrameCount > prevLost) _waitingForVideoKey = true;
                if (frame.IsKeyFrame) _waitingForVideoKey = false;
                if (_waitingForVideoKey)
                {
                    RequestKeyFrameThrottled();
                    return; // 不把引用缺失帧的 P 帧交给解码器（花屏或长时间等关键帧）。
                }
                _bridge.EnqueueVideoFrame(frame.IsKeyFrame, (long)frame.TimestampMs * 1000L, frame.Payload, frame.IsHevc);
                if (frame.CursorHiddenHint != _lastCursorHiddenHint)
                {
                    _lastCursorHiddenHint = frame.CursorHiddenHint;
                    RemoteCursorHiddenHintChanged?.Invoke(frame.CursorHiddenHint);
                }
            }
            return;
        }

        if (packetType == (byte)P2pPacketType.MediaAudioChunk)
        {
            if (!_loggedFirstAudioFrame)
            {
                _loggedFirstAudioFrame = true;
                _logger.LogInformation("WinStream 收到首个远端音频帧：{Bytes} bytes（muted={Muted}）", datagram.Length, IsAudioMuted);
            }
            if (!IsAudioMuted && datagram.Length >= WinStreamAudioCodec.HeaderBytes + 1)
                AudioPacketReceived?.Invoke(datagram);
            return;
        }

        if (packetType == (byte)P2pPacketType.MediaControl && datagram.Length > 1)
        {
            HandleRemoteControlJson(datagram.Span[1..]);
        }
    }

    private void HandleRemoteControlJson(ReadOnlySpan<byte> utf8Json)
    {
        string text;
        try { text = Encoding.UTF8.GetString(utf8Json); }
        catch { return; }
        HandleRemoteControlJsonText(text);
    }

    private void HandleRemoteControlJsonText(string json)
    {
        if (_closing || _disposed) return;
        Volatile.Write(ref _lastIncomingTicks, Environment.TickCount64);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var tProp)) return;
            var type = tProp.GetString();

            switch (type)
            {
                case "hello_ack":
                {
                    if (root.TryGetProperty("w", out var w) && w.GetInt32() > 0) RemoteWidth = w.GetInt32();
                    if (root.TryGetProperty("h", out var h) && h.GetInt32() > 0) RemoteHeight = h.GetInt32();
                    if (root.TryGetProperty("codec", out var c)) ActiveCodec = c.GetString() ?? "h264";
                    if (root.TryGetProperty("hw", out var hw)) IsHardwareEncode = hw.GetBoolean();
                    if (root.TryGetProperty("enc", out var enc)) EncoderName = enc.GetString() ?? EncoderName;
                    if (root.TryGetProperty("displays", out var d)) DisplayCount = Math.Max(1, d.GetInt32());
                    if (root.TryGetProperty("activeDisplay", out var ad)) ActiveDisplay = ad.GetInt32();
                    var ready = !root.TryGetProperty("ready", out var rProp) || rProp.ValueKind != JsonValueKind.False;
                    _logger.LogInformation("WinStream 收到 hello_ack：{W}×{H} codec={Codec} hw={Hw} enc={Enc} ready={Ready}",
                        RemoteWidth, RemoteHeight, ActiveCodec, IsHardwareEncode, EncoderName, ready);
                    RaiseVideoSizeChanged();
                    _helloAckTcs.TrySetResult(true);
                    break;
                }

                case "pong":
                    if (root.TryGetProperty("ts", out var ts) && ts.TryGetInt64(out var sentMs))
                    {
                        var rtt = (int)Math.Clamp(Environment.TickCount64 - sentMs, 0, 9999);
                        if (rtt > 0 && rtt < _minRttMs) _minRttMs = rtt;
                        _lastJitterMs = _minRttMs < int.MaxValue ? Math.Max(0, rtt - _minRttMs) : 0;
                        _lastRttMs = rtt;
                    }
                    break;

                case "notice":
                    if (root.TryGetProperty("msg", out var msgProp) && msgProp.GetString() is { Length: > 0 } notice)
                    {
                        NoticeRaised?.Invoke(notice);
                    }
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

                case "notice_clear":
                    NoticeCleared?.Invoke();
                    break;

                case "patch":
                case "patch_clear":
                case "patch_erase":
                case "patch_show":
                    PatchMessageReceived?.Invoke(json);
                    break;

                case "cur":
                case "cur_pos":
                    CursorMessageReceived?.Invoke(json);
                    break;

                case "clip":
                    if (root.TryGetProperty("s", out var clipEl) && clipEl.GetString() is { Length: > 0 } clipText)
                        ClipboardTextReceived?.Invoke(clipText);
                    break;

                case "clip_img":
                    if (root.TryGetProperty("d", out var imgEl) && imgEl.GetString() is { Length: > 32 } imgB64)
                    {
                        try
                        {
                            var png = Convert.FromBase64String(imgB64);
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
                    if (root.TryGetProperty("msg", out var fdMsg) && fdMsg.GetString() is { Length: > 0 } doneText)
                        FileTransferNoticeReceived?.Invoke(doneText);
                    break;

                case "stats":
                    var fps = root.TryGetProperty("fps", out var fp) ? fp.GetInt32() : 0;
                    var kbps = root.TryGetProperty("kbps", out var kb) ? kb.GetInt32() : 0;
                    var encMs = root.TryGetProperty("encMs", out var em) ? em.GetDouble() : 0;
                    if (root.TryGetProperty("w", out var sw)) RemoteWidth = sw.GetInt32();
                    if (root.TryGetProperty("h", out var sh)) RemoteHeight = sh.GetInt32();
                    if (root.TryGetProperty("hw", out var shw)) IsHardwareEncode = shw.GetBoolean();
                    if (root.TryGetProperty("codec", out var sc) && sc.GetString() is { Length: > 0 } sCodec) ActiveCodec = sCodec;
                    if (root.TryGetProperty("enc", out var senc)) EncoderName = senc.GetString() ?? EncoderName;
                    var cursorHidden = root.TryGetProperty("cursorHidden", out var ch) && ch.GetBoolean();
                    RaiseVideoSizeChanged();

                    StatsUpdated?.Invoke(new WinStreamStats(
                        RemoteWidth, RemoteHeight, fps, kbps, _lastRttMs, encMs,
                        IsHevc: string.Equals(ActiveCodec, "hevc", StringComparison.OrdinalIgnoreCase),
                        IsHardwareEncode, EncoderName, TransportMode,
                        _assembler.FecRecoveredCount, _assembler.LostFrameCount, cursorHidden,
                        TransportEndpoint));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "忽略无法解析的远端 WinStream 控制消息");
        }
    }

    /// <summary>供 WebView2 前端在回环 WebSocket 建连前兜底投递控制指令。</summary>
    public Task SendFrontendControlJsonAsync(string json) => HandleFrontendControlJsonAsync(json);

    /// <summary>接收复用的 WebView2 player.js 发来的桌面模式鼠标/滚轮/键盘/IDR 指令并转译为二进制 0x52 / 0x53。</summary>
    private Task HandleFrontendControlJsonAsync(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var tProp)) return Task.CompletedTask;
            var type = tProp.GetString();

            if (type == "idr") return RequestKeyFrameAsync();
            if (type == "mods_reset")
            {
                _desktopButtonMask = 0;
                ReleaseAllInputs();
                return Task.CompletedTask;
            }

            // 游戏鼠标模式下，鼠标与键盘全部由 Win32 Raw Input 接管，忽略 WebView2 DOM 事件避免打架。
            if (MouseMode == WinStreamMouseMode.GameRelative)
                return Task.CompletedTask;

            switch (type)
            {
                case "mouse":
                {
                    var action = root.TryGetProperty("a", out var ap) ? ap.GetString() : null;
                    var nx = root.TryGetProperty("x", out var xp) ? xp.GetDouble() : 0;
                    var ny = root.TryGetProperty("y", out var yp) ? yp.GetDouble() : 0;
                    if (action == "move")
                    {
                        SendAbsoluteMouse(nx, ny, buttonMask: _desktopButtonMask, buttonEdge: 0);
                    }
                    else if (action is "down" or "up")
                    {
                        var btn = root.TryGetProperty("b", out var bp) ? bp.GetInt32() : 0;
                        byte bit = btn switch { 0 => 0x01, 2 => 0x02, 1 => 0x04, 3 => 0x08, 4 => 0x10, _ => 0x01 };
                        if (action == "down")
                            _desktopButtonMask |= bit;
                        else
                            _desktopButtonMask = (byte)(_desktopButtonMask & ~bit);
                        SendAbsoluteMouse(nx, ny, _desktopButtonMask, bit);
                    }
                    break;
                }
                case "wheel":
                {
                    var dy = root.TryGetProperty("dy", out var dp) ? dp.GetDouble() : 0;
                    var dx = root.TryGetProperty("dx", out var xp2) ? xp2.GetDouble() : 0;
                    // 120 = 一个滚轮齿距；trackpad 平滑滚动的小步进按比例缩放，不强制进位到整齿（避免触控板飞滚）。
                    var clamp = (int v) => (short)Math.Clamp(v, -1200, 1200);
                    if (Math.Abs(dy) > 0.01)
                    {
                        // 仅发垂直滚轮，不置位 IsMouseMove，避免把光标瞬移回左上角 (0, 0)。
                        SendWheelPacket(clamp((int)Math.Round(dy * 2.0)), horizontal: false);
                    }
                    if (Math.Abs(dx) > 0.01)
                    {
                        SendWheelPacket(clamp((int)Math.Round(dx * 2.0)), horizontal: true);
                    }
                    break;
                }
                case "key":
                {
                    var code = root.TryGetProperty("code", out var cp) ? cp.GetString() : null;
                    var keyVal = root.TryGetProperty("key", out var kp) ? kp.GetString() : null;
                    var isUp = root.TryGetProperty("a", out var ap) && string.Equals(ap.GetString(), "up", StringComparison.Ordinal);
                    if (!string.IsNullOrEmpty(code) && TryMapDomCodeToScanCode(code, out var scanCode, out var isExtended))
                    {
                        SendKeyboardEvent(scanCode, isExtended, isUp);
                    }
                    else if (!isUp && !string.IsNullOrEmpty(keyVal)
                             && keyVal.Length == 1 && !char.IsControl(keyVal[0]))
                    {
                        // 兜底：中文输入法标点符号若无标准 DOM code，直接走 Unicode 文本通道，杜绝丢符号。
                        return SendUnicodeTextAsync(keyVal);
                    }
                    break;
                }
                case "text":
                {
                    var text = root.TryGetProperty("s", out var sp) ? sp.GetString() : null;
                    if (!string.IsNullOrEmpty(text))
                    {
                        return SendUnicodeTextAsync(text);
                    }
                    break;
                }
            }
        }
        catch { }

        return Task.CompletedTask;
    }

    internal static bool TryMapDomCodeToScanCode(string code, out ushort scanCode, out bool isExtended)
    {
        isExtended = false;
        scanCode = code switch
        {
            "Escape" => 0x01,
            "Digit1" => 0x02, "Digit2" => 0x03, "Digit3" => 0x04, "Digit4" => 0x05, "Digit5" => 0x06,
            "Digit6" => 0x07, "Digit7" => 0x08, "Digit8" => 0x09, "Digit9" => 0x0A, "Digit0" => 0x0B,
            "Minus" => 0x0C, "Equal" => 0x0D, "Backspace" => 0x0E, "Tab" => 0x0F,
            "KeyQ" => 0x10, "KeyW" => 0x11, "KeyE" => 0x12, "KeyR" => 0x13, "KeyT" => 0x14,
            "KeyY" => 0x15, "KeyU" => 0x16, "KeyI" => 0x17, "KeyO" => 0x18, "KeyP" => 0x19,
            "BracketLeft" => 0x1A, "BracketRight" => 0x1B, "Enter" => 0x1C, "ControlLeft" => 0x1D,
            "KeyA" => 0x1E, "KeyS" => 0x1F, "KeyD" => 0x20, "KeyF" => 0x21, "KeyG" => 0x22,
            "KeyH" => 0x23, "KeyJ" => 0x24, "KeyK" => 0x25, "KeyL" => 0x26,
            "Semicolon" => 0x27, "Quote" => 0x28, "Backquote" => 0x29, "ShiftLeft" => 0x2A,
            "Backslash" => 0x2B,
            "KeyZ" => 0x2C, "KeyX" => 0x2D, "KeyC" => 0x2E, "KeyV" => 0x2F, "KeyB" => 0x30,
            "KeyN" => 0x31, "KeyM" => 0x32, "Comma" => 0x33, "Period" => 0x34, "Slash" => 0x35,
            "ShiftRight" => 0x36, "NumpadMultiply" => 0x37, "AltLeft" => 0x38, "Space" => 0x39,
            "CapsLock" => 0x3A,
            "F1" => 0x3B, "F2" => 0x3C, "F3" => 0x3D, "F4" => 0x3E, "F5" => 0x3F, "F6" => 0x40,
            "F7" => 0x41, "F8" => 0x42, "F9" => 0x43, "F10" => 0x44,
            "NumLock" => 0x45, "ScrollLock" => 0x46,
            "Numpad7" => 0x47, "Numpad8" => 0x48, "Numpad9" => 0x49, "NumpadSubtract" => 0x4A,
            "Numpad4" => 0x4B, "Numpad5" => 0x4C, "Numpad6" => 0x4D, "NumpadAdd" => 0x4E,
            "Numpad1" => 0x4F, "Numpad2" => 0x50, "Numpad3" => 0x51, "Numpad0" => 0x52, "NumpadDecimal" => 0x53,
            "F11" => 0x57, "F12" => 0x58,
            _ => 0,
        };
        if (scanCode != 0) return true;

        isExtended = true;
        scanCode = code switch
        {
            "NumpadEnter" => 0x1C,
            "ControlRight" => 0x1D,
            "NumpadDivide" => 0x35,
            "PrintScreen" => 0x37,
            "AltRight" => 0x38,
            "Home" => 0x47,
            "ArrowUp" => 0x48,
            "PageUp" => 0x49,
            "ArrowLeft" => 0x4B,
            "ArrowRight" => 0x4D,
            "End" => 0x4F,
            "ArrowDown" => 0x50,
            "PageDown" => 0x51,
            "Insert" => 0x52,
            "Delete" => 0x53,
            "MetaLeft" => 0x5B,
            "MetaRight" => 0x5C,
            "ContextMenu" => 0x5D,
            _ => 0,
        };
        return scanCode != 0;
    }

    private void RequestKeyFrameThrottled()
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Volatile.Read(ref _lastIdrRequestTicks);
        // 【紧急修复】降低节流时间从 650ms 到 200ms，丢帧时更激进地请求 IDR，避免长时间卡住
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds < 200)
            return;
        Volatile.Write(ref _lastIdrRequestTicks, now);
        _ = RequestKeyFrameAsync();
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            var tick = 0;
            // 250ms 极速网络反馈节拍：2× 更敏捷的 GCC 拥塞自适应与动态 FEC 调节。
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                tick++;
                // 断线检测：连接建立后若 10 秒内没有收到任何被控端数据报（pong/视频/stats 全无），
                // 判定对端已失联（进程退出 / 链路死亡），转 Failed 而不是永远停在「等待首帧」。
                if (!_closing && !_disposed)
                {
                    var last = Volatile.Read(ref _lastIncomingTicks);
                    if (last != 0 && Environment.TickCount64 - last > 10_000)
                    {
                        Fail(ConnectionErrorCode.Timeout, "被控端无响应超过 10 秒，连接已中断。");
                        return;
                    }
                }

                // 每 250ms 回传实时丢包率、RTT 抖动与接收码率，驱动被控端 GCC 自适应码控 + 动态 FEC 比例。
                var (lossRate, bytes) = _assembler.ConsumeWindowStats();
                var recvKbps = (int)(bytes * 8 / 250);
                var isLan = TransportMode.Contains("内网", StringComparison.Ordinal);
                var isRelay = TransportMode.Contains("中继", StringComparison.Ordinal);
                await SendControlJsonAsync(new
                {
                    t = "net_fb",
                    loss = Math.Round(lossRate, 4),
                    rtt = _lastRttMs,
                    jitter = _lastJitterMs,
                    kbps = recvKbps,
                    lan = isLan,
                    relay = isRelay,
                }, ct).ConfigureAwait(false);

                if ((tick & 7) == 0)
                {
                    await SendControlJsonAsync(new { t = "ping", ts = Environment.TickCount64 }, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 发送控制消息：优先写可靠控制流（有序、去重、重传，单次即达，绝不再三发造成重复按键/重建）；
    /// 控制流不可用时退回单发 UDP 数据报（兼容旧版被控端）。写流带 2 秒超时，绝不阻塞调用方。
    /// </summary>
    private async Task SendControlJsonAsync(object payload, CancellationToken ct = default)
    {
        if (!HasActiveTransport || _disposed) return;
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

        var stream = _controlStream;
        if (stream is not null)
        {
            try
            {
                using var wcts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, ct);
                wcts.CancelAfter(TimeSpan.FromSeconds(2));
                await _controlWriteLock.WaitAsync(wcts.Token).ConfigureAwait(false);
                try
                {
                    var frame = new byte[json.Length + 1];
                    json.CopyTo(frame, 0);
                    frame[^1] = (byte)'\n';
                    // 一旦持锁进入流写入，严格使用会话生命周期 token 原子写完一整行 JSON，
                    // 绝不用短超时中途取消导致只发出半行字节撕裂后续控制消息！
                    await stream.WriteAsync(frame, _lifecycleCts.Token).ConfigureAwait(false);
                }
                finally { _controlWriteLock.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException)
            {
                _logger.LogDebug(ex, "WinStream 控制流写入失败");
            }
            return;
        }

        if (_closing) return;
        var buf = new byte[1 + json.Length];
        buf[0] = (byte)P2pPacketType.MediaControl;
        json.CopyTo(buf.AsSpan(1));
        await SendRawSafeAsync(buf, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 可靠大载荷控制发送（用于剪贴板文件与拖拽文件分块）：
    /// 绝不因 2 秒短超时静默丢块；等锁阶段响应调用方取消，一旦拿到写锁即原子写完一整行 JSON 避免撕裂字节流。
    /// </summary>
    private async Task SendReliableControlJsonAsync(object payload, CancellationToken ct)
    {
        if (!HasActiveTransport || _disposed || _closing)
            throw new IOException("WinStream 控制通道已关闭。");
        var stream = _controlStream ?? throw new IOException("WinStream 可靠控制流未就绪，无法可靠传输文件。");
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, ct);
        await _controlWriteLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
        try
        {
            var frame = new byte[json.Length + 1];
            json.CopyTo(frame, 0);
            frame[^1] = (byte)'\n';
            await stream.WriteAsync(frame, _lifecycleCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _controlWriteLock.Release();
        }
    }

    private async Task SendRawSafeAsync(byte[] payload, CancellationToken ct = default)
    {
        if (!HasActiveTransport || _closing || _disposed) return;
        try
        {
            if (_tcpChannel is { } tcp)
            {
                await tcp.SendRawDatagramAsync(payload, ct).ConfigureAwait(false);
            }
            else if (_p2pRoute is { } p2p)
            {
                await p2p.Mux.SendRawDatagramAsync(payload, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or System.Net.Sockets.SocketException)
        {
            _logger.LogDebug(ex, "WinStream 传输发送已停止");
        }
    }

    public async Task DisconnectAsync()
    {
        if (_closing) return;
        _closing = true;
        _desktopButtonMask = 0;
        // 优雅断开：经可靠控制流有界等待 release_all 送达（400ms 上限），避免本端按下的键/按钮残留为卡键。
        if (_controlStream is not null && !_disposed)
        {
            using var relCts = new CancellationTokenSource(400);
            try { await SendControlJsonAsync(new { t = "release_all" }, relCts.Token).ConfigureAwait(false); }
            catch { }
        }
        // 立即取消正在进行的 P2P 打洞或握手（点「取消连接」秒级中止）。
        try { _lifecycleCts.Cancel(); } catch { }
        SetState(ConnectionState.Disconnected);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _closing = true;
        try { _lifecycleCts.Cancel(); } catch { }

        if (_tcpChannel is not null)
        {
            _tcpChannel.RawDatagramReceived -= OnIncomingRawDatagram;
            await _tcpChannel.DisposeAsync().ConfigureAwait(false);
            _tcpChannel = null;
        }

        if (_p2pRoute is not null)
        {
            _p2pRoute.Mux.RawDatagramReceived -= OnIncomingRawDatagram;
            if (!ReferenceEquals(_p2pRoute, _request.Route))
            {
                await _p2pRoute.DisposeAsync().ConfigureAwait(false);
            }
            _p2pRoute = null;
        }
        if (_request.Route is not null)
        {
            await _request.Route.DisposeAsync().ConfigureAwait(false);
        }

        if (_controlReadLoop is not null)
        {
            try { await _controlReadLoop.ConfigureAwait(false); } catch { }
        }
        if (_pingLoop is not null)
        {
            try { await _pingLoop.ConfigureAwait(false); } catch { }
        }

        if (_fileReadLoop is not null)
        {
            try { await _fileReadLoop.ConfigureAwait(false); } catch { }
        }
        var fStream = Interlocked.Exchange(ref _p2pFileStream, null);
        if (fStream is not null)
        {
            try { await fStream.CloseGracefullyAsync().ConfigureAwait(false); } catch { }
            try { fStream.Dispose(); } catch { }
        }

        var stream = Interlocked.Exchange(ref _controlStream, null);
        if (stream is not null)
        {
            try { stream.Dispose(); } catch { }
        }

        await _bridge.DisposeAsync().ConfigureAwait(false);
        _clipFiles.Dispose();
        _fileWriteLock.Dispose();
        _request.Credential?.Dispose();
        _lifecycleCts.Dispose();
        SetState(ConnectionState.Closed);
    }

    private void Fail(ConnectionErrorCode code, string message)
    {
        ErrorCode = code;
        ErrorMessage = message;
        SetState(ConnectionState.Failed);
    }

    private void SetState(ConnectionState next)
    {
        var old = State;
        if (old == next) return;
        State = next;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(old, next, ErrorCode, ErrorMessage));
    }

    internal void RaiseNotice(string text) => NoticeRaised?.Invoke(text);

    /// <summary>编码分辨率变化（hello_ack / stats）时通知视图：立即下发 expectedSize 给播放器，不等 1s 级 stats。</summary>
    private int _lastNotifiedWidth;
    private int _lastNotifiedHeight;

    private void RaiseVideoSizeChanged()
    {
        if (RemoteWidth == _lastNotifiedWidth && RemoteHeight == _lastNotifiedHeight) return;
        _lastNotifiedWidth = RemoteWidth;
        _lastNotifiedHeight = RemoteHeight;
        try { VideoSizeChanged?.Invoke(RemoteWidth, RemoteHeight); }
        catch (Exception ex) { _logger.LogDebug(ex, "VideoSizeChanged 订阅方异常"); }
    }
}
