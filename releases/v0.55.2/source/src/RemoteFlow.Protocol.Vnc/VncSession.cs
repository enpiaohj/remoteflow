using System.Net.Http;
using System.Net.Sockets;
using MarcusW.VncClient;
using MarcusW.VncClient.Output;
using MarcusW.VncClient.Protocol;
using MarcusW.VncClient.Protocol.Implementation;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using MarcusW.VncClient.Protocol.Implementation.Services.Transports;
using MarcusW.VncClient.Protocol.SecurityTypes;
using MarcusW.VncClient.Security;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Vmware;
using VncConnectionState = MarcusW.VncClient.ConnectionState;
using VncExtendedClipboardData = MarcusW.VncClient.Protocol.Implementation.ExtendedClipboardData;
using VncExtendedClipboardFormat = MarcusW.VncClient.Protocol.Implementation.ExtendedClipboardFormat;
using VncLedState = MarcusW.VncClient.Protocol.Implementation.EncodingTypes.Pseudo.LedState;
using VncLibClient = MarcusW.VncClient.VncClient;

// System.Net.Sockets 与 MarcusW.VncClient 都定义了同名类型，
// 这里显式指向 RemoteFlow 领域模型中的枚举。
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;

namespace RemoteFlow.Protocol.Vnc;

/// <summary>
/// VNC / macOS Screen Sharing 会话。基于 RFB 协议的纯托管实现，无原生依赖。
/// </summary>
public sealed partial class VncSession : IRemoteSession, IAuthenticationHandler, IRemotePowerSession
{
    private readonly SessionRequest _request;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;

    private RfbConnection? _connection;
    private ResolvedCredential? _credential;

    /// <summary>连接期间保留的密码副本。RFB 在重连时可能再次索取认证输入。</summary>
    private string? _password;

    private volatile bool _disposed;
    private int _observedPointerWrite;
    private int _observedKeyWrite;

    /// <summary>
    /// 会话级取消源：关闭（Disconnect / Dispose / 远端关闭释放）时取消，
    /// 使在途 <see cref="ConnectAsync"/> 能立刻中断握手 / 建流，而不是干等协议库超时。
    /// </summary>
    private readonly CancellationTokenSource _lifecycleCts = new();

    /// <summary>会话已进入收尾（Disconnect / Dispose / 远端关闭释放）。置位后不再允许新连接 / 回填复活。</summary>
    private volatile bool _closing;

    /// <summary>
    /// 连接释放认领位。同一连接的多路释放（远端关闭回调 vs UI Disconnect/Dispose）并发时，
    /// 只让第一个认领成功的调用者真正执行 Close/Dispose（Interlocked.Exchange 0→1）。
    /// </summary>
    private int _releaseClaimed;

    private readonly IVmwareConnector? _vmware;
    private string? _userName;

    private string? _vmwareVmReference;
    private bool _vmwareResolutionUnavailable;
    private int? _videoRamKb;
    private bool _videoRamKnown;
    private bool _videoRamNoticeShown;
    private (int Width, int Height)? _lastFittedSize;
    private readonly SemaphoreSlim _resolutionGate = new(1, 1);

    private const string ToolsNotice = "未检测到 VMware Tools 在运行：鼠标指针可能与虚拟机内的位置对不上，分辨率也无法随窗口自动调整。请在虚拟机里安装并启动 VMware Tools，然后重新连接。";

    /// <summary>需要告知用户的非致命提示（如客户机未运行 VMware Tools）。可能在后台线程触发。</summary>
    public event Action<string>? NoticeRaised;

    public VncSession(SessionRequest request, ILoggerFactory loggerFactory, IVmwareConnector? vmware = null)
    {
        _vmware = vmware;
        _request = request;
        _credential = request.Credential;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<VncSession>();

        RenderTarget = new VncRenderTarget();
    }

    public Guid SessionId { get; } = Guid.NewGuid();

    public ProtocolType Protocol => ProtocolType.Vnc;

    public ConnectionProfile Profile => _request.Profile;

    public ConnectionState State { get; private set; } = ConnectionState.Idle;

    public ConnectionErrorCode ErrorCode { get; private set; } = ConnectionErrorCode.None;

    public string? ErrorMessage { get; private set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    /// <summary>远端光标形状变化（协议线程触发；null = 隐藏）。UI 需自行封送主线程。</summary>
    public event Action<VncCursorShape?>? CursorChanged;

    /// <summary>是否已进入关闭 / 收尾流程（Disconnect / Dispose / 远端关闭释放后为 true）。</summary>
    public bool IsClosing => _closing;

    /// <summary>
    /// 收尾：将会话置 <see cref="ConnectionState.Closed"/>（终态，幂等）。
    /// <para>SessionManager 在 teardown + 释放（_disposed 已置位）之后调用；
    /// 不能因已释放而提前返回，Closed 仍需广播，供 UI 移除 Tab / 历史收口。</para>
    /// </summary>
    public void MarkClosed() => SetState(ConnectionState.Closed);

    /// <summary>帧缓冲渲染目标。UI 侧的显示控件从这里取画面。</summary>
    public VncRenderTarget RenderTarget { get; }

    /// <summary>远端桌面尺寸。用于 1:1 显示与坐标换算。</summary>
    public MarcusW.VncClient.Size RemoteSize => _connection?.RemoteFramebufferSize ?? MarcusW.VncClient.Size.Zero;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(VncSession));
        }

        if (_closing || State is ConnectionState.Connecting or ConnectionState.Connected)
        {
            return;
        }

        SetState(ConnectionState.Connecting);
        _frameConnectStarted = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            // 密码在连接期间需要多次可用（认证、断线重连），
            // 因此从凭据取出后立即释放凭据对象本身。
            _password = _credential?.Password;
            _userName = _credential?.Username;
            _credential?.Dispose();
            _credential = null;

            // 会话级取消：调用方 token 与会话关闭流程（Disconnect / Dispose / 远端关）任一取消，
            // 都会打断本次连接（含 ESXi 登录与取票据）。
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifecycleCts.Token);

            var vmwareImplementation = Profile.Vmware.Enabled ? new WebSocketVncImplementation() : null;
            var cursorHandler = new VncCursorHandler(shape => CursorChanged?.Invoke(shape));
            var implementation = (DefaultImplementation?)vmwareImplementation
                ?? new LowLatencyVncImplementation(cursorHandler, Profile.Vnc.RequestUpdatesEarly, _request.Route is not null);
            _tcpImplementation = implementation as LowLatencyVncImplementation;
            // 只有 LowLatencyVncImplementation 会包装解码并登记变化矩形；VMware 路径按整帧发布。
            RenderTarget.TracksRegions = _tcpImplementation is not null;
            var client = new VncLibClient(_loggerFactory, implementation);

            // 经跳转主机时连本机的转发端口；虚拟机控制台不经路由。
            var endpoint = _request.Route is { } route
                ? await route.OpenAsync(Profile.Host, Profile.Port, linkedCts.Token)
                : new RouteEndpoint(Profile.Host, Profile.Port);

            var transport = Profile.Vmware.Enabled
                ? await ResolveVmwareTransportAsync(linkedCts.Token)
                : new TcpTransportParameters
                {
                    Host = endpoint.Host,
                    Port = endpoint.Port
                };

            var parameters = new ConnectParameters
            {
                TransportParameters = transport,
                AuthenticationHandler = this,
                InitialRenderTarget = RenderTarget,

                // 画质旋钮（内网优先清晰 + 省客户端解码 CPU；带宽无所谓）：
                //   JPEG 质量高、不做色度抽样（4:4:4），压缩级别调低（少压 = 服务端 CPU 省、
                //   客户端解码快）。库默认三项都是自动/中档。
                JpegQualityLevel = 92,
                JpegSubsamplingLevel = JpegSubsamplingLevel.None,
                PreferredCompressionLevel = 1,

                // 剪贴板接收依赖 OutputHandler，开启远端 → 本机同步时挂上处理器。其余服务器
                // 输出事件（铃响 / 桌面名 / LED 等）当前无 UI 消费，交 ServerOutputHandler 空实现。
                InitialOutputHandler = Profile.Vnc.ClipboardToLocal
                    ? new ServerOutputHandler(this, _logger)
                    : null,

                ConnectTimeout = TimeSpan.FromSeconds(Math.Max(Profile.Vnc.ConnectTimeoutSeconds, 5)),
                AllowSharedConnection = Profile.Vnc.SharedConnection,

                // 断线由 UI 显示轻量状态层并提供「重新连接」，
                // 不让协议库在后台无限重试，避免用户看不到真实状态。
                MaxReconnectAttempts = 0
            };

            var connection = await client.ConnectAsync(parameters, linkedCts.Token);

            // 库的初始 SetEncodings 是固定的最小集：补发完整的一条，ESXi 才会下发光标形状而不是把指针画进画面。
            if (vmwareImplementation is not null)
            {
                connection.CursorHandler = cursorHandler;
                connection.EnqueueMessage(new MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing.SetEncodingsMessage(
                    vmwareImplementation.ClientEncodings));
            }

            // 连接在关闭 / 释放流程启动后才返回：禁止把迟到连接回填给已释放 / 已 closing 的会话，
            // 否则会让已 Disconnected / 已释放的会话复活。这里立即释放迟到连接。
            if (_disposed || _closing)
            {
                DisposeLateConnection(connection);
                return;
            }

            // 原子认领连接槽位（检查 + 赋值一体）：仅当槽位仍为空（无既有连接）才写入。
            // CompareExchange 返回原值：返回非 null 说明槽位已被并发路径占用 / 释放流程接管，
            // 放弃这条迟到连接，绝不覆盖既有连接。
            if (Interlocked.CompareExchange(ref _connection, connection, null) is not null)
            {
                DisposeLateConnection(connection);
                return;
            }

            connection.PropertyChanged += OnConnectionPropertyChanged;

            // 认领成功后再次确认：关闭流程若恰在「检查 + 认领」之间启动，撤销写入并释放。
            // 若释放已被并发 Disconnect/Dispose 认领，槽位中的连接由认领者负责释放，这里不再重复释放。
            if (_disposed || _closing)
            {
                connection.PropertyChanged -= OnConnectionPropertyChanged;

                if (TryClaimRelease())
                {
                    Interlocked.Exchange(ref _connection, null);
                    await CloseAndDisposeConnectionAsync(connection);
                }

                return;
            }

            SetState(ConnectionState.Connected);

            if (Profile.Vmware.Enabled && _vmwareResolutionUnavailable)
            {
                NoticeRaised?.Invoke(ToolsNotice);
            }

            if (Profile.Vmware.Enabled)
            {
                _logger.LogInformation("VNC 会话 {SessionId} 编码：{Encodings}", SessionId,
                    string.Join("、", connection.UsedEncodingTypes.Select(e => e.Name)));
            }

            _logger.LogInformation(
                "VNC 会话 {SessionId} 已连接 {Host}:{Port}，远端桌面 {Width}x{Height}，经 SSH 跳转={ViaJump}，仅查看={ViewOnly}，认证方式={SecurityType}",
                SessionId, Profile.Host, Profile.Port,
                connection.RemoteFramebufferSize.Width, connection.RemoteFramebufferSize.Height,
                _request.Route is not null, Profile.Vnc.ViewOnly, connection.UsedSecurityType?.Name);
        }
        catch (OperationCanceledException)
        {
            // 取消若来自关闭流程（Disconnect / Dispose / 远端关），会话已在收尾，不再标 Failed。
            if (_disposed || _closing)
            {
                return;
            }

            Fail(ConnectionErrorCode.Cancelled, null);
        }
        catch (Exception ex)
        {
            // 关闭流程已在收尾时，交由 Disconnect / Dispose 统一收敛，不把已断开的会话标成 Failed。
            if (_disposed || _closing)
            {
                return;
            }

            Fail(MapError(ex), ex);
        }
        finally
        {
            _credential?.Dispose();
            _credential = null;
        }
    }

    public async Task DisconnectAsync()
    {
        // 先标记收尾并取消会话级 CTS：在途 ConnectAsync 会立刻中断，而不是继续握手 / 建流。
        _closing = true;
        CancelLifecycle();
        StopPointerMoves();

        // 幂等空安全：连接已 null / 已在释放中时 ReleaseConnectionAsync 直接返回。
        await ReleaseConnectionAsync();

        // Closed 为终态：若已被 MarkClosed 置 Closed，后续迟到的断开收尾不得回退到 Disconnected。
        if (State is not (ConnectionState.Failed or ConnectionState.Disconnected or ConnectionState.Closed))
        {
            SetState(ConnectionState.Disconnected);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 先走同一套幂等断开：标记收尾 → 取消会话 CTS → 释放连接 → 置 Disconnected。
        await DisconnectAsync();

        if (_request.Route is { } route)
        {
            await route.DisposeAsync();
        }

        RenderTarget.Dispose();

        _credential?.Dispose();
        _credential = null;
        _password = null;

        try
        {
            _lifecycleCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // CTS 已释放属预期，忽略。
        }
    }

    // ── 剪贴板（远端 → 本机）────────────────────────────────────

    /// <summary>
    /// 远端剪贴板文本到达（server → client CutText）。
    /// <para>
    /// <b>在协议库线程上触发</b>，且协议层<b>不接触系统剪贴板</b>——写剪贴板是 UI 框架
    /// 的职责（WPF 的 <c>Clipboard</c> 与 macOS 的 <c>NSPasteboard</c> 语义、线程要求
    /// 都不同）。订阅方负责封送到自己的 UI 线程并处理写入失败。
    /// </para>
    /// <para>
    /// 事件参数是远端复制的正文，<b>可能含密码等敏感内容</b>：订阅方不得写入日志。
    /// 连接级开关 <c>Profile.Vnc.ClipboardToLocal</c> 与连接状态已在此处把关，
    /// 事件只在应当回写时触发。
    /// </para>
    /// </summary>
    public event EventHandler<string>? ClipboardTextReceived;

    private void HandleServerClipboard(string text)
    {
        // 连接级开关与连接状态双重把关：开关关闭或会话已不在连接态时直接丢弃。
        if (!Profile.Vnc.ClipboardToLocal || State != ConnectionState.Connected || _closing)
        {
            return;
        }

        // 空白内容视为远端清空剪贴板，不回写本机——避免远端一次清空把本机正在用的内容覆盖掉。
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // 记下这次内容：焦点回到画面时本机剪贴板就是它，不必再发回给远端。
        Volatile.Write(ref _lastSyncedClipboard, text.ReplaceLineEndings("\n"));

        // 不以日志形式记录剪贴板正文：远端复制内容可能含密码 / 敏感信息。
        _logger.LogInformation("VNC 会话 {SessionId} 收到远端剪贴板更新（远端 → 本机）", SessionId);

        try
        {
            ClipboardTextReceived?.Invoke(this, text);
        }
        catch (Exception ex)
        {
            // 订阅方异常不得让协议线程崩溃。
            _logger.LogWarning(ex, "VNC 会话 {SessionId} 分发远端剪贴板事件失败", SessionId);
        }
    }

    /// <summary>
    /// 服务器输出事件处理器。当前只消费剪贴板（远端 → 本机接收）；其余服务器输出事件
    /// （铃响、桌面名、指针模式、LED、扩展剪贴板）应用层没有消费方，保持空实现。
    /// <para>
    /// 帧缓冲渲染不走本接口——它由 <see cref="ConnectParameters.InitialRenderTarget"/>
    /// 交给 <see cref="VncRenderTarget"/>，因此这里空实现不会影响画面 / 输入 / 缩放。
    /// </para>
    /// </summary>
    private sealed class ServerOutputHandler(VncSession session, ILogger logger) : IOutputHandler
    {
        public void RingBell()
        {
            // 暂无铃声提示 UI。
        }

        public void HandleServerClipboardUpdate(string text) => session.HandleServerClipboard(text);

        public void HandleDesktopNameChange(string name)
        {
            // 桌面名暂无展示位置；仅 Debug 留痕便于排查。
            logger.LogDebug("VNC 会话 {SessionId} 远端桌面名变更为 {Name}", session.SessionId, name);
        }

        public void HandleXvpOperationFailed()
        {
            // 本端不会发起 XVP 操作（关机 / 重启 / 复位），收到失败通知无消费方。
        }

        public void HandlePointerModeChange(bool relativeMode)
        {
            // 本端始终按远端桌面绝对坐标发送指针事件（SendPointerEvent），
            // 与既有行为保持一致；相对模式切换不做处理。
        }

        public void HandleLedStateChange(VncLedState ledState)
        {
            // 远端键盘 LED 状态无本地展示。
        }

        public void HandleExtendedClipboardNotify(VncExtendedClipboardFormat availableFormats)
        {
            // 扩展剪贴板（富文本 / 图片 / 文件）需双向协商，本版不做假实现；空实现即不参与。
        }

        public void HandleExtendedClipboardData(VncExtendedClipboardData data)
        {
            // 见 HandleExtendedClipboardNotify。
        }

        public void HandleExtendedClipboardRequest(VncExtendedClipboardFormat requestedFormats)
        {
            // 服务器请求读取本机剪贴板：本版不实现本机 → 远端发送，直接忽略。
        }
    }

    // ── 生命周期 helpers ──────────────────────────────────────────

    /// <summary>取消会话级 CTS。幂等；CTS 已被释放时静默忽略。</summary>
    private void CancelLifecycle()
    {
        try
        {
            _lifecycleCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // CTS 已释放属预期，忽略。
        }
    }

    /// <summary>
    /// 幂等释放当前连接：认领释放 → 原子摘除槽位 → 退订状态事件 → 优雅关闭（已 Closed 则跳过）→ Dispose。
    /// 连接已 null 时直接返回。Disconnect / Dispose / 远端关闭多路收敛共用此方法，同一连接只释放一次。
    /// </summary>
    private async Task ReleaseConnectionAsync()
    {
        // 槽位空（无连接，或连接在途尚未写入）时无需释放；此时由迟到的 ConnectAsync 自行释放。
        if (_connection is null)
        {
            return;
        }

        // 认领释放：远端关闭回调与 UI Disconnect/Dispose 并发时，只让第一个成功者执行真正的收尾。
        if (!TryClaimRelease())
        {
            return;
        }

        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is null)
        {
            return;
        }

        connection.PropertyChanged -= OnConnectionPropertyChanged;

        await CloseAndDisposeConnectionAsync(connection);
    }

    /// <summary>
    /// 库状态已终（Closed / Interrupted / ReconnectFailed）时立即释放连接，不再残留到关 Tab。
    /// <para>
    /// 由库的 PropertyChanged 回调触发。库在关闭 / 重连收尾路径持有内部信号量，若在本回调里
    /// 同步调用 CloseAsync / Dispose 会与库自身收尾互相等待（自锁 / 死锁）；因此这里只同步摘除
    /// 引用并退订，把真正的 Close / Dispose 放到后台异步执行。
    /// </para>
    /// </summary>
    private void ReleaseConnectionOnRemoteClose(RfbConnection connection)
    {
        // 与 UI Disconnect/Dispose 并发：只让一路真正释放同一连接。
        if (!TryClaimRelease())
        {
            return;
        }

        // 原子摘除：仅当槽位仍指向本连接才清空，避免误清并发写入的新连接。
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _connection, null, connection), connection))
        {
            return;
        }

        connection.PropertyChanged -= OnConnectionPropertyChanged;

        // 库可能在持有内部信号量的线程上触发本回调（例如重连放弃路径在持锁时置 Closed），
        // 若在这里同步执行 Close/Dispose 会与库自身收尾互相等待（自锁）。放到线程池异步执行。
        _ = Task.Run(() => CloseAndDisposeConnectionAsync(connection));
    }

    /// <summary>认领「连接释放」。0→1 成功返回 true 的调用者负责真正释放；其余并发释放路径直接返回。</summary>
    private bool TryClaimRelease() => Interlocked.Exchange(ref _releaseClaimed, 1) == 0;

    /// <summary>释放一条从未进入会话槽位（迟到 / 未认领）的连接。同步幂等，异常只记录。</summary>
    private void DisposeLateConnection(RfbConnection connection)
    {
        try
        {
            connection.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VNC 会话 {SessionId} 释放迟到连接时出现异常", SessionId);
        }
    }

    /// <summary>关闭并释放单个连接。任何异常只记录，不向调用方传播（供后台 fire-and-forget 调用）。</summary>
    private async Task CloseAndDisposeConnectionAsync(RfbConnection connection)
    {
        StopPointerMoves();
        try
        {
            // 已 Closed 的连接无需再走 CloseAsync（会重复收尾）；直接 Dispose 即可。
            if (connection.ConnectionState != VncConnectionState.Closed)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VNC 会话 {SessionId} 关闭连接时出现异常", SessionId);
        }

        try
        {
            connection.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VNC 会话 {SessionId} 释放连接时出现异常", SessionId);
        }
    }

    // ── 输入转发 ──────────────────────────────────────────────────

    /// <summary>发送按键事件。</summary>
    public void SendKeyEvent(KeySymbol keySymbol, bool isDown)
    {
        lock (_pointerSync)
        {
            if (!CanSendInput)
            {
                return;
            }

            FlushPointerMove();
            var observeWrite = isDown && _logger.IsEnabled(LogLevel.Debug)
                && Interlocked.Exchange(ref _observedKeyWrite, 1) == 0;
            if (!TryEnqueue(new KeyEventMessage(isDown, keySymbol), observeWrite))
            {
                // keysym 是用户输入，可能是密码。日志只记录发送结果。
                _logger.LogDebug("VNC 会话 {SessionId} 按键事件未能入队", SessionId);
            }
        }
    }

    /// <summary>
    /// 发送 Ctrl+Alt+Del。本机按下的 Ctrl+Alt+Del 会被本地 Windows 拦截，到不了远端；
    /// 因此用三个键依次按下、再反向抬起，由远端把这个组合识别为安全注意序列（锁屏界面常需要）。
    /// </summary>
    public void SendCtrlAltDelete()
    {
        KeySymbol[] keys = [KeySymbol.Control_L, KeySymbol.Alt_L, KeySymbol.Delete];
        foreach (var key in keys)
        {
            SendKeyEvent(key, isDown: true);
        }

        foreach (var key in keys.Reverse())
        {
            SendKeyEvent(key, isDown: false);
        }
    }

    /// <summary>
    /// 可以请求 VMware 控制台分辨率：VMware 虚拟机、已连接，且客户机运行着 VMware Tools。
    /// ESXi 的 RFB 服务不支持由客户端改分辨率，必须经管理 API（SetScreenResolution），而它依赖 Tools。
    /// </summary>
    public bool CanRequestVmwareResolution
        => Profile.Vmware.Enabled && State == ConnectionState.Connected && !_vmwareResolutionUnavailable
           && _vmwareVmReference is not null;

    /// <summary>
    /// 请求把虚拟机控制台分辨率调成指定值。每次用独立的 API 会话完成后立即注销；
    /// 同一时刻只允许一个请求在途。客户机未运行 VMware Tools 时记住这一点，不再重复尝试。
    /// 返回 true 表示请求已被服务器接受（实际分辨率变化会经 RFB 的桌面尺寸通知到达）。
    /// </summary>
    public async Task<bool> RequestVmwareResolutionAsync(int width, int height)
    {
        if (!CanRequestVmwareResolution || _vmware is null || string.IsNullOrEmpty(_userName) || string.IsNullOrEmpty(_password))
        {
            return false;
        }

        if (!await _resolutionGate.WaitAsync(0))
        {
            return false;
        }

        try
        {
            var ct = _lifecycleCts.Token;
            await using var api = await _vmware.ConnectAsync(
                Profile.Host, Profile.Port, Profile.Vmware.CertPinSha256, _userName, _password, ct);

            // 先按显存上限收敛：超过上限时客户机会整个忽略请求，控制台变大而画面不动、留出黑边。
            if (!_videoRamKnown)
            {
                try
                {
                    _videoRamKb = await api.GetVideoMemoryKbAsync(_vmwareVmReference!, ct);
                }
                catch (VsphereApiException)
                {
                    _videoRamKb = null;
                }

                _videoRamKnown = true;
            }

            var (fitWidth, fitHeight) = VmwareResolution.Fit(width, height, _videoRamKb);
            if (_lastFittedSize == (fitWidth, fitHeight))
            {
                return false; // 收敛后与上次相同：不重复请求。
            }

            await api.SetScreenResolutionAsync(_vmwareVmReference!, fitWidth, fitHeight, ct);
            _lastFittedSize = (fitWidth, fitHeight);
            _logger.LogInformation(
                "VNC 会话 {SessionId} 已请求 VMware 控制台分辨率 {Width}x{Height}（期望 {WantedWidth}x{WantedHeight}，显存 {VideoRamKb} KB）",
                SessionId, fitWidth, fitHeight, width, height, _videoRamKb);

            if (VmwareResolution.IsConstrained(width, height, fitWidth, fitHeight) && !_videoRamNoticeShown)
            {
                _videoRamNoticeShown = true;
                var mb = (_videoRamKb ?? VmwareResolution.DefaultVideoRamKb) / 1024;
                NoticeRaised?.Invoke(
                    $"这台虚拟机的显存只有 {mb} MB，最大只能支持约 {fitWidth}×{fitHeight} 的清晰画面，所以画面没有铺满窗口。" +
                    "要获得更大的清晰画面，请关机后在 ESXi 里调大该虚拟机的显存（视频卡内存）。");
            }

            return true;
        }
        catch (VsphereApiException ex) when (ex.FaultCode == "ToolsUnavailable")
        {
            _vmwareResolutionUnavailable = true;
            NoticeRaised?.Invoke(ToolsNotice);
            return false;
        }
        catch (Exception ex) when (ex is VsphereApiException or HttpRequestException or OperationCanceledException)
        {
            // 调整分辨率只是锦上添花：失败不影响会话，也不弹窗；只记一条不含敏感信息的调试日志。
            _logger.LogDebug("VNC 会话 {SessionId} 请求分辨率未成功：{Type}", SessionId, ex.GetType().Name);
            return false;
        }
        finally
        {
            _resolutionGate.Release();
        }
    }

    /// <summary>发送一次完整的按键（按下并抬起），用于文本输入。</summary>
    public void SendKeyStroke(KeySymbol keySymbol)
    {
        SendKeyEvent(keySymbol, isDown: true);
        SendKeyEvent(keySymbol, isDown: false);
    }

    /// <summary>
    /// 把输入消息入队。泛型携带<b>具体</b>的消息类型描述符（TMessageType），
    /// 而不是收窄成基接口——否则库会按“任意首个”类型描述符序列化实际消息，
    /// 发送循环抛 ArgumentException 直接死亡，远端收不到任何输入。
    /// </summary>
    private bool TryEnqueue<TMessageType>(
        MarcusW.VncClient.Protocol.MessageTypes.IOutgoingMessage<TMessageType> message, bool observeWrite = false)
        where TMessageType : class, MarcusW.VncClient.Protocol.MessageTypes.IOutgoingMessageType
    {
        var connection = _connection;
        if (connection is null || _closing || State != ConnectionState.Connected)
        {
            return false;
        }

        try
        {
            if (observeWrite)
            {
                // 首条鼠标按下和首条键盘按下仍走原有队列，仅通过库的完成任务观察传输层写入结果。
                _ = ObserveInputWriteAsync(connection.SendMessageAsync(message), typeof(TMessageType).Name);
                return true;
            }

            connection.EnqueueMessage(message);
            return true;
        }
        catch (Exception ex)
        {
            // 队列已中止或连接正在关闭时发送会失败，交由状态变化事件统一处理。
            _logger.LogWarning(ex, "VNC 会话 {SessionId} 发送输入失败（发送队列可能已中止）", SessionId);
            return false;
        }
    }

    private async Task ObserveInputWriteAsync(Task sent, string inputType)
    {
        try
        {
            await sent.ConfigureAwait(false);
            _logger.LogDebug("VNC 会话 {SessionId} 首条 {InputType} 已写入传输层", SessionId, inputType);
        }
        catch (Exception ex)
        {
            // 诊断只记录消息类型和异常类型，避免输出实际按键或鼠标内容。
            _logger.LogDebug("VNC 会话 {SessionId} 首条 {InputType} 写入未完成（{ErrorType}）",
                SessionId, inputType, ex.GetType().Name);
        }
    }

    // ── 认证 ──────────────────────────────────────────────────────

    /// <summary>
    /// 提供认证输入。由协议库在握手阶段回调。
    /// <para>
    /// VNC 标准认证只需密码；部分服务端（如带用户名的 VeNCrypt）会索取用户名+密码。
    /// </para>
    /// </summary>
    public Task<TInput> ProvideAuthenticationInputAsync<TInput>(
        RfbConnection connection, ISecurityType securityType, IAuthenticationInputRequest<TInput> request)
        where TInput : class, IAuthenticationInput
    {
        if (typeof(TInput) == typeof(PasswordAuthenticationInput))
        {
            if (string.IsNullOrEmpty(_password))
            {
                throw new ConnectionException(
                    ConnectionErrorCode.CredentialMissing,
                    "该 VNC 服务器要求密码，但所选凭据未提供密码。");
            }

            return Task.FromResult((TInput)(object)new PasswordAuthenticationInput(_password));
        }

        if (typeof(TInput) == typeof(CredentialsAuthenticationInput))
        {
            return Task.FromResult((TInput)(object)new CredentialsAuthenticationInput(
                Profile.Vnc.ViewOnly ? string.Empty : GetUsername(), _password ?? string.Empty));
        }

        throw new ConnectionException(
            ConnectionErrorCode.ProtocolNegotiationFailed,
            $"该 VNC 服务器要求的认证方式（{securityType.Name}）暂不支持。");
    }

    private string GetUsername() => _request.Credential?.Username ?? string.Empty;

    // ── 状态跟踪 ──────────────────────────────────────────────────

    private void OnConnectionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RfbConnection.RemoteFramebufferSize) && _connection is { } sized)
        {
            _logger.LogInformation("VNC 会话 {SessionId} 远端桌面尺寸变为 {Width}x{Height}",
                SessionId, sized.RemoteFramebufferSize.Width, sized.RemoteFramebufferSize.Height);
            return;
        }

        if (e.PropertyName != nameof(RfbConnection.ConnectionState))
        {
            return;
        }

        var connection = _connection;
        if (connection is null)
        {
            return;
        }

        // 会话已释放 / 已不在连接态（已断开、失败或正在收尾）时，库后续状态漂移不再处理：
        // 状态推进与释放统一由 Disconnect / Dispose 收敛，避免把已结束的会话再标记成断开 / 失败。
        if (_disposed || State != ConnectionState.Connected)
        {
            return;
        }

        switch (connection.ConnectionState)
        {
            case VncConnectionState.Closed:
                _logger.LogInformation("VNC 会话 {SessionId} 已被远端关闭", SessionId);
                _closing = true;
                SetState(ConnectionState.Disconnected);
                ReleaseConnectionOnRemoteClose(connection);
                break;

            case VncConnectionState.Interrupted:
            case VncConnectionState.ReconnectFailed:
                ErrorMessage = ConnectionException.Describe(ConnectionErrorCode.RemoteClosed);
                _closing = true;
                Fail(ConnectionErrorCode.RemoteClosed, connection.InterruptionCause);
                ReleaseConnectionOnRemoteClose(connection);
                break;
        }
    }

    /// <summary>把协议库异常映射为标准化错误码。</summary>

    /// <summary>
    /// 连接 ESXi 虚拟机控制台：登录 → 按 UUID 找到虚拟机 → 取一次性票据 → 返回 WSS 传输参数。
    /// 每次连接（含重连）都重新取票据；票据不落库、不进日志，错误文案只含固定说明。
    /// </summary>
    private async Task<TransportParameters> ResolveVmwareTransportAsync(CancellationToken ct)
    {
        var options = Profile.Vmware;
        var vmware = _vmware ?? throw ConnectionException.FromCode(ConnectionErrorCode.ComponentUnavailable);
        if (string.IsNullOrEmpty(_userName) || string.IsNullOrEmpty(_password))
        {
            throw new ConnectionException(ConnectionErrorCode.CredentialMissing,
                "该虚拟机连接需要选择带用户名和密码的 ESXi 凭据。");
        }

        if (string.IsNullOrEmpty(options.InstanceUuid) || string.IsNullOrEmpty(options.CertPinSha256))
        {
            throw new ConnectionException(ConnectionErrorCode.ProtocolNegotiationFailed,
                "虚拟机连接缺少 UUID 或证书指纹，请重新导入该虚拟机。");
        }

        IVSphereConsoleApi api;
        try
        {
            api = await vmware.ConnectAsync(Profile.Host, Profile.Port, options.CertPinSha256, _userName, _password, ct);
        }
        catch (VsphereApiException ex)
        {
            throw new ConnectionException(
                ex.FaultCode.StartsWith("InvalidLogin", StringComparison.Ordinal)
                    ? ConnectionErrorCode.AuthenticationFailed
                    : ConnectionErrorCode.ProtocolNegotiationFailed,
                ex.Message);
        }
        catch (HttpRequestException)
        {
            throw new ConnectionException(ConnectionErrorCode.NetworkUnreachable,
                "无法与 ESXi 建立安全连接：主机不可达，或证书与已记录的指纹不一致（证书更换后需重新导入该虚拟机）。");
        }

        await using (api)
        {
            try
            {
                var vms = await api.ListVirtualMachinesAsync(ct);
                var vm = vms.FirstOrDefault(v => string.Equals(v.InstanceUuid, options.InstanceUuid, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ConnectionException(ConnectionErrorCode.ProtocolNegotiationFailed,
                        $"在 ESXi 上找不到虚拟机“{options.VmName}”（UUID 不匹配），可能已删除或重新创建。");
                if (vm.PowerState != "poweredOn")
                {
                    throw new ConnectionException(ConnectionErrorCode.RemoteClosed,
                        $"虚拟机“{vm.Name}”当前未运行（{DescribePowerState(vm.PowerState)}），请先开机。");
                }

                // 记下虚拟机引用与 Tools 状态：连接成功后用于提示，以及运行中请求分辨率。
                _vmwareVmReference = vm.Reference;
                _vmwareResolutionUnavailable = !vm.ToolsRunning;

                var ticket = await api.AcquireWebMksTicketAsync(vm.Reference, ct);
                var url = new UriBuilder("wss", ticket.Host, ticket.Port)
                {
                    Path = "/ticket/" + Uri.EscapeDataString(ticket.Ticket)
                }.Uri;

                // 独立 ESXi：票据指向登录的同一台主机，沿用已核对的 SHA-256 指纹。
                if (string.Equals(ticket.Host, Profile.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return new WebSocketTransportParameters { Url = url, PinSha256 = options.CertPinSha256 };
                }

                // vCenter：票据指向承载该虚拟机的 ESXi 主机，证书不是已核对的那一张。
                // 票据经已固定指纹的 vCenter 通道送达，自带目标主机证书的 SHA-1 指纹，可据此校验；
                // 没有这个指纹就无法确认目标主机身份，直接阻止，绝不放行。
                if (WebSocketTransportParameters.NormalizeHex(ticket.SslThumbprint).Length == 40)
                {
                    return new WebSocketTransportParameters { Url = url, PinSha1 = ticket.SslThumbprint! };
                }

                throw new ConnectionException(ConnectionErrorCode.ProtocolNegotiationFailed,
                    "控制台目标主机与管理端点不同，且服务器没有提供该主机的证书指纹，已阻止连接。");
            }
            catch (VsphereApiException ex)
            {
                throw new ConnectionException(ConnectionErrorCode.ProtocolNegotiationFailed, ex.Message);
            }
        }
    }

    private static string DescribePowerState(string state) => state switch
    {
        "poweredOff" => "已关机",
        "suspended" => "已挂起",
        _ => state
    };

    private static ConnectionErrorCode MapError(Exception ex) => ex switch
    {
        ConnectionException connectionException => connectionException.ErrorCode,
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData }
            => ConnectionErrorCode.HostNotFound,
        SocketException { SocketErrorCode: SocketError.TimedOut } => ConnectionErrorCode.Timeout,
        SocketException => ConnectionErrorCode.NetworkUnreachable,
        TimeoutException => ConnectionErrorCode.Timeout,
        HandshakeFailedException => ConnectionErrorCode.AuthenticationFailed,
        UnsupportedProtocolFeatureException => ConnectionErrorCode.ProtocolNegotiationFailed,
        RfbProtocolException => ConnectionErrorCode.ProtocolNegotiationFailed,
        _ => ConnectionErrorCode.Unknown
    };

    private void Fail(ConnectionErrorCode code, Exception? ex)
    {
        ErrorCode = code;
        ErrorMessage = ex is ConnectionException connectionException
            ? connectionException.Message
            : ConnectionException.Describe(code);
        ErrorMessage = RouteHint.Append(ErrorMessage, ex, code, _request.Route, Profile.Host, Profile.Port);

        if (ex is not null)
        {
            _logger.LogError(ex, "VNC 会话 {SessionId} 失败，错误码 {ErrorCode}", SessionId, code);
        }

        SetState(ConnectionState.Failed);
    }

    private void SetState(ConnectionState newState)
    {
        if (State == newState)
        {
            return;
        }

        var oldState = State;
        State = newState;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(oldState, newState, ErrorCode, ErrorMessage));
    }
}
