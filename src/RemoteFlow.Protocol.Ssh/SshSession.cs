using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;

// System.Net.Sockets 同样定义了 ProtocolType，此处显式指向领域模型中的协议枚举。
using ProtocolType = RemoteFlow.Core.Models.ProtocolType;

namespace RemoteFlow.Protocol.Ssh;

/// <summary>
/// SSH 会话。
/// <para>
/// <b>分层原则：</b>本类只负责 SSH 协议连接与字节流收发，
/// 不做任何 ANSI 转义解析、字符解码或屏幕缓冲管理——那是终端渲染层（xterm.js）的职责。
/// 因此这里始终以<b>原始字节</b>与上层交互：多字节 UTF-8 字符即使被 TCP 分包切断，
/// 也会由终端侧的解码器正确拼接，不会出现半个汉字变乱码的问题。
/// </para>
/// </summary>
public sealed partial class SshSession : ITerminalSession, IFileTransferSession, IRemotePowerSession, ITransportSession
{
    private readonly SessionRequest _request;
    private readonly ILogger _logger;

    private SshClient? _client;
    private ShellStream? _shell;
    private CancellationTokenSource? _readLoopCts;
    private Task? _readLoopTask;

    /// <summary>
    /// 会话级取消源：Disconnect / Dispose / 远端关闭时取消，使在途的
    /// <see cref="ConnectAsync"/> 能立刻中断握手/建流，而不是挂死等待 SSH.NET 自身超时。
    /// </summary>
    private readonly CancellationTokenSource _lifecycleCts = new();

    /// <summary>保护断开/释放路径，避免 UI 关闭 Tab 与远端断线同时触发导致重复释放。</summary>
    private readonly SemaphoreSlim _lifecycleMutex = new(1, 1);

    private ResolvedCredential? _credential;

    /// <summary>实际连接的地址：直接连接时即目标本身，经跳转主机时是本机的转发端口。
    /// 主机密钥与界面显示始终以 <see cref="Profile"/> 的目标地址为准。</summary>
    private RouteEndpoint? _endpoint;

    /// <summary>键盘交互认证应答。会话内打开 SFTP 时复用同一份连接信息，也复用它。</summary>
    private SshInteractiveAuth? _interactive;

    /// <summary>远端编码非 UTF-8 时的转换；UTF-8 连接为 null。</summary>
    private SshTerminalTranscoder? _transcoder;

    /// <summary>链路中断只处理一次。</summary>
    private int _transportLost;
    private volatile bool _disposed;

    /// <summary>会话已进入收尾（Disconnect / Dispose / 远端 EOF）。置位后不再允许重新连接。</summary>
    private volatile bool _closing;

    /// <summary>
    /// 主机密钥校验闸门：记录握手时发现的待确认密钥与校验失败的具体原因（用于给出准确错误码）。
    /// 与 SFTP 工厂共用同一份逻辑，保证终端与文件传输的信任决策一致。
    /// </summary>
    private readonly SshHostKeyGate _hostKeyGate;

    /// <summary>文件传输通道：按需惰性创建并缓存，清理时先于 SSH 连接释放。</summary>
    private SftpFileSystem? _sftp;

    /// <summary>串行化 <see cref="OpenFileSystemAsync"/>，避免并发打开出多条 SFTP 连接。</summary>
    private readonly SemaphoreSlim _sftpOpenMutex = new(1, 1);

    public SshSession(SessionRequest request, ILogger logger)
    {
        _request = request;
        _credential = request.Credential;
        _logger = logger;
        _hostKeyGate = new SshHostKeyGate(
            request.HostKeyPolicy, request.Route?.TrustHost(request.Profile.Host) ?? request.Profile.Host,
            request.Profile.Port, logger, SessionId);
    }

    public Guid SessionId { get; } = Guid.NewGuid();

    public ProtocolType Protocol => ProtocolType.Ssh;

    public ConnectionProfile Profile => _request.Profile;

    public ConnectionState State { get; private set; } = ConnectionState.Idle;

    public ConnectionErrorCode ErrorCode { get; private set; } = ConnectionErrorCode.None;

    public string? ErrorMessage { get; private set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    /// <summary>是否已进入关闭 / 收尾流程（Disconnect / Dispose / 远端 EOF 后为 true）。</summary>
    public bool IsClosing => _closing;

    /// <summary>
    /// 收尾：将会话置 <see cref="ConnectionState.Closed"/>（终态，幂等）。
    /// <para>SessionManager 在 teardown + 释放（_disposed 已置位）之后调用；
    /// 不能因已释放而提前返回，Closed 仍需广播，供 UI 移除 Tab / 历史收口。</para>
    /// </summary>
    public void MarkClosed() => SetState(ConnectionState.Closed);

    /// <summary>收到远端数据。参数为原始字节，交由终端渲染层解码。</summary>
    public event EventHandler<byte[]>? DataReceived;

    /// <summary>
    /// 获取底层 SSH 客户端实例（仅当会话已连接时）。
    /// 用于高级功能如 SOCKS5 代理。</summary>
    public object? GetTransportClient()
    {
        return _client?.IsConnected == true ? _client : null;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SshSession));
        }

        if (_closing || State is ConnectionState.Connecting or ConnectionState.Connected)
        {
            return;
        }

        SetState(ConnectionState.Connecting);

        try
        {
            // 会话级取消：调用方 token 与关闭流程（Disconnect / Dispose / 远端关）共享同一来源。
            // 连接中关闭会话会取消 _lifecycleCts，这里联动的 token 随即触发，
            // 让握手/建流立刻中断，而不是干等底层库超时。
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifecycleCts.Token);
            var connectCt = linkedCts.Token;

            if (_request.Route is { } route)
            {
                try
                {
                    _endpoint = await route.OpenAsync(Profile.Host, Profile.Port, connectCt);
                }
                catch (Exception ex)
                {
                    if (!_closing && !_disposed)
                    {
                        Fail(ex is ConnectionException known ? known.ErrorCode
                            : ex is OperationCanceledException ? ConnectionErrorCode.Cancelled : ConnectionErrorCode.Unknown,
                            ex is ConnectionException ? ex : null);
                    }

                    return;
                }
            }

            // 最多两轮：首轮若因主机密钥未信任被我方中止握手，弹窗确认后再来一轮。
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await ConnectOnceAsync(connectCt);
                    return;
                }
                catch (OperationCanceledException)
                {
                    await CleanupAsync();

                    // 取消也可能是关闭流程（Disconnect/Dispose/远端关）引发的：此时会话已在
                    // 收尾，不再置 Failed，避免把「已断开/已释放」的会话又标记成失败。
                    if (!_closing && !_disposed && State is not (ConnectionState.Disconnected or ConnectionState.Failed))
                    {
                        Fail(ConnectionErrorCode.Cancelled, null);
                    }
                    return;
                }
                catch (Exception ex)
                {
                    await CleanupAsync();

                    // 关闭流程已在收尾：不弹窗也不标失败，交由 Disconnect/Dispose 统一收敛。
                    if (_closing || _disposed)
                    {
                        return;
                    }

                    // 只在失败路径打印（正常连接不经过这里），信息量小但对排查
                    // 「未按预期弹出信任确认框」这类问题至关重要，保留在 Information 级别。
                    _logger.LogInformation(
                        "SSH 会话 {SessionId} 第 {Attempt} 轮握手异常，PendingHostKey={HasPending}，" +
                        "异常类型={ExceptionType}：{Message}",
                        SessionId, attempt, _hostKeyGate.PendingHostKey is not null, ex.GetType().Name, ex.Message);

                    // 首轮握手被我方中止（主机密钥未信任），且还没弹过窗——现在弹。
                    if (attempt == 0 && _hostKeyGate.PendingHostKey is { } pending && _request.HostKeyPolicy is { } policy)
                    {
                        var accepted = await policy.ConfirmAndRememberAsync(pending, cancellationToken);
                        _hostKeyGate.ClearPending();

                        if (accepted)
                        {
                            _hostKeyGate.Reset();
                            continue; // 指纹已记录，重试；这轮 Lookup 会静默通过
                        }

                        Fail(pending.IsMismatch
                            ? ConnectionErrorCode.HostKeyMismatch
                            : ConnectionErrorCode.HostKeyRejected, null);
                        return;
                    }

                    if (_interactive?.UserCancelled == true)
                    {
                        Fail(ConnectionErrorCode.Cancelled, null);
                        return;
                    }

                    Fail(MapError(ex), ex);
                    return;
                }
            }
        }
        finally
        {
            // 无论成功失败，凭据都不再需要，立即释放以缩短明文存活时间。
            _credential?.Dispose();
            _credential = null;
        }
    }

    /// <summary>单次连接尝试。失败抛异常，由 <see cref="ConnectAsync"/> 决定是否重试。</summary>
    private async Task ConnectOnceAsync(CancellationToken cancellationToken)
    {
        _hostKeyGate.Reset();

        var connectionInfo = BuildConnectionInfo();
        _client = new SshClient(connectionInfo);
        _client.HostKeyReceived += _hostKeyGate.OnHostKeyReceived;

        if (Profile.Ssh.KeepAliveSeconds > 0)
        {
            _client.KeepAliveInterval = TimeSpan.FromSeconds(Profile.Ssh.KeepAliveSeconds);
        }

        // SSH.NET 的认证在调用线程上同步进行：放到线程池，等待用户输入验证码时界面线程才能弹窗。
        var client = _client;
        using (_interactive?.Prepare(client, connectionInfo, cancellationToken))
        {
            await Task.Run(() => client.ConnectAsync(cancellationToken), cancellationToken);
        }

        // 初始终端尺寸只是占位：UI 完成布局后会立即调用 Resize 传入真实行列数。
        _shell = _client.CreateShellStream(
            terminalName: string.IsNullOrWhiteSpace(Profile.Ssh.TerminalType) ? "xterm-256color" : Profile.Ssh.TerminalType,
            columns: 80,
            rows: 24,
            width: 800,
            height: 600,
            bufferSize: 16 * 1024);

        _transcoder = SshTerminalTranscoder.Create(connectionInfo.Encoding);
        _readLoopCts = new CancellationTokenSource();
        _readLoopTask = Task.Run(() => ReadLoopAsync(_shell, _readLoopCts.Token), CancellationToken.None);
        StartWriter(_shell, connectionInfo);

        // 链路中断时 SSH.NET 只触发错误事件，阻塞中的读取不会返回（实测 FIN / RST 都如此），
        // 仅靠「读到流末尾」会让会话一直显示已连接。
        _shell.ErrorOccurred += OnTransportError;
        client.ErrorOccurred += OnTransportError;

        SetState(ConnectionState.Connected);

        _logger.LogInformation(
            "SSH 会话 {SessionId} 已连接 {Host}:{Port}", SessionId, Profile.Host, Profile.Port);

        if (!string.IsNullOrWhiteSpace(Profile.Ssh.InitialCommand))
        {
            SendInput(SshInitialCommand.ToTerminalInput(Profile.Ssh.InitialCommand));
        }
    }

    /// <summary>向远端发送用户输入。</summary>
    public void SendInput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        SendInput(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>向远端发送终端输入（UTF-8 字节）。立即返回，实际发送在后台线程按顺序进行。</summary>
    public void SendInput(byte[] data)
    {
        var outbound = _outbound;
        if (outbound is null || State != ConnectionState.Connected)
        {
            return;
        }

        if (Environment.GetEnvironmentVariable("RF_VERIFY") == "1")
        {
            Console.WriteLine(
                $"[RF][out] {data.Length}B \"{Encoding.UTF8.GetString(data).Replace("\n", "\\n").Replace("\r", "\\r")}\"");
        }

        outbound.Writer.TryWrite(new Outbound(_transcoder?.ToRemote(data) ?? data, 0, 0, 0, 0));
    }

    /// <summary>
    /// 调整终端尺寸。终端控件尺寸变化时调用，使远端程序（vim、top 等）正确重绘。
    /// </summary>
    public void Resize(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        var outbound = _outbound;
        if (outbound is null || State != ConnectionState.Connected || columns <= 0 || rows <= 0)
        {
            return;
        }

        outbound.Writer.TryWrite(new Outbound(
            null, (uint)columns, (uint)rows, (uint)Math.Max(pixelWidth, 0), (uint)Math.Max(pixelHeight, 0)));
    }

    public async Task DisconnectAsync()
    {
        // 先标记收尾并取消会话级 CTS：在途 ConnectAsync 会立刻中断，而不是继续握手。
        _closing = true;
        CancelLifecycle();

        await CleanupAsync();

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
        _closing = true;
        CancelLifecycle();
        await CleanupAsync();

        // 路由在两轮握手之间保留，只随会话释放。
        if (_request.Route is { } route)
        {
            await route.DisposeAsync();
        }

        // ConnectAsync 从未跑完（或根本没调用）时凭据还在，这里兜底释放。
        _credential?.Dispose();
        _credential = null;

        try
        {
            _lifecycleCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // CTS 已释放属预期，忽略。
        }

        _lifecycleMutex.Dispose();
        _sftpOpenMutex.Dispose();
    }

    // ── 文件传输（SFTP）──────────────────────────────────────────

    /// <summary>
    /// 在<b>已连接</b>的会话上打开 SFTP。复用 <c>_client.ConnectionInfo</c>——认证方法本来就由它持有，
    /// 所以不访问凭据库、不新增明文副本；另开一条独立的 TCP 连接，不占用终端通道，传大文件不影响终端响应。
    /// 主机密钥沿用同一策略：同一「主机:端口」已在终端握手时确认过，这里静默通过。
    /// 结果按会话缓存；被调用方释放或连接断开后，下一次调用会重建。
    /// </summary>
    public async Task<IRemoteFileSystem> OpenFileSystemAsync(CancellationToken cancellationToken)
    {
        await _sftpOpenMutex.WaitAsync(cancellationToken);
        try
        {
            if (_sftp is { IsUsable: true } cached)
            {
                return cached;
            }

            var client = _client;
            if (_closing || _disposed || client is null || State != ConnectionState.Connected)
            {
                throw new InvalidOperationException("会话未连接，无法打开文件传输。");
            }

            var gate = new SshHostKeyGate(
                _request.HostKeyPolicy, _request.Route?.TrustHost(Profile.Host) ?? Profile.Host,
                Profile.Port, _logger, SessionId);
            var sftpClient = new SftpClient(client.ConnectionInfo);
            sftpClient.HostKeyReceived += gate.OnHostKeyReceived;
            if (Profile.Ssh.KeepAliveSeconds > 0)
            {
                sftpClient.KeepAliveInterval = TimeSpan.FromSeconds(Profile.Ssh.KeepAliveSeconds);
            }

            try
            {
                // 会话被关闭（Disconnect / Dispose）时 _lifecycleCts 被取消，连接中的 SFTP 随之中断。
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycleCts.Token);
                using (_interactive?.Prepare(sftpClient, client.ConnectionInfo, linked.Token))
                {
                    await Task.Run(() => sftpClient.ConnectAsync(linked.Token), linked.Token);
                }
            }
            catch (Exception ex)
            {
                sftpClient.HostKeyReceived -= gate.OnHostKeyReceived;
                sftpClient.Dispose();
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                throw SftpFileSystemFactory.ToConnectionException(ex, gate);
            }

            sftpClient.HostKeyReceived -= gate.OnHostKeyReceived;
            var fileSystem = new SftpFileSystem(sftpClient, _logger);
            _sftp = fileSystem;

            // 连接期间会话恰好被关闭：CleanupAsync 可能已经跑完、看不到刚建好的对象，这里自己收尾。
            if (_closing || _disposed)
            {
                _sftp = null;
                await fileSystem.DisposeAsync();
                throw new InvalidOperationException("会话已关闭，无法打开文件传输。");
            }

            _logger.LogInformation("SSH 会话 {SessionId} 已打开 SFTP 文件传输通道", SessionId);
            return fileSystem;
        }
        finally
        {
            _sftpOpenMutex.Release();
        }
    }

    // ── 连接构建 ──────────────────────────────────────────────────

    private ConnectionInfo BuildConnectionInfo()
    {
        _interactive = SshConnectionInfoFactory.CreateInteractiveAuth(
            Profile.Host, Profile.Port, _credential, _request.AuthPrompt, _logger);

        var endpoint = _endpoint ?? new RouteEndpoint(Profile.Host, Profile.Port);
        return SshConnectionInfoFactory.Build(
            endpoint.Host, endpoint.Port, _credential, Profile.Ssh.ConnectTimeoutSeconds, Profile.Ssh.Encoding,
            _interactive);
    }

    // ── 数据读取 ──────────────────────────────────────────────────

    /// <summary>
    /// 后台读取循环。以原始字节读取，避免在协议层做字符解码而在多字节边界处产生乱码。
    /// </summary>
    private async Task ReadLoopAsync(ShellStream shell, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await shell.ReadAsync(buffer.AsMemory(), ct);
                if (read <= 0)
                {
                    break;
                }

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                chunk = _transcoder?.ToTerminal(chunk) ?? chunk;
                if (chunk.Length > 0)
                {
                    DataReceived?.Invoke(this, chunk);
                }
            }

            // 读到流末尾表示远端已关闭会话：置 Disconnected 后立即幂等清理 _client/_shell，
            // 不再把底层连接残留到用户关 Tab。若关闭流程（Disconnect/Dispose）已在收尾，
            // 则跳过，由该流程统一清理，避免双清理竞态。
            if (!ct.IsCancellationRequested && !_closing && !_disposed && State == ConnectionState.Connected)
            {
                _logger.LogInformation("SSH 会话 {SessionId} 被远端关闭", SessionId);
                SetState(ConnectionState.Disconnected);

                _closing = true;
                await CleanupAsync(skipReadLoopWait: true);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭路径。
        }
        catch (ObjectDisposedException)
        {
            // 会话释放与读取循环竞争时的正常结果。
        }
        catch (Exception ex) when (State == ConnectionState.Connected && !_closing && !_disposed)
        {
            _logger.LogWarning(ex, "SSH 会话 {SessionId} 读取数据中断", SessionId);
            Fail(ConnectionErrorCode.RemoteClosed, ex);
        }
    }

    private void OnTransportError(object? sender, ExceptionEventArgs e)
    {
        // 客户端与终端通道会各报一次，只处理第一次。
        if (Interlocked.Exchange(ref _transportLost, 1) == 0)
        {
            _ = HandleTransportLostAsync(e.Exception);
        }
    }

    private async Task HandleTransportLostAsync(Exception ex)
    {
        // 正常注销时对方可能紧接着关掉连接：先给读取循环一点时间读到流末尾，按正常断开处理。
        if (_readLoopTask is { } readLoop)
        {
            await Task.WhenAny(readLoop, Task.Delay(TimeSpan.FromMilliseconds(500)));
        }

        if (_closing || _disposed || State != ConnectionState.Connected)
        {
            return;
        }

        _closing = true;
        Fail(ConnectionErrorCode.RemoteClosed, ex);
        await CleanupAsync(skipReadLoopWait: true);
    }

    // ── 生命周期 ──────────────────────────────────────────────────

    /// <summary>
    /// 幂等清理。多路并发进入（Disconnect / Dispose / 远端 EOF / Connect 失败）由
    /// <see cref="_lifecycleMutex"/> 串行化，首轮已把字段清空，后续轮次是幂等 no-op；
    /// DisposeAsync 之后再次进入也不会抛（互斥体已释放时静默返回）。
    /// </summary>
    /// <param name="skipReadLoopWait">
    /// 由读取循环自身触发（远端 EOF）时置 true：此时读取循环即将结束，等待它自己没有意义。
    /// </param>
    private async Task CleanupAsync(bool skipReadLoopWait = false)
    {
        try
        {
            await _lifecycleMutex.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync 已释放互斥体：完整清理已由 DisposeAsync 完成，无需重复执行。
            return;
        }

        try
        {
            if (_readLoopCts is not null)
            {
                await _readLoopCts.CancelAsync();
            }

            // 结束发送队列；写入线程若正阻塞在发送上，随下面的释放返回。
            _outbound?.Writer.TryComplete();
            _outbound = null;

            // 文件传输通道先于 SSH 连接释放：先取消它的在途操作再断开，
            // 否则随后 _client 被释放会让传输以「已释放」异常收场，也可能拖过关闭预算。
            if (_sftp is { } sftp)
            {
                _sftp = null;
                await sftp.DisposeAsync();
            }

            // 先释放终端通道，再等读取循环：阻塞中的读取不响应取消，只有释放通道才会返回。
            // 顺序反过来时每次关闭都要白等满下面的上限。
            if (_shell is not null)
            {
                _shell.ErrorOccurred -= OnTransportError;
                _shell.Dispose();
                _shell = null;
            }

            if (!skipReadLoopWait && _readLoopTask is not null)
            {
                // 兜底上限：正常情况下通道释放后读取立即返回。
                var readLoop = _readLoopTask;
                if (!ReferenceEquals(await Task.WhenAny(readLoop, Task.Delay(TimeSpan.FromSeconds(2))), readLoop))
                {
                    _logger.LogWarning("SSH 会话 {SessionId} 读取循环在清理时未及时退出，按超时继续释放", SessionId);
                }
            }

            _readLoopTask = null;

            _readLoopCts?.Dispose();
            _readLoopCts = null;

            if (_client is not null)
            {
                _client.HostKeyReceived -= _hostKeyGate.OnHostKeyReceived;
                _client.ErrorOccurred -= OnTransportError;

                if (_client.IsConnected)
                {
                    _client.Disconnect();
                }

                _client.Dispose();
                _client = null;
            }

            // 凭据不在这里释放：首轮握手因主机密钥未信任被中止后要重试，仍需凭据。
            // 由 ConnectAsync 的 finally（所有尝试结束后）和 DisposeAsync 统一释放。
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SSH 会话 {SessionId} 清理资源时出现异常", SessionId);
        }
        finally
        {
            try
            {
                _lifecycleMutex.Release();
            }
            catch (ObjectDisposedException)
            {
                // 互斥体在等待期间被 DisposeAsync 释放：清理结果与直接返回等价，忽略。
            }
        }
    }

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

    /// <summary>把底层库异常映射为标准化错误码，UI 只面对可理解的中文提示。</summary>
    private ConnectionErrorCode MapError(Exception ex) => SshErrorMapper.Map(ex, _hostKeyGate.Failure);

    private void Fail(ConnectionErrorCode code, Exception? ex)
    {
        ErrorCode = code;
        ErrorMessage = ex is ConnectionException connectionException
            ? connectionException.Message
            : (ex is null ? null : SshErrorMapper.DescribeSpecific(ex, code)) ?? ConnectionException.Describe(code);
        ErrorMessage = RouteHint.Append(ErrorMessage, ex, code, _request.Route, Profile.Host, Profile.Port);

        // 原始异常只进日志用于诊断，不会出现在面向用户的提示中。
        if (ex is not null)
        {
            _logger.LogError(ex, "SSH 会话 {SessionId} 连接失败，错误码 {ErrorCode}", SessionId, code);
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
