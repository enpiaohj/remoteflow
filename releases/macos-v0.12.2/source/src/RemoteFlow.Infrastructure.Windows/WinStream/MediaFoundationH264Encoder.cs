using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>单帧编码输出（标准 Annex-B H.264 / HEVC 字节流，关键帧含 SPS/PPS，附带真实采集时间戳）。</summary>
public readonly record struct EncodedVideoFrame(byte[] AnnexBData, bool IsKeyFrame, long CaptureTimestampMs = 0);

/// <summary>
/// 纯托管 Windows Media Foundation 低延迟 H.264 视频编码器（零外部 DLL / 零 FFmpeg 依赖）：
/// • 优先枚举硬件编码 MFT（NVENC / Intel QSV / AMD AMF），自动回落至系统内置 Microsoft H.264 Video Encoder MFT；
/// • 强制低延迟配置（LowLatency=true、BFrames=0、按需即时 IDR），内置高速 BGRA32→NV12（BT.709）缩放转换。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class MediaFoundationH264Encoder : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;
    private const uint MftEnumFlagSyncMft = 0x00000001;
    private const uint MftEnumFlagAsyncMft = 0x00000002;
    private const uint MftEnumFlagHardware = 0x00000004;
    private const uint MftEnumFlagSortAndFilter = 0x00000040;
    private const uint MftMessageCommandFlush = 0x00000000;
    private const uint MftMessageCommandDrain = 0x00000001;
    private const uint MftMessageSetD3dManager = 0x00000002;
    private const uint MftMessageNotifyBeginStreaming = 0x10000000;
    private const uint MftMessageNotifyEndStreaming = 0x10000001;
    private const uint MftMessageNotifyEndOfStream = 0x10000002;
    private const uint MftMessageNotifyStartOfStream = 0x10000003;
    private const uint MfEventFlagNoWait = 0x00000001;
    private const uint MeError = 1; // MEError：MFT 异步事件泵的致命错误事件（GPU 驱动重置 / TDR / 设备移除）。
    private const uint MeNonFatalError = 3; // MENonFatalError：非致命错误，仅记录日志，不触发重建。
    private const uint MeTransformNeedInput = 601;
    private const uint MeTransformHaveOutput = 602;
    private const int MfENoEventsAvailable = unchecked((int)0xC00D3E80);
    private const int MfEMftNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfEMftStreamChange = unchecked((int)0xC00D6D61);

    private static readonly Guid MftCategoryVideoEncoder = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatHevc = new("43564548-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00aa00389b71");

    private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MfMtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MfMtVideoPrimaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid MfMtTransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid MfMtYuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid MfMtNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    private static readonly Guid IidD3d11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid MfMtPixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MfMtMpeg2Profile = new("ad76a80b-2d5c-4e0b-84fd-1d5c5ec832b7");
    private static readonly Guid MfSampleExtensionCleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
    private static readonly Guid MfTransformAsync = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    private static readonly Guid MfTransformAsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid MfSaD3d11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    private static readonly Guid MfLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    private static readonly Guid IidId3d11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidIdxgidevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidId3d11VideoDevice = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    private static readonly Guid IidId3d11VideoContext = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");

    private static readonly Guid IidImfTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid IidImfShutdown = new("97ec2ea4-0e42-4937-97ac-9d6d328824e1");
    private static readonly Guid IidImfMediaEventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    private static readonly Guid IidICodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CodecApiAvEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CodecApiAvEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CodecApiAvEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private static readonly Guid CodecApiAvEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    private static readonly Guid CodecApiAvEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid CodecApiAvEncH264CabacEnable = new("ee6cad62-d305-4248-a50e-e1b255f7caf8");
    private static readonly Guid CodecApiAvEncMpvDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid CodecApiAvEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid MftFriendlyNameAttribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");

    private static readonly Lock s_mfInitLock = new();
    private static bool s_mfStarted;

    private readonly ILogger? _logger;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _frameDuration100Ns;
    private readonly int _nv12BufferLength;
    private readonly int _outputBufferBytes;

    private readonly IntPtr _gpuDevicePtr;
    private readonly uint _captureAdapterVendorId;
    private readonly IReadOnlySet<string>? _excludedEncoderNames;
    private bool _gpuSupported;
    private IntPtr _videoDevice;
    private IntPtr _videoContext;
    private IntPtr _vpEnumerator;
    private IntPtr _vpProcessor;
    private const int VpOutputPoolSize = 6;
    private readonly IntPtr[] _vpOutputPoolTex = new IntPtr[VpOutputPoolSize];
    private readonly IntPtr[] _vpOutputPoolView = new IntPtr[VpOutputPoolSize];
    private int _vpOutputPoolIndex;
    private IntPtr _vpOutputTex;
    private int _scalerSrcW;
    private int _scalerSrcH;

    private IntPtr _mft;
    private IntPtr _codecApi;
    private IntPtr _eventGen;
    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IntPtr _dxgiManager;
    private bool _outStreamInfoCached;
    private bool _mftProvidesSamples;
    private uint _cachedOutAllocSize;
    private IntPtr _reusableOutSample;
    private IntPtr _reusableOutBuf;
    private bool _isAsyncMft;
    private int _asyncNeedInputCredits;
    private int _asyncHaveOutputCredits;
    private EncodedVideoFrame? _overflowEncoded;
    private bool _hasPendingGpuSurface;
    private readonly long _clockStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _lastSampleTime100Ns = -10_000;
    private readonly Queue<long> _inFlightCaptureMs = new(8);
    private volatile bool _forceNextKeyFrame = true;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public int Fps => _fps;
    public bool IsHardware { get; private set; }
    public bool IsHevc { get; private set; }
    public string EncoderName { get; private set; } = "Microsoft H.264 MFT";
    internal int LastProcessInputHr { get; private set; }
    internal int LastProcessOutputHr { get; private set; }
    internal int LastEventHr { get; private set; }
    internal uint LastEventType { get; private set; }
    internal int NeedInputSeen { get; private set; }
    internal int HaveOutputSeen { get; private set; }

    /// <summary>异步 MFT 事件泵观察到 MEError（编码器故障，如 GPU 驱动重置/TDR）后置位；宿主引擎据此重建编码器自愈。</summary>
    internal bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    private int _faulted;

    /// <summary>MFT 已接受 D3D 管理器（可用 GPU 纹理表面输入）。</summary>
    public bool SupportsGpuInput => _gpuSupported && !_disposed;
    internal bool HasGpuFrame => SupportsGpuInput && _vpOutputTex != IntPtr.Zero;
    /// <summary>最新桌面纹理已 Blt 进 <c>_vpOutputTex</c> 但上一轮 MFT 输入额度满尚未提交，下一轮需立刻补交（防止末帧定格丢失）。</summary>
    internal bool HasPendingGpuSurface => HasGpuFrame && _hasPendingGpuSurface;
    /// <summary>编码器本地已有已完成输出等待排空（含溢出槽或已到的 HaveOutput 额度），调用方应立即排空避免成对突发。</summary>
    internal bool HasBufferedOutput => _overflowEncoded is not null || (_isAsyncMft && _asyncHaveOutputCredits > 0);
    // HaveOutput 事件只在轮询 MFT 时才可见。提交后短时间内主动排空，避免再等一轮显示器刷新。
    // 限定窗口，以免驱动吞帧时静屏持续高频轮询。
    internal bool AwaitingGpuOutput => SupportsGpuInput && _isAsyncMft && _inFlightCaptureMs.Count > 0
        && System.Diagnostics.Stopwatch.GetElapsedTime(_clockStartTicks).TotalMilliseconds - _lastSampleTime100Ns / 10_000.0 < 16;

    internal bool UsesGpuDevice(IntPtr device) => SupportsGpuInput && device == _gpuDevicePtr;

    private long NextMonotonicSampleTime100Ns(out long captureMs)
    {
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_clockStartTicks);
        var raw100Ns = (long)(elapsed.TotalSeconds * 10_000_000.0);
        // 严格单调递增（至少推进 1ms），防止高频补交或时钟回绕导致 MFT 拒绝样本。
        var sampleTime = Math.Max(raw100Ns, _lastSampleTime100Ns + 10_000);
        _lastSampleTime100Ns = sampleTime;
        captureMs = sampleTime / 10_000;
        return sampleTime;
    }

    internal EncodedVideoFrame? PollGpuOutput()
    {
        if (_overflowEncoded is { } overflow)
        {
            _overflowEncoded = null;
            return overflow;
        }
        if (!SupportsGpuInput || !_isAsyncMft || IsFaulted) return null;
        PumpAsyncEvents(maxWaitMs: 0, wantInput: false, wantOutput: false);
        var ready = IsFaulted ? null : TryDrainOneOutput();
        // 若上一帧因编码器短暂忙碌而滞留在 _vpOutputTex，一旦拿到输入额度立刻补交，绝不丢末帧。
        if (_hasPendingGpuSurface && !IsFaulted && _asyncNeedInputCredits > 0)
        {
            _hasPendingGpuSurface = false;
            var current = EncodeCachedGpuSurface(pollOutput: ready is null);
            if (ready is not null && current is not null)
            {
                _overflowEncoded = current;
                return ready;
            }
            return ready ?? current;
        }
        return ready;
    }

    /// <param name="d3dDeviceForGpu">采集端 D3D11 设备（与桌面纹理同一设备）；非零且 MFT 接受时启用 GPU 纹理直喂，失败自动回退 CPU 路径。</param>
    /// <param name="preferHevc">为 true 时优先尝试硬件 HEVC（H.265）MFT（同等码率画质提升 35%–50%），失败无缝回落至 H.264。</param>
    /// <param name="excludedEncoderNames">本会话运行时因持续 MEError/TDR 故障被拉黑的硬件编码器名称，自动顺延下一编码器或软编。</param>
    public MediaFoundationH264Encoder(
        int width,
        int height,
        int fps = 60,
        int bitrateKbps = 8_000,
        ILogger? logger = null,
        IntPtr d3dDeviceForGpu = default,
        bool preferHevc = false,
        IReadOnlySet<string>? excludedEncoderNames = null)
    {
        _logger = logger;
        _gpuDevicePtr = d3dDeviceForGpu;
        _captureAdapterVendorId = QueryAdapterVendorId(d3dDeviceForGpu);
        _excludedEncoderNames = excludedEncoderNames;
        // H.264/HEVC NV12 要求宽高为偶数。
        _width = Math.Max(64, width & ~1);
        _height = Math.Max(64, height & ~1);
        _fps = Math.Clamp(fps, 15, 144);
        _frameDuration100Ns = 10_000_000L / _fps;
        _nv12BufferLength = checked(_width * _height * 3 / 2);
        _outputBufferBytes = Math.Max(512 * 1024, _width * _height);

        EnsureMfStartup();
        InitializeMft(bitrateKbps, preferHevc);
    }

    /// <summary>
    /// 请求下一帧为关键帧。返回 <see langword="false"/> 表示编码器明确拒绝（ICodecAPI 设置失败），
    /// 宿主引擎应重建编码器（新编码器首帧必为 IDR）。
    /// </summary>
    public bool RequestKeyFrame()
    {
        _forceNextKeyFrame = true;
        if (_disposed || _codecApi == IntPtr.Zero) return true; // 无 ICodecAPI 时依赖标志位路径，不触发重建。
        var hr = TrySetCodecUInt32(_codecApi, CodecApiAvEncVideoForceKeyFrame, 1);
        return hr >= 0;
    }

    public void UpdateBitrate(int bitrateKbps)
    {
        if (_disposed || _codecApi == IntPtr.Zero) return;
        TrySetCodecUInt32(_codecApi, CodecApiAvEncCommonMeanBitRate, (uint)Math.Clamp(bitrateKbps, 500, 120_000) * 1000u);
    }

    /// <summary>
    /// 分辨率与编码格式未变时原地更新画质档位（码率 / 峰值码率 / 质量权重 / 质量速度比）并强制下一帧为 IDR，
    /// 避免在同分辨率下销毁重建异步硬件 MFT（消除切画质时的黑屏卡顿与 NVIDIA MFT 异步卸载竞态崩溃）。
    /// </summary>
    public bool UpdateQualityProfile(int bitrateKbps)
    {
        if (_disposed || _codecApi == IntPtr.Zero) return false;
        var targetBps = (uint)Math.Clamp(bitrateKbps, 500, 120_000) * 1000u;
        var maxBps = (uint)Math.Min(220_000_000L, (long)targetBps * 5 / 2);
        var qualityWeight = bitrateKbps >= 60_000 ? 100u : bitrateKbps >= 40_000 ? 98u : bitrateKbps >= 18_000 ? 88u : 75u;
        var qvs = ComputeVendorQualityVsSpeed(EncoderName, bitrateKbps);
        var hrMean = TrySetCodecUInt32(_codecApi, CodecApiAvEncCommonMeanBitRate, targetBps);
        TrySetCodecUInt32(_codecApi, CodecApiAvEncCommonMaxBitRate, maxBps);
        TrySetCodecUInt32(_codecApi, CodecApiAvEncCommonQuality, qualityWeight);
        TrySetCodecUInt32(_codecApi, CodecApiAvEncCommonQualityVsSpeed, qvs);
        RequestKeyFrame();
        return hrMean >= 0;
    }

    /// <summary>输入一帧 BGRA32（自动缩放/转换至 NV12 BT.709）并产出编码后的 Annex-B H.264 帧。</summary>
    public EncodedVideoFrame? EncodeBgra(byte[] bgra, int srcWidth, int srcHeight, int srcStride)
    {
        if (_disposed || _mft == IntPtr.Zero) return null;

        if (_isAsyncMft)
        {
            // 流水线排空：先取已完成输出再谈提交新帧。部分驱动在 ProcessOutput 被取走之前不发 NeedInput，
            // 同步「先等输入→提交→等输出」会互相等待停摆（实测 encMs 20-33ms 且周期性 0fps 空输出）。
            PumpAsyncEvents(maxWaitMs: 0, wantInput: false, wantOutput: false);
            var drainedFirst = TryDrainOneOutput();
            if (drainedFirst is not null) return drainedFirst; // 本次采集帧直接丢弃（下一帧覆盖），不空等。
        }

        if (_forceNextKeyFrame && _codecApi != IntPtr.Zero)
        {
            _forceNextKeyFrame = false;
            TrySetCodecUInt32(_codecApi, CodecApiAvEncVideoForceKeyFrame, 1);
        }

        IntPtr sample = IntPtr.Zero;
        IntPtr memBuf = IntPtr.Zero;
        try
        {
            CheckHr(MFCreateSample(out sample), "MFCreateSample");
            CheckHr(MFCreateMemoryBuffer((uint)_nv12BufferLength, out memBuf), "MFCreateMemoryBuffer");

            // IMFMediaBuffer::Lock (vtable slot 3)
            CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, out uint, out uint, int>)(*(IntPtr**)memBuf)[3])(
                memBuf, out var dstPtr, out var dstMaxLen, out _), "IMFMediaBuffer.Lock");
            try
            {
                // 容量不足或地址无效不能回退到 Marshal.Copy，否则仍会越界。
                if (dstPtr == IntPtr.Zero || dstMaxLen < (uint)_nv12BufferLength)
                    throw new InvalidOperationException("Media Foundation 输入缓冲区容量不足。");
                ConvertBgraToNv12ToPointer(bgra, srcWidth, srcHeight, srcStride, (byte*)dstPtr, _width, _height);
            }
            finally
            {
                // IMFMediaBuffer::Unlock (vtable slot 4)
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)memBuf)[4])(memBuf);
            }

            // IMFMediaBuffer::SetCurrentLength (vtable slot 6)
            CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)(*(IntPtr**)memBuf)[6])(memBuf, (uint)_nv12BufferLength), "SetCurrentLength");
            // IMFSample::AddBuffer (vtable slot 42)
            CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)sample)[42])(sample, memBuf), "AddBuffer");

            var sampleTime = NextMonotonicSampleTime100Ns(out var captureMs);
            // IMFSample::SetSampleTime (vtable slot 36) / SetSampleDuration (vtable slot 38)
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)sample)[36])(sample, sampleTime);
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)sample)[38])(sample, _frameDuration100Ns);

            return SubmitInputSample(sample, captureMs);
        }
        finally
        {
            ReleaseCom(ref memBuf);
            ReleaseCom(ref sample);
        }
    }

    /// <summary>提交一帧样本（同步/异步共用）：异步时遵守输入/输出额度，流水线在途时返回 null 由下一帧排空。</summary>
    private EncodedVideoFrame? SubmitInputSample(IntPtr sample, long captureMs, bool pollOutput = true)
    {
        if (_isAsyncMft)
        {
            if (_asyncNeedInputCredits == 0)
            {
                // 短暂等待输入额度（期间同样收集输出事件）；仍无额度则排空一帧输出或放弃本帧，绝不长等。
                PumpAsyncEvents(maxWaitMs: 6, wantInput: true, wantOutput: false);
                var drainedWhileWaiting = TryDrainOneOutput();
                if (drainedWhileWaiting is not null) return drainedWhileWaiting;
                if (_asyncNeedInputCredits == 0) return null;
            }
            _asyncNeedInputCredits = Math.Max(0, _asyncNeedInputCredits - 1);
        }

        // IMFTransform::ProcessInput (vtable slot 24)
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)(*(IntPtr**)_mft)[24])(_mft, 0, sample, 0);
        LastProcessInputHr = hr;
        if (hr < 0)
        {
            _logger?.LogDebug("MFT ProcessInput 返回 0x{Hr:X8}", hr);
            if (SupportsGpuInput) _gpuSupported = false;
            return null;
        }
        if (_inFlightCaptureMs.Count >= 16) _inFlightCaptureMs.Dequeue();
        _inFlightCaptureMs.Enqueue(captureMs);

        if (_isAsyncMft)
        {
            if (!pollOutput) return null;
            // 提交后只短暂等待完成事件拿到输出；拿不到就返回 null，让下一帧调用时排空（流水线在途）。
            PumpAsyncEvents(maxWaitMs: 4, wantInput: false, wantOutput: true);
            return TryDrainOneOutput();
        }

        return DrainOutputSample();
    }

    /// <summary>
    /// GPU 零拷贝入口：把采集端桌面纹理经 D3D11 VideoProcessor 缩放+转 NV12（GPU）后以 DXGI 表面缓冲直喂编码器，
    /// 全程无 CPU 回读与逐行转换（对标 Mac 的 GPU 捕获+VideoToolbox）。任一步失败即关闭 GPU 路径、返回 null，
    /// 调用方下一帧自动走 CPU 路径。texture 所有权仍在采集端，本方法不释放它。
    /// </summary>
    public EncodedVideoFrame? EncodeGpuTexture(IntPtr texture2D, int srcWidth, int srcHeight, IntPtr d3dDevice, IntPtr d3dContext)
    {
        if (!UsesGpuDevice(d3dDevice) || texture2D == IntPtr.Zero || IsFaulted) return null;
        var ready = PollGpuOutput();
        if (IsFaulted) return ready;

        // 始终先把最新采集帧 Blt 到独立的 NV12 表面 _vpOutputTex，再检查编码器输入额度：
        // 即使本轮 MFT 短暂忙碌，最新画面也已锁定在 _vpOutputTex，下一轮 1ms 内即可补交，绝不丢失停止操作前的最后一帧。
        if (!EnsureGpuScaler(d3dDevice, d3dContext, srcWidth, srcHeight)
            || !TryGpuBltToNv12(d3dDevice, texture2D, srcWidth, srcHeight))
        {
            _gpuSupported = false;
            _hasPendingGpuSurface = false;
            ReleaseGpuScaler();
            return ready;
        }

        if (!WaitForGpuInputCredit())
        {
            _hasPendingGpuSurface = true;
            return ready;
        }

        _hasPendingGpuSurface = false;
        // 有旧输出也提交本轮采集帧；若两帧同时产出，暂存第二帧，绝不丢弃已编码 P 帧以免破坏参考链。
        var current = EncodeCachedGpuSurface(pollOutput: ready is null);
        if (ready is not null && current is not null)
        {
            _overflowEncoded = current;
            return ready;
        }
        return ready ?? current;
    }

    internal EncodedVideoFrame? EncodeGpuHeartbeat()
    {
        var ready = PollGpuOutput();
        if (!HasGpuFrame || IsFaulted || !WaitForGpuInputCredit()) return ready;
        _hasPendingGpuSurface = false;
        var current = EncodeCachedGpuSurface(pollOutput: ready is null);
        if (ready is not null && current is not null)
        {
            _overflowEncoded = current;
            return ready;
        }
        return ready ?? current;
    }

    private bool WaitForGpuInputCredit()
    {
        // 部分异步驱动在 ProcessOutput 后才发下一次 NeedInput。适当短等该事件（最多 6ms），
        // 避免刚收走旧输出就丢掉当前桌面更新导致有效帧率减半。
        if (_isAsyncMft && _asyncNeedInputCredits == 0)
            PumpAsyncEvents(maxWaitMs: 6, wantInput: true, wantOutput: false, yieldOnly: true);
        return !IsFaulted && (!_isAsyncMft || _asyncNeedInputCredits > 0);
    }

    private EncodedVideoFrame? EncodeCachedGpuSurface(bool pollOutput)
    {
        if (_forceNextKeyFrame && _codecApi != IntPtr.Zero)
        {
            _forceNextKeyFrame = false;
            TrySetCodecUInt32(_codecApi, CodecApiAvEncVideoForceKeyFrame, 1);
        }

        IntPtr sample = IntPtr.Zero;
        IntPtr surfBuf = IntPtr.Zero;
        try
        {
            var iidTex = IidId3d11Texture2D;
            // MFCreateDXGISurfaceBuffer(riid, surface, subresource, bottomUp, out buffer)
            int hr = MFCreateDXGISurfaceBuffer(ref iidTex, _vpOutputTex, 0, 0, out surfBuf);
            if (hr < 0 || surfBuf == IntPtr.Zero)
            {
                _logger?.LogDebug("MFCreateDXGISurfaceBuffer 失败 (0x{Hr:X8})，关闭 GPU 输入", hr);
                _gpuSupported = false;
                return null;
            }

            CheckHr(MFCreateSample(out sample), "MFCreateSample(gpu)");
            // IMFSample::AddBuffer (vtable slot 42)
            CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)sample)[42])(sample, surfBuf), "AddBuffer(gpu)");

            var sampleTime = NextMonotonicSampleTime100Ns(out var captureMs);
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)sample)[36])(sample, sampleTime);
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)(*(IntPtr**)sample)[38])(sample, _frameDuration100Ns);

            var output = SubmitInputSample(sample, captureMs, pollOutput: false);
            if (!_isAsyncMft || !pollOutput || IsFaulted || !SupportsGpuInput) return output;
            // 用实际截止时间限制短等（最多 6ms，覆盖典型 2K/4K 硬编耗时），让编码输出在本轮内返回。
            PumpAsyncEvents(maxWaitMs: 6, wantInput: false, wantOutput: true, yieldOnly: true);
            return IsFaulted ? null : TryDrainOneOutput();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "GPU 纹理编码路径异常，关闭 GPU 输入并回退 CPU");
            _gpuSupported = false;
            return null;
        }
        finally
        {
            ReleaseCom(ref surfBuf);
            ReleaseCom(ref sample);
        }
    }

    private bool EnsureGpuScaler(IntPtr d3dDevice, IntPtr d3dContext, int srcWidth, int srcHeight)
    {
        if (_vpProcessor != IntPtr.Zero && _scalerSrcW == srcWidth && _scalerSrcH == srcHeight)
            return true;

        ReleaseGpuScaler();
        if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero) return false;

        var vdGuid = IidId3d11VideoDevice;
        var vdHr = QueryInterface(d3dDevice, ref vdGuid, out _videoDevice);
        if (vdHr < 0 || _videoDevice == IntPtr.Zero)
        {
            _logger?.LogDebug("QI ID3D11VideoDevice 失败 (0x{Hr:X8})", vdHr);
            ReleaseGpuScaler();
            return false;
        }

        // ID3D11VideoContext 在设备上下文对象上（从 device QI 会 E_NOINTERFACE）。
        var vcGuid = IidId3d11VideoContext;
        var vcHr = QueryInterface(d3dContext, ref vcGuid, out _videoContext);
        if (vcHr < 0 || _videoContext == IntPtr.Zero)
        {
            _logger?.LogDebug("QI ID3D11VideoContext 失败 (0x{Hr:X8})", vcHr);
            ReleaseGpuScaler();
            return false;
        }

        var desc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = 0, // D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE
            InputFrameRateNum = (uint)_fps,
            InputFrameRateDen = 1,
            InputWidth = (uint)srcWidth,
            InputHeight = (uint)srcHeight,
            OutputFrameRateNum = (uint)_fps,
            OutputFrameRateDen = 1,
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            Usage = 0, // D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
        };

        int hr;
        // ID3D11VideoDevice::CreateVideoProcessorEnumerator (vtable slot 10)
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)(*(IntPtr**)_videoDevice)[10])(
            _videoDevice, (IntPtr)(&desc), out _vpEnumerator);
        if (hr < 0 || _vpEnumerator == IntPtr.Zero) { _logger?.LogDebug("CreateVideoProcessorEnumerator 失败 (0x{Hr:X8})", hr); ReleaseGpuScaler(); return false; }

        // ID3D11VideoDevice::CreateVideoProcessor (vtable slot 4), RateConversionIndex=0
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, out IntPtr, int>)(*(IntPtr**)_videoDevice)[4])(
            _videoDevice, _vpEnumerator, 0, out _vpProcessor);
        if (hr < 0 || _vpProcessor == IntPtr.Zero) { _logger?.LogDebug("CreateVideoProcessor 失败 (0x{Hr:X8})", hr); ReleaseGpuScaler(); return false; }

        // D3D11 默认使用 BT.601。显式指定 RGB 全范围输入、BT.709 有限范围 YUV 输出，
        // 与 CPU 转换和 MFT 的颜色元数据一致，避免灰阶与彩色文字改变。
        const uint bt709Matrix = 1u << 2;
        uint inputColor = bt709Matrix | (2u << 4);  // 0–255
        uint outputColor = bt709Matrix | (1u << 4); // 16–235
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, void>)(*(IntPtr**)_videoContext)[28])(
            _videoContext, _vpProcessor, 0, &inputColor);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, void>)(*(IntPtr**)_videoContext)[15])(
            _videoContext, _vpProcessor, &outputColor);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, void>)(*(IntPtr**)_videoContext)[37])(
            _videoContext, _vpProcessor, 0, 0); // 不让驱动自行开启降噪、细节增强等消费视频滤镜。

        // 源/目标矩形在分辨率不变期间恒定，初始化时设置一次即可，避免每帧重复调用 COM 接口。
        var srcRect = new RECT { Left = 0, Top = 0, Right = srcWidth, Bottom = srcHeight };
        var dstRect = new RECT { Left = 0, Top = 0, Right = _width, Bottom = _height };
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, IntPtr, void>)(*(IntPtr**)_videoContext)[30])(
            _videoContext, _vpProcessor, 0, 1, (IntPtr)(&srcRect));
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, IntPtr, void>)(*(IntPtr**)_videoContext)[31])(
            _videoContext, _vpProcessor, 0, 1, (IntPtr)(&dstRect));

        _scalerSrcW = srcWidth;
        _scalerSrcH = srcHeight;
        return true;
    }

    private bool TryGpuBltToNv12(IntPtr device, IntPtr surfaceTexture, int srcWidth, int srcHeight)
    {
        IntPtr inputView = IntPtr.Zero;
        try
        {
            // 使用 6 槽环形池复用 NV12 表面与输出视图，避免每帧 CreateTexture2D / CreateVideoProcessorOutputView 触发内核显存分配抖动，
            // 同时确保异步 MFT 在途帧不会被下一帧原地覆写。
            var slot = _vpOutputPoolIndex % VpOutputPoolSize;
            _vpOutputPoolIndex = (_vpOutputPoolIndex + 1) % VpOutputPoolSize;
            var outputTex = _vpOutputPoolTex[slot];
            var outputView = _vpOutputPoolView[slot];
            if (outputTex == IntPtr.Zero || outputView == IntPtr.Zero)
            {
                ReleaseCom(ref _vpOutputPoolView[slot]);
                ReleaseCom(ref _vpOutputPoolTex[slot]);
                var texDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)_width, Height = (uint)_height, MipLevels = 1, ArraySize = 1,
                    Format = 103, SampleCount = 1, BindFlags = 0x20, // NV12，D3D11_BIND_RENDER_TARGET
                };
                var createHr = ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, out IntPtr, int>)(*(IntPtr**)device)[5])(
                    device, &texDesc, IntPtr.Zero, out outputTex);
                if (createHr < 0 || outputTex == IntPtr.Zero)
                {
                    _logger?.LogDebug("创建 NV12 纹理失败 (0x{Hr:X8})", createHr);
                    return false;
                }
                var ovDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = 1 };
                createHr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC*, out IntPtr, int>)(*(IntPtr**)_videoDevice)[9])(
                    _videoDevice, outputTex, _vpEnumerator, &ovDesc, out outputView);
                if (createHr < 0 || outputView == IntPtr.Zero)
                {
                    ReleaseCom(ref outputTex);
                    _logger?.LogDebug("创建 NV12 输出视图失败 (0x{Hr:X8})", createHr);
                    return false;
                }
                _vpOutputPoolTex[slot] = outputTex;
                _vpOutputPoolView[slot] = outputView;
            }

            var ivDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = 1, // VPIV_DIMENSION_TEXTURE2D
                MipSlice = 0,
                ArraySlice = 0,
            };
            int hr;
            // ID3D11VideoDevice::CreateVideoProcessorInputView (vtable slot 8)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, out IntPtr, int>)(*(IntPtr**)_videoDevice)[8])(
                _videoDevice, surfaceTexture, _vpEnumerator, (IntPtr)(&ivDesc), out inputView);
            if (hr < 0 || inputView == IntPtr.Zero)
            {
                _logger?.LogDebug("CreateVideoProcessorInputView 失败 (0x{Hr:X8})", hr);
                return false;
            }

            var stream = new D3D11_VIDEO_PROCESSOR_STREAM
            {
                Enable = 1,
                OutputIndex = 0,
                InputFrameOrField = 0,
                PastFrames = 0,
                FutureFrames = 0,
                ppPastSurfaces = IntPtr.Zero,
                pInputSurface = inputView,
                ppFutureSurfaces = IntPtr.Zero,
                ppPastSurfacesRight = IntPtr.Zero,
                pInputSurfaceRight = IntPtr.Zero,
                ppFutureSurfacesRight = IntPtr.Zero,
            };
            // ID3D11VideoContext::VideoProcessorBlt (vtable slot 53)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, uint, uint, IntPtr, int>)(*(IntPtr**)_videoContext)[53])(
                _videoContext, _vpProcessor, outputView, 0, 1, (IntPtr)(&stream));
            if (hr < 0)
            {
                _logger?.LogDebug("VideoProcessorBlt 失败 (0x{Hr:X8})", hr);
                return false;
            }
            _vpOutputTex = outputTex;
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "GPU VideoProcessor 异常");
            return false;
        }
        finally
        {
            ReleaseCom(ref inputView);
        }
    }

    private void ReleaseGpuScaler()
    {
        _vpOutputTex = IntPtr.Zero;
        _vpOutputPoolIndex = 0;
        for (int i = 0; i < VpOutputPoolSize; i++)
        {
            ReleaseCom(ref _vpOutputPoolView[i]);
            ReleaseCom(ref _vpOutputPoolTex[i]);
        }
        ReleaseCom(ref _vpProcessor);
        ReleaseCom(ref _vpEnumerator);
        ReleaseCom(ref _videoContext);
        ReleaseCom(ref _videoDevice);
        _scalerSrcW = 0;
        _scalerSrcH = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC
    {
        public uint InputFrameFormat;
        public uint InputFrameRateNum;
        public uint InputFrameRateDen;
        public uint InputWidth;
        public uint InputHeight;
        public uint OutputFrameRateNum;
        public uint OutputFrameRateDen;
        public uint OutputWidth;
        public uint OutputHeight;
        public uint Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
    {
        public uint FourCC;
        public uint ViewDimension;
        public uint MipSlice;
        public uint ArraySlice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
    {
        public uint ViewDimension;
        public uint MipSlice;
        public uint FirstArraySlice;
        public uint ArraySize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIDEO_PROCESSOR_STREAM
    {
        public int Enable;
        public uint OutputIndex;
        public uint InputFrameOrField;
        public uint PastFrames;
        public uint FutureFrames;
        public IntPtr ppPastSurfaces;
        public IntPtr pInputSurface;
        public IntPtr ppFutureSurfaces;
        public IntPtr ppPastSurfacesRight;
        public IntPtr pInputSurfaceRight;
        public IntPtr ppFutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>
    /// 排空异步 MFT 事件泵：把待决事件全部计入输入/输出额度。
    /// maxWaitMs&gt;0 时在无事件时短暂等待（1ms 轮询），且一旦收到期望的额度（wantInput/wantOutput）立即返回，
    /// 不再像旧同步等待那样最长空转 40ms。
    /// </summary>
    private void PumpAsyncEvents(int maxWaitMs, bool wantInput, bool wantOutput, bool yieldOnly = false)
    {
        if (!_isAsyncMft || _eventGen == IntPtr.Zero) return;
        if (wantInput && _asyncNeedInputCredits > 0) return;
        if (wantOutput && _asyncHaveOutputCredits > 0) return;

        var startTs = System.Diagnostics.Stopwatch.GetTimestamp();
        var freq = System.Diagnostics.Stopwatch.Frequency;
        var deadline = startTs + (long)(freq * (maxWaitMs / 1000.0));
        // 短等待阶段（~200µs）用轻量自旋维持亚毫秒级延迟；超过后退让 1ms（已启用 timeBeginPeriod(1)），
        // 避免长达 6ms 的 Thread.Yield() 死循环空烧 36%~86% 单核 CPU。
        var spinDeadline = startTs + (long)(freq * 0.0002);
        while (true)
        {
            // IMFMediaEventGenerator::GetEvent (vtable slot 3)
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)_eventGen)[3])(_eventGen, MfEventFlagNoWait, out var ev);
            LastEventHr = hr;
            if (hr == MfENoEventsAvailable)
            {
                var nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
                if (maxWaitMs > 0 && nowTs < deadline)
                {
                    if (yieldOnly && nowTs < spinDeadline)
                        Thread.SpinWait(64);
                    else
                        Thread.Sleep(1);
                    continue;
                }
                break;
            }
            if (hr < 0 || ev == IntPtr.Zero) break;

            uint eventType = 0;
            try
            {
                // IMFMediaEvent::GetType (vtable slot 33)
                ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)(*(IntPtr**)ev)[33])(ev, out eventType);
                LastEventType = eventType;
            }
            finally
            {
                ReleaseCom(ref ev);
            }

            if (eventType == MeError)
            {
                _logger?.LogWarning("异步 MFT 报告 MEError（编码器故障，GPU 驱动重置或资源异常），将触发编码器重建");
                Volatile.Write(ref _faulted, 1);
                break;
            }

            if (eventType == MeNonFatalError)
            {
                _logger?.LogDebug("异步 MFT 报告 MENonFatalError（非致命错误，继续运行）");
                continue;
            }

            if (eventType == MeTransformNeedInput)
            {
                NeedInputSeen++;
                _asyncNeedInputCredits++;
                if (wantInput) return;
            }
            else if (eventType == MeTransformHaveOutput)
            {
                HaveOutputSeen++;
                _asyncHaveOutputCredits++;
                if (wantOutput) return;
            }
        }
    }

    /// <summary>每次 ProcessOutput 只消费一次 HaveOutput 额度，不丢掉已排队的其他完成事件。</summary>
    private EncodedVideoFrame? TryDrainOneOutput()
    {
        if (!_isAsyncMft || _asyncHaveOutputCredits <= 0) return null;
        _asyncHaveOutputCredits--;
        return DrainOutputSample();
    }

    private EncodedVideoFrame? DrainOutputSample()
    {
        if (!_outStreamInfoCached)
        {
            // IMFTransform::GetOutputStreamInfo (vtable slot 7)
            MFT_OUTPUT_STREAM_INFO streamInfo = default;
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, out MFT_OUTPUT_STREAM_INFO, int>)(*(IntPtr**)_mft)[7])(_mft, 0, out streamInfo);
            _mftProvidesSamples = (streamInfo.Flags & 0x100) != 0 || (streamInfo.Flags & 0x200) != 0;
            _cachedOutAllocSize = Math.Max((uint)_outputBufferBytes, streamInfo.Size);
            _outStreamInfoCached = true;
        }

        var mftProvidesSamples = _mftProvidesSamples;
        IntPtr outSample = IntPtr.Zero;
        if (!mftProvidesSamples)
        {
            if (_reusableOutSample == IntPtr.Zero || _reusableOutBuf == IntPtr.Zero)
            {
                ReleaseCom(ref _reusableOutBuf);
                ReleaseCom(ref _reusableOutSample);
                CheckHr(MFCreateSample(out _reusableOutSample), "MFCreateSample(out)");
                CheckHr(MFCreateMemoryBuffer(_cachedOutAllocSize, out _reusableOutBuf), "MFCreateMemoryBuffer(out)");
                CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)_reusableOutSample)[42])(_reusableOutSample, _reusableOutBuf), "AddBuffer(out)");
            }
            else
            {
                // IMFMediaBuffer::SetCurrentLength(0) (vtable slot 6)
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)(*(IntPtr**)_reusableOutBuf)[6])(_reusableOutBuf, 0);
            }
            outSample = _reusableOutSample;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var outData = new MFT_OUTPUT_DATA_BUFFER
            {
                StreamId = 0,
                Sample = outSample,
                Status = 0,
                Events = IntPtr.Zero,
            };

            // IMFTransform::ProcessOutput (vtable slot 25)
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, ref MFT_OUTPUT_DATA_BUFFER, out uint, int>)(*(IntPtr**)_mft)[25])(
                _mft, 0, 1, ref outData, out _);
            LastProcessOutputHr = hr;

            if (outData.Events != IntPtr.Zero)
            {
                var ev = outData.Events;
                ReleaseCom(ref ev);
            }

            if (hr == MfEMftStreamChange && attempt == 0)
            {
                // 编码器首次产出时刷新协商后的输出媒体类型（含 SPS/PPS）与输出缓冲信息再重取样本。
                _outStreamInfoCached = false;
                ReleaseCom(ref _reusableOutBuf);
                ReleaseCom(ref _reusableOutSample);
                IntPtr newOutType = IntPtr.Zero;
                // IMFTransform::GetOutputAvailableType (vtable slot 14)
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, out IntPtr, int>)(*(IntPtr**)_mft)[14])(_mft, 0, 0, out newOutType) >= 0 && newOutType != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)(*(IntPtr**)_mft)[16])(_mft, 0, newOutType, 0);
                    ReleaseCom(ref newOutType);
                    MFT_OUTPUT_STREAM_INFO refreshed = default;
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, out MFT_OUTPUT_STREAM_INFO, int>)(*(IntPtr**)_mft)[7])(_mft, 0, out refreshed);
                    _mftProvidesSamples = (refreshed.Flags & 0x100) != 0 || (refreshed.Flags & 0x200) != 0;
                    _cachedOutAllocSize = Math.Max((uint)_outputBufferBytes, refreshed.Size);
                    _outStreamInfoCached = true;
                    mftProvidesSamples = _mftProvidesSamples;
                    if (!mftProvidesSamples)
                    {
                        CheckHr(MFCreateSample(out _reusableOutSample), "MFCreateSample(out)");
                        CheckHr(MFCreateMemoryBuffer(_cachedOutAllocSize, out _reusableOutBuf), "MFCreateMemoryBuffer(out)");
                        CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)_reusableOutSample)[42])(_reusableOutSample, _reusableOutBuf), "AddBuffer(out)");
                        outSample = _reusableOutSample;
                    }
                    else
                    {
                        outSample = IntPtr.Zero;
                    }
                    continue;
                }
                return null;
            }

            if (hr == MfEMftNeedMoreInput || hr < 0 || outData.Sample == IntPtr.Zero)
            {
                if (mftProvidesSamples && outData.Sample != IntPtr.Zero)
                {
                    var s = outData.Sample;
                    ReleaseCom(ref s);
                }
                return null;
            }

            var producedSample = outData.Sample;
            try
            {
                // IMFSample::ConvertToContiguousBuffer (vtable slot 41)
                IntPtr contig = IntPtr.Zero;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(*(IntPtr**)producedSample)[41])(producedSample, out contig);
                if (hr < 0 || contig == IntPtr.Zero) return null;

                try
                {
                    CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, out uint, out uint, int>)(*(IntPtr**)contig)[3])(
                        contig, out var dataPtr, out _, out var curLen), "Lock(out)");
                    try
                    {
                        if (curLen == 0) return null;
                        var bytes = new byte[curLen];
                        Marshal.Copy(dataPtr, bytes, 0, (int)curLen);

                        var cleanGuid = MfSampleExtensionCleanPoint;
                        uint cleanPoint = 0;
                        // IMFAttributes::GetUINT32 (vtable slot 7)
                        int cpHr = ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out uint, int>)(*(IntPtr**)producedSample)[7])(
                            producedSample, ref cleanGuid, out cleanPoint);
                        var isKey = (cpHr >= 0 && cleanPoint != 0)
                                    || (IsHevc ? ContainsHevcIdr(bytes) : ContainsH264Idr(bytes));
                        var capMs = _inFlightCaptureMs.Count > 0 ? _inFlightCaptureMs.Dequeue() : Math.Max(0, _lastSampleTime100Ns / 10_000);
                        return new EncodedVideoFrame(bytes, isKey, capMs);
                    }
                    finally
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)contig)[4])(contig);
                    }
                }
                finally
                {
                    ReleaseCom(ref contig);
                }
            }
            finally
            {
                if (mftProvidesSamples)
                {
                    ReleaseCom(ref producedSample);
                }
            }
        }

        return null;
    }

    private void InitializeMft(int bitrateKbps, bool preferHevc)
    {
        // 仅在主控端明确声明支持 HEVC 硬解时尝试「硬件」HEVC MFT（绝不回落至极慢的软件 HEVC）。
        if (preferHevc)
        {
            var hevcInfo = new MFT_REGISTER_TYPE_INFO { MajorType = MfMediaTypeVideo, Subtype = MfVideoFormatHevc };
            var hevcFlags = new[]
            {
                MftEnumFlagHardware | MftEnumFlagAsyncMft | MftEnumFlagSortAndFilter,
                MftEnumFlagHardware | MftEnumFlagSortAndFilter,
            };
            foreach (var flags in hevcFlags)
            {
                if (TryActivateMft(flags, isHw: true, isHevc: true, hevcInfo, bitrateKbps))
                    return;
            }
            _logger?.LogInformation("WinStream 未找到可用的硬件 HEVC 编码器，自动回落至 H.264");
        }

        var outTypeInfo = new MFT_REGISTER_TYPE_INFO { MajorType = MfMediaTypeVideo, Subtype = MfVideoFormatH264 };

        // 先尝试纯硬件 MFT（包含异步 GPU 硬件编码器 NVENC / QSV / AMF），不可用再回落系统内置 Microsoft H264 Encoder MFT。
        var flagsOrder = new[]
        {
            (Flags: MftEnumFlagHardware | MftEnumFlagAsyncMft | MftEnumFlagSortAndFilter, IsHw: true),
            (Flags: MftEnumFlagHardware | MftEnumFlagSortAndFilter, IsHw: true),
            (Flags: MftEnumFlagSyncMft | MftEnumFlagSortAndFilter, IsHw: false),
        };

        foreach (var (flags, isHw) in flagsOrder)
        {
            if (TryActivateMft(flags, isHw, isHevc: false, outTypeInfo, bitrateKbps))
                return;
        }

        throw new InvalidOperationException("当前系统未找到可用的 Media Foundation H.264/HEVC 编码器。");
    }

    /// <summary>识别硬件编码器名称所属的 PCI 厂商 ID（NVIDIA=0x10DE / Intel=0x8086 / AMD=0x1002 / 未知=0）。</summary>
    internal static uint InferEncoderVendorId(string? encoderName)
    {
        if (string.IsNullOrWhiteSpace(encoderName)) return 0;
        if (encoderName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || encoderName.Contains("NVENC", StringComparison.OrdinalIgnoreCase))
            return 0x10DE;
        if (encoderName.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            || encoderName.Contains("Quick Sync", StringComparison.OrdinalIgnoreCase)
            || encoderName.Contains("QSV", StringComparison.OrdinalIgnoreCase))
            return 0x8086;
        if (encoderName.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || encoderName.Contains("AMF", StringComparison.OrdinalIgnoreCase)
            || encoderName.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return 0x1002;
        return 0;
    }

    /// <summary>
    /// 按采集端 GPU 厂商与运行时黑名单排序候选 MFT：
    /// 1) 过滤运行时持续故障的黑名单硬件编码器；
    /// 2) 双显卡笔记本（Optimus / AMD+NVIDIA）优先选中与采集端同卡的硬件 MFT，确保 D3D11 零拷贝直喂成功；
    /// 3) 无采集设备偏好时按 NVIDIA → Intel → AMD → 其他顺序尝试。
    /// </summary>
    internal static List<int> OrderMftCandidateIndices(
        IReadOnlyList<string> candidateNames,
        uint captureAdapterVendorId,
        bool isHw,
        IReadOnlySet<string>? excludedEncoderNames)
    {
        var list = new List<(int Index, int Priority)>(candidateNames.Count);
        for (int i = 0; i < candidateNames.Count; i++)
        {
            var name = candidateNames[i] ?? string.Empty;
            if (isHw && excludedEncoderNames is not null && !string.IsNullOrWhiteSpace(name)
                && excludedEncoderNames.Contains(name))
            {
                continue;
            }
            var vendor = InferEncoderVendorId(name);
            int prio;
            if (isHw && captureAdapterVendorId != 0 && vendor == captureAdapterVendorId)
                prio = 0;
            else if (vendor == 0x10DE)
                prio = 1;
            else if (vendor == 0x8086)
                prio = 2;
            else if (vendor == 0x1002)
                prio = 3;
            else
                prio = 4;
            list.Add((i, prio));
        }
        list.Sort((a, b) => a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority) : a.Index.CompareTo(b.Index));
        return list.Select(x => x.Index).ToList();
    }

    /// <summary>
    /// 厂商差异化速度/质量比（AVEncCommonQualityVsSpeed）：
    /// AMD AMF / 老款 Intel QSV 在 QVS=100 时容易开启多遍前瞻拉高延迟（>30ms），封顶 50 保低延迟稳态；
    /// NVIDIA NVENC 保持完整档位梯度。
    /// </summary>
    internal static uint ComputeVendorQualityVsSpeed(string? encoderName, int bitrateKbps)
    {
        var vendor = InferEncoderVendorId(encoderName);
        if (vendor is 0x1002 or 0x8086)
            return bitrateKbps >= 40_000 ? 50u : bitrateKbps >= 18_000 ? 40u : 25u;
        return bitrateKbps >= 40_000 ? 100u : bitrateKbps >= 18_000 ? 70u : 35u;
    }

    private static uint QueryAdapterVendorId(IntPtr d3dDevice)
    {
        if (d3dDevice == IntPtr.Zero) return 0;
        IntPtr dxgiDevice = IntPtr.Zero;
        IntPtr adapter = IntPtr.Zero;
        try
        {
            var iid = IidIdxgidevice;
            if (QueryInterface(d3dDevice, ref iid, out dxgiDevice) < 0 || dxgiDevice == IntPtr.Zero)
                return 0;
            // IDXGIDevice::GetAdapter (vtable slot 7)
            if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(*(IntPtr**)dxgiDevice)[7])(dxgiDevice, out adapter) < 0
                || adapter == IntPtr.Zero)
                return 0;
            // IDXGIAdapter::GetDesc (vtable slot 8) — DXGI_ADAPTER_DESC: 256B Description + 4B VendorId
            byte* descBuf = stackalloc byte[320];
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)adapter)[8])(adapter, (IntPtr)descBuf) < 0)
                return 0;
            var vendorId = *(uint*)(descBuf + 256);
            return vendorId == 0x1022 ? 0x1002u : vendorId; // AMD ACPI/PCI 双 ID 归一化
        }
        catch
        {
            return 0;
        }
        finally
        {
            ReleaseCom(ref adapter);
            ReleaseCom(ref dxgiDevice);
        }
    }

    private bool TryActivateMft(uint enumFlags, bool isHw, bool isHevc, MFT_REGISTER_TYPE_INFO outInfo, int bitrateKbps)
    {
        int hr = MFTEnumEx(MftCategoryVideoEncoder, enumFlags, IntPtr.Zero, ref outInfo, out var activateArray, out var count);
        if (hr < 0 || count == 0 || activateArray == IntPtr.Zero) return false;

        try
        {
            var ptrs = (IntPtr*)activateArray;
            var names = new string[count];
            for (int i = 0; i < count; i++)
                names[i] = ptrs[i] != IntPtr.Zero ? ReadFriendlyName(ptrs[i]) : string.Empty;

            var orderedIndices = OrderMftCandidateIndices(names, _captureAdapterVendorId, isHw, _excludedEncoderNames);
            foreach (var i in orderedIndices)
            {
                var activate = ptrs[i];
                if (activate == IntPtr.Zero) continue;

                var name = names[i];
                var iid = IidImfTransform;
                // IMFActivate::ActivateObject (vtable slot 33)
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out IntPtr, int>)(*(IntPtr**)activate)[33])(activate, ref iid, out var mft);
                if (hr < 0 || mft == IntPtr.Zero) continue;

                if (ConfigureMft(mft, name, isHw, isHevc, bitrateKbps))
                {
                    _mft = mft;
                    IsHevc = isHevc;
                    IsHardware = isHw && !string.Equals(name, "H264 Encoder MFT", StringComparison.OrdinalIgnoreCase);
                    EncoderName = string.IsNullOrWhiteSpace(name)
                        ? (isHevc ? "GPU HEVC" : (IsHardware ? "GPU H.264" : "Microsoft H.264 MFT"))
                        : name;
                    _logger?.LogInformation("WinStream 编码器就绪：{Name}（编码={Codec}，硬件={Hw}，GPU直喂={Gpu}，异步={Async}，{W}×{H}@{Fps}fps，{Kbps}kbps）",
                        EncoderName, isHevc ? "HEVC" : "H.264", IsHardware, _gpuSupported, _isAsyncMft, _width, _height, _fps, bitrateKbps);
                    return true;
                }

                ReleaseCom(ref mft);
            }
        }
        finally
        {
            var ptrs = (IntPtr*)activateArray;
            for (int i = 0; i < count; i++)
                ReleaseCom(ref ptrs[i]);
            Marshal.FreeCoTaskMem(activateArray);
        }

        return false;
    }

    private bool ConfigureMft(IntPtr mft, string friendlyName, bool isHwCandidate, bool isHevc, int bitrateKbps)
    {
        IntPtr outType = IntPtr.Zero;
        IntPtr inType = IntPtr.Zero;
        IntPtr codecApi = IntPtr.Zero;
        IntPtr mftAttrs = IntPtr.Zero;
        IntPtr eventGen = IntPtr.Zero;
        IntPtr d3dDev = IntPtr.Zero;
        IntPtr d3dCtx = IntPtr.Zero;
        IntPtr dxgiMgr = IntPtr.Zero;
        bool isAsync = false;
        try
        {
            // 0. 关键：Windows 硬件编码 MFT（NVENC / QSV / AMF）全为异步 MFT，必须先解锁 MF_TRANSFORM_ASYNC_UNLOCK=1 才能 SetOutputType！
            // IMFTransform::GetAttributes (vtable slot 8)
            if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(*(IntPtr**)mft)[8])(mft, out mftAttrs) >= 0 && mftAttrs != IntPtr.Zero)
            {
                var asyncGuid = MfTransformAsync;
                uint asyncVal = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out uint, int>)(*(IntPtr**)mftAttrs)[7])(mftAttrs, ref asyncGuid, out asyncVal) >= 0 && asyncVal != 0)
                {
                    isAsync = true;
                    SetUInt32(mftAttrs, MfTransformAsyncUnlock, 1);
                    var evGuid = IidImfMediaEventGenerator;
                    if (QueryInterface(mft, ref evGuid, out eventGen) < 0 || eventGen == IntPtr.Zero)
                        return false;
                }

                // 强制低延迟属性（减少硬件内部帧缓冲）。
                try { SetUInt32(mftAttrs, MfLowLatency, 1); } catch { }
            }

            // 0.5 微软 Direct3D-Aware MFT 规范要求：必须在 SetOutputType / SetInputType 之前发送 MFT_MESSAGE_SET_D3D_MANAGER，
            // 否则 Intel QSV 与 AMD AMF 硬件编码器经常拒收 D3D 管理器或退回 CPU 拷贝！
            // 同时校验双显卡场景：仅当编码器厂商与采集端 D3D11 设备同卡（或厂商未知）时才绑定 D3D 管理器，避免跨卡传递导致失败。
            var mftVendor = InferEncoderVendorId(friendlyName);
            var vendorCompatible = _captureAdapterVendorId == 0 || mftVendor == 0 || mftVendor == _captureAdapterVendorId;
            if (isHwCandidate && vendorCompatible && _gpuDevicePtr != IntPtr.Zero && EnableGpuMultithreading(_gpuDevicePtr))
            {
                int gpuHr = MFCreateDXGIDeviceManager(out var resetToken, out dxgiMgr);
                if (gpuHr >= 0 && dxgiMgr != IntPtr.Zero)
                {
                    gpuHr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)(*(IntPtr**)dxgiMgr)[7])(dxgiMgr, _gpuDevicePtr, resetToken);
                    if (gpuHr >= 0)
                        gpuHr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)mft)[23])(mft, MftMessageSetD3dManager, dxgiMgr);
                }
                if (gpuHr < 0)
                {
                    _logger?.LogDebug("WinStream MFT({Name}) 未接受前置 D3D 管理器 (0x{Hr:X8})，回退系统内存 NV12 路径", friendlyName, gpuHr);
                    ReleaseCom(ref dxgiMgr);
                }
            }
            else if (isHwCandidate && !vendorCompatible && _gpuDevicePtr != IntPtr.Zero)
            {
                _logger?.LogInformation("WinStream 检测到双显卡异构采集（采集=0x{Cap:X4}，编码器={Name}），自动跳过跨卡 D3D 管理器改走系统内存硬编",
                    _captureAdapterVendorId, friendlyName);
            }

            // 1. 设置输出媒体类型：HEVC Main / H.264 High Profile（先于 ICodecAPI 码控配置，符合 MSFT/NVIDIA MFT 规范顺序）
            if (MFCreateMediaType(out outType) < 0) return false;
            SetGuid(outType, MfMtMajorType, MfMediaTypeVideo);
            SetGuid(outType, MfMtSubtype, isHevc ? MfVideoFormatHevc : MfVideoFormatH264);
            SetUInt32(outType, MfMtAvgBitrate, (uint)Math.Clamp(bitrateKbps, 500, 120_000) * 1000u);
            SetUInt32(outType, MfMtInterlaceMode, 2); // MFVideoInterlace_Progressive
            SetUInt64(outType, MfMtFrameSize, PackUInt64((uint)_width, (uint)_height));
            SetUInt64(outType, MfMtFrameRate, PackUInt64((uint)_fps, 1));
            SetUInt64(outType, MfMtPixelAspectRatio, PackUInt64(1, 1));
            SetBt709VideoRange(outType);
            SetUInt32(outType, MfMtMpeg2Profile, isHevc ? 1u /* eAVEncH265VProfile_Main_420_8 */ : 100u /* High */);

            // IMFTransform::SetOutputType (vtable slot 16)
            var outHr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)(*(IntPtr**)mft)[16])(mft, 0, outType, 0);
            if (outHr < 0)
            {
                if (isHevc) return false;
                _logger?.LogInformation("WinStream 编码器不支持 H.264 High Profile (0x{Hr:X8})，回退 Main Profile", outHr);
                SetUInt32(outType, MfMtMpeg2Profile, 77);
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)(*(IntPtr**)mft)[16])(mft, 0, outType, 0) < 0)
                    return false;
            }

            // 2. 设置输入媒体类型：NV12
            if (MFCreateMediaType(out inType) < 0) return false;
            SetGuid(inType, MfMtMajorType, MfMediaTypeVideo);
            SetGuid(inType, MfMtSubtype, MfVideoFormatNv12);
            SetUInt32(inType, MfMtInterlaceMode, 2);
            SetUInt64(inType, MfMtFrameSize, PackUInt64((uint)_width, (uint)_height));
            SetUInt64(inType, MfMtFrameRate, PackUInt64((uint)_fps, 1));
            SetUInt64(inType, MfMtPixelAspectRatio, PackUInt64(1, 1));
            SetBt709VideoRange(inType);

            // IMFTransform::SetInputType (vtable slot 15)
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)(*(IntPtr**)mft)[15])(mft, 0, inType, 0) < 0)
                return false;

            // 3. 在 SetOutputType/SetInputType 之后配置 ICodecAPI（确保 NVIDIA/Intel/AMD MFT 正确采纳低延迟与码控参数）
            var apiGuid = IidICodecApi;
            if (QueryInterface(mft, ref apiGuid, out codecApi) >= 0 && codecApi != IntPtr.Zero)
            {
                var targetBps = (uint)Math.Clamp(bitrateKbps, 500, 120_000) * 1000u;
                // MaxBitRate 放宽到均值 2.5 倍，让高刷小字/关键帧细节不被码率峰值削平。
                var maxBps = (uint)Math.Min(220_000_000L, (long)targetBps * 5 / 2);
                TrySetCodecBool(codecApi, CodecApiAvLowLatencyMode, true);
                if (!isHevc)
                    TrySetCodecBool(codecApi, CodecApiAvEncH264CabacEnable, true);
                // 优先使用 PeakConstrainedVBR (2) + 差异化质量权重/速度质量比，让 Smooth/Balanced/Ultra 与高刷真彩清晰度拉开明显梯度。
                var rcHr = TrySetCodecUInt32(codecApi, CodecApiAvEncCommonRateControlMode, 2);
                if (rcHr < 0)
                    TrySetCodecUInt32(codecApi, CodecApiAvEncCommonRateControlMode, 0);
                var qualityWeight = bitrateKbps >= 60_000 ? 100u : bitrateKbps >= 40_000 ? 98u : bitrateKbps >= 18_000 ? 88u : 75u;
                var qvs = ComputeVendorQualityVsSpeed(friendlyName, bitrateKbps);
                TrySetCodecUInt32(codecApi, CodecApiAvEncCommonQuality, qualityWeight);
                TrySetCodecUInt32(codecApi, CodecApiAvEncCommonQualityVsSpeed, qvs);
                TrySetCodecUInt32(codecApi, CodecApiAvEncCommonMeanBitRate, targetBps);
                TrySetCodecUInt32(codecApi, CodecApiAvEncCommonMaxBitRate, maxBps);
                TrySetCodecUInt32(codecApi, CodecApiAvEncMpvDefaultBPictureCount, 0);
            }

            // IMFTransform::ProcessMessage (vtable slot 23)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)mft)[23])(mft, MftMessageNotifyBeginStreaming, IntPtr.Zero);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)mft)[23])(mft, MftMessageNotifyStartOfStream, IntPtr.Zero);

            _codecApi = codecApi; codecApi = IntPtr.Zero;
            _eventGen = eventGen; eventGen = IntPtr.Zero;
            _d3dDevice = d3dDev; d3dDev = IntPtr.Zero;
            _d3dContext = d3dCtx; d3dCtx = IntPtr.Zero;
            _dxgiManager = dxgiMgr; dxgiMgr = IntPtr.Zero;
            _gpuSupported = _dxgiManager != IntPtr.Zero;
            _isAsyncMft = isAsync;
            _asyncNeedInputCredits = 0;
            _asyncHaveOutputCredits = 0;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(ref dxgiMgr);
            ReleaseCom(ref d3dCtx);
            ReleaseCom(ref d3dDev);
            ReleaseCom(ref eventGen);
            ReleaseCom(ref mftAttrs);
            ReleaseCom(ref codecApi);
            ReleaseCom(ref inType);
            ReleaseCom(ref outType);
        }
    }

    private static void TryAttachD3d11Manager(IntPtr mft, out IntPtr d3dDev, out IntPtr d3dCtx, out IntPtr dxgiMgr)
    {
        d3dDev = IntPtr.Zero;
        d3dCtx = IntPtr.Zero;
        dxgiMgr = IntPtr.Zero;
        try
        {
            int[] featureLevels = [0xB100, 0xB000, 0xA100];
            if (D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, featureLevels, featureLevels.Length, 7, out d3dDev, out _, out d3dCtx) < 0
                || d3dDev == IntPtr.Zero)
                return;

            if (MFCreateDXGIDeviceManager(out var resetToken, out dxgiMgr) < 0 || dxgiMgr == IntPtr.Zero)
                return;

            // IMFDXGIDeviceManager::ResetDevice (vtable slot 7: IUnknown 0..2, CloseDeviceHandle 3, GetVideoService 4, LockDevice 5, OpenDeviceHandle 6, ResetDevice 7)
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)(*(IntPtr**)dxgiMgr)[7])(dxgiMgr, d3dDev, resetToken);
            if (hr < 0) return;

            // IMFTransform::ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, dxgiMgr)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)mft)[23])(mft, MftMessageSetD3dManager, dxgiMgr);
        }
        catch { }
    }

    /// <summary>多核并行高速 BGRA32 → NV12（BT.709，同尺寸直转、缩放走双线性）。</summary>
    internal static void ConvertBgraToNv12(
        byte[] src, int srcW, int srcH, int srcStride,
        byte[] dstNv12, int dstW, int dstH)
    {
        fixed (byte* pDst = dstNv12)
        {
            ConvertBgraToNv12Core(src, srcW, srcH, srcStride, pDst, dstW, dstH);
        }
    }

    /// <summary>直接写入非托管目标缓冲（MFReal 锁定内存）：省去整帧 NV12 的二次拷贝。</summary>
    internal static void ConvertBgraToNv12ToPointer(
        byte[] src, int srcW, int srcH, int srcStride,
        byte* dstNv12, int dstW, int dstH)
        => ConvertBgraToNv12Core(src, srcW, srcH, srcStride, dstNv12, dstW, dstH);

    private sealed record CachedBilinearCols(int SrcW, int DstW, (int LeftOff, int RightOff, int Weight)[] Columns);
    private static volatile CachedBilinearCols? s_cachedCols;

    private static (int LeftOff, int RightOff, int Weight)[] GetCachedBilinearColumns(int srcW, int dstW)
    {
        var cached = s_cachedCols;
        if (cached is not null && cached.SrcW == srcW && cached.DstW == dstW)
            return cached.Columns;
        var cols = new (int LeftOff, int RightOff, int Weight)[dstW];
        for (var x = 0; x < dstW; x++)
        {
            var (l, r, w) = BilinearAxis(x, srcW, dstW);
            cols[x] = (l << 2, r << 2, w);
        }
        s_cachedCols = new CachedBilinearCols(srcW, dstW, cols);
        return cols;
    }

    private static void ConvertBgraToNv12Core(
        byte[] src, int srcW, int srcH, int srcStride,
        byte* dstNv12, int dstW, int dstH)
    {
        var sameSize = srcW == dstW && srcH == dstH;
        var yPlaneBytes = dstW * dstH;
        var rowPairs = dstH >> 1;
        // 缓存双线性列映射表（并预乘 4 字节步长），消除每帧 30KB 分配与重复浮点计算。
        var columns = sameSize ? [] : GetCachedBilinearColumns(srcW, dstW);

        Parallel.For(0, rowPairs, pair =>
        {
            fixed (byte* pSrc = src)
            {
                var pDst = dstNv12;
                var y0 = pair << 1;
                var y1 = y0 + 1;
                var yRow0 = pDst + (long)y0 * dstW;
                var yRow1 = pDst + (long)y1 * dstW;
                var uvRow = pDst + yPlaneBytes + (long)pair * dstW;

                if (sameSize)
                {
                    var srcRow0 = pSrc + (long)y0 * srcStride;
                    var srcRow1 = pSrc + (long)y1 * srcStride;
                    for (int x = 0; x < dstW; x += 2)
                    {
                        var p0 = srcRow0 + (x << 2);
                        int b0 = p0[0], g0 = p0[1], r0 = p0[2];
                        int b1 = p0[4], g1 = p0[5], r1 = p0[6];
                        yRow0[x] = ClampY(((47 * r0 + 157 * g0 + 16 * b0 + 128) >> 8) + 16);
                        yRow0[x + 1] = ClampY(((47 * r1 + 157 * g1 + 16 * b1 + 128) >> 8) + 16);

                        var p1 = srcRow1 + (x << 2);
                        int b2 = p1[0], g2 = p1[1], r2 = p1[2];
                        int b3 = p1[4], g3 = p1[5], r3 = p1[6];
                        yRow1[x] = ClampY(((47 * r2 + 157 * g2 + 16 * b2 + 128) >> 8) + 16);
                        yRow1[x + 1] = ClampY(((47 * r3 + 157 * g3 + 16 * b3 + 128) >> 8) + 16);
                        WriteChroma420(uvRow + x, r0 + r1 + r2 + r3, g0 + g1 + g2 + g3, b0 + b1 + b2 + b3);
                    }
                }
                else
                {
                    // 双线性缩放（此前为最近邻：缩小时文字/斜线严重锯齿发糊，对标 Mac 的 GPU 缩放观感）。
                    var (iy0, iyNext0, fy0) = BilinearAxis(y0, srcH, dstH);
                    var (iy1, iyNext1, fy1) = BilinearAxis(y1, srcH, dstH);
                    var srcTop0 = pSrc + (long)iy0 * srcStride;
                    var srcBot0 = pSrc + (long)iyNext0 * srcStride;
                    var srcTop1 = pSrc + (long)iy1 * srcStride;
                    var srcBot1 = pSrc + (long)iyNext1 * srcStride;

                    for (int x = 0; x < dstW; x += 2)
                    {
                        var (ix0, right0, fx0) = columns[x];
                        var (ix1, right1, fx1) = columns[x + 1];
                        SampleBgraBilinear(srcTop0, srcBot0, ix0, right0, fx0, fy0, out var r0, out var g0, out var b0);
                        SampleBgraBilinear(srcTop0, srcBot0, ix1, right1, fx1, fy0, out var r1, out var g1, out var b1);
                        yRow0[x] = ClampY(((47 * r0 + 157 * g0 + 16 * b0 + 128) >> 8) + 16);
                        yRow0[x + 1] = ClampY(((47 * r1 + 157 * g1 + 16 * b1 + 128) >> 8) + 16);

                        SampleBgraBilinear(srcTop1, srcBot1, ix0, right0, fx0, fy1, out var r2, out var g2, out var b2);
                        SampleBgraBilinear(srcTop1, srcBot1, ix1, right1, fx1, fy1, out var r3, out var g3, out var b3);
                        yRow1[x] = ClampY(((47 * r2 + 157 * g2 + 16 * b2 + 128) >> 8) + 16);
                        yRow1[x + 1] = ClampY(((47 * r3 + 157 * g3 + 16 * b3 + 128) >> 8) + 16);
                        WriteChroma420(uvRow + x, r0 + r1 + r2 + r3, g0 + g1 + g2 + g3, b0 + b1 + b2 + b3);
                    }
                }
            }
        });
    }

    private static void WriteChroma420(byte* dst, int sumR, int sumG, int sumB)
    {
        dst[0] = ClampUv(((-26 * sumR - 87 * sumG + 112 * sumB + 512) >> 10) + 128);
        dst[1] = ClampUv(((112 * sumR - 102 * sumG - 10 * sumB + 512) >> 10) + 128);
    }

    private static (int Left, int Right, int Weight) BilinearAxis(int dst, int srcSize, int dstSize)
    {
        // 先限制浮点位置，再取小数权重，避免放大时左边和上边错误混入相邻像素。
        var pos = Math.Clamp((dst + 0.5f) * srcSize / dstSize - 0.5f, 0, srcSize - 1);
        var left = (int)pos;
        return (left, Math.Min(left + 1, srcSize - 1), (int)MathF.Round((pos - left) * 64));
    }

    // 每色占 21 位，双轴权重各 6 位。255 × 64 × 64 加舍入偏移仍小于 2^20，通道间不会进位。
    private static long PackBgr(byte* p) => p[0] | ((long)p[1] << 21) | ((long)p[2] << 42);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void SampleBgraBilinear(byte* top, byte* bottom, int x0ByteOff, int x1ByteOff, int fx, int fy, out int r, out int g, out int b)
    {
        var a = PackBgr(top + x0ByteOff) * (64 - fx) + PackBgr(top + x1ByteOff) * fx;
        var c = PackBgr(bottom + x0ByteOff) * (64 - fx) + PackBgr(bottom + x1ByteOff) * fx;
        var rgb = a * (64 - fy) + c * fy + ((1L << 11) | (1L << 32) | (1L << 53));
        b = (int)(rgb >> 12) & 255;
        g = (int)(rgb >> 33) & 255;
        r = (int)(rgb >> 54) & 255;
    }

    private static byte ClampY(int v) => (byte)(v < 16 ? 16 : (v > 235 ? 235 : v));
    private static byte ClampUv(int v) => (byte)(v < 16 ? 16 : (v > 240 ? 240 : v));

    internal static bool ContainsHevcIdr(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i < annexB.Length - 4; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalIdx = -1;
                if (annexB[i + 2] == 1) nalIdx = i + 3;
                else if (annexB[i + 2] == 0 && i + 4 < annexB.Length && annexB[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx >= 0 && nalIdx < annexB.Length)
                {
                    var nalType = (annexB[nalIdx] >> 1) & 0x3F;
                    if (nalType is 19 or 20 or 21 or 32) return true; // IDR_W_RADL / IDR_N_LP / CRA / VPS
                }
            }
        }
        return false;
    }

    internal static bool ContainsH264Idr(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i < annexB.Length - 4; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalIdx = -1;
                if (annexB[i + 2] == 1) nalIdx = i + 3;
                else if (annexB[i + 2] == 0 && i + 4 < annexB.Length && annexB[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx >= 0 && nalIdx < annexB.Length)
                {
                    var nalType = annexB[nalIdx] & 0x1F;
                    if (nalType is 5 or 7) return true; // IDR or SPS
                }
            }
        }
        return false;
    }

    private static string ReadFriendlyName(IntPtr activate)
    {
        var guid = MftFriendlyNameAttribute;
        // IMFAttributes::GetAllocatedString (vtable slot 13)
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out IntPtr, out uint, int>)(*(IntPtr**)activate)[13])(
            activate, ref guid, out var strPtr, out _);
        if (hr < 0 || strPtr == IntPtr.Zero) return string.Empty;
        try { return Marshal.PtrToStringUni(strPtr) ?? string.Empty; }
        finally { Marshal.FreeCoTaskMem(strPtr); }
    }

    private static int TrySetCodecBool(IntPtr codecApi, Guid param, bool val)
    {
        var v = new VARIANT { Vt = 11 /* VT_BOOL */, BoolVal = val ? (short)-1 : (short)0 };
        var g = param;
        // ICodecAPI::SetValue (vtable slot 9; slot 8 is GetValue)
        return ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, ref VARIANT, int>)(*(IntPtr**)codecApi)[9])(codecApi, ref g, ref v);
    }

    private static int TrySetCodecUInt32(IntPtr codecApi, Guid param, uint val)
    {
        var v = new VARIANT { Vt = 19 /* VT_UI4 */, UIntVal = val };
        var g = param;
        return ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, ref VARIANT, int>)(*(IntPtr**)codecApi)[9])(codecApi, ref g, ref v);
    }

    private static void SetGuid(IntPtr attrs, Guid key, Guid value)
    {
        var k = key;
        var v = value;
        // IMFAttributes::SetGUID (vtable slot 24)
        CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, ref Guid, int>)(*(IntPtr**)attrs)[24])(attrs, ref k, ref v), "SetGUID");
    }

    private static void SetUInt32(IntPtr attrs, Guid key, uint value)
    {
        var k = key;
        // IMFAttributes::SetUINT32 (vtable slot 21)
        CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, uint, int>)(*(IntPtr**)attrs)[21])(attrs, ref k, value), "SetUINT32");
    }

    private static void SetUInt64(IntPtr attrs, Guid key, ulong value)
    {
        var k = key;
        // IMFAttributes::SetUINT64 (vtable slot 22)
        CheckHr(((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, ulong, int>)(*(IntPtr**)attrs)[22])(attrs, ref k, value), "SetUINT64");
    }

    private static void SetBt709VideoRange(IntPtr mediaType)
    {
        SetUInt32(mediaType, MfMtVideoPrimaries, 2);   // MFVideoPrimaries_BT709
        SetUInt32(mediaType, MfMtTransferFunction, 5); // MFVideoTransFunc_709
        SetUInt32(mediaType, MfMtYuvMatrix, 1);       // MFVideoTransferMatrix_BT709
        SetUInt32(mediaType, MfMtNominalRange, 2);    // MFNominalRange_16_235
    }

    private static bool EnableGpuMultithreading(IntPtr device)
    {
        // ID3D11Device::GetImmediateContext (slot 40)；多线程接口属于立即上下文。
        ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, void>)(*(IntPtr**)device)[40])(device, out var context);
        if (context == IntPtr.Zero) return false;
        IntPtr multithread = IntPtr.Zero;
        try
        {
            var iid = IidD3d11Multithread;
            if (QueryInterface(context, ref iid, out multithread) < 0 || multithread == IntPtr.Zero)
                return false;
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)(*(IntPtr**)multithread)[5])(multithread, 1);
            return ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)multithread)[6])(multithread) != 0;
        }
        finally
        {
            ReleaseCom(ref multithread);
            ReleaseCom(ref context);
        }
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private static int QueryInterface(IntPtr unk, ref Guid iid, out IntPtr result)
        => ((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, out IntPtr, int>)(*(IntPtr**)unk)[0])(unk, ref iid, out result);

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)ptr)[2])(ptr);
            ptr = IntPtr.Zero;
        }
    }

    private static void CheckHr(int hr, string op)
    {
        if (hr < 0) throw new COMException($"Media Foundation {op} 失败 (0x{hr:X8})", hr);
    }

    private static void EnsureMfStartup()
    {
        lock (s_mfInitLock)
        {
            if (s_mfStarted) return;
            CheckHr(MFStartup(MfVersion, MfStartupLite), "MFStartup");
            s_mfStarted = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mft != IntPtr.Zero)
        {
            // 异步硬件 MFT（NVIDIA/QSV/AMF）安全关闭顺序（严格遵循 Microsoft Media Foundation DXGI MFT 规范）：
            // 1) 绝不发送 MFT_MESSAGE_NOTIFY_END_OF_STREAM / COMMAND_DRAIN（会向 NVIDIA MF 工作队列投递新的异步收尾任务，
            //    与随后立即执行 Release/Shutdown 产生临界区竞态导致 ntdll.dll 0xC0000005）；
            // 2) 仅同步 Flush → EndStreaming → 解绑 D3D11 设备管理器（SET_D3D_MANAGER = 0）→ IMFShutdown::Shutdown。
            try
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)_mft)[23])(_mft, MftMessageCommandFlush, IntPtr.Zero);
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)_mft)[23])(_mft, MftMessageNotifyEndStreaming, IntPtr.Zero);
                if (_isAsyncMft && _eventGen != IntPtr.Zero)
                {
                    PumpAsyncEvents(maxWaitMs: 0, wantInput: false, wantOutput: false);
                }
                if (_dxgiManager != IntPtr.Zero)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)(*(IntPtr**)_mft)[23])(_mft, MftMessageSetD3dManager, IntPtr.Zero);
                }
            }
            catch { }

            IntPtr shutdown = IntPtr.Zero;
            try
            {
                var sdGuid = IidImfShutdown;
                if (QueryInterface(_mft, ref sdGuid, out shutdown) >= 0 && shutdown != IntPtr.Zero)
                {
                    // IMFShutdown::Shutdown (vtable slot 3)：等待 MFT 内部异步工作队列彻底停止。
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)shutdown)[3])(shutdown);
                }
            }
            catch { }
            finally
            {
                ReleaseCom(ref shutdown);
            }
        }
        // 严格逆序释放：先停并释放 MFT/事件源/CodecAPI，最后再释放共享 D3D11 缩放纹理与设备管理器。
        ReleaseCom(ref _reusableOutBuf);
        ReleaseCom(ref _reusableOutSample);
        ReleaseCom(ref _eventGen);
        ReleaseCom(ref _codecApi);
        ReleaseCom(ref _mft);
        ReleaseGpuScaler();
        ReleaseCom(ref _dxgiManager);
        ReleaseCom(ref _d3dContext);
        ReleaseCom(ref _d3dDevice);
    }

    [DllImport("mfplat.dll")]
    private static extern int MFCreateDXGISurfaceBuffer(
        ref Guid riid,
        IntPtr punkSurface,
        uint subresourceIndex,
        int fBottomUpWhenLinear,
        out IntPtr ppBuffer);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        [In] int[] pFeatureLevels,
        int featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IntPtr ppMFType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(out IntPtr ppIMFSample);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(
        Guid guidCategory,
        uint flags,
        IntPtr pInputType,
        ref MFT_REGISTER_TYPE_INFO pOutputType,
        out IntPtr pppMFTActivate,
        out int pnumMFTActivate);

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_REGISTER_TYPE_INFO
    {
        public Guid MajorType;
        public Guid Subtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint StreamId;
        public IntPtr Sample;
        public uint Status;
        public IntPtr Events;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public short BoolVal;
        [FieldOffset(8)] public uint UIntVal;
    }
}
