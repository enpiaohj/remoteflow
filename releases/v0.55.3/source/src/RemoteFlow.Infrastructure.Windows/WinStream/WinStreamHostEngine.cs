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
        Action<Action<Stream>>? subscribeControlStreams = null,
        Action<Action<Stream>>? subscribeFileStreams = null)
    {
        return new ActiveHostSession(
            sessionId,
            sendRawDatagramAsync,
            subscribeRawDatagrams,
            onHostNotice,
            subscribeControlStreams,
            subscribeFileStreams,
            loggerFactory.CreateLogger<WinStreamHostSessionFactory>());
    }

    // 暂缓回执与采集循环在不同线程上，截止时间和检查必须使用同一单调时钟。
    internal sealed class DisplayRetry(Func<long> ticks)
    {
        private long _due;
        public bool IsDue => ticks() >= Volatile.Read(ref _due);
        public void Defer() => Volatile.Write(ref _due, ticks() + 2000);
        public void Reset() => Volatile.Write(ref _due, 0);
    }

    // 锁屏时只能调整视频，不能切换桌面拓扑。比例接近时铺满，差异较大时等比缩放以保留完整画面。
    internal static (int W, int H) SecureVideoSize(int srcW, int srcH, int targetW, int targetH)
    {
        var (w, h) = WinStreamVirtualDisplayManager.NormalizeTargetResolution(targetW, targetH);
        if (srcW <= 0 || srcH <= 0) return (w, h);
        var sx = (double)w / srcW;
        var sy = (double)h / srcH;
        if (Math.Max(sx, sy) <= Math.Min(sx, sy) * 1.08)
            return (w, h);
        var scale = Math.Min(sx, sy);
        return (Math.Max(64, (int)Math.Round(srcW * scale) & ~1),
                Math.Max(64, (int)Math.Round(srcH * scale) & ~1));
    }

    private sealed class ActiveHostSession : IAsyncDisposable
    {
        private readonly Guid _sessionId;
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _sendRawAsync;
        private readonly Action<string>? _onHostNotice;
        private readonly ILogger _logger;
        private readonly Win32InputInjector _injector = new();
        private readonly WasapiVirtualMicSink _virtualMic;
        private readonly WinStreamHostFileReceiver _fileReceiver = new();
        private readonly RemoteFlow.Core.Sessions.ClipboardFileBatchReceiver _clipFileReceiver =
            new(WinStreamHostClipboard.ResolveClipboardStagingRoot());
        private readonly SemaphoreSlim _clipFileSendGate = new(1, 1);
        private CancellationTokenSource? _clipFileSendCts;
        private volatile WinStreamBrokerClient? _broker;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _captureTask;
        private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
        private readonly SemaphoreSlim _fileWriteLock = new(1, 1);
        private Stream? _controlStream;
        private Stream? _fileStream;
        private Task? _controlReadLoop;
        private Task? _fileReadLoop;
        private volatile bool _inputAllowed = true;
        private int _disposedFlag;

        private volatile WinStreamQuality _quality = WinStreamQuality.Balanced;
        private volatile int _requestedDisplay;
        private volatile bool _displaySelectionDirty;
        private volatile bool _qualityChanged;
        private volatile bool _idrRequested = true;
        private volatile int _clientMaxWidth;   // 客户端视口上限（物理像素，0 = 不限制）。
        private volatile int _clientMaxHeight;
        private volatile int _clientViewportWidth;  // 客户端真实物理视口（供虚拟显示器与物理屏 1:1 分辨率自适应，不影响物理屏 1:1 缩放）。
        private volatile int _clientViewportHeight;
        private volatile int _clientScalePercent;   // 客户端期望的远程系统缩放比例（0 = 未指定，100..200 = 同步 DPI 缩放）。
        private volatile bool _adaptResolution;
        private volatile bool _adaptResolutionDirty;
        private volatile bool _displayScaleOnly;
        private int _brokerDisplayChangedSignal;
        private bool _physicalDisplayAdapted;
        private bool _dpiScaleAdapted;
        private bool _virtualDisplayActivatedForAdapt;
        private long _lastAdaptApplyMs;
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
        private readonly Dictionary<string, int> _encoderFaultCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _excludedHardwareEncoders = new(StringComparer.OrdinalIgnoreCase);
        private int _ackWidth;
        private int _ackHeight;
        private bool _ackIsHardware;
        private string _ackCodec = "h264";
        private string _ackEncoderName = "Media Foundation";
        private int _ackDisplayCount = 1;
        private int _ackActiveDisplay;
        private long _keyboardEventsReceived;
        private long _lastInputActivityMs;
        // 键盘 / 文本 / 滚轮 / 按键边沿时刻（不含纯鼠标移动）：供 DXGI 停滞看门狗判定“确有内容变化却无帧”，
        // 避免纯移动光标在静屏上被误判为采集停滞而反复激活虚拟屏、回退 GDI 并改变画面尺寸。
        private long _lastContentInputMs;
        private volatile bool _lastDispatchScaleOnly;
        private long _displayDispatchSeq;
        private long _lastDispatchedSeq;
        private volatile bool _secureDesktopNoticeSent;
        private readonly DisplayRetry _displayRetry = new(() => Environment.TickCount64);
        private long _lastDisplayDeferredLogMs = -30000;
        private double _adaptiveBitrateScale = 1.0;
        private int _adaptiveFecGroupSize = 8;
        private int _adaptiveFpsCap = 144;
        private volatile int _requestedFps;
        private volatile bool _singleLayerHighRefresh;
        private int _goodNetStreak;
        private volatile bool _adaptivePending;
        private volatile bool _lastReportedIsLan = true;
        private volatile WinStreamVideoSender? _activeVideoSender;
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
            Action<Action<Stream>>? subscribeFileStreams,
            ILogger logger)
        {
            _sessionId = sessionId;
            _sendRawAsync = sendRawAsync;
            _onHostNotice = onHostNotice;
            _logger = logger;
            _virtualMic = new WasapiVirtualMicSink(logger);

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
            subscribeFileStreams?.Invoke(AttachFileStream);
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

        private void AttachFileStream(Stream stream)
        {
            if (_disposed) { try { stream.Dispose(); } catch { } return; }
            var previous = Interlocked.Exchange(ref _fileStream, stream);
            if (previous is not null && !ReferenceEquals(previous, stream))
            {
                try { previous.Dispose(); } catch { }
            }
            _logger.LogInformation("WinStream 控制端已接入独立二进制文件流（会话 {SessionId}）", _sessionId);
            _fileReadLoop = Task.Run(() => FileStreamReadLoopAsync(stream));
        }

        private async Task FileStreamReadLoopAsync(Stream stream)
        {
            try
            {
                while (!_cts.IsCancellationRequested && !_disposed)
                {
                    var frame = await RemoteFlow.Core.Sessions.ClipboardFileStreamCodec.ReadFrameAsync(stream, _cts.Token).ConfigureAwait(false);
                    if (frame is null) break;
                    var (frameType, payload) = frame.Value;
                    if (frameType == RemoteFlow.Core.Sessions.ClipboardFileStreamCodec.FrameRawChunk)
                    {
                        if (_inputAllowed && RemoteFlow.Core.Sessions.ClipboardFileStreamCodec.TryParseRawChunkPayload(payload, out var fileId, out var data))
                            _clipFileReceiver.AppendRawChunk(fileId, data);
                    }
                    else if (frameType == RemoteFlow.Core.Sessions.ClipboardFileStreamCodec.FrameJson && payload.Length > 0)
                    {
                        HandleMediaControlJson(payload);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WinStream 独立文件流读取结束（会话 {SessionId}）", _sessionId);
            }
            finally
            {
                Interlocked.CompareExchange(ref _fileStream, null, stream);
            }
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
                    int readOffset = 0;
                    while (readOffset < len)
                    {
                        int nl = Array.IndexOf(arr, (byte)'\n', readOffset, len - readOffset);
                        if (nl < 0) break;
                        int lineLen = nl - readOffset;
                        if (lineLen > 0)
                            HandleMediaControlJson(arr.AsMemory(readOffset, lineLen));
                        readOffset = nl + 1;
                    }
                    if (readOffset > 0)
                    {
                        int remain = len - readOffset;
                        if (remain > 0) Buffer.BlockCopy(arr, readOffset, arr, 0, remain);
                        ms.SetLength(remain);
                    }
                    if (ms.Length > 4 * 1024 * 1024) ms.SetLength(0); // 防御性：异常超长弃行。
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
                if (mouse.HasButtons || mouse.HasWheel)
                    Volatile.Write(ref _lastContentInputMs, Environment.TickCount64);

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

            if (packetType == (byte)P2pPacketType.MediaMicAudioChunk)
            {
                _virtualMic.EnqueueAdpcmPacket(datagram.Span);
                return;
            }

            if (packetType == (byte)P2pPacketType.MediaControl && datagram.Length > 1)
            {
                HandleMediaControlJson(datagram[1..]);
            }
        }

        private void HandleMediaControlJson(ReadOnlyMemory<byte> utf8Json)
        {
            try
            {
                using var doc = JsonDocument.Parse(utf8Json);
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
                        if (root.TryGetProperty("scale", out var helloScaleProp) && helloScaleProp.TryGetDouble(out var helloScale)
                            && helloScale >= 0.75 && helloScale <= 3.0)
                        {
                            _clientScalePercent = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent((int)Math.Round(helloScale * 100));
                        }
                        if (root.TryGetProperty("fps", out var fpsProp) && fpsProp.TryGetInt32(out var fpsVal))
                        {
                            var normFps = WinStreamProtocol.NormalizeRefreshRate(fpsVal);
                            if (normFps != _requestedFps)
                            {
                                _requestedFps = normFps;
                                _qualityChanged = true;
                            }
                        }
                        if (root.TryGetProperty("trueColor", out var tcProp) && tcProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            var nextTc = tcProp.GetBoolean();
                            if (nextTc != _singleLayerHighRefresh)
                            {
                                _singleLayerHighRefresh = nextTc;
                                _qualityChanged = true;
                            }
                        }
                        if (root.TryGetProperty("adaptRes", out var arProp) && arProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            var nextAr = arProp.GetBoolean();
                            if (nextAr != _adaptResolution)
                            {
                                _adaptResolution = nextAr;
                                _adaptResolutionDirty = true;
                            }
                        }
                        if (!_adaptResolution && _clientScalePercent >= 100)
                        {
                            _displayScaleOnly = true;
                            _adaptResolutionDirty = true;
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
                            var prevScalePct = _clientScalePercent;
                            _clientViewportWidth = vpNewW;
                            _clientViewportHeight = vpNewH;
                            if (root.TryGetProperty("scale", out var vpScaleProp) && vpScaleProp.TryGetDouble(out var vpScale)
                                && vpScale >= 0.75 && vpScale <= 3.0)
                            {
                                _clientScalePercent = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent((int)Math.Round(vpScale * 100));
                            }
                            var wasAdapting = _adaptResolution;
                            if (root.TryGetProperty("adaptRes", out var vpArProp) && vpArProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                _adaptResolution = vpArProp.GetBoolean();
                            // 客户端已经防抖；逐次小幅变化也要保留最后一次目标，由采集循环统一节流。
                            var viewportChanged = vpNewW != prevW || vpNewH != prevH || _clientScalePercent != prevScalePct;
                            if (wasAdapting != _adaptResolution || (_adaptResolution && viewportChanged))
                            {
                                _virtualDisplayResizePending = _adaptResolution;
                                _displayRetry.Reset();
                                _adaptResolutionDirty = true;
                            }
                        }
                        break;

                    case "adapt_res":
                        if (root.TryGetProperty("on", out var adaptOnProp) && adaptOnProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            var nextOn = adaptOnProp.GetBoolean();
                            var scaleOnly = root.TryGetProperty("scaleOnly", out var soProp) && soProp.ValueKind == JsonValueKind.True;
                            if (root.TryGetProperty("w", out var awProp) && awProp.TryGetInt32(out var aw)
                                && root.TryGetProperty("h", out var ahProp) && ahProp.TryGetInt32(out var ah)
                                && aw >= 800 && ah >= 480)
                            {
                                _clientViewportWidth = aw;
                                _clientViewportHeight = ah;
                            }
                            else if (scaleOnly)
                            {
                                // 保持远程默认分辨率，仅调整系统 DPI 缩放
                            }
                            double asc = 0;
                            var hasScaleProp = root.TryGetProperty("scale", out var asProp) && asProp.TryGetDouble(out asc);
                            if (hasScaleProp && asc >= 0.75 && asc <= 3.0)
                            {
                                _clientScalePercent = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent((int)Math.Round(asc * 100));
                            }
                            else if (!nextOn || (scaleOnly && (!hasScaleProp || asc <= 0)))
                            {
                                _clientScalePercent = 0;
                            }
                            _displayScaleOnly = scaleOnly && nextOn;
                            if (!scaleOnly)
                                _adaptResolution = nextOn;
                            _displayRetry.Reset();
                            _adaptResolutionDirty = true;
                            _virtualDisplayResizePending = !scaleOnly && nextOn;
                            _qualityChanged = true;
                            _logger.LogInformation("WinStream 更新显示设置：adapt={Enabled} scaleOnly={ScaleOnly} target={W}×{H} scale={Scale}%（会话 {SessionId}）",
                                _adaptResolution, _displayScaleOnly, _clientViewportWidth, _clientViewportHeight, _clientScalePercent, _sessionId);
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

                    case "fps":
                        if (root.TryGetProperty("v", out var fpsSetProp) && fpsSetProp.TryGetInt32(out var fpsSetVal))
                        {
                            var nextFps = WinStreamProtocol.NormalizeRefreshRate(fpsSetVal);
                            if (nextFps != _requestedFps)
                            {
                                _requestedFps = nextFps;
                                _adaptiveFpsCap = Math.Max(60, nextFps == 0 ? 144 : nextFps);
                                _qualityChanged = true;
                                _idrRequested = true;
                                _logger.LogInformation("WinStream 切换刷新率目标：{Fps} FPS（0=自动，会话 {SessionId}）",
                                    nextFps, _sessionId);
                            }
                        }
                        break;

                    case "truecolor":
                        if (root.TryGetProperty("on", out var tcSetProp) && tcSetProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            var nextTc = tcSetProp.GetBoolean();
                            if (nextTc != _singleLayerHighRefresh)
                            {
                                _singleLayerHighRefresh = nextTc;
                                _qualityChanged = true;
                                _idrRequested = true;
                                _logger.LogInformation("WinStream 切换单层高刷真彩模式：{Enabled}（会话 {SessionId}）",
                                    nextTc, _sessionId);
                            }
                        }
                        break;

                    case "display":
                        if (root.TryGetProperty("idx", out var idxProp) && idxProp.TryGetInt32(out var idx))
                        {
                            var nextDisplay = Math.Max(0, idx);
                            if (nextDisplay != _requestedDisplay)
                            {
                                _requestedDisplay = nextDisplay;
                                _displaySelectionDirty = true;
                            }
                            _qualityChanged = true;
                            _idrRequested = true;
                        }
                        break;

                    case "nack":
                    {
                        // 毫秒级选择性 NACK：从 12 帧分片环形缓存直接重传 1~8 个丢失 UDP 分片，绕过整帧 IDR 尖峰。
                        if (_activeVideoSender is { } nackSender
                            && root.TryGetProperty("f", out var fProp) && fProp.TryGetUInt32(out var nackFrameId)
                            && root.TryGetProperty("c", out var cProp) && cProp.ValueKind == JsonValueKind.Array)
                        {
                            var indices = new List<int>(8);
                            foreach (var item in cProp.EnumerateArray())
                            {
                                if (item.TryGetInt32(out var ci) && ci >= 0) indices.Add(ci);
                                if (indices.Count >= 8) break;
                            }
                            if (indices.Count > 0)
                                _ = nackSender.TryResendMissingChunksAsync(nackFrameId, indices, _cts.Token);
                        }
                        break;
                    }

                    case "net_fb":
                    {
                        var loss = root.TryGetProperty("loss", out var lp) && lp.TryGetDouble(out var lv) ? lv : 0.0;
                        var jitter = root.TryGetProperty("jitter", out var jp) && jp.TryGetInt32(out var jv) ? jv : 0;
                        var isLan = root.TryGetProperty("lan", out var lanP) && lanP.ValueKind == JsonValueKind.True;
                        _lastReportedIsLan = isLan;

                        // 动态 FEC 组大小：零丢包内网省 12.5% 带宽，弱网自动拉高至 25%~33% 抗突发丢包。
                        var nextFec = loss >= 0.05 ? 3
                            : loss >= 0.02 ? 4
                            : (loss < 0.003 && isLan) ? 0
                            : 8;

                        // GCC 风格 AIMD 平滑码率缩放 + 非超清档位动态帧率（超清 Ultra 绝不降帧率、保底 10 Mbps 维持极致锐度）。
                        var isUltra = _quality == WinStreamQuality.Ultra;
                        var ceilingFps = _requestedFps > 0 ? _requestedFps : 144;
                        var minScale = isUltra ? 0.40 : 0.22;
                        var scale = _adaptiveBitrateScale;
                        var nextFps = _adaptiveFpsCap;
                        if (loss >= 0.04 || jitter >= 45)
                        {
                            _goodNetStreak = 0;
                            scale = Math.Max(minScale, scale * 0.80);
                            if (!isUltra)
                                nextFps = nextFps > 90 ? 90 : nextFps > 60 ? 60 : nextFps > 45 ? 45 : 30;
                        }
                        else if (loss >= 0.015 || jitter >= 25)
                        {
                            _goodNetStreak = 0;
                            scale = Math.Max(minScale, scale * 0.90);
                            if (!isUltra && _quality == WinStreamQuality.Smooth && nextFps > 45)
                                nextFps = 45;
                        }
                        else if (loss < 0.005 && jitter < 12)
                        {
                            _goodNetStreak++;
                            if (_goodNetStreak >= 2)
                            {
                                _goodNetStreak = 0;
                                scale = Math.Min(1.0, scale * 1.12 + 0.03);
                                if (nextFps < ceilingFps)
                                    nextFps = nextFps < 45 ? 45 : nextFps < 60 ? 60 : nextFps < 90 ? Math.Min(90, ceilingFps) : nextFps < 120 ? Math.Min(120, ceilingFps) : ceilingFps;
                            }
                        }
                        if (isUltra) nextFps = ceilingFps;

                        if (nextFec != _adaptiveFecGroupSize || nextFps != _adaptiveFpsCap || Math.Abs(scale - _adaptiveBitrateScale) >= 0.03)
                        {
                            _adaptiveFecGroupSize = nextFec;
                            _adaptiveFpsCap = nextFps;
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
                            if (_broker is { IsConnected: true } b)
                            {
                                b.WriteClipboardText(clipText);
                            }
                            else if (WinStreamHostClipboard.TryWriteText(clipText, out var newSeq))
                            {
                                _lastClipSeq = newSeq;
                            }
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
                                    if (_broker is { IsConnected: true } b)
                                    {
                                        b.WriteClipboardImagePng(png);
                                    }
                                    else if (WinStreamHostClipboard.TryWriteImagePng(png, out var newSeq))
                                    {
                                        _lastClipSeq = newSeq;
                                    }
                                }
                            }
                            catch { }
                        }
                        break;
                    }

                    case "clip_file_begin":
                    {
                        if (!_inputAllowed) break;
                        if (root.TryGetProperty("batch", out var cfb) && root.TryGetProperty("id", out var cfi)
                            && root.TryGetProperty("name", out var cfn) && root.TryGetProperty("size", out var cfs)
                            && root.TryGetProperty("count", out var cfc))
                        {
                            _clipFileReceiver.Begin(cfb.GetString() ?? "", cfi.GetString() ?? "", cfn.GetString() ?? "", cfs.GetInt64(), cfc.GetInt32());
                        }
                        break;
                    }

                    case "clip_file_chunk":
                    {
                        if (!_inputAllowed) break;
                        if (root.TryGetProperty("id", out var cfci) && root.TryGetProperty("d", out var cfcd))
                        {
                            _clipFileReceiver.AppendChunk(cfci.GetString() ?? "", cfcd.GetString() ?? "");
                        }
                        break;
                    }

                    case "clip_file_end":
                    {
                        if (!_inputAllowed) break;
                        if (root.TryGetProperty("id", out var cfei))
                        {
                            var bid = root.TryGetProperty("batch", out var cfeb) ? (cfeb.GetString() ?? "") : "";
                            var completed = _clipFileReceiver.End(bid, cfei.GetString() ?? "");
                            if (completed is { Count: > 0 })
                            {
                                _lastClipDigest = WinStreamHostClipboard.ComputeFilesDigest(completed);
                                _logger.LogInformation("WinStream 收到主控端剪贴板文件：{Count} 个，写入远端剪贴板（会话 {SessionId}）", completed.Count, _sessionId);
                                var interactiveDesktop = !IsCurrentWtsSessionDisconnected() && !IsInputDesktopInaccessible();
                                var wroteDirect = interactiveDesktop && WinStreamHostClipboard.TryWriteFileDropList(completed, out _lastClipSeq);
                                if (!wroteDirect && _broker is { IsConnected: true } b)
                                {
                                    b.WriteClipboardFiles(completed);
                                }
                            }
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
                            Volatile.Write(ref _lastContentInputMs, Environment.TickCount64);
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
                                Volatile.Write(ref _lastContentInputMs, Environment.TickCount64);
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

                    case "mic":
                        if (root.TryGetProperty("on", out var micOnProp) && micOnProp.ValueKind == JsonValueKind.True)
                        {
                            var (micOk, micDev, micMsg) = _virtualMic.Start();
                            var canInstall = !micOk && WasapiVirtualMicSink.FindInstalledVirtualMicName() is null;
                            _ = SendControlJsonAsync(new
                            {
                                t = "mic_status",
                                ready = micOk,
                                canInstall,
                                device = micDev,
                                msg = micMsg,
                            });
                        }
                        else
                        {
                            _virtualMic.Stop();
                        }
                        break;

                    case "mic_install":
                        _ = Task.Run(async () =>
                        {
                            var (ok, devName, msg) = await WasapiVirtualMicSink.InstallVbCableDriverAsync(_logger).ConfigureAwait(false);
                            if (!_disposed)
                            {
                                await SendControlJsonAsync(new
                                {
                                    t = "mic_install_done",
                                    ok,
                                    device = devName,
                                    msg,
                                }).ConfigureAwait(false);
                            }
                        });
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
            void WireBrokerClipboard(WinStreamBrokerClient? client)
            {
                if (client is null) return;
                client.ClipboardTextReceived += clipText =>
                {
                    if (!_inputAllowed || _controlStream is null || string.IsNullOrEmpty(clipText)) return;
                    var dig = "T:" + WinStreamHostClipboard.ComputeDigest(clipText);
                    if (string.Equals(dig, _lastClipDigest, StringComparison.Ordinal)) return;
                    _lastClipDigest = dig;
                    _ = SendControlJsonAsync(new { t = "clip", s = clipText });
                };
                client.ClipboardImageReceived += clipPng =>
                {
                    if (!_inputAllowed || _controlStream is null || clipPng.Length <= 32) return;
                    var dig = "I:" + WinStreamHostClipboard.ComputeDigest(clipPng);
                    if (string.Equals(dig, _lastClipDigest, StringComparison.Ordinal)) return;
                    _lastClipDigest = dig;
                    _ = SendControlJsonAsync(new { t = "clip_img", d = Convert.ToBase64String(clipPng) });
                };
                client.ClipboardFilesReceived += clipFiles =>
                {
                    if (!_inputAllowed || _controlStream is null || clipFiles.Count == 0) return;
                    var dig = WinStreamHostClipboard.ComputeFilesDigest(clipFiles);
                    if (string.Equals(dig, _lastClipDigest, StringComparison.Ordinal)) return;
                    _lastClipDigest = dig;
                    StartClipboardFileSend(clipFiles, dig);
                };
                client.DisplaySettingsCapabilityChanged += supported =>
                {
                    if (_disposed || !supported) return;
                    // 特权服务能力探测完成（异步晚于 hello / vp）：若已请求适配分辨率或缩放，立即重新排队走新版控制台协议。
                    if (_adaptResolution || _displayScaleOnly || _adaptResolutionDirty)
                    {
                        _displayRetry.Reset();
                        _adaptResolutionDirty = true;
                    }
                };
                client.DisplaySettingsApplied += (ok, changed, summary) =>
                {
                    if (_disposed) return;
                    if (!ok)
                    {
                        // Worker 因安全桌面/暂不可达而暂缓时不能直接丢弃：每次暂缓都必须保持 _adaptResolutionDirty=true，
                        // 并用 _displayRetry 控制 2 秒重试间隔（绝不可用时间窗跳过重设脏标记，否则第 1 次重试后重试链永久死亡）。
                        var isTransientDeferral = !string.IsNullOrEmpty(summary)
                            && (summary.Contains("安全桌面", StringComparison.Ordinal) || summary.Contains("暂缓", StringComparison.Ordinal));
                        if (isTransientDeferral)
                        {
                            var deferredNow = Environment.TickCount64;
                            // 仅当期间未下发更新的显示命令时才回填 scaleOnly，避免过期回复覆盖用户新切换的分辨率适配。
                            if (_lastDispatchScaleOnly
                                && Volatile.Read(ref _displayDispatchSeq) == Volatile.Read(ref _lastDispatchedSeq))
                            {
                                _displayScaleOnly = true;
                            }
                            _displayRetry.Defer();
                            _adaptResolutionDirty = true;
                            _virtualDisplayResizePending = true;
                            if (!_secureDesktopNoticeSent && deferredNow - Volatile.Read(ref _lastDisplayDeferredLogMs) >= 4000)
                            {
                                _secureDesktopNoticeSent = true;
                                Volatile.Write(ref _lastDisplayDeferredLogMs, deferredNow);
                                _logger.LogInformation("WinStream 显示设置被暂缓（{Summary}），已排队在桌面可用后自动重试（会话 {SessionId}）", summary, _sessionId);
                                _ = SendControlJsonAsync(new { t = "notice", msg = summary });
                            }
                            return;
                        }
                        _secureDesktopNoticeSent = false;
                        _lastDispatchScaleOnly = false;
                        if (!string.IsNullOrWhiteSpace(summary))
                        {
                            _ = SendControlJsonAsync(new { t = "notice", msg = summary });
                        }
                        return;
                    }
                    _displayRetry.Reset();
                    _lastDispatchScaleOnly = false;
                    if (changed)
                    {
                        Interlocked.Exchange(ref _brokerDisplayChangedSignal, 1);
                        _qualityChanged = true;
                        _idrRequested = true;
                    }
                    if (!string.IsNullOrWhiteSpace(summary))
                    {
                        _ = SendControlJsonAsync(new { t = "notice", msg = summary });
                    }
                };
            }

            _broker = WinStreamBrokerClient.TryConnect(_logger, timeoutMs: 150);
            WireBrokerClipboard(_broker);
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
            _activeVideoSender = videoSender;
            var videoSendTask = Task.Run(() => videoSender.RunAsync(sendLifetime.Token));
            var statsWriteTask = Task.CompletedTask;
            var sw = Stopwatch.StartNew();
            var lastVirtualDisplayAttemptW = 0;
            var lastVirtualDisplayAttemptH = 0;
            var lastVirtualDisplayAttemptHz = 0;
            var cachedMonitorHz = 60;
            var lastMonitorHzCheckMs = -5000L;
            var nextCaptureDueTicks = 0L;
            var timerBoosted = false;
            try { timerBoosted = timeBeginPeriod(1) == 0; } catch { }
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
            var patchContinuationWaves = 0;
            long patchBackoffUntilMs = 0;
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
                    var loopNowMs = sw.ElapsedMilliseconds;
                    if (loopNowMs - lastMonitorHzCheckMs >= 1000)
                    {
                        lastMonitorHzCheckMs = loopNowMs;
                        cachedMonitorHz = QueryMonitorRefreshHz(capture?.ActiveMonitor.DeviceName);
                    }
                    var monitorHz = cachedMonitorHz;
                    var singleLayer = _singleLayerHighRefresh;
                    var (profileMaxW, profileMaxH, profileFps, bitrateKbps) = WinStreamProtocol.ComputeEffectiveProfile(
                        _quality, _requestedFps, monitorHz, singleLayer);
                    // 超清 Ultra 锁定目标高刷帧率；流畅/均衡档在拥塞时动态步进帧率换取极致低延迟与单帧锐度。
                    var targetFps = _quality == WinStreamQuality.Ultra
                        ? profileFps
                        : Math.Min(profileFps, Math.Max(30, Volatile.Read(ref _adaptiveFpsCap)));
                    // 物理显示器（未启用虚拟屏时）DXGI 无法突破物理刷新率：
                    // 避免在 60Hz 物理屏上用 120/144 FPS 时间基初始化 NVENC 导致每帧码率减半与块状闪烁。
                    if (!virtualDisplayRequested && monitorHz is >= 60 and <= 240 && targetFps > monitorHz)
                    {
                        targetFps = monitorHz;
                    }
                    // 视口上限的实际应用在 ComputeTargetSize 内按 Mac 策略处理（仅窗口明显偏小时才缩编）。
                    var clientW = _clientMaxWidth;
                    var clientH = _clientMaxHeight;
                    var frameIntervalMs = 1000.0 / Math.Max(15, targetFps);

                    if (_qualityChanged)
                    {
                        _qualityChanged = false;
                        CancelInFlightPatches();
                        // 仅在用户主动切换显示器时改变采集/注入目标；画质、FPS 或显示缩放变化不得把
                        // 已锁定到虚拟显示器的采集/输入重新切回 _requestedDisplay（否则会破坏鼠标坐标映射）。
                        var prevDisplayIdx = capture?.ActiveMonitor.Index ?? _requestedDisplay;
                        var switchRequestedDisplay = _displaySelectionDirty;
                        _displaySelectionDirty = false;
                        if (switchRequestedDisplay)
                        {
                            capture?.SwitchDisplay(_requestedDisplay);
                            if (_broker is { IsConnected: true } bDisp) bDisp.SwitchDisplay(_requestedDisplay);
                        }
                        var displaySwitched = switchRequestedDisplay && ((capture?.ActiveMonitor.Index ?? _requestedDisplay) != prevDisplayIdx);
                        var wantHevc = _clientSupportsHevc && !_hevcDisabledForSession;
                        var curMonW = capture?.ActiveMonitor.Width ?? Math.Max(640, _monitorWidth);
                        var curMonH = capture?.ActiveMonitor.Height ?? Math.Max(480, _monitorHeight);
                        var (nextW, nextH) = ComputeTargetSize(
                            curMonW, curMonH,
                            _adaptResolution ? Math.Max(profileMaxW, 3840) : profileMaxW,
                            _adaptResolution ? Math.Max(profileMaxH, 2160) : profileMaxH,
                            _adaptResolution ? 0 : clientW,
                            _adaptResolution ? 0 : clientH,
                            keepNative: _quality == WinStreamQuality.Ultra || _adaptResolution);

                        if (_adaptResolution && usingBrokerCapture && _broker is { IsSecureDesktop: true }
                            && _clientViewportWidth >= 800 && _clientViewportHeight >= 480)
                        {
                            (nextW, nextH) = SecureVideoSize(curMonW, curMonH, _clientViewportWidth, _clientViewportHeight);
                        }

                        // 同分辨率、同帧率且同编码格式（如 Balanced ↔ Ultra）原地调整码率/质量并插 IDR，
                        // 避免反复销毁重建异步 NVENC MFT；刷新率变更时重建编码器以应用新帧间隔与时间基。
                        if (!displaySwitched
                            && encoder is not null
                            && !encoder.IsFaulted
                            && encoder.Width == nextW
                            && encoder.Height == nextH
                            && encoder.Fps == targetFps
                            && encoder.IsHevc == wantHevc
                            && encoder.UpdateQualityProfile(bitrateKbps))
                        {
                            _idrRequested = true;
                            _logger.LogInformation("WinStream 原地更新画质参数：{W}×{H}@{Fps} {Kbps}kbps singleLayer={Single}（无需重建编码器，会话 {SessionId}）",
                                nextW, nextH, targetFps, bitrateKbps, singleLayer, _sessionId);
                        }
                        else
                        {
                            encoder?.Dispose();
                            encoder = null;
                        }

                        lock (patchEncoderLock) patchEncoder.Reset();
                        patchResetAll = true;
                        patchPending = _quality != WinStreamQuality.Smooth && !singleLayer;
                        var clearSeq = Interlocked.Increment(ref patchSeq);
                        if (patchActiveOnClient || singleLayer)
                        {
                            patchActiveOnClient = false;
                            _ = SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq, wipe = true });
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
                    // 按实际显示器与目标帧率的较小值设置 DXGI 采集等待超时（60Hz=12ms, 90Hz=8ms, 120Hz=6ms, 144Hz=5ms），
                    // 仅在 GPU 输入待补交、输出在途或已就绪时降为 1ms，避免 60Hz 屏上每帧 4 次空超时自旋与 4ms/29ms 成对突发！
                    var effectiveCaptureHz = Math.Clamp(Math.Min(monitorHz, targetFps), 30, 144);
                    var hasImmediateWork = encoder is { HasPendingGpuSurface: true } or { HasBufferedOutput: true } or { AwaitingGpuOutput: true };
                    var captureTimeoutMs = hasImmediateWork
                        ? 1
                        : (int)Math.Clamp(Math.Floor(1000.0 / effectiveCaptureHz * 0.72), 4, 14);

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
                            WireBrokerClipboard(reconnected);
                            _broker = activeBroker = reconnected;
                        }
                    }

                    // 混合采集策略（性能与锁屏体验兼得）：
                    // • 正常解锁桌面：走进程内零拷贝 DXGI GPU -> NVENC（60fps 零 PCIe 拷贝），同时由服务接管零 UIPI 输入；
                    // • 一旦检测到本会话为断开的 RDP（WTSDisconnected）或锁屏/UAC 安全桌面，立刻释放本会话 DXGI 并无缝切入 SYSTEM 控制台抓屏，
                    //   让用户直接看到物理锁屏并输密码解锁；解锁稳定 600ms 后自动交回本进程零拷贝 DXGI GPU！
                    var isWtsDisconnected = IsCurrentWtsSessionDisconnectedCached();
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
                            if (activeBroker is { IsConnected: true } bSyncVdd) bSyncVdd.SwitchDisplay(capture.ActiveMonitor.Index);
                            _virtualDisplayResizePending = true;
                        }
                    }

                    var localSessionBlocked = isWtsDisconnected || IsInputDesktopInaccessibleCached();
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
                                // 桌面解锁后立即解除安全桌面暂缓退避，确保待应用的分辨率/缩放第一时间生效。
                                _displayRetry.Reset();
                                if (_adaptResolution && _clientViewportWidth >= 800 && _clientViewportHeight >= 480)
                                {
                                    _adaptResolutionDirty = true;
                                    _virtualDisplayResizePending = true;
                                }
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
                            activeBroker.SwitchDisplay(capture.ActiveMonitor.Index);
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
                        _logger.LogInformation("WinStream 检测到主机无活动显示输出（noOutput={NoOut} stalled={Stalled}），立即按需启用虚拟显示器（适配 {W}×{H}@{Hz}Hz，会话 {SessionId}）",
                            capture.HasNoAttachedOutput, capture.IsDwmCompositeFallbackActive, prefW, prefH, targetFps, _sessionId);
                        activeBroker.ActivateVirtualDisplay(prefW, prefH, targetFps);
                    }

                    if (Interlocked.Exchange(ref _brokerDisplayChangedSignal, 0) != 0
                        && !isWtsDisconnected && !usingBrokerCapture && !_cts.IsCancellationRequested)
                    {
                        var vddNow = WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled();
                        if (vddNow) virtualDisplayRequested = true;
                        capture?.ResetDxgiRetryNow(preferVirtualDisplay: vddNow);
                        dxgiActiveSinceMs = lastDxgiGpuFrameMs = 0;
                        // 采集目标可能已切到虚拟显示器，同步注入线程的显示器索引，保证绝对鼠标坐标落在被采集的那块屏上。
                        if (activeBroker is { IsConnected: true } bSyncAfterDisplay && capture is not null)
                            bSyncAfterDisplay.SwitchDisplay(capture.ActiveMonitor.Index);
                        _qualityChanged = true;
                        _idrRequested = true;
                    }

                    // 显示分辨率与系统缩放两级调度：
                    // • 已连上 Console Session 1 特权服务且其支持新显示设置协议时，交由 Console Worker 在真实控制台会话内执行
                    //   （彻底解决 Session 0 服务托管或 RDP 断开会话中无法调用 DisplayConfigSetDeviceInfo / 调整虚拟屏 DPI 的问题），
                    //   并等待 MsgDisplaySettingsResult 真实回执后再刷新采集器与通知客户端；
                    // • 特权服务未更新（旧版 Worker 会忽略新消息）时：交互桌面会话回退本进程直调物理模式/CCD DPI，
                    //   物理屏不支持目标分辨率时回退旧版虚拟屏协议，避免“分辨率和缩放点了没反应”；
                    // • 无特权服务时同样走本进程直调。
                    if (activeBroker is { IsConnected: true, IsSecureDesktop: false } && _secureDesktopNoticeSent)
                    {
                        _secureDesktopNoticeSent = false;
                        if (_adaptResolutionDirty) _displayRetry.Reset();
                    }

                    if (_adaptResolutionDirty
                        && nowMs - _lastAdaptApplyMs >= 400
                        && _displayRetry.IsDue)
                    {
                        var connectedBroker = activeBroker is { IsConnected: true } cb ? cb : null;
                        var canApplyDirect = !usingBrokerCapture && !isWtsDisconnected && Environment.UserInteractive;
                        // 安全桌面期间暂停下发显示设置（每轮锁屏仅提示一次，解锁后立即触发），避免每 2 秒空转与 4 秒反复闪横幅。
                        if (connectedBroker is { IsSecureDesktop: true })
                        {
                            if (!_secureDesktopNoticeSent)
                            {
                                _secureDesktopNoticeSent = true;
                                _logger.LogInformation("WinStream 当前处于安全桌面，暂缓下发显示设置，解锁后自动应用（会话 {SessionId}）", _sessionId);
                                _ = SendControlJsonAsync(new { t = "notice", msg = "当前处于安全桌面，解锁后将自动应用显示设置" });
                            }
                        }
                        // 若特权服务刚连上、新版协议探测尚未回包（<600ms），或当前锁屏/断开且服务尚未连上：
                        // 保留 _adaptResolutionDirty 等待就绪，绝不提前消费丢弃！
                        else if ((connectedBroker is not null && !connectedBroker.IsDisplaySettingsCapabilityKnown)
                            || (connectedBroker is null && !canApplyDirect))
                        {
                            // 等待下一轮主循环
                        }
                        else
                        {
                        _adaptResolutionDirty = false;
                        _lastAdaptApplyMs = nowMs;
                        var scaleOnly = _displayScaleOnly;
                        _displayScaleOnly = false;
                        _lastDispatchScaleOnly = scaleOnly;
                        var seq = Interlocked.Increment(ref _displayDispatchSeq);
                        Volatile.Write(ref _lastDispatchedSeq, seq);
                        var displayBroker = connectedBroker is { SupportsDisplaySettings: true } db ? db : null;

                        if (scaleOnly)
                        {
                            var targetScale = _clientScalePercent;
                            if (displayBroker is not null)
                            {
                                displayBroker.ApplyDisplaySettings(0, 0, 60, targetScale, _requestedDisplay);
                            }
                            else if (canApplyDirect)
                            {
                                var vddActive = WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled();
                                if (targetScale < 100)
                                {
                                    if (!vddActive && _dpiScaleAdapted)
                                    {
                                        _dpiScaleAdapted = false;
                                        WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(msg => _logger.LogInformation("{Msg}", msg));
                                        _ = SendControlJsonAsync(new { t = "notice", msg = "已恢复远程默认缩放" });
                                    }
                                }
                                else
                                {
                                    var dpiChanged = false;
                                    var dpiOk = vddActive
                                        ? WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(targetScale, msg => _logger.LogInformation("{Msg}", msg))
                                        : WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(_requestedDisplay, targetScale, out dpiChanged, msg => _logger.LogInformation("{Msg}", msg));
                                    if (dpiOk)
                                    {
                                        if (!vddActive) _dpiScaleAdapted = true;
                                        if (dpiChanged) { _qualityChanged = true; _idrRequested = true; }
                                        _ = SendControlJsonAsync(new { t = "notice", msg = $"远程缩放已设为 {targetScale}%" });
                                    }
                                    else
                                    {
                                        _ = SendControlJsonAsync(new { t = "notice", msg = $"当前显示器暂不支持将缩放设为 {targetScale}%" });
                                    }
                                }
                            }
                            else if (connectedBroker is not null)
                            {
                                _ = SendControlJsonAsync(new { t = "notice", msg = "后台服务版本较旧，请在 Windows 被控端「设置 → P2P 点对点直连」更新服务后重试" });
                            }
                        }
                        else if (_adaptResolution && _clientViewportWidth >= 800 && _clientViewportHeight >= 480)
                        {
                            var (normW, normH) = WinStreamVirtualDisplayManager.NormalizeTargetResolution(_clientViewportWidth, _clientViewportHeight);
                            var desiredHz = WinStreamVirtualDisplayManager.NormalizeRefreshHz(_requestedFps > 0 ? _requestedFps : targetFps);
                            if (displayBroker is not null)
                            {
                                _virtualDisplayResizePending = false;
                                lastVirtualDisplayAttemptW = normW;
                                lastVirtualDisplayAttemptH = normH;
                                lastVirtualDisplayAttemptHz = desiredHz;
                                _lastVirtualDisplayResizeMs = nowMs;
                                displayBroker.ApplyDisplaySettings(normW, normH, desiredHz, _clientScalePercent, _requestedDisplay);
                            }
                            else if (canApplyDirect)
                            {
                                if (WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                                {
                                    // 虚拟屏已在运行：本进程同步 VDD 的 DPI 缩放，并尝试直接切换虚拟屏分辨率；失败再回退旧版 SYSTEM 协议。
                                    _virtualDisplayActivatedForAdapt = true;
                                    _qualityChanged = true;
                                    _idrRequested = true;
                                    var resized = WinStreamVirtualDisplayManager.TryResizeActiveVirtualDisplay(normW, normH, msg => _logger.LogInformation("{Msg}", msg), desiredHz);
                                    if (!resized && connectedBroker is not null)
                                    {
                                        connectedBroker.ResizeVirtualDisplay(normW, normH, desiredHz);
                                        resized = true;
                                    }
                                    var dpiOk = _clientScalePercent >= 100
                                        && WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(_clientScalePercent, msg => _logger.LogInformation("{Msg}", msg));
                                    var scaleSuffix = dpiOk ? $"，缩放 {_clientScalePercent}%" : string.Empty;
                                    if (resized || dpiOk)
                                    {
                                        _ = SendControlJsonAsync(new { t = "notice", msg = resized ? $"远程显示分辨率已设为 {normW} × {normH}{scaleSuffix}" : $"远程缩放已设为 {_clientScalePercent}%" });
                                    }
                                    else
                                    {
                                        _ = SendControlJsonAsync(new { t = "notice", msg = $"无法将虚拟显示器切换为 {normW} × {normH}" });
                                    }
                                }
                                else if (WinStreamVirtualDisplayManager.TryApplyPhysicalDisplayResolution(
                                    _requestedDisplay, normW, normH, desiredHz, out var adaptSummary, out var physChanged,
                                    msg => _logger.LogInformation("{Msg}", msg)))
                                {
                                    _physicalDisplayAdapted = true;
                                    var dpiChanged = false;
                                    var dpiOk = false;
                                    if (_clientScalePercent >= 100)
                                    {
                                        dpiOk = WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(_requestedDisplay, _clientScalePercent, out dpiChanged, msg => _logger.LogInformation("{Msg}", msg));
                                        if (dpiOk) _dpiScaleAdapted = true;
                                    }
                                    if (!string.IsNullOrWhiteSpace(adaptSummary))
                                        _ = SendControlJsonAsync(new { t = "notice", msg = dpiOk ? $"{adaptSummary}，缩放 {_clientScalePercent}%" : adaptSummary });
                                    else if (dpiOk)
                                        _ = SendControlJsonAsync(new { t = "notice", msg = $"远程缩放已设为 {_clientScalePercent}%" });
                                    if (physChanged || dpiChanged)
                                    {
                                        _qualityChanged = true;
                                        _idrRequested = true;
                                    }
                                }
                                else if (connectedBroker is not null)
                                {
                                    // 物理屏不支持目标分辨率：优先回退旧版虚拟屏协议启用 MttVDD（避免被纯 DPI 缩放分支提前短路）。
                                    if (_physicalDisplayAdapted)
                                    {
                                        WinStreamVirtualDisplayManager.RestorePhysicalDisplayResolution(msg => _logger.LogInformation("{Msg}", msg));
                                        _physicalDisplayAdapted = false;
                                    }
                                    virtualDisplayRequested = true;
                                    _virtualDisplayActivatedForAdapt = true;
                                    _virtualDisplayResizePending = true;
                                    lastVirtualDisplayRequestMs = nowMs;
                                    connectedBroker.ActivateVirtualDisplay(normW, normH, desiredHz);
                                    _ = SendControlJsonAsync(new { t = "notice", msg = $"当前物理显示器不支持 {normW} × {normH}，已启用虚拟显示器匹配本地显示分辨率" });
                                }
                                else if (_clientScalePercent >= 100
                                    && WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(_requestedDisplay, _clientScalePercent, out var fallbackDpiChanged, msg => _logger.LogInformation("{Msg}", msg)))
                                {
                                    _dpiScaleAdapted = true;
                                    if (fallbackDpiChanged) { _qualityChanged = true; _idrRequested = true; }
                                    _ = SendControlJsonAsync(new { t = "notice", msg = $"物理显示器不支持 {normW} × {normH}，已保留原生分辨率并将缩放设为 {_clientScalePercent}%" });
                                }
                                else
                                {
                                    _ = SendControlJsonAsync(new { t = "notice", msg = $"当前物理显示器不支持 {normW} × {normH}，安装后台服务后可自动启用虚拟显示器" });
                                }
                            }
                            else if (connectedBroker is not null)
                            {
                                _ = SendControlJsonAsync(new { t = "notice", msg = "后台服务版本较旧，请在 Windows 被控端「设置 → P2P 点对点直连」更新服务后重试" });
                            }
                        }
                        else if (!_adaptResolution)
                        {
                            var restoredAny = false;
                            if (displayBroker is not null)
                            {
                                // Worker 恢复 DPI 与物理分辨率后会一并回收适配期间启用的虚拟屏（合盖/无头保护由 Worker 内部判定）。
                                _virtualDisplayActivatedForAdapt = false;
                                virtualDisplayRequested = false;
                                _virtualDisplayResizePending = false;
                                displayBroker.RestoreDisplaySettings();
                            }
                            else if (canApplyDirect)
                            {
                                // 正确顺序：先回收虚拟屏让物理显示器重新上线，再还原物理分辨率与系统 DPI。
                                if (_virtualDisplayActivatedForAdapt || WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                                {
                                    _virtualDisplayActivatedForAdapt = false;
                                    virtualDisplayRequested = false;
                                    _virtualDisplayResizePending = false;
                                    restoredAny = true;
                                    if (connectedBroker is not null)
                                    {
                                        connectedBroker.DeactivateVirtualDisplay();
                                        Thread.Sleep(350);
                                    }
                                }
                                if (_physicalDisplayAdapted)
                                {
                                    _physicalDisplayAdapted = false;
                                    restoredAny |= WinStreamVirtualDisplayManager.RestorePhysicalDisplayResolution(msg => _logger.LogInformation("{Msg}", msg));
                                }
                                if (_dpiScaleAdapted)
                                {
                                    _dpiScaleAdapted = false;
                                    restoredAny |= WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(msg => _logger.LogInformation("{Msg}", msg));
                                }
                                if (restoredAny)
                                {
                                    _qualityChanged = true;
                                    _idrRequested = true;
                                    _ = SendControlJsonAsync(new { t = "notice", msg = "已恢复远程默认显示设置" });
                                }
                            }
                            else if (connectedBroker is not null)
                            {
                                _ = SendControlJsonAsync(new { t = "notice", msg = "后台服务版本较旧，请在 Windows 被控端「设置 → P2P 点对点直连」更新服务后重试" });
                            }
                        }
                        }
                    }

                    // 虚拟显示器已激活且开启「适配本机分辨率」时，自动动态调整虚拟屏分辨率、刷新率与系统 DPI。
                    if (_adaptResolution
                        && virtualDisplayRequested
                        && !usingBrokerCapture
                        && activeBroker is { IsConnected: true } resizeBroker
                        && _clientViewportWidth >= 800 && _clientViewportHeight >= 480
                        && nowMs - _lastVirtualDisplayResizeMs >= 1000)
                    {
                        var (normW, normH) = WinStreamVirtualDisplayManager.NormalizeTargetResolution(_clientViewportWidth, _clientViewportHeight);
                        var desiredVddHz = WinStreamVirtualDisplayManager.NormalizeRefreshHz(targetFps);
                        var differsFromMonitor = Math.Abs(normW - _monitorWidth) >= 8 || Math.Abs(normH - _monitorHeight) >= 8;
                        var hzDiffers = _requestedFps > 0 && Math.Abs(desiredVddHz - monitorHz) >= 5;
                        var isNewTarget = normW != lastVirtualDisplayAttemptW || normH != lastVirtualDisplayAttemptH || desiredVddHz != lastVirtualDisplayAttemptHz;
                        if ((differsFromMonitor || hzDiffers) && (_virtualDisplayResizePending || isNewTarget))
                        {
                            _virtualDisplayResizePending = false;
                            _lastVirtualDisplayResizeMs = nowMs;
                            lastVirtualDisplayAttemptW = normW;
                            lastVirtualDisplayAttemptH = normH;
                            lastVirtualDisplayAttemptHz = desiredVddHz;
                            if (resizeBroker.SupportsDisplaySettings)
                            {
                                resizeBroker.ApplyDisplaySettings(normW, normH, desiredVddHz, _clientScalePercent, _requestedDisplay);
                            }
                            else
                            {
                                // 旧版服务：走旧虚拟屏 resize 协议，DPI 由本进程直接同步。
                                resizeBroker.ResizeVirtualDisplay(normW, normH, desiredVddHz);
                                if (_clientScalePercent >= 100)
                                    WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(_clientScalePercent, msg => _logger.LogInformation("{Msg}", msg));
                                _qualityChanged = true;
                                _idrRequested = true;
                            }
                        }
                        else if (!differsFromMonitor && !hzDiffers)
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
                        // 高刷物理屏以较低目标帧率串流时直接丢弃超频冗余帧，保持 DXGI 硬件 VSync 节奏且绝不用 Task.Delay 引入定时器抖动。
                        var nowTicks = Stopwatch.GetTimestamp();
                        var intervalTicks = (long)(Stopwatch.Frequency * (frameIntervalMs / 1000.0));
                        if (!forceKeyframeRefresh && monitorHz > targetFps + 3 && nextCaptureDueTicks > 0 && nowTicks + (intervalTicks / 4) < nextCaptureDueTicks)
                        {
                            capture.ReleaseGpuTexture(gpuTex);
                            continue;
                        }
                        gpuHeld = true;
                        lastDxgiGpuFrameMs = nowMs;
                        nextCaptureDueTicks = (nextCaptureDueTicks > 0 && nowTicks - nextCaptureDueTicks < intervalTicks * 2)
                            ? nextCaptureDueTicks + intervalTicks
                            : nowTicks + intervalTicks;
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
                            // 只认键盘/文本/滚轮/按键：纯鼠标移动在静屏（尤其锁屏）上不会产生 DXGI 帧，
                            // 若计入停滞判定会误报“键鼠活跃无帧”而反复激活虚拟屏并回退到尺寸不同的 GDI 采集。
                            var recentInputMs = Volatile.Read(ref _lastContentInputMs);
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
                        else if (tryGpu && capture is { UsingDxgi: true } && nowMs - dxgiActiveSinceMs < 100)
                        {
                            // 拓扑切换后首个 DXGI 帧可能只有光标。短暂等待桌面纹理，避免为过渡帧
                            // 回读 CPU、创建编码器后马上再切回 GPU。DXGI 失效时仍立即走原兜底。
                            continue;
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
                                        activeBroker.ActivateVirtualDisplay(prefW, prefH, targetFps);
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
                    // 桌面模式同步真实光标形状（输入框 I 型、手型、缩放箭头），游戏鼠标模式精准呈现游戏内指针。
                    if (capture is not null && !usingBrokerCapture)
                    {
                        var curNowMs = sw.ElapsedMilliseconds;
                        // 首次连接尚未有形状，或处于游戏模式时用 Win32 GetCursorInfo 兜底刷新实时位置与初始/软件光标形状。
                        if (_gameModeCursorPush || capture.LatestCursorShape is null)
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
                            _adaptResolution ? Math.Max(profileMaxW, 3840) : profileMaxW,
                            _adaptResolution ? Math.Max(profileMaxH, 2160) : profileMaxH,
                            _adaptResolution ? 0 : clientW,
                            _adaptResolution ? 0 : clientH,
                            keepNative: _quality == WinStreamQuality.Ultra || _adaptResolution);
                        if (_adaptResolution && usingBrokerCapture && activeBroker is { IsSecureDesktop: true }
                            && _clientViewportWidth >= 800 && _clientViewportHeight >= 480)
                        {
                            (encW, encH) = SecureVideoSize(srcW, srcH, _clientViewportWidth, _clientViewportHeight);
                        }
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
                                preferHevc: _clientSupportsHevc && !_hevcDisabledForSession,
                                excludedEncoderNames: _excludedHardwareEncoders.Count > 0 ? _excludedHardwareEncoders : null);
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
                            // 异步 MFT 事件泵观察到 MEError（GPU 驱动重置 / 驱动不兼容等）：
                            // 首次关闭 GPU 直喂尝试重建；若同一硬件编码器累计故障 ≥2 次则拉黑，顺延切下一硬编或软件 H.264 避免死循环。
                            var faultName = encoder.EncoderName;
                            var faultIsHw = encoder.IsHardware;
                            var faultIsHevc = encoder.IsHevc;
                            if (faultIsHw && !string.IsNullOrWhiteSpace(faultName))
                            {
                                var cnt = _encoderFaultCounts.TryGetValue(faultName, out var prevCnt) ? prevCnt + 1 : 1;
                                _encoderFaultCounts[faultName] = cnt;
                                if (cnt >= 2)
                                {
                                    _excludedHardwareEncoders.Add(faultName);
                                    if (faultIsHevc) _hevcDisabledForSession = true;
                                    _logger.LogWarning("硬件编码器 {Name} 连续故障 {Count} 次，本会话已拉黑并自动降级（会话 {SessionId}）",
                                        faultName, cnt, _sessionId);
                                }
                                else
                                {
                                    _logger.LogWarning("编码器 {Name} 进入故障态（第 {Count} 次），关闭 GPU 直喂后重建自愈（会话 {SessionId}）",
                                        faultName, cnt, _sessionId);
                                }
                            }
                            else
                            {
                                _logger.LogWarning("编码器已进入故障态，重建编码器自愈（会话 {SessionId}）", _sessionId);
                            }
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
                                : _quality == WinStreamQuality.Ultra ? 10_000 : 2500;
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

                            // 仅在近期有键鼠输入（650ms 内）或真正连续运动（200ms 内 >= 4 帧，即 >= 20fps 视频/滚动/拖拽）时才全清无损补丁层；
                            // 静止桌面上偶发 2~3fps 局部跳动（如任务栏时钟、光标闪烁、状态栏动画）绝不整屏 patch_clear，
                            // 改为仅增量重补对应 1~2 块 256×256 脏瓦片，彻底杜绝静态画面每 1.2 秒反复整屏重置发糊！
                            var recentUserInput = (Environment.TickCount64 - Volatile.Read(ref _lastInputActivityMs)) <= 650;
                            if ((recentUserInput && recentDirtyCount >= 2 || recentDirtyCount >= 4) && patchActiveOnClient)
                            {
                                CancelInFlightPatches();
                                patchActiveOnClient = false;
                                patchContinuationWaves = 0;
                                // 软隐藏客户端无损图层并保留瓦片缓存（wipe=false），静屏后仅传 1~3 块变化脏块或 0 字节 patch_show 瞬时恢复！
                                var clearSeq = Interlocked.Increment(ref patchSeq);
                                _logger.LogDebug("WinStream 检测到连续动态，软隐藏无损补丁层露出实时视频：seq={Seq} dirtyInWindow={Count} recentInput={Input}", clearSeq, recentDirtyCount, recentUserInput);
                                _ = SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq, wipe = false });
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
                            var wireTsMs = encoded.Value.CaptureTimestampMs > 0
                                ? unchecked((uint)encoded.Value.CaptureTimestampMs)
                                : unchecked((uint)lastOutputMs);
                            if (encoderNotice is null)
                                videoSender.TryEnqueue(encoded.Value, wireTsMs, cursorHidden, bitrateKbps, encoder.IsHevc);
                            else
                                frameAfterNotice = encoded;

                            // 同步排空编码器溢出槽中同批产出的下一帧，避免滞留到下轮超时引发 4ms/29ms 节拍抖动。
                            if (encoderNotice is null && encoder.HasBufferedOutput)
                            {
                                var extra = encoder.PollGpuOutput();
                                if (extra is { AnnexBData.Length: > 0 })
                                {
                                    lastOutputMs = sw.ElapsedMilliseconds;
                                    if (extra.Value.IsKeyFrame) _lastKeyframeMs = lastOutputMs;
                                    encodedInWindow++;
                                    var extraTsMs = extra.Value.CaptureTimestampMs > 0
                                        ? unchecked((uint)extra.Value.CaptureTimestampMs)
                                        : unchecked((uint)lastOutputMs);
                                    videoSender.TryEnqueue(extra.Value, extraTsMs, cursorHidden, bitrateKbps, encoder.IsHevc);
                                }
                            }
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
                        {
                            var firstTsMs = firstFrame.CaptureTimestampMs > 0
                                ? unchecked((uint)firstFrame.CaptureTimestampMs)
                                : unchecked((uint)lastOutputMs);
                            videoSender.TryEnqueue(firstFrame, firstTsMs, cursorHidden, bitrateKbps, encoder.IsHevc);
                        }
                    }

                    // 方案 2：静屏防抖后后台补发 256×256 无损 RGB PNG 脏块（单层高刷真彩模式下关闭双层切换，由高码率单层流直出）。
                    // 键鼠活跃后将静屏门槛提至 550ms（无输入纯画面停稳 200ms），杜绝打字/连点停顿间隙反复在视频层与无损层间横跳；
                    // 连续 hasMore >= 6 波说明存在持续局部动画/日志滚动，触发 2.5s 退避交给实时视频流。
                    var idleNowMs = sw.ElapsedMilliseconds;
                    var sinceInputMs = Environment.TickCount64 - Volatile.Read(ref _lastInputActivityMs);
                    var requiredIdleMs = sinceInputMs <= 2000 ? 550 : 200;
                    if (patchPending
                        && !(usingBrokerCapture && activeBroker is { IsSecureDesktop: true })
                        && _quality != WinStreamQuality.Smooth
                        && !_singleLayerHighRefresh
                        && idleNowMs >= Volatile.Read(ref patchBackoffUntilMs)
                        && idleNowMs - lastContentChangeMs >= requiredIdleMs
                        && (patchSendTask is null || patchSendTask.IsCompleted))
                    {
                        CapturedFrame snap = default;
                        var hasSnap = (!usingBrokerCapture && capture is { UsingDxgi: true })
                            ? capture.TryReadStagingSnapshot(out snap)
                            : (lastCpuFrameForPatch is { } c && (snap = c).BgraBuffer.Length > 0);
                        if (hasSnap)
                        {
                            // 复用持久快照缓冲（因外层已确保上一轮 patchSendTask 已完成，无并发读写竞争），消除每次静屏 8~33MB LOH 分配。
                            var snapBytes = snap.Height * snap.Stride;
                            if (_patchSnapBuf is null || _patchSnapBuf.Length < snapBytes)
                                _patchSnapBuf = new byte[snapBytes];
                            var snapCopy = _patchSnapBuf;
                            Buffer.BlockCopy(snap.BgraBuffer, 0, snapCopy, 0, snapBytes);
                            var snapW = snap.Width;
                            var snapH = snap.Height;
                            var snapStride = snap.Stride;
                            var forceAll = patchResetAll;
                            var clearSeq = forceAll ? Interlocked.Increment(ref patchSeq) : 0;
                            var mySeq = Interlocked.Increment(ref patchSeq);
                            patchPending = false;
                            patchResetAll = false;
                            patchActiveOnClient = true;

                            CancelInFlightPatches();
                            var waveCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            patchSendCts = waveCts;
                            var waveCt = waveCts.Token;

                            var isUltra = _quality == WinStreamQuality.Ultra;
                            var isLanNow = _lastReportedIsLan;
                            int? waveBudgetOverride = isLanNow ? null : (isUltra ? 220_000 : 150_000);
                            patchSendTask = Task.Run(async () =>
                            {
                                try
                                {
                                    var psw = Stopwatch.StartNew();
                                    LosslessPatchBatch batch;
                                    lock (patchEncoderLock)
                                    {
                                        batch = patchEncoder.EncodeChangedBatch(
                                            snapCopy, snapW, snapH, snapStride, forceAll,
                                            ultraMode: isUltra, maxWaveBytesOverride: waveBudgetOverride);
                                    }
                                    var tiles = batch.Tiles;
                                    var eraseRects = batch.EraseRects;
                                    var encodeMs = psw.ElapsedMilliseconds;
                                    var plannedCount = tiles.Count;
                                    if (forceAll && !waveCt.IsCancellationRequested && Volatile.Read(ref patchSeq) == mySeq)
                                    {
                                        // 全量重建波次必先 wipe:true 清空客户端旧缓存，杜绝被跳过/纯色瓦片残留旧窗口贴图！
                                        await SendControlJsonAsync(new { t = "patch_clear", seq = clearSeq, wipe = true }).ConfigureAwait(false);
                                    }
                                    var sent = 0;
                                    var sentBytes = 0;
                                    var pacedBytes = 0;
                                    foreach (var tile in tiles)
                                    {
                                        if (waveCt.IsCancellationRequested || Volatile.Read(ref patchSeq) != mySeq || _quality == WinStreamQuality.Smooth)
                                        {
                                            // 半波中断时下次强制全量对齐，避免客户端缓存与服务端哈希表产生半波偏差。
                                            patchResetAll = true;
                                            return;
                                        }
                                        await SendControlJsonAsync(new
                                        {
                                            t = "patch",
                                            seq = mySeq,
                                            n = plannedCount,
                                            m = batch.HasMore ? 1 : 0,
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
                                        // 每累计发送 >= 64KB 才轻微让出 2ms（小瓦片连续直发，大幅缩短补丁收敛延迟同时不阻塞控制消息）。
                                        if (sent < tiles.Count && pacedBytes >= 64_000)
                                        {
                                            pacedBytes = 0;
                                            await Task.Delay(2, waveCt).ConfigureAwait(false);
                                        }
                                    }
                                    // 对因超限跳过但内容已变化的脏块，通知前端擦除该区域旧无损缓存，露出实时硬编视频（杜绝局部画面冻住）。
                                    if (eraseRects.Count > 0 && !waveCt.IsCancellationRequested && Volatile.Read(ref patchSeq) == mySeq)
                                    {
                                        await SendControlJsonAsync(new
                                        {
                                            t = "patch_erase",
                                            seq = mySeq,
                                            rects = eraseRects.Select(r => new[] { r.X, r.Y, r.Width, r.Height }).ToArray(),
                                        }).ConfigureAwait(false);
                                    }
                                    if (batch.HasMore && !waveCt.IsCancellationRequested && Volatile.Read(ref patchSeq) == mySeq && _quality != WinStreamQuality.Smooth)
                                    {
                                        var waves = Interlocked.Increment(ref patchContinuationWaves);
                                        if (waves >= 6)
                                        {
                                            // 熔断保护：连续 6 波未收敛说明屏幕有持续局部变化，退避 2.5s 交给实时视频流，
                                            // 同时清空半成品补丁缓存并标记下次全量重建，杜绝旧窗口残片。
                                            Interlocked.Exchange(ref patchContinuationWaves, 0);
                                            Volatile.Write(ref patchBackoffUntilMs, sw.ElapsedMilliseconds + 2500);
                                            patchResetAll = true;
                                            patchActiveOnClient = false;
                                            var wipeSeq = Interlocked.Increment(ref patchSeq);
                                            await SendControlJsonAsync(new { t = "patch_clear", seq = wipeSeq, wipe = true }).ConfigureAwait(false);
                                            _logger.LogDebug("WinStream 无损补丁连续 6 波未收敛，退避 2.5s 并重置补丁缓存");
                                        }
                                        else
                                        {
                                            // 还有剩余脏瓦片未在首波发完：约 60ms 后自动触发下一波渐进补齐，确保 100% 整屏达到 4:4:4 原图锐度！
                                            lastContentChangeMs = Math.Max(0, sw.ElapsedMilliseconds - Math.Max(0, requiredIdleMs - 60));
                                            patchPending = true;
                                        }
                                    }
                                    else if (!batch.HasMore)
                                    {
                                        Interlocked.Exchange(ref patchContinuationWaves, 0);
                                    }
                                    if (sent > 0 || eraseRects.Count > 0)
                                    {
                                        _logger.LogInformation("WinStream 无损补丁已发送：seq={Seq} tiles={Tiles} erased={Erased} hasMore={More} bytes={Bytes} encMs={Ms} ({W}×{H} full={Full} ultra={Ultra})",
                                            mySeq, sent, eraseRects.Count, batch.HasMore, sentBytes, encodeMs, snapW, snapH, forceAll, isUltra);
                                    }
                                    else if (!forceAll && !batch.HasMore && !waveCt.IsCancellationRequested && Volatile.Read(ref patchSeq) == mySeq)
                                    {
                                        // 画面静止回到原样（0 块新脏块且非全量重置）：发 0 字节 patch_show 瞬时恢复客户端缓存的无损图层。
                                        await SendControlJsonAsync(new { t = "patch_show", seq = mySeq }).ConfigureAwait(false);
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
                    // 每 250ms 轻度轮询被控端剪贴板（零开销 GetClipboardSequenceNumber）：
                    // 只要当前进程位于活动用户桌面，始终直接读取本用户剪贴板（支持映射网络盘，且不受旧版锁屏服务版本差异影响），
                    // 并与控制台代理共享 _lastClipDigest 幂等去重；锁屏/断开 RDP 时由控制台代理接管。
                    if (statNowMs - _lastClipPollMs >= 250 && _controlStream is not null && _inputAllowed
                        && !localSessionBlocked && !IsCurrentWtsSessionDisconnected() && !IsInputDesktopInaccessible())
                    {
                        _lastClipPollMs = statNowMs;
                        var curSeq = WinStreamHostClipboard.GetSequenceNumber();
                        if (curSeq != _lastClipSeq)
                        {
                            var (opened, clipText, clipPng, clipFiles) = WinStreamHostClipboard.TryReadClipboard();
                            if (opened)
                            {
                                _lastClipSeq = curSeq;
                                if (clipFiles is { Count: > 0 })
                                {
                                    var nonStaging = clipFiles.Where(p => !RemoteFlow.Core.Sessions.ClipboardFileSender.IsRemoteFlowStagingPath(p)).ToList();
                                    if (nonStaging.Count > 0)
                                    {
                                        var dig = WinStreamHostClipboard.ComputeFilesDigest(nonStaging);
                                        if (!string.Equals(dig, _lastClipDigest, StringComparison.Ordinal))
                                        {
                                            _lastClipDigest = dig;
                                            _logger.LogInformation("WinStream 同步被控端剪贴板文件到主控端：{Count} 个（会话 {SessionId}）", nonStaging.Count, _sessionId);
                                            StartClipboardFileSend(nonStaging, dig);
                                        }
                                    }
                                }
                                else if (!string.IsNullOrEmpty(clipText))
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
                if (timerBoosted) { try { timeEndPeriod(1); } catch { } }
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
                    if (virtualDisplayRequested && (_physicalDisplayAdapted || _dpiScaleAdapted))
                    {
                        try { Thread.Sleep(250); } catch { }
                    }
                }
                if (_physicalDisplayAdapted)
                {
                    _physicalDisplayAdapted = false;
                    try { WinStreamVirtualDisplayManager.RestorePhysicalDisplayResolution(msg => _logger.LogInformation("{Msg}", msg)); } catch { }
                }
                if (_dpiScaleAdapted)
                {
                    _dpiScaleAdapted = false;
                    try { WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(msg => _logger.LogInformation("{Msg}", msg)); } catch { }
                }
                _injector.ReleaseAllInputs();
                _clipFileReceiver.Dispose();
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
                        // 持锁后使用会话生命周期 token 原子写完一整行 JSON，绝不在写到一半时被 2 秒超时截断撕裂控制流！
                        await stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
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
        /// 可靠大载荷控制发送（供被控端剪贴板文件分块同步使用）：
        /// 取消 2 秒短超时避免静默丢块；等锁阶段响应单次传输取消，持锁后原子写完一整行 JSON。
        /// </summary>
        private async Task SendReliableControlJsonAsync(object payload, CancellationToken ct)
        {
            if (_disposed || _cts.IsCancellationRequested)
                throw new IOException("WinStream 被控会话已关闭。");
            var stream = _controlStream ?? throw new IOException("WinStream 可靠控制流未就绪。");
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
            await _controlWriteLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
            try
            {
                var frame = new byte[json.Length + 1];
                json.CopyTo(frame, 0);
                frame[^1] = (byte)'\n';
                await stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
            }
            finally { _controlWriteLock.Release(); }
        }

        private void StartClipboardFileSend(IReadOnlyList<string> clipFiles, string digest)
        {
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var prev = Interlocked.Exchange(ref _clipFileSendCts, nextCts);
            try { prev?.Cancel(); prev?.Dispose(); } catch { }
            var ct = nextCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _clipFileSendGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var fileStream = Volatile.Read(ref _fileStream);
                        if (fileStream is not null)
                        {
                            await RemoteFlow.Core.Sessions.ClipboardFileStreamCodec.SendFilesBinaryAsync(
                                clipFiles,
                                fileStream,
                                _fileWriteLock,
                                onProgress: null,
                                ct: ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await RemoteFlow.Core.Sessions.ClipboardFileSender.SendFilesAsync(
                                clipFiles,
                                (obj, token) => SendReliableControlJsonAsync(obj, token),
                                onProgress: null,
                                ct: ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _clipFileSendGate.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (string.Equals(_lastClipDigest, digest, StringComparison.Ordinal))
                        _lastClipDigest = null;
                    _logger.LogWarning(ex, "WinStream 被控端剪贴板文件同步失败（会话 {SessionId}）", _sessionId);
                }
            }, CancellationToken.None);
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

        private byte[]? _patchSnapBuf;
        private long _cachedWtsCheckTicks;
        private bool _cachedWtsDisconnected;
        private long _cachedDesktopCheckTicks;
        private bool _cachedDesktopInaccessible;

        private bool IsCurrentWtsSessionDisconnectedCached()
        {
            var now = Environment.TickCount64;
            if (_cachedWtsCheckTicks != 0 && now - _cachedWtsCheckTicks < 200)
                return _cachedWtsDisconnected;
            _cachedWtsDisconnected = IsCurrentWtsSessionDisconnected();
            _cachedWtsCheckTicks = now;
            return _cachedWtsDisconnected;
        }

        private bool IsInputDesktopInaccessibleCached()
        {
            var now = Environment.TickCount64;
            if (_cachedDesktopCheckTicks != 0 && now - _cachedDesktopCheckTicks < 200)
                return _cachedDesktopInaccessible;
            _cachedDesktopInaccessible = IsInputDesktopInaccessible();
            _cachedDesktopCheckTicks = now;
            return _cachedDesktopInaccessible;
        }

        private int _cachedMonitorRefreshHz = 60;
        private string? _cachedMonitorRefreshDevice;
        private long _cachedMonitorRefreshTicks;

        private int QueryMonitorRefreshHz(string? deviceName)
        {
            var now = Environment.TickCount64;
            if (_cachedMonitorRefreshTicks != 0
                && string.Equals(_cachedMonitorRefreshDevice, deviceName, StringComparison.OrdinalIgnoreCase)
                && now - _cachedMonitorRefreshTicks < 2000)
            {
                return _cachedMonitorRefreshHz;
            }
            var hz = 60;
            try
            {
                var dm = new DisplayDevMode { dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<DisplayDevMode>() };
                if (EnumDisplaySettingsW(string.IsNullOrWhiteSpace(deviceName) ? null : deviceName, -1 /* ENUM_CURRENT_SETTINGS */, ref dm)
                    && dm.dmDisplayFrequency is >= 30 and <= 360)
                {
                    hz = (int)dm.dmDisplayFrequency;
                }
            }
            catch { }
            _cachedMonitorRefreshHz = hz;
            _cachedMonitorRefreshDevice = deviceName;
            _cachedMonitorRefreshTicks = now;
            return hz;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct DisplayDevMode
        {
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public ushort dmSpecVersion;
            public ushort dmDriverVersion;
            public ushort dmSize;
            public ushort dmDriverExtra;
            public uint dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public uint dmDisplayOrientation;
            public uint dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel;
            public uint dmPelsWidth;
            public uint dmPelsHeight;
            public uint dmDisplayFlags;
            public uint dmDisplayFrequency;
            public uint dmICMMethod;
            public uint dmICMIntent;
            public uint dmMediaType;
            public uint dmDitherType;
            public uint dmReserved1;
            public uint dmReserved2;
            public uint dmPanningWidth;
            public uint dmPanningHeight;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DisplayDevMode lpDevMode);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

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
            if (_fileReadLoop is not null)
            {
                try { await _fileReadLoop.ConfigureAwait(false); } catch { }
            }
            var fStream = Interlocked.Exchange(ref _fileStream, null);
            if (fStream is not null)
            {
                try { fStream.Dispose(); } catch { }
            }
            var stream = Interlocked.Exchange(ref _controlStream, null);
            if (stream is not null)
            {
                try { stream.Dispose(); } catch { }
            }
            var clipCts = Interlocked.Exchange(ref _clipFileSendCts, null);
            try { clipCts?.Cancel(); clipCts?.Dispose(); } catch { }
            _fileReceiver.Dispose();
            _clipFileReceiver.Dispose();
            _fileWriteLock.Dispose();
            if (_dpiScaleAdapted)
            {
                _dpiScaleAdapted = false;
                WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(msg => _logger.LogInformation("{Msg}", msg));
            }
            _virtualMic.Dispose();
            _injector.ReleaseAllInputs();
            _cts.Dispose();
        }
    }
}
