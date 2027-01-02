using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// 运行在物理控制台会话（<c>WTSGetActiveConsoleSessionId</c>）内的 <c>NT AUTHORITY\SYSTEM</c> 特权采集与输入 Worker：
/// • 仅在主进程接入本机 Named Pipe 并请求抓屏时才创建采集器（平时 0% CPU / 0% GPU）；
/// • 通过 <c>OpenInputDesktop + SetThreadDesktop</c> 动态跟随 <c>Default ↔ Winlogon</c>（锁屏 / UAC 安全桌面）；
/// • 注入键鼠与 <c>SendSAS(Ctrl+Alt+Del)</c> 不受 UIPI 与锁屏隔离限制，彻底解决 RDP 断开锁屏、普通锁屏、UAC 弹窗与管理员游戏拦截。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WinStreamConsoleWorker
{
    private const uint DesktopAllAccess = 0x000F01FF;
    private const int UoiName = 2;
    private const uint Srccopy = 0x00CC0020;
    private const uint Captureblt = 0x40000000;
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint WmPowerBroadcast = 0x0218;
    private const long PbtPowerSettingChange = 0x8013;
    private const uint WmWtsSessionChange = 0x02B1;
    private const int WtsConsoleDisconnect = 0x2;
    private const int WtsSessionLogoff = 0x6;
    private const int NotifyForThisSession = 0;

    // 防止 GC 回收回调委托。
    private static ConsoleCtrlHandlerDelegate? _ctrlHandler;
    private static WndProcDelegate? _wndProc;
    // 当前物理合盖状态：-1=未知/无合盖（台式机），0=合盖，1=开盖（由 GUID_LIDSWITCH_STATE_CHANGE 实时推送）。
    private static int _lidState = -1;
    private static int _activePipeClients;
    // 由采集/输入线程的 ThreadDesktopTracker 持续维护的当前输入桌面安全状态。
    // 线程池线程调用 OpenInputDesktop 判定桌面不可靠（无桌面关联时可能误判 Winlogon），故优先使用该缓存。
    private static volatile bool _workerDesktopKnown;
    private static volatile bool _workerInputSecure;
    private static long _workerDesktopUpdatedTick;

    public static int Run(Action<string>? log = null)
    {
        void Log(string msg) => log?.Invoke($"[Worker/S{Process.GetCurrentProcess().SessionId}] {msg}");

        // 安全守卫：仅允许 SYSTEM 服务拉起运行，拒绝普通用户手工直接运行。
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!identity.IsSystem)
            {
                Log("拒绝运行：当前进程非 NT AUTHORITY\\SYSTEM。");
                return 5;
            }
        }

        // 启用 Per-Monitor V2 DPI 感知，确保锁屏与高分屏 BitBlt/DXGI 输出真实物理像素尺寸而非 96DPI 缩放尺寸。
        try { SetProcessDpiAwarenessContext(new IntPtr(-4) /* DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 */); } catch { }

        // 关键防 LSM 死锁守卫：一旦本临时登录会话收到注销/断开控制台通知（例如锁屏输入密码后 Windows 将把旧 RDP 会话切回控制台），
        // 必须在 1ms 内立即退出进程释放所有桌面与 GDI/DXGI 句柄，绝不阻塞 Windows 本地会话管理器（LSM）！
        StartSessionExitWatcher(Log);

        using var shm = WinStreamSharedMemory.CreateWritable();
        if (shm is null)
        {
            Log($"创建共享内存失败（err={Marshal.GetLastWin32Error()}）");
            return 10;
        }

        Log("特权控制台 Worker 已就绪，等待本机主进程接入…");
        var security = WinStreamBrokerProtocol.CreateLocalOnlyPipeSecurity();
        var consecutivePipeErrors = 0;
        string? lastPipeErrorMsg = null;

        while (true)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    WinStreamBrokerProtocol.PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 64 * 1024,
                    outBufferSize: 64 * 1024,
                    security);

                consecutivePipeErrors = 0;
                lastPipeErrorMsg = null;
                pipe.WaitForConnection();
                Log("主进程已连接特权控制台管道");
                Interlocked.Increment(ref _activePipeClients);
                try
                {
                    ServeSingleClient(pipe, shm, Log);
                }
                finally
                {
                    Interlocked.Decrement(ref _activePipeClients);
                }
                Log("主进程已断开特权控制台管道，恢复零占用待机");
            }
            catch (Exception ex)
            {
                consecutivePipeErrors++;
                if (!string.Equals(lastPipeErrorMsg, ex.Message, StringComparison.Ordinal) || consecutivePipeErrors == 1 || consecutivePipeErrors % 20 == 0)
                {
                    lastPipeErrorMsg = ex.Message;
                    var suffix = consecutivePipeErrors > 1 ? $"（连续第 {consecutivePipeErrors} 次）" : string.Empty;
                    Log($"管道循环异常：{ex.Message}{suffix}");
                }
                var backoffMs = consecutivePipeErrors switch
                {
                    <= 3 => 400,
                    <= 10 => 1000,
                    _ => 2000,
                };
                Thread.Sleep(backoffMs);
            }
            finally
            {
                try { pipe?.Dispose(); } catch { }
            }
        }
    }

    private static void ServeSingleClient(NamedPipeServerStream pipe, WinStreamSharedMemory shm, Action<string> log)
    {
        using var sessionCts = new CancellationTokenSource();
        var writeLock = new SemaphoreSlim(1, 1);
        var inputQueue = new BlockingCollection<byte[]>(boundedCapacity: 512);
        var displayQueue = new BlockingCollection<Action>(boundedCapacity: 64);
        var frameAckEvent = new AutoResetEvent(initialState: true);

        var captureActive = 0; // 0 = 仅接管输入，1 = 正在抓屏
        var requestedDisplay = 0;
        var targetFps = 30;
        var preferredWidth = 1920;
        var preferredHeight = 1080;
        var displayChanged = 0;
        var virtualDisplayActive = WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled() ? 1 : 0;

        void SendPacket(byte[] packet)
        {
            if (sessionCts.IsCancellationRequested) return;
            try
            {
                writeLock.Wait(sessionCts.Token);
                try
                {
                    pipe.Write(packet, 0, packet.Length);
                    pipe.Flush();
                }
                finally { writeLock.Release(); }
            }
            catch
            {
                try { sessionCts.Cancel(); } catch { }
            }
        }

        var lastConsoleClipSeq = unchecked((int)WinStreamHostClipboard.GetSequenceNumber());

        // 独立输入线程（纯 Win32 线程、零窗口对象，可随时 SetThreadDesktop 切入 Winlogon 锁屏 / UAC 安全桌面）
        var inputThread = new Thread(() =>
        {
            var injector = new Win32InputInjector();
            if (injector.TryConnectVirtualHid())
                log("已接入 FakerInput 硬件级虚拟 HID 键鼠驱动（零 LLKHF_INJECTED，游戏反作弊兼容）。");
            else
                log("FakerInput 虚拟 HID 驱动暂未就绪，键鼠注入将使用特权 SendInput 并在驱动就绪后自动切入 HID。");
            injector.UipiBlocked += () => log($"SendInput 键盘/鼠标注入返回 0（err={injector.LastSendInputError}，可能被目标安全策略或反作弊过滤）");
            var desktopState = new ThreadDesktopTracker(log);
            long lastDesktopSyncMs = 0;
            long lastMonitorsRefreshMs = 0;
            int lastMonitorIdx = -1;
            IReadOnlyList<WindowsMonitorInfo>? cachedMonitors = null;
            try
            {
                foreach (var msg in inputQueue.GetConsumingEnumerable(sessionCts.Token))
                {
                    if (msg.Length == 0) continue;
                    var nowInputMs = Environment.TickCount64;
                    // 输入线程按 150ms 节流同步当前输入桌面（避免 1000Hz 鼠标每包执行 3 次 Win32 桌面调用）。
                    if (lastDesktopSyncMs == 0 || nowInputMs - lastDesktopSyncMs >= 150)
                    {
                        desktopState.SyncToCurrentInputDesktop();
                        lastDesktopSyncMs = nowInputMs;
                    }

                    switch (msg[0])
                    {
                        case WinStreamBrokerProtocol.MsgInjectRelativeMouse when msg.Length >= 10:
                        {
                            var dx = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(1, 2));
                            var dy = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(3, 2));
                            var mask = msg[5];
                            var edge = msg[6];
                            var wheel = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(7, 2));
                            var hasMove = msg[9] != 0;
                            injector.InjectRelativeMouse(dx, dy, mask, edge, wheel, hasMove);
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgInjectAbsoluteMouse when msg.Length >= 10:
                        {
                            var reqIdx = Volatile.Read(ref requestedDisplay);
                            if (cachedMonitors is null || reqIdx != lastMonitorIdx || nowInputMs - lastMonitorsRefreshMs >= 1000)
                            {
                                cachedMonitors = DxgiScreenCapture.EnumerateMonitors();
                                lastMonitorIdx = reqIdx;
                                lastMonitorsRefreshMs = nowInputMs;
                            }
                            var mon = reqIdx >= 0 && reqIdx < cachedMonitors.Count
                                ? cachedMonitors[reqIdx]
                                : (cachedMonitors.Count > 0
                                    ? cachedMonitors[0]
                                    : new WindowsMonitorInfo(0, "PRIMARY", 0, 0, Math.Max(640, GetSystemMetrics(0)), Math.Max(480, GetSystemMetrics(1)), true));
                            if (mon.Width <= 0 || mon.Height <= 0)
                            {
                                mon = new WindowsMonitorInfo(0, "PRIMARY", 0, 0, Math.Max(640, GetSystemMetrics(0)), Math.Max(480, GetSystemMetrics(1)), true);
                            }
                            var nx = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(1, 2));
                            var ny = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(3, 2));
                            var mask = msg[5];
                            var edge = msg[6];
                            var wheel = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(7, 2));
                            var hasMove = msg[9] != 0;
                            injector.InjectAbsoluteMouse(nx, ny, mask, edge, wheel, hasMove, mon.Left, mon.Top, mon.Width, mon.Height);
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgInjectHorizontalWheel when msg.Length >= 3:
                        {
                            var wheel = BinaryPrimitives.ReadInt16LittleEndian(msg.AsSpan(1, 2));
                            injector.InjectHorizontalWheel(wheel);
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgInjectKeyboard when msg.Length >= 5:
                        {
                            var sc = BinaryPrimitives.ReadUInt16LittleEndian(msg.AsSpan(1, 2));
                            var ext = msg[3] != 0;
                            var up = msg[4] != 0;
                            injector.InjectKeyboard(sc, ext, up);
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgInjectUnicodeText when msg.Length >= 2:
                        {
                            var text = Encoding.UTF8.GetString(msg, 1, msg.Length - 1);
                            injector.InjectUnicodeText(text);
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgReleaseAllInputs:
                            injector.ReleaseAllInputs();
                            break;
                        case WinStreamBrokerProtocol.MsgSendCtrlAltDel:
                            try
                            {
                                SendSAS(asUser: false);
                                log("已触发系统级 SendSAS (Ctrl+Alt+Del)");
                            }
                            catch (Exception ex)
                            {
                                log($"SendSAS 失败：{ex.Message}");
                            }
                            break;
                        case WinStreamBrokerProtocol.MsgWriteClipboardText when msg.Length > 1:
                        {
                            if (!desktopState.IsSecureDesktop)
                            {
                                var clipText = System.Text.Encoding.UTF8.GetString(msg, 1, msg.Length - 1);
                                if (WinStreamHostClipboard.TryWriteText(clipText, out _))
                                    Volatile.Write(ref lastConsoleClipSeq, unchecked((int)WinStreamHostClipboard.GetSequenceNumber()));
                            }
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgWriteClipboardImage when msg.Length > 33:
                        {
                            if (!desktopState.IsSecureDesktop)
                            {
                                var png = msg[1..];
                                if (WinStreamHostClipboard.TryWriteImagePng(png, out _))
                                    Volatile.Write(ref lastConsoleClipSeq, unchecked((int)WinStreamHostClipboard.GetSequenceNumber()));
                            }
                            break;
                        }
                        case WinStreamBrokerProtocol.MsgWriteClipboardFiles when msg.Length > 1:
                        {
                            if (!desktopState.IsSecureDesktop)
                            {
                                var joined = System.Text.Encoding.UTF8.GetString(msg, 1, msg.Length - 1);
                                var paths = joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                if (paths.Length > 0 && WinStreamHostClipboard.TryWriteFileDropList(paths, out _))
                                    Volatile.Write(ref lastConsoleClipSeq, unchecked((int)WinStreamHostClipboard.GetSequenceNumber()));
                            }
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log($"输入线程异常：{ex.Message}"); }
            finally
            {
                try { injector.Dispose(); } catch { }
                desktopState.Dispose();
            }
        })
        { IsBackground = true, Name = "WinStream-Broker-Input" };
        inputThread.Start();

        // 独立串行显示管理线程：确保虚拟屏启停、分辨率与 DPI 调整严格按接收顺序执行，
        // 且会话断开时等待在途显示操作排空后再做最终还原与资源释放，彻底杜绝乱序竞态与释放后写入。
        var displayThread = new Thread(() =>
        {
            try
            {
                foreach (var work in displayQueue.GetConsumingEnumerable(sessionCts.Token))
                {
                    if (sessionCts.IsCancellationRequested) break;
                    try { work(); }
                    catch (Exception ex) { log($"显示设置任务异常：{ex.Message}"); }
                }
            }
            catch (OperationCanceledException) { }
        })
        { IsBackground = true, Name = "WinStream-Broker-Display" };
        displayThread.Start();

        // 独立剪贴板监测线程（运行在用户控制台会话桌面中，解决 Session 0 服务无法访问用户桌面剪贴板的问题）
        var clipThread = new Thread(() =>
        {
            var clipDesktop = new ThreadDesktopTracker(log);
            try
            {
                while (!sessionCts.IsCancellationRequested)
                {
                    Thread.Sleep(250);
                    if (sessionCts.IsCancellationRequested) break;
                    clipDesktop.SyncToCurrentInputDesktop();
                    if (clipDesktop.IsSecureDesktop) continue;

                    var curSeq = unchecked((int)WinStreamHostClipboard.GetSequenceNumber());
                    if (curSeq == Volatile.Read(ref lastConsoleClipSeq)) continue;

                    var (opened, clipText, clipPng, clipFiles) = WinStreamHostClipboard.TryReadClipboard();
                    if (!opened) continue;
                    Volatile.Write(ref lastConsoleClipSeq, curSeq);

                    if (clipFiles is { Count: > 0 })
                    {
                        var joined = string.Join('\n', clipFiles);
                        var utf8 = System.Text.Encoding.UTF8.GetBytes(joined);
                        if (utf8.Length is > 0 and <= 64 * 1024)
                            SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgClipboardFilesChanged, utf8));
                    }
                    else if (!string.IsNullOrEmpty(clipText))
                    {
                        var utf8 = System.Text.Encoding.UTF8.GetBytes(clipText);
                        if (utf8.Length is > 0 and <= WinStreamHostClipboard.MaxTextBytes)
                            SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgClipboardTextChanged, utf8));
                    }
                    else if (clipPng is { Length: > 32 and <= WinStreamHostClipboard.MaxImageBytes })
                    {
                        SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgClipboardImageChanged, clipPng));
                    }
                }
            }
            catch { }
            finally
            {
                clipDesktop.Dispose();
            }
        })
        { IsBackground = true, Name = "WinStream-Broker-Clipboard" };
        clipThread.Start();

        // 独立采集线程（按需启动：仅 captureActive == 1 时分配采集器并推帧，平时休眠零开销）
        var captureThread = new Thread(() =>
        {
            var desktopState = new ThreadDesktopTracker(log);
            DxgiScreenCapture? capture = null;
            var frameSeq = 0;
            var lastHeartbeatMs = 0L;
            var sw = Stopwatch.StartNew();

            try
            {
                while (!sessionCts.IsCancellationRequested)
                {
                    if (Volatile.Read(ref captureActive) == 0)
                    {
                        if (capture is not null)
                        {
                            capture.Dispose();
                            capture = null;
                        }
                        if (sw.ElapsedMilliseconds - lastHeartbeatMs >= 1000)
                        {
                            lastHeartbeatMs = sw.ElapsedMilliseconds;
                            desktopState.SyncToCurrentInputDesktop();
                            SendHeartbeat(SendPacket, 1, Volatile.Read(ref requestedDisplay), desktopState.IsSecureDesktop);
                        }
                        Thread.Sleep(30);
                        continue;
                    }

                    var desktopSwitched = desktopState.SyncToCurrentInputDesktop();
                    if (desktopSwitched && capture is not null)
                    {
                        capture.Dispose();
                        capture = null;
                    }

                    var fps = Math.Clamp(Volatile.Read(ref targetFps), 10, 60);
                    var intervalMs = Math.Max(16, 1000 / fps);
                    var tickStart = sw.ElapsedMilliseconds;

                    CapturedFrame? frame;
                    int dispCount;
                    int activeDisp;

                    if (desktopState.IsSecureDesktop)
                    {
                        // 关键防 LSM 死锁设计：在 Winlogon 锁屏 / UAC 安全桌面下绝不创建 D3D11/DXGI 设备！
                        // 使用纯无状态单帧 GDI GetDC -> BitBlt -> 直写共享内存 -> ReleaseDC（省去 33MB 中间数组与二次拷贝）。
                        if (capture is not null)
                        {
                            capture.Dispose();
                            capture = null;
                        }
                        if (CaptureSecureDesktopDirectToShm(shm, frameAckEvent, out var secW, out var secH, out var secStride))
                        {
                            var secHeader = new byte[4 + 27];
                            BinaryPrimitives.WriteInt32LittleEndian(secHeader.AsSpan(0, 4), 27);
                            WinStreamBrokerProtocol.WriteFrameHeader(
                                secHeader.AsSpan(4, 27),
                                secW, secH, secStride,
                                displayCount: 1, activeDisplay: 0,
                                cursorHidden: false, isSecureDesktop: true,
                                frameSeq: ++frameSeq);
                            SendPacket(secHeader);
                        }
                        var secElapsed = (int)(sw.ElapsedMilliseconds - tickStart);
                        var secSleep = intervalMs - secElapsed;
                        if (secSleep > 1) Thread.Sleep(secSleep);
                        continue;
                    }
                    else
                    {
                        if (capture is null)
                        {
                            WakePhysicalDisplay();
                            capture = new DxgiScreenCapture(Volatile.Read(ref requestedDisplay));
                        }
                        else if (Interlocked.Exchange(ref displayChanged, 0) != 0)
                        {
                            capture.SwitchDisplay(Volatile.Read(ref requestedDisplay));
                        }

                        frame = capture.CaptureFrame(timeoutMs: intervalMs, forceReturnLastOnTimeout: true);
                        dispCount = Math.Max(1, capture.DisplayCount);
                        activeDisp = capture.ActiveMonitor.Index;
                    }

                    if (frame is { Width: > 0, Height: > 0 } f && (long)f.Stride * f.Height <= WinStreamBrokerProtocol.MaxFrameBytes)
                    {
                        // 等待主进程读完上一帧共享内存（最多等 120ms 防卡死），避免撕裂。
                        frameAckEvent.WaitOne(120);
                        var totalBytes = f.Stride * f.Height;
                        shm.WriteFrameBytes(f.BgraBuffer.AsSpan(0, totalBytes));

                        var header = new byte[4 + 27];
                        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), 27);
                        WinStreamBrokerProtocol.WriteFrameHeader(
                            header.AsSpan(4, 27),
                            f.Width, f.Height, f.Stride,
                            dispCount,
                            activeDisp,
                            f.CursorHidden,
                            desktopState.IsSecureDesktop,
                            ++frameSeq);
                        SendPacket(header);
                        lastHeartbeatMs = sw.ElapsedMilliseconds;
                    }
                    else if (sw.ElapsedMilliseconds - lastHeartbeatMs >= 1000)
                    {
                        lastHeartbeatMs = sw.ElapsedMilliseconds;
                        SendHeartbeat(SendPacket, dispCount, activeDisp, desktopState.IsSecureDesktop);
                    }

                    var spent = (int)(sw.ElapsedMilliseconds - tickStart);
                    if (spent < intervalMs)
                    {
                        Thread.Sleep(Math.Min(intervalMs - spent, 33));
                    }
                }
            }
            catch (Exception ex)
            {
                log($"采集线程异常：{ex.Message}");
            }
            finally
            {
                capture?.Dispose();
                desktopState.Dispose();
            }
        })
        { IsBackground = true, Name = "WinStream-Broker-Capture", Priority = ThreadPriority.AboveNormal };
        captureThread.Start();

        try
        {
            while (!sessionCts.IsCancellationRequested)
            {
                var msg = WinStreamBrokerProtocol.ReadMessageAsync(pipe, sessionCts.Token).AsTask().GetAwaiter().GetResult();
                if (msg is null || msg.Length == 0) break;

                switch (msg[0])
                {
                    case WinStreamBrokerProtocol.MsgStartCapture when msg.Length >= 9:
                        Volatile.Write(ref requestedDisplay, BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4)));
                        Volatile.Write(ref targetFps, BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(5, 4)));
                        if (msg.Length >= 17)
                        {
                            var pw = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(9, 4));
                            var ph = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(13, 4));
                            if (pw >= 800 && ph >= 480)
                            {
                                Volatile.Write(ref preferredWidth, pw);
                                Volatile.Write(ref preferredHeight, ph);
                            }
                        }
                        Interlocked.Exchange(ref displayChanged, 1);
                        frameAckEvent.Set();
                        Volatile.Write(ref captureActive, 1);
                        log($"开始控制台抓屏（display={requestedDisplay} fps={targetFps} pref={Volatile.Read(ref preferredWidth)}×{Volatile.Read(ref preferredHeight)}）");
                        break;

                    case WinStreamBrokerProtocol.MsgStopCapture:
                        Volatile.Write(ref captureActive, 0);
                        log("暂停控制台抓屏（回到仅输入零开销模式）");
                        break;

                    case WinStreamBrokerProtocol.MsgSwitchDisplay when msg.Length >= 5:
                        Volatile.Write(ref requestedDisplay, BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4)));
                        Interlocked.Exchange(ref displayChanged, 1);
                        break;

                    case WinStreamBrokerProtocol.MsgFrameAck:
                        frameAckEvent.Set();
                        break;

                    case WinStreamBrokerProtocol.MsgActivateVirtualDisplay when msg.Length >= 9:
                    {
                        var prefW = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4));
                        var prefH = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(5, 4));
                        var prefHz = msg.Length >= 13 ? BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(9, 4)) : 60;
                        displayQueue.TryAdd(() =>
                        {
                            // 安全红线：绝不在 Winlogon 锁屏/登录切换期间改动 PnP 显示驱动，防止触发 Windows LSM 4 分钟登录阻塞。
                            if (IsCurrentInputDesktopWinlogon())
                            {
                                log("当前处于 Winlogon 安全桌面，暂缓激活虚拟显示器（待解锁完成进入用户桌面后再启用）");
                                SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgVirtualDisplayResult, [0]));
                                return;
                            }
                            var ok = WinStreamVirtualDisplayManager.ActivateForRemoteSession(prefW, prefH, log, prefHz);
                            if (ok) Volatile.Write(ref virtualDisplayActive, 1);
                            SendPacket(WinStreamBrokerProtocol.BuildMessage(
                                WinStreamBrokerProtocol.MsgVirtualDisplayResult,
                                [ok ? (byte)1 : (byte)0]));
                        });
                        break;
                    }

                    case WinStreamBrokerProtocol.MsgDeactivateVirtualDisplay:
                        if (Interlocked.Exchange(ref virtualDisplayActive, 0) != 0
                            || WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                        {
                            displayQueue.TryAdd(() => WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(Volatile.Read(ref _lidState), log));
                        }
                        break;

                    case WinStreamBrokerProtocol.MsgResizeVirtualDisplay when msg.Length >= 9:
                    {
                        var rw = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4));
                        var rh = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(5, 4));
                        var rhz = msg.Length >= 13 ? BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(9, 4)) : 60;
                        displayQueue.TryAdd(() => WinStreamVirtualDisplayManager.TryResizeActiveVirtualDisplay(rw, rh, log, rhz));
                        break;
                    }

                    case WinStreamBrokerProtocol.MsgApplyDisplaySettings when msg.Length >= 21:
                    {
                        var dw = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(1, 4));
                        var dh = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(5, 4));
                        var dhz = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(9, 4));
                        var dscale = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(13, 4));
                        var didx = BinaryPrimitives.ReadInt32LittleEndian(msg.AsSpan(17, 4));
                        displayQueue.TryAdd(() =>
                        {
                            void ReplyDisplayResult(bool ok, bool changed, string summary)
                            {
                                var textBytes = string.IsNullOrEmpty(summary)
                                    ? Array.Empty<byte>()
                                    : System.Text.Encoding.UTF8.GetBytes(summary);
                                var payload = new byte[2 + textBytes.Length];
                                payload[0] = ok ? (byte)1 : (byte)0;
                                payload[1] = changed ? (byte)1 : (byte)0;
                                if (textBytes.Length > 0) Buffer.BlockCopy(textBytes, 0, payload, 2, textBytes.Length);
                                SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgDisplaySettingsResult, payload));
                            }

                            if (IsCurrentInputDesktopWinlogon())
                            {
                                log("当前处于 Winlogon 安全桌面，暂缓应用显示设置");
                                ReplyDisplayResult(false, false, "当前处于安全桌面，解锁后将自动应用显示设置");
                                return;
                            }

                            // 仅调缩放（保持远程默认分辨率）：直接对当前活动显示器应用 Windows CCD DPI 缩放。
                            if (dw < 800 || dh < 480)
                            {
                                if (dscale < 100)
                                {
                                    var restored = WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(log);
                                    ReplyDisplayResult(true, restored, restored ? "已恢复远程默认缩放" : string.Empty);
                                    return;
                                }

                                bool dpiOk;
                                bool dpiChanged;
                                if (WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                                {
                                    dpiOk = WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(dscale, out dpiChanged, log);
                                }
                                else
                                {
                                    dpiOk = WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(didx, dscale, out dpiChanged, log);
                                }
                                ReplyDisplayResult(dpiOk, dpiChanged,
                                    dpiOk ? $"远程缩放已设为 {dscale}%" : $"当前显示器暂不支持将缩放设为 {dscale}%");
                                return;
                            }

                            if (WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                            {
                                var resized = WinStreamVirtualDisplayManager.TryResizeActiveVirtualDisplay(dw, dh, log, dhz);
                                var dpiApplied = false;
                                var dpiChanged = false;
                                if (dscale >= 100)
                                {
                                    Thread.Sleep(250);
                                    dpiApplied = WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(dscale, out dpiChanged, log);
                                }
                                var scaleSuffix = dpiApplied ? $"，缩放 {dscale}%" : string.Empty;
                                ReplyDisplayResult(resized || dpiApplied, resized || dpiChanged,
                                    resized
                                        ? $"远程显示分辨率已设为 {dw} × {dh}{scaleSuffix}"
                                        : (dpiApplied ? $"远程缩放已设为 {dscale}%" : $"无法将虚拟显示器切换为 {dw} × {dh}"));
                            }
                            else if (WinStreamVirtualDisplayManager.TryApplyPhysicalDisplayResolution(didx, dw, dh, dhz, out var physSummary, out var physChanged, log))
                            {
                                var dpiChanged = false;
                                var dpiOk = false;
                                if (dscale >= 100)
                                {
                                    Thread.Sleep(200);
                                    dpiOk = WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(didx, dscale, out dpiChanged, log);
                                }
                                var msgText = !string.IsNullOrWhiteSpace(physSummary)
                                    ? (dpiOk ? $"{physSummary}，缩放 {dscale}%" : physSummary)
                                    : (dpiOk ? $"远程缩放已设为 {dscale}%" : string.Empty);
                                ReplyDisplayResult(true, physChanged || dpiChanged, msgText);
                            }
                            else
                            {
                                var vddOk = WinStreamVirtualDisplayManager.ActivateForRemoteSession(dw, dh, log, dhz);
                                if (vddOk)
                                {
                                    Volatile.Write(ref virtualDisplayActive, 1);
                                    var dpiOk = false;
                                    if (dscale >= 100)
                                    {
                                        Thread.Sleep(450);
                                        dpiOk = WinStreamVirtualDisplayManager.TryApplyVirtualDisplayDpiScale(dscale, out _, log);
                                    }
                                    // 仅回复一次 MsgDisplaySettingsResult(changed=true) 触发主进程单次 DXGI 重置，避免叠加 MsgVirtualDisplayResult 造成双次重建。
                                    var scaleSuffix = dpiOk ? $"，缩放 {dscale}%" : string.Empty;
                                    ReplyDisplayResult(true, true, $"远程显示分辨率已设为 {dw} × {dh}{scaleSuffix}（虚拟显示器）");
                                }
                                else if (dscale >= 100 && WinStreamVirtualDisplayManager.TryApplyDisplayDpiScale(didx, dscale, out var fallbackDpiChanged, log))
                                {
                                    // 物理屏不支持自定义分辨率且未启用虚拟屏时，仍独立完成系统 DPI 缩放，不让缩放一起失效。
                                    ReplyDisplayResult(true, fallbackDpiChanged, $"物理显示器不支持 {dw} × {dh}，已保留原生分辨率并将缩放设为 {dscale}%");
                                }
                                else
                                {
                                    ReplyDisplayResult(false, false, $"当前物理显示器不支持 {dw} × {dh}");
                                }
                            }
                        });
                        break;
                    }

                    case WinStreamBrokerProtocol.MsgQueryDisplaySettings:
                        SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgDisplaySettingsCapability, [1]));
                        break;

                    case WinStreamBrokerProtocol.MsgRestoreDisplaySettings:
                        displayQueue.TryAdd(() =>
                        {
                            if (IsCurrentInputDesktopWinlogon())
                            {
                                log("当前处于 Winlogon 安全桌面，暂缓恢复显示设置");
                                var deferredBytes = System.Text.Encoding.UTF8.GetBytes("当前处于安全桌面，解锁后将自动应用显示设置");
                                var deferredPayload = new byte[2 + deferredBytes.Length];
                                deferredPayload[0] = 0;
                                deferredPayload[1] = 0;
                                Buffer.BlockCopy(deferredBytes, 0, deferredPayload, 2, deferredBytes.Length);
                                SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgDisplaySettingsResult, deferredPayload));
                                return;
                            }
                            // 正确恢复顺序：必须先回收独占虚拟屏让物理屏重新上线，再还原物理分辨率与 DPI（否则物理源非活动会还原失败并丢快照）。
                            var r3 = false;
                            if (Interlocked.Exchange(ref virtualDisplayActive, 0) != 0
                                || WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                            {
                                r3 = WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(Volatile.Read(ref _lidState), log);
                                if (r3) Thread.Sleep(200);
                            }
                            var r2 = WinStreamVirtualDisplayManager.RestorePhysicalDisplayResolution(log);
                            var r1 = WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(log);
                            var textBytes = System.Text.Encoding.UTF8.GetBytes("已恢复远程默认显示设置");
                            var payload = new byte[2 + textBytes.Length];
                            payload[0] = 1;
                            payload[1] = (r1 || r2 || r3) ? (byte)1 : (byte)0;
                            Buffer.BlockCopy(textBytes, 0, payload, 2, textBytes.Length);
                            SendPacket(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgDisplaySettingsResult, payload));
                        });
                        break;

                    case WinStreamBrokerProtocol.MsgInjectRelativeMouse:
                    case WinStreamBrokerProtocol.MsgInjectAbsoluteMouse:
                    case WinStreamBrokerProtocol.MsgInjectHorizontalWheel:
                    case WinStreamBrokerProtocol.MsgInjectKeyboard:
                    case WinStreamBrokerProtocol.MsgInjectUnicodeText:
                    case WinStreamBrokerProtocol.MsgWriteClipboardText:
                    case WinStreamBrokerProtocol.MsgWriteClipboardImage:
                    case WinStreamBrokerProtocol.MsgWriteClipboardFiles:
                    case WinStreamBrokerProtocol.MsgReleaseAllInputs:
                    case WinStreamBrokerProtocol.MsgSendCtrlAltDel:
                        inputQueue.TryAdd(msg);
                        break;
                }
            }
        }
        catch { }
        finally
        {
            sessionCts.Cancel();
            frameAckEvent.Set();
            inputQueue.CompleteAdding();
            displayQueue.CompleteAdding();
            try { captureThread.Join(1500); } catch { }
            try { inputThread.Join(1500); } catch { }
            try { clipThread.Join(1500); } catch { }
            try { displayThread.Join(3500); } catch { }
            // 先回收独占虚拟屏让物理屏重新上线，再还原物理分辨率与 DPI。
            if (Interlocked.Exchange(ref virtualDisplayActive, 0) != 0
                || WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
            {
                // 稍等主进程释放 DXGI/D3D11 句柄避免 dxgkrnl 竞态；
                // 仅在物理屏已开盖/在线时才安全休眠虚拟屏，合盖时保持虚拟屏在线以根治 LSM 0xD0000001 4 分钟登录死锁。
                Thread.Sleep(150);
                if (WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(Volatile.Read(ref _lidState), log))
                    Thread.Sleep(200);
            }
            WinStreamVirtualDisplayManager.RestorePhysicalDisplayResolution(log);
            WinStreamVirtualDisplayManager.RestoreDisplayDpiScale(log);
            displayQueue.Dispose();
            inputQueue.Dispose();
            frameAckEvent.Dispose();
            writeLock.Dispose();
        }
    }

    private static void SendHeartbeat(Action<byte[]> send, int displayCount, int activeDisplay, bool isSecureDesktop)
    {
        Span<byte> payload = stackalloc byte[9];
        BinaryPrimitives.WriteInt32LittleEndian(payload[..4], displayCount);
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(4, 4), activeDisplay);
        payload[8] = isSecureDesktop ? (byte)1 : (byte)0;
        send(WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgHeartbeat, payload));
    }

    private static void WakePhysicalDisplay()
    {
        try
        {
            SetThreadExecutionState(0x00000001u | 0x00000002u);
            mouse_event(0x0001u, 0, 0, 0, UIntPtr.Zero);
        }
        catch { }
    }

    /// <summary>
    /// 锁屏 / UAC 安全桌面专用无状态 GDI 单帧抓取：
    /// 不创建 D3D11/DXGI 设备，且每帧 BitBlt 完成后立刻 ReleaseDC / DeleteDC / DeleteObject，
    /// 绝不在临时登录会话上持有任何显卡或窗口站持久句柄（根治本地会话管理器 LSM 阻止登录）。
    /// </summary>
    /// <summary>
    /// 锁屏 / UAC 安全桌面专用无状态 GDI 单帧直写共享内存：
    /// 不持有持久化 DC/GPU 句柄（零 LSM 阻塞），并直接将 DIB 像素写入共享内存，避免 33MB LOH 分配与二次拷贝。
    /// </summary>
    private static bool CaptureSecureDesktopDirectToShm(
        WinStreamSharedMemory shm,
        AutoResetEvent frameAckEvent,
        out int width,
        out int height,
        out int stride)
    {
        width = 0;
        height = 0;
        stride = 0;
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;

            var physW = GetDeviceCaps(screenDc, 118 /* DESKTOPHORZRES */);
            var physH = GetDeviceCaps(screenDc, 117 /* DESKTOPVERTRES */);
            var w = physW >= 640 ? physW : Math.Max(640, GetSystemMetrics(0));
            var h = physH >= 480 ? physH : Math.Max(480, GetSystemMetrics(1));
            var st = w * 4;
            var totalBytes = st * h;
            if (totalBytes <= 0 || totalBytes > WinStreamBrokerProtocol.MaxFrameBytes) return false;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return false;

            var bmi = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = w,
                Height = -h,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return false;

            var old = SelectObject(memDc, dib);
            try
            {
                if (!BitBlt(memDc, 0, 0, w, h, screenDc, 0, 0, Srccopy | Captureblt))
                    return false;
                frameAckEvent.WaitOne(120);
                shm.WriteFrameBytes(bits, totalBytes);
                width = w;
                height = h;
                stride = st;
                return true;
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static CapturedFrame? CaptureSecureDesktopStatelessGdi(ref byte[] buffer)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            // 使用 GetDeviceCaps(DESKTOPHORZRES/DESKTOPVERTRES) 获取真实物理帧缓冲尺寸，
            // 彻底杜绝高 DPI 缩放下 GetSystemMetrics 返回逻辑尺寸导致右下角与任务栏被裁切的问题。
            var physW = GetDeviceCaps(screenDc, 118 /* DESKTOPHORZRES */);
            var physH = GetDeviceCaps(screenDc, 117 /* DESKTOPVERTRES */);
            var w = physW >= 640 ? physW : Math.Max(640, GetSystemMetrics(0));
            var h = physH >= 480 ? physH : Math.Max(480, GetSystemMetrics(1));
            var stride = w * 4;
            var totalBytes = stride * h;
            if (totalBytes > WinStreamBrokerProtocol.MaxFrameBytes) return null;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = w,
                Height = -h,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;

            var old = SelectObject(memDc, dib);
            try
            {
                if (!BitBlt(memDc, 0, 0, w, h, screenDc, 0, 0, Srccopy | Captureblt))
                    return null;
                if (buffer.Length < totalBytes)
                    buffer = new byte[totalBytes];
                Marshal.Copy(bits, buffer, 0, totalBytes);
                return new CapturedFrame(buffer, w, h, stride, CursorHidden: false, IsDxgi: false);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>快速采样判定整帧是否纯黑（16×16 网格共 256 点，耗时 &lt; 0.01ms，用于检测合盖锁屏黑屏）。</summary>
    internal static bool IsFrameAllBlack(CapturedFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraBuffer.Length < frame.Stride * frame.Height)
            return true;
        var stepX = Math.Max(1, frame.Width / 16);
        var stepY = Math.Max(1, frame.Height / 16);
        var buf = frame.BgraBuffer;
        for (int y = stepY / 2; y < frame.Height; y += stepY)
        {
            var row = y * frame.Stride;
            for (int x = stepX / 2; x < frame.Width; x += stepX)
            {
                var i = row + x * 4;
                if (buf[i] > 6 || buf[i + 1] > 6 || buf[i + 2] > 6)
                    return false;
            }
        }
        return true;
    }

    private static bool IsCurrentInputDesktopWinlogon()
    {
        // 优先使用采集/输入线程近期同步的桌面状态（超过 1.5s 视为过期，改走实时探测，避免切屏瞬态滞留）。
        if (_workerDesktopKnown && Environment.TickCount64 - Volatile.Read(ref _workerDesktopUpdatedTick) <= 1500)
            return _workerInputSecure;
        var hDesk = OpenInputDesktop(0, false, DesktopAllAccess);
        if (hDesk == IntPtr.Zero) return true;
        try
        {
            var buf = new byte[256];
            if (!GetUserObjectInformationW(hDesk, UoiName, buf, (uint)buf.Length, out var needed) || needed < 2)
                return false;
            var name = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(needed, (uint)buf.Length)).TrimEnd('\0');
            return string.Equals(name, "Winlogon", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Screen-saver", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(hDesk);
        }
    }

    /// <summary>
    /// 启动会话退出/断开监听：监听 WM_QUERYENDSESSION / WM_ENDSESSION / WTS_CONSOLE_DISCONNECT /
    /// WTS_SESSION_LOGOFF / CTRL_LOGOFF_EVENT，以及轮询控制台会话 ID 变化；
    /// 一旦当前会话即将断开或注销，1ms 内立即自杀退场，绝不阻挡 Windows 本地会话管理器切换会话。
    /// </summary>
    private static void StartSessionExitWatcher(Action<string> log)
    {
        var mySessionId = Process.GetCurrentProcess().SessionId;

        _ctrlHandler = ctrlType =>
        {
            if (ctrlType is 5 /* CTRL_LOGOFF_EVENT */ or 6 /* CTRL_SHUTDOWN_EVENT */)
            {
                log($"收到控制台退出事件 ctrlType={ctrlType}，立即退出让出 LSM");
                Environment.Exit(0);
            }
            return false;
        };
        try { SetConsoleCtrlHandler(_ctrlHandler, true); } catch { }

        // 1. 后台每 100ms 检查本进程是否仍是活动物理控制台会话。
        var pollThread = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(100);
                var activeConsole = WTSGetActiveConsoleSessionId();
                if (activeConsole != 0xFFFFFFFF && activeConsole != (uint)mySessionId)
                {
                    log($"物理控制台已切换至会话 {activeConsole}（本 Worker 位于 {mySessionId}），立即退出");
                    Environment.Exit(0);
                }
            }
        })
        { IsBackground = true, Name = "WinStream-Worker-SessionPoll" };
        pollThread.Start();

        // 2. 独立隐藏消息窗口监听 WM_WTSSESSION_CHANGE 与 WM_QUERYENDSESSION。
        var msgThread = new Thread(() =>
        {
            try
            {
                _wndProc = (hwnd, msg, wParam, lParam) =>
                {
                    if (msg is WmQueryEndSession or WmEndSession)
                    {
                        log($"收到会话结束消息 msg=0x{msg:X}，立即退出释放句柄");
                        Environment.Exit(0);
                    }
                    else if (msg == WmWtsSessionChange)
                    {
                        var reason = (int)wParam;
                        if (reason is WtsConsoleDisconnect or WtsSessionLogoff)
                        {
                            log($"收到 WTS 会话切换通知 reason={reason}，立即退出释放桌面句柄");
                            Environment.Exit(0);
                        }
                    }
                    else if (msg == WmPowerBroadcast && wParam.ToInt64() == PbtPowerSettingChange && lParam != IntPtr.Zero)
                    {
                        if (WinStreamVirtualDisplayManager.TryParseLidPowerSetting(lParam, out var newLid))
                        {
                            var prevLid = Interlocked.Exchange(ref _lidState, newLid);
                            if (prevLid != newLid)
                            {
                                log($"笔记本合盖状态变更：{prevLid} -> {newLid}（0=合盖, 1=开盖）");
                            }
                            // 物理开盖且当前无远控会话在线时，自动回收合盖期间保持的虚拟显示器，无缝点亮笔记本自带屏（零幽灵副屏）！
                            if (newLid == 1 && prevLid == 0
                                && Volatile.Read(ref _activePipeClients) == 0
                                && WinStreamVirtualDisplayManager.IsVirtualDisplayEnabled())
                            {
                                _ = Task.Run(() =>
                                {
                                    Thread.Sleep(400);
                                    if (Volatile.Read(ref _activePipeClients) == 0 && Volatile.Read(ref _lidState) == 1)
                                    {
                                        WinStreamVirtualDisplayManager.DeactivateAfterRemoteSession(lidState: 1, log);
                                    }
                                });
                            }
                        }
                    }
                    return DefWindowProcW(hwnd, msg, wParam, lParam);
                };

                var clsName = $"RFWinStreamWatch_{Environment.ProcessId}";
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = _wndProc,
                    lpszClassName = clsName,
                };
                if (RegisterClassExW(ref wc) == 0) return;

                var hwnd = CreateWindowExW(0, clsName, string.Empty, 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return;

                WTSRegisterSessionNotification(hwnd, NotifyForThisSession);
                var lidGuid = WinStreamVirtualDisplayManager.GuidLidSwitchStateChange;
                RegisterPowerSettingNotification(hwnd, ref lidGuid, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
                while (GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0)
                {
                    DispatchMessageW(ref m);
                }
            }
            catch { }
        })
        { IsBackground = true, Name = "WinStream-Worker-MsgPump" };
        msgThread.Start();
    }

    /// <summary>跟踪并动态绑定当前线程到活动输入桌面（Default / Winlogon 锁屏 / UAC 安全桌面）。</summary>
    private sealed class ThreadDesktopTracker(Action<string> log) : IDisposable
    {
        private static string _lastLoggedGlobalDesktop = string.Empty;
        private IntPtr _currentDesktop;
        private string _currentName = string.Empty;

        public bool IsSecureDesktop =>
            string.Equals(_currentName, "Winlogon", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_currentName, "Screen-saver", StringComparison.OrdinalIgnoreCase);

        public bool SyncToCurrentInputDesktop()
        {
            var hDesk = OpenInputDesktop(0, false, DesktopAllAccess);
            if (hDesk == IntPtr.Zero)
            {
                // 锁屏/UAC 切换瞬间 OpenInputDesktop 可能短暂失败，立即保守标为安全桌面防止误动 PnP 驱动。
                _workerDesktopKnown = true;
                _workerInputSecure = true;
                Volatile.Write(ref _workerDesktopUpdatedTick, Environment.TickCount64);
                return false;
            }

            var name = GetDesktopName(hDesk);
            var isSec = string.Equals(name, "Winlogon", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Screen-saver", StringComparison.OrdinalIgnoreCase);
            _workerDesktopKnown = true;
            _workerInputSecure = isSec;
            Volatile.Write(ref _workerDesktopUpdatedTick, Environment.TickCount64);

            if (!string.IsNullOrEmpty(name) && string.Equals(name, _currentName, StringComparison.OrdinalIgnoreCase))
            {
                CloseDesktop(hDesk);
                return false;
            }

            if (!SetThreadDesktop(hDesk))
            {
                CloseDesktop(hDesk);
                return false;
            }

            var prev = _currentDesktop;
            _currentDesktop = hDesk;
            _currentName = name;
            if (prev != IntPtr.Zero) CloseDesktop(prev);
            var prevGlobal = Interlocked.Exchange(ref _lastLoggedGlobalDesktop, name);
            if (!string.Equals(prevGlobal, name, StringComparison.OrdinalIgnoreCase))
                log($"输入桌面已切换：{(string.IsNullOrEmpty(prevGlobal) ? "<init>" : prevGlobal)} -> {name}");
            return true;
        }

        private static string GetDesktopName(IntPtr hDesk)
        {
            var buf = new byte[256];
            if (!GetUserObjectInformationW(hDesk, UoiName, buf, (uint)buf.Length, out var needed) || needed < 2)
                return string.Empty;
            return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(needed, (uint)buf.Length)).TrimEnd('\0');
        }

        public void Dispose()
        {
            if (_currentDesktop != IntPtr.Zero)
            {
                CloseDesktop(_currentDesktop);
                _currentDesktop = IntPtr.Zero;
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(
        IntPtr hObj, int nIndex, [Out] byte[] pvInfo, uint nLength, out uint lpnLengthNeeded);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("sas.dll")]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private delegate bool ConsoleCtrlHandlerDelegate(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, bool add);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);
}
