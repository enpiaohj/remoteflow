using System.Text.Json;
using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 侧 Mac 高速画面（MacStream）会话视图 —— 完整对齐 Windows 版 <c>MacStreamSessionView</c>：
/// <list type="bullet">
///   <item>经 <see cref="StreamWebViewHost"/>（<c>http://127.0.0.1</c> 安全上下文 + WebCodecs VideoToolbox H.264/HEVC 硬解 + WebGL2）满幅铺满渲染，不单独占用顶部控制行；</item>
///   <item>支持 HEVC 能力上报、分辨率动态同步、远端 TCC 权限引导横幅、8 秒首帧看门狗、光标形状同步与双向剪贴板；</item>
///   <item>通过 <see cref="IFastStreamSessionController"/> 将实时遥测与画质/缩放/刷新/切屏/标准 VNC 回退内嵌到统一标题栏右侧。</item>
/// </list>
/// </summary>
public sealed class MacStreamSessionView : NSView, IFastStreamSessionController
{
    private static readonly bool IsIntelMac =
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
    private readonly MacStreamSession _session;
    private readonly ILogger? _logger;
    private readonly StreamWebViewHost _host = new();
    private readonly NSView _permBanner;
    private readonly NSTextField _permLabel;
    private readonly SessionStatusOverlay _statusOverlay;
    private readonly NSView _toastPill;
    private readonly NSTextField _toastLabel;

    private readonly StreamClipboardSyncTracker _clipboardSync = new();
    private CancellationTokenSource? _clipboardRead;
    private bool _pendingPaste;
    private long _retryClipboardAfter;
    private readonly SemaphoreSlim _clipFileSendGate = new(1, 1);
    private CancellationTokenSource? _clipFileSendCts;
    private NSTimer? _clipboardTimer;
    private NSTimer? _firstFrameTimer;
    private NSTimer? _resizeTimer;
    private NSTimer? _toastTimer;
    private bool _playerReady;
    private bool _playerStarted;
    private bool _firstFrameSeen;
    private bool _fitMode = true;
    private volatile bool _detached;
    private int _lastReportedW;
    private int _lastReportedH;
    private int _lastReportedScalePct;
    private string _resolutionPreset = string.Empty;
    private int _displayScalePercent;
    private int _resolvedAutoScalePercent;
    private int _decodedFps;
    private int _decoderInfoSamples;
    private double _decodeMs;
    private string _rendererName = "WebGL2";
    private string _linkBadgeText = "连接中…";
    private string _fullTelemetry = "正在建立 Mac 高速画面连接…";
    private DateTime? _connectedSinceUtc;
    private DateTime _lastTelemetryAt = DateTime.Now;
    private int _lastRttMs = -1;
    private int _jitterMs;
    private double _lastEncodeMs;
    private int _lastWidth;
    private int _lastHeight;
    private int _lastFps;
    private int _lastBitrateKbps;
    private int _lastDroppedFrames;

    public event EventHandler? ReconnectRequested;
    public event EventHandler? FallbackStandardVncRequested;
    public event EventHandler? FullScreenRequested;
    public event Action<string>? HudTextUpdated;
    public event Action? SessionChromeUpdated;

    public bool IsConnected => _session.State == ConnectionState.Connected;
    public bool IsFailed => _session.State is ConnectionState.Failed or ConnectionState.Disconnected;
    public string LinkBadgeText => _linkBadgeText;
    public string FullTelemetryText => _fullTelemetry;
    public int QualityIndex => (int)_session.CurrentQuality;
    public string[] QualityLabels { get; } = ["流畅优先", "高清均衡（推荐）", "超清原画"];
    public string CurrentQualityBadgeLabel
    {
        get
        {
            var fps = _session.NegotiatedMaxFps > 0
                ? _session.NegotiatedMaxFps
                : (_session.TargetFps > 0 ? _session.TargetFps : (_session.CurrentQuality == MacStreamQuality.Smooth ? 30 : 60));
            var name = _session.CurrentQuality switch
            {
                MacStreamQuality.Smooth => "流畅",
                MacStreamQuality.Balanced => "均衡",
                _ => "超清",
            };
            return $"{name} · {fps}Hz";
        }
    }
    public bool IsFitMode => _fitMode;
    public bool IsAdaptResolution => _session.AdaptResolution;
    public string ResolutionPreset => _resolutionPreset;
    public int DisplayScalePercent => _displayScalePercent;
    public int ResolvedAutoDisplayScalePercent => _resolvedAutoScalePercent;
    public event Action<bool>? AdaptResolutionToggled;
    public event Action<string>? ResolutionPresetChanged;
    public event Action<int>? DisplayScalePercentChanged;
    public bool HasMultipleDisplays => _session.DisplayCount > 1;
    public bool SupportsCtrlAltDel => false;
    public string FallbackStandardLabel => "标准 VNC";

    public FastStreamQualitySnapshot GetQualitySnapshot()
    {
        var rtt = _lastRttMs;
        var (grade, level) = !IsConnected
            ? (IsFailed ? ("已断开", 3) : ("连接中", 2))
            : rtt < 0 ? ("已连接", 0)
            : rtt <= 40 ? ("优秀", 0)
            : rtt <= 80 ? ("良好", 1)
            : rtt <= 140 ? ("一般", 2)
            : ("较差", 3);

        var p2pId = _session.Profile.Network.P2pTargetDeviceId;
        var hasCode = p2pId is { } targetGuid && targetGuid != Guid.Empty;
        var devCodeLabel = hasCode ? "设备识别码" : "目标地址";
        var devCodeVal = hasCode
            ? RemoteFlow.Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(p2pId!.Value)
            : $"{_session.Profile.Host}:{_session.Profile.Port}";
        var ep = _session.TransportEndpoint;
        var route = string.IsNullOrWhiteSpace(ep) ? _session.TransportMode : $"{_session.TransportMode}（{ep}）";
        var codec = _session.ActiveCodec.ToUpperInvariant();
        var w = _lastWidth > 0 ? _lastWidth : (_session.PixelWidth > 0 ? _session.PixelWidth : _session.RemoteWidth);
        var h = _lastHeight > 0 ? _lastHeight : (_session.PixelHeight > 0 ? _session.PixelHeight : _session.RemoteHeight);
        var fps = _decodedFps > 0 ? _decodedFps : _lastFps;
        var breakdown = $"编 {_lastEncodeMs:0.0}ms · 解 {_decodeMs:0.0}ms · 网 {(rtt >= 0 ? $"{rtt}ms" : "--")}";
        var mbps = _lastBitrateKbps / 1000.0;
        var agentVer = !string.IsNullOrWhiteSpace(_session.AgentBuild)
            ? (_session.AgentBuild.StartsWith('v') ? _session.AgentBuild : $"v{_session.AgentBuild}")
            : (!string.IsNullOrWhiteSpace(_session.AgentVersion) ? _session.AgentVersion : "--");
        var isTunnel = ((IRemoteSession)_session).Kind == SessionKind.MacStreamTunnel;
        var proto = isTunnel ? "SSH 隧道高速直连" : "点对点高速直连";
        var encSummary = isTunnel
            ? $"SSH 加密隧道高速画面（{_session.Profile.Host}）"
            : $"端到端加密 {_session.TransportMode} 点对点直连" + (string.IsNullOrWhiteSpace(ep) ? string.Empty : $"（{ep}）");

        return new FastStreamQualitySnapshot(
            SessionTitle: _session.Profile.Name,
            StateText: IsConnected ? "已连接" : (IsFailed ? "已断开" : "连接中"),
            IsConnected: IsConnected,
            IsFailed: IsFailed,
            QualityGrade: grade,
            QualityLevel: level,
            RttMs: rtt,
            JitterMs: _jitterMs,
            LossPercent: 0,
            ConnectedSinceUtc: _connectedSinceUtc,
            ReconnectCount: 0,
            ProtocolDisplay: proto,
            DeviceCodeLabel: devCodeLabel,
            DeviceCodeValue: devCodeVal,
            RouteDisplay: route,
            TransportMode: _session.TransportMode,
            CodecPipelineDisplay: $"{codec} 硬解 · {_rendererName}",
            ResolutionFpsDisplay: IsConnected && fps <= 10 ? $"{w}×{h} · {fps} FPS（静屏节能）" : $"{w}×{h} · {fps} FPS",
            ScaleModeDisplay: _fitMode ? "等比适应" : "原始 1:1",
            LatencyBreakdownDisplay: breakdown,
            BitrateDisplay: $"{mbps:0.1} Mbps",
            DropFecDisplay: $"丢帧 {_lastDroppedFrames} · FEC 修复 {_session.UdpFecRecovered} / 失帧 {_session.UdpLostFrames}",
            AgentRowLabel: "轻代理版本",
            AgentRowValue: agentVer,
            EncryptionSummary: encSummary,
            LastTelemetryTime: _lastTelemetryAt.ToString("HH:mm:ss"));
    }

    public MacStreamSessionView(MacStreamSession session, ILogger? logger = null)
    {
        _session = session;
        if (IsIntelMac) _session.ClientMaxFps = 60;
        _logger = logger;
        _resolutionPreset = session.Profile.Vnc.MacStream.ResolutionPreset ?? string.Empty;
        _displayScalePercent = MacStreamProtocol.NormalizeDisplayScalePercent(session.Profile.Vnc.MacStream.DisplayScalePercent);
        _fitMode = !(session.AdaptResolution && string.IsNullOrEmpty(_resolutionPreset));
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        Layer!.BackgroundColor = NSColor.FromRgb(12 / 255f, 13 / 255f, 16 / 255f).CGColor;

        // ── 远端 Mac TCC 权限引导横幅（仅缺权限时浮于画面顶部）──
        _permBanner = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true, Hidden = true };
        _permBanner.Layer!.BackgroundColor = NSColor.FromRgba(42 / 255f, 34 / 255f, 18 / 255f, 0.94f).CGColor;
        _permLabel = new NSTextField
        {
            StringValue = string.Empty,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12),
            TextColor = NSColor.FromRgb(253 / 255f, 230 / 255f, 138 / 255f),
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MaximumNumberOfLines = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var openPermBtn = MakeBarButton("打开远端权限设置", () =>
            _ = _session.OpenMacPermissionsAsync(accessibility: !_session.AccessibilityGranted && _session.ScreenRecordingGranted));
        var restartAgentBtn = MakeBarButton("重启轻代理", () => _ = _session.RestartRemoteAgentAsync());
        var permVncBtn = MakeBarButton("用 VNC 进去授权", () => FallbackStandardVncRequested?.Invoke(this, EventArgs.Empty));
        _permBanner.AddSubview(_permLabel);
        _permBanner.AddSubview(openPermBtn);
        _permBanner.AddSubview(restartAgentBtn);
        _permBanner.AddSubview(permVncBtn);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _permLabel.LeadingAnchor.ConstraintEqualTo(_permBanner.LeadingAnchor, 14),
            _permLabel.CenterYAnchor.ConstraintEqualTo(_permBanner.CenterYAnchor),
            _permLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(openPermBtn.LeadingAnchor, -10),
            openPermBtn.TrailingAnchor.ConstraintEqualTo(restartAgentBtn.LeadingAnchor, -6),
            openPermBtn.CenterYAnchor.ConstraintEqualTo(_permBanner.CenterYAnchor),
            restartAgentBtn.TrailingAnchor.ConstraintEqualTo(permVncBtn.LeadingAnchor, -6),
            restartAgentBtn.CenterYAnchor.ConstraintEqualTo(_permBanner.CenterYAnchor),
            permVncBtn.TrailingAnchor.ConstraintEqualTo(_permBanner.TrailingAnchor, -10),
            permVncBtn.CenterYAnchor.ConstraintEqualTo(_permBanner.CenterYAnchor),
            _permBanner.HeightAnchor.ConstraintEqualTo(38),
        });

        // ── 连接中 / 断开统一状态层（无硬黑框、不裁边，深浅色自适应）──
        var targetAddr = session.Profile.Network.P2pTargetDeviceId is { } targetId && targetId != Guid.Empty
            ? RemoteFlow.Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(targetId)
            : $"{session.Profile.Host}:{session.Profile.Port}";
        _statusOverlay = new SessionStatusOverlay(
            title: session.Profile.Name,
            subtitle: targetAddr,
            symbolName: "bolt.horizontal.fill",
            onReconnect: () => ReconnectRequested?.Invoke(this, EventArgs.Empty),
            fallbackLabel: "标准 VNC",
            onFallback: () => FallbackStandardVncRequested?.Invoke(this, EventArgs.Empty));
        _statusOverlay.ShowConnecting("正在建立高速连接…");

        // ── 底部居中轻量 Toast 浮层（文件同步进度 / 粘贴就绪提示，3 秒自动消失）──
        _toastPill = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true, Hidden = true };
        _toastPill.Layer!.CornerRadius = 16;
        _toastPill.Layer.BackgroundColor = NSColor.FromRgba(17 / 255f, 24 / 255f, 39 / 255f, 0.92f).CGColor;
        _toastPill.Layer.BorderWidth = 1;
        _toastPill.Layer.BorderColor = NSColor.White.ColorWithAlphaComponent(0.14f).CGColor;
        _toastLabel = new NSTextField
        {
            StringValue = string.Empty,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12),
            TextColor = NSColor.White,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _toastPill.AddSubview(_toastLabel);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _toastLabel.LeadingAnchor.ConstraintEqualTo(_toastPill.LeadingAnchor, 14),
            _toastLabel.TrailingAnchor.ConstraintEqualTo(_toastPill.TrailingAnchor, -14),
            _toastLabel.TopAnchor.ConstraintEqualTo(_toastPill.TopAnchor, 6),
            _toastLabel.BottomAnchor.ConstraintEqualTo(_toastPill.BottomAnchor, -6),
        });

        AddSubview(_host);
        AddSubview(_permBanner);
        AddSubview(_statusOverlay);
        AddSubview(_toastPill);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _host.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _host.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _host.TopAnchor.ConstraintEqualTo(TopAnchor),
            _host.BottomAnchor.ConstraintEqualTo(BottomAnchor),

            _permBanner.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _permBanner.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _permBanner.TopAnchor.ConstraintEqualTo(TopAnchor),

            _statusOverlay.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _statusOverlay.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _statusOverlay.TopAnchor.ConstraintEqualTo(TopAnchor),
            _statusOverlay.BottomAnchor.ConstraintEqualTo(BottomAnchor),

            _toastPill.CenterXAnchor.ConstraintEqualTo(_host.CenterXAnchor),
            _toastPill.BottomAnchor.ConstraintEqualTo(_host.BottomAnchor, -22),
            _toastPill.WidthAnchor.ConstraintLessThanOrEqualTo(_host.WidthAnchor, 0.85f),
        });

        _host.MessageReceived += OnFrontendMessage;
        _host.FilesDropped += OnHostFilesDropped;
        _session.StateChanged += OnStateChanged;
        _session.ConnectNoticeChanged += OnConnectNoticeChanged;
        _session.VideoSizeUpdated += OnVideoSizeUpdated;
        _session.PatchMessageReceived += OnPatchMessage;
        _session.CursorShapeReceived += OnCursorShapeReceived;
        _session.ClipboardTextReceived += OnRemoteClipboardText;
        _session.ClipboardImageReceived += OnRemoteClipboardImage;
        _session.ClipboardFilesReceived += OnRemoteClipboardFiles;
        _session.FileTransferNoticeReceived += OnFileTransferNotice;
        _session.PermissionsUpdated += OnPermissionsUpdated;
        _session.NoticeRaised += OnNoticeRaised;
        _session.StatsUpdated += OnStatsUpdated;

        _clipboardTimer = NSTimer.CreateRepeatingTimer(TimeSpan.FromMilliseconds(250), _ => TryPushLocalClipboard());
        NSRunLoop.Main.AddTimer(_clipboardTimer, NSRunLoopMode.Common);
        RemoteFlow.Presentation.ViewModels.SettingsPageViewModel.SettingsSaved += OnGlobalSettingsSaved;

        if (_session.State == ConnectionState.Connected)
        {
            OnConnectedUi();
        }
    }

    public override void Layout()
    {
        base.Layout();
        if (_detached || _session.State != ConnectionState.Connected) return;
        _resizeTimer?.Invalidate();
        _resizeTimer = NSTimer.CreateTimer(TimeSpan.FromMilliseconds(350), _ => ReportPhysicalViewport());
        NSRunLoop.Main.AddTimer(_resizeTimer, NSRunLoopMode.Common);
    }

    public void Detach()
    {
        _detached = true;
        RemoteFlow.Presentation.ViewModels.SettingsPageViewModel.SettingsSaved -= OnGlobalSettingsSaved;
        _clipboardTimer?.Invalidate();
        _clipboardTimer = null;
        _clipboardRead?.Cancel();
        _pendingPaste = false;
        _firstFrameTimer?.Invalidate();
        _firstFrameTimer = null;
        _resizeTimer?.Invalidate();
        _resizeTimer = null;
        _noticeAutoHideTimer?.Invalidate();
        _noticeAutoHideTimer = null;
        _toastTimer?.Invalidate();
        _toastTimer = null;
        var prevClipCts = Interlocked.Exchange(ref _clipFileSendCts, null);
        try { prevClipCts?.Cancel(); } catch { }

        _host.MessageReceived -= OnFrontendMessage;
        _host.FilesDropped -= OnHostFilesDropped;
        _session.StateChanged -= OnStateChanged;
        _session.ConnectNoticeChanged -= OnConnectNoticeChanged;
        _session.VideoSizeUpdated -= OnVideoSizeUpdated;
        _session.PatchMessageReceived -= OnPatchMessage;
        _session.CursorShapeReceived -= OnCursorShapeReceived;
        _session.ClipboardTextReceived -= OnRemoteClipboardText;
        _session.ClipboardImageReceived -= OnRemoteClipboardImage;
        _session.ClipboardFilesReceived -= OnRemoteClipboardFiles;
        _session.FileTransferNoticeReceived -= OnFileTransferNotice;
        _session.PermissionsUpdated -= OnPermissionsUpdated;
        _session.NoticeRaised -= OnNoticeRaised;
        _session.StatsUpdated -= OnStatsUpdated;
        _host.Teardown();
    }

    public void SelectQuality(int index)
    {
        if (index < 0 || index > 2) return;
        _ = _session.SetQualityAsync((MacStreamQuality)index);
        SessionChromeUpdated?.Invoke();
    }

    public void SetFitMode(bool fit)
    {
        if (_fitMode == fit) return;
        _fitMode = fit;
        _host.PostJson(new { type = "scale", scaleMode = _fitMode ? "fit" : "original" });
        SessionChromeUpdated?.Invoke();
    }

    public void ToggleScaleMode() => SetFitMode(!_fitMode);

    public void ToggleAdaptResolution()
        => SetResolutionMode(!_session.AdaptResolution, string.Empty);

    public void SetResolutionMode(bool adaptResolution, string preset)
    {
        var normPreset = MacStreamProtocol.TryParseResolutionPreset(preset, out var pw, out var ph)
            ? $"{pw}x{ph}"
            : string.Empty;
        if (!string.IsNullOrEmpty(normPreset))
            adaptResolution = true;

        _resolutionPreset = normPreset;
        _session.Profile.Vnc.MacStream.AdaptResolution = adaptResolution;
        _session.Profile.Vnc.MacStream.ResolutionPreset = normPreset;
        if (!adaptResolution)
        {
            _displayScalePercent = 0;
            _session.Profile.Vnc.MacStream.DisplayScalePercent = 0;
        }
        SetFitMode(!(adaptResolution && string.IsNullOrEmpty(normPreset)));

        if (!adaptResolution)
        {
            _ = _session.SetAdaptResolutionAsync(false, 0, 0, 1.0);
            ShowToast("已切换为使用远程默认分辨率，正在恢复远程显示设置…");
        }
        else
        {
            ReportPhysicalViewport(forceAdaptCommand: true);
            var scaleLabel = _displayScalePercent > 0
                ? $"{_displayScalePercent}%"
                : (_resolvedAutoScalePercent > 0 ? $"自动（{_resolvedAutoScalePercent}%）" : "自动");
            ShowToast(!string.IsNullOrEmpty(normPreset)
                ? $"正在将远程显示分辨率设为 {pw} × {ph}，缩放 {scaleLabel}…"
                : $"正在匹配客户端窗口分辨率，缩放 {scaleLabel}…");
        }
        AdaptResolutionToggled?.Invoke(adaptResolution);
        ResolutionPresetChanged?.Invoke(normPreset);
        if (!adaptResolution) DisplayScalePercentChanged?.Invoke(0);
        SessionChromeUpdated?.Invoke();
    }

    public void SetDisplayScalePercent(int percent)
    {
        var norm = MacStreamProtocol.NormalizeDisplayScalePercent(percent);
        _displayScalePercent = norm;
        _session.Profile.Vnc.MacStream.DisplayScalePercent = norm;
        DisplayScalePercentChanged?.Invoke(norm);
        if (norm == 0 && !_session.AdaptResolution)
        {
            // 「远程默认」下选择自动缩放无需强制开启分辨率适配。
            ShowToast("保持远程默认显示设置");
            SessionChromeUpdated?.Invoke();
            return;
        }
        if (norm > 0 && !_session.AdaptResolution)
        {
            _session.Profile.Vnc.MacStream.AdaptResolution = true;
            SetFitMode(!string.IsNullOrEmpty(_resolutionPreset));
            AdaptResolutionToggled?.Invoke(true);
        }
        ReportPhysicalViewport(forceAdaptCommand: true);
        var scaleLabel = norm > 0
            ? $"{norm}%"
            : (_resolvedAutoScalePercent > 0 ? $"自动（{_resolvedAutoScalePercent}%）" : "自动");
        ShowToast($"正在将远程缩放设为 {scaleLabel}…");
        SessionChromeUpdated?.Invoke();
    }

    public void RefreshKeyFrame() => _ = _session.RequestKeyframeAsync(force: true);

    public void CycleDisplay()
    {
        if (_session.DisplayCount <= 1) return;
        var next = (_session.ActiveDisplay + 1) % _session.DisplayCount;
        _ = _session.SwitchDisplayAsync(next);
    }

    public void SendCtrlAltDel() { }
    public void RequestFallbackStandard() => FallbackStandardVncRequested?.Invoke(this, EventArgs.Empty);
    public void RequestReconnect() => ReconnectRequested?.Invoke(this, EventArgs.Empty);
    public void RequestFullScreen() => FullScreenRequested?.Invoke(this, EventArgs.Empty);

    private void ReportPhysicalViewport(bool forceAdaptCommand = false)
    {
        if (_detached || _session.State != ConnectionState.Connected) return;
        var backingScale = Math.Min((double)(Window?.BackingScaleFactor ?? 1), 2.0);
        var physW = ((int)Math.Floor(_host.Bounds.Width * backingScale)) & ~1;
        var physH = ((int)Math.Floor(_host.Bounds.Height * backingScale)) & ~1;
        var (targetW, targetH) = MacStreamProtocol.TryParseResolutionPreset(_resolutionPreset, out var pw, out var ph)
            ? (pw, ph)
            : (physW, physH);
        if (targetW < 640 || targetH < 480) return;

        var autoScalePct = MacStreamProtocol.ResolveOptimalDisplayScalePercent(
            targetW, targetH, physW, physH, backingScale);
        _resolvedAutoScalePercent = autoScalePct;
        var effectiveScalePct = _displayScalePercent > 0 ? _displayScalePercent : autoScalePct;

        if (!forceAdaptCommand && Math.Abs(targetW - _lastReportedW) < 4 && Math.Abs(targetH - _lastReportedH) < 4 && effectiveScalePct == _lastReportedScalePct)
            return;
        _lastReportedW = targetW;
        _lastReportedH = targetH;
        _lastReportedScalePct = effectiveScalePct;
        if (forceAdaptCommand)
            _ = _session.SetAdaptResolutionAsync(true, targetW, targetH, effectiveScalePct / 100.0);
        else
            _ = _session.SetClientViewportAsync(targetW, targetH, effectiveScalePct / 100.0);
        if (!_session.AdaptResolution)
            _ = _session.SetViewportLimitAsync(physW, physH);
    }

    private void OnConnectNoticeChanged(object? sender, EventArgs e)
    {
        var notice = _session.ConnectNotice;
        if (string.IsNullOrWhiteSpace(notice)) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached || _firstFrameSeen) return;
            _statusOverlay.ShowConnecting(notice);
            _fullTelemetry = notice;
            SessionChromeUpdated?.Invoke();
        });
    }

    private void OnStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            switch (e.NewState)
            {
                case ConnectionState.Connected:
                    OnConnectedUi();
                    break;
                case ConnectionState.Failed:
                case ConnectionState.Disconnected:
                    _firstFrameTimer?.Invalidate();
                    var msg = string.IsNullOrWhiteSpace(_session.ErrorMessage)
                        ? "会话已断开"
                        : _session.ErrorMessage;
                    _statusOverlay.ShowError(msg);
                    _linkBadgeText = "已断开";
                    _fullTelemetry = msg;
                    SessionChromeUpdated?.Invoke();
                    break;
            }
        });
    }

    private void OnConnectedUi()
    {
        _connectedSinceUtc ??= DateTime.UtcNow;
        _linkBadgeText = _lastRttMs >= 0 ? $"{_session.TransportMode} {_lastRttMs}ms" : _session.TransportMode;
        OnPermissionsUpdated(_session.ScreenRecordingGranted, _session.AccessibilityGranted);
        if (!_firstFrameSeen)
        {
            _statusOverlay.ShowConnecting("已连接，正在加载远程桌面…");
        }
        ReportPhysicalViewport();
        TryStartPlayer();
        SessionChromeUpdated?.Invoke();
    }

    private void OnGlobalSettingsSaved(object? sender, EventArgs e)
    {
        if (_detached) return;
        var mode = StreamDecoderRuntime.ToWireMode();
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (!_detached) _host.PostJson(new { type = "decoderMode", mode });
        });
    }

    private void TryStartPlayer()
    {
        if (_detached || !_playerReady || _playerStarted || _session.State != ConnectionState.Connected) return;
        _playerStarted = true;
        var expW = _session.PixelWidth > 0 ? _session.PixelWidth : _session.RemoteWidth;
        var expH = _session.PixelHeight > 0 ? _session.PixelHeight : _session.RemoteHeight;
        _logger?.LogInformation("MacStream (macOS) 启动播放器：expected={W}x{H} intelMac={IntelMac}", expW, expH, IsIntelMac);

        _host.PostJson(new { type = "placeholder", visible = false, text = string.Empty });
        _host.PostJson(new
        {
            type = "start",
            intelMac = IsIntelMac,
            wsUrl = _session.BridgeWebSocketUrl,
            viewOnly = _session.Profile.Vnc.ViewOnly,
            ctrlToCmd = false,
            nativeKeyboard = false,
            physicalOriginal = true,
            scaleMode = _fitMode ? "fit" : "original",
            expectedWidth = expW,
            expectedHeight = expH,
            decoderMode = StreamDecoderRuntime.ToWireMode(),
        });
        _host.FocusWeb();

        // 主动请求一次关键帧，避免远端静屏时首帧长时间等待。
        _ = _session.RequestKeyframeAsync(force: true);

        _firstFrameTimer?.Invalidate();
        _firstFrameTimer = NSTimer.CreateTimer(TimeSpan.FromSeconds(8), _timer =>
        {
            if (_detached || _firstFrameSeen || _session.State != ConnectionState.Connected) return;
            _logger?.LogWarning("MacStream (macOS) 8s 未收到首帧，强制补请求关键帧");
            _statusOverlay.ShowConnecting(_session.ScreenRecordingGranted
                ? "首帧较慢，正在重新请求画面…"
                : "远端 Mac 尚未授予「屏幕录制」权限，请在上方引导条开启或使用标准 VNC 授权。");
            _ = _session.RequestKeyframeAsync(force: true);
        });
        NSRunLoop.Main.AddTimer(_firstFrameTimer, NSRunLoopMode.Common);
    }

    private void OnVideoSizeUpdated(int width, int height)
    {
        if (_detached || width <= 0 || height <= 0) return;
        _host.PostJson(new { type = "expectedSize", width, height });
    }

    private void OnPermissionsUpdated(bool screenOk, bool accessOk)
    {
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            if (screenOk && accessOk)
            {
                _permBanner.Hidden = true;
                return;
            }
            var missing = !screenOk && !accessOk
                ? "「屏幕录制」与「辅助功能」"
                : !screenOk ? "「屏幕录制」" : "「辅助功能」（无法键鼠控制）";
            _permLabel.StringValue = $"远端 Mac 轻代理缺少 {missing} 权限，请授权后重启轻代理。";
            _permBanner.Hidden = false;
        });
    }

    private NSTimer? _noticeAutoHideTimer;

    private void OnNoticeRaised(string notice)
    {
        if (string.IsNullOrWhiteSpace(notice)) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            _permLabel.StringValue = notice;
            _permBanner.Hidden = false;
            _noticeAutoHideTimer?.Invalidate();
            _noticeAutoHideTimer = null;
            if (notice.Contains("分辨率", StringComparison.Ordinal)
                || notice.Contains("显示设置", StringComparison.Ordinal)
                || notice.Contains("虚拟显示器", StringComparison.Ordinal)
                || notice.Contains("虚拟屏", StringComparison.Ordinal))
            {
                _noticeAutoHideTimer = NSTimer.CreateScheduledTimer(4.0, _ =>
                {
                    if (!_detached) _permBanner.Hidden = true;
                });
            }
        });
    }

    private void OnFrontendMessage(JsonElement msg)
    {
        if (_detached || !msg.TryGetProperty("type", out var typeEl)) return;
        var type = typeEl.GetString();
        switch (type)
        {
            case "ready":
                _playerReady = true;
                var supportsHevc = msg.TryGetProperty("supportsHevc", out var hevcEl) && hevcEl.ValueKind == JsonValueKind.True;
                var probe = msg.TryGetProperty("hevcProbe", out var pEl) ? pEl.GetString() : string.Empty;
                // Intel Mac 的 WebKit 即使通过 HEVC 能力探测，也可能只输出首帧。
                if (supportsHevc && IsIntelMac)
                {
                    supportsHevc = false;
                    probe = $"{probe} [x64-force-h264]";
                }
                _session.PreferHevc = supportsHevc;
                _logger?.LogInformation("MacStream (macOS) WebCodecs 播放器就绪：supportsHevc={Hevc} probe={Probe}", supportsHevc, probe);
                if (msg.TryGetProperty("viewportW", out var vw) && msg.TryGetProperty("viewportH", out var vh)
                    && vw.GetInt32() >= 320 && vh.GetInt32() >= 240)
                {
                    var physW = vw.GetInt32();
                    var physH = vh.GetInt32();
                    var backingScale = Math.Min((double)(Window?.BackingScaleFactor ?? 1), 2.0);
                    // 以原生宿主视图真实像素为准（与 ReportPhysicalViewport 同源），避免网页舞台滚动条造成 30px 偏差引发二次重建。
                    var hostPhysW = ((int)Math.Floor(_host.Bounds.Width * backingScale)) & ~1;
                    var hostPhysH = ((int)Math.Floor(_host.Bounds.Height * backingScale)) & ~1;
                    if (hostPhysW >= 320 && hostPhysH >= 240) { physW = hostPhysW; physH = hostPhysH; }
                    var (targetW, targetH) = MacStreamProtocol.TryParseResolutionPreset(_resolutionPreset, out var presetW, out var presetH)
                        ? (presetW, presetH)
                        : (physW, physH);
                    var autoScalePct = MacStreamProtocol.ResolveOptimalDisplayScalePercent(
                        targetW, targetH, physW, physH, backingScale);
                    _resolvedAutoScalePercent = autoScalePct;
                    var effectiveScalePct = _displayScalePercent > 0 ? _displayScalePercent : autoScalePct;
                    _lastReportedW = targetW;
                    _lastReportedH = targetH;
                    _lastReportedScalePct = effectiveScalePct;
                    _session.InitialMaxWidth = targetW;
                    _session.InitialMaxHeight = targetH;
                    _ = _session.SetClientViewportAsync(targetW, targetH, effectiveScalePct / 100.0);
                }
                NSApplication.SharedApplication.BeginInvokeOnMainThread(TryStartPlayer);
                break;

            case "syncClipboardNow":
                NSApplication.SharedApplication.BeginInvokeOnMainThread(() => TryPushLocalClipboard(force: true));
                break;

            case "ctrl":
                if (msg.TryGetProperty("data", out var dataEl))
                    _ = _session.SendControlJsonAsync(dataEl.GetRawText());
                break;

            case "viewportLimit":
                if (_session.State == ConnectionState.Connected
                    && msg.TryGetProperty("width", out var lwEl) && lwEl.TryGetInt32(out var limW)
                    && msg.TryGetProperty("height", out var lhEl) && lhEl.TryGetInt32(out var limH))
                {
                    _ = _session.SetViewportLimitAsync(limW, limH);
                }
                break;

            case "requestIdr":
                _ = _session.RequestKeyframeAsync(force: true);
                break;

            case "fallbackH264":
                var reason = msg.TryGetProperty("reason", out var rEl) ? rEl.GetString() : "HEVC 解码不兼容";
                _logger?.LogWarning("MacStream (macOS) 回退 H.264：{Reason}", reason);
                _ = _session.FallbackToH264Async();
                break;

            case "firstFrame":
                _firstFrameSeen = true;
                _logger?.LogInformation("MacStream (macOS) 渲染首帧成功：{W}x{H}",
                    msg.TryGetProperty("width", out var fw) ? fw.GetInt32() : 0,
                    msg.TryGetProperty("height", out var fh) ? fh.GetInt32() : 0);
                NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                {
                    _firstFrameTimer?.Invalidate();
                    _statusOverlay.HideOverlay();
                    _host.FocusWeb();
                });
                break;

            case "decoderInfo":
                if (msg.TryGetProperty("fps", out var fpsEl)) _decodedFps = fpsEl.GetInt32();
                if (msg.TryGetProperty("decMs", out var decEl)) _decodeMs = decEl.GetDouble();
                if (msg.TryGetProperty("renderer", out var renEl) && renEl.GetString() is { Length: > 0 } rn) _rendererName = rn;
                _decoderInfoSamples++;
                if (_decoderInfoSamples <= 6 || (_decoderInfoSamples % 5) == 0)
                {
                    _logger?.LogInformation("MacStream (macOS) 解码渲染：fps={Fps} decMs={DecMs:0.0} hw={Hw} renderer={Ren}",
                        _decodedFps, _decodeMs,
                        msg.TryGetProperty("hw", out var hwEl) && hwEl.ValueKind == JsonValueKind.True,
                        _rendererName);
                }
                break;

            case "decoderLog":
                if (msg.TryGetProperty("message", out var logEl))
                    _logger?.LogInformation("MacStream (macOS) Decoder: {Msg}", logEl.GetString());
                break;

            case "error":
            case "consoleError":
                var err = msg.TryGetProperty("message", out var errEl) ? errEl.GetString() : "解码器错误";
                _logger?.LogWarning("MacStream (macOS) 播放器错误：{Err}", err);
                if (type == "error")
                {
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                    {
                        _statusOverlay.ShowError($"画面播放器异常：{err}");
                    });
                }
                break;

            case "switchScale":
                if (msg.TryGetProperty("scaleMode", out var sm))
                {
                    var isFit = sm.GetString() != "original";
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                    {
                        _fitMode = isFit;
                        SessionChromeUpdated?.Invoke();
                    });
                }
                break;
        }
    }

    private void OnPatchMessage(string json) => _host.PostRawJson(json);

    private void OnCursorShapeReceived(string b64, int hx, int hy)
        => _host.PostJson(new { type = "cursor", b64, hx, hy });

    private void ShowToast(string message)
    {
        if (_detached || string.IsNullOrWhiteSpace(message)) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            _toastLabel.StringValue = message;
            _toastPill.Hidden = false;
            _toastTimer?.Invalidate();
            _toastTimer = NSTimer.CreateScheduledTimer(3.2, _ =>
            {
                if (!_detached) _toastPill.Hidden = true;
            });
        });
    }

    private void OnHostFilesDropped(IReadOnlyList<string> files)
    {
        if (_detached || files.Count == 0 || _session.State != ConnectionState.Connected) return;
        if (_session.Profile.Vnc.ViewOnly)
        {
            ShowToast("仅查看模式不允许向远端传输文件");
            return;
        }
        ShowToast(files.Count == 1
            ? $"正在发送到 Mac 桌面：{Path.GetFileName(files[0])}"
            : $"正在发送 {files.Count} 个文件到 Mac 桌面…");
        _ = Task.Run(async () =>
        {
            foreach (var p in files)
            {
                if (_detached) break;
                try
                {
                    await _session.SendFileToRemoteDesktopAsync(p, progress => ShowToast(progress)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "MacStream (macOS) 拖拽文件发送失败：{File}", p);
                    ShowToast($"发送文件失败：{ex.Message}");
                }
            }
        });
    }

    private void OnRemoteClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached || Hidden || Window is null) return;
            _clipboardSync.ApplyRemoteText(text);
        });
    }

    private void OnRemoteClipboardImage(byte[] png)
    {
        if (png is not { Length: > 32 }) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached || Hidden || Window is null) return;
            _clipboardSync.ApplyRemoteImagePng(png);
        });
    }

    private void OnRemoteClipboardFiles(IReadOnlyList<string> paths)
    {
        if (_detached || paths.Count == 0) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached || Window is null) return;
            _clipboardSync.ApplyRemoteFiles(paths);
            ShowToast(paths.Count == 1
                ? $"已从远端同步文件“{Path.GetFileName(paths[0])}”到本机剪贴板，可直接粘贴。"
                : $"已从远端同步 {paths.Count} 个文件到本机剪贴板，可直接粘贴。");
        });
    }

    private void OnFileTransferNotice(string message) => ShowToast(message);

    private bool CanPushClipboard(bool force) =>
        !_detached && !Hidden && Window is { } window && (force || window.IsKeyWindow)
        && _session.State == ConnectionState.Connected && !_session.Profile.Vnc.ViewOnly;

    private int _clipboardHelperFailCount;

    private void TryPushLocalClipboard(bool force = false)
    {
        if (!CanPushClipboard(force)) return;
        if (_clipboardRead is not null)
        {
            _pendingPaste |= force;
            return;
        }
        if (!force && Environment.TickCount64 < _retryClipboardAfter) return;
        var app = NSApplication.SharedApplication;
        var count = NSPasteboard.GeneralPasteboard.ChangeCount;
        if (!_clipboardSync.ShouldRead(count, force, app.Active)) return;

        if (!ClipboardReader.IsAvailable())
        {
            if (_clipboardHelperFailCount == 0)
                _logger?.LogWarning("MacStream 未找到独立剪贴板读取进程 {Path}，回退到进程内同步读取", ClipboardReader.HelperPath);
            _clipboardHelperFailCount = Math.Min(_clipboardHelperFailCount + 1, 8);
            PushClipboardUpdate(force, count, snapshot: null);
            return;
        }

        var read = _clipboardRead = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _ = Task.Run(async () =>
        {
            ClipboardReader.ReadResult result = new(ClipboardReader.ReadStatus.Failed, null);
            var launchFailed = false;
            try { result = await ClipboardReader.ReadAsync(count, read.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                launchFailed = true;
                if (_clipboardHelperFailCount == 0)
                    _logger?.LogWarning(ex, "MacStream 剪贴板读取进程启动失败，将退避重试");
                else
                    _logger?.LogDebug("MacStream 剪贴板读取失败：{Type}", ex.GetType().Name);
            }
            app.BeginInvokeOnMainThread(() =>
            {
                var cancelled = read.IsCancellationRequested;
                read.Dispose();
                _clipboardRead = null;
                var retry = _pendingPaste;
                _pendingPaste = false;
                if (_detached) return;
                if (cancelled || result.Status != ClipboardReader.ReadStatus.Ok || result.Payload is null)
                {
                    if (launchFailed)
                    {
                        _clipboardHelperFailCount = Math.Min(_clipboardHelperFailCount + 1, 6);
                        _retryClipboardAfter = Environment.TickCount64 + (1000L << _clipboardHelperFailCount);
                    }
                    else if (!cancelled && result.Status == ClipboardReader.ReadStatus.ChangeCountMismatch)
                    {
                        _retryClipboardAfter = Environment.TickCount64 + 500;
                    }
                    else
                    {
                        if (!force) _clipboardSync.MarkObserved(count);
                        _retryClipboardAfter = Environment.TickCount64 + (cancelled ? 3000 : 500);
                    }
                    if (cancelled) _logger?.LogInformation("MacStream 剪贴板读取超时，本次同步已跳过");
                }
                else if (CanPushClipboard(force))
                {
                    _clipboardHelperFailCount = 0;
                    _retryClipboardAfter = 0;
                    PushClipboardUpdate(force, count, result.Payload);
                }
                if (retry && CanPushClipboard(true)) TryPushLocalClipboard(force: true);
            });
        });
    }

    private void PushClipboardUpdate(bool force, nint count, StreamClipboardSyncTracker.Payload? snapshot)
    {
        var (text, png, files) = snapshot is not null
            ? _clipboardSync.TryTakeLocalUpdate(force, snapshot: snapshot, expectedCount: count)
            : _clipboardSync.TryTakeLocalUpdate(force);
        if (files is { Count: > 0 })
        {
            StartClipboardFileSend(files);
        }
        else if (!string.IsNullOrEmpty(text))
        {
            _ = _session.SendClipboardTextAsync(text);
        }
        else if (png is { Length: > 0 })
        {
            _ = _session.SendClipboardImagePngAsync(png);
        }
    }

    private void StartClipboardFileSend(IReadOnlyList<string> files)
    {
        var nextCts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _clipFileSendCts, nextCts);
        try { prev?.Cancel(); } catch { }
        var ct = nextCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await _clipFileSendGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _session.SendClipboardFilesAsync(files, p => ShowToast(p), ct).ConfigureAwait(false);
                }
                finally
                {
                    _clipFileSendGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                _clipboardSync.InvalidateLastSyncedFiles(files);
            }
            catch (Exception ex)
            {
                _clipboardSync.InvalidateLastSyncedFiles(files);
                _logger?.LogWarning(ex, "MacStream (macOS) 剪贴板文件同步失败");
                ShowToast($"剪贴板文件同步失败：{ex.Message}");
            }
            finally
            {
                Interlocked.CompareExchange(ref _clipFileSendCts, null, nextCts);
                nextCts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void OnStatsUpdated(MacStreamStats stats)
    {
        if (_detached) return;
        var codec = _session.ActiveCodec.ToUpperInvariant();
        var mbps = stats.BitrateKbps / 1000.0;
        var transportMode = _session.TransportMode;
        var linkBadge = $"{transportMode} {stats.RttMs}ms";
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            var fps = _decodedFps > 0 ? _decodedFps : (int)Math.Round(stats.Fps);
            var prevRtt = _lastRttMs;
            if (prevRtt >= 0) _jitterMs = (int)Math.Round(_jitterMs * 0.7 + Math.Abs(stats.RttMs - prevRtt) * 0.3);
            _lastRttMs = stats.RttMs;
            _lastEncodeMs = stats.EncodeMs;
            _lastWidth = stats.Width;
            _lastHeight = stats.Height;
            _lastFps = fps;
            _lastBitrateKbps = stats.BitrateKbps;
            _lastDroppedFrames = stats.DroppedFrames;
            _lastTelemetryAt = DateTime.Now;

            var hud = $"{stats.Width}×{stats.Height} · {fps} FPS · {mbps:0.1} Mbps · {codec} ({_rendererName}) · {transportMode}";
            if (_decodeMs > 0) hud += $" · 解码 {_decodeMs:0.0}ms";
            _linkBadgeText = linkBadge;
            _fullTelemetry = hud;
            HudTextUpdated?.Invoke(hud);
            SessionChromeUpdated?.Invoke();
        });
    }

    private static NSButton MakeBarButton(string title, Action onClick)
    {
        var btn = NSButton.CreateButton(title, onClick);
        btn.BezelStyle = NSBezelStyle.Rounded;
        btn.ControlSize = NSControlSize.Small;
        btn.Font = NSFont.SystemFontOfSize(11.5f);
        btn.TranslatesAutoresizingMaskIntoConstraints = false;
        return btn;
    }
}
