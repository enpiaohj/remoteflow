using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

namespace RemoteFlow.Protocol.Rdp.Mac;

/// <summary>
/// macOS 应用内嵌入式 RDP 会话。P/Invoke libremoteflow_rdp（FreeRDP 3.x 封装）。
/// 画面经 <see cref="Frames"/>（<see cref="IFrameSource"/>）交给 UI 层；输入经
/// <see cref="SendPointer"/> / <see cref="SendKey"/> 回传。
/// </summary>
public sealed class RdpSession : RemoteSessionBase
{
    private readonly SessionRequest _request;
    private readonly ILogger _logger;
    private readonly IHostKeyRepository _hostKeys;
    private readonly RdpFrameBuffer _frames = new();

    // 委托实例必须存字段（防 GC；C 侧长期持有函数指针）。
    private readonly NativeRdp.FrameCallback _frameCb;
    private readonly NativeRdp.StateCallback _stateCb;
    private readonly NativeRdp.CertCallback _certCb;
    private readonly NativeRdp.CursorCallback _cursorCb;
    private readonly nint _frameCbPtr;
    private readonly nint _stateCbPtr;
    private readonly nint _certCbPtr;
    private readonly nint _cursorCbPtr;

    /// <summary>远端光标形状变化（在 FreeRDP 线程上触发，处理方需自行封送 UI 线程）。</summary>
    public event Action<RdpCursor>? CursorChanged;

    private readonly ReaderWriterLockSlim _handleLock = new();
    private nint _handle;
    private bool _teardownStarted;
    private ResolvedCredential? _credential;
    private ISessionRoute? _route;
    private int _lastX;
    private int _lastY;
    private int _buttons;
    private TaskCompletionSource<bool>? _connectGate;

    /// <summary>「适应窗口」模式下请求的桌面像素尺寸。UI 层在 <see cref="ConnectAsync"/> 前按显示区设。</summary>
    public (int Width, int Height)? PreferredSize { get; set; }

    /// <summary>RDP 逻辑缩放百分比（100 / 125 / 150 / 175 / 200），Retina 显示器自动同步防止字号过小。</summary>
    public int PreferredScalePercent { get; set; } = 100;

    /// <summary>连接后视图尺寸或缩放变化时调用（FreeRDP DynamicResolutionUpdate）。</summary>
    public void Resize(int width, int height, int scalePercent = 0)
    {
        if (width <= 0 || height <= 0) return;
        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h == nint.Zero) return;
            if (scalePercent >= 100)
            {
                PreferredScalePercent = scalePercent;
                NativeRdp.rf_rdp_set_scale(h, scalePercent);
            }
            NativeRdp.rf_rdp_resize(h, width, height);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    public RdpSession(SessionRequest request, ILoggerFactory loggerFactory, IHostKeyRepository hostKeys)
    {
        _request = request;
        _logger = loggerFactory.CreateLogger<RdpSession>();
        _hostKeys = hostKeys;
        _credential = request.Credential;

        _frameCb = OnFrame;
        _stateCb = OnState;
        _certCb = OnCert;
        _cursorCb = OnCursor;
        _frameCbPtr = Marshal.GetFunctionPointerForDelegate(_frameCb);
        _stateCbPtr = Marshal.GetFunctionPointerForDelegate(_stateCb);
        _certCbPtr = Marshal.GetFunctionPointerForDelegate(_certCb);
        _cursorCbPtr = Marshal.GetFunctionPointerForDelegate(_cursorCb);
    }

    public override ProtocolType Protocol => ProtocolType.Rdp;

    public override ConnectionProfile Profile => _request.Profile;

    public IFrameSource Frames => _frames;

    // ── 连接 ────────────────────────────────────────────────────
    public override async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        SetState(ConnectionState.Connecting);
        _connectGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var p = _request.Profile;
            var host = p.Host;
            var port = p.Port;

            if (_request.Route is { } route)
            {
                _route = route;
                var endpoint = await route.OpenAsync(p.Host, p.Port, cancellationToken).ConfigureAwait(false);
                host = endpoint.Host;
                port = endpoint.Port;
            }

            var created = NativeRdp.rf_rdp_create(nint.Zero, _frameCbPtr, _stateCbPtr, _certCbPtr, _cursorCbPtr);
            if (created == nint.Zero)
            {
                Fail(ConnectionErrorCode.ComponentUnavailable, "RDP 组件初始化失败（libremoteflow_rdp / FreeRDP 缺失？）");
                return;
            }

            var abortedDuringCreate = false;
            _handleLock.EnterWriteLock();
            try
            {
                if (_teardownStarted || cancellationToken.IsCancellationRequested)
                {
                    abortedDuringCreate = true;
                }
                else
                {
                    _handle = created;
                }
            }
            finally { _handleLock.ExitWriteLock(); }

            if (abortedDuringCreate)
            {
                NativeRdp.rf_rdp_destroy(created);
                Fail(ConnectionErrorCode.Cancelled, "RDP 连接已取消");
                return;
            }

            int width, height;
            if (p.Rdp.DisplayMode == RdpDisplayMode.FixedResolution)
            {
                width = p.Rdp.DesktopWidth;
                height = p.Rdp.DesktopHeight;
            }
            else if (PreferredSize is { } pref)
            {
                // 适应窗口：按显示区实际像素请求桌面尺寸，消除上下黑边。
                width = pref.Width;
                height = pref.Height;
            }
            else
            {
                width = 1920;
                height = 1080;
            }

            var rawDomain = string.IsNullOrEmpty(_credential?.Domain) ? p.Rdp.Domain : _credential!.Domain;
            var (username, domain) = SplitUsernameAndDomain(_credential?.Username, rawDomain);
            var password = _credential?.Password;
            int rc;
            _handleLock.EnterReadLock();
            try
            {
                var h = _handle;
                if (h == nint.Zero)
                {
                    Fail(ConnectionErrorCode.Cancelled, "RDP 连接已取消");
                    return;
                }

                if (PreferredScalePercent >= 100)
                {
                    NativeRdp.rf_rdp_set_scale(h, PreferredScalePercent);
                }
                rc = NativeRdp.rf_rdp_connect(
                    h, host, port,
                    username, domain, password,
                    width, height);
            }
            finally { _handleLock.ExitReadLock(); }

            // 凭据已交给 native，托管侧立即释放明文引用。
            _credential?.Dispose();
            _credential = null;

            if (rc != 0)
            {
                Fail(ConnectionErrorCode.Unknown, "RDP 连接线程启动失败");
                return;
            }

            // 等 native 状态回调把结果送来（连上 / 失败），或调用方取消，或兜底超时
            // （FreeRDP 自带 TCP/NLA 超时，正常都会先回调；此处仅防线程卡死）。
            using var reg = cancellationToken.Register(() =>
            {
                DisconnectNativeHandleSafe();
                _connectGate?.TrySetResult(false);
            });
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(45), timeoutCts.Token);
            var completed = await Task.WhenAny(_connectGate.Task, timeoutTask).ConfigureAwait(false);
            timeoutCts.Cancel();
            if (completed != _connectGate.Task)
            {
                DisconnectNativeHandleSafe();
                _connectGate.TrySetResult(false);
            }

            if (State != ConnectionState.Connected && ErrorCode == ConnectionErrorCode.None)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Fail(ConnectionErrorCode.Cancelled, "RDP 连接已取消");
                }
                else
                {
                    Fail(ConnectionErrorCode.Timeout, "RDP 连接超时");
                }
            }
        }
        catch (OperationCanceledException)
        {
            Fail(ConnectionErrorCode.Cancelled, "RDP 连接已取消");
        }
        catch (ConnectionException cex)
        {
            Fail(cex.ErrorCode, cex.Message);
        }
        catch (DllNotFoundException)
        {
            Fail(ConnectionErrorCode.ComponentUnavailable, "未找到 libremoteflow_rdp.dylib，请先 bash native/rdp/build.sh");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RDP 会话 {SessionId} 连接异常", SessionId);
            Fail(ConnectionErrorCode.Unknown, ex.Message);
        }
    }

    /// <summary>
    /// FreeRDP 3.x 的 <c>FreeRDP_Username</c> 不会自动拆解 <c>DOMAIN\user</c> / <c>.\user</c>；
    /// Windows 凭据中若把 <c>HPC\enpia</c> 填在用户名而域名留空，直接传给 NLA/CredSSP 会导致
    /// <c>ERRCONNECT_LOGON_FAILURE</c>。此处在送入 FreeRDP 前显式规范化拆分。
    /// </summary>
    internal static (string? Username, string? Domain) SplitUsernameAndDomain(string? username, string? domain)
    {
        var user = username?.Trim();
        var dom = domain?.Trim();

        if (string.IsNullOrEmpty(user))
        {
            return (user, dom);
        }

        var sep = user.IndexOf('\\');
        if (sep > 0 && sep < user.Length - 1)
        {
            var prefix = user[..sep].Trim();
            var account = user[(sep + 1)..];
            if (string.IsNullOrEmpty(dom))
            {
                dom = prefix == "." ? string.Empty : prefix;
                user = account;
            }
            else if (string.Equals(prefix, dom, StringComparison.OrdinalIgnoreCase) || prefix == ".")
            {
                user = account;
            }
        }

        if (dom == ".")
        {
            dom = string.Empty;
        }

        return (user, dom);
    }

    private void DisconnectNativeHandleSafe()
    {
        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h != nint.Zero)
                NativeRdp.rf_rdp_disconnect(h);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    protected override async ValueTask PerformTeardownAsync()
    {
        nint h;
        _handleLock.EnterWriteLock();
        try
        {
            _teardownStarted = true;
            h = _handle;
            _handle = nint.Zero;
        }
        finally { _handleLock.ExitWriteLock(); }
        if (h != nint.Zero)
        {
            try
            {
                NativeRdp.rf_rdp_destroy(h);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RDP 会话 {SessionId} teardown", SessionId);
            }
        }

        var route = Interlocked.Exchange(ref _route, null);
        if (route is not null)
        {
            try
            {
                await route.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RDP 会话 {SessionId} 释放路由失败", SessionId);
            }
        }

        _frames.Dispose();
        _credential?.Dispose();
        _credential = null;
    }

    // ── 输入 ────────────────────────────────────────────────────
    /// <summary>指针事件。<paramref name="leftDown"/> / <paramref name="rightDown"/> /
    /// <paramref name="middleDown"/> 为当前按下状态，本方法据变化发 DOWN / release。</summary>
    public void SendPointer(int x, int y, bool leftDown, bool rightDown, bool middleDown)
    {
        if (Profile.Rdp is null)
        {
            return;
        }

        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h == nint.Zero) return;

            _lastX = x;
            _lastY = y;

            // 移动
            NativeRdp.rf_rdp_send_pointer(h, x, y, NativeRdp.PtrFlagsMove);

            SendButton(h, NativeRdp.PtrFlagsButton1, leftDown, x, y);
            SendButton(h, NativeRdp.PtrFlagsButton2, rightDown, x, y);
            SendButton(h, NativeRdp.PtrFlagsButton3, middleDown, x, y);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    private void SendButton(nint h, int buttonFlag, bool down, int x, int y)
    {
        var was = (_buttons & buttonFlag) != 0;
        if (was == down)
        {
            return;
        }

        if (down)
        {
            _buttons |= buttonFlag;
        }
        else
        {
            _buttons &= ~buttonFlag;
        }

        var flags = buttonFlag | (down ? NativeRdp.PtrFlagsDown : 0);
        NativeRdp.rf_rdp_send_pointer(h, x, y, flags);
    }

    public void SendWheel(int delta)
    {
        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h != nint.Zero)
                NativeRdp.rf_rdp_send_wheel(h, _lastX, _lastY, delta);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    /// <summary>RDP scancode（PC set 1）。<paramref name="extended"/> 对应 0xE0 前缀键。</summary>
    public void SendKey(int scancode, bool down, bool extended)
    {
        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h != nint.Zero)
                NativeRdp.rf_rdp_send_key(h, scancode, down ? 1 : 0, extended ? 1 : 0);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    public void SendUnicode(char c, bool down)
    {
        _handleLock.EnterReadLock();
        try
        {
            var h = _handle;
            if (h != nint.Zero)
                NativeRdp.rf_rdp_send_unicode(h, c, down ? 1 : 0);
        }
        finally { _handleLock.ExitReadLock(); }
    }

    // ── C 回调（所有非托管回调一律吞掉托管异常，严禁跨越 C ABI 传播导致进程中止） ──
    private void OnFrame(nint user, nint bgrx, int width, int height, int stride,
        int dirtyX, int dirtyY, int dirtyWidth, int dirtyHeight)
    {
        try
        {
            _frames.Ingest(bgrx, width, height, stride, dirtyX, dirtyY, dirtyWidth, dirtyHeight);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RDP 帧回调处理失败");
        }
    }

    private void OnCursor(nint user, nint rgba, int w, int h, int hotX, int hotY)
    {
        try
        {
            // 在 FreeRDP 线程上：rgba 缓冲随即可能被 C 侧 Pointer_Free 释放，必须同步拷出。
            RdpCursor cursor;
            if (rgba == nint.Zero)
            {
                cursor = w < 0 ? RdpCursor.Default : RdpCursor.Hidden;
            }
            else
            {
                if (w <= 0 || h <= 0 || (long)w * h * 4 > 64L * 1024 * 1024)
                {
                    return;
                }
                var bytes = new byte[w * h * 4];
                Marshal.Copy(rgba, bytes, 0, bytes.Length);
                cursor = new RdpCursor(bytes, w, h, hotX, hotY);
            }

            CursorChanged?.Invoke(cursor);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "光标回调处理失败");
        }
    }

    private void OnState(nint user, int state, nint message)
    {
        try
        {
            switch (state)
            {
                case 1:
                    SetState(ConnectionState.Connected);
                    _connectGate?.TrySetResult(true);
                    break;
                case 2:
                    SetState(ConnectionState.Disconnected);
                    _connectGate?.TrySetResult(false);
                    break;
                case 3:
                    // 证书校验已把 ErrorCode 设为 HostKeyMismatch 时不覆盖（否则会丢失中间人警告语义）。
                    if (ErrorCode == ConnectionErrorCode.None)
                    {
                        var raw = message == nint.Zero ? "RDP 连接失败" : Marshal.PtrToStringUTF8(message) ?? "RDP 连接失败";
                        var (code, friendly) = MapNativeError(raw);
                        Fail(code, friendly);
                    }
                    _connectGate?.TrySetResult(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RDP 状态回调处理失败");
        }
    }

    internal static (ConnectionErrorCode Code, string Message) MapNativeError(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (ConnectionErrorCode.Unknown, "RDP 连接失败");
        }

        var parts = raw.Split('|', 3);
        var errCodeHex = parts.Length >= 1 ? parts[0] : string.Empty;
        var errName = parts.Length >= 2 ? parts[1] : raw;
        var errDesc = parts.Length >= 3 ? parts[2] : string.Empty;

        if (errName.Contains("LOGON_FAILURE", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("AUTHENTICATION_FAILED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("PASSWORD_EXPIRED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("PASSWORD_MUST_CHANGE", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("ACCOUNT_LOCKED_OUT", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("ACCOUNT_DISABLED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("ACCOUNT_EXPIRED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("ACCOUNT_RESTRICTION", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionErrorCode.AuthenticationFailed,
                $"RDP 身份认证失败，请检查用户名、域名与密码（{errName} {errCodeHex}）。");
        }

        if (errName.Contains("DNS_", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionErrorCode.HostNotFound,
                $"无法解析目标主机域名（{errName} {errCodeHex}）。");
        }

        if (errName.Contains("CONNECT_FAILED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("CONNECT_TRANSPORT_FAILED", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("TRANSPORT", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionErrorCode.NetworkUnreachable,
                $"无法连接到 RDP 目标端口，请确认目标主机已开启远程桌面且网络可达（{errName} {errCodeHex}）。");
        }

        if (errName.Contains("TLS_", StringComparison.OrdinalIgnoreCase)
            || errName.Contains("SECURITY_NEGO", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionErrorCode.ProtocolNegotiationFailed,
                $"RDP 安全层 / TLS 协商失败（{errName} {errCodeHex}）。");
        }

        if (errName.Contains("CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            return (ConnectionErrorCode.Cancelled, "RDP 连接已取消");
        }

        return (ConnectionErrorCode.Unknown,
            string.IsNullOrWhiteSpace(errDesc) ? raw : $"{errDesc}（{errName} {errCodeHex}）");
    }

    /// <summary>
    /// FreeRDP 证书校验回调（协议线程同步调用）。规则同 SSH Host Key（§7.4）：
    /// 首次见到 → TOFU 记录并放行；指纹一致 → 静默放行；<b>指纹变化 → 强拒绝，绝不静默接受</b>。
    /// SSH 走两步式弹窗；RDP 首版 TOFU（贴近 mstsc 默认信任并缓存的行为），变化仍硬失败。
    /// </summary>
    private int OnCert(nint user, nint hostPtr, int port, nint cnPtr, nint fpPtr, int changed)
    {
        var host = Marshal.PtrToStringUTF8(hostPtr);
        var keyPort = port;
        if (_request.Route is not null)
        {
            // 经跳转主机或 P2P 本地隧道转发时 FreeRDP 看到的 host/port 是 127.0.0.1:<随机端口>；
            // 用逻辑目标主机做 TOFU 键，避免多台经隧道的 RDP 互相冲突。
            host = _request.Profile.Network.P2pTargetDeviceId is { } pid
                ? $"p2p:{pid:N}"
                : _request.Profile.Host;
            keyPort = _request.Profile.Port;
        }
        else if (string.IsNullOrEmpty(host))
        {
            host = _request.Profile.Host;
            keyPort = _request.Profile.Port;
        }

        var fingerprint = Marshal.PtrToStringUTF8(fpPtr) ?? string.Empty;

        try
        {
            var known = Task.Run(() => _hostKeys.GetAsync(host, keyPort)).GetAwaiter().GetResult();

            if (known is null && changed == 0)
            {
                Task.Run(() => _hostKeys.SaveAsync(new SshHostKeyRecord
                {
                    HostKey = SshHostKeyRecord.BuildHostKey(host, keyPort),
                    KeyAlgorithm = "RDP-TLS",
                    Fingerprint = fingerprint,
                    TrustedAt = DateTimeOffset.Now,
                })).GetAwaiter().GetResult();
                _logger.LogInformation("RDP 证书首次信任 {Host}:{Port}", host, keyPort);
                return 1;
            }

            if (known is not null &&
                string.Equals(known.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return 1; // 一致 —— 静默放行
            }

            _logger.LogWarning(
                "RDP 服务器证书指纹与记录不一致 {Host}:{Port}（changed={Changed}）", host, keyPort, changed);
            Fail(ConnectionErrorCode.HostKeyMismatch,
                $"{host}:{keyPort} 的 RDP 服务器证书指纹与此前记录不一致，可能存在中间人攻击，连接已中止。");
            return 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RDP 证书校验异常 {Host}:{Port}", host, keyPort);
            return 0;
        }
    }

    private void Fail(ConnectionErrorCode code, string message)
    {
        ErrorCode = code;
        ErrorMessage = message;
        SetState(ConnectionState.Failed);
    }
}
