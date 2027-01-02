using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RemoteFlow.App.Services;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Windows.WinStream;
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
    private readonly Win32HardwareKeyboardHook _keyboardHook = new() { InterceptGameMouseShortcut = false };
    private readonly object _modLock = new();
    private readonly HashSet<string> _pressedMacMods = new(StringComparer.Ordinal);
    private Window? _hostWindow;
    private HwndSource? _hwndSource;
    private readonly Border _permBanner;
    private readonly TextBlock _permText;
    private readonly Border _updateBanner;
    private readonly TextBlock _updateText;
    private readonly Button _updateNowBtn;
    private readonly Border _micDriverBanner;
    private readonly TextBlock _micDriverText;
    private readonly DispatcherTimer _micHandshakeTimer;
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
    private readonly TaskCompletionSource<(bool SupportsHevc, int ViewportW, int ViewportH)> _playerReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _connectStarted;
    private bool _playerReady;
    private bool _playerStarted;
    private bool _firstFrameSeen;
    private bool _holdsSharedEnvironment;
    private bool _disposed;
    private bool _updatingAgent;
    private bool _installingMicDriver;
    private bool _micInstallPromptOpen;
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

        // ── 远程安装虚拟音频驱动程序期间的高辨识度顶部进度条（非阻断，便于用户在远程画面完成管理员身份验证） ──
        _micDriverBanner = RemoteMicUxHelper.CreateInstallingBanner(out _micDriverText);
        _micHandshakeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
        _micHandshakeTimer.Tick += (_, _) => OnMicHandshakeTimeout();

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
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.Visibility = Visibility.Collapsed;
        };
        _viewportResizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _viewportResizeTimer.Tick += (_, _) =>
        {
            _viewportResizeTimer.Stop();
            ReportContainerPhysicalViewport();
        };

        var videoArea = new Grid();
        videoArea.Children.Add(_webView);
        videoArea.Children.Add(_toastPill);

        var dock = new DockPanel();
        DockPanel.SetDock(_permBanner, Dock.Top);
        DockPanel.SetDock(_updateBanner, Dock.Top);
        DockPanel.SetDock(_micDriverBanner, Dock.Top);
        dock.Children.Add(_permBanner);
        dock.Children.Add(_updateBanner);
        dock.Children.Add(_micDriverBanner);
        dock.Children.Add(videoArea);

        Content = dock;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        // 事件驱动（WM_CLIPBOARDUPDATE）为主 + 1s 轻量兜底，避免高频轮询抢占本机剪贴板锁。
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _clipboardTimer.Tick += (_, _) => TryPushLocalClipboard();
        _clipboardTimer.Start();

        _session.StatsUpdated += OnStatsUpdated;
        _session.PermissionsUpdated += OnPermissionsUpdated;
        _session.ClipboardTextReceived += OnClipboardReceived;
        _session.ClipboardImageReceived += OnClipboardImageReceived;
        _session.ClipboardFilesReceived += OnClipboardFilesReceived;
        _session.FileTransferNoticeReceived += OnFileTransferNoticeReceived;
        _session.AudioPacketReceived += OnAudioPacketReceived;
        _session.MicStatusChanged += OnMicStatusChanged;
        _session.MicInstallCompleted += OnMicInstallCompleted;
        _session.CursorShapeReceived += OnCursorShapeReceived;
        _session.TransportUpdated += OnTransportUpdated;
        _session.VideoSizeUpdated += OnVideoSizeUpdated;
        _session.AgentUpdateAvailable += OnAgentUpdateAvailable;
        _session.NoticeRaised += OnNoticeRaised;
        _session.PatchMessageReceived += OnPatchMessageReceived;
        _session.StateChanged += OnMacSessionStateChanged;
        SettingsPageViewModel.SettingsSaved += OnGlobalSettingsSaved;
        _audioPlayer.SetMuted(_viewModel.IsStreamAudioMuted);
        UpdateHostVisibility(_session.State);

        _viewModel.ActionRequested += OnActionRequested;
        _viewModel.MacCtrlToCmdChanged += OnMacCtrlToCmdChanged;
        _viewModel.MacShortcutRequested += OnMacShortcutRequested;
        _viewModel.MacRestartAgentRequested += OnMacRestartAgentRequested;
        _viewModel.MacOpenStandardVncRequested += OnMacOpenStandardVncRequested;
        _viewModel.StreamAudioMuteChanged += OnStreamAudioMuteChanged;
        _viewModel.StreamMicEnabledChanged += OnStreamMicEnabledChanged;
        _viewModel.StreamRefreshRatePersisted += OnMacRefreshRateChangedToast;
        _viewModel.StreamSingleLayerPersisted += OnMacSingleLayerChangedToast;
        _viewModel.StreamDisplaySettingsChanged += OnMacDisplaySettingsChanged;
        _keyboardHook.HardwareKeySampled += OnHardwareKeySampled;
        _keyboardHook.ToolbarRevealRequested += OnHardwareToolbarRevealRequested;
        _keyboardHook.RemoteInputsReleaseRequested += OnHardwareRemoteInputsReleaseRequested;
        _webView.SizeChanged += OnWebViewSizeChanged;
        _webView.GotFocus += OnWebViewGotFocus;
        _webView.LostFocus += OnWebViewLostFocus;
        IsKeyboardFocusWithinChanged += OnIsKeyboardFocusWithinChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachHostWindowHooks();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncKeyboardHookActiveState();
        if (e.NewValue is false)
        {
            _keyboardHook.SetViewportFocused(false);
            ReleaseRemoteModifiers();
        }
        else if (e.NewValue is true && _firstFrameSeen && !_disposed)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (!_disposed && IsVisible)
                {
                    _webView.Focus();
                    _keyboardHook.SetViewportFocused(true);
                    SyncKeyboardHookActiveState();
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

    private void OnWebViewLostFocus(object sender, RoutedEventArgs e)
    {
        if (!ShouldKeepViewportFocusOnWpfTransition())
        {
            _keyboardHook.SetViewportFocused(false);
        }
    }

    private bool ShouldKeepViewportFocusOnWpfTransition()
    {
        if (_disposed || !IsVisible || _session.State != ConnectionState.Connected) return false;
        if (_hwndSource is null || GetForegroundWindow() != _hwndSource.Handle) return false;
        var focused = Keyboard.FocusedElement;
        if (focused is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or ComboBox or MenuItem)
            return false;
        return true;
    }

    private const int WmClipboardUpdate = 0x031D;
    private bool _clipboardListenerAdded;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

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
            _hwndSource.AddHook(ClipboardWndProcHook);
            _clipboardListenerAdded = AddClipboardFormatListener(_hwndSource.Handle);
            _keyboardHook.AttachWindow(_hwndSource.Handle);
            SyncKeyboardHookActiveState();
            if (_playerReady)
            {
                PostToWeb(new { type = "nativeKeyboard", enabled = _keyboardHook.IsInstalled });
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
            _hwndSource.RemoveHook(ClipboardWndProcHook);
        }
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
            _hostWindow = null;
        }
        _hwndSource = null;
        _keyboardHook.DetachWindow();
        ReleaseRemoteModifiers();
    }

    private IntPtr ClipboardWndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && !_disposed)
            Dispatcher.BeginInvoke(() => TryPushLocalClipboard());
        return IntPtr.Zero;
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        if (!_disposed && IsVisible)
            TryPushLocalClipboard();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        _keyboardHook.SetViewportFocused(false);
        ReleaseRemoteModifiers();
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e)
    {
        _keyboardHook.SetFullScreen(_hostWindow?.WindowStyle == WindowStyle.None);
        if (_hostWindow?.WindowState == WindowState.Minimized)
        {
            _keyboardHook.SetViewportFocused(false);
            ReleaseRemoteModifiers();
        }
    }

    private void OnHardwareToolbarRevealRequested()
        => (_hostWindow as MainWindow)?.RequestToolbarReveal();

    private void OnHardwareRemoteInputsReleaseRequested()
        => ReleaseRemoteModifiers();

    private void ReleaseRemoteModifiers()
    {
        bool hadAny;
        lock (_modLock)
        {
            hadAny = _pressedMacMods.Count > 0;
            _pressedMacMods.Clear();
        }
        if (hadAny && !_disposed && _session.State == ConnectionState.Connected)
        {
            _ = _session.SendControlJsonAsync("{\"t\":\"mods_reset\"}");
        }
    }

    private void OnHardwareKeySampled(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (_disposed || _session.State != ConnectionState.Connected || _session.Profile.Vnc.ViewOnly)
            return;

        if (!MacScanCodeMapper.TryMap(scanCode, isExtended, _viewModel.MacCtrlToCmd, out var code))
            return;

        var isMod = MacScanCodeMapper.IsModifierCode(code);
        int mods;
        lock (_modLock)
        {
            if (isMod)
            {
                if (!isKeyUp)
                {
                    // 忽略 Windows 长按修饰键产生的重复 keyDown（真实苹果键盘绝不会重复发 flagsChanged，防止干扰 Mac 百度输入法）
                    if (!_pressedMacMods.Add(code)) return;
                }
                else
                {
                    if (!_pressedMacMods.Remove(code)) return;
                }
            }
            mods = MacScanCodeMapper.ComputeModifierMask(_pressedMacMods);
        }

        // 按下 Cmd+V / Ctrl+V 瞬间立即推送本机最新剪贴板，消除轮询延迟
        if (!isKeyUp && code == "KeyV" && (mods & (MacScanCodeMapper.ModMeta | MacScanCodeMapper.ModControl)) != 0 && (mods & MacScanCodeMapper.ModAlt) == 0)
        {
            Dispatcher.BeginInvoke(() => TryPushLocalClipboard(force: true));
        }

        var action = isKeyUp ? "up" : "down";
        var json = JsonSerializer.Serialize(new { t = "key", a = action, code, key = string.Empty, mods });
        _ = _session.SendControlJsonAsync(json);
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
            SyncKeyboardHookActiveState();
            if (e.NewState == ConnectionState.Connected && _playerReady)
                StartWebPlayer();
        });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindowHooks();
        if (_connectStarted) return;
        _connectStarted = true;

        try
        {
            await InitializeWebViewAsync();
            var readyTask = _playerReadyTcs.Task;
            // 给 WebView2 WebCodecs HEVC 硬件探测充足窗口（850ms），避免冷启动超时误回落至 H.264 损失画质与流畅度。
            var completed = await Task.WhenAny(readyTask, Task.Delay(850));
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

            ReportContainerPhysicalViewport();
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
        SharedWebView2Environment.ApplyLockedDownSettings(core.Settings, _logger);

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
                case "syncClipboardNow":
                    Dispatcher.BeginInvoke(() => TryPushLocalClipboard(force: true));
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
                        _keyboardHook.SetViewportFocused(true);
                        SyncKeyboardHookActiveState();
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
                case "focus":
                    var focused = root.TryGetProperty("focused", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                    _keyboardHook.SetViewportFocused(focused && IsVisible);
                    SyncKeyboardHookActiveState();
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
            agentBuild: _session.AgentBuild,
            transportEndpoint: _session.TransportEndpoint);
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
            nativeKeyboard = _keyboardHook.IsInstalled,
            physicalOriginal = true,
            scaleMode = scale,
            expectedWidth = _session.PixelWidth,
            expectedHeight = _session.PixelHeight,
            decoderMode = StreamDecoderRuntime.ToWireMode(),
        });
        PushTelemetryToViewModel();
    }

    private void OnGlobalSettingsSaved(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var mode = StreamDecoderRuntime.ToWireMode();
        Dispatcher.BeginInvoke(() => PostToWeb(new { type = "decoderMode", mode }));
    }

    private void OnMacCtrlToCmdChanged(bool enabled)
    {
        if (_disposed) return;
        ReleaseRemoteModifiers();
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

    private void ShowToast(string message, double durationSeconds = 2.5)
    {
        if (_disposed) return;
        _toastText.Text = message;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(durationSeconds);
        _toastTimer.Start();
    }

    private void OnWebViewGotFocus(object sender, RoutedEventArgs e)
    {
        _keyboardHook.SetViewportFocused(IsVisible);
        SyncKeyboardHookActiveState();
        TryPushLocalClipboard();
    }

    private void TryPushLocalClipboard(bool force = false)
    {
        if (_disposed || !IsVisible || _session.State != ConnectionState.Connected
            || _session.Profile.Vnc.ViewOnly)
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
                _logger.LogWarning(ex, "MacStream 剪贴板文件同步失败");
                _ = Dispatcher.BeginInvoke(() => { if (!_disposed) ShowToast($"剪贴板文件同步失败：{ex.Message}"); });
            }
        }, CancellationToken.None);
    }

    private void OnClipboardFilesReceived(IReadOnlyList<string> paths)
    {
        if (_disposed || paths.Count == 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            // 文件批次可能耗时数秒，用户期间可能已切到其他标签准备粘贴：允许后台完成的文件正常写入本机剪贴板
            // （SharedRemoteSourceOwner 已隔离防反射，不会自动广播给其他远端会话）。
            if (_disposed) return;
            if (_clipboardSync.ApplyRemoteFiles(paths))
            {
                ShowToast(paths.Count == 1
                    ? $"已从远端同步文件“{System.IO.Path.GetFileName(paths[0])}”到本机剪贴板，可直接粘贴。"
                    : $"已从远端同步 {paths.Count} 个文件到本机剪贴板，可直接粘贴。");
            }
            else
            {
                ShowToast("本机剪贴板正被其他程序占用，远端文件写入失败，请重试复制。");
            }
        });
    }

    private void OnClipboardReceived(string text)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && IsVisible) _clipboardSync.ApplyRemoteText(text);
        });
    }

    private void OnClipboardImageReceived(byte[] png)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && IsVisible) _clipboardSync.ApplyRemoteImagePng(png);
        });
    }

    private void OnFileTransferNoticeReceived(string message)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() => ShowToast(message));
    }

    private void OnStreamAudioMuteChanged(bool muted) => _audioPlayer.SetMuted(muted);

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
            RemoteMicUxHelper.BuildLegacyRemoteMessage(isMac: true),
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
                    RemoteMicUxHelper.BuildInstallPromptMessage(isMac: true),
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
        _micDriverText.Text = RemoteMicUxHelper.BuildInstallingBannerText(isMac: true);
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
            var devLabel = string.IsNullOrWhiteSpace(deviceName) ? "BlackHole 2ch" : deviceName;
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

    private void OnMacRefreshRateChangedToast(ConnectionProfile _, int fps)
    {
        if (!_disposed && IsVisible)
        {
            var label = fps > 0 ? $"{fps} Hz" : "自动";
            ShowToast($"刷新率已切换为 {label}");
        }
    }

    private void OnWebViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewportResizeTimer.Stop();
        _viewportResizeTimer.Start();
    }

    private void ReportContainerPhysicalViewport(bool sendAdaptCommand = false)
    {
        if (_disposed || _webView.ActualWidth < 100 || _webView.ActualHeight < 100) return;
        var dpi = VisualTreeHelper.GetDpi(_webView);
        var physW = ((int)Math.Floor(_webView.ActualWidth * dpi.DpiScaleX)) & ~1;
        var physH = ((int)Math.Floor(_webView.ActualHeight * dpi.DpiScaleY)) & ~1;
        var (targetW, targetH) = MacStreamProtocol.TryParseResolutionPreset(_viewModel.StreamResolutionPreset, out var presetW, out var presetH)
            ? (presetW, presetH)
            : (physW, physH);
        var autoScalePct = MacStreamProtocol.ResolveOptimalDisplayScalePercent(targetW, targetH, physW, physH, dpi.DpiScaleX);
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

    private void OnMacSingleLayerChangedToast(ConnectionProfile _, bool enabled)
    {
        if (!_disposed && IsVisible)
        {
            ShowToast(enabled
                ? "已开启单层真彩模式"
                : "已恢复无损静态文字层");
        }
    }

    private void OnMacDisplaySettingsChanged()
    {
        if (_disposed || !IsVisible) return;
        if (_viewModel.StreamAdaptResolution)
            ReportContainerPhysicalViewport(sendAdaptCommand: true);
        var scaleLabel = _viewModel.StreamDisplayScalePercent > 0
            ? $"{_viewModel.StreamDisplayScalePercent}%"
            : (_viewModel.ResolvedAutoDisplayScalePercent > 0 ? $"自动（{_viewModel.ResolvedAutoDisplayScalePercent}%）" : "自动");
        if (!_viewModel.StreamAdaptResolution)
            ShowToast("已切换为使用远程默认分辨率，正在恢复远程显示设置…");
        else if (MacStreamProtocol.TryParseResolutionPreset(_viewModel.StreamResolutionPreset, out var pw, out var ph))
            ShowToast($"正在将远程显示分辨率设为 {pw} × {ph}，缩放 {scaleLabel}…");
        else
            ShowToast($"正在匹配客户端窗口分辨率，缩放 {scaleLabel}…");
    }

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
        if (!string.IsNullOrWhiteSpace(message)
            && (message.Contains("分辨率", StringComparison.Ordinal)
                || message.Contains("显示设置", StringComparison.Ordinal)
                || message.Contains("虚拟显示器", StringComparison.Ordinal)
                || message.Contains("虚拟屏", StringComparison.Ordinal)))
        {
            Dispatcher.BeginInvoke(() => { if (!_disposed && IsVisible) ShowToast(message); });
        }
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
        _micHandshakeTimer.Stop();
        _clipboardTimer.Stop();
        SettingsPageViewModel.SettingsSaved -= OnGlobalSettingsSaved;
        _audioPlayer.Dispose();
        _micCapturer.Dispose();
        DetachHostWindowHooks();
        _keyboardHook.HardwareKeySampled -= OnHardwareKeySampled;
        _keyboardHook.ToolbarRevealRequested -= OnHardwareToolbarRevealRequested;
        _keyboardHook.RemoteInputsReleaseRequested -= OnHardwareRemoteInputsReleaseRequested;
        _keyboardHook.Dispose();
        _viewportResizeTimer.Stop();
        _webView.SizeChanged -= OnWebViewSizeChanged;
        _webView.GotFocus -= OnWebViewGotFocus;
        _webView.LostFocus -= OnWebViewLostFocus;
        IsKeyboardFocusWithinChanged -= OnIsKeyboardFocusWithinChanged;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _session.StatsUpdated -= OnStatsUpdated;
        _session.PermissionsUpdated -= OnPermissionsUpdated;
        _session.ClipboardTextReceived -= OnClipboardReceived;
        _session.ClipboardImageReceived -= OnClipboardImageReceived;
        _session.ClipboardFilesReceived -= OnClipboardFilesReceived;
        _session.FileTransferNoticeReceived -= OnFileTransferNoticeReceived;
        _session.AudioPacketReceived -= OnAudioPacketReceived;
        _session.MicStatusChanged -= OnMicStatusChanged;
        _session.MicInstallCompleted -= OnMicInstallCompleted;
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
        _viewModel.StreamMicEnabledChanged -= OnStreamMicEnabledChanged;
        _viewModel.StreamRefreshRatePersisted -= OnMacRefreshRateChangedToast;
        _viewModel.StreamSingleLayerPersisted -= OnMacSingleLayerChangedToast;
        _viewModel.StreamDisplaySettingsChanged -= OnMacDisplaySettingsChanged;
        IsVisibleChanged -= OnIsVisibleChanged;
        PostToWeb(new { type = "stop" });
        try { _webView.Dispose(); } catch { }
        ReleaseSharedEnvironment();
    }
}
