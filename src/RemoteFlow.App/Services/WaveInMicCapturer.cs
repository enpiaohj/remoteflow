using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteFlow.P2p;

namespace RemoteFlow.App.Services;

/// <summary>
/// 零依赖低延迟 Windows 麦克风采集器（纯 winmm.dll waveIn，48 kHz / 16-bit / 单声道 / 20 ms 帧）：
/// • 固定 6 槽 20 ms 预锁定环形缓冲（120 ms 抗抖动，常规采集延迟 20 ms）；
/// • 内置轻量语音活动检测（VAD + 350 ms 尾音保持）：安静时自动停发（0 bps），避免环境底噪灌入远端会议/语音；
/// • 直接输出 491 字节自包含 IMA-ADPCM 数据报（<see cref="P2pPacketType.MediaMicAudioChunk"/>），经加密 UDP/TCP 低延迟上行。
/// </summary>
internal sealed class WaveInMicCapturer : IDisposable
{
    private const int SlotCount = 6;
    private const int BufferBytes = WinStreamAudioCodec.FrameSamplesPerChannel * sizeof(short); // 1920 bytes = 20ms mono @ 48kHz
    private const uint WhdrDone = 0x00000001;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackEvent = 0x00050000;
    private const int VadPeakThreshold = 120;
    private const int VadHangoverFrames = 18; // 18 * 20ms = 360ms 尾音保持，绝不吞字尾

    private readonly object _lock = new();
    private IntPtr _hWaveIn;
    private AutoResetEvent? _readyEvent;
    private Thread? _workerThread;
    private Action<byte[]>? _onPacket;
    private volatile bool _running;
    private bool _disposed;
    private readonly Slot?[] _slots = new Slot?[SlotCount];

    private sealed class Slot
    {
        public readonly byte[] Data = new byte[BufferBytes];
        public GCHandle DataHandle;
        public IntPtr HeaderPtr;
    }

    public bool IsRunning => _running;

    public (bool Ok, string? ErrorMessage) Start(Action<byte[]> onPacket)
    {
        lock (_lock)
        {
            if (_disposed) return (false, "麦克风采集器已释放。");
            if (_running) return (true, null);

            if (waveInGetNumDevs() == 0)
                return (false, "本机未检测到可用的麦克风录音设备。");

            var fmt = new WaveFormatEx
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = 1,
                nSamplesPerSec = WinStreamAudioCodec.SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = WinStreamAudioCodec.SampleRate * 2,
                cbSize = 0,
            };

            var evt = new AutoResetEvent(false);
            var rc = waveInOpen(
                out var hWaveIn,
                WaveMapper,
                ref fmt,
                evt.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CallbackEvent);
            if (rc != 0 || hWaveIn == IntPtr.Zero)
            {
                evt.Dispose();
                return (false, $"无法访问本地默认音频输入设备（错误代码 {rc}）。请检查 Windows 麦克风隐私设置或确认该设备未被其他应用独占。");
            }

            _hWaveIn = hWaveIn;
            _readyEvent = evt;
            _onPacket = onPacket;

            int hdrSize = Marshal.SizeOf<WaveHdr>();
            try
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    var slot = new Slot
                    {
                        HeaderPtr = Marshal.AllocHGlobal(hdrSize),
                    };
                    slot.DataHandle = GCHandle.Alloc(slot.Data, GCHandleType.Pinned);

                    var hdr = new WaveHdr
                    {
                        lpData = slot.DataHandle.AddrOfPinnedObject(),
                        dwBufferLength = BufferBytes,
                        dwFlags = 0,
                    };
                    Marshal.StructureToPtr(hdr, slot.HeaderPtr, fDeleteOld: false);
                    if (waveInPrepareHeader(hWaveIn, slot.HeaderPtr, hdrSize) != 0
                        || waveInAddBuffer(hWaveIn, slot.HeaderPtr, hdrSize) != 0)
                    {
                        throw new InvalidOperationException("初始化音频输入缓冲区失败。");
                    }
                    _slots[i] = slot;
                }

                if (waveInStart(hWaveIn) != 0)
                    throw new InvalidOperationException("无法启动本地音频录制。");
            }
            catch (Exception ex)
            {
                StopAndCleanupLocked();
                return (false, ex.Message);
            }

            _running = true;
            _workerThread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Name = "RemoteFlow-MicCapture",
                Priority = ThreadPriority.AboveNormal,
            };
            _workerThread.Start();
            return (true, null);
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        lock (_lock)
        {
            if (!_running && _hWaveIn == IntPtr.Zero) return;
            _running = false;
            try { _readyEvent?.Set(); } catch { }
            threadToJoin = _workerThread;
            _workerThread = null;
        }

        if (threadToJoin is not null && threadToJoin != Thread.CurrentThread)
        {
            try { threadToJoin.Join(400); } catch { }
        }

        lock (_lock)
        {
            StopAndCleanupLocked();
        }
    }

    private void CaptureLoop()
    {
        ushort seq = 0;
        int adpcmIndex = 0;
        int vadHangover = VadHangoverFrames; // 刚开麦先放行前 360ms 让远端管道立即预热
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        var startTicks = Stopwatch.GetTimestamp();

        while (_running)
        {
            var evt = _readyEvent;
            if (evt is null) break;
            evt.WaitOne(50);
            if (!_running) break;

            for (int i = 0; i < SlotCount && _running; i++)
            {
                Slot? slot;
                IntPtr hIn;
                lock (_lock)
                {
                    if (!_running || _hWaveIn == IntPtr.Zero) break;
                    slot = _slots[i];
                    hIn = _hWaveIn;
                }
                if (slot is null) continue;

                var hdr = Marshal.PtrToStructure<WaveHdr>(slot.HeaderPtr);
                if ((hdr.dwFlags & WhdrDone) == 0) continue;

                if (hdr.dwBytesRecorded >= BufferBytes)
                {
                    var pcm = MemoryMarshal.Cast<byte, short>(slot.Data.AsSpan(0, BufferBytes));
                    bool silent = WinStreamAudioCodec.IsSilent(pcm, VadPeakThreshold);
                    if (!silent)
                        vadHangover = VadHangoverFrames;

                    if (vadHangover > 0)
                    {
                        if (silent) vadHangover--;
                        var tsMs = (uint)Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                        var packet = WinStreamAudioCodec.EncodeMonoMicFrame(pcm, unchecked(++seq), tsMs, ref adpcmIndex);
                        try { _onPacket?.Invoke(packet); } catch { }
                    }
                }

                // 重新入队继续录下一帧 20ms
                hdr.dwBytesRecorded = 0;
                hdr.dwFlags &= ~WhdrDone;
                Marshal.StructureToPtr(hdr, slot.HeaderPtr, fDeleteOld: false);
                if (_running)
                {
                    var addRc = waveInAddBuffer(hIn, slot.HeaderPtr, hdrSize);
                    if (addRc != 0)
                    {
                        _running = false;
                        break;
                    }
                }
            }
        }
    }

    private void StopAndCleanupLocked()
    {
        var hIn = _hWaveIn;
        _hWaveIn = IntPtr.Zero;
        if (hIn != IntPtr.Zero)
        {
            try { waveInStop(hIn); } catch { }
            try { waveInReset(hIn); } catch { }
        }
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < SlotCount; i++)
        {
            var s = _slots[i];
            if (s is null) continue;
            if (hIn != IntPtr.Zero && s.HeaderPtr != IntPtr.Zero)
            {
                try { waveInUnprepareHeader(hIn, s.HeaderPtr, hdrSize); } catch { }
            }
            if (s.HeaderPtr != IntPtr.Zero) Marshal.FreeHGlobal(s.HeaderPtr);
            if (s.DataHandle.IsAllocated) s.DataHandle.Free();
            _slots[i] = null;
        }
        if (hIn != IntPtr.Zero)
        {
            try { waveInClose(hIn); } catch { }
        }
        _readyEvent?.Dispose();
        _readyEvent = null;
        _onPacket = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(
        out IntPtr phwi, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr hwi);
}
