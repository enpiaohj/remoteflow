using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>单个 Windows 显示器的物理区域元数据。</summary>
public readonly record struct WindowsMonitorInfo(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary);

/// <summary>采集到的单帧 BGRA32 桌面图像。</summary>
public readonly record struct CapturedFrame(
    byte[] BgraBuffer,
    int Width,
    int Height,
    int Stride,
    bool CursorHidden,
    bool IsDxgi);

/// <summary>
/// Windows 桌面采集器：
/// • 优先使用 <c>DXGI Desktop Duplication</c>（Direct3D 11 显存直取，60 FPS 极低 CPU，同时原生获取硬件光标隐藏状态用于游戏鼠标检测）；
/// • 当 DXGI 在 RDP 会话 / 无 WDDM 虚拟机 / UAC 安全桌面下暂不可用时，无缝自动退回高速 GDI <c>BitBlt</c> + <c>GetCursorInfo</c>，确保永不黑屏崩溃。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class DxgiScreenCapture : IDisposable
{
    private const uint D3dDriverTypeUnknown = 0;
    private const uint D3dDriverTypeHardware = 1;
    private const uint D3d11SdkVersion = 7;
    private const uint D3d11UsageStaging = 3;
    private const uint D3d11CpuAccessRead = 0x20000;
    private const uint D3d11MapRead = 1;
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);
    private const int DxgiErrorInvalidCall = unchecked((int)0x887A0001);
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint Srccopy = 0x00CC0020;
    private const uint Captureblt = 0x40000000;
    private const uint CursorShowing = 0x00000001;
    private const uint PwRenderFullContent = 0x00000002;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int GwlExStyle = -20;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x00000002;

    private static readonly Guid IidIdxgifactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidIdxgidevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidIdxgioutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidIdxgioutput5 = new("80a07424-ab52-42eb-833c-0c42fd282d98");
    private static readonly Guid IidId3d11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private byte[] _cursorShapeBuf = [];
    private ulong _lastCursorShapeHash;
    private IntPtr _lastOsCursorHandle;
    private int _consecutiveAccessLost;
    private bool _hasNoAttachedOutput;
    private long _lastDxgiActivityTickMs;
    internal RemoteCursorShape? LatestCursorShape { get; private set; }
    internal RemoteCursorPosition LatestCursorPosition { get; private set; }
    internal bool HasNewCursorShape { get; private set; }
    internal bool HasNoAttachedOutput => _hasNoAttachedOutput;
    internal long LastDxgiActivityTickMs => Volatile.Read(ref _lastDxgiActivityTickMs);
    internal RemoteCursorShape? ConsumeNewCursorShape()
    {
        if (!HasNewCursorShape) return null;
        HasNewCursorShape = false;
        return LatestCursorShape;
    }

    private readonly ILogger? _logger;
    private int _displayIndex;
    private WindowsMonitorInfo _activeMonitor;

    // DXGI / D3D11 COM 原始指针（通过 vtable 直接调用，零外部依赖）
    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IntPtr _duplication;
    private IntPtr _stagingTex;
    private IntPtr _vramSnapshotTex;
    private int _dxgiW;
    private int _dxgiH;
    private bool _dxgiAvailable;
    private bool _dxgiStalled;
    private int _consecutiveDxgiStalls;
    private bool _hasCapturedDxgiFrame;
    private bool _loggedInitialDxgiFailure;
    private DateTimeOffset _nextDxgiRetryUtc = DateTimeOffset.MinValue;

    // 复用的 GDI DIBSection 兜底缓冲与合盖/熄屏 DWM 合成离屏缓冲
    private IntPtr _gdiScreenDc;
    private IntPtr _gdiMemDc;
    private IntPtr _gdiDib;
    private IntPtr _gdiBits;
    private int _gdiW;
    private int _gdiH;
    private IntPtr _pwScratchDc;
    private IntPtr _pwScratchDib;
    private int _pwScratchW;
    private int _pwScratchH;
    private readonly List<CompositeWindowEntry> _compositeWindows = new(32);
    private readonly List<RECT> _opaqueRects = new(16);

    private byte[] _frameBuf = [];
    private bool _disposed;

    public DxgiScreenCapture(int displayIndex = 0, ILogger? logger = null)
    {
        _logger = logger;
        _displayIndex = Math.Max(0, displayIndex);
        RefreshMonitors();
        TryInitializeDxgi();
    }

    public WindowsMonitorInfo ActiveMonitor => _activeMonitor;
    public int DisplayCount { get; private set; } = 1;
    public bool UsingDxgi => _dxgiAvailable;
    internal bool IsDwmCompositeFallbackActive => _dxgiStalled;

    public static IReadOnlyList<WindowsMonitorInfo> EnumerateMonitors()
    {
        var list = new List<WindowsMonitorInfo>();
        var index = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, _, _) =>
        {
            var mi = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                list.Add(new WindowsMonitorInfo(
                    index++,
                    mi.DeviceName ?? $"DISPLAY{index}",
                    mi.Monitor.Left,
                    mi.Monitor.Top,
                    Math.Max(1, mi.Monitor.Right - mi.Monitor.Left),
                    Math.Max(1, mi.Monitor.Bottom - mi.Monitor.Top),
                    (mi.Flags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);

        if (list.Count == 0)
        {
            var w = Math.Max(640, GetSystemMetrics(0));
            var h = Math.Max(480, GetSystemMetrics(1));
            list.Add(new WindowsMonitorInfo(0, "PRIMARY", 0, 0, w, h, true));
        }

        // 主显示器排在索引 0，保持稳定顺序。
        return [.. list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Left).ThenBy(m => m.Top)
            .Select((m, i) => m with { Index = i })];
    }

    public void SwitchDisplay(int displayIndex)
    {
        var monitors = EnumerateMonitors();
        DisplayCount = monitors.Count;
        var next = Math.Clamp(displayIndex, 0, monitors.Count - 1);
        if (next == _displayIndex && _activeMonitor.Width > 0) return;

        _displayIndex = next;
        _activeMonitor = monitors[next];
        ReleaseDxgi();
        ReleaseGdi();
        TryInitializeDxgi();
    }

    /// <summary>抓取下一帧 BGRA32 桌面图像；若屏幕静止超时则返回 <see langword="null"/>（调用方可跳过本帧省码率）。</summary>
    public CapturedFrame? CaptureFrame(int timeoutMs = 16, bool forceReturnLastOnTimeout = false)
    {
        if (_disposed || _gpuFrameHeld) return null;

        if (!_dxgiAvailable && DateTimeOffset.UtcNow >= _nextDxgiRetryUtc)
        {
            TryInitializeDxgi();
        }

        if (_dxgiAvailable)
        {
            var dxgiFrame = TryCaptureDxgi(timeoutMs, forceReturnLastOnTimeout);
            if (dxgiFrame is not null)
                return dxgiFrame;
            if (_dxgiAvailable)
                return null; // 屏幕静止未变化，无需重编
        }

        return CaptureGdi();
    }

    private void RefreshMonitors()
    {
        var monitors = EnumerateMonitors();
        DisplayCount = monitors.Count;
        _displayIndex = Math.Clamp(_displayIndex, 0, monitors.Count - 1);
        _activeMonitor = monitors[_displayIndex];
    }

    private int CreateCaptureDevice(IntPtr adapter, uint flags, int[] featureLevels)
        => D3D11CreateDevice(
            adapter,
            adapter == IntPtr.Zero ? D3dDriverTypeHardware : D3dDriverTypeUnknown,
            IntPtr.Zero,
            flags,
            featureLevels,
            featureLevels.Length,
            D3d11SdkVersion,
            out _d3dDevice,
            out _,
            out _d3dContext);

    /// <summary>
    /// 跨全部 DXGI 适配器（核显 + 独显 + 虚拟屏）枚举与 <see cref="_activeMonitor"/> 精确匹配的 (adapter, output)，
    /// 彻底避免双显卡 Optimus / 虚拟屏主机上 <c>pAdapter=NULL</c> 错绑到无输出的显卡。
    /// </summary>
    private bool TryFindAdapterAndOutputForActiveMonitor(out IntPtr matchedAdapter, out IntPtr matchedOutput, out string matchedName)
    {
        matchedAdapter = IntPtr.Zero;
        matchedOutput = IntPtr.Zero;
        matchedName = string.Empty;

        var factoryGuid = IidIdxgifactory1;
        if (CreateDXGIFactory1(ref factoryGuid, out var factory) < 0 || factory == IntPtr.Zero)
            return false;

        IntPtr fallbackAdapter = IntPtr.Zero;
        IntPtr fallbackOutput = IntPtr.Zero;
        string fallbackName = string.Empty;
        try
        {
            for (uint a = 0; a < 8; a++)
            {
                // IDXGIFactory1::EnumAdapters1 (vtable slot 12)
                int hrA = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)factory)[12])(factory, a, out var adapter);
                if (hrA < 0 || adapter == IntPtr.Zero) break;

                var keepAdapter = false;
                try
                {
                    for (uint o = 0; o < 8; o++)
                    {
                        // IDXGIAdapter::EnumOutputs (vtable slot 7)
                        int hrO = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, o, out var output);
                        if (hrO < 0 || output == IntPtr.Zero) break;

                        var keepOutput = false;
                        try
                        {
                            // IDXGIOutput::GetDesc (vtable slot 7)
                            if (((delegate* unmanaged[Stdcall]<IntPtr, out DXGI_OUTPUT_DESC, int>)(*(IntPtr**)output)[7])(output, out var desc) < 0)
                                continue;

                            var name = ReadOutputDeviceName(desc);
                            var exactName = !string.IsNullOrWhiteSpace(name)
                                && string.Equals(name, _activeMonitor.DeviceName, StringComparison.OrdinalIgnoreCase);
                            var exactRect = desc.AttachedToDesktop != 0
                                && desc.DesktopCoordinates.Left == _activeMonitor.Left
                                && desc.DesktopCoordinates.Top == _activeMonitor.Top
                                && (desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left) == _activeMonitor.Width
                                && (desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top) == _activeMonitor.Height;

                            if (exactName || exactRect)
                            {
                                matchedAdapter = adapter;
                                matchedOutput = output;
                                matchedName = name;
                                keepAdapter = true;
                                keepOutput = true;
                                return true;
                            }

                            if (fallbackOutput == IntPtr.Zero && desc.AttachedToDesktop != 0 && DisplayCount <= 1)
                            {
                                fallbackAdapter = adapter;
                                fallbackOutput = output;
                                fallbackName = name;
                                keepAdapter = true;
                                keepOutput = true;
                            }
                        }
                        finally
                        {
                            if (!keepOutput) ReleaseCom(ref output);
                        }
                    }
                }
                finally
                {
                    if (!keepAdapter) ReleaseCom(ref adapter);
                }
            }

            if (fallbackAdapter != IntPtr.Zero && fallbackOutput != IntPtr.Zero)
            {
                matchedAdapter = fallbackAdapter;
                matchedOutput = fallbackOutput;
                matchedName = fallbackName;
                fallbackAdapter = IntPtr.Zero;
                fallbackOutput = IntPtr.Zero;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "跨适配器枚举 DXGI 输出失败，回退默认显卡");
            return false;
        }
        finally
        {
            ReleaseCom(ref fallbackOutput);
            ReleaseCom(ref fallbackAdapter);
            ReleaseCom(ref factory);
        }
    }

    private void TryInitializeDxgi()
    {
        ReleaseDxgi();
        // 全屏游戏切换分辨率触发 DXGI_ERROR_ACCESS_LOST 后重新初始化时，同步刷新最新显示器物理分辨率。
        RefreshMonitors();
        IntPtr matchedAdapter = IntPtr.Zero;
        IntPtr matchedOutput = IntPtr.Zero;
        IntPtr dxgiDevice = IntPtr.Zero;
        IntPtr adapter = IntPtr.Zero;
        IntPtr output = IntPtr.Zero;
        IntPtr output1 = IntPtr.Zero;
        try
        {
            var hasMatched = TryFindAdapterAndOutputForActiveMonitor(out matchedAdapter, out matchedOutput, out var matchedOutputName);
            int[] featureLevels = [0xB100, 0xB000, 0xA100]; // 11.1, 11.0, 10.1
            int hr = CreateCaptureDevice(matchedAdapter, 0x820, featureLevels); // BGRA_SUPPORT | VIDEO_SUPPORT
            if (hr < 0)
            {
                ReleaseDxgi();
                hr = CreateCaptureDevice(matchedAdapter, 0x20, featureLevels); // 保留不支持视频设备的 DXGI CPU 采集。
            }
            if ((hr < 0 || _d3dDevice == IntPtr.Zero) && matchedAdapter != IntPtr.Zero)
            {
                // 指定适配器创建失败时回退默认硬件适配器重试。
                ReleaseCom(ref matchedOutput);
                ReleaseCom(ref matchedAdapter);
                hasMatched = false;
                ReleaseDxgi();
                hr = CreateCaptureDevice(IntPtr.Zero, 0x820, featureLevels);
                if (hr < 0)
                {
                    ReleaseDxgi();
                    hr = CreateCaptureDevice(IntPtr.Zero, 0x20, featureLevels);
                }
            }
            if (hr < 0 || _d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero)
            {
                FailDxgi($"D3D11CreateDevice 0x{hr:X8}");
                return;
            }

            if (hasMatched && matchedOutput != IntPtr.Zero)
            {
                output = matchedOutput;
                matchedOutput = IntPtr.Zero;
            }
            else
            {
                // QueryInterface -> IDXGIDevice
                var qiGuid = IidIdxgidevice;
                hr = QueryInterface(_d3dDevice, ref qiGuid, out dxgiDevice);
                if (hr < 0 || dxgiDevice == IntPtr.Zero)
                {
                    FailDxgi($"QI IDXGIDevice 0x{hr:X8}");
                    return;
                }

                // IDXGIDevice::GetAdapter (vtable slot 7)
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(*(IntPtr**)dxgiDevice)[7])(dxgiDevice, out adapter);
                if (hr < 0 || adapter == IntPtr.Zero)
                {
                    FailDxgi($"GetAdapter 0x{hr:X8}");
                    return;
                }

                // 多显示器对齐：按 _activeMonitor.DeviceName 反查 adapter 上真实对应的 output 序号。
                var matchedOutputIndex = TryFindOutputIndexForActiveMonitor(adapter);
                if (matchedOutputIndex is null && EnumerateMonitors().Count > 1)
                {
                    FailDxgi("未找到与所选显示器匹配的 DXGI 输出");
                    return;
                }
                var outputIndex = matchedOutputIndex ?? _displayIndex;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, (uint)outputIndex, out output);
                if (hr < 0 || output == IntPtr.Zero)
                {
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, 0, out output);
                    if (hr < 0 || output == IntPtr.Zero)
                    {
                        if (hr == DxgiErrorNotFound)
                            _hasNoAttachedOutput = true;
                        FailDxgi($"EnumOutputs 0x{hr:X8}");
                        return;
                    }
                }
            }

            // 优先使用 DXGI 1.5 IDXGIOutput5::DuplicateOutput1（slot 26）显式请求 BGRA8：
            // 解决 10-bit/HDR/MPO/DirectX 12 无边框与全屏游戏下 DuplicateOutput 返回黑屏或 UNSUPPORTED 的顽疾；
            // 低版本系统/驱动自动回退 DXGI 1.2 IDXGIOutput1::DuplicateOutput（slot 22）。
            hr = DuplicateOutputPreferV5(output, _d3dDevice, out _duplication);
            if (hr < 0 || _duplication == IntPtr.Zero)
            {
                var out1Guid = IidIdxgioutput1;
                hr = QueryInterface(output, ref out1Guid, out output1);
                if (hr < 0 || output1 == IntPtr.Zero)
                {
                    FailDxgi($"QI IDXGIOutput1 0x{hr:X8}");
                    return;
                }
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)(*(IntPtr**)output1)[22])(output1, _d3dDevice, out _duplication);
                if (hr < 0 || _duplication == IntPtr.Zero)
                {
                    FailDxgi($"DuplicateOutput 0x{hr:X8}");
                    return;
                }
            }

            // IDXGIOutputDuplication::GetDesc (vtable slot 7)
            DXGI_OUTDUPL_DESC dupDesc = default;
            ((delegate* unmanaged[Stdcall]<IntPtr, out DXGI_OUTDUPL_DESC, void>)(*(IntPtr**)_duplication)[7])(_duplication, out dupDesc);
            _dxgiW = Math.Max(1, (int)dupDesc.ModeDescWidth);
            _dxgiH = Math.Max(1, (int)dupDesc.ModeDescHeight);

            var texDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_dxgiW,
                Height = (uint)_dxgiH,
                MipLevels = 1,
                ArraySize = 1,
                Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                SampleCount = 1,
                SampleQuality = 0,
                Usage = D3d11UsageStaging,
                BindFlags = 0,
                CPUAccessFlags = D3d11CpuAccessRead,
                MiscFlags = 0,
            };

            // ID3D11Device::CreateTexture2D (vtable slot 5)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, ref D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)(*(IntPtr**)_d3dDevice)[5])(
                _d3dDevice, ref texDesc, IntPtr.Zero, out _stagingTex);
            if (hr < 0 || _stagingTex == IntPtr.Zero)
            {
                FailDxgi($"CreateTexture2D staging 0x{hr:X8}");
                return;
            }

            // 轻量纯显存快照纹理（D3D11_USAGE_DEFAULT）：动态 60fps 期间只做显存内拷贝（0 PCIe 带宽占用），
            // 仅在画面真正静止 150ms 后才一次性 DMA 到 _stagingTex 供无损补丁回读。
            var vramDesc = texDesc;
            vramDesc.Usage = 0; // D3D11_USAGE_DEFAULT
            vramDesc.CPUAccessFlags = 0;
            ((delegate* unmanaged[Stdcall]<IntPtr, ref D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)(*(IntPtr**)_d3dDevice)[5])(
                _d3dDevice, ref vramDesc, IntPtr.Zero, out _vramSnapshotTex);

            EnsureFrameBuffer(_dxgiW * _dxgiH * 4);
            _dxgiAvailable = true;
            _hasNoAttachedOutput = false;
            Volatile.Write(ref _lastDxgiActivityTickMs, 0);
            _hasCapturedDxgiFrame = false;
            _loggedInitialDxgiFailure = false;
            _consecutiveAccessLost = 0;
            _logger?.LogInformation("WinStream DXGI Desktop Duplication 初始化成功（{W}×{H}，输出={Output}）",
                _dxgiW, _dxgiH, string.IsNullOrEmpty(matchedOutputName) ? _activeMonitor.DeviceName : matchedOutputName);
        }
        catch (Exception ex)
        {
            FailDxgi(ex.Message);
        }
        finally
        {
            ReleaseCom(ref output1);
            ReleaseCom(ref output);
            ReleaseCom(ref adapter);
            ReleaseCom(ref dxgiDevice);
            ReleaseCom(ref matchedOutput);
            ReleaseCom(ref matchedAdapter);
        }
    }

    /// <summary>供编码器 GPU 路径使用：DXGI 可用时返回 device/context（同一设备上的纹理才能被编码器引用）；GDI 回退时为 Zero。</summary>
    public IntPtr D3DDeviceForEncoder => _dxgiAvailable ? _d3dDevice : IntPtr.Zero;
    public IntPtr D3DContextForEncoder => _dxgiAvailable ? _d3dContext : IntPtr.Zero;

    private bool _gpuFrameHeld;
    private bool _hasStagingSnapshot;

    /// <summary>
    /// 静止无损补丁用：将当前持有的 GPU 桌面纹理拷贝到纯显存快照纹理（VRAM→VRAM，零 PCIe DMA 流量）。
    /// 等屏幕真正静止 150ms 后再在 <see cref="TryReadStagingSnapshot"/> 中一次性 DMA 回读，不牺牲任何清晰度且大幅降低动态期总线占用。
    /// </summary>
    public void QueueStagingSnapshot(IntPtr gpuTexture)
    {
        if (_disposed || !_dxgiAvailable || _d3dContext == IntPtr.Zero || gpuTexture == IntPtr.Zero)
            return;
        var dst = _vramSnapshotTex != IntPtr.Zero ? _vramSnapshotTex : _stagingTex;
        if (dst == IntPtr.Zero) return;
        // ID3D11DeviceContext::CopyResource (vtable slot 47)
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)(*(IntPtr**)_d3dContext)[47])(_d3dContext, dst, gpuTexture);
        _hasStagingSnapshot = true;
    }

    /// <summary>回读最近一次 <see cref="QueueStagingSnapshot"/> 的 BGRA32 桌面快照（仅在屏幕静止期调用）。</summary>
    public bool TryReadStagingSnapshot(out CapturedFrame snapshot)
    {
        snapshot = default;
        if (_disposed || _gpuFrameHeld || !_dxgiAvailable || !_hasStagingSnapshot || _d3dContext == IntPtr.Zero || _stagingTex == IntPtr.Zero)
            return false;

        if (_vramSnapshotTex != IntPtr.Zero)
        {
            // 静止瞬间仅执行一次显存 → Staging 的 PCIe DMA，随后 Map 回读无损 BGRA 像素。
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)(*(IntPtr**)_d3dContext)[47])(_d3dContext, _stagingTex, _vramSnapshotTex);
        }

        D3D11_MAPPED_SUBRESOURCE mapped = default;
        // ID3D11DeviceContext::Map (vtable slot 14)
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11_MAPPED_SUBRESOURCE, int>)(*(IntPtr**)_d3dContext)[14])(
            _d3dContext, _stagingTex, 0, D3d11MapRead, 0, out mapped);
        if (hr < 0 || mapped.DataPointer == IntPtr.Zero)
            return false;

        try
        {
            var rowBytes = _dxgiW * 4;
            EnsureFrameBuffer(rowBytes * _dxgiH);
            fixed (byte* dstBase = _frameBuf)
            {
                var srcBase = (byte*)mapped.DataPointer;
                for (int y = 0; y < _dxgiH; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (long)y * mapped.RowPitch,
                        dstBase + (long)y * rowBytes,
                        rowBytes,
                        rowBytes);
                }
            }
            snapshot = new CapturedFrame(_frameBuf, _dxgiW, _dxgiH, rowBytes, IsOsCursorHidden(), IsDxgi: true);
            return true;
        }
        finally
        {
            // ID3D11DeviceContext::Unmap (vtable slot 15)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)(*(IntPtr**)_d3dContext)[15])(_d3dContext, _stagingTex, 0);
        }
    }

    /// <summary>
    /// 直接获取一帧桌面纹理（不回读 CPU）：成功时 texture 持有引用且复制帧保持占用（必须调 <see cref="ReleaseGpuTexture"/> 配对释放）。
    /// 超时/GDI 回退/失败返回 false，调用方改走 CPU 路径 <see cref="CaptureFrame"/>。
    /// </summary>
    public bool TryAcquireGpuTexture(int timeoutMs, out IntPtr texture, out int width, out int height, out bool cursorHidden)
    {
        texture = IntPtr.Zero;
        width = 0;
        height = 0;
        cursorHidden = false;
        if (_disposed) return false;
        if (_gpuFrameHeld) return false;

        if (!_dxgiAvailable && DateTimeOffset.UtcNow >= _nextDxgiRetryUtc)
            TryInitializeDxgi();
        if (!_dxgiAvailable || _duplication == IntPtr.Zero) return false;

        var hr = AcquireDesktopFrame(timeoutMs, out var frameInfo, out var desktopRes);
        if (hr == DxgiErrorWaitTimeout) return false;
        if (hr < 0 || desktopRes == IntPtr.Zero)
        {
            // 先尝试在现有 D3D11 设备上原地重建 Desktop Duplication（最多 2 次，第二次小等 25ms 避开瞬时桌面切换），
            // 避免偶发 ACCESS_LOST 立即销毁 D3D11 设备退回慢速 GDI 并触发双次编码器重建。
            for (int retry = 0; retry < 2; retry++)
            {
                if (retry > 0) Thread.Sleep(25);
                if (TryReacquireDuplication())
                {
                    hr = AcquireDesktopFrame(timeoutMs, out frameInfo, out desktopRes);
                    if (hr == DxgiErrorWaitTimeout) return false;
                    if (hr >= 0 && desktopRes != IntPtr.Zero) break;
                }
            }
            if (hr < 0 || desktopRes == IntPtr.Zero)
            {
                FailDxgi($"AcquireNextFrame(gpu) 0x{hr:X8}");
                return false;
            }
        }

        // 无论本帧是桌面像素更新还是纯光标更新，都记录 DXGI 活跃时间戳并提取最新硬件光标（防静止桌面移动鼠标误判停滞）。
        Volatile.Write(ref _lastDxgiActivityTickMs, Environment.TickCount64);
        UpdateCursorFromDxgiFrame(frameInfo);

        // 若仅为鼠标移动/换形状（LastPresentTime == 0），无新画面纹理需要送去 NVENC 编码，释放复制帧直接返回。
        if (frameInfo.LastPresentTime == 0)
        {
            ReleaseCom(ref desktopRes);
            ReleaseDuplicationFrame();
            return false;
        }

        var texGuid = IidId3d11Texture2D;
        hr = QueryInterface(desktopRes, ref texGuid, out texture);
        ReleaseCom(ref desktopRes);
        if (hr < 0 || texture == IntPtr.Zero)
        {
            texture = IntPtr.Zero;
            ReleaseDuplicationFrame();
            return false;
        }

        _gpuFrameHeld = true;
        _dxgiStalled = false;
        _consecutiveDxgiStalls = 0;
        width = _dxgiW;
        height = _dxgiH;
        cursorHidden = (frameInfo.LastMouseUpdateTime != 0 && frameInfo.PointerVisible == 0) || IsOsCursorHidden();
        // GPU 采集没有刷新 _frameBuf；不能在 CPU 超时路径把旧/空像素当成当前桌面。
        _hasCapturedDxgiFrame = false;
        return true;
    }

    /// <summary>释放 <see cref="TryAcquireGpuTexture"/> 获取的纹理并释放复制帧（必须与获取配对调用一次）。</summary>
    public void ReleaseGpuTexture(IntPtr texture)
    {
        if (texture != IntPtr.Zero) ReleaseCom(ref texture);
        if (_gpuFrameHeld)
        {
            _gpuFrameHeld = false;
            ReleaseDuplicationFrame();
        }
    }

    private bool TryReacquireDuplication()
    {
        if (_d3dDevice == IntPtr.Zero) return false;
        ReleaseCom(ref _duplication);
        _gpuFrameHeld = false;
        _hasCapturedDxgiFrame = false;

        IntPtr dxgiDevice = IntPtr.Zero;
        IntPtr adapter = IntPtr.Zero;
        IntPtr output = IntPtr.Zero;
        IntPtr output1 = IntPtr.Zero;
        try
        {
            var qiGuid = IidIdxgidevice;
            if (QueryInterface(_d3dDevice, ref qiGuid, out dxgiDevice) < 0 || dxgiDevice == IntPtr.Zero) return false;
            if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)(*(IntPtr**)dxgiDevice)[7])(dxgiDevice, out adapter) < 0 || adapter == IntPtr.Zero) return false;
            var matchedOut = TryFindOutputIndexForActiveMonitor(adapter) ?? _displayIndex;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, (uint)matchedOut, out output) < 0 || output == IntPtr.Zero)
            {
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, 0, out output) < 0 || output == IntPtr.Zero)
                    return false;
            }
            int hr = DuplicateOutputPreferV5(output, _d3dDevice, out _duplication);
            if (hr < 0 || _duplication == IntPtr.Zero)
            {
                var out1Guid = IidIdxgioutput1;
                if (QueryInterface(output, ref out1Guid, out output1) < 0 || output1 == IntPtr.Zero) return false;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)(*(IntPtr**)output1)[22])(output1, _d3dDevice, out _duplication);
            }
            if (hr < 0 || _duplication == IntPtr.Zero) return false;

            DXGI_OUTDUPL_DESC dupDesc = default;
            ((delegate* unmanaged[Stdcall]<IntPtr, out DXGI_OUTDUPL_DESC, void>)(*(IntPtr**)_duplication)[7])(_duplication, out dupDesc);
            if ((int)dupDesc.ModeDescWidth != _dxgiW || (int)dupDesc.ModeDescHeight != _dxgiH)
            {
                // 分辨率已变化，交给完整 TryInitializeDxgi 重建纹理。
                ReleaseCom(ref _duplication);
                return false;
            }
            _logger?.LogDebug("DXGI Desktop Duplication 原地重建成功（{W}×{H}，免回退 GDI）", _dxgiW, _dxgiH);
            return true;
        }
        catch
        {
            ReleaseCom(ref _duplication);
            return false;
        }
        finally
        {
            ReleaseCom(ref output1);
            ReleaseCom(ref output);
            ReleaseCom(ref adapter);
            ReleaseCom(ref dxgiDevice);
        }
    }

    private void ReleaseDuplicationFrame()
    {
        if (_duplication == IntPtr.Zero) return;
        // IDXGIOutputDuplication::ReleaseFrame (vtable slot 14)
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)_duplication)[14])(_duplication);
        if (hr < 0)
            _logger?.LogDebug("DXGI ReleaseFrame 返回 0x{Hr:X8}", hr);
    }

    private int AcquireDesktopFrame(int timeoutMs, out DXGI_OUTDUPL_FRAME_INFO frameInfo, out IntPtr desktopRes)
    {
        frameInfo = default;
        desktopRes = IntPtr.Zero;
        // IDXGIOutputDuplication::AcquireNextFrame (vtable slot 8)
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out DXGI_OUTDUPL_FRAME_INFO, out IntPtr, int>)(*(IntPtr**)_duplication)[8])(
            _duplication, (uint)Math.Max(1, timeoutMs), out frameInfo, out desktopRes);

        if (hr == DxgiErrorInvalidCall)
        {
            // 上一帧未被释放时再次 Acquire 会返回 INVALID_CALL（实测每 20-90 秒出现一次，直接整段退回
            // 慢速 GDI 3 秒）。先补一次 ReleaseFrame（slot 14）再重试一次获取，通常可原地恢复。
            ReleaseDuplicationFrame();
            if (desktopRes != IntPtr.Zero) { ReleaseCom(ref desktopRes); desktopRes = IntPtr.Zero; }
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out DXGI_OUTDUPL_FRAME_INFO, out IntPtr, int>)(*(IntPtr**)_duplication)[8])(
                _duplication, (uint)Math.Max(1, timeoutMs), out frameInfo, out desktopRes);
            _logger?.LogDebug("DXGI INVALID_CALL 后释放并重试获取：hr=0x{Hr:X8}", hr);
        }

        return hr;
    }

    private CapturedFrame? TryCaptureDxgi(int timeoutMs, bool forceReturnLastOnTimeout)
    {
        int hr = AcquireDesktopFrame(timeoutMs, out var frameInfo, out var desktopRes);

        if (hr == DxgiErrorWaitTimeout)
        {
            if (forceReturnLastOnTimeout)
            {
                if (_hasCapturedDxgiFrame && _frameBuf.Length >= _dxgiW * _dxgiH * 4)
                {
                    return new CapturedFrame(_frameBuf, _dxgiW, _dxgiH, _dxgiW * 4, IsOsCursorHidden(), IsDxgi: true);
                }
                // 首次连上时如果桌面完全静止，DXGI 尚未产出首帧：立刻用 GDI 抓取一帧真实桌面，避免首帧黑屏等待。
                return CaptureGdi();
            }
            return null;
        }

        if (hr == DxgiErrorAccessLost || hr < 0)
        {
            FailDxgi($"AcquireNextFrame 0x{hr:X8}");
            return null;
        }

        IntPtr srcTex = IntPtr.Zero;
        try
        {
            UpdateCursorFromDxgiFrame(frameInfo);
            if (frameInfo.LastPresentTime == 0)
            {
                if (forceReturnLastOnTimeout && _hasCapturedDxgiFrame && _frameBuf.Length >= _dxgiW * _dxgiH * 4)
                    return new CapturedFrame(_frameBuf, _dxgiW, _dxgiH, _dxgiW * 4, !LatestCursorPosition.Visible, IsDxgi: true);
                return null;
            }
            var texGuid = IidId3d11Texture2D;
            hr = QueryInterface(desktopRes, ref texGuid, out srcTex);
            if (hr < 0 || srcTex == IntPtr.Zero) return null;

            // ID3D11DeviceContext::CopyResource (vtable slot 47)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)(*(IntPtr**)_d3dContext)[47])(_d3dContext, _stagingTex, srcTex);

            // ID3D11DeviceContext::Map (vtable slot 14)
            D3D11_MAPPED_SUBRESOURCE mapped = default;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11_MAPPED_SUBRESOURCE, int>)(*(IntPtr**)_d3dContext)[14])(
                _d3dContext, _stagingTex, 0, D3d11MapRead, 0, out mapped);
            if (hr < 0 || mapped.DataPointer == IntPtr.Zero) return null;

            try
            {
                var rowBytes = _dxgiW * 4;
                EnsureFrameBuffer(rowBytes * _dxgiH);
                fixed (byte* dstBase = _frameBuf)
                {
                    var srcBase = (byte*)mapped.DataPointer;
                    for (int y = 0; y < _dxgiH; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * mapped.RowPitch,
                            dstBase + (long)y * rowBytes,
                            rowBytes,
                            rowBytes);
                    }
                }
            }
            finally
            {
                // ID3D11DeviceContext::Unmap (vtable slot 15)
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)(*(IntPtr**)_d3dContext)[15])(_d3dContext, _stagingTex, 0);
            }

            var cursorHidden = (frameInfo.LastMouseUpdateTime != 0 && frameInfo.PointerVisible == 0) || IsOsCursorHidden();
            _hasCapturedDxgiFrame = true;
            _dxgiStalled = false;
            _consecutiveDxgiStalls = 0;
            return new CapturedFrame(_frameBuf, _dxgiW, _dxgiH, _dxgiW * 4, cursorHidden, IsDxgi: true);
        }
        finally
        {
            ReleaseCom(ref srcTex);
            ReleaseCom(ref desktopRes);
            // IDXGIOutputDuplication::ReleaseFrame (vtable slot 14)
            if (_duplication != IntPtr.Zero)
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)_duplication)[14])(_duplication);
            }
        }
    }

    private CapturedFrame? CaptureGdi()
    {
        var mon = _activeMonitor;
        // 若单显示器/主屏场景下 EnumDisplayMonitors 受 DPI 虚拟化影响返回了偏小的逻辑尺寸，用真实物理像素兜底防裁切任务栏。
        var targetW = mon.Width;
        var targetH = mon.Height;
        if (_gdiScreenDc == IntPtr.Zero)
        {
            _gdiScreenDc = GetDC(IntPtr.Zero);
        }
        if (DisplayCount <= 1 && mon.Left == 0 && mon.Top == 0 && _gdiScreenDc != IntPtr.Zero)
        {
            var physW = GetDeviceCaps(_gdiScreenDc, 118 /* DESKTOPHORZRES */);
            var physH = GetDeviceCaps(_gdiScreenDc, 117 /* DESKTOPVERTRES */);
            if (physW > targetW && physH > targetH)
            {
                targetW = physW;
                targetH = physH;
            }
        }

        if (_gdiDib == IntPtr.Zero || _gdiW != targetW || _gdiH != targetH)
        {
            ReleaseGdi();
            _gdiScreenDc = GetDC(IntPtr.Zero);
            _gdiMemDc = CreateCompatibleDC(_gdiScreenDc);
            var bmi = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = targetW,
                Height = -targetH, // top-down BGRA32
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            };
            _gdiDib = CreateDIBSection(_gdiMemDc, ref bmi, 0, out _gdiBits, IntPtr.Zero, 0);
            if (_gdiDib == IntPtr.Zero || _gdiBits == IntPtr.Zero)
            {
                ReleaseGdi();
                return null;
            }
            SelectObject(_gdiMemDc, _gdiDib);
            _gdiW = targetW;
            _gdiH = targetH;
        }

        if (!BitBlt(_gdiMemDc, 0, 0, _gdiW, _gdiH, _gdiScreenDc, mon.Left, mon.Top, Srccopy | Captureblt))
        {
            // 锁屏/切换桌面/断开 RDP 后原桌面 DC 可能失效：立刻释放，解锁或重连后自动重新 GetDC 恢复采集。
            ReleaseGdi();
            return null;
        }

        // 合盖笔记本 / 物理屏熄屏导致 DXGI 0 帧停滞时，Windows 11 DWM 暂停了对该输出的 VSync 合成，
        // 导致 GDI BitBlt(GetDC(0)) 只能抓到 GDI/WPF 窗口，DirectComposition 的壁纸、Win11 XAML 任务栏、
        // Chrome/Electron 等窗口全部变成纯灰背景或空白模糊条。此时按 Z 序通过 PrintWindow(PW_RENDERFULLCONTENT)
        // 主动驱动 DWM 离屏合成全部可见窗口，无需任何虚拟显示器驱动即可完整呈现壁纸、任务栏与所有现代应用！
        if (_dxgiStalled)
        {
            CompositeDwmWindowsOntoGdi(mon.Left, mon.Top, _gdiW, _gdiH);
        }

        var totalBytes = _gdiW * _gdiH * 4;
        EnsureFrameBuffer(totalBytes);
        Marshal.Copy(_gdiBits, _frameBuf, 0, totalBytes);
        RefreshCursorFromOs(forceShape: LatestCursorShape is null);
        return new CapturedFrame(_frameBuf, _gdiW, _gdiH, _gdiW * 4, !LatestCursorPosition.Visible, IsDxgi: false);
    }

    /// <summary>
    /// 通过 Win32 <c>GetCursorInfo + GetIconInfo</c> 补充同步当前光标位置与形状（用于初始进入游戏鼠标模式、
    /// 游戏未切换指针形状或 GDI 兜底期间，确保客户端始终拿到真实游戏/系统指针图像与实时坐标）。
    /// </summary>
    internal void RefreshCursorFromOs(bool forceShape = false)
    {
        var mon = _activeMonitor;
        var w = _dxgiAvailable && _dxgiW > 0 ? _dxgiW : Math.Max(1, _gdiW > 0 ? _gdiW : mon.Width);
        var h = _dxgiAvailable && _dxgiH > 0 ? _dxgiH : Math.Max(1, _gdiH > 0 ? _gdiH : mon.Height);

        var ci = new CURSORINFO { Size = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) return;

        bool visible = (ci.Flags & CursorShowing) != 0;
        if (visible)
        {
            var nx = Math.Clamp((ci.ScreenPos.X - mon.Left) / (double)w, 0.0, 1.0);
            var ny = Math.Clamp((ci.ScreenPos.Y - mon.Top) / (double)h, 0.0, 1.0);
            LatestCursorPosition = new RemoteCursorPosition(nx, ny, true);
        }
        else
        {
            LatestCursorPosition = LatestCursorPosition with { Visible = false };
            return;
        }

        if (!forceShape && LatestCursorShape is not null && ci.Cursor == _lastOsCursorHandle)
            return;

        if (DxgiCursorEncoder.TryCaptureOsCursor(out var shape, out var handle, out _, out _, out _))
        {
            _lastOsCursorHandle = handle;
            if (shape.Hash != _lastCursorShapeHash || LatestCursorShape is null)
            {
                _lastCursorShapeHash = shape.Hash;
                LatestCursorShape = shape;
                HasNewCursorShape = true;
            }
        }
    }

    /// <summary>单测入口：直接验证合盖/熄屏 DWM 窗口合成路径（含任务栏与壁纸）。</summary>
    internal CapturedFrame? CaptureDwmCompositeFrameForTests()
    {
        var prev = _dxgiStalled;
        _dxgiStalled = true;
        try { return CaptureGdi(); }
        finally { _dxgiStalled = prev; }
    }

    private void CompositeDwmWindowsOntoGdi(int monLeft, int monTop, int monW, int monH)
    {
        var monRight = monLeft + monW;
        var monBottom = monTop + monH;
        _compositeWindows.Clear();
        _opaqueRects.Clear();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
            if (DwmGetWindowAttributeInt(hWnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var ex = (uint)GetWindowLongW(hWnd, GwlExStyle);
            // 跳过不可见/透明穿透的辅助层窗口（如事件代理 22x22、全屏透明覆盖层）。
            if ((ex & (WsExLayered | WsExTransparent)) == (WsExLayered | WsExTransparent))
                return true;
            if ((ex & WsExLayered) != 0
                && GetLayeredWindowAttributes(hWnd, out uint _, out var alpha, out var lFlags)
                && (lFlags & LwaAlpha) != 0 && alpha == 0)
                return true;

            if (!GetWindowRect(hWnd, out var wr)) return true;
            var ww = wr.Right - wr.Left;
            var wh = wr.Bottom - wr.Top;
            if (ww <= 1 || wh <= 1) return true;

            var er = wr;
            if (DwmGetWindowAttributeRect(hWnd, DwmwaExtendedFrameBounds, out var ext, Marshal.SizeOf<RECT>()) == 0
                && ext.Right > ext.Left && ext.Bottom > ext.Top)
            {
                er = ext;
            }

            // 裁剪到当前显示器矩形。
            var cl = new RECT
            {
                Left = Math.Max(monLeft, er.Left),
                Top = Math.Max(monTop, er.Top),
                Right = Math.Min(monRight, er.Right),
                Bottom = Math.Min(monBottom, er.Bottom),
            };
            if (cl.Right <= cl.Left || cl.Bottom <= cl.Top) return true;

            // 遮挡剔除：已被上方非透明大窗口完全遮住的底层窗口直接跳过，保证 15~25 FPS 流畅度。
            if (IsRectCoveredByAny(cl, _opaqueRects)) return true;

            _compositeWindows.Add(new CompositeWindowEntry(hWnd, wr, cl));

            if ((ex & WsExLayered) == 0 && (cl.Right - cl.Left) >= 160 && (cl.Bottom - cl.Top) >= 160)
            {
                _opaqueRects.Add(cl);
            }
            return true;
        }, IntPtr.Zero);

        if (_compositeWindows.Count == 0) return;

        // 按实际最大窗口尺寸按需分配/复用离屏缓冲，避免每帧 CreateDIBSection。
        var needW = monW + 64;
        var needH = monH + 64;
        for (int i = 0; i < _compositeWindows.Count; i++)
        {
            var r = _compositeWindows[i].WindowRect;
            needW = Math.Max(needW, Math.Min(r.Right - r.Left, monW * 2));
            needH = Math.Max(needH, Math.Min(r.Bottom - r.Top, monH * 2));
        }

        if (_pwScratchDib == IntPtr.Zero || _pwScratchW < needW || _pwScratchH < needH)
        {
            ReleasePrintWindowScratch();
            _pwScratchDc = CreateCompatibleDC(_gdiScreenDc);
            var bmi = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = needW,
                Height = -needH,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            _pwScratchDib = CreateDIBSection(_pwScratchDc, ref bmi, 0, out _, IntPtr.Zero, 0);
            if (_pwScratchDib == IntPtr.Zero)
            {
                ReleasePrintWindowScratch();
                return;
            }
            SelectObject(_pwScratchDc, _pwScratchDib);
            _pwScratchW = needW;
            _pwScratchH = needH;
        }

        // 自底向上按操作系统真实 Z 序合成（壁纸/桌面图标 -> 应用窗口 -> 任务栏 -> 置顶弹窗/菜单）。
        for (int i = _compositeWindows.Count - 1; i >= 0; i--)
        {
            var item = _compositeWindows[i];
            var ww = item.WindowRect.Right - item.WindowRect.Left;
            var wh = item.WindowRect.Bottom - item.WindowRect.Top;
            var dstX = item.ClampedRect.Left - monLeft;
            var dstY = item.ClampedRect.Top - monTop;
            var copyW = item.ClampedRect.Right - item.ClampedRect.Left;
            var copyH = item.ClampedRect.Bottom - item.ClampedRect.Top;

            if (ww <= _pwScratchW && wh <= _pwScratchH && PrintWindow(item.Hwnd, _pwScratchDc, PwRenderFullContent))
            {
                var srcX = Math.Max(0, item.ClampedRect.Left - item.WindowRect.Left);
                var srcY = Math.Max(0, item.ClampedRect.Top - item.WindowRect.Top);
                var safeW = Math.Min(copyW, _pwScratchW - srcX);
                var safeH = Math.Min(copyH, _pwScratchH - srcY);
                if (safeW > 0 && safeH > 0)
                {
                    BitBlt(_gdiMemDc, dstX, dstY, safeW, safeH, _pwScratchDc, srcX, srcY, Srccopy);
                }
            }
            else
            {
                // 若个别特权窗口拒绝 PrintWindow（如非管理员进程面对管理员窗口），按 Z 序从屏幕 DC 回填该窗口区域。
                BitBlt(_gdiMemDc, dstX, dstY, copyW, copyH, _gdiScreenDc, item.ClampedRect.Left, item.ClampedRect.Top, Srccopy | Captureblt);
            }
        }
    }

    internal static bool IsRectCoveredByAny(RECT target, List<RECT> opaques)
    {
        for (int i = 0; i < opaques.Count; i++)
        {
            var o = opaques[i];
            if (o.Left <= target.Left && o.Top <= target.Top && o.Right >= target.Right && o.Bottom >= target.Bottom)
                return true;
        }
        return false;
    }

    private static bool IsOsCursorHidden()
    {
        var info = new CURSORINFO { Size = Marshal.SizeOf<CURSORINFO>() };
        return GetCursorInfo(ref info) && (info.Flags & CursorShowing) == 0;
    }

    private void EnsureFrameBuffer(int bytes)
    {
        if (_frameBuf.Length < bytes)
            _frameBuf = new byte[bytes];
    }

    /// <summary>
    /// 当 DXGI DuplicateOutput 虽初始化成功但因合盖/熄屏/双显卡路由导致长时间 0 帧输出时，
    /// 主动降级到 DWM 窗口合成 GDI 采集（兼容合盖/熄屏下的 Win11 任务栏与壁纸），并按指数退避冷却后再试恢复 DXGI。
    /// </summary>
    public void MarkDxgiStalled(string reason, int retryCooldownSeconds = 20)
    {
        if (!_dxgiAvailable) return;
        _dxgiStalled = true;
        _consecutiveDxgiStalls++;
        var cooldown = Math.Clamp(retryCooldownSeconds * (1 << Math.Min(2, _consecutiveDxgiStalls - 1)), 15, 120);
        _logger?.LogWarning("DXGI Desktop Duplication 停滞（{Reason}，连续第 {Count} 次），切换为 DWM 窗口合成采集（含壁纸与任务栏），{Sec} 秒后再尝试恢复 DXGI",
            reason, _consecutiveDxgiStalls, cooldown);
        _dxgiAvailable = false;
        _hasCapturedDxgiFrame = false;
        _nextDxgiRetryUtc = DateTimeOffset.UtcNow.AddSeconds(cooldown);
        ReleaseDxgi();
    }

    /// <summary>
    /// 虚拟显示器上线或拓扑切换后调用：立即清除 DXGI 停滞冷却并重建采集器，秒级切回 60fps 零拷贝 GPU 采集。
    /// 若存在多个屏幕且 <paramref name="preferVirtualDisplay"/> 为 true，优先锁定新启用的 MttVDD 虚拟显示器。
    /// </summary>
    public void ResetDxgiRetryNow(bool preferVirtualDisplay = false)
    {
        _dxgiStalled = false;
        _hasNoAttachedOutput = false;
        _consecutiveDxgiStalls = 0;
        _nextDxgiRetryUtc = DateTimeOffset.MinValue;
        ReleaseDxgi();
        ReleaseGdi();
        RefreshMonitors();
        if (preferVirtualDisplay && WinStreamVirtualDisplayManager.TryFindActiveVirtualDisplayDevice(out var virtDevName))
        {
            var monitors = EnumerateMonitors();
            for (int i = 0; i < monitors.Count; i++)
            {
                if (string.Equals(monitors[i].DeviceName, virtDevName, StringComparison.OrdinalIgnoreCase))
                {
                    _displayIndex = i;
                    _activeMonitor = monitors[i];
                    break;
                }
            }
        }
        TryInitializeDxgi();
    }

    private static int DuplicateOutputPreferV5(IntPtr output, IntPtr d3dDevice, out IntPtr duplication)
    {
        duplication = IntPtr.Zero;
        IntPtr output5 = IntPtr.Zero;
        try
        {
            var out5Guid = IidIdxgioutput5;
            if (QueryInterface(output, ref out5Guid, out output5) < 0 || output5 == IntPtr.Zero)
                return -1;
            // DXGI_FORMAT_B8G8R8A8_UNORM = 87; slot 26 = IDXGIOutput5::DuplicateOutput1
            uint* formats = stackalloc uint[1] { 87 };
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint*, out IntPtr, int>)(*(IntPtr**)output5)[26])(
                output5, d3dDevice, 0, 1, formats, out duplication);
        }
        catch
        {
            duplication = IntPtr.Zero;
            return -1;
        }
        finally
        {
            ReleaseCom(ref output5);
        }
    }

    private void UpdateCursorFromDxgiFrame(in DXGI_OUTDUPL_FRAME_INFO frameInfo)
    {
        if (frameInfo.LastMouseUpdateTime == 0 || _duplication == IntPtr.Zero) return;

        bool visible = frameInfo.PointerVisible != 0;
        if (_dxgiW > 0 && _dxgiH > 0)
        {
            double nx = Math.Clamp(frameInfo.PointerPosX / (double)_dxgiW, 0.0, 1.0);
            double ny = Math.Clamp(frameInfo.PointerPosY / (double)_dxgiH, 0.0, 1.0);
            LatestCursorPosition = new RemoteCursorPosition(nx, ny, visible);
        }

        if (frameInfo.PointerShapeBufferSize > 0 && frameInfo.PointerShapeBufferSize <= 512 * 1024)
        {
            int bufLen = (int)frameInfo.PointerShapeBufferSize;
            if (_cursorShapeBuf.Length < bufLen)
                _cursorShapeBuf = new byte[bufLen];

            fixed (byte* pBuf = _cursorShapeBuf)
            {
                // IDXGIOutputDuplication::GetFramePointerShape (vtable slot 11)
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, out uint, out DXGI_OUTDUPL_POINTER_SHAPE_INFO, int>)(*(IntPtr**)_duplication)[11])(
                    _duplication, (uint)bufLen, (IntPtr)pBuf, out uint needed, out var shapeInfo);
                if (hr >= 0 && needed > 0 && needed <= (uint)_cursorShapeBuf.Length)
                {
                    var rawSpan = new ReadOnlySpan<byte>(pBuf, (int)needed);
                    ulong hash = DxgiCursorEncoder.ComputeHash(
                        shapeInfo.Type, (int)shapeInfo.Width, (int)shapeInfo.Height,
                        shapeInfo.HotSpotX, shapeInfo.HotSpotY, rawSpan);
                    if (hash != _lastCursorShapeHash
                        && DxgiCursorEncoder.TryConvertToRgba(
                            shapeInfo.Type, (int)shapeInfo.Width, (int)shapeInfo.Height, (int)shapeInfo.Pitch,
                            rawSpan, out var rgba, out int cw, out int ch))
                    {
                        var png = DxgiCursorEncoder.EncodeRgbaPng(rgba, cw, ch);
                        if (png.Length is > 32 and <= 32 * 1024)
                        {
                            _lastCursorShapeHash = hash;
                            int hx = Math.Clamp(shapeInfo.HotSpotX, 0, Math.Max(0, cw - 1));
                            int hy = Math.Clamp(shapeInfo.HotSpotY, 0, Math.Max(0, ch - 1));
                            LatestCursorShape = new RemoteCursorShape(Convert.ToBase64String(png), cw, ch, hx, hy, hash);
                            HasNewCursorShape = true;
                        }
                    }
                }
            }
        }
    }

    private void FailDxgi(string reason)
    {
        if (_dxgiAvailable || !_loggedInitialDxgiFailure)
        {
            _loggedInitialDxgiFailure = true;
            _logger?.LogInformation("DXGI Desktop Duplication 暂不可用（{Reason}），自动退回 GDI BitBlt 采集", reason);
        }
        _dxgiAvailable = false;
        _hasCapturedDxgiFrame = false;
        _consecutiveAccessLost++;
        // 全屏游戏切换分辨率触发 ACCESS_LOST 时快速重试（250ms），避免长时间卡在黑屏 GDI。
        var retryMs = _consecutiveAccessLost <= 3 ? 250 : 900;
        _nextDxgiRetryUtc = DateTimeOffset.UtcNow.AddMilliseconds(retryMs);
        ReleaseDxgi();
    }

    private void ReleaseDxgi()
    {
        _gpuFrameHeld = false;
        _hasStagingSnapshot = false;
        ReleaseCom(ref _vramSnapshotTex);
        ReleaseCom(ref _stagingTex);
        ReleaseCom(ref _duplication);
        ReleaseCom(ref _d3dContext);
        ReleaseCom(ref _d3dDevice);
    }

    private void ReleaseGdi()
    {
        ReleasePrintWindowScratch();
        if (_gdiDib != IntPtr.Zero) { DeleteObject(_gdiDib); _gdiDib = IntPtr.Zero; }
        if (_gdiMemDc != IntPtr.Zero) { DeleteDC(_gdiMemDc); _gdiMemDc = IntPtr.Zero; }
        if (_gdiScreenDc != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, _gdiScreenDc); _gdiScreenDc = IntPtr.Zero; }
        _gdiBits = IntPtr.Zero;
        _gdiW = 0;
        _gdiH = 0;
    }

    private void ReleasePrintWindowScratch()
    {
        if (_pwScratchDib != IntPtr.Zero) { DeleteObject(_pwScratchDib); _pwScratchDib = IntPtr.Zero; }
        if (_pwScratchDc != IntPtr.Zero) { DeleteDC(_pwScratchDc); _pwScratchDc = IntPtr.Zero; }
        _pwScratchW = 0;
        _pwScratchH = 0;
    }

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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDxgi();
        ReleaseGdi();
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
        [In] int[] pFeatureLevels, int featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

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

    private readonly record struct CompositeWindowEntry(IntPtr Hwnd, RECT WindowRect, RECT ClampedRect);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    // 原生布局（x64，96 字节）：WCHAR DeviceName[32] + RECT(16) + BOOL(4) + Rotation(4) + HMONITOR(8)。
    // 显式指定 CharSet.Unicode：在 C# 结构体布局中，未指定 CharSet 时默认 Ansi，会让 fixed char 的内存读写仅按单字节解释。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    /// <summary>布局自检（测试用）：x64 下原生结构体大小应为 96 字节。</summary>
    internal static int OutputDescNativeSizeForTests() => Marshal.SizeOf<DXGI_OUTPUT_DESC>();

    /// <summary>布局自检（测试用）：禁止包含托管引用（函数指针调用不走封送）。</summary>
    internal static bool OutputDescHasNoManagedReferencesForTests() => RuntimeHelpers.IsReferenceOrContainsReferences<DXGI_OUTPUT_DESC>();

    private static unsafe string ReadOutputDeviceName(DXGI_OUTPUT_DESC desc)
    {
        char* p = desc.DeviceName;
        var len = 0;
        while (len < 32 && p[len] != '\0') len++;
        return len == 0 ? string.Empty : new string(p, 0, len);
    }

    /// <summary>
    /// 按 <see cref="_activeMonitor"/>.DeviceName 在 adapter 的全部 DXGI output 上反查真实 output 序号
    /// （IDXGIOutput::GetDesc，vtable slot 7）。未匹配返回 null（调用方退回列表序号 / 0）。
    /// </summary>
    private int? TryFindOutputIndexForActiveMonitor(IntPtr adapter)
    {
        try
        {
            for (uint i = 0; i < 8; i++)
            {
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adapter)[7])(adapter, i, out var output);
                if (hr < 0 || output == IntPtr.Zero) break;
                try
                {
                    // IDXGIOutput::GetDesc (vtable slot 7)
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, out DXGI_OUTPUT_DESC, int>)(*(IntPtr**)output)[7])(output, out var desc);
                    if (hr < 0) continue;
                    var name = ReadOutputDeviceName(desc);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (string.Equals(name, _activeMonitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                        return (int)i;
                }
                finally
                {
                    ReleaseCom(ref output);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "按 DeviceName 反查 DXGI output 失败（退回默认映射）");
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int Size;
        public uint Flags;
        public IntPtr Cursor;
        public POINT ScreenPos;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr DataPointer;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_DESC
    {
        public uint ModeDescWidth;
        public uint ModeDescHeight;
        public uint RefreshNum;
        public uint RefreshDen;
        public uint Format;
        public uint ScanlineOrdering;
        public uint Scaling;
        public uint Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_SHAPE_INFO
    {
        public uint Type;
        public uint Width;
        public uint Height;
        public uint Pitch;
        public int HotSpotX;
        public int HotSpotY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerPosX;
        public int PointerPosY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }
}
