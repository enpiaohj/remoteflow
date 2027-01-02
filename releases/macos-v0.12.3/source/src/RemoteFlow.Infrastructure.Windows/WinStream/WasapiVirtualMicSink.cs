using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 被控端虚拟麦克风接收器（WASAPI 共享模式直写虚拟回环播放端 + IPolicyConfig 自动切换/还原默认录音设备）：
/// <list type="bullet">
///   <item>自动识别主流已签名 Windows 虚拟音频回环驱动（优先 <c>VB-CABLE</c>，亦兼容 <c>Hi-Fi Cable</c> / <c>VoiceMeeter</c> / <c>Virtual Audio Cable</c>）；</item>
///   <item>仅向虚拟回环设备的播放端（如 <c>CABLE Input</c>）直接写入解码后的 PCM，从不更改系统默认播放扬声器，
///         与 <see cref="WasapiAudioLoopbackCapturer"/> 物理隔离，彻底避免远程回声；</item>
///   <item>启用时保存并自动将系统默认录音设备（<c>eConsole</c> 与 <c>eCommunications</c>）切换至虚拟回环录音端（如 <c>CABLE Output</c>），
///         关闭、断开会话或进程退出时自动还原原默认录音设备；</item>
///   <item>未安装驱动时支持按需下载官方 WHQL 签名 <c>VB-CABLE</c> 安装包、执行 SHA-256 完整性校验并提权静默安装，
///         同时保护系统原有默认扬声器不被安装包抢占。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiVirtualMicSink : IDisposable
{
    private const int DataFlowRender = 0;
    private const int DataFlowCapture = 1;
    private const int RoleConsole = 0;
    private const int RoleCommunications = 2;
    private const int DeviceStateActive = 0x00000001;
    private const int StgmRead = 0;
    private const int AudClntShareModeShared = 0;
    private const uint AudClntBufferFlagsSilent = 0x2;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;

    private const int RingCapacity = 16_384;       // ~341ms @ 48 kHz mono
    private const int MaxBufferedSamples = 4_800;  // 超过 100ms 丢弃最旧样本保持低延迟
    private const int TrimTargetSamples = 1_920;   // 回落至 40ms

    public const string VbCableDownloadUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip";
    public const string VbCableExpectedSha256 = "B950E39F01AF1D04EA623C8F6D8EB9B6EA5C477C637295FABF20631C85116BFB";

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static readonly object GlobalLock = new();
    private static string? _globalSavedCaptureConsoleId;
    private static string? _globalSavedCaptureCommId;
    private static int _globalActiveOwners;
    private static bool _globalInstallingDriver;
    private static bool _processExitHooked;

    private readonly ILogger _logger;
    private readonly object _stateLock = new();
    private readonly object _ringLock = new();
    private readonly float[] _ringBuffer = new float[RingCapacity];
    private readonly short[] _decodeScratch = new short[WinStreamAudioCodec.FrameSamplesPerChannel];
    private int _ringHead;
    private int _ringTail;
    private int _ringCount;

    private CancellationTokenSource? _renderCts;
    private Thread? _renderThread;
    private string _activeCaptureName = string.Empty;
    private bool _ownsGlobalCaptureSwitch;
    private volatile bool _running;
    private volatile bool _disposed;

    public WasapiVirtualMicSink(ILogger logger)
    {
        _logger = logger;
        EnsureProcessExitHook();
    }

    private static void EnsureProcessExitHook()
    {
        lock (GlobalLock)
        {
            if (_processExitHooked) return;
            _processExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreDefaultCaptureOnExit();
        }
    }

    public static void RestoreDefaultCaptureOnExit()
    {
        string? consoleId;
        string? commId;
        lock (GlobalLock)
        {
            consoleId = _globalSavedCaptureConsoleId;
            commId = _globalSavedCaptureCommId;
            _globalSavedCaptureConsoleId = null;
            _globalSavedCaptureCommId = null;
            _globalActiveOwners = 0;
        }
        if (!string.IsNullOrEmpty(consoleId)) TrySetDefaultEndpoint(consoleId, RoleConsole);
        if (!string.IsNullOrEmpty(commId)) TrySetDefaultEndpoint(commId, RoleCommunications);
    }

    public static string? FindInstalledVirtualMicName()
        => FindVirtualLoopbackPair()?.CaptureName;

    public (bool Ok, string DeviceName, string Message) Start()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return (false, string.Empty, "当前远程会话已结束。");
            if (_running)
                return (true, _activeCaptureName, string.Empty);

            var pair = FindVirtualLoopbackPair();
            if (pair is null)
            {
                return (
                    false,
                    string.Empty,
                    "远程 Windows 计算机尚未安装虚拟音频驱动程序（VB-CABLE）。请单击上方“安装虚拟音频驱动”完成安装。");
            }

            ResetRing();
            var cts = new CancellationTokenSource();
            var startedTcs = new TaskCompletionSource<(bool Ok, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => RenderLoop(pair.RenderId, pair.RenderName, startedTcs, cts.Token))
            {
                IsBackground = true,
                Name = "RemoteFlow.WinStream.VirtualMic",
                Priority = ThreadPriority.AboveNormal,
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();

            var init = startedTcs.Task.Wait(TimeSpan.FromSeconds(3))
                ? startedTcs.Task.Result
                : (Ok: false, Error: "初始化虚拟音频输出设备超时。");
            if (!init.Ok)
            {
                try { cts.Cancel(); } catch { }
                try { thread.Join(400); } catch { }
                cts.Dispose();
                return (false, string.Empty, init.Error);
            }

            _renderCts = cts;
            _renderThread = thread;
            _activeCaptureName = pair.CaptureName;
            _running = true;

            AcquireGlobalDefaultCaptureSwitch(pair.CaptureId);
            _ownsGlobalCaptureSwitch = true;
            _logger.LogInformation("WinStream 虚拟麦克风已启动：render=\"{Render}\" capture=\"{Capture}\"", pair.RenderName, pair.CaptureName);
            return (true, pair.CaptureName, string.Empty);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        bool shouldRestore;
        string prevName;

        lock (_stateLock)
        {
            _running = false;
            cts = _renderCts;
            _renderCts = null;
            thread = _renderThread;
            _renderThread = null;
            prevName = _activeCaptureName;
            _activeCaptureName = string.Empty;
            shouldRestore = _ownsGlobalCaptureSwitch;
            _ownsGlobalCaptureSwitch = false;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (thread is not null && thread.IsAlive)
        {
            try { thread.Join(500); } catch { }
        }
        cts?.Dispose();
        ResetRing();

        if (shouldRestore)
        {
            ReleaseGlobalDefaultCaptureSwitch();
            _logger.LogInformation("WinStream 虚拟麦克风已停止并还原原默认录音设备（原虚拟设备=\"{Name}\"）", prevName);
        }
    }

    public void EnqueueAdpcmPacket(ReadOnlySpan<byte> packet)
    {
        if (!_running || _disposed) return;
        if (!WinStreamAudioCodec.TryDecodeMonoMicFrame(packet, _decodeScratch, out _, out _))
            return;

        const int count = WinStreamAudioCodec.FrameSamplesPerChannel;
        lock (_ringLock)
        {
            if (_ringCount + count > MaxBufferedSamples)
            {
                int target = Math.Max(0, TrimTargetSamples - count);
                int drop = Math.Max(0, _ringCount - target);
                if (drop > 0)
                {
                    _ringHead = (_ringHead + drop) % RingCapacity;
                    _ringCount -= drop;
                }
            }

            for (int i = 0; i < count; i++)
            {
                float sample = _decodeScratch[i] / 32768f;
                if (_ringCount < RingCapacity)
                {
                    _ringBuffer[_ringTail] = sample;
                    _ringTail = (_ringTail + 1) % RingCapacity;
                    _ringCount++;
                }
                else
                {
                    _ringHead = (_ringHead + 1) % RingCapacity;
                    _ringBuffer[_ringTail] = sample;
                    _ringTail = (_ringTail + 1) % RingCapacity;
                }
            }
        }
    }

    public static async Task<(bool Ok, string DeviceName, string Message)> InstallVbCableDriverAsync(ILogger logger)
    {
        var existing = FindVirtualLoopbackPair();
        if (existing is not null)
            return (true, existing.CaptureName, $"虚拟音频驱动程序“{existing.CaptureName}”已就绪。");

        lock (GlobalLock)
        {
            if (_globalInstallingDriver)
                return (false, string.Empty, "正在安装虚拟音频驱动程序，请在远程画面中完成管理员身份验证。");
            _globalInstallingDriver = true;
        }

        string? workDir = null;
        try
        {
            // 安装前记录原有默认播放设备，防止 VB-CABLE 安装程序抢占默认扬声器导致无声。
            var savedRenderConsole = GetDefaultEndpointId(DataFlowRender, RoleConsole);
            var savedRenderComm = GetDefaultEndpointId(DataFlowRender, RoleCommunications);

            workDir = Path.Combine(Path.GetTempPath(), $"rf-vbcable-{Environment.ProcessId}-{Environment.TickCount64}");
            Directory.CreateDirectory(workDir);
            var zipPath = Path.Combine(workDir, "VBCABLE_Driver_Pack45.zip");

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("RemoteFlow/1.0");
                await using var respStream = await http.GetStreamAsync(VbCableDownloadUrl).ConfigureAwait(false);
                await using var fs = File.Create(zipPath);
                await respStream.CopyToAsync(fs).ConfigureAwait(false);
            }

            string actualSha;
            await using (var fs = File.OpenRead(zipPath))
            {
                actualSha = Convert.ToHexString(await SHA256.HashDataAsync(fs).ConfigureAwait(false));
            }
            if (!string.Equals(actualSha, VbCableExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("VB-CABLE 安装包 SHA-256 校验失败：actual={Actual}", actualSha);
                return (false, string.Empty, "驱动程序安装包的 SHA-256 完整性校验未通过，安装已中止。");
            }

            var extractDir = Path.Combine(workDir, "pack");
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            var setupExe = Path.Combine(extractDir, Environment.Is64BitOperatingSystem ? "VBCABLE_Setup_x64.exe" : "VBCABLE_Setup.exe");
            if (!File.Exists(setupExe))
                return (false, string.Empty, "驱动程序安装包不完整，未找到安装程序。");

            var isElevated = IsCurrentProcessElevated();
            var psi = new ProcessStartInfo
            {
                FileName = setupExe,
                Arguments = "-i -h",
                WorkingDirectory = extractDir,
                UseShellExecute = !isElevated,
                CreateNoWindow = isElevated,
            };
            if (!isElevated)
                psi.Verb = "runas";

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, "无法启动虚拟音频驱动程序安装程序。");

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var exitCode = proc.ExitCode;

            // 等待 Windows Audio 服务枚举新端点（最多 8 秒）
            VirtualMicPair? detected = null;
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                detected = FindVirtualLoopbackPair();
                if (detected is not null) break;
            }

            // 关键保护：还原原默认播放扬声器（避免 VB-CABLE 安装后把系统默认播放设备切到 CABLE Input）
            if (!string.IsNullOrEmpty(savedRenderConsole))
                TrySetDefaultEndpoint(savedRenderConsole, RoleConsole);
            if (!string.IsNullOrEmpty(savedRenderComm))
                TrySetDefaultEndpoint(savedRenderComm, RoleCommunications);

            if (detected is not null)
            {
                logger.LogInformation("WinStream 虚拟音频驱动安装成功并已就绪：{Name}", detected.CaptureName);
                return (true, detected.CaptureName, $"虚拟音频驱动程序“{detected.CaptureName}”已安装并就绪，现在可以启用远程麦克风重定向。");
            }

            if (exitCode == 0)
            {
                logger.LogInformation("VB-CABLE 安装完成（退出码 0），需要重启 Windows 激活虚拟音频端点");
                return (false, "VB-CABLE", "虚拟音频驱动程序“VB-CABLE”已安装完成。请重新启动远程 Windows 计算机以使音频设备生效。");
            }

            return (false, string.Empty, $"安装虚拟音频驱动程序失败（退出代码 {exitCode}）。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, string.Empty, "已取消安装虚拟音频驱动程序。");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "安装 VB-CABLE 虚拟音频驱动失败");
            return (false, string.Empty, $"无法安装虚拟音频驱动程序：{ex.Message}");
        }
        finally
        {
            lock (GlobalLock) _globalInstallingDriver = false;
            if (workDir is not null)
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }
    }

    private void RenderLoop(
        string renderDeviceId,
        string renderDeviceName,
        TaskCompletionSource<(bool Ok, string Error)> startedTcs,
        CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;

        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (enumType is null || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator en)
            {
                startedTcs.TrySetResult((false, "无法初始化 Windows 音频设备枚举器。"));
                return;
            }
            enumerator = en;

            int hr = enumerator.GetDevice(renderDeviceId, out device);
            if (hr < 0 || device is null)
            {
                startedTcs.TrySetResult((false, $"无法打开虚拟音频设备“{renderDeviceName}”（状态代码 0x{hr:X8}）。"));
                return;
            }

            var iid = IidIAudioClient;
            hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var acObj);
            if (hr < 0 || acObj is not IAudioClient ac)
            {
                startedTcs.TrySetResult((false, $"无法激活虚拟音频客户端（状态代码 0x{hr:X8}）。"));
                return;
            }
            audioClient = ac;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr < 0 || mixFormatPtr == IntPtr.Zero
                || !TryParseFormat(mixFormatPtr, out var dstRate, out var dstChannels, out var dstBits, out var isFloat))
            {
                startedTcs.TrySetResult((false, "虚拟音频设备混音格式不受支持。"));
                return;
            }

            // 60ms 共享模式缓冲，兼顾低延迟与抗抖动；若驱动拒绝则回退系统默认周期（0）。
            hr = audioClient.Initialize(AudClntShareModeShared, 0, 600_000, 0, mixFormatPtr, IntPtr.Zero);
            if (hr < 0)
                hr = audioClient.Initialize(AudClntShareModeShared, 0, 0, 0, mixFormatPtr, IntPtr.Zero);
            if (hr < 0)
            {
                startedTcs.TrySetResult((false, $"无法初始化虚拟音频渲染通道（状态代码 0x{hr:X8}）。"));
                return;
            }

            hr = audioClient.GetBufferSize(out var bufferFrames);
            if (hr < 0 || bufferFrames == 0)
            {
                startedTcs.TrySetResult((false, "无法读取虚拟音频缓冲区大小。"));
                return;
            }

            var renderIid = IidIAudioRenderClient;
            hr = audioClient.GetService(ref renderIid, out var rcObj);
            if (hr < 0 || rcObj is not IAudioRenderClient rc)
            {
                startedTcs.TrySetResult((false, $"无法获取虚拟音频渲染接口（状态代码 0x{hr:X8}）。"));
                return;
            }
            renderClient = rc;

            // 预填充静音后启动，避免首帧爆音
            if (renderClient.GetBuffer(bufferFrames, out var initBuf) >= 0 && initBuf != IntPtr.Zero)
                renderClient.ReleaseBuffer(bufferFrames, AudClntBufferFlagsSilent);

            hr = audioClient.Start();
            if (hr < 0)
            {
                startedTcs.TrySetResult((false, $"无法启动虚拟音频输出（状态代码 0x{hr:X8}）。"));
                return;
            }

            startedTcs.TrySetResult((true, string.Empty));

            double stepRatio = (double)WinStreamAudioCodec.SampleRate / dstRate;
            double srcPos = 0.0;
            float curSample = 0f;
            float nextSample = 0f;
            bool hasPair = false;
            uint targetChunkFrames = (uint)Math.Max(1, dstRate / 50); // 20ms

            while (!ct.IsCancellationRequested)
            {
                hr = audioClient.GetCurrentPadding(out var padding);
                if (hr < 0) break;

                uint avail = bufferFrames > padding ? bufferFrames - padding : 0;
                if (avail == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                uint framesToWrite = Math.Min(avail, targetChunkFrames);
                bool hasAudio;
                lock (_ringLock) hasAudio = _ringCount > 0;

                hr = renderClient.GetBuffer(framesToWrite, out var outPtr);
                if (hr < 0 || outPtr == IntPtr.Zero)
                {
                    Thread.Sleep(5);
                    continue;
                }

                if (!hasAudio)
                {
                    hasPair = false;
                    srcPos = 0.0;
                    renderClient.ReleaseBuffer(framesToWrite, AudClntBufferFlagsSilent);
                    Thread.Sleep(8);
                    continue;
                }

                WriteResampledFrames(
                    outPtr,
                    (int)framesToWrite,
                    dstChannels,
                    dstBits,
                    isFloat,
                    stepRatio,
                    ref srcPos,
                    ref curSample,
                    ref nextSample,
                    ref hasPair);
                renderClient.ReleaseBuffer(framesToWrite, 0);
                Thread.Sleep(5);
            }
        }
        catch (Exception ex)
        {
            startedTcs.TrySetResult((false, $"虚拟音频输出异常：{ex.Message}"));
        }
        finally
        {
            try { audioClient?.Stop(); } catch { }
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (renderClient is not null) try { Marshal.ReleaseComObject(renderClient); } catch { }
            if (audioClient is not null) try { Marshal.ReleaseComObject(audioClient); } catch { }
            if (device is not null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private void WriteResampledFrames(
        IntPtr outPtr,
        int frames,
        int dstChannels,
        int dstBits,
        bool isFloat,
        double stepRatio,
        ref double srcPos,
        ref float curSample,
        ref float nextSample,
        ref bool hasPair)
    {
        int bytesPerSample = dstBits / 8;
        int frameStride = dstChannels * bytesPerSample;

        lock (_ringLock)
        {
            if (Math.Abs(stepRatio - 1.0) < 0.0005)
            {
                // 48 kHz → 48 kHz 零重采样直通路径
                for (int f = 0; f < frames; f++)
                {
                    float s = PopSampleLocked();
                    WriteMonoToAllChannels(outPtr + f * frameStride, s, dstChannels, dstBits, isFloat);
                }
                return;
            }

            if (!hasPair)
            {
                curSample = PopSampleLocked();
                nextSample = PopSampleLocked();
                srcPos = 0.0;
                hasPair = true;
            }

            for (int f = 0; f < frames; f++)
            {
                while (srcPos >= 1.0)
                {
                    curSample = nextSample;
                    nextSample = PopSampleLocked();
                    srcPos -= 1.0;
                }
                float frac = (float)srcPos;
                float s = curSample + (nextSample - curSample) * frac;
                WriteMonoToAllChannels(outPtr + f * frameStride, s, dstChannels, dstBits, isFloat);
                srcPos += stepRatio;
            }
        }
    }

    private float PopSampleLocked()
    {
        if (_ringCount <= 0) return 0f;
        float s = _ringBuffer[_ringHead];
        _ringHead = (_ringHead + 1) % RingCapacity;
        _ringCount--;
        return s;
    }

    private static void WriteMonoToAllChannels(IntPtr dst, float sample, int channels, int bitsPerSample, bool isFloat)
    {
        float clamped = Math.Clamp(sample, -1f, 1f);
        if (isFloat && bitsPerSample == 32)
        {
            int bits = BitConverter.SingleToInt32Bits(clamped);
            for (int c = 0; c < channels; c++)
                Marshal.WriteInt32(dst, c * 4, bits);
        }
        else if (bitsPerSample == 16)
        {
            short v = (short)(clamped * 32767f);
            for (int c = 0; c < channels; c++)
                Marshal.WriteInt16(dst, c * 2, v);
        }
        else if (bitsPerSample == 32)
        {
            int v = (int)(clamped * int.MaxValue);
            for (int c = 0; c < channels; c++)
                Marshal.WriteInt32(dst, c * 4, v);
        }
        else if (bitsPerSample == 24)
        {
            int v = (int)(clamped * 8388607f);
            byte b0 = (byte)(v & 0xFF);
            byte b1 = (byte)((v >> 8) & 0xFF);
            byte b2 = (byte)((v >> 16) & 0xFF);
            for (int c = 0; c < channels; c++)
            {
                int off = c * 3;
                Marshal.WriteByte(dst, off, b0);
                Marshal.WriteByte(dst, off + 1, b1);
                Marshal.WriteByte(dst, off + 2, b2);
            }
        }
    }

    private void ResetRing()
    {
        lock (_ringLock)
        {
            _ringHead = 0;
            _ringTail = 0;
            _ringCount = 0;
        }
    }

    private static void AcquireGlobalDefaultCaptureSwitch(string virtualCaptureId)
    {
        lock (GlobalLock)
        {
            if (_globalActiveOwners == 0)
            {
                var curConsole = GetDefaultEndpointId(DataFlowCapture, RoleConsole);
                if (!string.IsNullOrEmpty(curConsole) && !string.Equals(curConsole, virtualCaptureId, StringComparison.OrdinalIgnoreCase))
                    _globalSavedCaptureConsoleId = curConsole;

                var curComm = GetDefaultEndpointId(DataFlowCapture, RoleCommunications);
                if (!string.IsNullOrEmpty(curComm) && !string.Equals(curComm, virtualCaptureId, StringComparison.OrdinalIgnoreCase))
                    _globalSavedCaptureCommId = curComm;
            }
            _globalActiveOwners++;
        }

        TrySetDefaultEndpoint(virtualCaptureId, RoleConsole);
        TrySetDefaultEndpoint(virtualCaptureId, RoleCommunications);
    }

    private static void ReleaseGlobalDefaultCaptureSwitch()
    {
        string? restoreConsole = null;
        string? restoreComm = null;
        lock (GlobalLock)
        {
            _globalActiveOwners = Math.Max(0, _globalActiveOwners - 1);
            if (_globalActiveOwners == 0)
            {
                restoreConsole = _globalSavedCaptureConsoleId;
                restoreComm = _globalSavedCaptureCommId;
                _globalSavedCaptureConsoleId = null;
                _globalSavedCaptureCommId = null;
            }
        }

        if (!string.IsNullOrEmpty(restoreConsole)) TrySetDefaultEndpoint(restoreConsole, RoleConsole);
        if (!string.IsNullOrEmpty(restoreComm)) TrySetDefaultEndpoint(restoreComm, RoleCommunications);
    }

    private sealed record VirtualMicPair(string RenderId, string RenderName, string CaptureId, string CaptureName);

    private static VirtualMicPair? FindVirtualLoopbackPair()
    {
        var renders = EnumerateEndpoints(DataFlowRender);
        var captures = EnumerateEndpoints(DataFlowCapture);
        if (renders.Count == 0 || captures.Count == 0) return null;

        // 优先级 1：VB-CABLE（官方 WHQL 签名，最通用）
        var vbRender = renders.FirstOrDefault(r =>
            r.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
            && r.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
            ?? renders.FirstOrDefault(r => r.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
        var vbCapture = captures.FirstOrDefault(c =>
            c.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
            && c.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
            ?? captures.FirstOrDefault(c => c.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
        if (vbRender is not null && vbCapture is not null)
            return new VirtualMicPair(vbRender.Id, vbRender.Name, vbCapture.Id, vbCapture.Name);

        // 优先级 2：Hi-Fi Cable
        var hfRender = renders.FirstOrDefault(r => r.Name.Contains("Hi-Fi Cable Input", StringComparison.OrdinalIgnoreCase));
        var hfCapture = captures.FirstOrDefault(c => c.Name.Contains("Hi-Fi Cable Output", StringComparison.OrdinalIgnoreCase));
        if (hfRender is not null && hfCapture is not null)
            return new VirtualMicPair(hfRender.Id, hfRender.Name, hfCapture.Id, hfCapture.Name);

        // 优先级 3：VoiceMeeter
        var vmRender = renders.FirstOrDefault(r => r.Name.Contains("VoiceMeeter Input", StringComparison.OrdinalIgnoreCase));
        var vmCapture = captures.FirstOrDefault(c => c.Name.Contains("VoiceMeeter Out", StringComparison.OrdinalIgnoreCase));
        if (vmRender is not null && vmCapture is not null)
            return new VirtualMicPair(vmRender.Id, vmRender.Name, vmCapture.Id, vmCapture.Name);

        // 优先级 4：Virtual Audio Cable (Line 1)
        var vacRender = renders.FirstOrDefault(r =>
            r.Name.Contains("Line 1", StringComparison.OrdinalIgnoreCase)
            && r.Name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase));
        var vacCapture = captures.FirstOrDefault(c =>
            c.Name.Contains("Line 1", StringComparison.OrdinalIgnoreCase)
            && c.Name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase));
        if (vacRender is not null && vacCapture is not null)
            return new VirtualMicPair(vacRender.Id, vacRender.Name, vacCapture.Id, vacCapture.Name);

        return null;
    }

    private sealed record EndpointInfo(string Id, string Name);

    private static List<EndpointInfo> EnumerateEndpoints(int dataFlow)
    {
        var list = new List<EndpointInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (enumType is null || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator en)
                return list;
            enumerator = en;

            if (enumerator.EnumAudioEndpoints(dataFlow, DeviceStateActive, out collection) < 0 || collection is null)
                return list;
            if (collection.GetCount(out var count) < 0) return list;

            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var dev) < 0 || dev is null) continue;
                try
                {
                    var id = ReadDeviceId(dev);
                    var name = ReadFriendlyName(dev);
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        list.Add(new EndpointInfo(id, name));
                }
                finally
                {
                    try { Marshal.ReleaseComObject(dev); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            if (collection is not null) try { Marshal.ReleaseComObject(collection); } catch { }
            if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
        return list;
    }

    private static string? GetDefaultEndpointId(int dataFlow, int role)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? dev = null;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (enumType is null || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator en)
                return null;
            enumerator = en;
            if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out dev) < 0 || dev is null)
                return null;
            return ReadDeviceId(dev);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dev is not null) try { Marshal.ReleaseComObject(dev); } catch { }
            if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private static void TrySetDefaultEndpoint(string deviceId, int role)
    {
        IPolicyConfig? policy = null;
        try
        {
            var t = Type.GetTypeFromCLSID(ClsidPolicyConfigClient);
            if (t is null || Activator.CreateInstance(t) is not IPolicyConfig p) return;
            policy = p;
            _ = policy.SetDefaultEndpoint(deviceId, role);
        }
        catch { }
        finally
        {
            if (policy is not null) try { Marshal.ReleaseComObject(policy); } catch { }
        }
    }

    private static string? ReadDeviceId(IMMDevice dev)
    {
        if (dev.GetId(out var ptr) < 0 || ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    private static string? ReadFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(StgmRead, out store) < 0 || store is null) return null;
            var key = PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out var pv) < 0) return null;
            try
            {
                return pv.vt == 31 /* VT_LPWSTR */ && pv.pwszVal != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.pwszVal)
                    : null;
            }
            finally
            {
                _ = PropVariantClear(ref pv);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store is not null) try { Marshal.ReleaseComObject(store); } catch { }
        }
    }

    private static bool TryParseFormat(
        IntPtr ptr,
        out int sampleRate,
        out int channels,
        out int bitsPerSample,
        out bool isFloat)
    {
        sampleRate = 0; channels = 0; bitsPerSample = 0; isFloat = false;
        var formatTag = (ushort)Marshal.ReadInt16(ptr, 0);
        channels = (ushort)Marshal.ReadInt16(ptr, 2);
        sampleRate = Marshal.ReadInt32(ptr, 4);
        bitsPerSample = (ushort)Marshal.ReadInt16(ptr, 14);
        ushort cbSize = (ushort)Marshal.ReadInt16(ptr, 16);

        if (channels <= 0 || sampleRate < 8000 || sampleRate > 192000) return false;
        if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32) { isFloat = true; return true; }
        if (formatTag == WaveFormatPcm && bitsPerSample is 16 or 24 or 32) { isFloat = false; return true; }
        if (formatTag == WaveFormatExtensible && cbSize >= 22)
        {
            var subBytes = new byte[16];
            Marshal.Copy(ptr + 24, subBytes, 0, 16);
            var sub = new Guid(subBytes);
            if (sub == SubtypeIeeeFloat && bitsPerSample == 32) { isFloat = true; return true; }
            if (sub == SubtypePcm && bitsPerSample is 16 or 24 or 32) { isFloat = false; return true; }
        }
        return false;
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    // ── Minimal COM P/Invoke Declarations (Windows Core Audio + PolicyConfig) ──

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr pwszVal;
        public IntPtr pReserved;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId(out IntPtr ppstrId);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr pMixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref PropertyKey key, ref PropVariant pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }
}
