using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Views.Pages;

/// <summary>
/// 「我的连接」页面。
/// <para>
/// 交互约定（产品设计文档 §7.8）：<b>单击仅选中</b>并在右侧显示详情，
/// <b>双击或 Enter 才发起连接</b>，避免误触直接开会话。
/// </para>
/// </summary>
public partial class ConnectionsPage : UserControl
{
    /// <summary>
    /// 连接列表的查看（带分组）。VM 只维护扁平 <c>Items</c> 集合，分组由 UI 层承接：
    /// 「最近连接」按日期桶（今天 / 昨天 / 更早）分组，其余为平铺。
    /// 在代码后置重建 <see cref="ListCollectionView"/> 以保持此行为（技术方案 §6.6）。
    /// </summary>
    private ListCollectionView? _connectionView;

    public ConnectionsPage()
    {
        InitializeComponent();
        DeferSidePanesOnFirstShow();

        // 多选模式下行单击 = 切换勾选（不进详情）。
        ConnectionList.PreviewMouseLeftButtonDown += OnListMouseDown;

        // VM 经 DataTemplate 注入、可整体切换；跟随其变化重建分组查看并把列表绑回。
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>本进程是否已经推迟过一次两侧面板（只在第一次打开连接工作台时推迟）。</summary>
    private static bool s_sidePanesDeferred;

    /// <summary>
    /// 程序启动后第一次显示本页时，左侧分组树、连接列表与右侧详情面板先不显示，首帧画出后再显示：
    /// 页面框架（标题、筛选条、列头）先出现，内容紧接着在下一帧填入。各列宽度固定，版面不跳动。
    /// </summary>
    private void DeferSidePanesOnFirstShow()
    {
        if (s_sidePanesDeferred)
        {
            return;
        }

        s_sidePanesDeferred = true;
        ResourceTree.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Collapsed;
        ListHost.Visibility = Visibility.Collapsed;
        Loaded += RevealSidePanes;
    }

    private void RevealSidePanes(object sender, RoutedEventArgs e)
    {
        Loaded -= RevealSidePanes;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            ResourceTree.Visibility = Visibility.Visible;
            DetailPanel.Visibility = Visibility.Visible;
            ListHost.Visibility = Visibility.Visible;
        });
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ConnectionsPageViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnVmPropertyChanged;
            oldVm.OpenDirectDiagnosticsRequested -= OnOpenDirectDiagnosticsRequested;
        }

        if (e.NewValue is ConnectionsPageViewModel vm)
        {
            _connectionView = new ListCollectionView(vm.Items);
            ApplyGrouping();
            ConnectionList.ItemsSource = _connectionView;
            vm.PropertyChanged += OnVmPropertyChanged;
            vm.OpenDirectDiagnosticsRequested += OnOpenDirectDiagnosticsRequested;
            vm.Items.CollectionChanged += (_, _) => ScheduleAutoWidths();
            LoadColumnWidths(vm);
            ScheduleAutoWidths();

            // 工作台列表不分页（VM 默认 PageSize = 0）：设备靠滚动与搜索查找，翻页会打断查找、丢失滚动位置。
        }
    }

    // ── 自适应列 ────────────────────────────────────────────────
    // 表格列宽由内容决定，列表变窄时右侧的状态与操作会被挤出可视区。按列表实际宽度决定显示哪些列：
    // 名称、状态、操作始终保留；其余按优先级（地址 → 协议 → 最近连接 → 分组 → 标签）依次加入。
    // 地址排第一：设备图标已能看出类型，地址却没有别处可看。
    // 阈值按各列在常见内容下的宽度（含 28 的列间距）累加估算，并经 1024 / 1600 / 1920 宽窗口截图核对。

    /// <summary>次要列按优先级依次加入：只要加上它之后整行仍放得下就显示。名称、状态与操作始终保留。</summary>
    private static readonly string[] AdaptiveColumns = ["Host", "Proto", "Recent", "Group", "Tags"];

    /// <summary>各列的 (默认宽度, 最小宽度, 最大宽度)。宽度含列间距，固定不随内容变化。</summary>
    internal static readonly IReadOnlyDictionary<string, (double Default, double Min, double Max)> ColumnSpecs =
        new Dictionary<string, (double, double, double)>
        {
            ["Name"] = (230, 150, 640),
            ["Host"] = (200, 100, 560),
            ["Proto"] = (120, 96, 300),
            ["Tags"] = (200, 80, 560),
            ["Group"] = (168, 80, 420),
            ["Presence"] = (104, 90, 300),
            ["Recent"] = (92, 80, 260),
        };

    /// <summary>用户调整后的列宽；没有记录的列用默认值。</summary>
    private readonly Dictionary<string, double> _columnWidths = [];

    private double _listWidth;

    /// <summary>
    /// 没被用户拖过的列按整个列表里最长的内容取宽（Name / Host / Group），并限制在上限内：
    /// 名称与地址之间不会隔着一大片空白。按整个列表量而不是按当前可见的行量，滚动时列不会跳动。
    /// </summary>
    private readonly Dictionary<string, double> _autoWidths = [];

    private static readonly IReadOnlyDictionary<string, double> AutoMaxWidths =
        new Dictionary<string, double> { ["Name"] = 360, ["Host"] = 300, ["Group"] = 220, ["Tags"] = 320 };

    private double ColumnWidth(string key)
    {
        var spec = ColumnSpecs[key];
        if (_columnWidths.TryGetValue(key, out var w))
        {
            return Math.Clamp(w, spec.Min, spec.Max);
        }

        return _autoWidths.TryGetValue(key, out var auto)
            ? Math.Clamp(auto, spec.Min, AutoMaxWidths[key])
            : spec.Default;
    }

    /// <summary>用户宽度与自动宽度合并后的实际宽度，供「能放下几列」的判断使用。</summary>
    private Dictionary<string, double> EffectiveWidths()
    {
        var result = new Dictionary<string, double>();
        foreach (var key in ColumnSpecs.Keys)
        {
            if (_columnWidths.ContainsKey(key) || _autoWidths.ContainsKey(key))
            {
                result[key] = ColumnWidth(key);
            }
        }

        return result;
    }

    private bool _autoWidthPending;

    private void ScheduleAutoWidths()
    {
        if (_autoWidthPending)
        {
            return;
        }

        _autoWidthPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _autoWidthPending = false;
            RecomputeAutoWidths();
        });
    }

    /// <summary>
    /// 一列内容的「典型最大宽度」：列表较短时取最大值；较长时取第 90 百分位，
    /// 个别特别长的名称或地址不再把整列撑宽（超出部分显示省略号，悬停可看全文）。
    /// </summary>
    private static double Typical(List<double> widths)
    {
        if (widths.Count == 0)
        {
            return 0;
        }

        if (widths.Count < 20)
        {
            return widths.Max();
        }

        widths.Sort();
        return widths[(int)Math.Ceiling(widths.Count * 0.9) - 1];
    }

    private void RecomputeAutoWidths()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var body = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var mono = new Typeface(TryFindResource("MonoFont") as FontFamily ?? FontFamily,
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        double Measure(string? text, Typeface face, double size)
            => string.IsNullOrEmpty(text)
                ? 0
                : new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    face, size, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;

        List<double> names = [], hosts = [], groups = [];
        double tags = 0;
        foreach (var item in vm.Items)
        {
            // 名称列内：设备图标 28 + 间距 16 + 文字（+ 跳转标记 / 本机徽章）
            names.Add(Measure(item.Name, body, 12) + 44 + (item.HasRoute ? 24 : 0) + (item.IsLocalSelfDevice ? 38 : 0));
            hosts.Add(Measure(item.HostDisplay, mono, 11));
            groups.Add(Measure(item.GroupName, body, 12));

            // 标签胶囊：图标 + 文字 + 内边距（单个文字最宽 80）+ 胶囊间距；放不下的显示为「+N」
            var tagWidth = 0d;
            foreach (var tag in item.Tags)
            {
                tagWidth += Math.Min(Measure(tag.Name, body, 11), 80) + 32;
            }

            if (item.OverflowTagCount > 0)
            {
                tagWidth += Measure($"+{item.OverflowTagCount}", body, 12) + 8;
            }

            tags = Math.Max(tags, tagWidth);
        }

        if (vm.Items.Count > 0)
        {
            _autoWidths["Name"] = Math.Ceiling(Typical(names) + 12);
            _autoWidths["Host"] = Math.Ceiling(Typical(hosts) + 28 + 8);
            _autoWidths["Group"] = Math.Ceiling(Typical(groups) + 28 + 8);
            _autoWidths["Tags"] = tags > 0 ? Math.Ceiling(tags + 28 + 8) : ColumnSpecs["Tags"].Min;
        }

        ApplyColumnLayout(_listWidth);
    }

    private void OnConnectionListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            _listWidth = e.NewSize.Width;
            ApplyColumnLayout(e.NewSize.Width);
        }
    }

    internal static IReadOnlyList<string> VisibleAdaptiveColumns(double listWidth)
        => VisibleAdaptiveColumns(listWidth, null);

    /// <summary>
    /// 按列表宽度决定显示哪些次要列：名称、状态与操作列加上固定的尾部先占位，
    /// 然后按优先级逐列加入各列的实际宽度（用户拖过的、按内容算出的或默认的），放不下就停。
    /// </summary>
    internal static IReadOnlyList<string> VisibleAdaptiveColumns(double listWidth, IReadOnlyDictionary<string, double>? widths)
    {
        double Width(string key)
        {
            var spec = ColumnSpecs[key];
            return widths is not null && widths.TryGetValue(key, out var v) ? Math.Clamp(v, spec.Min, spec.Max) : spec.Default;
        }

        var visible = new List<string>();
        var used = Width("Name") + Width("Presence") + FixedTailWidth;
        foreach (var key in AdaptiveColumns)
        {
            if (used + Width(key) > listWidth)
            {
                break;
            }

            used += Width(key);
            visible.Add(key);
        }

        return visible;
    }

    /// <summary>列表窄于此值时缩短名称文字，给状态与操作列留出位置。</summary>
    private const double NarrowNameThreshold = 560;

    /// <summary>名称、操作按钮以外固定占用的宽度：四个 26 宽的操作列 + 滚动条与行内边距的余量 + 弹性列的最小宽度（行内“连接 / 切换到会话”按钮要放得下）。</summary>
    private const double FixedTailWidth = 4 * 26 + 24 + 90;

    /// <summary>窗口有富余时，把空位平均分给各列（没被用户拖过的才分），每列最多放大一点点，让字段之间的间距一致；仍有剩余的留在最右边。</summary>
    private static readonly (string Key, double Weight, double MaxExtra)[] FillColumns =
    [
        ("Name", 1, 20),
        ("Host", 1, 20),
        ("Proto", 1, 20),
        ("Tags", 1, 20),
        ("Group", 1, 20),
        ("Presence", 1, 20),
        ("Recent", 1, 20),
    ];

    private void ApplyColumnLayout(double listWidth)
    {
        var visible = VisibleAdaptiveColumns(listWidth, EffectiveWidths());
        var narrow = listWidth < NarrowNameThreshold;

        var widths = new Dictionary<string, double> { ["Name"] = ColumnWidth("Name"), ["Presence"] = ColumnWidth("Presence") };
        foreach (var key in AdaptiveColumns)
        {
            widths[key] = visible.Contains(key) ? ColumnWidth(key) : 0;
        }

        // 名称列很宽而列表很窄时，让名称列让出位置，保证状态与操作列仍在可视区。
        if (listWidth > 0)
        {
            widths["Name"] = Math.Min(widths["Name"], Math.Max(ColumnSpecs["Name"].Min, listWidth - widths["Presence"] - 150));
        }

        if (narrow)
        {
            widths["Name"] = Math.Min(widths["Name"], 190);
        }

        // 列表比各列加起来更宽：把空位按权重分给没被用户拖过的文字列，避免名称与操作之间留一大片空白。
        // 空位只取决于窗口宽度，与行内容无关，滚动时列不会跳动。
        var slack = listWidth - widths.Values.Sum() - FixedTailWidth;
        if (slack > 0)
        {
            var open = FillColumns.Where(c => widths[c.Key] > 0 && !_columnWidths.ContainsKey(c.Key)).ToList();
            var total = open.Sum(c => c.Weight);
            foreach (var (key, weight, maxExtra) in open)
            {
                widths[key] += Math.Clamp(slack * weight / total, 0, maxExtra);
            }
        }

        SetResource("ConnCol.NameW", new GridLength(widths["Name"]));
        SetResource("ConnCol.PresenceW", new GridLength(widths["Presence"]));
        // 文字上限 = 列宽减去图标、间距与跳转标记的位置
        SetResource("ConnCol.NameMax", Math.Max(48d, widths["Name"] - 56));

        foreach (var key in AdaptiveColumns)
        {
            var show = visible.Contains(key);
            SetResource($"ConnCol.{key}Vis", show ? Visibility.Visible : Visibility.Collapsed);
            SetResource($"ConnCol.{key}W", new GridLength(widths[key]));
        }
    }

    private void SetResource(string key, object value)
    {
        if (!Equals(Resources[key], value))
        {
            Resources[key] = value;
        }
    }

    private void LoadColumnWidths(ConnectionsPageViewModel vm)
    {
        _columnWidths.Clear();
        foreach (var (key, width) in vm.ConnectionColumnWidths)
        {
            if (ColumnSpecs.ContainsKey(key) && double.IsFinite(width))
            {
                _columnWidths[key] = width;
            }
        }

        ApplyColumnLayout(_listWidth);
    }

    private void OnColumnGripDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key } && ColumnSpecs.TryGetValue(key, out var spec))
        {
            _columnWidths[key] = Math.Clamp(ColumnWidth(key) + e.HorizontalChange, spec.Min, spec.Max);
            ApplyColumnLayout(_listWidth);
        }
    }

    private void OnColumnGripCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => ViewModel?.SaveConnectionColumnWidths(_columnWidths);

    private void OnColumnGripReset(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key })
        {
            _columnWidths.Remove(key);
            ApplyColumnLayout(_listWidth);
            ViewModel?.SaveConnectionColumnWidths(_columnWidths);
            e.Handled = true;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 筛选切到 / 切出「最近连接」时，分组与否随之变化。
        if (e.PropertyName == nameof(ConnectionsPageViewModel.IsRecentView))
        {
            ApplyGrouping();
        }
    }

    private void ApplyGrouping()
    {
        _connectionView?.GroupDescriptions.Clear();

        if (_connectionView is not null && ViewModel is { IsRecentView: true })
        {
            _connectionView.GroupDescriptions.Add(
                new PropertyGroupDescription(nameof(ConnectionItemViewModel.RecentBucket)));
        }
    }

    private void OnShowAllClick(object sender, RoutedEventArgs e) => ViewModel?.ShowAll();

    private void OnShowOnlineClick(object sender, RoutedEventArgs e) => ViewModel?.ShowOnline();

    private void OnOpenDirectDiagnosticsRequested(object? sender, EventArgs e)
        => OnDirectStatusClick(this, new RoutedEventArgs());

    /// <summary>打开「点对点直连（P2P）状态与设备诊断」弹窗（排查另一台电脑不上线 / 设备 ID 冲突）。</summary>
    private void OnDirectStatusClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        var diag = vm.GetP2pDiagnostics();
        if (diag is null) return;

        var win = new Window
        {
            Title = "本机托管状态与诊断",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        win.SetResourceReference(BackgroundProperty, "Bg.Popup");
        win.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text.Primary");

        var root = new StackPanel { Margin = new Thickness(20) };
        var contentHost = new StackPanel();
        root.Children.Add(contentHost);

        void RebuildDiagnosticsContent()
        {
            contentHost.Children.Clear();
            var currentDiag = vm.GetP2pDiagnostics();
            if (currentDiag is null) return;

            var infoBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 12),
                BorderThickness = new Thickness(1),
            };
            infoBorder.SetResourceReference(Border.BackgroundProperty, "Bg.Subtle");
            infoBorder.SetResourceReference(Border.BorderBrushProperty, "Stroke.Default");
            var infoText = new TextBlock
            {
                Text = $"本机：{currentDiag.DeviceName} · 识别码 {currentDiag.DeviceCode} · NAT {currentDiag.NatType}",
                FontSize = 12,
            };
            infoText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
            infoBorder.Child = infoText;
            contentHost.Children.Add(infoBorder);

            void AddCheck(bool ok, string label, string detail, bool isWarn = false)
            {
                var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new TextBlock { Text = ok ? "✓" : (isWarn ? "!" : "×"), FontWeight = FontWeights.Bold };
                icon.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Status.Success" : (isWarn ? "Status.Warning" : "Status.Danger"));
                var lbl = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 12.5 };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
                var det = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                det.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");

                Grid.SetColumn(icon, 0);
                Grid.SetColumn(lbl, 1);
                Grid.SetColumn(det, 2);
                row.Children.Add(icon);
                row.Children.Add(lbl);
                row.Children.Add(det);
                contentHost.Children.Add(row);
            }

            AddCheck(currentDiag.VaultReady, "云账号与保险库", currentDiag.VaultReady
                ? "已登录并解锁保险库"
                : "未解锁！另一台若未登录同一云账号并解锁保险库，不会上报在线");
            AddCheck(currentDiag.HostModeEnabled, "本机被控开关", currentDiag.HostModeEnabled
                ? $"已开启（{(currentDiag.AllowedServices.Count > 0 ? string.Join(" / ", currentDiag.AllowedServices).ToUpperInvariant() : "未勾选服务")}）"
                : "未开启被控模式（仅作为主控端）", isWarn: !currentDiag.HostModeEnabled);
            var (svcInstalled, svcRunning) = RemoteFlow.Infrastructure.Windows.WinStream.WinStreamServiceEntry.GetStatus();
            AddCheck(svcRunning, "后台常驻服务",
                svcRunning
                    ? "运行中（关闭 RemoteFlow 主界面或系统锁屏时仍保持在线直连，支持锁屏解锁）"
                    : svcInstalled
                        ? "已安装但未运行（可在「设置 → P2P 直连」一键启动）"
                        : "未安装（仅主界面运行时在线；可在「设置 → P2P 直连」一键安装）",
                isWarn: !svcRunning);
            var hbOk = currentDiag.LastHeartbeatUtc is not null && string.IsNullOrEmpty(currentDiag.LastError);
            var hbText = hbOk
                ? $"正常（最近心跳 {currentDiag.LastHeartbeatUtc!.Value.ToLocalTime():HH:mm:ss}）"
                : (!string.IsNullOrEmpty(currentDiag.LastError) ? currentDiag.LastError : "尚未完成首次心跳上报");
            AddCheck(hbOk, "协调服连通性", hbText, isWarn: !currentDiag.HostModeEnabled);
            AddCheck(true, "本机设备识别码",
                $"{currentDiag.DeviceCode}{(string.IsNullOrWhiteSpace(currentDiag.AppVersion) ? string.Empty : $" · v{currentDiag.AppVersion}")}（本机唯一识别码，与其他设备「托管设备」列表显示一致）");
            AddCheck(vm.OnlineP2pPeers.Count > 0, "同账号在线设备",
                vm.OnlineP2pPeers.Count > 0
                    ? string.Join("、", vm.OnlineP2pPeers.Select(p =>
                        $"{p.DeviceName} ({p.PlatformLabel} · {Core.P2p.HardwareDeviceIdentity.FormatDeviceCode(p.DeviceId)}{(string.IsNullOrWhiteSpace(p.AgentVersionDisplay) ? string.Empty : $" · {p.AgentVersionDisplay}")})"))
                    : "当前无其他在线设备（对端上线后约 5 秒内自动同步并提示）",
                isWarn: vm.OnlineP2pPeers.Count == 0);
        }

        RebuildDiagnosticsContent();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        Button MakeBtn(string text, string styleKey)
        {
            var b = new Button { Content = text, MinHeight = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(8, 0, 0, 0) };
            b.SetResourceReference(StyleProperty, styleKey);
            return b;
        }

        var copyBtn = MakeBtn("复制诊断", "Button.Secondary");
        copyBtn.Click += (_, _) =>
        {
            var latest = vm.GetP2pDiagnostics() ?? diag;
            var report = $"Device={latest.DeviceName} Code={latest.DeviceCode} Id={latest.DeviceId} VaultReady={latest.VaultReady} HostEnabled={latest.HostModeEnabled} Running={latest.IsHostModeRunning} Nat={latest.NatType} Ipv6={latest.HasIpv6} LastHeartbeat={latest.LastHeartbeatUtc:O} LastError={latest.LastError} OnlinePeers={vm.OnlineP2pPeers.Count} Summary={latest.StatusSummary}";
            try { Clipboard.SetText(report); } catch { }
            copyBtn.Content = "已复制";
        };
        var refreshBtn = MakeBtn("立即刷新", "Button.Secondary");
        refreshBtn.Click += async (_, _) =>
        {
            refreshBtn.IsEnabled = false;
            refreshBtn.Content = "刷新中…";
            try
            {
                await vm.RefreshOnlineP2pPeersAsync();
                RebuildDiagnosticsContent();
                refreshBtn.Content = "已刷新";
                await Task.Delay(1200);
            }
            finally
            {
                refreshBtn.Content = "立即刷新";
                refreshBtn.IsEnabled = true;
            }
        };
        var closeBtn = MakeBtn("关闭", "Button.Primary");
        closeBtn.Click += (_, _) => win.Close();

        actions.Children.Add(copyBtn);
        actions.Children.Add(refreshBtn);
        actions.Children.Add(closeBtn);
        root.Children.Add(actions);

        win.Content = root;
        win.ShowDialog();
    }

    private ConnectionsPageViewModel? ViewModel => DataContext as ConnectionsPageViewModel;

    private async void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 多选模式下不通过双击直接连接。
        if (ViewModel is { IsMultiSelect: true })
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source
            && FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) is null
            && FindAncestor<ListBoxItem>(source)?.DataContext is ConnectionItemViewModel item
            && ViewModel is { } viewModel)
        {
            if (item.IsLocalSelfDevice)
            {
                OnDirectStatusClick(sender, e);
                return;
            }
            await viewModel.ConnectAsync(item);
        }
    }

    private async void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHandleSelectionKey(e))
        {
            return;
        }

        if (ViewModel is { IsMultiSelect: true } vm)
        {
            // Esc 退出多选。
            if (e.Key == Key.Escape)
            {
                vm.ExitMultiSelectCommand.Execute(null);
                e.Handled = true;
            }

            return; // 多选模式下回车不连接。
        }

        if (ViewModel is not { SelectedItem: { } selected } viewModel)
        {
            return;
        }

        // 与行右键菜单标注的快捷键一致：Enter 连接、F2 编辑；Del 删除只在「我的连接」可用
        // （收藏 / 最近是快速访问视图，菜单里同样不提供删除），且仍会弹确认。
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await viewModel.ConnectAsync(selected);
                break;

            case Key.F2:
                e.Handled = true;
                await viewModel.EditCommand.ExecuteAsync(selected);
                break;

            case Key.Delete when viewModel.Filter == ConnectionFilter.All:
                e.Handled = true;
                await viewModel.DeleteCommand.ExecuteAsync(selected);
                break;
        }
    }

    /// <summary>
    /// 行单击：Ctrl = 切换该行勾选，Shift = 从起点连选到该行（Ctrl+Shift 追加），资源管理器习惯；
    /// 多选模式下无修饰键的单击也是切换勾选；普通单击只记下连选起点。点 CheckBox / 行内按钮本身不拦截。
    /// </summary>
    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // 不做双击动作时第二击直接忽略，避免“选中又被取消”。
        if (e.ClickCount > 1)
        {
            return;
        }

        // 点 CheckBox 让 IsChecked 绑定自己翻转，避免这里再补一次成“取消”；行内按钮（收藏 / 编辑 / 更多…）自己处理。
        if (FindAncestor<CheckBox>(source) is not null || FindAncestor<Button>(source) is not null)
        {
            return;
        }

        if (FindAncestor<ListBoxItem>(source)?.DataContext is not ConnectionItemViewModel item)
        {
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl || shift)
        {
            vm.SelectWithModifiers(item, ctrl, shift);
            e.Handled = true;
        }
        else if (vm.IsMultiSelect)
        {
            vm.ToggleSelect(item);
            vm.NoteSelectionAnchor(item);
            e.Handled = true;
        }
        else
        {
            vm.NoteSelectionAnchor(item);
        }
    }

    /// <summary>Ctrl+A 全选当前列表；Shift+↑/↓（可加 Ctrl 追加）连选。已处理返回 true。</summary>
    private bool TryHandleSelectionKey(KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return false;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (e.Key == Key.A && ctrl && !shift)
        {
            vm.SelectAllVisibleCommand.Execute(null);
            e.Handled = true;
            return true;
        }

        if (shift && e.Key is Key.Up or Key.Down && vm.SelectedItem is { } current)
        {
            var index = vm.Items.IndexOf(current) + (e.Key == Key.Down ? 1 : -1);
            if (index >= 0 && index < vm.Items.Count)
            {
                var target = vm.Items[index];
                vm.SelectRange(target, additive: ctrl);
                vm.SelectedItem = target;
                ConnectionList.ScrollIntoView(target);
            }

            e.Handled = true;
            return true;
        }

        return false;
    }

    /// <summary>勾选框点击 = 切换该行选中（与点行同一入口，保证“已选”集合同步）。</summary>
    private void OnRowCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionItemViewModel item)
        {
            ViewModel?.ToggleSelect(item);
        }

        e.Handled = true;
    }

    /// <summary>「更多」按钮点击时弹出所在行的右键菜单。</summary>
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button
            || FindAncestor<ListBoxItem>(button) is not { ContextMenu: { } menu } row)
        {
            return;
        }

        var item = row.DataContext as ConnectionItemViewModel;
        if (item is not null && ViewModel is { } vm)
        {
            vm.SelectedItem = item;
        }

        PopulateRowSubmenus(menu, item);
        // 必须在 IsOpen=true 之前裁剪隐藏无关菜单项！
        // 若等到 Opened 才裁掉 15 项，WPF 会按裁剪前 ~550px 高度把弹出窗翻转定位到屏幕上方/左侧，
        // 随后菜单缩成 2~3 项就表现为「菜单悬空漂移」。
        menu.DataContext = item;
        ApplyConnectionRowMenuGuards(menu);
        menu.ClearValue(ContextMenu.PlacementRectangleProperty);
        menu.PlacementTarget = button;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 0;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = static (popupSize, targetSize, _) =>
        [
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, targetSize.Height + 2),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal),
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, -popupSize.Height - 2),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal),
        ];
        menu.InvalidateMeasure();
        menu.IsOpen = true;
    }

    /// <summary>右击整行前，动态填充「移动到分组」子菜单，并重置菜单定位模式防止此前点「···」后发生漂移。</summary>
    private void OnRowContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is ListBoxItem { ContextMenu: { } menu } row
            && row.DataContext is ConnectionItemViewModel item)
        {
            // 重置为跟随鼠标定位（若上次是通过行内「···」按钮用 PlacementMode.Custom 打开的，不重置会漂移回旧按钮位置）。
            menu.CustomPopupPlacementCallback = null;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementRectangleProperty);
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.HorizontalOffset = 0;
            menu.VerticalOffset = 0;

            // ContextMenu 不会自动改变 ListBox.SelectedItem；先同步页面选中态，
            // 让详情面板和后续键盘 Enter 都指向右键行。
            if (ViewModel is { } viewModel)
            {
                viewModel.SelectedItem = item;
            }

            PopulateRowSubmenus(menu, item);
            menu.DataContext = item;
            ApplyConnectionRowMenuGuards(menu);
        }
    }

    /// <summary>菜单打开（右击 / 「⋯」都触发）时按当前视图裁剪菜单项。</summary>
    private void OnRowContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            ApplyConnectionRowMenuGuards(menu);
        }
    }

    /// <summary>
    /// 按所在页面的 Filter 裁剪连接行菜单：
    /// <list type="bullet">
    /// <item>「我的连接」（Filter=All，含分组树）→ 完整管理项：复制连接 / 移动到分组 / 删除可见；「管理连接」隐藏。</item>
    /// <item>收藏 / 最近连接（Filter≠All）→ 快速访问：只留 连接 / 编辑 / 测试连接 / 收藏；显示「管理连接」。</item>
    /// </list>
    /// 同时把收藏项 Header 按视图与行状态写成 收藏 / 取消收藏；把主操作 connect 项按行会话状态
    /// 写成 连接 / 切换到会话，并同步显隐 disconnect 项；裁剪后顺手隐藏空分隔组。
    /// </summary>
    private void ApplyConnectionRowMenuGuards(ContextMenu menu)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var isAll = vm.Filter == ConnectionFilter.All;
        var canManageSavedRow = vm.Filter is ConnectionFilter.All or ConnectionFilter.Direct;
        var row = menu.DataContext as ConnectionItemViewModel
            ?? (menu.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel;

        // 本机展示行（仅用于查看在线状态与设备码，不可自环连接）：右键菜单仅保留「查看本机诊断」与「复制设备识别码」。
        if (row?.IsLocalSelfDevice == true)
        {
            foreach (var mi in menu.Items.OfType<MenuItem>())
            {
                switch (mi.Tag as string)
                {
                    case "connect":
                        mi.Header = "查看本机托管诊断";
                        mi.Visibility = Visibility.Visible;
                        break;
                    case "copyaddress":
                        mi.Header = "复制本机设备识别码";
                        mi.Visibility = Visibility.Visible;
                        mi.IsEnabled = !string.IsNullOrEmpty(row.CopyableAddress);
                        break;
                    default:
                        mi.Visibility = Visibility.Collapsed;
                        break;
                }
            }
            ContextMenuSeparators.Normalize(menu);
            return;
        }

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "connect":
                    // 主操作按行会话状态改名：任意活动（连接中 / 已连 / 失败未清）→ 切换到会话（聚焦既有）；
                    // 无活动 → 连接（走统一漏斗新建 / 聚焦）。
                    item.Header = row?.HasActiveSession == true ? "切换到会话" : "连接";
                    break;
                case "macstream_tunnel":
                    item.Visibility = row?.CanConnectMacStreamTunnel == true
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "winstream_tunnel":
                    item.Visibility = row?.CanConnectWinStreamTunnel == true
                        ? Visibility.Visible : Visibility.Collapsed;
                    item.Header = row?.UsesJump == true ? "以高速画面连接（SSH 隧道）" : "以高速画面连接";
                    break;
                case "jump":
                    item.Visibility = row is not null
                                      && !row.IsLocalSelfDevice
                                      && !row.Profile.Vmware.Enabled
                                      && !(row.Profile.Protocol == ProtocolType.Rdp && row.Profile.Rdp.UsesGateway)
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "fallback_rdp":
                    item.Visibility = row?.CanFallbackStandardRdp == true && row.Profile.Rdp.PreferWinStream
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "fallback_vnc":
                    item.Visibility = row?.CanFallbackStandardVnc == true
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "newsession":
                    // Windows / Mac 高速画面均独占远端桌面采集管线，不允许对同一设备重复建第二个高速会话。
                    item.Visibility = row?.HasActiveSession == true
                                      && row?.IsWindowsDirectConnection != true
                                      && row?.IsMacStreamEnabled != true
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "disconnect":
                case "reconnect":
                    // 断开连接 / 重新连接只在存在活动会话时出现。
                    item.Visibility = row?.HasActiveSession == true ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "direct":
                    item.Visibility = row?.CanConnectDirect == true ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "winstream":
                    // Windows 点对点直连与标准 RDP 已彻底解耦，不再弹出混淆的「Windows 高速画面 / 标准 RDP」二级菜单。
                    item.Visibility = Visibility.Collapsed;
                    break;
                case "savep2p":
                    item.Visibility = row?.IsTransientP2pPeer == true ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "unbind_p2p":
                    item.Visibility = canManageSavedRow && row?.CanUnbindP2pTarget == true
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "powershell":
                    item.Visibility = vm.CanOpenPowerShell(row) && row?.IsTransientP2pPeer != true ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "copyaddress":
                    item.Visibility = Visibility.Visible;
                    item.Header = row?.IsP2pConnection == true ? "复制设备识别码" : "复制地址";
                    item.IsEnabled = !string.IsNullOrEmpty(row?.CopyableAddress);
                    break;
                case "test":
                case "favorite":
                    if (item.Tag as string == "test")
                    {
                        item.Visibility = row?.IsP2pConnection == true ? Visibility.Collapsed : Visibility.Visible;
                        break;
                    }
                    // 收藏页（Filter=Favorites）展示的都是收藏，恒「取消收藏」；其它页按行当前状态。
                    item.Visibility = row?.IsTransientP2pPeer == true ? Visibility.Collapsed : Visibility.Visible;
                    var favorited = vm.Filter == ConnectionFilter.Favorites || row?.IsFavorite == true;
                    item.Header = favorited ? "取消收藏" : "收藏";
                    MenuItemAssist.SetIconKey(item, favorited ? "Ui.Favorite.Filled" : "Ui.Favorite");
                    break;
                case "acceleration":
                    ConfigureAccelerationSubmenu(item, vm, row);
                    break;
                case "macstream":
                    ConfigureMacStreamSubmenu(item, vm, row);
                    break;
                case "wake":
                    item.Visibility = vm.SupportsWake && row?.IsP2pConnection != true ? Visibility.Visible : Visibility.Collapsed;
                    item.Header = vm.IsWaitingForWake(row) ? "取消唤醒后连接" : "网络唤醒";
                    break;
                case "edit":
                case "duplicate":
                case "move":
                case "credential":
                case "delete":
                    var hideForWinDirect = row?.IsWindowsDirectConnection == true && item.Tag as string is "edit" or "duplicate" or "move" or "credential";
                    item.Visibility = canManageSavedRow && row?.IsTransientP2pPeer != true && !hideForWinDirect
                        ? Visibility.Visible
                        : (item.Tag as string == "delete" && row?.IsWindowsDirectConnection == true && !row.IsTransientP2pPeer
                            ? Visibility.Visible
                            : Visibility.Collapsed);
                    break;
                case "locate":
                    item.Visibility = canManageSavedRow || row?.IsTransientP2pPeer == true || row?.IsWindowsDirectConnection == true ? Visibility.Collapsed : Visibility.Visible;
                    break;
                case "filetransfer":
                    item.Visibility = row?.IsLocalSelfDevice == true ? Visibility.Collapsed : Visibility.Visible;
                    item.Header = row?.Profile.FileTransfer.ResolveChannel(row.Profile) == FileTransferChannel.P2pFile
                        ? "文件传输 (P2P)…"
                        : "文件传输…";
                    // 纯 VNC 协议本身没有文件传输通道：菜单项置灰并在提示里说明，而不是悄悄隐藏让人找不到。
                    item.IsEnabled = row?.SupportsFileTransfer != false;
                    item.ToolTip = row?.FileTransferHint;
                    break;
            }
        }

        ContextMenuSeparators.Normalize(menu);
    }

    /// <summary>行菜单里需要按行动态填充的子菜单：移动到分组、更改凭据。</summary>
    private void PopulateRowSubmenus(ContextMenu menu, ConnectionItemViewModel? connection)
    {
        PopulateMoveToGroup(menu, connection);
        PopulateChangeCredential(menu, connection);
    }

    /// <summary>「更改凭据」子菜单的一项：Tag 携带目标凭据（null = 未指定）。</summary>
    private sealed record CredentialChoice(Guid? Id);

    private void PopulateChangeCredential(ContextMenu menu, ConnectionItemViewModel? connection)
    {
        var credentialItem = menu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(m => Equals(m.Tag, "credential"));
        if (credentialItem is null || ViewModel is null)
        {
            return;
        }

        menu.DataContext = connection;
        credentialItem.Items.Clear();
        credentialItem.IsEnabled = connection is not null;

        var current = connection?.Profile.CredentialId;
        credentialItem.Items.Add(CreateCredentialChoice("未指定", null, connection, current));
        foreach (var choice in ViewModel.CredentialChoices)
        {
            credentialItem.Items.Add(CreateCredentialChoice(choice.Value, choice.Key, connection, current));
        }
    }

    private MenuItem CreateCredentialChoice(string name, Guid? id, ConnectionItemViewModel? connection, Guid? current)
    {
        var item = new MenuItem
        {
            // 当前引用的那项置灰，右侧标注「当前」。
            Header = name,
            InputGestureText = id == current ? "当前" : string.Empty,
            Tag = new CredentialChoice(id),
            DataContext = connection,
            IsEnabled = connection is not null && id != current,
        };
        item.Click += OnChangeCredentialClick;
        return item;
    }

    private void OnChangeCredentialSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Parent: ContextMenu menu })
        {
            var connection = menu.DataContext as ConnectionItemViewModel
                ?? (menu.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel;
            PopulateChangeCredential(menu, connection);
        }
    }

    private void OnJumpHostSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem jumpMenu || !ReferenceEquals(e.OriginalSource, jumpMenu) || ViewModel is not { } vm) return;
        e.Handled = true;
        var menu = FindParentContextMenu(jumpMenu);
        var row = menu?.DataContext as ConnectionItemViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel
            ?? jumpMenu.DataContext as ConnectionItemViewModel;
        if (row is null) return;

        jumpMenu.Items.Clear();
        var currentJumpId = row.Profile.Network.JumpConnectionId;

        var noneItem = new MenuItem
        {
            Header = "无",
            IsCheckable = true,
            IsChecked = currentJumpId is null,
        };
        noneItem.Click += (_, _) => _ = vm.SetJumpConnectionForRowAsync(row, null);
        jumpMenu.Items.Add(noneItem);

        var candidates = vm.GetJumpHostCandidates(row);
        if (candidates.Count > 0) jumpMenu.Items.Add(new Separator());
        foreach (var ssh in candidates)
        {
            var targetId = ssh.Id;
            var sItem = new MenuItem
            {
                Header = $"{ssh.Name}（{ssh.Host}）",
                IsCheckable = true,
                IsChecked = currentJumpId == targetId,
            };
            sItem.Click += (_, _) => _ = vm.SetJumpConnectionForRowAsync(row, targetId);
            jumpMenu.Items.Add(sItem);
        }

        if (row.IsWindowsDirectConnection || row.IsMacDirectConnection)
        {
            jumpMenu.Items.Add(new Separator());
            var curHost = (row.Profile.Host ?? string.Empty).Trim();
            var hostText = string.IsNullOrEmpty(curHost) || curHost.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                ? "未设置"
                : curHost;
            var hostItem = new MenuItem { Header = $"设置内网地址（{hostText}）…" };
            MenuItemAssist.SetIconKey(hostItem, "Ui.Edit");
            hostItem.Click += (_, _) => _ = vm.EditWindowsDirectHostAsync(row);
            jumpMenu.Items.Add(hostItem);
        }
    }

    private async void OnChangeCredentialClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: CredentialChoice choice }
            && ResolveItem(sender) is { } connection
            && ViewModel is { } viewModel)
        {
            await viewModel.ChangeCredentialAsync(connection, choice.Id);
        }
    }

    // 空白处右键菜单：新建主机连接 / 新建凭据 / 刷新。
    private void OnBlankNewConnectionClick(object sender, RoutedEventArgs e)
        => ViewModel?.CreateCommand.Execute(null);

    private void OnBlankNewCredentialClick(object sender, RoutedEventArgs e)
        => ViewModel?.RequestNewCredentialCommand.Execute(null);

    private void OnBlankRefreshClick(object sender, RoutedEventArgs e)
        => ViewModel?.RefreshCommand.Execute(null);

    private void OnBlankRediscoverClick(object sender, RoutedEventArgs e)
        => ViewModel?.RediscoverP2pPeersCommand.Execute(null);

    private void PopulateMoveToGroup(ContextMenu menu, ConnectionItemViewModel? connection)
    {
        var moveItem = menu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(m => Equals(m.Tag, "move"));
        if (moveItem is null || ViewModel is null)
        {
            return;
        }

        menu.DataContext = connection;
        moveItem.Items.Clear();
        moveItem.IsEnabled = connection is not null;

        var currentGroupId = connection?.Profile.GroupId == ConnectionGroup.UngroupedId
            ? null
            : connection?.Profile.GroupId;

        foreach (var target in ViewModel.GroupTargets)
        {
            var sub = CreateMoveTargetMenuItem(target, connection, currentGroupId);
            sub.Click += OnMoveToGroupClick;
            moveItem.Items.Add(sub);
        }
    }

    private void OnMoveToGroupSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Parent: ContextMenu menu })
        {
            var connection = menu.DataContext as ConnectionItemViewModel
                ?? (menu.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel;
            PopulateMoveToGroup(menu, connection);
        }
    }

    private static MenuItem CreateMoveTargetMenuItem(
        GroupTargetOption target,
        ConnectionItemViewModel? connection,
        Guid? currentGroupId)
        => new()
        {
            Header = new string(' ', target.Depth * 2) + target.Name,
            Tag = target,
            DataContext = connection,
            IsEnabled = connection is not null && target.GroupId != currentGroupId
        };

    private async void OnMoveToGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: GroupTargetOption target }
            && ResolveItem(sender) is { } connection
            && ViewModel is { } viewModel)
        {
            await viewModel.MoveConnectionToGroupAsync(connection, target.GroupId);
        }
    }

    private async void OnConnectMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            if (item.IsLocalSelfDevice)
            {
                OnDirectStatusClick(sender, e);
                return;
            }
            await viewModel.ConnectAsync(item);
        }
    }

    /// <summary>行悬停浮出的「连接」按钮：DataContext 即该行 VM。</summary>
    private async void OnWakeMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.WakeCommand.ExecuteAsync(item);
        }
    }

    private static void ConfigureAccelerationSubmenu(MenuItem accelMenu, ConnectionsPageViewModel vm, ConnectionItemViewModel? row)
    {
        var visible = vm.IsAccelerationAvailable && row?.Profile.Protocol == ProtocolType.Ssh;
        accelMenu.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible || row is null) return;

        // 菜单项标题保持简洁稳定；状态由行内图标与子菜单首行状态点表达。
        accelMenu.Header = "网络代理";
    }

    private void OnAccelerationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem accelMenu || !ReferenceEquals(e.OriginalSource, accelMenu) || ViewModel is not { } vm) return;
        e.Handled = true;
        var menu = FindParentContextMenu(accelMenu);
        var row = menu?.DataContext as ConnectionItemViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel
            ?? accelMenu.DataContext as ConnectionItemViewModel;
        if (row is null || row.Profile.Protocol != ProtocolType.Ssh) return;

        var linkedNode = vm.GetLinkedAccelerationNode(row);
        var deployed = linkedNode is not null;
        var isAdmin = linkedNode?.IsAdmin != false;
        var active = vm.IsAccelerationTarget(row);
        var busy = vm.IsAccelerationBusy;
        var (statusBrushKey, statusText) = vm.GetAccelerationStatusDisplay(row);

        accelMenu.Items.Clear();

        var statusDot = new System.Windows.Shapes.Ellipse
        {
            Width = 8, Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, statusBrushKey);
        accelMenu.Items.Add(new MenuItem { Header = statusText, Icon = statusDot, IsEnabled = false });
        accelMenu.Items.Add(new Separator());

        MenuItem Add(string header, string iconKey, RoutedEventHandler? onClick, bool enabled = true, bool isDanger = false)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            MenuItemAssist.SetIconKey(mi, iconKey);
            if (isDanger) MenuItemAssist.SetIsDanger(mi, true);
            if (onClick is not null) mi.Click += onClick;
            accelMenu.Items.Add(mi);
            return mi;
        }

        if (active)
        {
            Add("停止代理", "Ui.Disconnected", (_, _) => _ = vm.StopAccelerationForRowCommand.ExecuteAsync(null), !busy);
            Add("测试连接", "Ui.Connect", (_, _) => _ = vm.TestAccelerationForRowCommand.ExecuteAsync(null), !busy);
            Add("复制 PowerShell 代理命令", "Ui.Copy", (_, _) => _ = vm.CopyAccelerationEnvCommand.ExecuteAsync(null), !busy);
            Add("复制共享链接", "Ui.Copy", (_, _) => _ = vm.ShareAccelerationForRowCommand.ExecuteAsync(row), !busy);
            accelMenu.Items.Add(new Separator());
        }
        else if (deployed)
        {
            Add("启动代理", "Ui.Proxy", (_, _) => _ = vm.StartAccelerationProxyCommand.ExecuteAsync(row), !busy);
            Add("复制共享链接", "Ui.Copy", (_, _) => _ = vm.ShareAccelerationForRowCommand.ExecuteAsync(row), !busy);
            accelMenu.Items.Add(new Separator());
        }
        else
        {
            Add("启用网络代理…", "Ui.Proxy", (_, _) => _ = vm.DeployAccelerationForRowCommand.ExecuteAsync(row), !busy);
            Add("接入现有服务并启动", "Ui.Connect", (_, _) => _ = vm.AdoptAccelerationForRowCommand.ExecuteAsync(row), !busy);
            accelMenu.Items.Add(new Separator());
        }

        Add("管理用户…", "Ui.Edit", (_, _) => _ = vm.ManageAccelerationUsersForRowCommand.ExecuteAsync(row), !busy);
        Add("检查远程环境与 BBR", "Ui.Pending", (_, _) => _ = vm.ProbeAccelerationForRowCommand.ExecuteAsync(row), !busy);
        if (deployed && isAdmin)
        {
            Add("重新部署或更新…", "Ui.Add", (_, _) => _ = vm.DeployAccelerationForRowCommand.ExecuteAsync(row), !busy);
            Add("更改端口并重新部署…", "Ui.Edit", (_, _) => _ = vm.ChangePortAndRedeployCommand.ExecuteAsync(row), !busy);
        }
        Add("网络代理设置…", "Ui.Settings", (_, _) => vm.OpenAccelerationSettingsCommand.Execute(null));

        if (deployed)
        {
            accelMenu.Items.Add(new Separator());
            if (isAdmin)
                Add("卸载远程服务…", "Ui.Delete", (_, _) => _ = vm.UninstallAccelerationForRowCommand.ExecuteAsync(row), !busy, isDanger: true);
            else
                Add("移除本设备…", "Ui.Delete", (_, _) => _ = vm.RemoveSelfDeviceForRowCommand.ExecuteAsync(row), !busy, isDanger: true);
        }
    }

    private static void ConfigureWinStreamSubmenu(MenuItem winMenu, ConnectionsPageViewModel vm, ConnectionItemViewModel? row)
    {
        if (!vm.CanOpenWinStream(row))
        {
            winMenu.Visibility = Visibility.Collapsed;
            return;
        }
        winMenu.Visibility = Visibility.Visible;
        winMenu.Header = row!.Profile.Rdp.PreferWinStream ? "Windows 高速画面（默认）" : "Windows 高速画面";
        winMenu.Tag = "winstream";
        winMenu.DataContext = row;
    }

    private void OnWinStreamSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem winMenu || ViewModel is not { } vm) return;
        var row = winMenu.DataContext as ConnectionItemViewModel ?? ResolveItem(winMenu);
        if (row is null || !vm.CanOpenWinStream(row)) return;

        winMenu.Items.Clear();

        void Add(string header, string? iconKey, RoutedEventHandler onClick, bool isChecked = false)
        {
            var mi = new MenuItem
            {
                Header = header,
                IsCheckable = isChecked,
                IsChecked = isChecked,
            };
            if (!string.IsNullOrEmpty(iconKey))
                MenuItemAssist.SetIconKey(mi, iconKey);
            mi.Click += onClick;
            winMenu.Items.Add(mi);
        }

        var statusLine = row.IsP2pOnline
            ? (row.IsP2pWinStreamReady ? "直连在线 · 支持高速画面" : "直连在线")
            : "等待对端上线";
        winMenu.Items.Add(new MenuItem { Header = statusLine, IsEnabled = false });
        winMenu.Items.Add(new Separator());

        Add("高速画面连接", "Ui.Connect", (_, _) => vm.OpenWinStreamForItem(row));
        Add("标准 RDP 连接", "Ui.Connect", (_, _) => vm.OpenStandardRdpForItem(row));
        winMenu.Items.Add(new Separator());
        var preferItem = new MenuItem
        {
            Header = "默认使用高速画面",
            IsCheckable = true,
            IsChecked = row.Profile.Rdp.PreferWinStream,
        };
        preferItem.Click += (_, _) => _ = vm.TogglePreferWinStreamAsync(row);
        winMenu.Items.Add(preferItem);
    }

    private static void ConfigureMacStreamSubmenu(MenuItem macMenu, ConnectionsPageViewModel vm, ConnectionItemViewModel? row)
    {
        if (!vm.CanConfigureMacStream(row))
        {
            macMenu.Visibility = Visibility.Collapsed;
            return;
        }
        macMenu.Visibility = Visibility.Visible;
        macMenu.Items.Clear();
        macMenu.Items.Add(new MenuItem { Header = "正在读取状态…", IsEnabled = false });
    }

    private void OnMacStreamSubmenuOpened(object sender, RoutedEventArgs e)
    {
        // SubmenuOpened 是冒泡事件：必须校验 OriginalSource 避免展开二级子菜单（画面画质 / 关联 SSH）时误触发父级重建！
        if (sender is not MenuItem macMenu || !ReferenceEquals(e.OriginalSource, macMenu) || ViewModel is not { } vm) return;
        e.Handled = true;
        var menu = FindParentContextMenu(macMenu);
        var row = menu?.DataContext as ConnectionItemViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel
            ?? macMenu.DataContext as ConnectionItemViewModel;
        if (!vm.CanConfigureMacStream(row) || row is null) return;

        var deployed = row.HasMacStreamDeployed;
        var hasManagement = row.HasMacStreamManagement;
        var enabled = row.IsMacStreamEnabled;
        var quality = row.Profile.Vnc.MacStream.Quality;

        macMenu.Items.Clear();

        MenuItem Add(string header, string iconKey, RoutedEventHandler? onClick, bool isCheckable = false, bool isChecked = false, bool isDanger = false)
        {
            var mi = new MenuItem { Header = header, IsCheckable = isCheckable, IsChecked = isChecked };
            if (!isCheckable && !string.IsNullOrEmpty(iconKey)) MenuItemAssist.SetIconKey(mi, iconKey);
            if (isDanger) MenuItemAssist.SetIsDanger(mi, true);
            if (onClick is not null) mi.Click += onClick;
            macMenu.Items.Add(mi);
            return mi;
        }

        void AppendMacSshAndQualitySubmenus()
        {
            var qualityMenu = new MenuItem { Header = "画质" };
            MenuItemAssist.SetIconKey(qualityMenu, "Ui.Resolution");
            void AddQuality(string label, RemoteFlow.Core.MacStream.MacStreamQuality q)
            {
                var qItem = new MenuItem { Header = label, IsCheckable = true, IsChecked = quality == q };
                qItem.Click += (_, _) => _ = vm.SetMacStreamQualityForRowAsync(row, q);
                qualityMenu.Items.Add(qItem);
            }
            AddQuality("流畅", RemoteFlow.Core.MacStream.MacStreamQuality.Smooth);
            AddQuality("均衡", RemoteFlow.Core.MacStream.MacStreamQuality.Balanced);
            AddQuality("超清", RemoteFlow.Core.MacStream.MacStreamQuality.Retina);
            macMenu.Items.Add(qualityMenu);

            var linkedId = row.Profile.Vnc.MacStream.LinkedSshProfileId;
            var sshMenu = new MenuItem { Header = "关联 SSH" };
            MenuItemAssist.SetIconKey(sshMenu, "Ui.ProtocolSsh");
            var noneItem = new MenuItem
            {
                Header = "无",
                IsCheckable = true,
                IsChecked = linkedId == RemoteFlow.Core.MacStream.MacStreamOptions.UnlinkedSshId,
            };
            noneItem.Click += (_, _) => _ = vm.SetMacStreamLinkedSshForRowAsync(row, RemoteFlow.Core.MacStream.MacStreamOptions.UnlinkedSshId);
            sshMenu.Items.Add(noneItem);

            var autoItem = new MenuItem { Header = "自动匹配", IsCheckable = true, IsChecked = linkedId is null };
            autoItem.Click += (_, _) => _ = vm.SetMacStreamLinkedSshForRowAsync(row, null);
            sshMenu.Items.Add(autoItem);

            var candidates = vm.GetMacSshCandidates(row.Profile);
            if (candidates.Count > 0) sshMenu.Items.Add(new Separator());
            foreach (var ssh in candidates)
            {
                var targetId = ssh.Id;
                var sItem = new MenuItem { Header = $"{ssh.Name}（{ssh.Host}:{ssh.Port}）", IsCheckable = true, IsChecked = linkedId == targetId };
                sItem.Click += (_, _) => _ = vm.SetMacStreamLinkedSshForRowAsync(row, targetId);
                sshMenu.Items.Add(sItem);
            }
            macMenu.Items.Add(sshMenu);
        }

        if (hasManagement)
        {
            var verNote = row.HasAgentVersionBadge ? $" · {row.AgentVersionDisplay}" : string.Empty;
            var statusLabel = enabled
                ? (row.IsP2pConnection
                    ? (row.IsP2pOnline ? $"在线 · 对等直连 (P2P){verNote}" : (deployed ? "已启用 · 局域网或 SSH 隧道" : "对等直连离线"))
                    : "已启用 · 局域网或 SSH 隧道")
                : "已停用";
            macMenu.Items.Add(new MenuItem { Header = statusLabel, IsEnabled = false });
            macMenu.Items.Add(new Separator());
            if (deployed)
            {
                Add("设为默认模式", string.Empty,
                    (_, _) => _ = vm.ToggleMacStreamEnabledForRowCommand.ExecuteAsync(row),
                    isCheckable: true, isChecked: enabled);
            }
            Add("以标准 VNC 连接", "Ui.ProtocolVnc",
                (_, _) => vm.OpenStandardVncForRowCommand.Execute(row));
            macMenu.Items.Add(new Separator());
            AppendMacSshAndQualitySubmenus();
            macMenu.Items.Add(new Separator());
            if (row.IsP2pConnection)
            {
                Add("重新启用对等直连 (P2P)…", "ResourceIcon.Direct", (_, _) => _ = vm.EnableMacP2pForRowCommand.ExecuteAsync(row));
                Add("停用对等直连 (P2P)", "Ui.Disconnected", (_, _) => _ = vm.DisableMacP2pForRowCommand.ExecuteAsync(row));
            }
            else
            {
                Add("启用对等直连 (P2P)…", "ResourceIcon.Direct", (_, _) => _ = vm.EnableMacP2pForRowCommand.ExecuteAsync(row));
            }

            var maintMenu = new MenuItem { Header = "维护" };
            MenuItemAssist.SetIconKey(maintMenu, "Ui.Settings");
            void AddMaint(string header, string? iconKey, RoutedEventHandler onClick, bool isDanger = false)
            {
                var mi = new MenuItem { Header = header };
                if (!string.IsNullOrEmpty(iconKey)) MenuItemAssist.SetIconKey(mi, iconKey);
                if (isDanger) MenuItemAssist.SetIsDanger(mi, true);
                mi.Click += onClick;
                maintMenu.Items.Add(mi);
            }
            AddMaint("检查状态与权限", "Ui.Pending", (_, _) => _ = vm.ProbeMacStreamForRowCommand.ExecuteAsync(row));
            AddMaint("同步凭据", "Ui.Connect", (_, _) => _ = vm.AdoptMacStreamForRowCommand.ExecuteAsync(row));
            AddMaint("重新启动代理", "Ui.Refresh", (_, _) => _ = vm.RestartMacStreamForRowCommand.ExecuteAsync(row));
            AddMaint("更新或重新部署代理…", "Ui.Download", (_, _) => _ = vm.DeployMacStreamForRowCommand.ExecuteAsync(row));
            AddMaint("导出脱机安装脚本…", "Ui.Save", (_, _) => _ = vm.ExportMacAgentInstallerCommand.ExecuteAsync(null));
            maintMenu.Items.Add(new Separator());
            AddMaint("卸载代理…", "Ui.Delete", (_, _) => _ = vm.UninstallMacStreamForRowCommand.ExecuteAsync(row), isDanger: true);
            macMenu.Items.Add(maintMenu);
        }
        else
        {
            Add("启用高速画面…", "Ui.FastStream", (_, _) => _ = vm.EnableMacStreamWizardForRowCommand.ExecuteAsync(row));
            Add("检查状态", "Ui.Pending", (_, _) => _ = vm.ProbeMacStreamForRowCommand.ExecuteAsync(row));
            Add("导出脱机安装脚本…", "Ui.Save", (_, _) => _ = vm.ExportMacAgentInstallerCommand.ExecuteAsync(null));
            macMenu.Items.Add(new Separator());
            AppendMacSshAndQualitySubmenus();
        }
    }

    private static ContextMenu? FindParentContextMenu(DependencyObject element)
    {
        for (var cur = element; cur is not null; cur = System.Windows.LogicalTreeHelper.GetParent(cur))
        {
            if (cur is ContextMenu cm) return cm;
        }
        return null;
    }

    private async void OnRowConnectClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionItemViewModel item
            && ViewModel is { IsMultiSelect: false } viewModel)
        {
            if (item.IsLocalSelfDevice)
            {
                OnDirectStatusClick(sender, e);
                return;
            }
            await viewModel.ConnectAsync(item);
        }
    }

    /// <summary>「断开连接」：关闭该连接的全部活动会话（含连接中 / 失败未清）。</summary>
    private async void OnReconnectMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.ReconnectItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnDisconnectMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.DisconnectItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnEditMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.EditCommand.ExecuteAsync(item);
        }
    }

    private async void OnDuplicateMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.DuplicateCommand.ExecuteAsync(item);
        }
    }

    private async void OnDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.DeleteCommand.ExecuteAsync(item);
        }
    }

    private async void OnToggleFavoriteMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.ToggleFavoriteCommand.ExecuteAsync(item);
        }
    }

    private async void OnTestMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.TestConnectionCommand.ExecuteAsync(item);
        }
    }

    /// <summary>已有会话时强制再开一个（跳过「聚焦已有会话」的去重）。</summary>
    private void OnNewSessionMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.NewSessionCommand.Execute(item);
        }
    }

    /// <summary>本次不经跳转主机，直接连接目标。</summary>
    private void OnDirectConnectMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.ConnectDirectCommand.Execute(item);
        }
    }

    private void OnCopyAddressMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && !string.IsNullOrEmpty(item.CopyableAddress))
        {
            ClipboardText.TryCopy(item.CopyableAddress);
        }
    }

    private void OnFallbackStandardRdpMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenStandardRdpForItem(item);
        }
    }

    private void OnMacStreamTunnelMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenMacStreamTunnelForRowCommand.Execute(item);
        }
    }

    private void OnWinStreamTunnelMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenWinStreamTunnelForRowCommand.Execute(item);
        }
    }

    private void OnFallbackStandardVncMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenStandardVncForRowCommand.Execute(item);
        }
    }

    /// <summary>在工作区打开文件传输 Tab（不建立会话）。</summary>
    private void OnWinStreamMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenWinStreamForItem(item);
        }
    }

    private void OnSaveTransientP2pMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            _ = viewModel.SaveTransientP2pItemAsync(item);
        }
    }

    private void OnUnbindP2pMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            _ = viewModel.UnbindP2pTargetForRowCommand.ExecuteAsync(item);
        }
    }

    private void OnPowerShellMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenPowerShellCommand.Execute(item);
        }
    }

    private void OnFileTransferMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.OpenFileTransferCommand.Execute(item);
        }
    }

    /// <summary>「在工作台中显示」：切到全部视图并让该连接可见、选中。</summary>
    private void OnLocateMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            viewModel.SelectById(item.Id);
        }
    }

    // ── 批量动作条菜单 ─────────────────────────────────────────

    private async void OnBatchMoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm)
        {
            return;
        }

        var menu = new ContextMenu();
        foreach (var target in vm.GroupTargets)
        {
            var sub = new MenuItem
            {
                Header = new string(' ', target.Depth * 2) + target.Name,
                Tag = target
            };
            sub.Click += async (_, _) =>
            {
                if (sub.Tag is GroupTargetOption g)
                {
                    await vm.MoveSelectedToGroupAsync(g.GroupId);
                }
            };
            menu.Items.Add(sub);
        }

        OpenBatchMenu(button, menu);
    }

    private async void OnBatchTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm)
        {
            return;
        }

        var tags = await LoadTagsAsync(vm);
        var menu = new ContextMenu();

        if (tags.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "还没有标签", IsEnabled = false });
        }
        else
        {
            foreach (var tag in tags)
            {
                menu.Items.Add(new MenuItem
                {
                    Header = tag.Name,
                    Command = vm.AddTagToSelectedCommand,
                    CommandParameter = tag
                });
            }
        }

        OpenBatchMenu(button, menu);
    }

    /// <summary>「更多 ▾」：低频但仍有用，避免与高频操作同排堆叠。</summary>
    private async void OnBatchMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm)
        {
            return;
        }

        var menu = new ContextMenu();

        var tags = await LoadTagsAsync(vm);
        if (tags.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "移除标签", IsEnabled = false });
        }
        else
        {
            var remove = new MenuItem { Header = "移除标签" }.WithIcon("Ui.Tag");
            foreach (var tag in tags)
            {
                remove.Items.Add(new MenuItem
                {
                    Header = tag.Name,
                    Command = vm.RemoveTagFromSelectedCommand,
                    CommandParameter = tag
                });
            }

            menu.Items.Add(remove);
        }

        OpenBatchMenu(button, menu);
    }

    /// <summary>
    /// 动作条「批量操作 ▾」：全选 / 取消选择与批量动作的快捷菜单
    /// （多选模式的开关在筛选行末的图标 ToggleButton 上）。
    /// </summary>
    /// <summary>列头点击排序：Tag 里放排序方式（Name / Protocol / LastConnected）。</summary>
    private void OnSortHeaderClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }
            && Enum.TryParse<ConnectionSortMode>(tag, out var mode))
        {
            ViewModel?.SortByCommand.Execute(mode);
            e.Handled = true;
        }
    }

    private async void OnBatchOperationsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm)
        {
            return;
        }

        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "全选当前列表", Command = vm.SelectAllVisibleCommand }.WithIcon("Ui.Checklist"));
        menu.Items.Add(new MenuItem
        {
            Header = "取消选择",
            Command = vm.ClearSelectionCommand,
            IsEnabled = vm.HasSelection
        }.WithIcon("Ui.Clear"));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "批量连接",
            Command = vm.ConnectSelectedCommand,
            IsEnabled = vm.HasSelection
        }.WithIcon("Ui.Connect"));
        menu.Items.Add(new MenuItem
        {
            Header = vm.FavoriteActionText,
            Command = vm.ToggleFavoriteSelectedCommand,
            IsEnabled = vm.HasSelection
        }.WithIcon("Ui.Favorite"));

        var targets = vm.GroupTargets;
        if (targets.Count > 0 && vm.HasSelection)
        {
            var move = new MenuItem { Header = "移动到分组" }.WithIcon("Ui.Folder");
            foreach (var target in targets)
            {
                var captured = target;
                var sub = new MenuItem { Header = target.Name, Tag = captured };
                sub.Click += async (_, _) => await vm.MoveSelectedToGroupAsync(captured.GroupId);
                move.Items.Add(sub);
            }
            menu.Items.Add(move);
        }

        var tags = await LoadTagsAsync(vm);
        if (tags.Count > 0 && vm.HasSelection)
        {
            var addTags = new MenuItem { Header = "添加标签" }.WithIcon("Ui.Tag");
            foreach (var tag in tags)
            {
                addTags.Items.Add(new MenuItem
                {
                    Header = tag.Name,
                    Command = vm.AddTagToSelectedCommand,
                    CommandParameter = tag
                });
            }
            menu.Items.Add(addTags);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "删除所选项",
            Command = vm.DeleteSelectedCommand,
            IsEnabled = vm.HasSelection
        }.WithIcon("Ui.Delete").AsDanger());

        OpenBatchMenu(button, menu);
    }

    /// <summary>动作条「…」：对当前选中行的低频操作。</summary>
    private void OnRowActionsMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm || vm.SelectedItem is not { } item)
        {
            return;
        }

        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "测试连接", Command = vm.TestConnectionCommand, CommandParameter = item }.WithIcon("Ui.Pending"));
        menu.Items.Add(new MenuItem { Header = "创建副本", Command = vm.DuplicateCommand, CommandParameter = item }.WithIcon("Ui.Clipboard"));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "删除连接", Command = vm.DeleteCommand, CommandParameter = item }.WithIcon("Ui.Delete").AsDanger());

        OpenBatchMenu(button, menu);
    }

    /// <summary>列头 CheckBox：全选 / 取消全选当前可见项。</summary>
    private void OnSelectAllHeaderClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (vm.IsAllSelected)
        {
            vm.ClearSelectionCommand.Execute(null);
        }
        else
        {
            vm.SelectAllVisibleCommand.Execute(null);
        }
    }

    private static async Task<IReadOnlyList<Tag>> LoadTagsAsync(ConnectionsPageViewModel vm)
    {
        try
        {
            return await vm.GetTagsAsync();
        }
        catch
        {
            return [];
        }
    }

    private static void OpenBatchMenu(Button button, ContextMenu menu)
    {
        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ── 新建 / 页面快捷键 ────────────────────────────────────────

    private void OnNewConnectionMenuClick(object sender, RoutedEventArgs e)
        => ViewModel?.CreateCommand.Execute(null);

    /// <summary>Ctrl+F 聚焦页内搜索框（Ctrl+K 已用于命令面板）。</summary>
    private void OnPageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusFilter();
            e.Handled = true;
        }
    }

    /// <summary>聚焦页内搜索框（Ctrl+F / 全局焦点搜索的落点）。</summary>
    public void FocusFilter()
    {
        if (PageFilterBox is { IsVisible: true })
        {
            PageFilterBox.Focus();
            PageFilterBox.SelectAll();
        }
    }


    /// <summary>组头 CheckBox 按下 = 全选 / 取消全选该分组（含子分组）。拦截默认三态循环。</summary>
    private void OnGroupHeaderCheckMouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionGroupNodeViewModel node)
        {
            ViewModel?.ToggleGroupSelection(node);
        }

        e.Handled = true;
    }

    /// <summary>从菜单项、菜单自身或 PlacementTarget 解析右键目标连接。</summary>
    private static ConnectionItemViewModel? ResolveItem(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        var menu = item.Parent as ContextMenu;
        return item.DataContext as ConnectionItemViewModel
            ?? menu?.DataContext as ConnectionItemViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?.DataContext as ConnectionItemViewModel;
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
