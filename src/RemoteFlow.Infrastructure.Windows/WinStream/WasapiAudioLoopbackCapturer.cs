using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows WASAPI Loopback 桌面系统音频零依赖实时采集器：
/// • 纯 COM P/Invoke 接入默认播放设备的 Loopback 流（无需虚拟声卡、无需第三方库）；
/// • 自动兼容 Float32 / PCM16 / PCM24 / PCM32 及任意采样率（44.1 / 48 / 96 kHz）与多声道，重采样为 48 kHz 立体声；
/// • 自动应对默认播放设备热切换（插拔耳机、HDMI/虚拟屏唤醒、RDP 断开切回）、设备失效（AUDCLNT_E_DEVICE_INVALIDATED）与短暂无设备自愈重试；
/// • 每 20 ms 编码为一帧自包含 IMA-ADPCM 数据报（973 字节），桌面静音超过 300 ms 自动 DTX 零发送。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiAudioLoopbackCapturer : IDisposable
{
    private const int AudClntShareModeShared = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const int AudClntBufferFlagsSilent = 0x2;
    private const int DeviceStateActive = 0x00000001;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");

    private readonly Func<bool> _isEnabled;
    private readonly Action<byte[]> _onAudioPacket;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private volatile bool _disposed;

    public WasapiAudioLoopbackCapturer(
        Func<bool> isEnabled,
        Action<byte[]> onAudioPacket,
        ILogger logger)
    {
        _isEnabled = isEnabled;
        _onAudioPacket = onAudioPacket;
        _logger = logger;
        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "RemoteFlow.WinStream.WasapiAudio",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void CaptureLoop()
    {
        var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
        if (enumType is null)
        {
            _logger.LogWarning("WinStream WASAPI 无法解析 MMDeviceEnumerator CLSID，桌面音频采集不可用");
            return;
        }

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator is null)
            {
                _logger.LogWarning("WinStream WASAPI 创建 MMDeviceEnumerator 实例失败");
                return;
            }

            var noDeviceWarned = false;
            var firstPacketLogged = false;
            var consecutiveErrors = 0;
            string? lastErrorMsg = null;
            int adpcmLeftIdx = 0;
            int adpcmRightIdx = 0;
            ushort audioSeq = 1;
            var sw = Stopwatch.StartNew();

            while (!_cts.IsCancellationRequested)
            {
                IMMDevice? device = null;
                IAudioClient? audioClient = null;
                IAudioCaptureClient? captureClient = null;
                IntPtr mixFormatPtr = IntPtr.Zero;

                try
                {
                    if (!TryAcquireRenderEndpoint(enumerator, out device, out var activeDeviceId, out var lastHr) || device is null)
                    {
                        if (!noDeviceWarned)
                        {
                            noDeviceWarned = true;
                            _logger.LogWarning("WinStream WASAPI 暂未检测到可用音频输出设备（hr=0x{Hr:X8}），将在后台每 2 秒自动重试", lastHr);
                        }
                        SleepInterruptible(2000);
                        continue;
                    }
                    noDeviceWarned = false;

                    var iid = IidIAudioClient;
                    int hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var clientObj);
                    if (hr < 0 || clientObj is not IAudioClient ac)
                    {
                        _logger.LogWarning("WinStream WASAPI Activate(IAudioClient) 失败（hr=0x{Hr:X8}），400ms 后重试", hr);
                        SleepInterruptible(400);
                        continue;
                    }
                    audioClient = ac;

                    hr = audioClient.GetMixFormat(out mixFormatPtr);
                    if (hr < 0 || mixFormatPtr == IntPtr.Zero)
                    {
                        _logger.LogWarning("WinStream WASAPI GetMixFormat 失败（hr=0x{Hr:X8}），400ms 后重试", hr);
                        SleepInterruptible(400);
                        continue;
                    }

                    if (!TryParseFormat(mixFormatPtr, out var srcRate, out var srcChannels, out var srcBits, out var isFloat, out var fmtTag))
                    {
                        _logger.LogWarning("WinStream WASAPI 混音格式不支持：tag=0x{Tag:X4} {Rate}Hz {Ch}ch {Bits}bit，2 秒后重试",
                            fmtTag, srcRate, srcChannels, srcBits);
                        SleepInterruptible(2000);
                        continue;
                    }

                    // 使用 100 ms 共享模式 Loopback 缓冲（兼容所有 Realtek / NVIDIA HDMI / USB DAC / 虚拟声卡驱动）。
                    hr = audioClient.Initialize(
                        AudClntShareModeShared,
                        AudClntStreamFlagsLoopback,
                        1_000_000, // 100ms
                        0,
                        mixFormatPtr,
                        IntPtr.Zero);
                    if (hr < 0)
                    {
                        // 某些虚拟或高采样驱动在非 0 缓冲时长上返回 BUFFER_SIZE_ERROR，兜底传 0 由系统选择默认周期。
                        hr = audioClient.Initialize(
                            AudClntShareModeShared,
                            AudClntStreamFlagsLoopback,
                            0,
                            0,
                            mixFormatPtr,
                            IntPtr.Zero);
                    }
                    if (hr < 0)
                    {
                        _logger.LogWarning("WinStream WASAPI Loopback 初始化失败（hr=0x{Hr:X8}，{Rate}Hz {Ch}ch {Bits}bit {Fmt}），1 秒后重试",
                            hr, srcRate, srcChannels, srcBits, isFloat ? "Float" : "PCM");
                        SleepInterruptible(1000);
                        continue;
                    }

                    var capIid = IidIAudioCaptureClient;
                    hr = audioClient.GetService(ref capIid, out var capObj);
                    if (hr < 0 || capObj is not IAudioCaptureClient cc)
                    {
                        _logger.LogWarning("WinStream WASAPI GetService(IAudioCaptureClient) 失败（hr=0x{Hr:X8}），400ms 后重试", hr);
                        SleepInterruptible(400);
                        continue;
                    }
                    captureClient = cc;

                    hr = audioClient.Start();
                    if (hr < 0)
                    {
                        _logger.LogWarning("WinStream WASAPI Start 失败（hr=0x{Hr:X8}），400ms 后重试", hr);
                        SleepInterruptible(400);
                        continue;
                    }

                    _logger.LogInformation("WinStream WASAPI 桌面音频采集已启动：{Rate}Hz {Ch}ch {Bits}bit {Fmt} → 48kHz 立体声 IMA-ADPCM",
                        srcRate, srcChannels, srcBits, isFloat ? "Float" : "PCM");
                    consecutiveErrors = 0;
                    lastErrorMsg = null;

                    var outRing = new short[WinStreamAudioCodec.FrameInterleavedShorts];
                    int outFilledPairs = 0;
                    double resamplePos = 0.0;
                    double resampleStep = (double)srcRate / WinStreamAudioCodec.SampleRate;
                    float prevL = 0, prevR = 0;
                    int silentFramesStreak = 100;
                    var lastEndpointCheckMs = sw.ElapsedMilliseconds;
                    var needReinit = false;

                    while (!_cts.IsCancellationRequested && !needReinit)
                    {
                        Thread.Sleep(10);
                        if (_cts.IsCancellationRequested) break;

                        // 每 1.5 秒核对当前默认播放设备是否已切换（插拔耳机、切扬声器、RDP 断开切回等），变化即热切换采集端。
                        var nowMs = sw.ElapsedMilliseconds;
                        if (nowMs - lastEndpointCheckMs >= 1500)
                        {
                            lastEndpointCheckMs = nowMs;
                            var currentDefaultId = TryGetDefaultEndpointId(enumerator);
                            if (!string.IsNullOrEmpty(currentDefaultId)
                                && !string.Equals(currentDefaultId, activeDeviceId, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogInformation("WinStream WASAPI 检测到系统默认播放设备已切换，热重启桌面音频采集");
                                needReinit = true;
                                break;
                            }
                        }

                        while (!_cts.IsCancellationRequested)
                        {
                            hr = captureClient.GetNextPacketSize(out int packetFrames);
                            if (hr < 0)
                            {
                                _logger.LogInformation("WinStream WASAPI 音频设备已失效（GetNextPacketSize hr=0x{Hr:X8}），正在自动重建采集", hr);
                                needReinit = true;
                                break;
                            }
                            if (packetFrames <= 0) break;

                            hr = captureClient.GetBuffer(out IntPtr dataPtr, out int numFrames, out int flags, out _, out _);
                            if (hr < 0)
                            {
                                _logger.LogInformation("WinStream WASAPI GetBuffer 失败（hr=0x{Hr:X8}），正在自动重建采集", hr);
                                needReinit = true;
                                break;
                            }

                            try
                            {
                                if (numFrames > 0 && _isEnabled())
                                {
                                    bool silent = (flags & AudClntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero;
                                    if (silent)
                                    {
                                        silentFramesStreak++;
                                        outFilledPairs = 0;
                                        resamplePos = 0;
                                    }
                                    else
                                    {
                                        IngestAndEmitFrames(
                                            dataPtr, numFrames, srcChannels, srcBits, isFloat,
                                            resampleStep, ref resamplePos, ref prevL, ref prevR,
                                            outRing, ref outFilledPairs,
                                            ref adpcmLeftIdx, ref adpcmRightIdx, ref audioSeq,
                                            ref silentFramesStreak, ref firstPacketLogged, sw);
                                    }
                                }
                            }
                            finally
                            {
                                captureClient.ReleaseBuffer(numFrames);
                            }
                        }
                    }

                    try { audioClient.Stop(); } catch { }
                    if (needReinit) SleepInterruptible(300);
                }
                catch (Exception ex)
                {
                    consecutiveErrors++;
                    var backoffMs = consecutiveErrors switch
                    {
                        1 => 1000,
                        2 => 2000,
                        3 => 5000,
                        4 => 15000,
                        _ => 30000,
                    };
                    if (!string.Equals(lastErrorMsg, ex.Message, StringComparison.Ordinal) || consecutiveErrors == 1 || consecutiveErrors % 20 == 0)
                    {
                        lastErrorMsg = ex.Message;
                        _logger.LogWarning(ex, "WinStream WASAPI 桌面音频采集异常（连续第 {Count} 次），{DelaySec} 秒后自动恢复", consecutiveErrors, backoffMs / 1000);
                    }
                    SleepInterruptible(backoffMs);
                }
                finally
                {
                    if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
                    if (captureClient is not null) { try { Marshal.FinalReleaseComObject(captureClient); } catch { } }
                    if (audioClient is not null) { try { Marshal.FinalReleaseComObject(audioClient); } catch { } }
                    if (device is not null) { try { Marshal.FinalReleaseComObject(device); } catch { } }
                }
            }
        }
        finally
        {
            if (enumerator is not null) { try { Marshal.FinalReleaseComObject(enumerator); } catch { } }
        }
    }

    private static bool TryAcquireRenderEndpoint(
        IMMDeviceEnumerator enumerator,
        out IMMDevice? device,
        out string deviceId,
        out int lastHr)
    {
        device = null;
        deviceId = string.Empty;
        lastHr = 0;

        // 1. 优先默认控制台播放设备（eConsole=0），再尝试多媒体播放设备（eMultimedia=1）
        foreach (int role in new[] { 0, 1 })
        {
            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, role, out var ep);
            lastHr = hr;
            if (hr >= 0 && ep is not null)
            {
                device = ep;
                deviceId = ReadDeviceId(ep);
                return true;
            }
        }

        // 2. 兜底枚举任意处于 Active 状态的渲染端点（部分无头主机/虚拟音频驱动未设默认角色但存在活动端点）
        int enumHr = enumerator.EnumAudioEndpoints(0 /* eRender */, DeviceStateActive, out var col);
        lastHr = enumHr;
        if (enumHr >= 0 && col is not null)
        {
            try
            {
                if (col.GetCount(out uint count) >= 0 && count > 0 && col.Item(0, out var first) >= 0 && first is not null)
                {
                    device = first;
                    deviceId = ReadDeviceId(first);
                    return true;
                }
            }
            finally
            {
                try { Marshal.FinalReleaseComObject(col); } catch { }
            }
        }

        return false;
    }

    private static string TryGetDefaultEndpointId(IMMDeviceEnumerator enumerator)
    {
        int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out var ep);
        if (hr < 0 || ep is null)
        {
            hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out ep);
            if (hr < 0 || ep is null) return string.Empty;
        }
        try
        {
            return ReadDeviceId(ep);
        }
        finally
        {
            try { Marshal.FinalReleaseComObject(ep); } catch { }
        }
    }

    private static string ReadDeviceId(IMMDevice device)
    {
        if (device.GetId(out IntPtr idPtr) < 0 || idPtr == IntPtr.Zero) return string.Empty;
        try { return Marshal.PtrToStringUni(idPtr) ?? string.Empty; }
        finally { Marshal.FreeCoTaskMem(idPtr); }
    }

    private void SleepInterruptible(int ms)
    {
        var waited = 0;
        while (waited < ms && !_cts.IsCancellationRequested)
        {
            var step = Math.Min(100, ms - waited);
            Thread.Sleep(step);
            waited += step;
        }
    }

    private void IngestAndEmitFrames(
        IntPtr dataPtr,
        int numFrames,
        int srcChannels,
        int srcBits,
        bool isFloat,
        double resampleStep,
        ref double resamplePos,
        ref float prevL,
        ref float prevR,
        short[] outRing,
        ref int outFilledPairs,
        ref int adpcmLeftIdx,
        ref int adpcmRightIdx,
        ref ushort audioSeq,
        ref int silentFramesStreak,
        ref bool firstPacketLogged,
        Stopwatch sw)
    {
        int bytesPerSample = srcBits / 8;
        int frameStride = srcChannels * bytesPerSample;

        float ReadSample(int frameIdx, int ch)
        {
            int offset = frameIdx * frameStride + Math.Min(ch, srcChannels - 1) * bytesPerSample;
            if (isFloat && srcBits == 32)
            {
                int bits = Marshal.ReadInt32(dataPtr, offset);
                return BitConverter.Int32BitsToSingle(bits);
            }
            if (!isFloat && srcBits == 16)
            {
                return Marshal.ReadInt16(dataPtr, offset) / 32768f;
            }
            if (!isFloat && srcBits == 24)
            {
                int b0 = Marshal.ReadByte(dataPtr, offset);
                int b1 = Marshal.ReadByte(dataPtr, offset + 1);
                int b2 = Marshal.ReadByte(dataPtr, offset + 2);
                int sample24 = (b0 | (b1 << 8) | (b2 << 16));
                if ((sample24 & 0x800000) != 0) sample24 |= unchecked((int)0xFF000000);
                return sample24 / 8388608f;
            }
            if (!isFloat && srcBits == 32)
            {
                return Marshal.ReadInt32(dataPtr, offset) / 2147483648f;
            }
            return 0f;
        }

        if (Math.Abs(resampleStep - 1.0) < 0.0001)
        {
            // 48 kHz 零重采样快路径
            for (int i = 0; i < numFrames; i++)
            {
                float l = ReadSample(i, 0);
                float r = srcChannels >= 2 ? ReadSample(i, 1) : l;
                outRing[outFilledPairs * 2] = FloatToInt16(l);
                outRing[outFilledPairs * 2 + 1] = FloatToInt16(r);
                outFilledPairs++;
                if (outFilledPairs >= WinStreamAudioCodec.FrameSamplesPerChannel)
                {
                    EmitFrameIfAudible(outRing, ref adpcmLeftIdx, ref adpcmRightIdx, ref audioSeq, ref silentFramesStreak, ref firstPacketLogged, sw);
                    outFilledPairs = 0;
                }
            }
        }
        else
        {
            // 线性插值重采样至 48 kHz
            while (resamplePos < numFrames)
            {
                int idx0 = (int)Math.Floor(resamplePos);
                double frac = resamplePos - idx0;
                float l0 = idx0 < 0 ? prevL : ReadSample(idx0, 0);
                float r0 = idx0 < 0 ? prevR : (srcChannels >= 2 ? ReadSample(idx0, 1) : l0);
                int idx1 = Math.Min(idx0 + 1, numFrames - 1);
                float l1 = ReadSample(idx1, 0);
                float r1 = srcChannels >= 2 ? ReadSample(idx1, 1) : l1;

                float l = (float)(l0 + (l1 - l0) * frac);
                float r = (float)(r0 + (r1 - r0) * frac);
                outRing[outFilledPairs * 2] = FloatToInt16(l);
                outRing[outFilledPairs * 2 + 1] = FloatToInt16(r);
                outFilledPairs++;
                if (outFilledPairs >= WinStreamAudioCodec.FrameSamplesPerChannel)
                {
                    EmitFrameIfAudible(outRing, ref adpcmLeftIdx, ref adpcmRightIdx, ref audioSeq, ref silentFramesStreak, ref firstPacketLogged, sw);
                    outFilledPairs = 0;
                }
                resamplePos += resampleStep;
            }
            resamplePos -= numFrames;
            prevL = ReadSample(numFrames - 1, 0);
            prevR = srcChannels >= 2 ? ReadSample(numFrames - 1, 1) : prevL;
        }
    }

    private void EmitFrameIfAudible(
        short[] outRing,
        ref int adpcmLeftIdx,
        ref int adpcmRightIdx,
        ref ushort audioSeq,
        ref int silentFramesStreak,
        ref bool firstPacketLogged,
        Stopwatch sw)
    {
        if (WinStreamAudioCodec.IsSilent(outRing))
        {
            silentFramesStreak++;
            // 连续静音超过 300ms（15 帧）自动进入 DTX 零发送，保留 300ms 尾音防止人声停顿被切断。
            if (silentFramesStreak > 15) return;
        }
        else
        {
            silentFramesStreak = 0;
        }

        var pkt = WinStreamAudioCodec.EncodeStereoFrame(
            outRing,
            unchecked(audioSeq++),
            (uint)sw.ElapsedMilliseconds,
            ref adpcmLeftIdx,
            ref adpcmRightIdx);
        if (!firstPacketLogged)
        {
            firstPacketLogged = true;
            _logger.LogInformation("WinStream WASAPI 首个有效桌面音频帧已发出（{Bytes} bytes）", pkt.Length);
        }
        _onAudioPacket(pkt);
    }

    private static short FloatToInt16(float sample)
    {
        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)(clamped * 32767f);
    }

    private static bool TryParseFormat(
        IntPtr ptr,
        out int sampleRate,
        out int channels,
        out int bitsPerSample,
        out bool isFloat,
        out ushort formatTag)
    {
        sampleRate = 0; channels = 0; bitsPerSample = 0; isFloat = false;
        formatTag = (ushort)Marshal.ReadInt16(ptr, 0);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _thread.Join(500); } catch { }
        _cts.Dispose();
    }

    // ── Minimal COM P/Invoke Declarations (Windows Core Audio API) ──

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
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
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId(out IntPtr ppstrId);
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

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out int pNumFramesToRead, out int pdwFlags, out ulong pu64DevicePosition, out ulong pu64QpcPosition);
        [PreserveSig] int ReleaseBuffer(int numFramesRead);
        [PreserveSig] int GetNextPacketSize(out int pNumFramesInNextPacket);
    }
}
