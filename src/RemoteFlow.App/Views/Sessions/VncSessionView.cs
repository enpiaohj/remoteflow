using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MarcusW.VncClient;
using Microsoft.Extensions.Logging;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Protocol.Vnc;
using ConnectionState = RemoteFlow.Core.Models.ConnectionState;
using Size = System.Windows.Size;
using VncRectangle = MarcusW.VncClient.Rectangle;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// VNC / macOS Screen Sharing 会话视图。
/// <para>
/// 渲染路径：协议线程写入非托管帧缓冲 → 本视图在 WPF 渲染回调中拷贝进
/// <see cref="WriteableBitmap"/>。只有真正产生新帧时才拷贝，空闲时不消耗 CPU。
/// </para>
/// </summary>
public sealed partial class VncSessionView : ContentControl, IDisposable
{
    private readonly VncSession _session;
    private readonly SessionTabViewModel _viewModel;
    private readonly ILogger<VncSessionView> _logger;
    private readonly IDialogService _dialogs;
    private readonly Image _image;
    private MouseButtons _pointerButtons;
    private Position _lastPointerPosition;
    private readonly ScrollViewer _scroll;
    private readonly Border _notice;
    private readonly TextBlock _noticeText;
    private readonly System.Windows.Threading.DispatcherTimer _noticeTimer;
    private readonly Func<ConnectionProfile, CancellationToken, Task<RemoteFlow.Core.MacStream.MacStreamProbeStatus?>>? _detectMacStreamAsync;
    private readonly Func<Guid, ConnectionProfile, Task<bool>>? _adoptAndSwitchMacStreamAsync;
    private readonly Border _macStreamBanner;
    private readonly TextBlock _macStreamBannerText;
    private readonly Button _macStreamSwitchButton;
    private CancellationTokenSource? _macProbeCts;

    private WriteableBitmap? _bitmap;
    private bool _bitmapNeedsFullCopy;
    private readonly FrameRegion[] _changedRegions = new FrameRegion[VncRenderTarget.MaxRegions];

    private bool _renderingHooked;
    private bool _connectStarted;
    private bool _disposed;

    /// <summary>当前远端光标（由服务端光标伪编码下发）。协议线程收形状 → 封送 UI 线程套到画面。</summary>
    private Cursor? _remoteCursor;

    /// <summary>VMware 会话的小圆点指针（收到真实指针形状前、或服务器隐藏指针时使用）。</summary>
    private Cursor? _dotCursor;

    public VncSessionView(
        VncSession session,
        SessionTabViewModel viewModel,
        IDialogService dialogs,
        ILogger<VncSessionView> logger,
        Func<ConnectionProfile, CancellationToken, Task<RemoteFlow.Core.MacStream.MacStreamProbeStatus?>>? detectMacStreamAsync = null,
        Func<Guid, ConnectionProfile, Task<bool>>? adoptAndSwitchMacStreamAsync = null)
    {
        _dialogs = dialogs;
        _session = session;
        _viewModel = viewModel;
        _logger = logger;
        _detectMacStreamAsync = detectMacStreamAsync;
        _adoptAndSwitchMacStreamAsync = adoptAndSwitchMacStreamAsync;

        _image = new Image
        {
            // 缩放质量由 ApplyScaleMode 按档位设置：1:1 用最近邻保持锐利，缩放时用高质量插值避免马赛克。
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = true
        };

        // 1:1 模式下远端桌面可能大于可视区，用 ScrollViewer 提供滚动；
        // 适应窗口模式下画面已缩放贴合，滚动条自动隐藏。
        _scroll = new ScrollViewer
        {
            Content = _image,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Focusable = false
        };

        // 画面之上叠一层非阻塞提示（如 VMware Tools 未运行）。提示是普通 WPF 元素，不会挡住画面的输入之外的区域。
        _noticeText = new TextBlock
        {
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        };
        _notice = new Border
        {
            Child = _noticeText,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x1E, 0x1E, 0x24)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(16),
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand,
            ToolTip = "点击关闭"
        };
        _notice.MouseLeftButtonDown += (_, e) =>
        {
            HideNotice();
            e.Handled = true;
        };
        _noticeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _noticeTimer.Tick += (_, _) => HideNotice();

        // 检测到远端 Mac 已运行轻代理时的顶部非阻塞切换提示条（仅未绑定 MacStream 的标准 VNC 显示）。
        _macStreamBannerText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
        };
        _macStreamBannerText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

        _macStreamSwitchButton = new Button
        {
            Content = "接入并切换高速画面",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(12, 0, 6, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Foreground = Brushes.White,
        };
        _macStreamSwitchButton.SetResourceReference(Button.BackgroundProperty, "Brand.Default");
        _macStreamSwitchButton.Click += OnMacStreamSwitchClick;

        var dismissBannerBtn = new Button
        {
            Content = "暂不切换",
            Padding = new Thickness(10, 5, 10, 5),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
        };
        dismissBannerBtn.SetResourceReference(Button.ForegroundProperty, "Text.Secondary");
        dismissBannerBtn.SetResourceReference(Button.BorderBrushProperty, "Stroke.Default");
        dismissBannerBtn.Click += (_, _) =>
        {
            if (_macStreamBanner is not null) _macStreamBanner.Visibility = Visibility.Collapsed;
        };

        var bannerGrid = new Grid();
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_macStreamBannerText, 0);
        Grid.SetColumn(_macStreamSwitchButton, 1);
        Grid.SetColumn(dismissBannerBtn, 2);
        bannerGrid.Children.Add(_macStreamBannerText);
        bannerGrid.Children.Add(_macStreamSwitchButton);
        bannerGrid.Children.Add(dismissBannerBtn);

        _macStreamBanner = new Border
        {
            Child = bannerGrid,
            Padding = new Thickness(14, 8, 12, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
        };
        _macStreamBanner.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        _macStreamBanner.SetResourceReference(Border.BorderBrushProperty, "Stroke.Default");
        _macStreamBanner.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text.Primary");

        var host = new Grid();
        host.Children.Add(_scroll);
        host.Children.Add(_macStreamBanner);
        host.Children.Add(_notice);
        Content = host;
        Focusable = true;
        Background = Brushes.Black;

        // 视图铺满容器；画面本身在其中按 Uniform 居中缩放，超出部分留黑边。
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        _session.RenderTarget.FrameSizeChanged += OnFrameSizeChanged;
        _session.ClipboardTextReceived += OnClipboardTextReceived;
        _session.CursorChanged += OnCursorChanged;
        _session.NoticeRaised += OnSessionNotice;

        // VMware 虚拟机：ESXi 不向本客户端下发指针形状，而是把客户机指针画进画面（有延迟）。
        // 本地用小圆点指示真实鼠标位置（不滞后），画面里的箭头是客户机里指针的位置。
        if (_session.Profile.Vmware.Enabled)
        {
            _image.Cursor = _dotCursor = CreateDotCursor();
        }
        _viewModel.ActionRequested += OnActionRequested;
        // 切到画面时同步一次，按粘贴快捷键时再读取最新内容。
        _image.GotKeyboardFocus += OnImageGotKeyboardFocus;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // VMware 虚拟机：窗口大小稳定后请求服务器把桌面调到窗口大小，装了 VMware Tools 的客户机会因此变清晰。
        // 普通 VNC 服务器不受影响（改它的分辨率会很突兀）。
        if (_session.Profile.Vmware.Enabled)
        {
            _resizeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _resizeTimer.Tick += OnResizeTimerTick;
            SizeChanged += (_, _) => ScheduleDesktopResize();
        }

        // 按连接记住的档位初始化画面缩放（构造后 VM 已从 Profile 恢复 VncScale）。
        ApplyScaleMode();

        HookInput();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_renderingHooked)
        {
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }

        if (_connectStarted)
        {
            return;
        }

        _connectStarted = true;
        await _session.ConnectAsync();

        if (!_disposed && _session.State == ConnectionState.Connected)
        {
            _ = ProbeMacStreamBannerAsync();
        }

        _image.Focus();
    }

    private async Task ProbeMacStreamBannerAsync()
    {
        if (_detectMacStreamAsync is null
            || _adoptAndSwitchMacStreamAsync is null
            || _session.Profile.Vmware.Enabled
            || _session.Profile.Vnc.MacStream.IsDeployed)
        {
            return;
        }

        _macProbeCts?.Cancel();
        _macProbeCts?.Dispose();
        _macProbeCts = new CancellationTokenSource();
        try
        {
            var status = await _detectMacStreamAsync(_session.Profile, _macProbeCts.Token);
            if (_disposed || status is not { AgentInstalled: true }) return;

            var portText = status.ListenPort is { } p ? $"TCP {p}" : "默认端口";
            _macStreamBannerText.Text = $"检测到此 Mac 已安装高速画面轻代理（{portText}），支持 60 FPS 硬件 H.264 低延迟画面。";
            _macStreamBanner.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "标准 VNC 会话内探测 Mac 轻代理失败");
        }
    }

    private async void OnMacStreamSwitchClick(object sender, RoutedEventArgs e)
    {
        if (_adoptAndSwitchMacStreamAsync is null) return;
        _macStreamSwitchButton.IsEnabled = false;
        _macStreamSwitchButton.Content = "正在接入…";
        try
        {
            var switched = await _adoptAndSwitchMacStreamAsync(_session.SessionId, _session.Profile);
            if (!switched && !_disposed)
            {
                _macStreamSwitchButton.IsEnabled = true;
                _macStreamSwitchButton.Content = "接入并切换高速画面";
            }
        }
        catch
        {
            if (!_disposed)
            {
                _macStreamSwitchButton.IsEnabled = true;
                _macStreamSwitchButton.Content = "接入并切换高速画面";
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ReleasePointerButtons();

        // Tab 切走时停止取帧，避免为不可见的会话做无谓的位图拷贝。
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }
    }

    // ── 帧渲染 ────────────────────────────────────────────────────

    private void OnFrameSizeChanged(object? sender, FrameSize size)
    {
        // 首帧到达（已连接）后尝试一次分辨率请求。
        if (_resizeTimer is not null)
        {
            Dispatcher.BeginInvoke(ScheduleDesktopResize);
        }
    }

    private System.Windows.Threading.DispatcherTimer? _resizeTimer;

    /// <summary>上一次已请求的尺寸：同一尺寸只请求一次，避免服务器取整后与窗口尺寸来回拉扯。</summary>
    private (int Width, int Height)? _lastRequestedSize;

    private void ScheduleDesktopResize()
    {
        if (_disposed || _resizeTimer is null)
        {
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void OnResizeTimerTick(object? sender, EventArgs e)
    {
        _resizeTimer?.Stop();
        if (_disposed || !_session.CanRequestVmwareResolution || _viewModel.VncScale == VncScaleMode.Original
            || _viewModel.VmwareResolution != RemoteFlow.Core.Vmware.VmwareResolutionMode.Auto)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (int)(ActualWidth * dpi.DpiScaleX);
        var height = (int)(ActualHeight * dpi.DpiScaleY);
        if (width < 640 || height < 480)
        {
            return;
        }

        // 取整到 8 的倍数：显卡驱动对宽度对齐更友好，也避免窗口拖动时产生大量零碎尺寸。
        width -= width % 8;
        height -= height % 2;
        if (_lastRequestedSize == (width, height))
        {
            return;
        }

        _lastRequestedSize = (width, height);
        _ = _session.RequestVmwareResolutionAsync(width, height);
    }

    /// <summary>按用户选的分辨率档位执行：固定档立即请求，自适应交给窗口尺寸去抖，保持不变则什么都不做。</summary>
    private void ApplyVmwareResolutionMode()
    {
        _lastRequestedSize = null;
        var mode = _viewModel.VmwareResolution;
        if (RemoteFlow.Core.Vmware.VmwareResolution.PresetSize(mode) is { } preset)
        {
            _ = _session.RequestVmwareResolutionAsync(preset.Width, preset.Height);
        }
        else if (mode == RemoteFlow.Core.Vmware.VmwareResolutionMode.Auto)
        {
            ScheduleDesktopResize();
        }
    }

    private void OnSessionNotice(string text)
    {
        // 事件可能来自协议线程。
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            _noticeText.Text = text;
            _notice.Visibility = Visibility.Visible;
            _noticeTimer.Stop();
            _noticeTimer.Start();
        });
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        _notice.Visibility = Visibility.Collapsed;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var target = _session.RenderTarget;
        if (target.HasPendingFrame)
        {
            var size = target.FrameSize;
            if (_bitmap is null || size.Width != _bitmap.PixelWidth || size.Height != _bitmap.PixelHeight)
            {
                RecreateBitmap(size);
            }

            if (_bitmap is { } bitmap)
            {
                CopyChangedRegions(bitmap);
            }
        }

        _session.ReportDisplayStatistics();
    }

    /// <summary>
    /// 只把变化的区域拷入 WPF 位图，并只把这些区域标记为脏。
    /// 位图刚（重）建时先整帧拷一次；锁位图失败则保留该标记，下次再整帧拷。
    /// </summary>
    private void CopyChangedRegions(WriteableBitmap bitmap)
    {
        if (!bitmap.TryLock(new Duration(TimeSpan.Zero)))
        {
            return;
        }

        try
        {
            var count = _session.RenderTarget.TryCopyChanges(
                destination: bitmap.BackBuffer,
                destinationCapacityBytes: (long)bitmap.BackBufferStride * bitmap.PixelHeight,
                destinationStride: bitmap.BackBufferStride,
                expectedWidth: bitmap.PixelWidth,
                expectedHeight: bitmap.PixelHeight,
                forceFull: _bitmapNeedsFullCopy,
                _changedRegions);

            if (count > 0)
            {
                _bitmapNeedsFullCopy = false;
                for (var i = 0; i < count; i++)
                {
                    var region = _changedRegions[i];
                    bitmap.AddDirtyRect(new Int32Rect(region.X, region.Y, region.Width, region.Height));
                }
            }
        }
        finally
        {
            bitmap.Unlock();
        }
    }

    /// <summary>
    /// 远端剪贴板文本到达。事件来自协议线程，须封送到 UI 线程再写系统剪贴板。
    /// <para>剪贴板正文可能含密码等敏感信息，<b>绝不写入日志</b>。</para>
    /// </summary>
    private void OnClipboardTextReceived(object? sender, string text)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        try
        {
            dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _session.IsClosing)
                {
                    return;
                }

                try
                {
                    System.Windows.Clipboard.SetText(text);
                }
                catch (Exception)
                {
                    // 剪贴板被其它进程占用等场景：静默放弃，不打断会话。
                }
            });
        }
        catch (Exception)
        {
            // 调度失败（应用正在退出）同样静默放弃。
        }
    }

    /// <summary>
    /// 远端光标形状变化。库挂了 <c>CursorHandler</c> 后就不再把光标合成进帧缓冲，
    /// 改由这里按热点把它套成画面的鼠标指针（同 macOS 侧 NSCursor 思路）。
    /// 事件来自协议线程，封送到 UI 线程再改控件。
    /// </summary>
    /// <summary>9×9 的白点黑边小圆点，热点在中心。创建失败时退回系统箭头，保证始终看得到指针。</summary>
    private static Cursor CreateDotCursor()
    {
        const int size = 9;
        var rgba = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var distance = Math.Sqrt((x - 4) * (x - 4) + (y - 4) * (y - 4));
                var offset = (y * size + x) * 4;
                if (distance <= 2.2)
                {
                    rgba[offset] = rgba[offset + 1] = rgba[offset + 2] = rgba[offset + 3] = 255;
                }
                else if (distance <= 3.8)
                {
                    rgba[offset + 3] = 255; // 黑边（RGB 为 0）
                }
            }
        }

        return VncCursorImage.FromRgba(rgba, size, size, 4, 4) ?? Cursors.Arrow;
    }

    private void OnCursorChanged(VncCursorShape? shape)
    {

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            var next = shape is null
                ? VncCursorImage.Hidden
                : VncCursorImage.FromRgba(shape.Rgba, shape.Width, shape.Height, shape.HotX, shape.HotY);

            // 构造失败（罕见）就回退系统箭头，不要让画面卡在旧光标。
            _image.Cursor = next ?? (_session.Profile.Vmware.Enabled ? _dotCursor ??= CreateDotCursor() : Cursors.Arrow);

            if (!ReferenceEquals(_remoteCursor, next)
                && !ReferenceEquals(_remoteCursor, VncCursorImage.Hidden)
                && _remoteCursor is not null)
            {
                _remoteCursor.Dispose();
            }

            _remoteCursor = next;
        });
    }

    private void RecreateBitmap(FrameSize size)
    {
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        // Bgra32 与帧缓冲格式逐字节一致，拷贝时无需做像素转换。
        _bitmap = new WriteableBitmap(size.Width, size.Height, 96, 96, PixelFormats.Bgra32, null);
        _bitmapNeedsFullCopy = true;
        _image.Source = _bitmap;
    }

    // ── 输入转发 ──────────────────────────────────────────────────

    private void HookInput()
    {
        _image.MouseMove += OnMouseMove;
        _image.MouseDown += OnMouseDown;
        _image.MouseUp += OnMouseUp;
        _image.MouseWheel += OnMouseWheel;
        _image.LostMouseCapture += OnImageLostMouseCapture;

        // 用 PreviewKey* 抢在 WPF 焦点导航（Tab、方向键）之前拿到按键，
        // 否则这些键会被界面自身消费，永远送不到远端。
        _image.PreviewKeyDown += OnPreviewKeyDown;
        _image.PreviewKeyUp += OnPreviewKeyUp;
        _image.LostKeyboardFocus += OnImageLostKeyboardFocus;
        _image.TextInput += OnTextInput;
    }

    /// <summary>退订全部输入事件。与 <see cref="HookInput"/> 一一对应，幂等可重复调用。</summary>
    private void UnhookInput()
    {
        ReleasePointerButtons();
        _image.MouseMove -= OnMouseMove;
        _image.MouseDown -= OnMouseDown;
        _image.MouseUp -= OnMouseUp;
        _image.MouseWheel -= OnMouseWheel;
        _image.LostMouseCapture -= OnImageLostMouseCapture;
        _image.PreviewKeyDown -= OnPreviewKeyDown;
        _image.PreviewKeyUp -= OnPreviewKeyUp;
        _image.LostKeyboardFocus -= OnImageLostKeyboardFocus;
        _image.TextInput -= OnTextInput;
    }

    private Position? ToRemotePosition(MouseEventArgs e)
        => _bitmap is { } bitmap
            ? MapPointerPosition(e.GetPosition(_image), _image.RenderSize, bitmap.PixelWidth, bitmap.PixelHeight)
            : null;

    /// <summary>Image 已将缩放应用到 RenderSize，横纵轴分别换算为远端像素。</summary>
    internal static Position? MapPointerPosition(Point point, Size renderSize, int pixelWidth, int pixelHeight)
    {
        if (point.X < 0 || point.Y < 0 || point.X >= renderSize.Width || point.Y >= renderSize.Height)
        {
            return null;
        }

        return new Position(
            Math.Min(pixelWidth - 1, (int)(point.X / renderSize.Width * pixelWidth)),
            Math.Min(pixelHeight - 1, (int)(point.Y / renderSize.Height * pixelHeight)));
    }

    private static MouseButtons ToRemoteButton(MouseButton button) => button switch
    {
        MouseButton.Left => MouseButtons.Left,
        MouseButton.Middle => MouseButtons.Middle,
        MouseButton.Right => MouseButtons.Right,
        _ => MouseButtons.None
    };

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (ToRemotePosition(e) is { } position)
        {
            _lastPointerPosition = position;
            _session.SendPointerMove(position, _pointerButtons);
        }
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _image.Focus();
        var button = ToRemoteButton(e.ChangedButton);
        if (_session.Profile.Vnc.ViewOnly || _session.State != ConnectionState.Connected || _session.IsClosing
            || button == MouseButtons.None || ToRemotePosition(e) is not { } position)
        {
            return;
        }

        // 捕获鼠标后，即使拖出画面也能收到抬起事件。
        if (!_image.IsMouseCaptured && !_image.CaptureMouse())
        {
            return;
        }

        _lastPointerPosition = position;
        _pointerButtons |= button;
        _session.SendPointerEvent(position, _pointerButtons);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        var button = ToRemoteButton(e.ChangedButton);
        if ((_pointerButtons & button) == MouseButtons.None)
        {
            return;
        }

        _lastPointerPosition = ToRemotePosition(e) ?? _lastPointerPosition;
        _pointerButtons &= ~button;
        _session.SendPointerEvent(_lastPointerPosition, _pointerButtons);
        if (_pointerButtons == MouseButtons.None && _image.IsMouseCaptured)
        {
            _image.ReleaseMouseCapture();
        }
    }

    private void OnImageLostMouseCapture(object sender, MouseEventArgs e) => ReleasePointerButtons();

    private void ReleasePointerButtons()
    {
        if (_pointerButtons != MouseButtons.None)
        {
            _pointerButtons = MouseButtons.None;
            _session.SendPointerEvent(_lastPointerPosition, MouseButtons.None);
        }

        if (_image.IsMouseCaptured)
        {
            _image.ReleaseMouseCapture();
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ToRemotePosition(e) is not { } position)
        {
            return;
        }

        // RFB 用「按下并抬起滚轮按钮」表达滚动，没有独立的滚动量字段。
        var wheel = e.Delta > 0 ? MouseButtons.WheelUp : MouseButtons.WheelDown;

        _lastPointerPosition = position;
        _session.SendPointerEvent(position, _pointerButtons | wheel);
        _session.SendPointerEvent(position, _pointerButtons);

        e.Handled = true;
    }

    private readonly Dictionary<Key, KeySymbol> _pressedKeys = new();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (_pressedKeys.TryGetValue(key, out var keySymbol)
            || VncKeyMapper.TryMapSpecialKey(key, out keySymbol)
            || VncKeyMapper.TryMapControlLetter(key, modifiers, out keySymbol))
        {
            if (!e.IsRepeat && ((key == Key.V && modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift))
                                || (key == Key.Insert && modifiers == ModifierKeys.Shift)))
            {
                SyncLocalClipboard();
            }

            _pressedKeys[key] = keySymbol;
            _session.SendKeyEvent(keySymbol, isDown: true);
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (_pressedKeys.Remove(key, out var keySymbol))
        {
            _session.SendKeyEvent(keySymbol, isDown: false);
            e.Handled = true;
        }
    }

    private void OnImageLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        foreach (var keySymbol in _pressedKeys.Values)
        {
            _session.SendKeyEvent(keySymbol, isDown: false);
        }

        _pressedKeys.Clear();
        ReleasePointerButtons();
    }

    /// <summary>
    /// 可打印字符走文本输入事件，这样输入法与各国键盘布局都能正确工作，
    /// 中文等非 ASCII 字符也能按 Unicode keysym 规则送达远端。
    /// </summary>
    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        foreach (var rune in e.Text.EnumerateRunes())
        {
            _session.SendKeyStroke(VncKeyMapper.MapCharacter(rune.Value));
        }

        e.Handled = true;
    }

    /// <summary>按当前 VNC 缩放档位设置画面拉伸与滚动条。</summary>
    private void ApplyScaleMode()
    {
        switch (_viewModel.VncScale)
        {
            case VncScaleMode.Fill:
                RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
                _image.Stretch = Stretch.Fill;
                _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                break;
            case VncScaleMode.Original:
                RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
                _image.Stretch = Stretch.None;
                _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                break;
            default: // FitToWindow
                RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
                _image.Stretch = Stretch.Uniform;
                _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                break;
        }
    }

    private void OnActionRequested(object? sender, SessionAction action)
    {
        switch (action)
        {
            case SessionAction.ToggleScaling:
                ApplyScaleMode();
                _session.Profile.Vnc.ScaleMode = _viewModel.VncScale;
                break;

            case SessionAction.SendCtrlAltDelete:
                _session.SendCtrlAltDelete();
                _image.Focus();
                break;

            case SessionAction.TypeClipboard:
                TypeClipboard();
                _image.Focus();
                break;

            case SessionAction.CycleVmwareResolution:
                ApplyVmwareResolutionMode();
                _image.Focus();
                break;

            case SessionAction.ReturnFocusToSession:
                // Flyout / 浮层关闭后把键盘焦点还给 VNC 画面（后续按键才能送向远端）。
                var window = Window.GetWindow(this);
                if (window is not null && window.WindowState == WindowState.Minimized)
                {
                    window.WindowState = WindowState.Normal;
                }

                _image.Focus();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _macProbeCts?.Cancel();
        _macProbeCts?.Dispose();
        _macProbeCts = null;

        // 先退订输入事件：视图释放后 _image 不再被输入事件链持有，鼠标/键盘回调不会发给已关闭会话。
        UnhookInput();

        if (_resizeTimer is not null)
        {
            _resizeTimer.Stop();
            _resizeTimer.Tick -= OnResizeTimerTick;
        }

        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }

        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;

        _session.RenderTarget.FrameSizeChanged -= OnFrameSizeChanged;
        _session.ClipboardTextReceived -= OnClipboardTextReceived;
        _image.GotKeyboardFocus -= OnImageGotKeyboardFocus;
        _session.CursorChanged -= OnCursorChanged;
        _session.NoticeRaised -= OnSessionNotice;
        _viewModel.ActionRequested -= OnActionRequested;

        // 断开 WriteableBitmap 引用：即使控件仍在可视树中也不再取帧。
        _image.Source = null;
        _bitmap = null;

        if (_remoteCursor is not null && !ReferenceEquals(_remoteCursor, VncCursorImage.Hidden))
        {
            _remoteCursor.Dispose();
        }

        _remoteCursor = null;
        _image.Cursor = Cursors.Arrow;
    }
}
