using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RemoteFlow.App.Services;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.WinStream;
using RemoteFlow.Infrastructure.Windows.WinStream;
using RemoteFlow.P2p;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// Windows 高速画面（DXGI 抓屏 + Media Foundation 硬编 + WebView2 WebCodecs 硬解 + Raw Input 游戏鼠标模式）会话视图。
/// 遵循 S2 无白条沉浸设计：仅在切换游戏鼠标模式或远端 3D 应用隐藏光标时在顶部短暂展示半透明提示胶囊。
/// </summary>
public sealed class WinStreamSessionView : ContentControl, IDisposable
{
    private const string VirtualHost = "remoteflow.winstream";

    private readonly WinStreamSession _session;
    private readonly SessionTabViewModel _viewModel;
    private readonly IDialogService _dialogs;
    private readonly ILogger<WinStreamSessionView> _logger;
    private readonly Action<ConnectionProfile>? _openStandardRdpFallback;
    private readonly WebView2 _webView;
    private readonly Win32RawInputCapture _rawInput = new();
    private readonly Win32HardwareKeyboardHook _keyboardHook = new();
    private readonly Border _noticeBanner;
    private readonly TextBlock _noticeBannerText;
    private readonly Button _noticeRdpBtn;
    private bool _noticeIsCaptureBlocked;
    private readonly Border _micDriverBanner;
    private readonly TextBlock _micDriverText;
    private readonly DispatcherTimer _micHandshakeTimer;
    private bool _installingMicDriver;
    private bool _micInstallPromptOpen;
    private readonly Border _toastPill;
    private readonly TextBlock _toastText;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _viewportResizeTimer;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly StreamClipboardSyncTracker _clipboardSync = new();
    private readonly SemaphoreSlim _clipFileSendGate = new(1, 1);
    private CancellationTokenSource? _clipFileSendCts;
    private readonly WaveOutAudioPlayer _audioPlayer = new();
    private readonly WaveInMicCapturer _micCapturer = new();
    private readonly short[] _audioDecodePcm = new short[WinStreamAudioCodec.FrameInterleavedShorts];

    private Window? _hostWindow;
    private HwndSource? _hwndSource;
    private bool _connectStarted;
    private bool _playerReady;
    private readonly TaskCompletionSource<bool> _playerReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _holdsSharedEnvironment;
    private long _lastToggleMs;
    private int _lastVideoWidth;
    private int _lastVideoHeight;
    private bool _firstFrameSeen;
    private bool _playerStarted;
    private readonly DispatcherTimer _firstFrameWatch;
    private bool _disposed;

    /// <summary>启动播放器后若仍未见首帧，给出明确诊断提示并主动补请求关键帧。</summary>
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(8);

    public WinStreamSessionView(
        WinStreamSession session,
        SessionTabViewModel viewModel,
        IDialogService dialogs,
        ILogger<WinStreamSessionView> logger,
        Action<ConnectionProfile>? openStandardRdpFallback = null)
    {
        _session = session;
        _viewModel = viewModel;
        _dialogs = dialogs;
        _openStandardRdpFallback = openStandardRdpFallback;
        _logger = logger;

        SetResourceReference(TextElement.ForegroundProperty, "Text.Primary");

        _webView = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 13, 16),
            // 连接阶段隐藏原生 WebView2（同 RdpSessionView）：避免 HwndHost airspace 盖住 SessionHostView 的统一「正在连接」进度层；
            // 用 Hidden 而非 Collapsed 保留布局尺寸与容器句柄，不阻塞 EnsureCoreWebView2Async 与视口测量。
            Visibility = Visibility.Hidden,
        };

        _toastText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 680,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _toastPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 24, 27, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 7, 16, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 14, 0, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _toastText,
        };

        // 按需警告横幅（UIPI 管理员权限拦截 / 安全桌面等阻断级提醒，正常时完全隐藏）
        _noticeBannerText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _noticeBannerText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

        _noticeRdpBtn = new Button
        {
            Content = "以标准 RDP 打开",
            FontSize = 11.5,
            MinHeight = 26,
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            Visibility = Visibility.Collapsed,
        };
        _noticeRdpBtn.SetResourceReference(StyleProperty, "Button.Primary");
        _noticeRdpBtn.Click += (_, _) => OnWinStreamOpenStandardRdpRequested();

        var dismissBannerBtn = new Button
        {
            Content = "知道了",
            FontSize = 11.5,
            MinHeight = 26,
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
        };
        dismissBannerBtn.SetResourceReference(StyleProperty, "Button.Secondary");

        var bannerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        bannerActions.Children.Add(_noticeRdpBtn);
        bannerActions.Children.Add(dismissBannerBtn);

        var bannerGrid = new Grid();
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_noticeBannerText, 0);
        Grid.SetColumn(bannerActions, 1);
        bannerGrid.Children.Add(_noticeBannerText);
        bannerGrid.Children.Add(bannerActions);

        _noticeBanner = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed,
            Child = bannerGrid,
        };
        _noticeBanner.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        _noticeBanner.SetResourceReference(Border.BorderBrushProperty, "Status.Warning");
        dismissBannerBtn.Click += (_, _) => _noticeBanner.Visibility = Visibility.Collapsed;

        // ── 远程安装虚拟音频驱动程序期间的高辨识度顶部进度条（非阻断，便于用户在远程画面确认 UAC 权限） ──
        _micDriverBanner = RemoteMicUxHelper.CreateInstallingBanner(out _micDriverText);
        _micHandshakeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
        _micHandshakeTimer.Tick += (_, _) => OnMicHandshakeTimeout();

        var videoArea = new Grid();
        videoArea.Children.Add(_webView);
        videoArea.Children.Add(_toastPill);

        var dock = new DockPanel();
        DockPanel.SetDock(_noticeBanner, Dock.Top);
        DockPanel.SetDock(_micDriverBanner, Dock.Top);
        dock.Children.Add(_noticeBanner);
        dock.Children.Add(_micDriverBanner);
        dock.Children.Add(videoArea);
        Content = dock;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.Visibility = Visibility.Collapsed;
        };

        // 窗口拖拽/侧栏展开/全屏切换防抖 350ms 后上报最终物理像素尺寸，驱动虚拟屏对标 RDP 精确贴边自适应。
        _viewportResizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _viewportResizeTimer.Tick += (_, _) =>
        {
            _viewportResizeTimer.Stop();
            ReportContainerPhysicalViewport();
        };

        _firstFrameWatch = new DispatcherTimer { Interval = FirstFrameTimeout };
        _firstFrameWatch.Tick += OnFirstFrameWatchTick;

        // 事件驱动（WM_CLIPBOARDUPDATE）为主 + 1s 轻量兜底，避免高频轮询抢占本机剪贴板锁。
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _clipboardTimer.Tick += (_, _) => TryPushLocalClipboard();
        _clipboardTimer.Start();
        SettingsPageViewModel.SettingsSaved += OnGlobalSettingsSaved;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        IsKeyboardFocusWithinChanged += OnIsKeyboardFocusWithinChanged;
        _webView.GotFocus += OnWebViewGotFocus;
        _webView.LostFocus += OnWebViewLostFocus;
        _webView.SizeChanged += OnWebViewSizeChanged;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        PreviewTextInput += OnPreviewTextInput;

        _rawInput.RelativeMouseSampled += OnRawMouseSampled;
        _rawInput.RawKeySampled += OnRawKeySampled;
        _rawInput.UnlockedBySafety += OnUnlockedBySafety;

        _keyboardHook.HardwareKeySampled += OnHardwareKeySampled;
        _keyboardHook.GameMouseToggleRequested += OnHardwareGameMouseToggleRequested;
        _keyboardHook.ToolbarRevealRequested += OnHardwareToolbarRevealRequested;
        _keyboardHook.RemoteInputsReleaseRequested += OnHardwareRemoteInputsReleaseRequested;

        _viewModel.GameMouseModeRequested += OnGameMouseModeRequested;
        _viewModel.WinStreamOpenStandardRdpRequested += OnWinStreamOpenStandardRdpRequested;
        _viewModel.ActionRequested += OnViewModelActionRequested;
        _viewModel.StreamAudioMuteChanged += OnStreamAudioMuteChanged;
        _viewModel.StreamMicEnabledChanged += OnStreamMicEnabledChanged;
        _viewModel.StreamQualityPersisted += OnStreamQualityChangedToast;
        _viewModel.StreamRefreshRatePersisted += OnStreamRefreshRateChangedToast;
        _viewModel.StreamSingleLayerPersisted += OnStreamSingleLayerChangedToast;
        _viewModel.StreamDisplaySettingsChanged += OnStreamDisplaySettingsChanged;
        _viewModel.StreamDefaultQualityRequested += OnStreamDefaultQualityToast;
        _session.StatsUpdated += OnStatsUpdated;
        _session.VideoSizeChanged += OnVideoSizeChanged;
        _session.RemoteCursorHiddenHintChanged += OnRemoteCursorHiddenHintChanged;
        _session.PatchMessageReceived += OnPatchMessageReceived;
        _session.CursorMessageReceived += OnCursorMessageReceived;
        _session.ClipboardTextReceived += OnClipboardTextReceived;
        _session.ClipboardImageReceived += OnClipboardImageReceived;
        _session.ClipboardFilesReceived += OnClipboardFilesReceived;
        _session.FileTransferNoticeReceived += OnFileTransferNoticeReceived;
        _session.AudioPacketReceived += OnAudioPacketReceived;
        _session.MicStatusChanged += OnMicStatusChanged;
        _session.MicInstallCompleted += OnMicInstallCompleted;
        _session.NoticeRaised += OnNoticeRaised;
        _session.NoticeCleared += OnNoticeCleared;
        _session.StateChanged += OnSessionStateChanged;
        _audioPlayer.SetMuted(_viewModel.IsStreamAudioMuted);
        UpdateHostVisibility(_session.State);
    }

    private void UpdateHostVisibility(ConnectionState state)
    {
        var visibility = state is ConnectionState.Idle or ConnectionState.Connecting ? Visibility.Hidden : Visibility.Visible;
        if (_webView.Visibility != visibility)
        {
            _webView.Visibility = visibility;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindowHooks();

        if (_connectStarted) return;
        _connectStarted = true;

        // 0ms 立即发起会话连接（P2P 延迟打洞 + 画面握手）并与 WebView2 初始化并行：
        // • 会话立刻切入 Connecting，SessionHostView 立即展示与 RDP 完全一致的「正在连接」遮罩与「取消连接」按钮；
        // • WebView2 与 HEVC 探测在打洞期间后台完成，零额外冷启动等待。
        ReportContainerPhysicalViewport();
        var connectTask = _session.ConnectAsync();

        try
        {
            var isolated = Environment.GetEnvironmentVariable(App.IsolatedDataDirectoryVariable);
            var userDataFolder = string.IsNullOrWhiteSpace(isolated)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteFlow", "WebView2")
                : Path.Combine(isolated, "WebView2");

            var env = await SharedWebView2Environment.Instance.AcquireAsync(userDataFolder);
            if (_disposed)
            {
                SharedWebView2Environment.Instance.Release();
                return;
            }
            _holdsSharedEnvironment = true;

            await _webView.EnsureCoreWebView2Async(env);
            if (_disposed || _webView.CoreWebView2 is null) return;

            var core = _webView.CoreWebView2;
            SharedWebView2Environment.ApplyLockedDownSettings(core.Settings, _logger);

            core.AddWebResourceRequestedFilter($"https://{VirtualHost}/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.Navigate($"https://{VirtualHost}/index.html");

            await connectTask;
            if (_playerReady && !_disposed && _session.State == ConnectionState.Connected)
            {
                StartPlayer();
            }
            else if (!_disposed && _session.State == ConnectionState.Connected)
            {
                _logger.LogWarning("WinStream 播放器 ready 未到达（连接已建立），等待 ready 后自动启动播放器");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "初始化 Windows 高速画面 WebView2 视图失败");
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ExitGameMouseMode(null);
        DetachHostWindowHooks();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncKeyboardHookActiveState();
        if (e.NewValue is false)
        {
            _keyboardHook.SetViewportFocused(false);
            ExitGameMouseMode(null);
        }
        else if (e.NewValue is true && _firstFrameSeen && !_disposed)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!_disposed && IsVisible)
                {
                    _webView.Focus();
                    _keyboardHook.SetViewportFocused(true);
                }
            });
        }
    }

    private void OnIsKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && IsVisible)
        {
            _keyboardHook.SetViewportFocused(true);
        }
        else if (!ShouldKeepViewportFocusOnWpfTransition())
        {
            _keyboardHook.SetViewportFocused(false);
        }
    }

    private void OnWebViewGotFocus(object sender, RoutedEventArgs e)
    {
        _keyboardHook.SetViewportFocused(IsVisible);
        TryPushLocalClipboard();
    }

    private void TryPushLocalClipboard(bool force = false)
    {
        if (_disposed || !IsVisible || _session.State != ConnectionState.Connected || _session.Profile.Vnc.ViewOnly)
            return;
        var isForeground = _hostWindow?.IsActive == true;
        var (text, png, files) = _clipboardSync.TryTakeLocalUpdate(force, isForeground);
        if (files is { Count: > 0 })
        {
            StartClipboardFileSend(files);
        }
        else if (!string.IsNullOrEmpty(text))
            _ = _session.SendClipboardTextAsync(text);
        else if (png is { Length: > 0 })
            _ = _session.SendClipboardImagePngAsync(png);
    }

    private void StartClipboardFileSend(IReadOnlyList<string> files)
    {
        var prev = Interlocked.Exchange(ref _clipFileSendCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        var ct = _clipFileSendCts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _clipFileSendGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _session.SendClipboardFilesAsync(files, p => Dispatcher.BeginInvoke(() => { if (!_disposed) ShowToast(p); }), ct).ConfigureAwait(false);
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
                _logger.LogWarning(ex, "WinStream 剪贴板文件同步失败");
                _ = Dispatcher.BeginInvoke(() => { if (!_disposed) ShowToast($"剪贴板文件同步失败：{ex.Message}"); });
            }
        }, CancellationToken.None);
    }

    private void OnClipboardFilesReceived(IReadOnlyList<string> paths)
    {
        if (_disposed || paths.Count == 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            // 文件批次可能耗时数秒，用户期间可能已切到其他标签准备粘贴：允许后台完成的文件正常写入本机剪贴板。
            if (_disposed) return;
            if (_clipboardSync.ApplyRemoteFiles(paths))
            {
                ShowToast(paths.Count == 1
                    ? $"已从远端同步文件“{Path.GetFileName(paths[0])}”到本机剪贴板，可直接粘贴。"
                    : $"已从远端同步 {paths.Count} 个文件到本机剪贴板，可直接粘贴。");
            }
            else
            {
                ShowToast("本机剪贴板正被其他程序占用，远端文件写入失败，请重试复制。");
            }
        });
    }

    private void OnClipboardTextReceived(string text)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => { if (!_disposed && IsVisible) _clipboardSync.ApplyRemoteText(text); });
    }

    private void OnClipboardImageReceived(byte[] png)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => { if (!_disposed && IsVisible) _clipboardSync.ApplyRemoteImagePng(png); });
    }

    private void OnFileTransferNoticeReceived(string message)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => { if (!_disposed) ShowToast(message); });
    }

    private void OnStreamAudioMuteChanged(bool muted)
    {
        _audioPlayer.SetMuted(muted);
        if (!_disposed && IsVisible)
        {
            ShowToast(muted ? "已静音远端桌面声音" : "已开启远端桌面声音");
        }
    }

    private void OnStreamMicEnabledChanged(bool enabled)
    {
        if (_disposed) return;
        if (!enabled)
        {
            var wasActive = _viewModel.IsStreamMicEnabled;
            _micHandshakeTimer.Stop();
            _micCapturer.Stop();
            _ = _session.SetMicEnabledAsync(false);
            _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
            if (wasActive)
                ShowToast("已关闭本地麦克风重定向。");
            return;
        }

        if (_installingMicDriver)
        {
            ShowToast("正在安装虚拟音频驱动程序，请在远程画面中完成管理员身份验证。", durationSeconds: 5.0);
            return;
        }

        if (_session.State != ConnectionState.Connected)
        {
            _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
            ShowToast("当前会话未连接，无法启用麦克风重定向。");
            return;
        }

        var (ok, err) = _micCapturer.Start(pkt => _ = _session.SendMicAudioPacketAsync(pkt));
        if (!ok)
        {
            _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
            _ = _dialogs.ShowMessageAsync(
                RemoteMicUxHelper.LocalMicErrorTitle,
                err ?? "无法访问本地默认音频输入设备。",
                DialogKind.Warning);
            return;
        }

        _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Connecting);
        _micHandshakeTimer.Stop();
        _micHandshakeTimer.Start();
        _ = _session.SetMicEnabledAsync(true);
    }

    private void OnMicHandshakeTimeout()
    {
        _micHandshakeTimer.Stop();
        if (_disposed || _viewModel.MicPhase != SessionTabViewModel.StreamMicPhase.Connecting) return;
        _micCapturer.Stop();
        _ = _session.SetMicEnabledAsync(false);
        _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
        _ = _dialogs.ShowMessageAsync(
            RemoteMicUxHelper.MicUnsupportedTitle,
            RemoteMicUxHelper.BuildLegacyRemoteMessage(isMac: false),
            DialogKind.Warning);
    }

    private void OnMicStatusChanged(bool ready, bool canInstall, string deviceName, string message)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => _ = HandleMicStatusChangedAsync(ready, canInstall, deviceName, message));
    }

    private async Task HandleMicStatusChangedAsync(bool ready, bool canInstall, string deviceName, string message)
    {
        if (_disposed) return;
        _micHandshakeTimer.Stop();
        if (ready)
        {
            _micDriverBanner.Visibility = Visibility.Collapsed;
            _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Active);
            var devLabel = string.IsNullOrWhiteSpace(deviceName) ? "虚拟音频输入设备" : deviceName;
            ShowToast($"麦克风重定向已启用，远程默认音频输入设备已切换为“{devLabel}”。", durationSeconds: 3.5);
            return;
        }

        _micCapturer.Stop();
        _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
        if (canInstall)
        {
            if (_micInstallPromptOpen || _installingMicDriver) return;
            _micInstallPromptOpen = true;
            try
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    RemoteMicUxHelper.InstallDialogTitle,
                    RemoteMicUxHelper.BuildInstallPromptMessage(isMac: false),
                    RemoteMicUxHelper.InstallConfirmButtonText);
                if (confirmed && !_disposed)
                    TriggerInstallVirtualMicDriver();
            }
            finally
            {
                _micInstallPromptOpen = false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(message))
        {
            await _dialogs.ShowMessageAsync(
                RemoteMicUxHelper.MicUnsupportedTitle,
                message,
                DialogKind.Warning);
        }
    }

    private void TriggerInstallVirtualMicDriver()
    {
        if (_disposed || _installingMicDriver || _session.State != ConnectionState.Connected) return;
        _installingMicDriver = true;
        _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.InstallingDriver);
        _micDriverText.Text = RemoteMicUxHelper.BuildInstallingBannerText(isMac: false);
        _micDriverBanner.Visibility = Visibility.Visible;
        _ = _session.RequestInstallVirtualMicAsync();
    }

    private void OnMicInstallCompleted(bool ok, string deviceName, string message)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => _ = HandleMicInstallCompletedAsync(ok, deviceName, message));
    }

    private async Task HandleMicInstallCompletedAsync(bool ok, string deviceName, string message)
    {
        if (_disposed) return;
        _installingMicDriver = false;
        _micDriverBanner.Visibility = Visibility.Collapsed;
        _viewModel.SetStreamMicPhase(SessionTabViewModel.StreamMicPhase.Off);
        if (ok)
        {
            var devLabel = string.IsNullOrWhiteSpace(deviceName) ? "VB-CABLE" : deviceName;
            ShowToast($"虚拟音频驱动程序“{devLabel}”已安装，正在启用麦克风重定向…", durationSeconds: 3.5);
            OnStreamMicEnabledChanged(true);
            return;
        }

        if (RemoteMicUxHelper.IsUserCanceledMessage(message))
        {
            ShowToast("已取消安装虚拟音频驱动程序。");
            return;
        }

        var kind = RemoteMicUxHelper.IsRebootRequiredMessage(message) ? DialogKind.Info : DialogKind.Warning;
        await _dialogs.ShowMessageAsync(
            RemoteMicUxHelper.DriverInstallResultTitle,
            string.IsNullOrWhiteSpace(message) ? "虚拟音频驱动程序安装未完成。" : message,
            kind);
    }

    private void OnStreamQualityChangedToast(ConnectionProfile _, string __)
    {
        if (!_disposed && IsVisible)
        {
            ShowToast($"画质已切换为「{_viewModel.WinStreamQualityLabel}」（已记住本设备默认）");
        }
    }

    private void OnStreamRefreshRateChangedToast(ConnectionProfile _, int fps)
    {
        if (!_disposed && IsVisible)
        {
            var label = fps > 0 ? $"{fps} Hz" : "自动";
            ShowToast($"刷新率已切换为 {label}");
        }
    }

    private void OnStreamSingleLayerChangedToast(ConnectionProfile _, bool enabled)
    {
        if (!_disposed && IsVisible)
        {
            ShowToast(enabled
                ? "已开启单层真彩模式"
                : "已恢复无损静态文字层");
        }
    }

    private void OnStreamDisplaySettingsChanged()
    {
        if (_disposed || !IsVisible) return;
        if (_viewModel.StreamAdaptResolution)
        {
            ReportContainerPhysicalViewport(sendAdaptCommand: true);
        }
        else if (_viewModel.StreamDisplayScalePercent > 0)
        {
            _ = _session.SetDisplayScaleOnlyAsync(_viewModel.StreamDisplayScalePercent / 100.0);
        }
        else
        {
            _ = _session.SetDisplayScaleOnlyAsync(0);
        }
        var scaleLabel = _viewModel.StreamDisplayScalePercent > 0
            ? $"{_viewModel.StreamDisplayScalePercent}%"
            : (_viewModel.ResolvedAutoDisplayScalePercent > 0 ? $"自动（{_viewModel.ResolvedAutoDisplayScalePercent}%）" : "自动");
        if (!_viewModel.StreamAdaptResolution)
        {
            ShowToast(_viewModel.StreamDisplayScalePercent > 0
                ? $"保持远程默认分辨率，正在将缩放设为 {scaleLabel}…"
                : "已切换为使用远程默认分辨率，正在恢复远程显示设置…");
        }
        else if (RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(_viewModel.StreamResolutionPreset, out var pw, out var ph))
            ShowToast($"正在将远程显示分辨率设为 {pw} × {ph}，缩放 {scaleLabel}…");
        else
            ShowToast($"正在匹配客户端窗口分辨率，缩放 {scaleLabel}…");
    }

    private void OnStreamDefaultQualityToast(bool isWin, string _)
    {
        if (isWin && !_disposed && IsVisible)
        {
            ShowToast($"已将「{_viewModel.WinStreamQualityLabel}」设为新高速设备默认画质");
        }
    }

    private void OnAudioPacketReceived(ReadOnlyMemory<byte> packet)
    {
        if (_disposed || _audioPlayer.IsMuted) return;
        if (WinStreamAudioCodec.TryDecodeStereoFrame(packet.Span, _audioDecodePcm, out _, out _))
        {
            _audioPlayer.EnqueuePcm(_audioDecodePcm);
        }
    }

    private void OnWebViewLostFocus(object sender, RoutedEventArgs e)
    {
        if (!ShouldKeepViewportFocusOnWpfTransition())
        {
            _keyboardHook.SetViewportFocused(false);
        }
    }

    /// <summary>
    /// 解决 WPF WebView2 (HwndHost) 焦点黑洞：Chromium 子窗口接管键盘焦点或点击非输入型标题栏按钮时，
    /// WPF 常触发 LostFocus/IsKeyboardFocusWithinChanged(false)，若直接关闭 _keyboardHook 会导致
    /// nativeKeyboard=true 与 hook 失活叠加形成全键盘无响应；仅在窗口失焦、切换页签或聚焦真实文本输入控件时释放。
    /// </summary>
    private bool ShouldKeepViewportFocusOnWpfTransition()
    {
        if (_disposed || !IsVisible || _session.State != ConnectionState.Connected) return false;
        if (_rawInput.IsLocked) return true;
        if (_hwndSource is null || GetForegroundWindow() != _hwndSource.Handle) return false;
        var focused = Keyboard.FocusedElement;
        if (focused is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or ComboBox or MenuItem)
            return false;
        return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private void SyncKeyboardHookActiveState()
    {
        var active = !_disposed
                     && IsVisible
                     && _session.State == ConnectionState.Connected
                     && !_session.Profile.Vnc.ViewOnly;
        _keyboardHook.SetSessionActive(active);
        if (_hostWindow is not null)
        {
            _keyboardHook.SetFullScreen(_hostWindow.WindowStyle == WindowStyle.None);
        }
    }

    private void OnHardwareKeySampled(ushort scanCode, bool isExtended, bool isKeyUp)
        => _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp);

    private void OnHardwareGameMouseToggleRequested()
        => Dispatcher.BeginInvoke(() => OnGameMouseModeRequested(!_rawInput.IsLocked));

    private void OnHardwareToolbarRevealRequested()
        => (_hostWindow as MainWindow)?.RequestToolbarReveal();

    private void OnHardwareRemoteInputsReleaseRequested()
        => _session.ReleaseAllInputs();

    private void OnWebViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewportResizeTimer.Stop();
        _viewportResizeTimer.Start();
    }

    /// <summary>
    /// 上报主控端 WebView 容器真实物理像素尺寸（如窗口 1920×930、全屏 1920×1080）供虚拟显示器 1:1 自适应；
    /// 刻意不用播放器按旧 16:10 画面等比裁出的 canvas 尺寸（1488×930），避免虚拟屏被越缩越小。
    /// </summary>
    private void ReportContainerPhysicalViewport(bool sendAdaptCommand = false)
    {
        if (_disposed || _webView.ActualWidth < 100 || _webView.ActualHeight < 100) return;
        var dpi = VisualTreeHelper.GetDpi(_webView);
        var physW = ((int)Math.Floor(_webView.ActualWidth * dpi.DpiScaleX)) & ~1;
        var physH = ((int)Math.Floor(_webView.ActualHeight * dpi.DpiScaleY)) & ~1;
        var (targetW, targetH) = RemoteFlow.Core.MacStream.MacStreamProtocol.TryParseResolutionPreset(_viewModel.StreamResolutionPreset, out var presetW, out var presetH)
            ? (presetW, presetH)
            : (physW, physH);
        var autoScalePct = RemoteFlow.Core.MacStream.MacStreamProtocol.ResolveOptimalDisplayScalePercent(targetW, targetH, physW, physH, dpi.DpiScaleX);
        _viewModel.ResolvedAutoDisplayScalePercent = autoScalePct;
        var effectiveScalePct = _viewModel.StreamDisplayScalePercent > 0 ? _viewModel.StreamDisplayScalePercent : autoScalePct;
        if (targetW >= 640 && targetH >= 480)
        {
            if (sendAdaptCommand && _viewModel.StreamAdaptResolution)
                _ = _session.SetAdaptResolutionAsync(true, targetW, targetH, effectiveScalePct / 100.0);
            else
                _ = _session.SetClientViewportAsync(targetW, targetH, effectiveScalePct / 100.0);
        }
    }

    // Raw Input 键盘事件去重记录：游戏模式下 WPF PreviewKey 兜底转发时避免与 Raw Input 双发。
    private int _lastRawKeyScan;
    private bool _lastRawKeyExt;
    private bool _lastRawKeyUp;
    private long _lastRawKeyTicks;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.G
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            e.Handled = true;
            OnGameMouseModeRequested(!_rawInput.IsLocked);
            return;
        }

        if (_session.Profile.Vnc.ViewOnly || _disposed) return;
        if (_keyboardHook.IsActive) return;

        // 键盘兜底转发：焦点在 WPF 控件树时网页收不到键盘事件（游戏窗口场景下表现为键鼠移动有、按键无）。
        // 中文输入法激活时 e.Key 会变成 Key.ImeProcessed，必须解包 e.ImeProcessedKey 才能拿到真实物理扫描码。
        var actualKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (TryMapWpfKeyToScanCode(actualKey, out var scanCode, out var isExtended))
        {
            if (_rawInput.IsLocked)
            {
                e.Handled = true;
                if (IsDuplicateOfRecentRawKey(scanCode, isExtended, isKeyUp: false)) return;
                _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp: false);
            }
            else if (_session.State == ConnectionState.Connected && IsVisible)
            {
                e.Handled = true;
                _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp: false);
            }
        }
        else if (_rawInput.IsLocked)
        {
            // 锁定期间屏蔽本地 WPF 焦点控件（如 Space/Enter/Alt 误触标题栏按钮）。
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_session.Profile.Vnc.ViewOnly || _disposed) return;
        if (_keyboardHook.IsActive) return;
        var actualKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (!TryMapWpfKeyToScanCode(actualKey, out var scanCode, out var isExtended)) return;

        if (_rawInput.IsLocked)
        {
            e.Handled = true;
            if (IsDuplicateOfRecentRawKey(scanCode, isExtended, isKeyUp: true)) return;
            _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp: true);
        }
        else if (_session.State == ConnectionState.Connected && IsVisible)
        {
            e.Handled = true;
            _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp: true);
        }
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_session.Profile.Vnc.ViewOnly || _disposed || _rawInput.IsLocked || _keyboardHook.IsActive) return;
        if (_session.State != ConnectionState.Connected || !IsVisible) return;
        if (!string.IsNullOrEmpty(e.Text))
        {
            e.Handled = true;
            _ = _session.SendUnicodeTextAsync(e.Text);
        }
    }

    private bool IsDuplicateOfRecentRawKey(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        return scanCode == _lastRawKeyScan
               && isExtended == _lastRawKeyExt
               && isKeyUp == _lastRawKeyUp
               && Environment.TickCount64 - _lastRawKeyTicks < 80;
    }

    private static bool TryMapWpfKeyToScanCode(Key key, out ushort scanCode, out bool isExtended)
    {
        scanCode = 0;
        isExtended = false;
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return false;
        var mapped = MapVirtualKeyW((uint)vk, 4 /* MAPVK_VK_TO_VSC_EX */);
        if (mapped == 0) return false;
        if ((mapped & 0xFF00) != 0)
        {
            isExtended = true;
            scanCode = (ushort)(mapped & 0xFF);
        }
        else
        {
            scanCode = (ushort)mapped;
        }
        return scanCode != 0;
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    private void OnGameMouseModeRequested(bool enable)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnGameMouseModeRequested(enable));
            return;
        }

        // 去抖：WPF PreviewKeyDown 与 WebView2 DOM 两条路径都拦截 Ctrl+Alt+G，同一次按键可能先后送达两次
        // toggle（第二次读到已锁定又执行退出 →「闪一下即退」）。350ms 内的重复 toggle 一律忽略。
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastToggleMs) < 350) return;
        Volatile.Write(ref _lastToggleMs, now);

        if (enable && _session.Profile.Vnc.ViewOnly)
        {
            ShowToast("仅查看模式不支持键鼠操作");
            return;
        }

        if (enable)
            EnterGameMouseMode();
        else
            ExitGameMouseMode("已退出游戏鼠标模式");
    }

    private void EnterGameMouseMode()
    {
        if (_session.State != ConnectionState.Connected || !IsVisible)
        {
            ShowToast("会话未连接，无法进入游戏鼠标模式");
            return;
        }
        AttachHostWindowHooks();
        if (_hwndSource is null)
        {
            ShowToast("进入游戏鼠标模式失败：窗口句柄未就绪");
            return;
        }

        var topLeft = _webView.PointToScreen(new Point(0, 0));
        var bottomRight = _webView.PointToScreen(new Point(_webView.ActualWidth, _webView.ActualHeight));

        if (_rawInput.EnterGameMode((int)topLeft.X, (int)topLeft.Y, (int)bottomRight.X, (int)bottomRight.Y))
        {
            // 游戏模式下保持 _keyboardHook 锁定态启用：
            // 1) Ctrl+Alt+G 始终即时响应（依赖真实 GetAsyncKeyState，零焦点丢修饰键）；
            // 2) 游戏按键走纯净硬件扫描码直通并消费本地消息，防止 Ctrl+Esc 弹出本地开始菜单打断游戏！
            // 3) OnRawKeySampled 在 hook 激活时跳过重复发送，零双发。
            _keyboardHook.SetPaused(false);
            _keyboardHook.SetGameMouseLocked(true);
            _session.SetMouseMode(WinStreamMouseMode.GameRelative);
            _ = _session.NotifyGameModeActiveAsync(true);
            PostToPlayer(new { type = "gameMouse", enabled = true });
            _viewModel.SetGameMouseModeVisual(true);
            _webView.Focus();
            ShowToast("已进入游戏鼠标模式（Raw Input 相对位移）· 按 Ctrl+Alt+G 退出");
        }
        else
        {
            ShowToast("进入游戏鼠标模式失败：指针锁定被其他程序占用或窗口状态不支持");
        }
    }

    private void ExitGameMouseMode(string? toastMessage)
    {
        var wasLocked = _rawInput.IsLocked || _viewModel.IsGameMouseMode;
        _rawInput.ExitGameMode(null);
        _keyboardHook.SetGameMouseLocked(false);
        _keyboardHook.SetPaused(false);
        _session.SetMouseMode(WinStreamMouseMode.DesktopAbsolute);
        _ = _session.NotifyGameModeActiveAsync(false);
        PostToPlayer(new { type = "gameMouse", enabled = false });
        _viewModel.SetGameMouseModeVisual(false);
        if (IsVisible) _webView.Focus();
        if (wasLocked && !string.IsNullOrEmpty(toastMessage))
        {
            ShowToast(toastMessage);
        }
    }

    private void OnUnlockedBySafety(string reason)
    {
        // 同步刷新切换去抖时间戳并解除 hook 锁定态：防止 Ctrl+Alt+G 同时经过 WM_INPUT 与 WH_KEYBOARD_LL 造成“刚退出又重进”。
        Volatile.Write(ref _lastToggleMs, Environment.TickCount64);
        _keyboardHook.SetGameMouseLocked(false);
        Dispatcher.BeginInvoke(() =>
        {
            _keyboardHook.SetPaused(false);
            _session.SetMouseMode(WinStreamMouseMode.DesktopAbsolute);
            _ = _session.NotifyGameModeActiveAsync(false);
            PostToPlayer(new { type = "gameMouse", enabled = false });
            _viewModel.SetGameMouseModeVisual(false);
            ShowToast($"已自动退出游戏鼠标模式（{reason}）");
        });
    }

    private void OnRawMouseSampled(short dx, short dy, byte mask, byte edge, short wheel)
        => _session.SendRelativeMouseDelta(dx, dy, mask, edge, wheel);

    private void OnRawKeySampled(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (_keyboardHook.IsActive) return;
        _lastRawKeyScan = scanCode;
        _lastRawKeyExt = isExtended;
        _lastRawKeyUp = isKeyUp;
        _lastRawKeyTicks = Environment.TickCount64;
        _session.SendKeyboardEvent(scanCode, isExtended, isKeyUp);
    }

    private void OnVideoSizeChanged(int width, int height)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_playerReady && width > 0 && height > 0)
            {
                _lastVideoWidth = width;
                _lastVideoHeight = height;
                PostToPlayer(new { type = "expectedSize", width, height });
            }
        });

    private void OnStatsUpdated(WinStreamStats stats)
        => Dispatcher.BeginInvoke(() =>
        {
            _viewModel.UpdateWinStreamTelemetry(stats);
            if (_playerReady && stats.Width > 0 && stats.Height > 0
                && (stats.Width != _lastVideoWidth || stats.Height != _lastVideoHeight))
            {
                _lastVideoWidth = stats.Width;
                _lastVideoHeight = stats.Height;
                PostToPlayer(new { type = "expectedSize", width = stats.Width, height = stats.Height });
            }
        });

    private void OnNoticeRaised(string notice)
        => Dispatcher.BeginInvoke(() =>
        {
            var isCaptureBlocked = notice.Contains("RDP", StringComparison.OrdinalIgnoreCase)
                || notice.Contains("锁屏", StringComparison.Ordinal)
                || notice.Contains("安全桌面", StringComparison.Ordinal)
                || notice.Contains("息屏", StringComparison.Ordinal);
            if (isCaptureBlocked
                || notice.Contains("UIPI", StringComparison.OrdinalIgnoreCase)
                || notice.Contains("管理员", StringComparison.Ordinal))
            {
                _noticeIsCaptureBlocked = isCaptureBlocked;
                _noticeBannerText.Text = notice;
                _noticeRdpBtn.Visibility = isCaptureBlocked && _openStandardRdpFallback is not null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                _noticeBanner.Visibility = Visibility.Visible;
            }
            else
            {
                ShowToast(notice);
            }
        });

    private void OnNoticeCleared()
        => Dispatcher.BeginInvoke(() =>
        {
            if (_noticeIsCaptureBlocked)
            {
                _noticeIsCaptureBlocked = false;
                _noticeBanner.Visibility = Visibility.Collapsed;
            }
        });

    private void OnPatchMessageReceived(string rawJson)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_playerReady) return;
            try { _webView.CoreWebView2?.PostWebMessageAsJson(rawJson); }
            catch { }
        });

    private void OnCursorMessageReceived(string rawJson)
        => Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_playerReady) return;
            try { _webView.CoreWebView2?.PostWebMessageAsJson(rawJson); }
            catch { }
        });

    private void OnRemoteCursorHiddenHintChanged(bool hidden)
    {
        if (!hidden || _rawInput.IsLocked) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_rawInput.IsLocked && IsVisible)
            {
                ShowToast("检测到远程应用隐藏光标 · 按 Ctrl+Alt+G 锁定游戏鼠标");
            }
        });
    }

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateHostVisibility(e.NewState);
            SyncKeyboardHookActiveState();
            if (e.NewState == ConnectionState.Connected && _playerReady)
            {
                StartPlayer();
            }
        });
        if (e.NewState is ConnectionState.Disconnected or ConnectionState.Failed or ConnectionState.Closed)
        {
            Dispatcher.BeginInvoke(() => ExitGameMouseMode(null));
        }
    }

    private const int WmClipboardUpdate = 0x031D;
    private bool _clipboardListenerAdded;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private void AttachHostWindowHooks()
    {
        var win = Window.GetWindow(this);
        if (win is null || ReferenceEquals(win, _hostWindow)) return;
        DetachHostWindowHooks();

        _hostWindow = win;
        _hostWindow.Activated += OnHostWindowActivated;
        _hostWindow.Deactivated += OnHostWindowDeactivated;
        _hostWindow.StateChanged += OnHostWindowStateChanged;
        _hwndSource = PresentationSource.FromVisual(win) as HwndSource;
        if (_hwndSource is not null)
        {
            _hwndSource.AddHook(WndProcHook);
            _clipboardListenerAdded = AddClipboardFormatListener(_hwndSource.Handle);
            _rawInput.AttachWindow(_hwndSource.Handle);
            _keyboardHook.AttachWindow(_hwndSource.Handle);
            SyncKeyboardHookActiveState();
            if (_playerReady)
            {
                PostToPlayer(new { type = "nativeKeyboard", enabled = _keyboardHook.IsInstalled });
            }
        }
    }

    private void DetachHostWindowHooks()
    {
        if (_hwndSource is not null)
        {
            if (_clipboardListenerAdded)
            {
                try { RemoveClipboardFormatListener(_hwndSource.Handle); } catch { }
                _clipboardListenerAdded = false;
            }
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow = null;
        }
        _rawInput.DetachWindow();
        _keyboardHook.DetachWindow();
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        if (!_disposed && IsVisible)
            TryPushLocalClipboard();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        _keyboardHook.SetViewportFocused(false);
        ExitGameMouseMode("窗口失去焦点");
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e)
    {
        _keyboardHook.SetFullScreen(_hostWindow?.WindowStyle == WindowStyle.None);
        if (_hostWindow?.WindowState == WindowState.Minimized)
        {
            _keyboardHook.SetViewportFocused(false);
            ExitGameMouseMode(null);
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && !_disposed)
            Dispatcher.BeginInvoke(() => TryPushLocalClipboard());
        if (_rawInput.ProcessWindowMessage(msg, wParam, lParam))
            handled = true;
        return IntPtr.Zero;
    }

    private void ShowToast(string message, double durationSeconds = 2.5)
    {
        if (_disposed) return;
        _toastText.Text = message;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(durationSeconds);
        _toastTimer.Start();
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_webView.CoreWebView2 is null) return;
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
        if (resName is null || mime is null)
        {
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }

        var stream = typeof(WinStreamSessionView).Assembly.GetManifestResourceStream(resName);
        if (stream is null)
        {
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }

        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream, 200, "OK", $"Content-Type: {mime}\r\nCache-Control: no-store");
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            if (!doc.RootElement.TryGetProperty("type", out var tProp)) return;
            var msgType = tProp.GetString();
            if (string.Equals(msgType, "ready", StringComparison.Ordinal))
            {
                _playerReady = true;
                var supportsHevc = doc.RootElement.TryGetProperty("supportsHevc", out var rhe) && rhe.ValueKind == JsonValueKind.True;
                _ = _session.SetPreferHevcAsync(supportsHevc);
                _playerReadyTcs.TrySetResult(true);
                var readyVw = doc.RootElement.TryGetProperty("viewportW", out var rvw) ? rvw.GetInt32() : 0;
                var readyVh = doc.RootElement.TryGetProperty("viewportH", out var rvh) ? rvh.GetInt32() : 0;
                // 优先以 WPF 容器精确物理像素上报虚拟屏目标尺寸（避免 player.js DPR 上限截断导致细黑边）。
                if (_webView.ActualWidth >= 100 && _webView.ActualHeight >= 100)
                {
                    ReportContainerPhysicalViewport();
                }
                else if (readyVw > 0 && readyVh > 0)
                {
                    _ = _session.SetClientViewportAsync(readyVw, readyVh);
                }
                _logger.LogInformation("WinStream 播放器 ready：viewport={W}x{H} supportsHevc={Hevc} probe=[{Probe}]",
                    readyVw,
                    readyVh,
                    supportsHevc,
                    doc.RootElement.TryGetProperty("hevcProbe", out var hp) ? hp.GetString() : "");
                // 仅在非 1:1 模式（等比适应/拉伸）才把视口上限发给被控端缩编；1:1 原始模式传 0 保持原生分辨率不缩编。
                if (_viewModel.VncScale != VncScaleMode.Original && readyVw > 0 && readyVh > 0)
                {
                    _ = _session.SetViewportLimitAsync(readyVw, readyVh);
                }
                else
                {
                    _ = _session.SetViewportLimitAsync(0, 0);
                }
                if (_session.State == ConnectionState.Connected)
                {
                    StartPlayer();
                }
            }
            else if (string.Equals(msgType, "firstFrame", StringComparison.Ordinal))
            {
                // 首帧里程碑：播放器真实画出第一帧。关闭「等待首帧」看门狗。
                _logger.LogInformation("WinStream 播放器首帧已画出：{W}x{H} coded={CW}x{CH} expected={EW}x{EH} codec={Codec}",
                    doc.RootElement.TryGetProperty("width", out var fw) ? fw.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("height", out var fh) ? fh.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("codedW", out var cw) ? cw.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("codedH", out var ch) ? ch.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("expectedW", out var ew) ? ew.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("expectedH", out var eh) ? eh.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("codec", out var cc) ? cc.GetString() : "");
                _firstFrameSeen = true;
                _firstFrameWatch.Stop();
                if (_noticeIsCaptureBlocked)
                {
                    _noticeIsCaptureBlocked = false;
                    _noticeBanner.Visibility = Visibility.Collapsed;
                }
                // 首帧就绪后立即将键盘焦点交到 WebView2 画布并激活硬件键盘直通，避免本地 IME 抢键。
                if (IsVisible && !_disposed)
                {
                    _webView.Focus();
                    _keyboardHook.SetViewportFocused(true);
                    SyncKeyboardHookActiveState();
                }
            }
            else if (string.Equals(msgType, "focus", StringComparison.Ordinal))
            {
                var focused = doc.RootElement.TryGetProperty("focused", out var fp) && fp.ValueKind == JsonValueKind.True;
                _keyboardHook.SetViewportFocused(focused && IsVisible);
                SyncKeyboardHookActiveState();
            }
            else if (string.Equals(msgType, "decoderInfo", StringComparison.Ordinal))
            {
                var decMs = doc.RootElement.TryGetProperty("decMs", out var dms) ? dms.GetDouble() : 0;
                _viewModel.SetWinStreamDecodeMs(decMs);
                _logger.LogInformation("WinStream 解码器：hw={Hw} fps={Fps} displayHz={Hz} decMs={DecMs} jitterMs={Jitter} pacedDrops={Drops} codec={Codec} renderer={Renderer}",
                    doc.RootElement.TryGetProperty("hw", out var dhw) && dhw.ValueKind == JsonValueKind.True,
                    doc.RootElement.TryGetProperty("fps", out var dfps) ? dfps.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("displayHz", out var dhz) ? dhz.GetInt32() : 0,
                    decMs,
                    doc.RootElement.TryGetProperty("jitterMs", out var djit) ? djit.GetDouble() : 0,
                    doc.RootElement.TryGetProperty("pacedDrops", out var ddrp) ? ddrp.GetInt32() : 0,
                    doc.RootElement.TryGetProperty("codec", out var dco) ? dco.GetString() : "",
                    doc.RootElement.TryGetProperty("renderer", out var dren) ? dren.GetString() : "");
            }
            else if (string.Equals(msgType, "switchScale", StringComparison.Ordinal))
            {
                var modeStr = doc.RootElement.TryGetProperty("scaleMode", out var smProp) ? smProp.GetString() : null;
                var mode = modeStr switch
                {
                    "fit" => VncScaleMode.FitToWindow,
                    "stretch" => VncScaleMode.Fill,
                    _ => VncScaleMode.Original,
                };
                _session.Profile.Vnc.ScaleMode = mode;
                _viewModel.SetVncScale(mode);
            }
            else if (string.Equals(msgType, "decoderLog", StringComparison.Ordinal))
            {
                if (doc.RootElement.TryGetProperty("message", out var dlog))
                    _logger.LogInformation("WinStream 解码器日志：{Message}", dlog.GetString());
            }
            else if (string.Equals(msgType, "fallbackH264", StringComparison.Ordinal))
            {
                _logger.LogWarning("WinStream 解码回落 H.264：{Reason}",
                    doc.RootElement.TryGetProperty("reason", out var frea) ? frea.GetString() : "");
                _ = _session.FallbackToH264Async();
            }
            else if (string.Equals(msgType, "error", StringComparison.Ordinal))
            {
                _logger.LogWarning("WinStream 播放器错误：{Message}",
                    doc.RootElement.TryGetProperty("message", out var emsg) ? emsg.GetString() : "");
            }
            else if (string.Equals(msgType, "viewportLimit", StringComparison.Ordinal))
            {
                // 复刻 MacStream 分辨率协商链路：播放器上报视口上限（物理像素）→ 被控端编码尺寸实时跟随窗口。
                // 注意：此处 width/height 是等比适应后的 canvas 尺寸（如 1488×930），不得覆写主控容器真实视口（1920×930）。
                if (doc.RootElement.TryGetProperty("width", out var wEl) && doc.RootElement.TryGetProperty("height", out var hEl)
                    && wEl.TryGetInt32(out var w) && hEl.TryGetInt32(out var h))
                {
                    _ = _session.SetViewportLimitAsync(w, h);
                }
            }
            else if (string.Equals(msgType, "syncClipboardNow", StringComparison.Ordinal))
            {
                Dispatcher.BeginInvoke(() => TryPushLocalClipboard(force: true));
            }
            else if (string.Equals(msgType, "toggleGameMouse", StringComparison.Ordinal))
            {
                OnGameMouseModeRequested(!_rawInput.IsLocked);
            }
            else if (string.Equals(msgType, "dropFiles", StringComparison.Ordinal))
            {
                if (_session.Profile.Vnc.ViewOnly)
                {
                    ShowToast("仅查看模式不允许向远端传输文件");
                    return;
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
                    ShowToast(paths.Count == 1 ? $"正在发送到远端桌面：{Path.GetFileName(paths[0])}" : $"正在发送 {paths.Count} 个文件到远端桌面…");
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
            }
            else if (string.Equals(msgType, "ctrl", StringComparison.Ordinal)
                     && doc.RootElement.TryGetProperty("data", out var dataEl))
            {
                _ = _session.SendFrontendControlJsonAsync(dataEl.GetRawText());
            }
        }
        catch { }
    }

    private static string MapScaleMode(VncScaleMode mode) => mode switch
    {
        VncScaleMode.Fill => "stretch",
        VncScaleMode.Original => "original",
        _ => "fit",
    };

    private void OnViewModelActionRequested(object? sender, SessionAction action)
    {
        if (_disposed) return;
        if (action == SessionAction.ToggleScaling)
        {
            _session.Profile.Vnc.ScaleMode = _viewModel.VncScale;
            PostToPlayer(new { type = "scale", scaleMode = MapScaleMode(_viewModel.VncScale) });
        }
        else if (action == SessionAction.ReturnFocusToSession)
        {
            _webView.Focus();
        }
        else if (action == SessionAction.SendCtrlAltDelete)
        {
            _ = _session.SendCtrlAltDelAsync();
            ShowToast("已发送 Ctrl+Alt+Del");
        }
        else if (action == SessionAction.LaunchTaskManager)
        {
            // 发送 Ctrl + Shift + Esc 硬件扫描码组合（0x1D / 0x2A / 0x01）。
            _session.SendKeyboardEvent(0x1D, isExtended: false, isKeyUp: false);
            _session.SendKeyboardEvent(0x2A, isExtended: false, isKeyUp: false);
            _session.SendKeyboardEvent(0x01, isExtended: false, isKeyUp: false);
            _session.SendKeyboardEvent(0x01, isExtended: false, isKeyUp: true);
            _session.SendKeyboardEvent(0x2A, isExtended: false, isKeyUp: true);
            _session.SendKeyboardEvent(0x1D, isExtended: false, isKeyUp: true);
        }
    }

    private void StartPlayer()
    {
        // 防重复启动：ready 处理与 OnLoaded 续体可能先后各触发一次，重复下发 start 会让播放器重连并重置首帧状态。
        if (_playerStarted || _disposed) return;
        _playerStarted = true;
        _logger.LogInformation("WinStream 启动播放器：expected={W}x{H} wsPort={Ws} viewOnly={ViewOnly}",
            _session.RemoteWidth, _session.RemoteHeight, _session.BridgeWebSocketUrl, _session.Profile.Vnc.ViewOnly);
        PostToPlayer(new { type = "placeholder", visible = true, text = "正在等待 Windows 高速画面首帧…" });
        _firstFrameSeen = false;
        _firstFrameWatch.Stop();
        _firstFrameWatch.Start();
        PostToPlayer(new
        {
            type = "start",
            wsUrl = _session.BridgeWebSocketUrl,
            viewOnly = _session.Profile.Vnc.ViewOnly,
            ctrlToCmd = false,
            nativeKeyboard = _keyboardHook.IsInstalled,
            physicalOriginal = true,
            scaleMode = MapScaleMode(_viewModel.VncScale),
            expectedWidth = _session.RemoteWidth,
            expectedHeight = _session.RemoteHeight,
            decoderMode = StreamDecoderRuntime.ToWireMode(),
        });
    }

    private void OnGlobalSettingsSaved(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var mode = StreamDecoderRuntime.ToWireMode();
        Dispatcher.BeginInvoke(() => PostToPlayer(new { type = "decoderMode", mode }));
    }

    private void OnFirstFrameWatchTick(object? sender, EventArgs e)
    {
        _firstFrameWatch.Stop();
        if (_firstFrameSeen || _disposed || _session.State != ConnectionState.Connected) return;

        // 首帧里程碑诊断：连接成功但画面一直未到达时，明确区分「链路正常但画面未到」并补请求关键帧，
        // 避免停留在「正在等待首帧」却不知道卡在采集、传输还是解码哪一段。
        _logger.LogWarning("WinStream 会话已连接但 {Seconds}s 未收到画面首帧（主控端诊断）", FirstFrameTimeout.TotalSeconds);
        ShowToast("已连接但未收到画面：已补请求关键帧，若持续黑屏请检查被控端日志");
        _ = _session.RequestKeyFrameAsync();
    }

    private void OnWinStreamOpenStandardRdpRequested() => _openStandardRdpFallback?.Invoke(_session.Profile);

    private void PostToPlayer(object msg)
    {
        try { _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg)); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _toastTimer.Stop();
        _micHandshakeTimer.Stop();
        _viewportResizeTimer.Stop();
        _firstFrameWatch.Stop();
        _clipboardTimer.Stop();
        var prevClipCts = Interlocked.Exchange(ref _clipFileSendCts, null);
        try { prevClipCts?.Cancel(); prevClipCts?.Dispose(); } catch { }
        SettingsPageViewModel.SettingsSaved -= OnGlobalSettingsSaved;
        _audioPlayer.Dispose();
        _micCapturer.Dispose();
        _webView.SizeChanged -= OnWebViewSizeChanged;
        _webView.GotFocus -= OnWebViewGotFocus;
        _webView.LostFocus -= OnWebViewLostFocus;
        IsKeyboardFocusWithinChanged -= OnIsKeyboardFocusWithinChanged;
        _rawInput.Dispose();
        _keyboardHook.HardwareKeySampled -= OnHardwareKeySampled;
        _keyboardHook.GameMouseToggleRequested -= OnHardwareGameMouseToggleRequested;
        _keyboardHook.ToolbarRevealRequested -= OnHardwareToolbarRevealRequested;
        _keyboardHook.RemoteInputsReleaseRequested -= OnHardwareRemoteInputsReleaseRequested;
        _keyboardHook.Dispose();
        DetachHostWindowHooks();

        _viewModel.GameMouseModeRequested -= OnGameMouseModeRequested;
        _viewModel.WinStreamOpenStandardRdpRequested -= OnWinStreamOpenStandardRdpRequested;
        _viewModel.ActionRequested -= OnViewModelActionRequested;
        _viewModel.StreamAudioMuteChanged -= OnStreamAudioMuteChanged;
        _viewModel.StreamMicEnabledChanged -= OnStreamMicEnabledChanged;
        _viewModel.StreamQualityPersisted -= OnStreamQualityChangedToast;
        _viewModel.StreamRefreshRatePersisted -= OnStreamRefreshRateChangedToast;
        _viewModel.StreamSingleLayerPersisted -= OnStreamSingleLayerChangedToast;
        _viewModel.StreamDisplaySettingsChanged -= OnStreamDisplaySettingsChanged;
        _viewModel.StreamDefaultQualityRequested -= OnStreamDefaultQualityToast;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.VideoSizeChanged -= OnVideoSizeChanged;
        _session.RemoteCursorHiddenHintChanged -= OnRemoteCursorHiddenHintChanged;
        _session.PatchMessageReceived -= OnPatchMessageReceived;
        _session.CursorMessageReceived -= OnCursorMessageReceived;
        _session.ClipboardTextReceived -= OnClipboardTextReceived;
        _session.ClipboardImageReceived -= OnClipboardImageReceived;
        _session.ClipboardFilesReceived -= OnClipboardFilesReceived;
        _session.FileTransferNoticeReceived -= OnFileTransferNoticeReceived;
        _session.AudioPacketReceived -= OnAudioPacketReceived;
        _session.MicStatusChanged -= OnMicStatusChanged;
        _session.MicInstallCompleted -= OnMicInstallCompleted;
        _session.NoticeRaised -= OnNoticeRaised;
        _session.NoticeCleared -= OnNoticeCleared;
        _session.StateChanged -= OnSessionStateChanged;

        try { _webView.Dispose(); } catch { }
        if (_holdsSharedEnvironment)
        {
            _holdsSharedEnvironment = false;
            SharedWebView2Environment.Instance.Release();
        }
    }
}
