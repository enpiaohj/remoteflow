using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RemoteFlow.App.Services;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.P2p;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// Mac 高速画面（硬件编解码 + 内网加密 UDP + WebView2 WebCodecs 硬件解码）会话视图。
/// 严格遵循 RemoteFlow S2 无框沉浸设计：正常连接时画布上方零常驻条（所有画质/快捷键/运维/遥测全部融入标题栏工具条、
/// 质量详情卡片与底部状态栏），仅在缺少 macOS TCC 权限或轻代理可更新时按需展示轻量提示横幅。
/// </summary>
public sealed class MacStreamSessionView : ContentControl, IDisposable
{
    private const string VirtualHost = "remoteflow.macstream";

    private readonly MacStreamSession _session;
    private readonly SessionTabViewModel _viewModel;
    private readonly IDialogService _dialogs;
    private readonly ILogger<MacStreamSessionView> _logger;
    private readonly Action<ConnectionProfile>? _openStandardVncFallback;
    private readonly Func<ConnectionProfile, Task<bool>>? _updateMacAgentAsync;

    private readonly WebView2 _webView;
    private readonly Border _permBanner;
    private readonly TextBlock _permText;
    private readonly Border _updateBanner;
    private readonly TextBlock _updateText;
    private readonly Button _updateNowBtn;
    private readonly Border _toastPill;
    private readonly TextBlock _toastText;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly StreamClipboardSyncTracker _clipboardSync = new();
    private readonly WaveOutAudioPlayer _audioPlayer = new();
    private readonly short[] _audioDecodePcm = new short[WinStreamAudioCodec.FrameInterleavedShorts];
    private readonly TaskCompletionSource<(bool SupportsHevc, int ViewportW, int ViewportH)> _playerReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _connectStarted;
    private bool _playerReady;
    private bool _playerStarted;
    private bool _firstFrameSeen;
    private bool _holdsSharedEnvironment;
    private bool _disposed;
    private bool _updatingAgent;
    private bool _decoderHardware = true;
    private bool _activeHevc;
    private string _transportMode = "TCP";
    private string _rendererName = "WebGL2";
    private int _decodedFps;
    private double _decodeRenderMs;
    private MacStreamStats? _lastStats;

    public MacStreamSessionView(
        MacStreamSession session,
        SessionTabViewModel viewModel,
        IDialogService dialogs,
        ILogger<MacStreamSessionView> logger,
        Action<ConnectionProfile>? openStandardVncFallback = null,
        Func<ConnectionProfile, Task<bool>>? updateMacAgentAsync = null)
    {
        _session = session;
        _viewModel = viewModel;
        _dialogs = dialogs;
        _logger = logger;
        _openStandardVncFallback = openStandardVncFallback;
        _updateMacAgentAsync = updateMacAgentAsync;

        SetResourceReference(TextElement.ForegroundProperty, "Text.Primary");

        _webView = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 13, 16),
            Visibility = Visibility.Hidden,
        };

        // ── 缺少 macOS TCC 权限时的按需引导条（权限完整时完全隐藏） ──
        var warnIcon = new System.Windows.Shapes.Path
        {
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 2, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        warnIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "Ui.Warning");
        warnIcon.SetResourceReference(Shape.FillProperty, "Status.Warning");

        _permText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _permText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

        var permTextRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(warnIcon, Dock.Left);
        permTextRow.Children.Add(warnIcon);
        permTextRow.Children.Add(_permText);

        var openScreenPermBtn = new Button
        {
            Content = "打开 Mac 权限设置",
            FontSize = 11.5,
            MinHeight = 28,
            Padding = new Thickness(12, 3, 12, 3),
            Margin = new Thickness(0, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        openScreenPermBtn.SetResourceReference(StyleProperty, "Button.Secondary");
        openScreenPermBtn.Click += (_, _) => _ = _session.OpenMacPermissionsAsync(accessibility: !_session.AccessibilityGranted && _session.ScreenRecordingGranted);

        var revealAgentBtn = new Button
        {
            Content = "定位代理应用",
            FontSize = 11.5,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "在 Mac 访达中定位 RemoteFlowAgent.app，可直接拖入系统设置权限列表",
        };
        revealAgentBtn.SetResourceReference(StyleProperty, "Button.Secondary");
        revealAgentBtn.Click += (_, _) => _ = _session.RevealMacAgentInFinderAsync();

        var restartPermBtn = new Button
        {
            Content = "重启代理并重连",
            FontSize = 11.5,
            MinHeight = 28,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "授权完成后单击此处，自动重启 Mac 轻代理并重新连接",
        };
        restartPermBtn.SetResourceReference(StyleProperty, "Button.Secondary");
        restartPermBtn.Click += (_, _) => _ = RestartAgentAndReconnectAsync();

        var openVncPermBtn = new Button
        {
            Content = "用 VNC 进去点允许",
            FontSize = 11.5,
            MinHeight = 28,
            Padding = new Thickness(12, 3, 12, 3),
            Margin = new Thickness(0, 2, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        openVncPermBtn.SetResourceReference(StyleProperty, "Button.Primary");
        openVncPermBtn.Click += (_, _) => _openStandardVncFallback?.Invoke(_session.Profile);
        if (_openStandardVncFallback is null) openVncPermBtn.Visibility = Visibility.Collapsed;

        var permActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        permActions.Children.Add(openScreenPermBtn);
        permActions.Children.Add(revealAgentBtn);
        permActions.Children.Add(restartPermBtn);
        permActions.Children.Add(openVncPermBtn);

        var permGrid = new Grid();
        permGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        permGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(permTextRow, 0);
        Grid.SetColumn(permActions, 1);
        permGrid.Children.Add(permTextRow);
        permGrid.Children.Add(permActions);

        _permBanner = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed,
            Child = permGrid,
        };
        _permBanner.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        _permBanner.SetResourceReference(Border.BorderBrushProperty, "Status.Warning");

        // ── Mac 轻代理有新版本时的非阻断提示条（更新完或点稍后完全隐藏） ──
        var infoIcon = new System.Windows.Shapes.Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 1, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        infoIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "Ui.Info");
        infoIcon.SetResourceReference(Shape.FillProperty, "Brand.Default");

        _updateText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _updateText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

        var updateTextRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(infoIcon, Dock.Left);
        updateTextRow.Children.Add(infoIcon);
        updateTextRow.Children.Add(_updateText);

        _updateNowBtn = new Button
        {
            Content = "一键更新代理",
            FontSize = 11.5,
            MinHeight = 26,
            Padding = new Thickness(12, 2, 12, 2),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _updateNowBtn.SetResourceReference(StyleProperty, "Button.Primary");
        _updateNowBtn.Click += (_, _) => _ = UpdateAgentAndReconnectAsync();
        if (_updateMacAgentAsync is null) _updateNowBtn.Visibility = Visibility.Collapsed;

        var dismissUpdateBtn = new Button
        {
            Content = "稍后",
            FontSize = 11.5,
            MinHeight = 26,
            Padding = new Thickness(10, 2, 10, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dismissUpdateBtn.SetResourceReference(StyleProperty, "Button.Secondary");

        var updateActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        updateActions.Children.Add(_updateNowBtn);
        updateActions.Children.Add(dismissUpdateBtn);

        var updateGrid = new Grid();
        updateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        updateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(updateTextRow, 0);
        Grid.SetColumn(updateActions, 1);
        updateGrid.Children.Add(updateTextRow);
        updateGrid.Children.Add(updateActions);

        _updateBanner = new Border
        {
            Padding = new Thickness(14, 6, 14, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed,
            Child = updateGrid,
        };
        _updateBanner.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        _updateBanner.SetResourceReference(Border.BorderBrushProperty, "Brand.Default");
        dismissUpdateBtn.Click += (_, _) => _updateBanner.Visibility = Visibility.Collapsed;

        _toastText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _toastPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(215, 24, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 14, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _toastText,
        };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.Visibility = Visibility.Collapsed;
        };

        var videoArea = new Grid();
        videoArea.Children.Add(_webView);
        videoArea.Children.Add(_toastPill);

        var dock = new DockPanel();
        DockPanel.SetDock(_permBanner, Dock.Top);
        DockPanel.SetDock(_updateBanner, Dock.Top);
        dock.Children.Add(_permBanner);
        dock.Children.Add(_updateBanner);
        dock.Children.Add(videoArea);

        Content = dock;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _clipboardTimer.Tick += (_, _) => TryPushLocalClipboard();
        _clipboardTimer.Start();

        _session.StatsUpdated += OnStatsUpdated;
        _session.PermissionsUpdated += OnPermissionsUpdated;
        _session.ClipboardTextReceived += OnClipboardReceived;
        _session.ClipboardImageReceived += OnClipboardImageReceived;
        _session.FileTransferNoticeReceived += OnFileTransferNoticeReceived;
        _session.AudioPacketReceived += OnAudioPacketReceived;
        _session.CursorShapeReceived += OnCursorShapeReceived;
        _session.TransportUpdated += OnTransportUpdated;
        _session.VideoSizeUpdated += OnVideoSizeUpdated;
        _session.AgentUpdateAvailable += OnAgentUpdateAvailable;
        _session.NoticeRaised += OnNoticeRaised;
        _session.PatchMessageReceived += OnPatchMessageReceived;
        _session.StateChanged += OnMacSessionStateChanged;
        _audioPlayer.SetMuted(_viewModel.IsStreamAudioMuted);
        UpdateHostVisibility(_session.State);

        _viewModel.ActionRequested += OnActionRequested;
        _viewModel.MacCtrlToCmdChanged += OnMacCtrlToCmdChanged;
        _viewModel.MacShortcutRequested += OnMacShortcutRequested;
        _viewModel.MacRestartAgentRequested += OnMacRestartAgentRequested;
        _viewModel.MacOpenStandardVncRequested += OnMacOpenStandardVncRequested;
        _viewModel.StreamAudioMuteChanged += OnStreamAudioMuteChanged;
        _webView.GotFocus += OnWebViewGotFocus;
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && _firstFrameSeen && !_disposed)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (!_disposed && IsVisible) _webView.Focus();
            });
        }
    }

    private void UpdateHostVisibility(ConnectionState state)
    {
        var visibility = state is ConnectionState.Idle or ConnectionState.Connecting ? Visibility.Hidden : Visibility.Visible;
        if (_webView.Visibility != visibility)
        {
            _webView.Visibility = visibility;
        }
    }

    private void OnMacSessionStateChanged(object? sender, Core.Sessions.SessionStateChangedEventArgs e)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateHostVisibility(e.NewState);
            if (e.NewState == ConnectionState.Connected && _playerReady)
                StartWebPlayer();
        });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_connectStarted) return;
        _connectStarted = true;

        try
        {
            await InitializeWebViewAsync();
            var readyTask = _playerReadyTcs.Task;
            var completed = await Task.WhenAny(readyTask, Task.Delay(250));
            if (completed == readyTask && readyTask.IsCompletedSuccessfully)
            {
                var (hevcOk, vpW, vpH) = readyTask.Result;
                _session.PreferHevc = hevcOk;
                if (_viewModel.VncScale != VncScaleMode.Original && vpW >= 960 && vpH >= 540)
                {
                    _session.InitialMaxWidth = vpW;
                    _session.InitialMaxHeight = vpH;
                }
            }

            await _session.ConnectAsync();
            if (_session.State == ConnectionState.Connected && _playerReady)
                StartWebPlayer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化 Mac 高速画面视图失败");
            _viewModel.InterruptionMessage = ex.Message;
            _viewModel.IsInterrupted = true;
        }
    }

    private async Task InitializeWebViewAsync()
    {
        var isolated = Environment.GetEnvironmentVariable(App.IsolatedDataDirectoryVariable);
        var userDataFolder = string.IsNullOrWhiteSpace(isolated)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteFlow", "WebView2")
            : System.IO.Path.Combine(isolated, "WebView2");

        var env = await SharedWebView2Environment.Instance.AcquireAsync(userDataFolder);
        _holdsSharedEnvironment = true;
        if (_disposed)
        {
            ReleaseSharedEnvironment();
            return;
        }

        await _webView.EnsureCoreWebView2Async(env);
        var core = _webView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;

        core.AddWebResourceRequestedFilter($"https://{VirtualHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.WebMessageReceived += OnWebMessageReceived;

        _webView.Source = new Uri($"https://{VirtualHost}/index.html");
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        var file = uri.AbsolutePath.TrimStart('/');
        if (string.IsNullOrEmpty(file)) file = "index.html";

        var (resName, mime) = file switch
        {
            "index.html" => ("RemoteFlow.App.MacStream.index.html", "text/html; charset=utf-8"),
            "player.js" => ("RemoteFlow.App.MacStream.player.js", "application/javascript; charset=utf-8"),
            "decoder-worker.js" => ("RemoteFlow.App.MacStream.decoder-worker.js", "application/javascript; charset=utf-8"),
            _ => (null, null),
        };
        if (resName is null || mime is null) return;

        var stream = typeof(MacStreamSessionView).Assembly.GetManifestResourceStream(resName);
        if (stream is null) return;

        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream, 200, "OK", $"Content-Type: {mime}\r\nCache-Control: no-store");
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
            switch (type)
            {
                case "ready":
                    _playerReady = true;
                    var hevcOk = root.TryGetProperty("supportsHevc", out var shEl) && shEl.GetBoolean();
                    var initVpW = root.TryGetProperty("viewportW", out var vpwEl) && vpwEl.TryGetInt32(out var ivw) ? ivw : 0;
                    var initVpH = root.TryGetProperty("viewportH", out var vphEl) && vphEl.TryGetInt32(out var ivh) ? ivh : 0;
                    _playerReadyTcs.TrySetResult((hevcOk, initVpW, initVpH));
                    if (_session.State == ConnectionState.Connected)
                        StartWebPlayer();
                    break;
                case "viewportLimit":
                    if (_session.State == ConnectionState.Connected
                        && root.TryGetProperty("width", out var lwEl) && lwEl.TryGetInt32(out var limW)
                        && root.TryGetProperty("height", out var lhEl) && lhEl.TryGetInt32(out var limH))
                    {
                        _ = _session.SetViewportLimitAsync(limW, limH);
                    }
                    break;
                case "dropFiles":
                    if (_session.Profile.Vnc.ViewOnly)
                    {
                        ShowToast("仅查看模式不允许向远端传输文件");
                        break;
                    }
                    var paths = new List<string>();
                    if (e.AdditionalObjects is { Count: > 0 } objs)
                    {
                        foreach (var obj in objs)
                        {
                            if (obj is CoreWebView2File f && !string.IsNullOrWhiteSpace(f.Path) && File.Exists(f.Path))
                                paths.Add(f.Path);
                        }
                    }
                    if (paths.Count > 0)
                    {
                        ShowToast(paths.Count == 1 ? $"正在发送到 Mac 桌面：{System.IO.Path.GetFileName(paths[0])}" : $"正在发送 {paths.Count} 个文件到 Mac 桌面…");
                        _ = Task.Run(async () =>
                        {
                            foreach (var p in paths)
                            {
                                if (_disposed) break;
                                await _session.SendFileToRemoteDesktopAsync(p, progress =>
                                    Dispatcher.BeginInvoke(() => { if (!_disposed) ShowToast(progress); })).ConfigureAwait(false);
                            }
                        });
                    }
                    break;
                case "ctrl":
                    if (root.TryGetProperty("data", out var dataEl))
                        _ = _session.SendControlJsonAsync(dataEl.GetRawText());
                    break;
                case "fallbackH264":
                    var reason = root.TryGetProperty("reason", out var rEl) ? rEl.GetString() : "HEVC 解码器不支持或异常";
                    _logger.LogWarning("MacStream 自动回落 H.264：{Reason}", reason);
                    _ = _session.FallbackToH264Async();
                    break;
                case "decoderInfo":
                    if (root.TryGetProperty("hw", out var hwEl))
                        _decoderHardware = hwEl.GetBoolean();
                    if (root.TryGetProperty("fps", out var fpsEl) && fpsEl.TryGetInt32(out var dfps))
                        _decodedFps = dfps;
                    if (root.TryGetProperty("decMs", out var dmsEl) && dmsEl.TryGetDouble(out var dms))
                        _decodeRenderMs = dms;
                    if (root.TryGetProperty("isHevc", out var hevcEl))
                        _activeHevc = hevcEl.GetBoolean();
                    if (root.TryGetProperty("renderer", out var renEl) && !string.IsNullOrEmpty(renEl.GetString()))
                        _rendererName = renEl.GetString()!;
                    Dispatcher.BeginInvoke(PushTelemetryToViewModel);
                    break;
                case "firstFrame":
                    _firstFrameSeen = true;
                    if (IsVisible && !_disposed)
                    {
                        _webView.Focus();
                    }
                    _logger.LogInformation(
                        "MacStream 首帧：{W}×{H} (coded={CodedW}×{CodedH}, expected={ExpW}×{ExpH}, codec={Codec}) scale={Scale} stage={SW}×{SH} canvas={CW}×{CH} dpr={Dpr} renderer={Renderer}",
                        root.TryGetProperty("width", out var fwEl) ? fwEl.GetInt32() : 0,
                        root.TryGetProperty("height", out var fhEl) ? fhEl.GetInt32() : 0,
                        root.TryGetProperty("codedW", out var cdwEl) ? cdwEl.GetInt32() : 0,
                        root.TryGetProperty("codedH", out var cdhEl) ? cdhEl.GetInt32() : 0,
                        root.TryGetProperty("expectedW", out var ewEl) ? ewEl.GetInt32() : 0,
                        root.TryGetProperty("expectedH", out var ehEl) ? ehEl.GetInt32() : 0,
                        root.TryGetProperty("codec", out var cdcEl) ? cdcEl.GetString() : "",
                        root.TryGetProperty("scaleMode", out var smEl) ? smEl.GetString() : "",
                        root.TryGetProperty("stageW", out var stageWEl) ? stageWEl.GetInt32() : 0,
                        root.TryGetProperty("stageH", out var stageHEl) ? stageHEl.GetInt32() : 0,
                        root.TryGetProperty("cssW", out var cwEl) ? cwEl.GetInt32() : 0,
                        root.TryGetProperty("cssH", out var chEl) ? chEl.GetInt32() : 0,
                        root.TryGetProperty("dpr", out var dprEl) ? dprEl.GetDouble() : 1.0,
                        _rendererName);
                    break;
                case "decoderLog":
                    if (root.TryGetProperty("message", out var dlogEl))
                        _logger.LogInformation("MacStream 解码器：{Message}", dlogEl.GetString());
                    break;
                case "error":
                    if (root.TryGetProperty("message", out var msgEl))
                        _logger.LogWarning("MacStream WebCodecs 播放器提示：{Message}", msgEl.GetString());
                    break;
            }
        }
        catch { /* 忽略格式异常 */ }
    }

    private void PushTelemetryToViewModel()
    {
        if (_disposed) return;
        var s = _lastStats;
        var fpsVal = _decodedFps > 0 ? _decodedFps : (s is not null ? (int)Math.Round(s.Fps) : 0);
        _viewModel.UpdateMacTelemetry(
            transportMode: _transportMode,
            isHevc: _activeHevc,
            isHardwareDecode: _decoderHardware,
            rendererName: _rendererName,
            width: s?.Width ?? _session.PixelWidth,
            height: s?.Height ?? _session.PixelHeight,
            fps: fpsVal,
            encodeMs: s?.EncodeMs ?? 0,
            decodeMs: _decodeRenderMs,
            rttMs: s?.RttMs ?? 0,
            bitrateKbps: s?.BitrateKbps ?? 0,
            droppedFrames: s?.DroppedFrames ?? 0,
            udpFecRecovered: _session.UdpFecRecovered,
            udpLostFrames: _session.UdpLostFrames,
            agentVersion: _session.AgentVersion,
            agentBuild: _session.AgentBuild);
    }

    private void OnTransportUpdated(string transportMode, string activeCodec)
    {
        if (_disposed) return;
        _transportMode = transportMode;
        _activeHevc = string.Equals(activeCodec, "hevc", StringComparison.OrdinalIgnoreCase);
        Dispatcher.BeginInvoke(PushTelemetryToViewModel);
    }

    private void OnVideoSizeUpdated(int pixelW, int pixelH)
    {
        if (_disposed || pixelW <= 0 || pixelH <= 0) return;
        Dispatcher.BeginInvoke(() => PostToWeb(new { type = "expectedSize", width = pixelW, height = pixelH }));
    }

    private void StartWebPlayer()
    {
        if (_playerStarted || _disposed || _webView.CoreWebView2 is null) return;
        _playerStarted = true;
        var scale = MapScaleMode(_viewModel.VncScale);
        PostToWeb(new
        {
            type = "start",
            wsUrl = _session.BridgeWebSocketUrl,
            viewOnly = _session.Profile.Vnc.ViewOnly,
            ctrlToCmd = _viewModel.MacCtrlToCmd,
            physicalOriginal = true,
            scaleMode = scale,
            expectedWidth = _session.PixelWidth,
            expectedHeight = _session.PixelHeight,
        });
        PushTelemetryToViewModel();
    }

    private void OnMacCtrlToCmdChanged(bool enabled)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => PostToWeb(new { type = "ctrlToCmd", enabled }));
    }

    private void OnMacShortcutRequested(string code, int mods)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            PostToWeb(new { type = "shortcut", code, mods });
            _webView.Focus();
        });
    }

    private void OnMacRestartAgentRequested() => _ = RestartAgentAndReconnectAsync();

    private void OnMacOpenStandardVncRequested() => _openStandardVncFallback?.Invoke(_session.Profile);

    private void OnAgentUpdateAvailable(string currentBuild, string latestBuild)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            var curLabel = string.IsNullOrWhiteSpace(currentBuild) ? "旧版" : $"v{currentBuild}";
            _updateText.Text = $"Mac 端轻代理有新版本可用（当前 {curLabel} → 最新 v{latestBuild}），包含画质清晰度、专属图标与菜单优化。";
            _updateBanner.Visibility = Visibility.Visible;
        });
    }

    private async Task UpdateAgentAndReconnectAsync()
    {
        if (_disposed || _updatingAgent || _updateMacAgentAsync is null) return;
        _updatingAgent = true;
        try
        {
            _updateNowBtn.IsEnabled = false;
            _updateNowBtn.Content = "正在更新…";
            var ok = await _updateMacAgentAsync(_session.Profile);
            if (_disposed) return;
            if (ok)
            {
                _updateBanner.Visibility = Visibility.Collapsed;
                await Task.Delay(800);
                if (!_disposed && _viewModel.ReconnectCommand.CanExecute(null))
                    _viewModel.ReconnectCommand.Execute(null);
            }
        }
        finally
        {
            _updatingAgent = false;
            if (!_disposed)
            {
                _updateNowBtn.IsEnabled = true;
                _updateNowBtn.Content = "一键更新代理";
            }
        }
    }

    private async Task RestartAgentAndReconnectAsync()
    {
        if (_disposed) return;
        try
        {
            await _session.RestartRemoteAgentAsync();
            await Task.Delay(1400);
            if (!_disposed && _viewModel.ReconnectCommand.CanExecute(null))
                _viewModel.ReconnectCommand.Execute(null);
        }
        catch { /* 忽略关闭期间异常 */ }
    }

    private void OnStatsUpdated(MacStreamStats s)
    {
        if (_disposed) return;
        _lastStats = s;
        Dispatcher.BeginInvoke(PushTelemetryToViewModel);
    }

    private void OnPermissionsUpdated(bool screenOk, bool accessOk)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (screenOk && accessOk)
            {
                _permBanner.Visibility = Visibility.Collapsed;
                return;
            }
            var missing = new List<string>();
            if (!screenOk) missing.Add("“屏幕录制”");
            if (!accessOk) missing.Add("“辅助功能（键鼠控制）”");
            _permText.Text = $"Mac 端尚缺少 {string.Join("与", missing)} 权限。请在 Mac 勾选“RemoteFlowAgent”（位于“应用程序”文件夹），完成后单击“重启代理并重连”。";
            _permBanner.Visibility = Visibility.Visible;
            if (!screenOk)
                PostToWeb(new { type = "placeholder", visible = true, text = "等待在 Mac 上授予“屏幕录制”权限…" });
        });
    }

    private void OnCursorShapeReceived(string b64, int hx, int hy)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => PostToWeb(new { type = "cursor", b64, hx, hy }));
    }

    private void ShowToast(string message)
    {
        if (_disposed) return;
        _toastText.Text = message;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OnWebViewGotFocus(object sender, RoutedEventArgs e) => TryPushLocalClipboard();

    private void TryPushLocalClipboard()
    {
        if (_disposed || !IsVisible || _session.State != ConnectionState.Connected
            || _session.Profile.Vnc.ViewOnly || !_session.Profile.Vnc.ClipboardFromLocal)
            return;
        var (text, png) = _clipboardSync.TryTakeLocalUpdate();
        if (!string.IsNullOrEmpty(text))
            _ = _session.SendClipboardTextAsync(text);
        else if (png is { Length: > 0 })
            _ = _session.SendClipboardImagePngAsync(png);
    }

    private void OnClipboardReceived(string text)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) _clipboardSync.ApplyRemoteText(text);
        });
    }

    private void OnClipboardImageReceived(byte[] png)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) _clipboardSync.ApplyRemoteImagePng(png);
        });
    }

    private void OnFileTransferNoticeReceived(string message)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => ShowToast(message));
    }

    private void OnStreamAudioMuteChanged(bool muted) => _audioPlayer.SetMuted(muted);

    private void OnAudioPacketReceived(ReadOnlyMemory<byte> packet)
    {
        if (_disposed || _audioPlayer.IsMuted) return;
        if (WinStreamAudioCodec.TryDecodeStereoFrame(packet.Span, _audioDecodePcm, out _, out _))
        {
            _audioPlayer.EnqueuePcm(_audioDecodePcm);
        }
    }

    private void OnNoticeRaised(string message)
    {
        if (_disposed) return;
        _logger.LogInformation("MacStream 远端通知：{Message}", message);
    }

    private void OnPatchMessageReceived(string rawJson)
    {
        if (_disposed || string.IsNullOrEmpty(rawJson)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _webView.CoreWebView2 is null) return;
            try { _webView.CoreWebView2.PostWebMessageAsJson(rawJson); }
            catch { }
        });
    }

    private static string MapScaleMode(VncScaleMode mode) => mode switch
    {
        VncScaleMode.Fill => "stretch",
        VncScaleMode.Original => "original",
        _ => "fit",
    };

    private void OnActionRequested(object? sender, SessionAction action)
    {
        if (_disposed) return;
        switch (action)
        {
            case SessionAction.ToggleScaling:
                _session.Profile.Vnc.ScaleMode = _viewModel.VncScale;
                PostToWeb(new { type = "scale", scaleMode = MapScaleMode(_viewModel.VncScale) });
                break;
            case SessionAction.TypeClipboard:
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var text = Clipboard.GetText();
                        if (!string.IsNullOrEmpty(text))
                            _ = _session.SendControlJsonAsync(JsonSerializer.Serialize(new { t = "text", s = text }));
                    }
                }
                catch { }
                break;
            case SessionAction.ReturnFocusToSession:
                _webView.Focus();
                break;
        }
    }

    private void PostToWeb(object payload)
    {
        if (_disposed || _webView.CoreWebView2 is null) return;
        try { _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload)); }
        catch { }
    }

    private void ReleaseSharedEnvironment()
    {
        if (!_holdsSharedEnvironment) return;
        _holdsSharedEnvironment = false;
        SharedWebView2Environment.Instance.Release();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _toastTimer.Stop();
        _clipboardTimer.Stop();
        _audioPlayer.Dispose();
        _webView.GotFocus -= OnWebViewGotFocus;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.PermissionsUpdated -= OnPermissionsUpdated;
        _session.ClipboardTextReceived -= OnClipboardReceived;
        _session.ClipboardImageReceived -= OnClipboardImageReceived;
        _session.FileTransferNoticeReceived -= OnFileTransferNoticeReceived;
        _session.AudioPacketReceived -= OnAudioPacketReceived;
        _session.CursorShapeReceived -= OnCursorShapeReceived;
        _session.TransportUpdated -= OnTransportUpdated;
        _session.VideoSizeUpdated -= OnVideoSizeUpdated;
        _session.AgentUpdateAvailable -= OnAgentUpdateAvailable;
        _session.NoticeRaised -= OnNoticeRaised;
        _session.PatchMessageReceived -= OnPatchMessageReceived;
        _session.StateChanged -= OnMacSessionStateChanged;
        _viewModel.ActionRequested -= OnActionRequested;
        _viewModel.MacCtrlToCmdChanged -= OnMacCtrlToCmdChanged;
        _viewModel.MacShortcutRequested -= OnMacShortcutRequested;
        _viewModel.MacRestartAgentRequested -= OnMacRestartAgentRequested;
        _viewModel.MacOpenStandardVncRequested -= OnMacOpenStandardVncRequested;
        _viewModel.StreamAudioMuteChanged -= OnStreamAudioMuteChanged;
        IsVisibleChanged -= OnIsVisibleChanged;
        PostToWeb(new { type = "stop" });
        try { _webView.Dispose(); } catch { }
        ReleaseSharedEnvironment();
    }
}
