using System.Text.Json;
using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.Logging;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.WinStream;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 侧 Windows 高速画面（WinStream）会话视图 —— 完整对齐 Windows 版 <c>WinStreamSessionView</c>：
/// <list type="bullet">
///   <item>经 <see cref="StreamWebViewHost"/>（<c>http://127.0.0.1</c> 安全上下文 + WebCodecs VideoToolbox H.264/HEVC 硬解 + WebGL2）满幅铺满渲染，不单独占用顶部控制行；</item>
///   <item>自动上报 HEVC 硬解能力与视口物理尺寸，响应分辨率动态变化（<c>expectedSize</c>）、8 秒首帧看门狗、双向剪贴板与按需警告横幅；</item>
///   <item>通过 <see cref="IFastStreamSessionController"/> 将实时遥测与画质/缩放/刷新/切屏/Ctrl+Alt+Del/标准 RDP 回退内嵌到统一标题栏右侧。</item>
/// </list>
/// </summary>
public sealed class WinStreamSessionView : NSView, IFastStreamSessionController
{
    private readonly WinStreamSession _session;
    private readonly ILogger? _logger;
    private readonly StreamWebViewHost _host = new();
    private readonly NSView _noticeBanner;
    private readonly NSTextField _noticeLabel;
    private readonly SessionStatusOverlay _statusOverlay;
    private readonly NSView _toastPill;
    private readonly NSTextField _toastLabel;

    private readonly StreamClipboardSyncTracker _clipboardSync = new();
    private readonly SemaphoreSlim _clipFileSendGate = new(1, 1);
    private CancellationTokenSource? _clipFileSendCts;
    private CancellationTokenSource? _clipboardRead;
    private bool _pendingPaste;
    private long _retryClipboardAfter;
    private int _clipboardHelperFailCount;
    private NSTimer? _clipboardTimer;
    private NSTimer? _firstFrameTimer;
    private NSTimer? _resizeTimer;
    private NSTimer? _toastTimer;
    private bool _playerReady;
    private bool _playerStarted;
    private bool _firstFrameSeen;
    private bool _supportsHevc;
    private bool _fitMode = true;
    private volatile bool _detached;
    private int _lastReportedW;
    private int _lastReportedH;
    private int _lastReportedScalePct;
    private string _resolutionPreset = string.Empty;
    private int _displayScalePercent;
    private int _resolvedAutoScalePercent;
    private int _decodedFps;
    private double _decodeMs;
    private string _rendererName = "WebGL2";
    private string _linkBadgeText = "连接中…";
    private string _fullTelemetry = "正在建立 Windows 高速画面连接…";
    private DateTime? _connectedSinceUtc;
    private DateTime _lastTelemetryAt = DateTime.Now;
    private int _lastRttMs = -1;
    private int _jitterMs;
    private double _lastEncodeMs;
    private int _lastWidth;
    private int _lastHeight;
    private int _lastFps;
    private int _lastBitrateKbps;
    private long _lastFecRecovered;
    private long _lastLostFrames;

    public event EventHandler? ReconnectRequested;
    public event EventHandler? FallbackStandardRdpRequested;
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
            var fps = _session.TargetFps > 0 ? _session.TargetFps : (_session.CurrentQuality == WinStreamQuality.Smooth ? 30 : 60);
            var name = _session.CurrentQuality switch
            {
                WinStreamQuality.Smooth => "流畅",
                WinStreamQuality.Balanced => "均衡",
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
    public bool SupportsCtrlAltDel => true;
    public string FallbackStandardLabel => "标准 RDP";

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
        var w = _lastWidth > 0 ? _lastWidth : _session.RemoteWidth;
        var h = _lastHeight > 0 ? _lastHeight : _session.RemoteHeight;
        var fps = _decodedFps > 0 ? _decodedFps : _lastFps;
        var breakdown = $"编 {_lastEncodeMs:0.0}ms · 解 {_decodeMs:0.0}ms · 网 {(rtt >= 0 ? $"{rtt}ms" : "--")}";
        var mbps = _lastBitrateKbps / 1000.0;
        var proto = _session.Kind == SessionKind.WinStreamTunnel ? "SSH 隧道高速直连" : "点对点高速直连";
        var encSummary = _session.Kind == SessionKind.WinStreamTunnel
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
            DropFecDisplay: $"丢帧 0 · FEC 修复 {_lastFecRecovered} / 失帧 {_lastLostFrames}",
            AgentRowLabel: "硬件编码器",
            AgentRowValue: string.IsNullOrWhiteSpace(_session.EncoderName) ? "Windows Media Foundation" : _session.EncoderName,
            EncryptionSummary: encSummary,
            LastTelemetryTime: _lastTelemetryAt.ToString("HH:mm:ss"));
    }

    public WinStreamSessionView(WinStreamSession session, ILogger? logger = null)
    {
        _session = session;
        _logger = logger;
        _resolutionPreset = session.Profile.Rdp.WinStreamResolutionPreset ?? string.Empty;
        _displayScalePercent = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent(session.Profile.Rdp.WinStreamDisplayScalePercent);
        _fitMode = !(session.AdaptResolution && string.IsNullOrEmpty(_resolutionPreset));
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        Layer!.BackgroundColor = NSColor.FromRgb(12 / 255f, 13 / 255f, 16 / 255f).CGColor;

        // ── 按需警告横幅（UIPI / 安全桌面等提醒，正常时隐藏，浮于画面顶部）──
        _noticeBanner = new NSView { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true, Hidden = true };
        _noticeBanner.Layer!.BackgroundColor = NSColor.FromRgba(42 / 255f, 34 / 255f, 18 / 255f, 0.94f).CGColor;
        _noticeLabel = new NSTextField
        {
            StringValue = string.Empty,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12),
            TextColor = NSColor.FromRgb(253 / 255f, 230 / 255f, 138 / 255f),
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MaximumNumberOfLines = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var noticeRdpBtn = MakeBarButton("以标准 RDP 打开", () => FallbackStandardRdpRequested?.Invoke(this, EventArgs.Empty));
        var noticeCloseBtn = MakeBarButton("知道了", () => _noticeBanner.Hidden = true);
        _noticeBanner.AddSubview(_noticeLabel);
        _noticeBanner.AddSubview(noticeRdpBtn);
        _noticeBanner.AddSubview(noticeCloseBtn);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _noticeLabel.LeadingAnchor.ConstraintEqualTo(_noticeBanner.LeadingAnchor, 14),
            _noticeLabel.CenterYAnchor.ConstraintEqualTo(_noticeBanner.CenterYAnchor),
            _noticeLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(noticeRdpBtn.LeadingAnchor, -10),
            noticeRdpBtn.TrailingAnchor.ConstraintEqualTo(noticeCloseBtn.LeadingAnchor, -6),
            noticeRdpBtn.CenterYAnchor.ConstraintEqualTo(_noticeBanner.CenterYAnchor),
            noticeCloseBtn.TrailingAnchor.ConstraintEqualTo(_noticeBanner.TrailingAnchor, -10),
            noticeCloseBtn.CenterYAnchor.ConstraintEqualTo(_noticeBanner.CenterYAnchor),
            _noticeBanner.HeightAnchor.ConstraintEqualTo(36),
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
            fallbackLabel: "标准 RDP",
            onFallback: () => FallbackStandardRdpRequested?.Invoke(this, EventArgs.Empty));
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
        AddSubview(_noticeBanner);
        AddSubview(_statusOverlay);
        AddSubview(_toastPill);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _host.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _host.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _host.TopAnchor.ConstraintEqualTo(TopAnchor),
            _host.BottomAnchor.ConstraintEqualTo(BottomAnchor),

            _noticeBanner.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            _noticeBanner.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            _noticeBanner.TopAnchor.ConstraintEqualTo(TopAnchor),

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
        _session.VideoSizeChanged += OnVideoSizeChanged;
        _session.PatchMessageReceived += OnPatchMessage;
        _session.CursorMessageReceived += OnCursorMessage;
        _session.ClipboardTextReceived += OnRemoteClipboardText;
        _session.ClipboardImageReceived += OnRemoteClipboardImage;
        _session.ClipboardFilesReceived += OnRemoteClipboardFiles;
        _session.FileTransferNoticeReceived += OnFileTransferNotice;
        _session.StatsUpdated += OnStatsUpdated;
        _session.NoticeRaised += OnNoticeRaised;
        _session.NoticeCleared += OnNoticeCleared;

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
        _session.VideoSizeChanged -= OnVideoSizeChanged;
        _session.PatchMessageReceived -= OnPatchMessage;
        _session.CursorMessageReceived -= OnCursorMessage;
        _session.ClipboardTextReceived -= OnRemoteClipboardText;
        _session.ClipboardImageReceived -= OnRemoteClipboardImage;
        _session.ClipboardFilesReceived -= OnRemoteClipboardFiles;
        _session.FileTransferNoticeReceived -= OnFileTransferNotice;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.NoticeRaised -= OnNoticeRaised;
        _session.NoticeCleared -= OnNoticeCleared;
        _host.Teardown();
    }

    public void SelectQuality(int index)
    {
        if (index < 0 || index > 2) return;
        _ = _session.SetQualityAsync((WinStreamQuality)index);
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
        var normPreset = RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(preset, out var pw, out var ph)
            ? $"{pw}x{ph}"
            : string.Empty;
        if (!string.IsNullOrEmpty(normPreset))
            adaptResolution = true;

        _resolutionPreset = normPreset;
        _session.Profile.Rdp.WinStreamAdaptResolution = adaptResolution;
        _session.Profile.Rdp.WinStreamResolutionPreset = normPreset;
        if (!adaptResolution)
        {
            _displayScalePercent = 0;
            _session.Profile.Rdp.WinStreamDisplayScalePercent = 0;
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
        var norm = RemoteFlow.Core.MacStream.MacStreamProtocol.NormalizeDisplayScalePercent(percent);
        _displayScalePercent = norm;
        _session.Profile.Rdp.WinStreamDisplayScalePercent = norm;
        DisplayScalePercentChanged?.Invoke(norm);
        if (!_session.AdaptResolution)
        {
            // 保持「远程默认」分辨率不变，仅调整或还原远程 Windows 系统缩放比例（对齐 Windows 客户端语义）。
            if (norm == 0)
            {
                _ = _session.SetDisplayScaleOnlyAsync(0);
                ShowToast("已恢复远程默认缩放…");
            }
            else
            {
                _ = _session.SetDisplayScaleOnlyAsync(norm / 100.0);
                ShowToast($"正在将远程缩放设为 {norm}%…");
            }
            SessionChromeUpdated?.Invoke();
            return;
        }
        ReportPhysicalViewport(forceAdaptCommand: true);
        var scaleLabel = norm > 0
            ? $"{norm}%"
            : (_resolvedAutoScalePercent > 0 ? $"自动（{_resolvedAutoScalePercent}%）" : "自动");
        ShowToast($"正在将远程缩放设为 {scaleLabel}…");
        SessionChromeUpdated?.Invoke();
    }

    public void RefreshKeyFrame() => _ = _session.RequestKeyFrameAsync();

    public void CycleDisplay()
    {
        if (_session.DisplayCount <= 1) return;
        var next = (_session.ActiveDisplay + 1) % _session.DisplayCount;
        _ = _session.SwitchDisplayAsync(next);
    }

    public void SendCtrlAltDel() => _ = _session.SendCtrlAltDelAsync();
    public void RequestFallbackStandard() => FallbackStandardRdpRequested?.Invoke(this, EventArgs.Empty);
    public void RequestReconnect() => ReconnectRequested?.Invoke(this, EventArgs.Empty);
    public void RequestFullScreen() => FullScreenRequested?.Invoke(this, EventArgs.Empty);

    private void ReportPhysicalViewport(bool forceAdaptCommand = false)
    {
        if (_detached || _session.State != ConnectionState.Connected) return;
        var backingScale = Math.Min((double)(Window?.BackingScaleFactor ?? 1), 2.0);
        var physW = ((int)Math.Floor(_host.Bounds.Width * backingScale)) & ~1;
        var physH = ((int)Math.Floor(_host.Bounds.Height * backingScale)) & ~1;
        var (targetW, targetH) = RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(_resolutionPreset, out var pw, out var ph)
            ? (pw, ph)
            : (physW, physH);
        if (targetW < 640 || targetH < 480) return;

        var autoScalePct = RemoteFlow.Core.MacStream.MacStreamProtocol.ResolveOptimalDisplayScalePercent(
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
        if (!_firstFrameSeen)
        {
            _statusOverlay.ShowConnecting("已连接，正在加载远程桌面…");
        }
        if (_supportsHevc)
        {
            _ = _session.SetPreferHevcAsync(true);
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
        _logger?.LogInformation("WinStream (macOS) 启动播放器：expected={W}x{H} ws={Ws} hevc={Hevc}",
            _session.RemoteWidth, _session.RemoteHeight, _session.BridgeWebSocketUrl, _supportsHevc);

        _host.PostJson(new { type = "placeholder", visible = false, text = string.Empty });
        _host.PostJson(new
        {
            type = "start",
            wsUrl = _session.BridgeWebSocketUrl,
            viewOnly = _session.Profile.Vnc.ViewOnly,
            ctrlToCmd = false,
            nativeKeyboard = false,
            physicalOriginal = true,
            scaleMode = _fitMode ? "fit" : "original",
            expectedWidth = _session.RemoteWidth,
            expectedHeight = _session.RemoteHeight,
            decoderMode = StreamDecoderRuntime.ToWireMode(),
        });
        _host.FocusWeb();

        _firstFrameTimer?.Invalidate();
        _firstFrameTimer = NSTimer.CreateTimer(TimeSpan.FromSeconds(8), _timer =>
        {
            if (_detached || _firstFrameSeen || _session.State != ConnectionState.Connected) return;
            _logger?.LogWarning("WinStream (macOS) 8s 未收到首帧，补请求关键帧");
            _statusOverlay.ShowConnecting("首帧较慢，正在重新请求画面…");
            _ = _session.RequestKeyFrameAsync();
        });
        NSRunLoop.Main.AddTimer(_firstFrameTimer, NSRunLoopMode.Common);
    }

    private void OnVideoSizeChanged(int width, int height)
    {
        if (_detached || width <= 0 || height <= 0) return;
        _host.PostJson(new { type = "expectedSize", width, height });
    }

    private void OnFrontendMessage(JsonElement msg)
    {
        if (_detached || !msg.TryGetProperty("type", out var typeEl)) return;
        var type = typeEl.GetString();
        switch (type)
        {
            case "ready":
                _playerReady = true;
                _supportsHevc = msg.TryGetProperty("supportsHevc", out var hevcEl) && hevcEl.ValueKind == JsonValueKind.True;
                var probe = msg.TryGetProperty("hevcProbe", out var pEl) ? pEl.GetString() : string.Empty;
                if (_supportsHevc && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64)
                {
                    _supportsHevc = false;
                    probe = $"{probe} [x64-force-h264]";
                }
                _logger?.LogInformation("WinStream (macOS) WebCodecs 播放器就绪：supportsHevc={Hevc} probe={Probe}", _supportsHevc, probe);
                if (_supportsHevc)
                {
                    _ = _session.SetPreferHevcAsync(true);
                }
                if (msg.TryGetProperty("viewportW", out var vw) && msg.TryGetProperty("viewportH", out var vh)
                    && vw.GetInt32() >= 320 && vh.GetInt32() >= 240)
                {
                    var physW = vw.GetInt32();
                    var physH = vh.GetInt32();
                    var backingScale = Math.Min((double)(Window?.BackingScaleFactor ?? 1), 2.0);
                    var hostPhysW = ((int)Math.Floor(_host.Bounds.Width * backingScale)) & ~1;
                    var hostPhysH = ((int)Math.Floor(_host.Bounds.Height * backingScale)) & ~1;
                    if (hostPhysW >= 320 && hostPhysH >= 240) { physW = hostPhysW; physH = hostPhysH; }
                    var (targetW, targetH) = RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(_resolutionPreset, out var presetW, out var presetH)
                        ? (presetW, presetH)
                        : (physW, physH);
                    var autoScalePct = RemoteFlow.Core.MacStream.MacStreamProtocol.ResolveOptimalDisplayScalePercent(
                        targetW, targetH, physW, physH, backingScale);
                    _resolvedAutoScalePercent = autoScalePct;
                    var effectiveScalePct = _displayScalePercent > 0 ? _displayScalePercent : autoScalePct;
                    _lastReportedW = targetW;
                    _lastReportedH = targetH;
                    _lastReportedScalePct = effectiveScalePct;
                    _ = _session.SetClientViewportAsync(targetW, targetH, effectiveScalePct / 100.0);
                }
                NSApplication.SharedApplication.BeginInvokeOnMainThread(TryStartPlayer);
                break;

            case "syncClipboardNow":
                NSApplication.SharedApplication.BeginInvokeOnMainThread(() => TryPushLocalClipboard(force: true));
                break;

            case "ctrl":
                if (msg.TryGetProperty("data", out var dataEl))
                    _ = _session.SendFrontendControlJsonAsync(dataEl.GetRawText());
                break;

            case "control":
                _ = _session.SendFrontendControlJsonAsync(msg.GetRawText());
                break;

            case "requestIdr":
                _ = _session.RequestKeyFrameAsync();
                break;

            case "fallbackH264":
                var reason = msg.TryGetProperty("reason", out var rEl) ? rEl.GetString() : "HEVC 解码不兼容";
                _logger?.LogWarning("WinStream (macOS) 回退 H.264：{Reason}", reason);
                _ = _session.FallbackToH264Async();
                break;

            case "firstFrame":
                _firstFrameSeen = true;
                _logger?.LogInformation("WinStream (macOS) 渲染首帧成功：{W}x{H} codec={Codec}",
                    msg.TryGetProperty("width", out var fw) ? fw.GetInt32() : 0,
                    msg.TryGetProperty("height", out var fh) ? fh.GetInt32() : 0,
                    msg.TryGetProperty("codec", out var fc) ? fc.GetString() : "");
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
                break;

            case "decoderLog":
                if (msg.TryGetProperty("message", out var logEl))
                    _logger?.LogInformation("WinStream (macOS) Decoder: {Msg}", logEl.GetString());
                break;

            case "error":
            case "consoleError":
                var err = msg.TryGetProperty("message", out var errEl) ? errEl.GetString() : "解码器错误";
                _logger?.LogWarning("WinStream (macOS) 播放器错误：{Err}", err);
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

    private NSTimer? _noticeAutoHideTimer;

    private void OnNoticeRaised(string notice)
    {
        if (string.IsNullOrWhiteSpace(notice)) return;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            _noticeLabel.StringValue = notice;
            _noticeBanner.Hidden = false;
            _noticeAutoHideTimer?.Invalidate();
            _noticeAutoHideTimer = null;
            if (notice.Contains("分辨率", StringComparison.Ordinal)
                || notice.Contains("显示设置", StringComparison.Ordinal)
                || notice.Contains("虚拟显示器", StringComparison.Ordinal)
                || notice.Contains("虚拟屏", StringComparison.Ordinal))
            {
                _noticeAutoHideTimer = NSTimer.CreateScheduledTimer(4.0, _ =>
                {
                    if (!_detached) _noticeBanner.Hidden = true;
                });
            }
        });
    }

    private void OnNoticeCleared()
    {
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (!_detached) _noticeBanner.Hidden = true;
        });
    }

    private void OnPatchMessage(string json) => _host.PostRawJson(json);
    private void OnCursorMessage(string json) => _host.PostRawJson(json);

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
            ? $"正在发送到远端桌面：{Path.GetFileName(files[0])}"
            : $"正在发送 {files.Count} 个文件到远端桌面…");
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
                    _logger?.LogWarning(ex, "WinStream (macOS) 拖拽文件发送失败：{File}", p);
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
                _logger?.LogWarning("WinStream 未找到独立剪贴板读取进程 {Path}，回退到进程内同步读取", ClipboardReader.HelperPath);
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
                    _logger?.LogWarning(ex, "WinStream 剪贴板读取进程启动失败，将退避重试");
                else
                    _logger?.LogDebug("WinStream 剪贴板读取失败：{Type}", ex.GetType().Name);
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
                        // 超限 / 失败 / 超时时在后台轮询中标记该序号已处理，终止无限拉起子进程循环；用户显式粘贴（force=true）仍可重试。
                        if (!force) _clipboardSync.MarkObserved(count);
                        _retryClipboardAfter = Environment.TickCount64 + (cancelled ? 3000 : 500);
                    }
                    if (cancelled) _logger?.LogInformation("WinStream 剪贴板读取超时，本次同步已跳过");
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
                _logger?.LogWarning(ex, "WinStream (macOS) 剪贴板文件同步失败");
                ShowToast($"剪贴板文件同步失败：{ex.Message}");
            }
            finally
            {
                Interlocked.CompareExchange(ref _clipFileSendCts, null, nextCts);
                nextCts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void OnStatsUpdated(WinStreamStats stats)
    {
        if (_detached) return;
        var codec = _session.ActiveCodec.ToUpperInvariant();
        var mbps = stats.BitrateKbps / 1000.0;
        var linkBadge = $"{stats.TransportMode} {stats.RttMs}ms";
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_detached) return;
            var fps = _decodedFps > 0 ? _decodedFps : (int)Math.Round((double)stats.Fps);
            var prevRtt = _lastRttMs;
            if (prevRtt >= 0) _jitterMs = (int)Math.Round(_jitterMs * 0.7 + Math.Abs(stats.RttMs - prevRtt) * 0.3);
            _lastRttMs = stats.RttMs;
            _lastEncodeMs = stats.EncodeMs;
            _lastWidth = stats.Width;
            _lastHeight = stats.Height;
            _lastFps = fps;
            _lastBitrateKbps = stats.BitrateKbps;
            _lastFecRecovered = stats.FecRecovered;
            _lastLostFrames = stats.LostFrames;
            _lastTelemetryAt = DateTime.Now;

            var hud = $"{stats.Width}×{stats.Height} · {fps} FPS · {mbps:0.1} Mbps · {codec} ({_rendererName}) · {stats.TransportMode}";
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
