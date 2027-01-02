using System.Runtime.InteropServices;
using RemoteFlow.P2p;

namespace RemoteFlow.App.Services;

/// <summary>
/// 零依赖低延迟 Windows 音频播放器（纯 winmm.dll waveOut，48 kHz / 16-bit / 立体声）：
/// • 绕过 WebView2 / Chromium 自动播放静音策略限制，收到远端音频包即刻发声；
/// • 固定 8 槽 20 ms 预锁定环形缓冲区（最大抗抖动 160 ms，常规延迟 20~40 ms）；
/// • 满槽时直接丢弃新帧防延迟累积；静音切换即时 waveOutReset 清空在途队列。
/// </summary>
internal sealed class WaveOutAudioPlayer : IDisposable
{
    private const int SlotCount = 8;
    private const int BufferBytes = WinStreamAudioCodec.FrameInterleavedShorts * sizeof(short); // 3840 bytes = 20ms
    private const uint WhdrDone = 0x00000001;
    private const uint WhdrPrepared = 0x00000002;
    private const uint WaveMapper = 0xFFFFFFFF;

    private readonly object _lock = new();
    private IntPtr _hWaveOut;
    private bool _opened;
    private bool _muted;
    private bool _disposed;
    private readonly Slot[] _slots = new Slot[SlotCount];
    private int _nextSlot;

    private sealed class Slot
    {
        public readonly byte[] Data = new byte[BufferBytes];
        public GCHandle DataHandle;
        public IntPtr HeaderPtr;
    }

    public bool IsMuted
    {
        get { lock (_lock) return _muted; }
    }

    public void SetMuted(bool muted)
    {
        lock (_lock)
        {
            if (_muted == muted) return;
            _muted = muted;
            if (muted && _opened && _hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
            }
        }
    }

    /// <summary>提交一帧 20 ms 48 kHz 立体声交错 PCM（1920 shorts）到音频输出队列。</summary>
    public void EnqueuePcm(ReadOnlySpan<short> interleavedPcm)
    {
        if (interleavedPcm.Length < WinStreamAudioCodec.FrameInterleavedShorts) return;

        lock (_lock)
        {
            if (_disposed || _muted) return;
            if (!_opened && !TryOpenLocked()) return;

            // 查找空闲槽（WHDR_DONE 或尚未写入）；若全满说明播放队列积压 >160ms，丢弃本帧避免延迟越积越大。
            Slot? slot = null;
            for (int attempt = 0; attempt < SlotCount; attempt++)
            {
                var idx = (_nextSlot + attempt) % SlotCount;
                var candidate = _slots[idx];
                var hdr = Marshal.PtrToStructure<WaveHdr>(candidate.HeaderPtr);
                if ((hdr.dwFlags & WhdrPrepared) == 0 || (hdr.dwFlags & WhdrDone) != 0)
                {
                    slot = candidate;
                    _nextSlot = (idx + 1) % SlotCount;
                    break;
                }
            }
            if (slot is null) return;

            var bytes = MemoryMarshal.AsBytes(interleavedPcm.Slice(0, WinStreamAudioCodec.FrameInterleavedShorts));
            bytes.CopyTo(slot.Data);

            var waveHdr = Marshal.PtrToStructure<WaveHdr>(slot.HeaderPtr);
            if ((waveHdr.dwFlags & WhdrPrepared) == 0)
            {
                waveHdr.lpData = slot.DataHandle.AddrOfPinnedObject();
                waveHdr.dwBufferLength = BufferBytes;
                waveHdr.dwFlags = 0;
                Marshal.StructureToPtr(waveHdr, slot.HeaderPtr, fDeleteOld: false);
                if (waveOutPrepareHeader(_hWaveOut, slot.HeaderPtr, Marshal.SizeOf<WaveHdr>()) != 0)
                    return;
            }
            else
            {
                // 清除 DONE 标志前无需重复 Prepare（已处于 Prepared 状态直接 Write 零分配）
                waveHdr.dwFlags &= ~WhdrDone;
                Marshal.StructureToPtr(waveHdr, slot.HeaderPtr, fDeleteOld: false);
            }

            if (waveOutWrite(_hWaveOut, slot.HeaderPtr, Marshal.SizeOf<WaveHdr>()) != 0)
            {
                // 本机插拔耳机或默认音频设备切换导致句柄失效时自动释放，下一帧透明重开 waveOut。
                CloseLocked();
            }
        }
    }

    private void CloseLocked()
    {
        if (!_opened || _hWaveOut == IntPtr.Zero) return;
        try { waveOutReset(_hWaveOut); } catch { }
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < SlotCount; i++)
        {
            var s = _slots[i];
            if (s is null) continue;
            try { waveOutUnprepareHeader(_hWaveOut, s.HeaderPtr, hdrSize); } catch { }
            if (s.HeaderPtr != IntPtr.Zero) Marshal.FreeHGlobal(s.HeaderPtr);
            if (s.DataHandle.IsAllocated) s.DataHandle.Free();
            _slots[i] = null!;
        }
        try { waveOutClose(_hWaveOut); } catch { }
        _hWaveOut = IntPtr.Zero;
        _opened = false;
        _nextSlot = 0;
    }

    private bool TryOpenLocked()
    {
        if (_opened || _disposed) return _opened;
        var fmt = new WaveFormatEx
        {
            wFormatTag = 1, // WAVE_FORMAT_PCM
            nChannels = WinStreamAudioCodec.Channels,
            nSamplesPerSec = WinStreamAudioCodec.SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = (ushort)(WinStreamAudioCodec.Channels * 2),
            nAvgBytesPerSec = WinStreamAudioCodec.SampleRate * WinStreamAudioCodec.Channels * 2,
            cbSize = 0,
        };

        if (waveOutOpen(out _hWaveOut, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || _hWaveOut == IntPtr.Zero)
        {
            _hWaveOut = IntPtr.Zero;
            return false;
        }

        int hdrSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < SlotCount; i++)
        {
            var s = new Slot();
            s.DataHandle = GCHandle.Alloc(s.Data, GCHandleType.Pinned);
            s.HeaderPtr = Marshal.AllocHGlobal(hdrSize);
            var hdr = new WaveHdr
            {
                lpData = s.DataHandle.AddrOfPinnedObject(),
                dwBufferLength = BufferBytes,
                dwFlags = 0,
            };
            Marshal.StructureToPtr(hdr, s.HeaderPtr, fDeleteOld: false);
            _slots[i] = s;
        }

        _opened = true;
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_opened && _hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                int hdrSize = Marshal.SizeOf<WaveHdr>();
                for (int i = 0; i < SlotCount; i++)
                {
                    var s = _slots[i];
                    if (s is null) continue;
                    try { waveOutUnprepareHeader(_hWaveOut, s.HeaderPtr, hdrSize); } catch { }
                    if (s.HeaderPtr != IntPtr.Zero) Marshal.FreeHGlobal(s.HeaderPtr);
                    if (s.DataHandle.IsAllocated) s.DataHandle.Free();
                    _slots[i] = null!;
                }
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
                _opened = false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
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
        public int dwBufferLength;
        public int dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);
}
