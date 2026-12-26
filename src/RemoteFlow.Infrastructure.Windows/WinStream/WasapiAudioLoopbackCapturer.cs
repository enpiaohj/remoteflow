using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using RemoteFlow.P2p;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows WASAPI Loopback 桌面系统音频零依赖实时采集器：
/// • 纯 COM P/Invoke 接入默认播放设备的 Loopback 流（无需虚拟声卡、无需第三方库）；
/// • 自动兼容 Float32 / PCM16 及任意采样率（44.1 kHz / 48 kHz / 96 kHz）与多声道，重采样为 48 kHz 立体声；
/// • 每 20 ms 编码为一帧自包含 IMA-ADPCM 数据报（973 字节），桌面静音超过 300 ms 自动 DTX 零发送；
/// • 无音频输出设备（如无头服务器）时优雅静默退出，绝不影响视频主通路。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiAudioLoopbackCapturer : IDisposable
{
    private const int AudClntShareModeShared = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const int AudClntBufferFlagsSilent = 0x2;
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
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;

        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (enumType is null) return;
            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator is null) return;

            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device);
            if (hr < 0 || device is null)
            {
                _logger.LogDebug("WinStream WASAPI 未找到默认音频播放设备（hr=0x{Hr:X8}），跳过桌面音频采集", hr);
                return;
            }

            var iid = IidIAudioClient;
            hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var clientObj);
            if (hr < 0 || clientObj is not IAudioClient ac) return;
            audioClient = ac;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr < 0 || mixFormatPtr == IntPtr.Zero) return;

            if (!TryParseFormat(mixFormatPtr, out var srcRate, out var srcChannels, out var srcBits, out var isFloat))
            {
                _logger.LogDebug("WinStream WASAPI 音频混音格式暂不支持，跳过音频采集");
                return;
            }

            // 20 ms 缓冲周期（100ns 单位：200_000 = 20ms）
            hr = audioClient.Initialize(
                AudClntShareModeShared,
                AudClntStreamFlagsLoopback,
                400_000, // 40ms ring buffer
                0,
                mixFormatPtr,
                IntPtr.Zero);
            if (hr < 0)
            {
                _logger.LogDebug("WinStream WASAPI Loopback 初始化失败（hr=0x{Hr:X8}）", hr);
                return;
            }

            var capIid = IidIAudioCaptureClient;
            hr = audioClient.GetService(ref capIid, out var capObj);
            if (hr < 0 || capObj is not IAudioCaptureClient cc) return;
            captureClient = cc;

            hr = audioClient.Start();
            if (hr < 0) return;

            _logger.LogInformation("WinStream WASAPI 桌面音频采集已启动：{Rate}Hz {Ch}ch {Bits}bit {Fmt} → 48kHz 立体声 IMA-ADPCM",
                srcRate, srcChannels, srcBits, isFloat ? "Float" : "PCM");

            var outRing = new short[WinStreamAudioCodec.FrameInterleavedShorts];
            int outFilledPairs = 0;
            double resamplePos = 0.0;
            double resampleStep = (double)srcRate / WinStreamAudioCodec.SampleRate;
            float prevL = 0, prevR = 0;
            int adpcmLeftIdx = 0;
            int adpcmRightIdx = 0;
            ushort audioSeq = 1;
            int silentFramesStreak = 100; // 启动默认视为静音，出现声音立刻恢复发送
            var sw = Stopwatch.StartNew();

            while (!_cts.IsCancellationRequested)
            {
                Thread.Sleep(10);
                if (_cts.IsCancellationRequested) break;

                while (!_cts.IsCancellationRequested)
                {
                    hr = captureClient.GetNextPacketSize(out int packetFrames);
                    if (hr < 0 || packetFrames <= 0) break;

                    hr = captureClient.GetBuffer(out IntPtr dataPtr, out int numFrames, out int flags, out _, out _);
                    if (hr < 0) break;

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
                                    ref silentFramesStreak, sw);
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
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WinStream WASAPI 桌面音频采集循环结束");
        }
        finally
        {
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (captureClient is not null) Marshal.FinalReleaseComObject(captureClient);
            if (audioClient is not null) Marshal.FinalReleaseComObject(audioClient);
            if (device is not null) Marshal.FinalReleaseComObject(device);
            if (enumerator is not null) Marshal.FinalReleaseComObject(enumerator);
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
                    EmitFrameIfAudible(outRing, ref adpcmLeftIdx, ref adpcmRightIdx, ref audioSeq, ref silentFramesStreak, sw);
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
                    EmitFrameIfAudible(outRing, ref adpcmLeftIdx, ref adpcmRightIdx, ref audioSeq, ref silentFramesStreak, sw);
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
        _onAudioPacket(pkt);
    }

    private static short FloatToInt16(float sample)
    {
        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)(clamped * 32767f);
    }

    private static bool TryParseFormat(IntPtr ptr, out int sampleRate, out int channels, out int bitsPerSample, out bool isFloat)
    {
        sampleRate = 0; channels = 0; bitsPerSample = 0; isFloat = false;
        ushort formatTag = (ushort)Marshal.ReadInt16(ptr, 0);
        channels = (ushort)Marshal.ReadInt16(ptr, 2);
        sampleRate = Marshal.ReadInt32(ptr, 4);
        bitsPerSample = (ushort)Marshal.ReadInt16(ptr, 14);
        ushort cbSize = (ushort)Marshal.ReadInt16(ptr, 16);

        if (channels <= 0 || sampleRate < 8000 || sampleRate > 192000) return false;
        if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32) { isFloat = true; return true; }
        if (formatTag == WaveFormatPcm && bitsPerSample == 16) { isFloat = false; return true; }
        if (formatTag == WaveFormatExtensible && cbSize >= 22)
        {
            var subBytes = new byte[16];
            Marshal.Copy(ptr + 24, subBytes, 0, 16);
            var sub = new Guid(subBytes);
            if (sub == SubtypeIeeeFloat && bitsPerSample == 32) { isFloat = true; return true; }
            if (sub == SubtypePcm && bitsPerSample == 16) { isFloat = false; return true; }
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
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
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
