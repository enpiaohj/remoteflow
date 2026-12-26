using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.WinStream;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 被控端高速画面宿主工厂：
/// 为每条入站 P2P <c>"winstream"</c> 会话启动独立的高优先级 DXGI 抓屏 + Media Foundation 硬件编码循环，
/// 直接在已打通的 AES-256-GCM P2P UDP 链路上发送分片视频（<c>0x50</c> + XOR FEC），
/// 接收 12 字节二进制鼠标输入（<c>0x52</c> 含游戏相对模式）与控制消息（<c>0x53</c>）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinStreamHostSessionFactory(ILoggerFactory loggerFactory) : IWinStreamHostSessionFactory
{
    public bool IsSupported => OperatingSystem.IsWindows();

    public IAsyncDisposable AttachHostSession(
        Guid sessionId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendRawDatagramAsync,
        Action<Action<byte, ReadOnlyMemory<byte>>> subscribeRawDatagrams,
        Action<string>? onHostNotice = null,
        Action<Action<Stream>>? subscribeControlStreams = null)
    {
        return new ActiveHostSession(
            sessionId,
            sendRawDatagramAsync,
            subscribeRawDatagrams,
            onHostNotice,
            subscribeControlStreams,
            loggerFactory.CreateLogger<WinStreamHostSessionFactory>());
    }

    private sealed class ActiveHostSession : IAsyncDisposable
    {
        private readonly Guid _sessionId;
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _sendRawAsync;
        private readonly Action<string>? _onHostNotice;
        private readonly ILogger _logger;
        private readonly Win32InputInjector _injector = new();
        private readonly WinStreamHostFileReceiver _fileReceiver = new();
        private volatile WinStreamBrokerClient? _broker;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _captureTask;
        private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
        private Stream? _controlStream;
        private Task? _controlReadLoop;
        private volatile bool _inputAllowed = true;
        private int _disposedFlag;

        private volatile WinStreamQuality _quality = WinStreamQuality.Balanced;
        private volatile int _requestedDisplay;
        private volatile bool _qualityChanged;
        private volatile bool _idrRequested = true;
        private volatile int _clientMaxWidth;   // 客户端视口上限（物理像素，0 = 不限制）。
        private volatile int _clientMaxHeight;
        private volatile int _clientViewportWidth;  // 客户端真实物理视口（供虚拟显示器 1:1 分辨率自适应，不影响物理屏 1:1 缩放）。
        private volatile int _clientViewportHeight;
        private volatile bool _virtualDisplayResizePending;
        private long _lastVirtualDisplayResizeMs;
        private volatile int _monitorLeft;
        private volatile int _monitorTop;
        private volatile int _monitorWidth = 1920;
        private volatile int _monitorHeight = 1080;
        private long _lastIdrHonoredTicks;
        private long _lastClientIdrMs = -30_000;
        private long _lastKeyframeMs;
        private int _emptyEncodeStreak;
        private int _forceKeyframeRebuilds;
        private ushort _lastAbsMouseSeq;
        private bool _hasAbsMouseSeq;
        private bool _disposed;

        // hello_ack 的最近一次编码器快照：编码器创建时只发一次，若该包在主控端订阅前到达会被丢弃，
        // 主控端随后的 hello 必须能触发补发（否则主控端 4 秒超时报「未返回画面握手信息」）。
        private volatile bool _encoderReady;
        private volatile bool _clientSupportsHevc;
        private volatile bool _hevcDisabledForSession;
        private int _ackWidth;
        private int _ackHeight;
        private bool _ackIsHardware;
        private string _ackCodec = "h264";
        private string _ackEncoderName = "Media Foundation";
        private int _ackDisplayCount = 1;
        private int _ackActiveDisplay;
        private long _keyboardEventsReceived;
        private long _lastInputActivityMs;
        private double _adaptiveBitrateScale = 1.0;
        private int _adaptiveFecGroupSize = 8;
        private int _goodNetStreak;
        private volatile bool _adaptivePending;
        private uint _lastClipSeq = WinStreamHostClipboard.GetSequenceNumber();
        private string? _lastClipDigest;
        private long _lastClipPollMs;
        private volatile bool _audioEnabled = true;
        private volatile bool _gameModeCursorPush;
        private long _lastCursorPosSentMs;
        private RemoteCursorPosition _lastSentCursorPos = new(-1, -1, false);
        private ulong _lastSentCursorHash;

        public ActiveHostSession(
            Guid sessionId,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendRawAsync,
            Action<Action<byte, ReadOnlyMemory<byte>>> subscribeRawDatagrams,
            Action<string>? onHostNotice,
            Action<Action<Stream>>? subscribeControlStreams,
            ILogger logger)
        {
            _sessionId = sessionId;
            _sendRawAsync = sendRawAsync;
            _onHostNotice = onHostNotice;
            _logger = logger;

            _injector.UipiBlocked += () =>
            {
                // 若系统锁屏支持服务正在运行（例如刚解锁后 1~3 秒管道正在重连），不误弹「请右键以管理员身份运行」黄条。
                if (_broker is { IsConnected: true } || WinStreamServiceEntry.GetStatus().IsRunning)
                {
                    _logger.LogDebug("WinStream 锁屏支持服务运行中，忽略会话切换瞬态 UIPI 提示");
                    return;
                }
                _logger.LogWarning("WinStream 注入被 Windows UIPI 拦截或拒绝（目标窗口可能是管理员权限），请以管理员身份运行被控端 RemoteFlow");
                _ = SendControlJsonAsync(new
                {
                    t = "notice",
                    msg = "远端游戏/窗口以管理员权限运行，输入被系统 UIPI 拦截：请在被控电脑「设置 → P2P 直连」启用锁屏支持服务或以管理员身份运行",
                });
            };

            subscribeRawDatagrams(OnIncomingDatagram);
            subscribeControlStreams?.Invoke(AttachControlStream);
            _captureTask = Task.Factory.StartNew(
                CaptureAndEncodeLoopAsync,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }

        /// <summary>接入控制端打开的可靠控制流（双向）：记录后启动逐行 JSON 读取循环，后续控制消息均经此流收发。</summary>
        private async Task SendAudioDatagramSafeAsync(byte[] packet)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            try { await _sendRawAsync(packet, _cts.Token).ConfigureAwait(false); }
            catch { }
        }

        private void AttachControlStream(Stream stream)
        {
            if (_disposed) { try { stream.Dispose(); } catch { } return; }
            var previous = Interlocked.Exchange(ref _controlStream, stream);
            if (previous is not null && !ReferenceEquals(previous, stream))
            {
                try { previous.Dispose(); } catch { }
            }
            _logger.LogInformation("WinStream 控制端已接入可靠控制流（会话 {SessionId}）", _sessionId);
            _controlReadLoop = Task.Run(() => ControlStreamReadLoopAsync(stream));
        }

        private async Task ControlStreamReadLoopAsync(Stream stream)
        {
            var buf = new byte[8192];
            using var ms = new MemoryStream();
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n;
                    try { n = await stream.ReadAsync(buf.AsMemory(), _cts.Token).ConfigureAwait(false); }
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
                        var line = new byte[nl];
                        Buffer.BlockCopy(arr, 0, line, 0, nl);
                        int remain = len - nl - 1;
                        if (remain > 0) Buffer.BlockCopy(arr, nl + 1, arr, 0, remain);
                        ms.SetLength(remain);
                        len = remain;
                        if (line.Length > 0) HandleMediaControlJson(line);
                    }
                    if (ms.Length > 256 * 1024) ms.SetLength(0); // 防御性：异常超长弃行。
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WinStream 控制流读取循环异常（会话 {SessionId}）", _sessionId);
            }

            // 控制流结束 = 控制端已离开（或链路被拆除）：主动结束本会话的采集编码，避免遗留后台资源。
            if (!_disposed)
            {
                _logger.LogInformation("WinStream 控制流结束，结束被控会话（会话 {SessionId}）", _sessionId);
                _ = Task.Run(async () => { try { await DisposeAsync().ConfigureAwait(false); } catch { } });
            }
        }

        private void OnIncomingDatagram(byte packetType, ReadOnlyMemory<byte> datagram)
        {
            if (_disposed) return;

            if (packetType == (byte)P2pPacketType.InputFastControl)
            {
                if (!_inputAllowed) return; // 仅查看模式：被控端本地拒绝一切鼠标注入（权限上限）。
                if (!WinStreamWireCodec.TryDecodeMousePacket(datagram.Span, out var mouse))
                    return;
                Volatile.Write(ref _lastInputActivityMs, Environment.TickCount64);

                // 水平滚轮与坐标模式无关：客户端发水平滚轮时 IsRelative 可能为 false，必须在模式分流前识别。
                var broker = _broker;
                if (mouse.HasWheel && mouse.IsWheelHorizontal && !mouse.HasButtons && !mouse.IsMouseMove)
                {
                    if (broker is { IsConnected: true }) broker.InjectHorizontalWheel(mouse.WheelDelta);
                    else _injector.InjectHorizontalWheel(mouse.WheelDelta);
                    return;
                }

                if (mouse.IsRelative)
                {
                    if (broker is { IsConnected: true })
                    {
                        broker.InjectRelativeMouse(
                            mouse.XOrDx, mouse.YOrDy,
                            mouse.ButtonMask, mouse.ButtonEdge,
                            mouse.WheelDelta, mouse.IsMouseMove);
                    }
                    else
                    {
                        _injector.InjectRelativeMouse(
                            mouse.XOrDx, mouse.YOrDy,
                            mouse.ButtonMask, mouse.ButtonEdge,
                            mouse.WheelDelta, mouse.IsMouseMove);
                    }
                }
                else
                {
                    // 绝对坐标丢弃乱序旧包（按键事件例外，保证点击绝不丢失）。
                    if (!mouse.HasButtons && !mouse.HasWheel && _hasAbsMouseSeq && IsOlderSeq(mouse.Sequence, _lastAbsMouseSeq))
                        return;
                    _lastAbsMouseSeq = mouse.Sequence;
                    _hasAbsMouseSeq = true;

                    if (broker is { IsConnected: true })
                    {
                        broker.InjectAbsoluteMouse(
                            mouse.XOrDx, mouse.YOrDy,
                            mouse.ButtonMask, mouse.ButtonEdge,
                            mouse.WheelDelta, mouse.IsMouseMove);
                    }
                    else
                    {
                        _injector.InjectAbsoluteMouse(
                            mouse.XOrDx, mouse.YOrDy,
                            mouse.ButtonMask, mouse.ButtonEdge,
                            mouse.WheelDelta, mouse.IsMouseMove,
                            _monitorLeft, _monitorTop, _monitorWidth, _monitorHeight);
                    }
                }
                return;
            }

            if (packetType == (byte)P2pPacketType.MediaControl && datagram.Length > 1)
            {
                HandleMediaControlJson(datagram.Span[1..]);
            }
        }

        private void HandleMediaControlJson(ReadOnlySpan<byte> utf8Json)
        {
            try
            {
                using var doc = JsonDocument.Parse(utf8Json.ToArray());
                var root = doc.RootElement;
                if (!root.TryGetProperty("t", out var tProp)) return;
                var type = tProp.GetString();

                switch (type)
                {
                    case "hello":
                        // 控制握手：viewOnly=true 时被控端本地拒绝全部输入注入（客户端与视图是另外两层）。
                        _inputAllowed = !(root.TryGetProperty("viewOnly", out var viewOnlyProp)
                                          && viewOnlyProp.ValueKind == JsonValueKind.True);
                        var wantsHevc = root.TryGetProperty("hevc", out var hevcProp)
                                        && hevcProp.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("vpW", out var vpWProp) && vpWProp.TryGetInt32(out var vpW)
                            && root.TryGetProperty("vpH", out var vpHProp) && vpHProp.TryGetInt32(out var vpH)
                            && vpW >= 800 && vpH >= 480)
                        {
                            _clientViewportWidth = vpW;
                            _clientViewportHeight = vpH;
                            _virtualDisplayResizePending = true;
                        }
                        if (wantsHevc != _clientSupportsHevc)
                        {
                            _clientSupportsHevc = wantsHevc;
                            _qualityChanged = true; // 重新协商编码器以启用/关闭 HEVC 硬件编码。
                        }
                        _logger.LogInformation("WinStream 控制握手：viewOnly={ViewOnly} hevc={Hevc} encoderReady={Ready}（会话 {SessionId}）",
                            !_inputAllowed, _clientSupportsHevc, _encoderReady, _sessionId);
                        // 无论采集/编码器是否已出首帧都立即回 hello_ack：
                        // 若被控端正处于锁屏/显示器休眠/UAC 安全桌面或 MFT 冷启动中，先以 ready=false 确认控制通道已通，
                        // 避免主控端 7 秒超时误报「版本不匹配」；随后编码器就绪会再补发一次完整 hello_ack(ready=true)。
                        if (_encoderReady)
                        {
                            _ = SendControlJsonAsync(new
                            {
                                t = "hello_ack",
                                ready = true,
                                w = _ackWidth,
                                h = _ackHeight,
                                codec = _ackCodec,
                                hw = _ackIsHardware,
                                enc = _ackEncoderName,
                                displays = _ackDisplayCount,
                                activeDisplay = _ackActiveDisplay,
                            });
                        }
                        else
                        {
                            _ = SendControlJsonAsync(new
                            {
                                t = "hello_ack",
                                ready = false,
                                w = Math.Max(640, _monitorWidth),
                                h = Math.Max(480, _monitorHeight),
                                codec = "h264",
                                hw = false,
                                enc = "正在准备采集…",
                                displays = Math.Max(1, _ackDisplayCount),
                                activeDisplay = _ackActiveDisplay,
                            });
                        }
                        break;

                    case "codec":
                        var hevcCap = root.TryGetProperty("hevc", out var hevcCapProp)
                                      && hevcCapProp.ValueKind == JsonValueKind.True;
                        _logger.LogInformation("WinStream 收到编码协商：hevc={Hevc}（原={Prev}，会话 {SessionId}）",
                            hevcCap, _clientSupportsHevc, _sessionId);
                        if (hevcCap != _clientSupportsHevc)
                        {
                            _clientSupportsHevc = hevcCap;
                            _qualityChanged = true;
                            _idrRequested = true;
                        }
                        break;

                    case "fallback_h264":
                        if (!_hevcDisabledForSession)
                        {
                            _hevcDisabledForSession = true;
                            _qualityChanged = true;
                            _idrRequested = true;
                            _logger.LogInformation("WinStream 客户端请求回落 H.264（会话 {SessionId}）", _sessionId);
                        }
                        break;

                    case "idr":
                        // 首帧或播放器刚连接时立即响应（150ms 防抖），杜绝因 500ms 节流丢掉关键帧导致 8 秒黑屏。
                        var idrNow = Environment.TickCount64;
                        if (_lastIdrHonoredTicks == 0 || idrNow - _lastIdrHonoredTicks >= 150)
                        {
                            _lastIdrHonoredTicks = idrNow;
                            Volatile.Write(ref _lastClientIdrMs, idrNow);
                            _idrRequested = true;
                        }
                        break;

                    case "cfg":
                        // 客户端视口上限（物理像素）：编码目标尺寸取画质档位与客户端窗口的较小者，实时跟随窗口缩放。
                        if (root.TryGetProperty("maxW", out var maxWProp) && maxWProp.TryGetInt32(out var maxWVal)
                            && root.TryGetProperty("maxH", out var maxHProp) && maxHProp.TryGetInt32(out var maxHVal))
                        {
                            _clientMaxWidth = Math.Max(0, maxWVal);
                            _clientMaxHeight = Math.Max(0, maxHVal);
                        }
                        break;

                    case "vp":
                        if (root.TryGetProperty("w", out var vpNewWProp) && vpNewWProp.TryGetInt32(out var vpNewW)
                            && root.TryGetProperty("h", out var vpNewHProp) && vpNewHProp.TryGetInt32(out var vpNewH)
                            && vpNewW >= 800 && vpNewH >= 480)
                        {
                            var prevW = _clientViewportWidth;
                            var prevH = _clientViewportHeight;
                            _clientViewportWidth = vpNewW;
                            _clientViewportHeight = vpNewH;
                            if (Math.Abs(vpNewW - prevW) >= 8 || Math.Abs(vpNewH - prevH) >= 8
                                || Math.Abs(vpNewW - _monitorWidth) >= 8 || Math.Abs(vpNewH - _monitorHeight) >= 8)
                            {
                                _virtualDisplayResizePending = true;
                            }
                        }
                        break;

                    case "quality":
                        if (root.TryGetProperty("q", out var qProp) && qProp.TryGetInt32(out var qVal))
                        {
                            var nextQuality = (WinStreamQuality)Math.Clamp(qVal, 0, 2);
                            if (nextQuality != _quality)
                            {
                                var prevQuality = _quality;
                                _quality = nextQuality;
                                _qualityChanged = true;
                                _idrRequested = true;
                                _logger.LogInformation("WinStream 切换画质：{Prev} -> {Next}（会话 {SessionId}）",
                                    prevQuality, nextQuality, _sessionId);
                            }
                        }
                        break;

                    case "display":
                        if (root.TryGetProperty("idx", out var idxProp) && idxProp.TryGetInt32(out var idx))
                        {
                            _requestedDisplay = Math.Max(0, idx);
                            _qualityChanged = true;
                            _idrRequested = true;
                        }
                        break;

                    case "net_fb":
                    {
                        var loss = root.TryGetProperty("loss", out var lp) && lp.TryGetDouble(out var lv) ? lv : 0.0;
                        var jitter = root.TryGetProperty("jitter", out var jp) && jp.TryGetInt32(out var jv) ? jv : 0;
                        var isLan = root.TryGetProperty("lan", out var lanP) && lanP.ValueKind == JsonValueKind.True;

                        // 动态 FEC 组大小：零丢包内网省 12.5% 带宽，弱网自动拉高至 25%~33% 抗突发丢包。
                        var nextFec = loss >= 0.05 ? 3
                            : loss >= 0.02 ? 4
                            : (loss < 0.003 && isLan) ? 0
                            : 8;

                        // GCC 风格 AIMD 平滑码率缩放（零编码器重建，弱网不卡死、不反复爆 I 帧）。
                        var scale = _adaptiveBitrateScale;
                        if (loss >= 0.04 || jitter >= 45)
                        {
                            _goodNetStreak = 0;
                            scale = Math.Max(0.25, scale * 0.78);
                        }
                        else if (loss >= 0.015 || jitter >= 25)
                        {
                            _goodNetStreak = 0;
                            scale = Math.Max(0.25, scale * 0.90);
                        }
                        else if (loss < 0.005 && jitter < 12)
                        {
                            _goodNetStreak++;
                            if (_goodNetStreak >= 2)
                            {
                                _goodNetStreak = 0;
                                scale = Math.Min(1.0, scale * 1.12 + 0.03);
                            }
                        }

                        if (nextFec != _adaptiveFecGroupSize || Math.Abs(scale - _adaptiveBitrateScale) >= 0.03)
                        {
                            _adaptiveFecGroupSize = nextFec;
                            _adaptiveBitrateScale = scale;
                            _adaptivePending = true;
                        }
                        break;
                    }

                    case "clip":
                    {
                        if (_inputAllowed && root.TryGetProperty("s", out var clipProp) && clipProp.GetString() is { Length: > 0 } clipText)
                        {
                            _lastClipDigest = "T:" + WinStreamHostClipboard.ComputeDigest(clipText);
                            if (WinStreamHostClipboard.TryWriteText(clipText, out var newSeq))
                                _lastClipSeq = newSeq;
                        }
                        break;
                    }

                    case "clip_img":
                    {
                        if (_inputAllowed && root.TryGetProperty("d", out var imgProp) && imgProp.GetString() is { Length: > 32 } b64)
                        {
                            try
                            {
                                var png = Convert.FromBase64String(b64);
                                if (png.Length <= WinStreamHostClipboard.MaxImageBytes)
                                {
                                    _lastClipDigest = "I:" + WinStreamHostClipboard.ComputeDigest(png);
                                    if (WinStreamHostClipboard.TryWriteImagePng(png, out var newSeq))
                                        _lastClipSeq = newSeq;
                                }
                            }
                            catch { }
                        }
                        break;
                    }

                    case "file_begin":
                    {
                        if (!_inputAllowed) break;
                        var id = root.TryGetProperty("id", out var idP) ? (idP.GetString() ?? string.Empty) : string.Empty;
                        var name = root.TryGetProperty("name", out var nP) ? (nP.GetString() ?? string.Empty) : string.Empty;
                        var size = root.TryGetProperty("size", out var sP) && sP.TryGetInt64(out var sv) ? sv : 0L;
                        var (ok, msg) = _fileReceiver.Begin(id, name, size);
                        if (!ok)
                            _ = SendControlJsonAsync(new { t = "file_done", id, ok = false, name, msg });
                        break;
                    }

                    case "file_chunk":
                    {
                        if (!_inputAllowed) break;
                        var id = root.TryGetProperty("id", out var idP) ? (idP.GetString() ?? string.Empty) : string.Empty;
                        var d = root.TryGetProperty("d", out var dP) ? (dP.GetString() ?? string.Empty) : string.Empty;
                        if (!_fileReceiver.AppendChunk(id, d, out var err))
                            _ = SendControlJsonAsync(new { t = "file_done", id, ok = false, name = string.Empty, msg = err ?? "写入失败" });
                        break;
                    }

                    case "file_end":
                    {
                        if (!_inputAllowed) break;
                        var id = root.TryGetProperty("id", out var idP) ? (idP.GetString() ?? string.Empty) : string.Empty;
                        var (ok, savedName, msg) = _fileReceiver.Complete(id);
                        _ = SendControlJsonAsync(new { t = "file_done", id, ok, name = savedName, msg });
                        break;
                    }

                    case "key":
                        if (!_inputAllowed) break;
                        if (root.TryGetProperty("sc", out var scProp) && scProp.TryGetInt32(out var sc))
                        {
                            var ext = root.TryGetProperty("ext", out var extProp) && extProp.GetBoolean();
                            var up = root.TryGetProperty("up", out var upProp) && upProp.GetBoolean();
                            Interlocked.Increment(ref _keyboardEventsReceived);
                            Volatile.Write(ref _lastInputActivityMs, Environment.TickCount64);
                            if (_broker is { IsConnected: true } bKey) bKey.InjectKeyboard((ushort)sc, ext, up);
                            else _injector.InjectKeyboard((ushort)sc, ext, up);
                        }
                        break;

                    case "text":
                        if (!_inputAllowed) break;
                        if (root.TryGetProperty("s", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                        {
                            var text = textProp.GetString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                Interlocked.Increment(ref _keyboardEventsReceived);
                                Volatile.Write(ref _lastInputActivityMs, Environment.TickCount64);
                                if (_broker is { IsConnected: true } bTxt) bTxt.InjectUnicodeText(text);
                                else _injector.InjectUnicodeText(text);
                            }
                        }
                        break;

                    case "release_all":
                        if (_broker is { IsConnected: true } bRel) bRel.ReleaseAllInputs();
                        _injector.ReleaseAllInputs();
                        break;

                    case "cad":
                        if (!_inputAllowed) break;
                        if (_broker is { IsConnected: true } bCad)
                        {
                            bCad.SendCtrlAltDel();
                            _logger.LogInformation("WinStream 已通过特权服务发送 Ctrl+Alt+Del（会话 {SessionId}）", _sessionId);
                        }
                        else
                        {
                            _ = SendControlJsonAsync(new
                            {
                                t = "notice",
                                msg = "发送 Ctrl+Alt+Del 需要先在被控端「设置 → P2P 直连」启用锁屏与系统弹窗支持服务",
                            });
                        }
                        break;

                    case "ping":
                        if (root.TryGetProperty("ts", out var tsProp) && tsProp.TryGetInt64(out var ts))
                        {
                            _ = SendControlJsonAsync(new { t = "pong", ts });
                        }
                        break;

                    case "audio":
                        if (root.TryGetProperty("on", out var onProp))
                        {
                            _audioEnabled = onProp.ValueKind != JsonValueKind.False;
                        }
                        break;

                    case "game_mode":
                        if (root.TryGetProperty("on", out var gmProp))
                        {
                            _gameModeCursorPush = gmProp.ValueKind == JsonValueKind.True;
                            if (_gameModeCursorPush)
                            {
                                _lastSentCursorHash = 0; // 强制立即回发当前游戏光标形状与坐标
                                _lastSentCursorPos = new(-1, -1, false);
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "忽略无法解析的 WinStream 控制帧");
            }
        }

        private async Task CaptureAndEncodeLoopAsync()
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            _onHostNotice?.Invoke("Windows 高速画面会话已连接");
            WakeDisplayForRemoteSession();

            // 尝试接入已安装的 LocalSystem 特权控制台服务（未安装时秒级返回 null，零开销回退纯用户态模式）。
            _broker = WinStreamBrokerClient.TryConnect(_logger, timeoutMs: 150);
            var lastBrokerReconnectMs = 0L;
            var usingBrokerCapture = false;
            var brokerUnlockedStableSinceMs = 0L;
            // 若笔记本合盖期间虚拟显示器保持安全在线，二次及后续远控首帧即优先锁定虚拟屏，实现 60 FPS 秒开零黑闪。
            var virtualDisplayRequested = WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled();

            // 关键防 LSM 死锁：若本用户会话当前为已断开的 RDP（WTSDisconnected），绝不在本会话创建 D3D11/DXGI 设备，
            // 避免与 Windows 本地会话管理器重连本会话到物理 GPU 时竞争资源；等本会话真正回到活动桌面再按需创建。
            DxgiScreenCapture? capture = IsCurrentWtsSessionDisconnected() ? null : new DxgiScreenCapture(0, _logger);
            if (capture is not null)
            {
                if (virtualDisplayRequested)
                {
                    capture.ResetDxgiRetryNow(preferVirtualDisplay: true);
                    _virtualDisplayResizePending = true;
                }
                _ackDisplayCount = Math.Max(1, capture.DisplayCount);
                _ackActiveDisplay = capture.ActiveMonitor.Index;
                _monitorLeft = capture.ActiveMonitor.Left;
                _monitorTop = capture.ActiveMonitor.Top;
                _monitorWidth = capture.ActiveMonitor.Width;
                _monitorHeight = capture.ActiveMonitor.Height;
            }
            MediaFoundationH264Encoder? encoder = null;
            using var sendLifetime = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            using var audioCapturer = new WasapiAudioLoopbackCapturer(
                () => _audioEnabled && !_disposed,
                pkt =>
                {
                    if (_disposed || !_audioEnabled) return;
                    _ = SendAudioDatagramSafeAsync(pkt);
                },
                _logger);
            var videoSender = new WinStreamVideoSender(_sendRawAsync, _logger);
            var videoSendTask = Task.Run(() => videoSender.RunAsync(sendLifetime.Token));
            var statsWriteTask = Task.CompletedTask;
            var sw = Stopwatch.StartNew();
            var lastVirtualDisplayAttemptW = 0;
            var lastVirtualDisplayAttemptH = 0;
            var lastOutputMs = -300L;
            var lastRecoveryRequestMs = -500L;
            var allowGpu = true;
            var gpuWidth = 0;
            var gpuHeight = 0;
            var gpuCursorHidden = false;
            var lastStatsMs = 0L;
            var lastCaptureOkMs = 0L;
            var dxgiActiveSinceMs = 0L;
            var lastDxgiGpuFrameMs = 0L;
            var secureDesktopWarned = false;
            var consecutiveFrameErrors = 0;
            var consecutiveBlackGdiFrames = 0;
            var lastBlackGdiResetMs = -2000L;
            var lastVirtualDisplayRequestMs = -10000L;
            var capturedInWindow = 0;
            var encodedInWindow = 0;
            var encodeMsAcc = 0.0;
            var patchEncoder = new LosslessPatchEncoder();
            var patchEncoderLock = new object();
            var lastContentChangeMs = 0L;
            var recentDirtyStartMs = -1000L;
            var recentDirtyCount = 0;
            var patchPending = false;
            var patchResetAll = true;
            var patchActiveOnClient = false;
            var patchSeq = 0;
            CapturedFrame? lastCpuFrameForPatch = null;
            Task? patchSendTask = null;
            CancellationTokenSource? patchSendCts = null;

            void CancelInFlightPatches()
            {
                var prev = Interlocked.Exchange(ref patchSendCts, null);
                if (prev is not null)
                {
                    try { prev.Cancel(); } catch { }
                    prev.Dispose();
                }
            }

            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var iterStart = Stopwatch.GetTimestamp();
                    var (profileMaxW, profileMaxH, targetFps, bitrateKbps) = WinStreamProtocol.GetQualityProfile(_quality);
                    // 视口上限的实际应用在 ComputeTargetSize 内按 Mac 策略处理（仅窗口明显偏小时才缩编）。
                    var clientW = _clientMaxWidth;
                    var clientH = _clientMaxHeight;
                    var frameIntervalMs = 1000.0 / Math.Max(15, targetFps);

                    if (_qualityChanged)
                    {
                        _qualityChanged = false;
                        CancelInFlightPatches();
                        var prevDisplayIdx = capture?.ActiveMonitor.Index ?? _requestedDisplay;
                        capture?.SwitchDisplay(_requestedDisplay);
                        if (_broker is { IsConnected: true } bDisp) bDisp.SwitchDisplay(_requestedDisplay);
                        var displaySwitched = (capture?.ActiveMonitor.Index ?? _requestedDisplay) != prevDisplayIdx;
                        var wantHevc = _clientSupportsHevc && !_hevcDisabledForSession;
                        var curMonW = capture?.ActiveMonitor.Width ?? Math.Max(640, _monitorWidth);
                        var curMonH = capture?.ActiveMonitor.Height ?? Math.Max(480, _monitorHeight);
                        var (nextW, nextH) = ComputeTargetSize(
                            curMonW, curMonH,
                            profileMaxW, profileMaxH,
                            clientW, clientH,
                            keepNative: _quality == WinStreamQuality.Ultra);

                        // 同分辨率且同编码格式（如 Balanced ↔ Ultra）原地调整码率/质量并插 IDR，
                        // 避免反复销毁重建异步 NVENC MFT（零切换卡顿、消除驱动卸载竞态）。
                        if (!displaySwitched
                            && encoder is not null
                            && !encoder.IsFaulted
                            && encoder.Width == nextW
                            && encoder.Height == nextH
                            && encoder.IsHevc == wantHevc
                            && encoder.UpdateQualityProfile(bitrateKbps))
                        {
                            _idrRequested = true;
                            _logger.LogInformation("WinStream 原地更新画质参数：{W}×{H} {Kbps}kbps（无需重建编码器，会话 {SessionId}）",
                                nextW, nextH, bitrateKbps, _sessionId);
                        }
                        else
                        {
                            encoder?.Dispose();
                            encoder = null;
                        }

                        lock (patchEncoderLock) patchEncoder.Reset();
                        patchResetAll = true;
                        patchPending = _quality != WinStreamQuality.Smooth;
                        var clearSeq = Interlocked.Increment(ref patchSeq);
                        if (patchActiveOnClient)
                        {
                            patchActiveOnClient = false;
                            _ = SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq });
                        }
                    }

                    if (capture is not null)
                    {
                        var mon = capture.ActiveMonitor;
                        _monitorLeft = mon.Left;
                        _monitorTop = mon.Top;
                        _monitorWidth = mon.Width;
                        _monitorHeight = mon.Height;
                    }

                    var nowMs = sw.ElapsedMilliseconds;
                    var recoveryDue = videoSender.NeedsKeyFrame && nowMs - lastRecoveryRequestMs >= 500;
                    // 静止期视频保活由 500ms(2fps) 降至 2000ms(0.5fps)：画质零影响，静止 GPU/UDP/解码唤醒开销降 75%；
                    // 任何桌面像素变化或关键帧请求依然 0ms 立即编码。
                    var forceKeyframeRefresh = _idrRequested || recoveryDue || nowMs - lastOutputMs >= 2000;
                    var captureTimeoutMs = (int)Math.Clamp(Math.Round(frameIntervalMs), 8, 33);

                    CapturedFrame? frame = null;
                    IntPtr gpuTex = IntPtr.Zero;
                    var gpuHeld = false;
                    var reuseGpu = false;
                    var skipBlackPatch = false;
                    int srcW = 0, srcH = 0;
                    bool cursorHidden = false;

                    // 特权控制台服务断线自愈（如系统会话切换触发 Worker 重建后 1.5s 自动重连）。
                    var activeBroker = _broker;
                    if ((activeBroker is null || !activeBroker.IsConnected) && nowMs - lastBrokerReconnectMs >= 1500)
                    {
                        lastBrokerReconnectMs = nowMs;
                        if (activeBroker is not null)
                        {
                            activeBroker.Dispose();
                            _broker = null;
                            usingBrokerCapture = false;
                        }
                        var reconnected = WinStreamBrokerClient.TryConnect(_logger, timeoutMs: 80);
                        if (reconnected is not null)
                        {
                            _broker = activeBroker = reconnected;
                        }
                    }

                    // 混合采集策略（性能与锁屏体验兼得）：
                    // • 正常解锁桌面：走进程内零拷贝 DXGI GPU -> NVENC（60fps 零 PCIe 拷贝），同时由服务接管零 UIPI 输入；
                    // • 一旦检测到本会话为断开的 RDP（WTSDisconnected）或锁屏/UAC 安全桌面，立刻释放本会话 DXGI 并无缝切入 SYSTEM 控制台抓屏，
                    //   让用户直接看到物理锁屏并输密码解锁；解锁稳定 600ms 后自动交回本进程零拷贝 DXGI GPU！
                    var isWtsDisconnected = IsCurrentWtsSessionDisconnected();
                    if (isWtsDisconnected && capture is not null)
                    {
                        capture.Dispose();
                        capture = null;
                    }
                    else if (!isWtsDisconnected && !usingBrokerCapture && capture is null)
                    {
                        capture = new DxgiScreenCapture(_requestedDisplay, _logger);
                        if (virtualDisplayRequested || WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                        {
                            virtualDisplayRequested = true;
                            capture.ResetDxgiRetryNow(preferVirtualDisplay: true);
                            _virtualDisplayResizePending = true;
                        }
                    }

                    var localSessionBlocked = isWtsDisconnected || IsInputDesktopInaccessible();
                    if (activeBroker is { IsConnected: true })
                    {
                        if (localSessionBlocked && !usingBrokerCapture)
                        {
                            usingBrokerCapture = true;
                            brokerUnlockedStableSinceMs = 0;
                            activeBroker.StartCapture(_requestedDisplay, targetFps, _clientViewportWidth, _clientViewportHeight);
                            _logger.LogInformation("WinStream 检测到锁屏/安全桌面/RDP断开，已自动切换至 SYSTEM 控制台抓屏（会话 {SessionId}）", _sessionId);
                        }
                        else if (!localSessionBlocked && usingBrokerCapture && !activeBroker.IsSecureDesktop)
                        {
                            if (brokerUnlockedStableSinceMs == 0) brokerUnlockedStableSinceMs = nowMs;
                            else if (nowMs - brokerUnlockedStableSinceMs >= 600)
                            {
                                usingBrokerCapture = false;
                                brokerUnlockedStableSinceMs = 0;
                                activeBroker.StopCapture();
                                // 从锁屏 / RDP 断开切回物理控制台后立即主动唤醒显示器，让物理屏幕与 DXGI 立即恢复 VSync。
                                WakeDisplayForRemoteSession();
                                capture ??= new DxgiScreenCapture(_requestedDisplay, _logger);
                                _idrRequested = true;
                                _logger.LogInformation("WinStream 桌面已解锁，切回本进程零拷贝 DXGI GPU 硬件编码（会话 {SessionId}）", _sessionId);
                            }
                        }
                        else if (localSessionBlocked || activeBroker.IsSecureDesktop)
                        {
                            brokerUnlockedStableSinceMs = 0;
                        }
                    }
                    else
                    {
                        usingBrokerCapture = false;
                    }

                    // 若特权服务刚为合盖/无头主机激活了 IddCx 虚拟显示器，仅在已解锁的活动桌面会话内重建 DXGI！
                    // 严禁在 WTSDisconnected 断开会话内创建 D3D11/DXGI，彻底杜绝 Windows LSM 4 分钟登录阻塞。
                    if (activeBroker is { IsConnected: true } && activeBroker.TryConsumeVirtualDisplayReady())
                    {
                        virtualDisplayRequested = true;
                        if (!isWtsDisconnected && !usingBrokerCapture && !_cts.IsCancellationRequested)
                        {
                            capture ??= new DxgiScreenCapture(_requestedDisplay, _logger);
                            capture.ResetDxgiRetryNow(preferVirtualDisplay: true);
                            dxgiActiveSinceMs = 0;
                            lastDxgiGpuFrameMs = 0;
                            _idrRequested = true;
                            _logger.LogInformation("WinStream 虚拟显示器已上线，已重置 DXGI Desktop Duplication 准备接管 60fps GPU 采集（会话 {SessionId}）", _sessionId);
                        }
                    }

                    // 若物理屏无活动输出（EnumOutputs 0x887A0002 / 合盖无头）或 DXGI 已经停滞降级，一旦特权服务管道连上立即激活虚拟屏！
                    if ((!virtualDisplayRequested || nowMs - lastVirtualDisplayRequestMs >= 8000)
                        && !_cts.IsCancellationRequested
                        && !_disposed
                        && !isWtsDisconnected
                        && !usingBrokerCapture
                        && capture is { IsDwmCompositeFallbackActive: true } or { HasNoAttachedOutput: true }
                        && activeBroker is { IsConnected: true })
                    {
                        virtualDisplayRequested = true;
                        lastVirtualDisplayRequestMs = nowMs;
                        var prefW = _clientViewportWidth >= 1024 ? _clientViewportWidth
                            : (_clientMaxWidth >= 1024 ? _clientMaxWidth : _monitorWidth);
                        var prefH = _clientViewportHeight >= 640 ? _clientViewportHeight
                            : (_clientMaxHeight >= 640 ? _clientMaxHeight : _monitorHeight);
                        _logger.LogInformation("WinStream 检测到主机无活动显示输出（noOutput={NoOut} stalled={Stalled}），立即按需启用虚拟显示器（适配 {W}×{H}，会话 {SessionId}）",
                            capture.HasNoAttachedOutput, capture.IsDwmCompositeFallbackActive, prefW, prefH, _sessionId);
                        activeBroker.ActivateVirtualDisplay(prefW, prefH);
                    }

                    // 虚拟显示器已激活且主控端窗口/全屏尺寸与当前虚拟屏不一致时，自动动态调整虚拟屏分辨率（对标 RDP 零黑边）。
                    if (virtualDisplayRequested
                        && !usingBrokerCapture
                        && activeBroker is { IsConnected: true }
                        && _clientViewportWidth >= 800 && _clientViewportHeight >= 480
                        && nowMs - _lastVirtualDisplayResizeMs >= 1000)
                    {
                        var (normW, normH) = WinStreamVirtualDisplayManager.NormalizeTargetResolution(_clientViewportWidth, _clientViewportHeight);
                        var differsFromMonitor = Math.Abs(normW - _monitorWidth) >= 8 || Math.Abs(normH - _monitorHeight) >= 8;
                        var isNewTarget = normW != lastVirtualDisplayAttemptW || normH != lastVirtualDisplayAttemptH;
                        if (differsFromMonitor && (_virtualDisplayResizePending || isNewTarget))
                        {
                            _virtualDisplayResizePending = false;
                            _lastVirtualDisplayResizeMs = nowMs;
                            lastVirtualDisplayAttemptW = normW;
                            lastVirtualDisplayAttemptH = normH;
                            activeBroker.ResizeVirtualDisplay(normW, normH);
                        }
                        else if (!differsFromMonitor)
                        {
                            _virtualDisplayResizePending = false;
                        }
                    }

                    var tryGpu = allowGpu && capture is { UsingDxgi: true } && !usingBrokerCapture;
                    if (tryGpu && dxgiActiveSinceMs == 0)
                    {
                        dxgiActiveSinceMs = nowMs;
                    }
                    else if (!tryGpu)
                    {
                        dxgiActiveSinceMs = 0;
                    }

                    if (usingBrokerCapture && activeBroker is { IsConnected: true })
                    {
                        frame = activeBroker.TryTakeFrame(forceReturnLast: forceKeyframeRefresh);
                        if (frame is null)
                        {
                            await Task.Delay(8, _cts.Token).ConfigureAwait(false);
                            continue;
                        }
                        srcW = frame.Value.Width;
                        srcH = frame.Value.Height;
                        cursorHidden = frame.Value.CursorHidden;
                        _ackDisplayCount = activeBroker.DisplayCount;
                        _ackActiveDisplay = activeBroker.ActiveDisplay;
                        capturedInWindow++;
                    }
                    else if (tryGpu && capture!.TryAcquireGpuTexture(captureTimeoutMs, out gpuTex, out var gw, out var gh, out var gc))
                    {
                        gpuHeld = true;
                        lastDxgiGpuFrameMs = nowMs;
                        gpuWidth = srcW = gw;
                        gpuHeight = srcH = gh;
                        gpuCursorHidden = cursorHidden = gc;
                        capturedInWindow++;
                    }
                    else
                    {
                        // DXGI 死锁/合盖/副屏停滞看门狗（必须在 reuseGpu 心跳分支之前判定，避免 HasGpuFrame==true 时永久跳出看门狗导致黑屏/定格）：
                        // 一旦 DXGI 初始化 > 1.5s 仍无首帧，或在用户持续操作键鼠 1.2s 内 DXGI 0 新帧，立刻触发恢复/按需虚拟屏！
                        var dxgiStallTriggered = false;
                        if (tryGpu && capture is { UsingDxgi: true })
                        {
                            var neverGotGpuFrame = lastDxgiGpuFrameMs < dxgiActiveSinceMs && nowMs - dxgiActiveSinceMs >= 1500;
                            var recentInputMs = Volatile.Read(ref _lastInputActivityMs);
                            var lastDxgiTick = capture.LastDxgiActivityTickMs;
                            var noDxgiActivitySinceInput = lastDxgiTick == 0 || Environment.TickCount64 - lastDxgiTick >= 1500;
                            var activeInputNoGpu = recentInputMs > 0
                                && Environment.TickCount64 - recentInputMs <= 1000
                                && noDxgiActivitySinceInput
                                && nowMs - Math.Max(dxgiActiveSinceMs, lastDxgiGpuFrameMs) >= 1500;
                            if (neverGotGpuFrame || activeInputNoGpu)
                            {
                                dxgiStallTriggered = true;
                                WakeDisplayForRemoteSession();
                                if ((!virtualDisplayRequested || nowMs - lastVirtualDisplayRequestMs >= 8000)
                                    && !_cts.IsCancellationRequested
                                    && !_disposed
                                    && !isWtsDisconnected
                                    && !usingBrokerCapture
                                    && activeBroker is { IsConnected: true })
                                {
                                    virtualDisplayRequested = true;
                                    lastVirtualDisplayRequestMs = nowMs;
                                    var prefW = _clientViewportWidth >= 1024 ? _clientViewportWidth
                                        : (_clientMaxWidth >= 1024 ? _clientMaxWidth : _monitorWidth);
                                    var prefH = _clientViewportHeight >= 640 ? _clientViewportHeight
                                        : (_clientMaxHeight >= 640 ? _clientMaxHeight : _monitorHeight);
                                    _logger.LogInformation("WinStream 检测到物理屏无输出（合盖/无头/全屏切换停滞），自动向特权服务请求按需启用虚拟显示器（适配 {W}×{H}，会话 {SessionId}）",
                                        prefW, prefH, _sessionId);
                                    activeBroker.ActivateVirtualDisplay(prefW, prefH);
                                }
                                capture.MarkDxgiStalled(
                                    neverGotGpuFrame ? "初始化 1.5s 仍无首帧（合盖/熄屏或显示输出静默）" : "键鼠活跃期间 1.2s 无 DXGI 帧",
                                    retryCooldownSeconds: 20);
                                dxgiActiveSinceMs = 0;
                                tryGpu = false;
                            }
                        }

                        if (!dxgiStallTriggered && tryGpu && capture is { UsingDxgi: true } && encoder is { HasGpuFrame: true } gpuEncoder
                            && gpuEncoder.UsesGpuDevice(capture.D3DDeviceForEncoder))
                        {
                            // 正常静止超时不切 CPU、不做第二次长等待。用上次只读纹理做心跳，
                            // 非心跳期也排空已完成输出（MFT 不一定在同一轮返回）。
                            reuseGpu = true;
                            srcW = gpuWidth;
                            srcH = gpuHeight;
                            cursorHidden = gpuCursorHidden;
                        }
                        else
                        {
                            frame = capture?.CaptureFrame(timeoutMs: tryGpu ? 1 : captureTimeoutMs, forceReturnLastOnTimeout: forceKeyframeRefresh);
                            if (frame is null)
                            {
                                // 仅在真正失去采集能力时才切入 SYSTEM 控制台抓屏：
                                // DXGI 正常运行时，屏幕静止 200ms 返回 WAIT_TIMEOUT (null) 完全正常，绝不可因此误切到 Broker 造成反复抖动/定格！
                                var genuinelyBlocked = localSessionBlocked || capture is null || !capture.UsingDxgi;
                                if (genuinelyBlocked && activeBroker is { IsConnected: true } && !usingBrokerCapture && sw.ElapsedMilliseconds - lastCaptureOkMs >= 400)
                                {
                                    usingBrokerCapture = true;
                                    activeBroker.StartCapture(_requestedDisplay, targetFps, _clientViewportWidth, _clientViewportHeight);
                                    _logger.LogInformation("WinStream 本进程采集不可用（blocked={Blocked} dxgi={Dxgi}），切换至 SYSTEM 控制台抓屏（会话 {SessionId}）",
                                        localSessionBlocked, capture?.UsingDxgi ?? false, _sessionId);
                                    await Task.Delay(10, _cts.Token).ConfigureAwait(false);
                                    continue;
                                }
                                if (genuinelyBlocked && !secureDesktopWarned && sw.ElapsedMilliseconds - lastCaptureOkMs >= 2000)
                                {
                                    secureDesktopWarned = true;
                                    var (reasonCode, reasonMsg) = DiagnoseCaptureBlockedState();
                                    if (reasonCode == "display_sleep")
                                    {
                                        WakeDisplayForRemoteSession();
                                    }
                                    _logger.LogWarning(
                                        "WinStream 被控端连续 2 秒无法采集桌面（reason={Reason} dxgi={Dxgi} broker={Broker}，会话 {SessionId}）",
                                        reasonCode, capture?.UsingDxgi ?? false, activeBroker is { IsConnected: true }, _sessionId);
                                    await SendControlJsonAsync(new
                                    {
                                        t = "notice",
                                        msg = reasonMsg,
                                    }).ConfigureAwait(false);
                                }
                                await Task.Delay(genuinelyBlocked ? 50 : 8, _cts.Token).ConfigureAwait(false);
                                continue;
                            }
                            srcW = frame.Value.Width;
                            srcH = frame.Value.Height;
                            cursorHidden = frame.Value.CursorHidden;
                            capturedInWindow++;

                            // 全屏/独占游戏切换或无活动显示器导致 DXGI 退回 GDI 时，GDI BitBlt 常返回纯黑帧：
                            // 1) 若主机无活动输出（EnumOutputs 0x887A0002），立即经特权服务激活虚拟显示器（对标 UU GameViewer）；
                            // 2) 否则节流重置重试 DXGI 1.5（DuplicateOutput1），并跳过纯黑帧编码与无损补丁，避免把黑屏刷到主控端。
                            if (!frame.Value.IsDxgi && !usingBrokerCapture && capture is not null && WinStreamConsoleWorker.IsFrameAllBlack(frame.Value))
                            {
                                consecutiveBlackGdiFrames++;
                                if (consecutiveBlackGdiFrames >= 4)
                                {
                                    consecutiveBlackGdiFrames = 0;
                                    if ((!virtualDisplayRequested || nowMs - lastVirtualDisplayRequestMs >= 8000)
                                        && !_cts.IsCancellationRequested
                                        && !_disposed
                                        && !isWtsDisconnected
                                        && activeBroker is { IsConnected: true })
                                    {
                                        virtualDisplayRequested = true;
                                        lastVirtualDisplayRequestMs = nowMs;
                                        var prefW = _clientViewportWidth >= 1024 ? _clientViewportWidth
                                            : (_clientMaxWidth >= 1024 ? _clientMaxWidth : _monitorWidth);
                                        var prefH = _clientViewportHeight >= 640 ? _clientViewportHeight
                                            : (_clientMaxHeight >= 640 ? _clientMaxHeight : _monitorHeight);
                                        _logger.LogInformation("WinStream GDI 连续返回纯黑帧（noOutput={NoOut}），自动激活虚拟显示器并恢复 DXGI 1.5（适配 {W}×{H}，会话 {SessionId}）",
                                            capture.HasNoAttachedOutput, prefW, prefH, _sessionId);
                                        activeBroker.ActivateVirtualDisplay(prefW, prefH);
                                        lastBlackGdiResetMs = nowMs;
                                        await Task.Delay(120, _cts.Token).ConfigureAwait(false);
                                        continue;
                                    }
                                    if (nowMs - lastBlackGdiResetMs >= 1200)
                                    {
                                        lastBlackGdiResetMs = nowMs;
                                        _logger.LogInformation("WinStream GDI 连续返回纯黑帧（疑似独占全屏游戏），立即重置 DXGI 1.5 采集（会话 {SessionId}）", _sessionId);
                                        capture.ResetDxgiRetryNow(preferVirtualDisplay: virtualDisplayRequested);
                                        dxgiActiveSinceMs = 0;
                                        lastDxgiGpuFrameMs = 0;
                                        _idrRequested = true;
                                        await Task.Delay(50, _cts.Token).ConfigureAwait(false);
                                        continue;
                                    }
                                }
                                // 绝不将纯黑 GDI 失败帧送入无损补丁，避免把黑块覆写到正常画面上。
                                skipBlackPatch = true;
                                patchPending = false;
                                lastCpuFrameForPatch = null;
                            }
                            else
                            {
                                consecutiveBlackGdiFrames = 0;
                            }
                        }
                    }

                    // 硬件光标同步（对标 UU 远程）：向主控端推送 DXGI / OS 原始光标形状 PNG 与实时位置，
                    // 让「游戏鼠标模式」在打开菜单/背包/策略界面时精确呈现游戏内指针，FPS 转视角时自动隐藏。
                    if (capture is not null && !usingBrokerCapture)
                    {
                        var curNowMs = sw.ElapsedMilliseconds;
                        // 游戏模式下用 Win32 GetCursorInfo 兜底刷新实时位置与初始/软件光标形状：
                        // 即使刚进入游戏模式时 DXGI 未发生形状变化（PointerShapeBufferSize == 0），也能 16ms 内呈现真实游戏指针。
                        if (_gameModeCursorPush)
                        {
                            capture.RefreshCursorFromOs(forceShape: capture.LatestCursorShape is null);
                        }
                        var newShape = capture.ConsumeNewCursorShape();
                        if (newShape is { } ns)
                        {
                            _lastSentCursorHash = ns.Hash;
                            _ = SendControlJsonAsync(new { t = "cur", b64 = ns.PngBase64, hx = ns.HotSpotX, hy = ns.HotSpotY, w = ns.Width, h = ns.Height });
                        }
                        else if (_gameModeCursorPush && capture.LatestCursorShape is { } cached && cached.Hash != _lastSentCursorHash)
                        {
                            _lastSentCursorHash = cached.Hash;
                            _ = SendControlJsonAsync(new { t = "cur", b64 = cached.PngBase64, hx = cached.HotSpotX, hy = cached.HotSpotY, w = cached.Width, h = cached.Height });
                        }

                        var pos = capture.LatestCursorPosition;
                        var posChanged = pos.Visible != _lastSentCursorPos.Visible
                            || Math.Abs(pos.NormX - _lastSentCursorPos.NormX) >= 0.001
                            || Math.Abs(pos.NormY - _lastSentCursorPos.NormY) >= 0.001;
                        if (_gameModeCursorPush && posChanged && curNowMs - _lastCursorPosSentMs >= 16)
                        {
                            _lastCursorPosSentMs = curNowMs;
                            _lastSentCursorPos = pos;
                            _ = SendRawControlDatagramAsync(new { t = "cur_pos", x = Math.Round(pos.NormX, 4), y = Math.Round(pos.NormY, 4), v = pos.Visible });
                        }
                    }
                    lastCaptureOkMs = sw.ElapsedMilliseconds;
                    if (secureDesktopWarned)
                    {
                        secureDesktopWarned = false;
                        _logger.LogInformation("WinStream 被控端桌面采集已恢复，清除客户端阻断横幅（会话 {SessionId}）", _sessionId);
                        _ = SendControlJsonAsync(new { t = "notice_clear" });
                    }

                    // 实时对齐鼠标注入坐标系与当前采集帧分辨率（防止全屏游戏切换分辨率后鼠标坐标偏移）。
                    if (srcW > 0 && srcH > 0)
                    {
                        _monitorWidth = srcW;
                        _monitorHeight = srcH;
                    }

                    object? encoderNotice = null;
                    EncodedVideoFrame? frameAfterNotice = null;
                    try
                    {
                        var (encW, encH) = ComputeTargetSize(
                            srcW, srcH,
                            profileMaxW, profileMaxH,
                            clientW, clientH,
                            keepNative: _quality == WinStreamQuality.Ultra);
                        var gpuDevice = gpuHeld && capture is not null ? capture.D3DDeviceForEncoder : IntPtr.Zero;
                        // 静止而视口变动时等下一张实际采集帧再切尺寸，不用旧尺寸纹理喂新编码器。
                        if (reuseGpu && encoder is not null)
                            (encW, encH) = (encoder.Width, encoder.Height);
                        var wrongInputType = !reuseGpu && encoder is not null &&
                            (gpuHeld ? !encoder.UsesGpuDevice(gpuDevice) : encoder.SupportsGpuInput);
                        if (encoder is null || encoder.Width != encW || encoder.Height != encH || wrongInputType)
                        {
                            var sizeChanged = encoder is not null && (encoder.Width != encW || encoder.Height != encH);
                            encoder?.Dispose();
                            videoSender.MarkDiscontinuity();
                            if (sizeChanged || patchActiveOnClient)
                            {
                                CancelInFlightPatches();
                                lock (patchEncoderLock) patchEncoder.Reset();
                                patchResetAll = true;
                                patchPending = _quality != WinStreamQuality.Smooth;
                                if (patchActiveOnClient)
                                {
                                    patchActiveOnClient = false;
                                    var clearSeq = Interlocked.Increment(ref patchSeq);
                                    _ = SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq });
                                }
                            }
                            encoder = new MediaFoundationH264Encoder(
                                encW, encH, targetFps, bitrateKbps, _logger, gpuDevice,
                                preferHevc: _clientSupportsHevc && !_hevcDisabledForSession);
                            if (gpuHeld && !encoder.SupportsGpuInput)
                            {
                                allowGpu = false;
                                _logger.LogInformation("WinStream 编码器不接受 GPU 表面，继续使用 CPU 输入");
                            }
                            _lastKeyframeMs = sw.ElapsedMilliseconds; // 新编码器首帧必为 IDR。
                            _emptyEncodeStreak = 0;
                            _ackWidth = encW;
                            _ackHeight = encH;
                            _ackIsHardware = encoder.IsHardware;
                            _ackCodec = encoder.IsHevc ? "hevc" : "h264";
                            _ackEncoderName = encoder.EncoderName;
                            _ackDisplayCount = capture?.DisplayCount ?? Math.Max(1, _ackDisplayCount);
                            _ackActiveDisplay = capture?.ActiveMonitor.Index ?? _ackActiveDisplay;
                            _encoderReady = true;
                            consecutiveFrameErrors = 0;
                            encoderNotice = new
                            {
                                t = "hello_ack",
                                ready = true,
                                w = encW,
                                h = encH,
                                codec = _ackCodec,
                                hw = encoder.IsHardware,
                                enc = encoder.EncoderName,
                                displays = _ackDisplayCount,
                                activeDisplay = _ackActiveDisplay,
                            };
                        }
                        else if (encoder.IsFaulted)
                        {
                            // 异步 MFT 事件泵观察到 MEError（GPU 驱动重置等）：立即重建，恢复正常后首帧即为 IDR。
                            _logger.LogWarning("编码器已进入故障态，重建编码器自愈（会话 {SessionId}）", _sessionId);
                            if (encoder.SupportsGpuInput) allowGpu = false;
                            encoder.Dispose();
                            encoder = null;
                            continue;
                        }

                        // 健康链路上不再每 5 秒强插完整 IDR 关键帧（会引发周期性码率尖峰、UDP 阻塞与画面呼吸闪烁）；
                        // 仅在首帧/重建、客户端显式请求（丢包恢复）或发送队列中断时触发关键帧。
                        if (_idrRequested || recoveryDue)
                        {
                            if (Environment.TickCount64 - Volatile.Read(ref _lastClientIdrMs) < 1000 || recoveryDue)
                            {
                                videoSender.NotifyLossOrRecovery();
                            }
                            _idrRequested = false;
                            lastRecoveryRequestMs = nowMs;
                            if (encoder is not null && !encoder.RequestKeyFrame())
                            {
                                // 编码器明确拒绝 ForceKeyFrame（部分 QSV/AMF MFT）：重建一次，仍失败则放弃重建
                                // 改由周期请求 + 新编码器首帧 IDR 兜底，避免重建抖动。
                                _forceKeyframeRebuilds++;
                                if (_forceKeyframeRebuilds <= 3)
                                {
                                    _logger.LogWarning("编码器拒绝 ForceKeyFrame（hr<0），重建编码器（第 {N} 次，会话 {SessionId}）",
                                        _forceKeyframeRebuilds, _sessionId);
                                    encoder.Dispose();
                                    encoder = null;
                                    continue;
                                }
                            }
                        }

                        // ForceKeyFrame 被拒/故障重建路径可能已将 encoder 置 null：跳过本帧，下一轮以新编码器续跑。
                        if (encoder is null)
                        {
                            continue;
                        }

                        if (_adaptivePending)
                        {
                            _adaptivePending = false;
                            var floorKbps = _quality == WinStreamQuality.Smooth ? 1500
                                : _quality == WinStreamQuality.Ultra ? 4000 : 2500;
                            var effectiveKbps = Math.Max(floorKbps, (int)Math.Round(bitrateKbps * _adaptiveBitrateScale));
                            encoder.UpdateBitrate(effectiveKbps);
                            videoSender.SetDynamicFecGroupSize(_adaptiveFecGroupSize);
                        }

                        var encStart = Stopwatch.GetTimestamp();
                        var attemptedInput = !reuseGpu || forceKeyframeRefresh;
                        var isRealContentChange = !skipBlackPatch && (gpuHeld || (frame is not null && !forceKeyframeRefresh));
                        if (isRealContentChange && _quality != WinStreamQuality.Smooth)
                        {
                            if (gpuHeld && capture is not null)
                            {
                                // 异步 DMA 拷贝到既有 staging 纹理（不 Map，几乎 0ms 阻塞），供静止 180ms 后无损补丁读取。
                                capture.QueueStagingSnapshot(gpuTex);
                                lastCpuFrameForPatch = null;
                            }
                            else if (frame is { } cpuSnap)
                            {
                                lastCpuFrameForPatch = cpuSnap;
                            }

                            var chNow = sw.ElapsedMilliseconds;
                            lastContentChangeMs = chNow;
                            patchPending = true;
                            if (chNow - recentDirtyStartMs <= 200)
                            {
                                recentDirtyCount++;
                            }
                            else
                            {
                                recentDirtyStartMs = chNow;
                                recentDirtyCount = 1;
                            }

                            // 只要出现连续动态（180ms 内 >= 2 帧变化：滚动/拖拽/打字/弹窗/视频/游戏），立刻清除无损补丁层露出实时 60fps 硬编视频，
                            // 绝不让旧静态 PNG 盖住动态画面导致“幻灯片卡顿”；仅单帧偶发微动（如光标闪烁/秒表跳动）不触发全清。
                            if (recentDirtyCount >= 2 && patchActiveOnClient)
                            {
                                CancelInFlightPatches();
                                patchActiveOnClient = false;
                                patchResetAll = true;
                                var clearSeq = Interlocked.Increment(ref patchSeq);
                                _logger.LogDebug("WinStream 检测到连续动态，清除无损补丁层露出实时视频：seq={Seq} dirtyInWindow={Count}", clearSeq, recentDirtyCount);
                                _ = SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq });
                            }
                        }

                        EncodedVideoFrame? encoded;
                        if (gpuHeld && capture is not null && encoder.SupportsGpuInput)
                        {
                            encoded = encoder.EncodeGpuTexture(gpuTex, srcW, srcH, gpuDevice, capture.D3DContextForEncoder);
                        }
                        else if (reuseGpu)
                        {
                            encoded = attemptedInput ? encoder.EncodeGpuHeartbeat() : encoder.PollGpuOutput();
                        }
                        else if (frame is { } cpuFrame)
                        {
                            encoded = encoder.EncodeBgra(cpuFrame.BgraBuffer, cpuFrame.Width, cpuFrame.Height, cpuFrame.Stride);
                        }
                        else
                        {
                            encoded = null;
                            attemptedInput = false;
                        }

                        // 归还 Desktop Duplication 帧后才进行任何网络操作；输出不引用采集纹理。
                        if (gpuHeld)
                        {
                            capture?.ReleaseGpuTexture(gpuTex);
                            gpuHeld = false;
                        }

                        if ((reuseGpu || gpuDevice != IntPtr.Zero) && !encoder.SupportsGpuInput && allowGpu)
                        {
                            allowGpu = false;
                            _logger.LogWarning("WinStream GPU 纹理输入失败，重建 CPU 输入编码器");
                            encoder.Dispose();
                            encoder = null;
                            _idrRequested = true;
                            continue;
                        }

                        var encElapsedMs = Stopwatch.GetElapsedTime(encStart).TotalMilliseconds;
                        if (encoded is { AnnexBData.Length: > 0 })
                        {
                            lastOutputMs = sw.ElapsedMilliseconds;
                            if (encoded.Value.IsKeyFrame) _lastKeyframeMs = lastOutputMs;
                            encodedInWindow++;
                            encodeMsAcc += encElapsedMs;
                            _emptyEncodeStreak = 0;
                            if (encoderNotice is null)
                                videoSender.TryEnqueue(encoded.Value, unchecked((uint)lastOutputMs), cursorHidden, bitrateKbps, encoder.IsHevc);
                            else
                                frameAfterNotice = encoded;
                        }
                        else if (attemptedInput)
                        {
                            // 看门狗：编码器连续空输出（静默死区，如 GPU 会话被抢占后 HaveOutput 永不到来）→ 重建自愈。
                            _emptyEncodeStreak++;
                            if (_emptyEncodeStreak >= 60)
                            {
                                _emptyEncodeStreak = 0;
                                _logger.LogWarning("编码器连续 {N} 帧空输出（疑似静默故障），重建编码器自愈（会话 {SessionId}）",
                                    60, _sessionId);
                                if (encoder.SupportsGpuInput) allowGpu = false;
                                encoder.Dispose();
                                encoder = null;
                                _idrRequested = true;
                                await SendControlJsonAsync(new
                                {
                                    t = "notice",
                                    msg = "编码器出现静默故障，已自动恢复（画面即将刷新）",
                                }).ConfigureAwait(false);
                                continue; // 跳过本轮 stats（encoder 已置 null），下一轮以新编码器续跑。
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception frameEx)
                    {
                        // 单帧编码/分片异常绝不杀死整个串流会话：记录日志、重建编码器并请求新关键帧自愈。
                        consecutiveFrameErrors++;
                        _logger.LogWarning(frameEx, "WinStream 单帧编码/发送异常（连续第 {N} 次），正在自动恢复（会话 {SessionId}）",
                            consecutiveFrameErrors, _sessionId);
                        if (consecutiveFrameErrors == 3)
                        {
                            _ = SendControlJsonAsync(new
                            {
                                t = "notice",
                                msg = $"被控端视频编码初始化异常（{frameEx.Message}），正在自动重试…",
                            });
                        }
                        encoder?.Dispose();
                        encoder = null;
                        _idrRequested = true;
                        await Task.Delay(Math.Min(500, 30 * consecutiveFrameErrors), _cts.Token).ConfigureAwait(false);
                        continue;
                    }
                    finally
                    {
                        // GPU 纹理必须在本轮编码后配对释放复制帧（任何继续/异常路径都执行到这里）。
                        if (gpuHeld)
                        {
                            capture?.ReleaseGpuTexture(gpuTex);
                            gpuHeld = false;
                            gpuTex = IntPtr.Zero;
                        }
                    }

                    if (encoderNotice is not null)
                    {
                        await SendControlJsonAsync(encoderNotice).ConfigureAwait(false);
                        if (frameAfterNotice is { } firstFrame)
                            videoSender.TryEnqueue(firstFrame, unchecked((uint)lastOutputMs), cursorHidden, bitrateKbps, encoder.IsHevc);
                    }

                    // 方案 2：静止 150ms 后后台补发 512×256 无损 RGB PNG 脏块（消除 4:2:0 文字彩度发糊，全显卡/Mac 通用）。
                    var idleNowMs = sw.ElapsedMilliseconds;
                    if (patchPending
                        && _quality != WinStreamQuality.Smooth
                        && idleNowMs - lastContentChangeMs >= 150
                        && (patchSendTask is null || patchSendTask.IsCompleted))
                    {
                        CapturedFrame snap = default;
                        var hasSnap = (!usingBrokerCapture && capture is { UsingDxgi: true })
                            ? capture.TryReadStagingSnapshot(out snap)
                            : (lastCpuFrameForPatch is { } c && (snap = c).BgraBuffer.Length > 0);
                        if (hasSnap)
                        {
                            // 拷贝快照给后台压缩任务，避免与下一帧采集缓冲竞争。
                            var snapCopy = new byte[snap.Height * snap.Stride];
                            Buffer.BlockCopy(snap.BgraBuffer, 0, snapCopy, 0, snapCopy.Length);
                            var snapW = snap.Width;
                            var snapH = snap.Height;
                            var snapStride = snap.Stride;
                            var forceAll = patchResetAll;
                            var mySeq = Interlocked.Increment(ref patchSeq);
                            patchPending = false;
                            patchResetAll = false;
                            patchActiveOnClient = true;

                            CancelInFlightPatches();
                            var waveCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            patchSendCts = waveCts;
                            var waveCt = waveCts.Token;

                            patchSendTask = Task.Run(async () =>
                            {
                                try
                                {
                                    var psw = Stopwatch.StartNew();
                                    LosslessPatchBatch batch;
                                    lock (patchEncoderLock)
                                    {
                                        batch = patchEncoder.EncodeChangedBatch(snapCopy, snapW, snapH, snapStride, forceAll);
                                    }
                                    var tiles = batch.Tiles;
                                    var eraseRects = batch.EraseRects;
                                    var encodeMs = psw.ElapsedMilliseconds;
                                    if (tiles.Count > 1)
                                    {
                                        // 小瓦片优先（文字/UI 边缘压缩后仅几 KB，优先锐化；照片/大面积噪声靠后且受单波预算限流）。
                                        tiles.Sort((a, b) => a.PngBytes.Length.CompareTo(b.PngBytes.Length));
                                    }
                                    var sent = 0;
                                    var skippedByBudget = 0;
                                    var sentBytes = 0;
                                    var pacedBytes = 0;
                                    foreach (var tile in tiles)
                                    {
                                        if (waveCt.IsCancellationRequested || Volatile.Read(ref patchSeq) != mySeq || _quality == WinStreamQuality.Smooth)
                                            return;
                                        if (sent > 0 && sentBytes + tile.PngBytes.Length > LosslessPatchEncoder.MaxWaveTotalBytes)
                                        {
                                            skippedByBudget++;
                                            if (!forceAll)
                                                eraseRects.Add(new LosslessPatchRect(tile.X, tile.Y, tile.Width, tile.Height));
                                            continue;
                                        }
                                        await SendControlJsonAsync(new
                                        {
                                            t = "patch",
                                            seq = mySeq,
                                            x = tile.X,
                                            y = tile.Y,
                                            w = tile.Width,
                                            h = tile.Height,
                                            fw = snapW,
                                            fh = snapH,
                                            d = Convert.ToBase64String(tile.PngBytes),
                                        }).ConfigureAwait(false);
                                        sent++;
                                        sentBytes += tile.PngBytes.Length;
                                        pacedBytes += tile.PngBytes.Length;
                                        // 每累计发送 >= 48KB 才轻微让出 2ms（小瓦片连续直发，大幅缩短补丁收敛延迟同时不阻塞控制消息）。
                                        if (sent < tiles.Count && pacedBytes >= 48_000)
                                        {
                                            pacedBytes = 0;
                                            await Task.Delay(2, waveCt).ConfigureAwait(false);
                                        }
                                    }
                                    // 对因超限/预算跳过但内容已变化的脏块，通知前端擦除该区域旧无损缓存，露出实时硬编视频（杜绝局部画面冻住）。
                                    if (eraseRects.Count > 0 && !waveCt.IsCancellationRequested && Volatile.Read(ref patchSeq) == mySeq)
                                    {
                                        await SendControlJsonAsync(new
                                        {
                                            t = "patch_erase",
                                            seq = mySeq,
                                            rects = eraseRects.Select(r => new[] { r.X, r.Y, r.Width, r.Height }).ToArray(),
                                        }).ConfigureAwait(false);
                                    }
                                    if (sent > 0 || eraseRects.Count > 0)
                                    {
                                        _logger.LogInformation("WinStream 无损补丁已发送：seq={Seq} tiles={Tiles} erased={Erased} skipped={Skipped} bytes={Bytes} encMs={Ms} ({W}×{H} full={Full})",
                                            mySeq, sent, eraseRects.Count, skippedByBudget, sentBytes, encodeMs, snapW, snapH, forceAll);
                                    }
                                }
                                catch (OperationCanceledException) { }
                                catch (Exception pex)
                                {
                                    _logger.LogWarning(pex, "WinStream 无损静态补丁发送失败");
                                }
                            });
                        }
                    }

                    var statNowMs = sw.ElapsedMilliseconds;
                    // 每 500ms 轻度轮询被控端剪贴板（零开销 GetClipboardSequenceNumber），有新文本/截图自动回传主控端。
                    if (statNowMs - _lastClipPollMs >= 500 && _controlStream is not null && _inputAllowed)
                    {
                        _lastClipPollMs = statNowMs;
                        var curSeq = WinStreamHostClipboard.GetSequenceNumber();
                        if (curSeq != _lastClipSeq)
                        {
                            _lastClipSeq = curSeq;
                            var (clipText, clipPng) = WinStreamHostClipboard.TryReadClipboard();
                            if (!string.IsNullOrEmpty(clipText))
                            {
                                var dig = "T:" + WinStreamHostClipboard.ComputeDigest(clipText);
                                if (!string.Equals(dig, _lastClipDigest, StringComparison.Ordinal))
                                {
                                    _lastClipDigest = dig;
                                    _ = SendControlJsonAsync(new { t = "clip", s = clipText });
                                }
                            }
                            else if (clipPng is { Length: > 32 })
                            {
                                var dig = "I:" + WinStreamHostClipboard.ComputeDigest(clipPng);
                                if (!string.Equals(dig, _lastClipDigest, StringComparison.Ordinal))
                                {
                                    _lastClipDigest = dig;
                                    _ = SendControlJsonAsync(new { t = "clip_img", d = Convert.ToBase64String(clipPng) });
                                }
                            }
                        }
                    }

                    var statPeriodMs = statNowMs - lastStatsMs;
                    if (statPeriodMs >= 1000)
                    {
                        var videoStats = videoSender.TakeStats();
                        var fps = (int)Math.Round(videoStats.Sent * 1000.0 / statPeriodMs);
                        var kbps = (int)(videoStats.Bytes * 8 / statPeriodMs);
                        var avgEnc = encodedInWindow > 0 ? Math.Round(encodeMsAcc / encodedInWindow, 1) : 0.0;
                        // 遥测不阻塞画面。上一条还未发送完就跳过这一期，不在控制流堆积过时统计。
                        if (statsWriteTask.IsCompleted)
                        {
                            if (statsWriteTask.Exception is { } error)
                                _logger.LogDebug(error, "WinStream 遥测发送失败");
                            statsWriteTask = SendControlJsonAsync(new
                            {
                                t = "stats",
                                fps,
                                kbps,
                                encMs = avgEnc,
                                w = encoder.Width,
                                h = encoder.Height,
                                codec = encoder.IsHevc ? "hevc" : "h264",
                                hw = encoder.IsHardware,
                                enc = encoder.EncoderName,
                                cursorHidden,
                            }).AsTask();
                        }
                        _logger.LogDebug(
                            "WinStream 发送遥测：{Fps}fps {Kbps}kbps encMs={EncMs} {W}x{H} dxgi={Dxgi} gpu={Gpu} captured={Captured} encoded={Encoded} txDrops={Drops} txMs={TxMs:0.0} keys={Keys}",
                            fps, kbps, avgEnc, encoder.Width, encoder.Height, capture?.UsingDxgi ?? false, encoder.SupportsGpuInput,
                            capturedInWindow, encodedInWindow, videoStats.Dropped, videoStats.AverageMs,
                            Interlocked.Exchange(ref _keyboardEventsReceived, 0));

                        capturedInWindow = 0;
                        encodedInWindow = 0;
                        encodeMsAcc = 0;
                        lastStatsMs = statNowMs;
                    }

                    // DXGI AcquireNextFrame 已天然按显示器 VSync 节流：GPU 路径不再叠加 Task.Delay(2~15ms)
                    // 避免撞上 Windows 默认 15.6ms 时钟粒度造成 45→30 FPS 帧间抖动；仅有待补交的末帧或 GDI 路径才短睡。
                    var iterElapsedMs = Stopwatch.GetElapsedTime(iterStart).TotalMilliseconds;
                    if (encoder is { HasPendingGpuSurface: true })
                    {
                        await Task.Delay(1, _cts.Token).ConfigureAwait(false);
                    }
                    else if (capture is not { UsingDxgi: true })
                    {
                        var remaining = (int)(frameIntervalMs - iterElapsedMs);
                        if (remaining > 1)
                        {
                            await Task.Delay(remaining, _cts.Token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WinStream 被控端采集编码循环异常结束（会话 {SessionId}）", _sessionId);
            }
            finally
            {
                CancelInFlightPatches();
                sendLifetime.Cancel();
                try { await videoSendTask.ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "WinStream 视频发送循环关闭失败"); }
                try { await statsWriteTask.ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "WinStream 遥测发送失败"); }
                encoder?.Dispose();
                capture?.Dispose();
                var brokerToDispose = _broker;
                _broker = null;
                if (brokerToDispose is not null)
                {
                    try { brokerToDispose.StopCapture(); } catch { }
                    if (virtualDisplayRequested)
                    {
                        // 先等待 150ms 确保上面刚释放的 D3D11/DXGI 表面完全脱离 dxgkrnl，再安全休眠虚拟屏，避免 LSM 锁死。
                        try { Thread.Sleep(150); } catch { }
                        try { brokerToDispose.DeactivateVirtualDisplay(); } catch { }
                    }
                    try { brokerToDispose.ReleaseAllInputs(); } catch { }
                    brokerToDispose.Dispose();
                }
                _injector.ReleaseAllInputs();
                ReleaseDisplayAwakeHold();
                _onHostNotice?.Invoke("Windows 高速画面会话已结束");
            }
        }

        /// <summary>
        /// 发送控制消息：已接入可靠控制流时写控制流（有序、去重、重传，单次即达）；未接入时退回单发 UDP 数据报
        /// （兼容旧版控制端，不再做会重复触发按键的三发冗余）。写控制流带 2 秒超时，绝不阻塞采集循环。
        /// </summary>
        private async ValueTask SendRawControlDatagramAsync(object payload)
        {
            if (_disposed) return;
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            var buf = new byte[1 + json.Length];
            buf[0] = (byte)P2pPacketType.MediaControl;
            json.CopyTo(buf.AsSpan(1));
            try { await _sendRawAsync(buf, _cts.Token).ConfigureAwait(false); }
            catch { }
        }

        private async ValueTask SendControlJsonAsync(object payload)
        {
            if (_disposed) return;
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            var stream = _controlStream;
            if (stream is not null)
            {
                try
                {
                    using var wcts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    wcts.CancelAfter(TimeSpan.FromSeconds(2));
                    await _controlWriteLock.WaitAsync(wcts.Token).ConfigureAwait(false);
                    try
                    {
                        var frame = new byte[json.Length + 1];
                        json.CopyTo(frame, 0);
                        frame[^1] = (byte)'\n';
                        await stream.WriteAsync(frame, wcts.Token).ConfigureAwait(false);
                    }
                    finally { _controlWriteLock.Release(); }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
                {
                    _logger?.LogDebug(ex, "WinStream 控制流写入失败（会话 {SessionId}）", _sessionId);
                }
                return;
            }

            var buf = new byte[1 + json.Length];
            buf[0] = (byte)P2pPacketType.MediaControl;
            json.CopyTo(buf.AsSpan(1));
            try { await _sendRawAsync(buf, _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
                _logger?.LogDebug(ex, "WinStream 控制数据报发送失败（会话 {SessionId}）", _sessionId);
            }
        }

        /// <summary>
        /// 编码目标尺寸（对标 Mac 高清的 computeCaptureDimensions）：
        /// 先按画质档上限从源尺寸等比缩放；再按客户端视口上限决定是否缩编——
        /// 视口上限放宽 1.05 倍，且仅当窗口相对目标尺寸明显偏小（ratio &lt; 0.88）时才缩编；
        /// Ultra（超清原画）永不按视口缩编，始终保持源像素锐度。此前「取较小者」会把 2558×1288 源屏
        /// 在常见窗口高度下压到 2280×1148，观感发糊。
        /// </summary>
        internal static (int W, int H) ComputeTargetSize(
            int srcW, int srcH, int maxW, int maxH, int clientMaxW, int clientMaxH, bool keepNative)
        {
            int w, h;
            if (srcW <= maxW && srcH <= maxH)
            {
                w = Math.Max(64, srcW & ~1);
                h = Math.Max(64, srcH & ~1);
            }
            else
            {
                var scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
                w = Math.Max(64, ((int)Math.Round(srcW * scale)) & ~1);
                h = Math.Max(64, ((int)Math.Round(srcH * scale)) & ~1);
            }

            if (!keepNative && clientMaxW >= 960 && clientMaxH >= 540)
            {
                var capW = clientMaxW * 1.05;
                var capH = clientMaxH * 1.05;
                var vpRatio = Math.Min(1.0, Math.Min(capW / Math.Max(1, w), capH / Math.Max(1, h)));
                if (vpRatio < 0.88)
                {
                    w = Math.Max(320, (int)Math.Round(w * vpRatio) & ~1);
                    h = Math.Max(240, (int)Math.Round(h * vpRatio) & ~1);
                }
            }

            return (w, h);
        }

        private static bool IsOlderSeq(ushort incoming, ushort current)
            => (short)(incoming - current) < 0;

        /// <summary>
        /// 唤醒处于熄屏/节能休眠状态的被控端显示器，并在会话期间持续保持屏幕常亮（结束后恢复系统节能策略）。
        /// 同时发送 <c>SC_MONITORPOWER(-1)</c> 与净位移为 0 的 +1/-1 像素鼠标微动（Windows 11 忽略 0 位移事件），
        /// 解决 RDP 断开解锁或主机息屏后 DXGI 0 帧停滞与 DWM 暂停合成的问题。
        /// </summary>
        private void WakeDisplayForRemoteSession()
        {
            try
            {
                const uint EsContinuous = 0x80000000;
                const uint EsSystemRequired = 0x00000001;
                const uint EsDisplayRequired = 0x00000002;
                const uint WmSyscommand = 0x0112;
                const uint ScMonitorPower = 0xF170;
                const uint SmtoAbortIfHung = 0x0002;
                const uint MouseEventfMove = 0x0001;
                SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
                SendMessageTimeoutW(new IntPtr(0xFFFF) /* HWND_BROADCAST */, WmSyscommand,
                    new IntPtr(ScMonitorPower), new IntPtr(-1), SmtoAbortIfHung, 150, out _);
                mouse_event(MouseEventfMove, 1, 0, 0, UIntPtr.Zero);
                mouse_event(MouseEventfMove, -1, 0, 0, UIntPtr.Zero);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "尝试唤醒被控端显示器失败（可忽略）");
            }
        }

        private static void ReleaseDisplayAwakeHold()
        {
            try
            {
                const uint EsContinuous = 0x80000000;
                SetThreadExecutionState(EsContinuous);
            }
            catch { }
        }

        /// <summary>
        /// 精确判定桌面暂时无法采集的真实 Windows 会话原因，避免把「已断开的 RDP 会话」误报成「锁屏」。
        /// </summary>
        private static (string Code, string Message) DiagnoseCaptureBlockedState()
        {
            if (IsCurrentWtsSessionDisconnected())
            {
                return (
                    "rdp_disconnected",
                    "被控端上次 RDP 断开后已回到锁屏，且尚未安装锁屏支持服务；在被控端「设置 → P2P 直连」启用「锁屏与系统弹窗支持服务」即可直接看锁屏输密码解锁（当前也可点右侧「以标准 RDP 打开」）");
            }

            if (IsInputDesktopInaccessible())
            {
                return (
                    "locked_or_uac",
                    "被控端当前处于 Windows 锁屏或管理员弹窗，且尚未安装锁屏支持服务；在被控端「设置 → P2P 直连」启用「锁屏与系统弹窗支持服务」后即可直接解锁操作");
            }

            return (
                "display_sleep",
                "被控端显示器可能处于息屏休眠或无图形输出，已尝试自动唤醒；唤醒后将自动恢复画面，也可点击右侧「以标准 RDP 打开」");
        }

        private static bool IsCurrentWtsSessionDisconnected()
        {
            const int WtsCurrentSession = -1;
            const int WtsConnectState = 8;
            const int WtsDisconnected = 4;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (WTSQuerySessionInformationW(IntPtr.Zero, WtsCurrentSession, WtsConnectState, out buffer, out var bytes)
                    && buffer != IntPtr.Zero && bytes >= 4)
                {
                    return System.Runtime.InteropServices.Marshal.ReadInt32(buffer) == WtsDisconnected;
                }
            }
            catch { }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
            return false;
        }

        private static bool IsInputDesktopInaccessible()
        {
            const uint DesktopReadObjects = 0x0001;
            try
            {
                var hDesk = OpenInputDesktop(0, false, DesktopReadObjects);
                if (hDesk == IntPtr.Zero) return true;
                CloseDesktop(hDesk);
                return false;
            }
            catch
            {
                return false;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint esFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutW(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

        [System.Runtime.InteropServices.DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQuerySessionInformationW(
            IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

        [System.Runtime.InteropServices.DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
            _disposed = true;
            _cts.Cancel();
            try { await _captureTask.ConfigureAwait(false); } catch { }
            if (_controlReadLoop is not null)
            {
                try { await _controlReadLoop.ConfigureAwait(false); } catch { }
            }
            var stream = Interlocked.Exchange(ref _controlStream, null);
            if (stream is not null)
            {
                try { stream.Dispose(); } catch { }
            }
            _fileReceiver.Dispose();
            _injector.ReleaseAllInputs();
            _cts.Dispose();
        }
    }
}
