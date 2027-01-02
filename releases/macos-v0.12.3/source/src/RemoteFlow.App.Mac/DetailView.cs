using System.ComponentModel;
using AppKit;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Ssh;
using RemoteFlow.Protocol.Vnc;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 第三列：详情 / 会话。多态：空态、连接信息卡、连接中、SSH 终端 / VNC 画面、错误、首页、凭据。
/// </summary>
public sealed class DetailView : NSView
{
    private readonly NSView _container = new() { TranslatesAutoresizingMaskIntoConstraints = false };

    public event EventHandler<ConnectionItemViewModel>? ConnectRequested;

    /// <summary>详情检查器点击「传输」按钮（SSH 连接打开 SFTP 文件传输）。</summary>
    public event EventHandler<ConnectionItemViewModel>? FileTransferRequested;

    /// <summary>首页空态的「新建连接」。</summary>
    public event EventHandler? NewConnectionRequested;

    /// <summary>系统外观（浅色/深色）变化通知，用于同步 <see cref="Host.AppKitThemeService"/>。</summary>
    public event EventHandler? EffectiveAppearanceChanged;

    private ConnectionsPageViewModel? _detailVm;
    private bool _wiredDetailVm;
    private bool _showingDetail;
    private bool _detailRebuildQueued;
    private bool _showingHome;
    private bool _wiredHomeVm;
    private bool _homeRebuildQueued;

    // 首页日期行的秒级刷新：仅当「设置 → 首页时间行」含时间时启用，离开首页即停。
    private NSTimer? _homeClockTimer;
    private NSTextField? _homeDateLine;

    public DetailView()
    {
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshGround();
        AddSubview(_container);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _container.LeadingAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.LeadingAnchor),
            _container.TrailingAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TrailingAnchor),
            _container.TopAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TopAnchor),
            _container.BottomAnchor.ConstraintEqualTo(BottomAnchor),
        });

        ShowEmpty();
    }

    public override bool IsFlipped => true;

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshGround();
        EffectiveAppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public override void ViewDidMoveToWindow()
    {
        base.ViewDidMoveToWindow();
        if (Window is null)
        {
            _homeClockTimer?.Invalidate();
            _homeClockTimer = null;
        }
        else if (_showingHome)
        {
            StartHomeClock();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _homeClockTimer?.Invalidate();
            _homeClockTimer = null;
            _credentialListSource?.Dispose();
            _credentialListSource = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>页面底衬 —— 卡片之外那片区域。用调色板的近白底，别让卡片糊在灰里。</summary>
    private void RefreshGround()
        => Palette.With(this, () => Layer!.BackgroundColor = Palette.PageGround(this).CGColor);

    /// <summary>窗口材质 / 透明度设置变化后由 <see cref="MainWindowController"/> 调用：
    /// 重算自身底衬，并顺带刷新已经构建过的设置页（它是唯一另一个持久持有 PageGround 的视图）。</summary>
    internal void RefreshGlassAppearance()
    {
        ViewDidChangeEffectiveAppearance();
        _settings?.ViewDidChangeEffectiveAppearance();
    }

    public void ShowEmpty()
        => Swap(EmptyState("选择一个连接", "从左侧列表选择，或用工具栏“＋”新建连接。", "rectangle.connected.to.line.below"));

    /// <summary>连接详情。绑 <see cref="ConnectionsPageViewModel"/> 的 SelectedItem 及其
    /// 异步加载的历史 / 迷你图 / 会话状态；相关属性变化时重建。</summary>
    public void ShowConnection(ConnectionsPageViewModel vm)
    {
        _detailVm = vm;
        if (!_wiredDetailVm)
        {
            vm.PropertyChanged += OnDetailVmChanged;
            _wiredDetailVm = true;
        }

        RebuildDetail();
    }

    private void OnDetailVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (
            nameof(ConnectionsPageViewModel.SelectedItemHasHistory)
            or nameof(ConnectionsPageViewModel.SelectedConnectionStatusText)
            or nameof(ConnectionsPageViewModel.SelectedLastConnectedText)
            or nameof(ConnectionsPageViewModel.SelectedLastDurationText)
            or nameof(ConnectionsPageViewModel.SelectedTotalConnectionsText)))
        {
            return;
        }

        if (_detailRebuildQueued) return;
        _detailRebuildQueued = true;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _detailRebuildQueued = false;
            if (_showingDetail)
            {
                RebuildDetail();
            }
        });
    }

    private void RebuildDetail()
    {
        if (_detailVm?.SelectedItem is { } c)
        {
            SafeSwap(() => BuildDetail(_detailVm, c), "连接详情");
            _showingDetail = true;
        }
    }

    public void ShowConnecting(string name)
        => Swap(MakeConnectingPlaceholder(name));

    /// <summary>独立的连接中画面。宿主把它作为会话舞台内容展示时，
    /// 不会被误判成普通详情页而保留资源栏与连接列表。</summary>
    public NSView MakeConnectingPlaceholder(string name)
        => Centered(Spinner(), $"正在连接 {name}…");

    // 会话视图的生命周期与多 Tab 由 MainWindowController 管理，这里只负责构造。
    public SshTerminalView MakeSshTerminal(SshSession session) => new(session);

    public VncScreenView MakeVncScreen(VncSession session) => new(session);

    public RdpScreenView MakeRdpScreen(RemoteFlow.Protocol.Rdp.Mac.RdpSession session) => new(session);

    public NSView MakeSessionPlaceholder(string name)
        => Centered(Icon("checkmark.circle", 40, NSColor.SystemGreen), $"已连接 {name}",
            "该协议的会话画面尚未接入本区域。");

    /// <summary>错误占位。<paramref name="title"/> 一句话说清出了什么事，正文给可操作的建议。</summary>
    public void ShowError(string message) => ShowError("连接失败", message);

    public void ShowError(string title, string message)
        => Swap(Centered(Icon("exclamationmark.triangle", 40, NSColor.SystemOrange), title, message));

    public void ShowSessionInfo(string name, string title, string body)
        => Swap(Centered(Icon("display", 40, NSColor.SystemBlue), title, body));

    public void ShowHome(HomePageViewModel vm)
    {
        _homeVm = vm;
        if (!_wiredHomeVm)
        {
            vm.PropertyChanged += OnHomeVmChanged;
            _wiredHomeVm = true;
        }

        SwapHome(vm);
        _ = ReloadHomeAsync(vm);
    }

    private void OnHomeVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_showingHome || _homeVm is null) return;
        if (e.PropertyName is not (
            nameof(HomePageViewModel.TotalConnections)
            or nameof(HomePageViewModel.HasRecent)
            or nameof(HomePageViewModel.HasFavorites)
            or nameof(HomePageViewModel.HasActivity)
            or nameof(HomePageViewModel.ShowSecurityTip)
            or nameof(HomePageViewModel.ConnectedSessions)))
        {
            return;
        }

        if (_homeRebuildQueued) return;
        _homeRebuildQueued = true;
        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            _homeRebuildQueued = false;
            if (_showingHome && _homeVm is not null)
            {
                SwapHome(_homeVm);
            }
        });
    }

    /// <summary>构建首页并（按需）重启日期行秒级刷新。Swap 已把上一个计时器清掉。</summary>
    private void SwapHome(HomePageViewModel vm)
    {
        SafeSwap(() => BuildHome(vm), "首页");
        _showingHome = true;
        StartHomeClock();
    }

    private void StartHomeClock()
    {
        _homeClockTimer?.Invalidate();
        _homeClockTimer = null;

        if (_homeVm is not { ShowHomeClock: true } vm || _homeDateLine is not { } label)
        {
            return;
        }

        _homeClockTimer = NSTimer.CreateRepeatingScheduledTimer(TimeSpan.FromSeconds(1), _ =>
        {
            vm.RefreshClock();
            label.StringValue = vm.DateLine ?? string.Empty;
        });
    }

    private async Task ReloadHomeAsync(HomePageViewModel vm)
    {
        try
        {
            await vm.LoadAsync();
        }
        catch
        {
            // 首页数据加载失败不阻塞界面。
        }

        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (_showingHome)
            {
                SwapHome(vm);
            }
        });
    }

    /// <summary>构造视图时若抛异常，退化为错误占位并把异常写日志，而不是让 ObjC 回调静默吞掉、页面空白。</summary>
    private void SafeSwap(Func<NSView> build, string what)
    {
        try
        {
            Swap(build());
        }
        catch (Exception ex)
        {
            System.Console.Error.WriteLine($"[DetailView] 构造“{what}”失败: {ex}");
            Swap(Centered(Icon("exclamationmark.triangle", 40, NSColor.SystemOrange),
                $"“{what}”渲染失败", ex.Message));
        }
    }

    public void ShowCredentials(CredentialsPageViewModel vm)
    {
        if (_credentialsView is null || !ReferenceEquals(_credentialsVm, vm))
        {
            _credentialListSource?.Dispose();
            _credentialListSource = null;
            _credentialsVm = vm;
            _credentialsView = BuildCredentials(vm);
        }
        SafeSwap(() => _credentialsView, "凭据");
    }

    /// <summary>设置页（内嵌主窗口，不再是独立偏好窗口）。只建一次，切走再切回保留分页选择。</summary>
    public void ShowSettings(SettingsPageViewModel vm, UpdateViewModel? updateVm = null)
    {
        _settings ??= new SettingsPaneView(vm, updateVm);
        SafeSwap(() => _settings, "设置");
    }

    public void ShowVmware(VmwarePageViewModel vm)
    {
        _vmware ??= new VmwarePaneView(vm);
        SafeSwap(() => _vmware, "虚拟化");
    }

    public void ShowTunnels(TunnelsPageViewModel vm)
    {
        _tunnels ??= new TunnelsPaneView(vm);
        SafeSwap(() => _tunnels, "反向隧道");
    }

    public void ShowHelp()
    {
        _help ??= new HelpPaneView();
        SafeSwap(() => _help, "帮助");
    }

    public void ShowAbout(UpdateViewModel updateVm)
    {
        _about ??= new AboutPaneView(updateVm);
        SafeSwap(() => _about, "关于");
    }

    private SettingsPaneView? _settings;
    private VmwarePaneView? _vmware;
    private TunnelsPaneView? _tunnels;
    private HelpPaneView? _help;
    private AboutPaneView? _about;
    private NSView? _credentialsView;
    private CredentialsPageViewModel? _credentialsVm;
    private CredentialListSource? _credentialListSource;

    // ── 连接详情（右侧检查器，1:1 对齐 v3.0 原型 & Windows 0.52.2）──

    private NSView BuildDetail(ConnectionsPageViewModel vm, ConnectionItemViewModel c)
    {
        var col = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 0,
            EdgeInsets = new NSEdgeInsets(16, 0, 24, 0),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        // ── 头部：36×36 图标 + 名称/主机双行 + 收藏星标 + 更多菜单 ──
        var tile = IconTile(c.Profile.Protocol, c.IsConnected, c.IsConnecting, 36, c.DeviceIconKey);
        var name = new NSTextField
        {
            StringValue = c.Name,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(14.5f, NSFontWeight.Semibold),
            TextColor = NSColor.Label,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        name.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        var hostSub = new NSTextField
        {
            StringValue = string.IsNullOrEmpty(c.PortDisplay) ? c.HostDisplay : $"{c.HostDisplay}:{c.PortDisplay}",
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular),
            TextColor = NSColor.SecondaryLabel,
            LineBreakMode = NSLineBreakMode.TruncatingMiddle,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        hostSub.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        var titleStack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        titleStack.AddArrangedSubview(name);
        titleStack.AddArrangedSubview(hostSub);
        titleStack.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);

        var fav = NSButton.CreateButton(string.Empty, () => { vm.ToggleFavoriteCommand.Execute(c); });
        fav.Bordered = false;
        fav.Image = NSImage.GetSystemSymbol(c.IsFavorite ? "star.fill" : "star", null);
        fav.ContentTintColor = c.IsFavorite ? Palette.AccentFavorite() : NSColor.TertiaryLabel;
        fav.SymbolConfiguration = NSImageSymbolConfiguration.Create(13.5f, NSFontWeight.Regular);
        fav.ToolTip = c.IsFavorite ? "取消收藏" : "收藏";
        fav.TranslatesAutoresizingMaskIntoConstraints = false;
        fav.WidthAnchor.ConstraintEqualTo(24).Active = true;
        fav.HeightAnchor.ConstraintEqualTo(24).Active = true;

        var more = NSButton.CreateButton(string.Empty, () => { });
        more.Bordered = false;
        more.Image = NSImage.GetSystemSymbol("ellipsis", null);
        more.ContentTintColor = NSColor.SecondaryLabel;
        more.SymbolConfiguration = NSImageSymbolConfiguration.Create(13.5f, NSFontWeight.Regular);
        more.ToolTip = "更多操作";
        more.TranslatesAutoresizingMaskIntoConstraints = false;
        more.WidthAnchor.ConstraintEqualTo(24).Active = true;
        more.HeightAnchor.ConstraintEqualTo(24).Active = true;
        more.Activated += (_, _) =>
        {
            var menu = new NSMenu();
            menu.AddItem(WinStyle.MenuItem("创建副本", () => vm.DuplicateCommand.Execute(c), "plus.square.on.square"));
            menu.AddItem(WinStyle.MenuItem(c.IsFavorite ? "取消收藏" : "收藏", () => vm.ToggleFavoriteCommand.Execute(c), c.IsFavorite ? "star.slash" : "star"));
            if (!string.IsNullOrWhiteSpace(c.CopyableAddress))
            {
                menu.AddItem(WinStyle.MenuItem("复制地址", () =>
                {
                    var pb = NSPasteboard.GeneralPasteboard;
                    pb.ClearContents();
                    pb.WriteObjects([(Foundation.NSString)c.CopyableAddress]);
                }, "doc.on.doc"));
            }
            if (c.SupportsFileTransfer)
            {
                var item = WinStyle.MenuItem("文件传输", () => FileTransferRequested?.Invoke(this, c), "folder");
                item.ToolTip = c.FileTransferHint;
                menu.AddItem(item);
            }
            menu.AddItem(NSMenuItem.SeparatorItem);
            menu.AddItem(WinStyle.MenuItem("删除连接…", () => vm.DeleteCommand.Execute(c), "trash", danger: true));
            menu.PopUpMenu(null, new CoreGraphics.CGPoint(0, more.Bounds.Height + 2), more);
        };

        var head = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 10,
            Distribution = NSStackViewDistribution.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var headSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        head.AddArrangedSubview(tile);
        head.AddArrangedSubview(titleStack);
        head.AddArrangedSubview(headSpacer);
        head.AddArrangedSubview(fav);
        head.AddArrangedSubview(more);
        headSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        AddFill(col, head);

        // ── 状态胶囊（统一会话状态 + 实时在线探测，与列表状态列保持一致）──
        col.AddArrangedSubview(Gap(10));
        var statusPill = new PillView(10.5f);
        var statusBrushKey = c.ConnectionStatusBrushKey;
        statusPill.ApplyStatus(c.ConnectionStatusDisplay, v => Palette.StatusByKey(v, statusBrushKey), emphasized: true);
        col.AddArrangedSubview(statusPill);

        // ── 主操作按钮（全宽 Cobalt 品牌按钮）──
        col.AddArrangedSubview(Gap(12));
        var isLive = c.IsConnected || c.HasActiveSession;
        var primaryBtn = new WinStyle.Button(
            isLive ? "切换到会话" : "立即连接",
            () => ConnectRequested?.Invoke(this, c),
            WinStyle.ButtonKind.Primary,
            isLive ? "arrow.right.circle.fill" : "play.fill",
            compact: false,
            centered: true);
        AddFill(col, primaryBtn);

        // ── 次操作按钮行（常规：编辑 / 测试 / 传输或复制；点对点直连：独立文件传输）──
        if (c.ShowStandaloneFileTransferAction)
        {
            col.AddArrangedSubview(Gap(8));
            var p2pTransferBtn = new WinStyle.Button(
                "文件传输",
                () => FileTransferRequested?.Invoke(this, c),
                WinStyle.ButtonKind.Secondary,
                "folder",
                compact: true,
                centered: true);
            p2pTransferBtn.ToolTip = c.FileTransferHint;
            AddFill(col, p2pTransferBtn);
        }
        else if (!c.HideRegularConnectionActions)
        {
            col.AddArrangedSubview(Gap(8));
            var editBtn = new WinStyle.Button("编辑", () => vm.EditCommand.Execute(c),
                WinStyle.ButtonKind.Secondary, "pencil", compact: true, centered: true);
            var testBtn = new WinStyle.Button("测试", () => vm.TestConnectionCommand.Execute(c),
                WinStyle.ButtonKind.Secondary, "wave.3.right", compact: true, centered: true);
            var thirdBtn = c.SupportsFileTransfer
                ? new WinStyle.Button("传输", () => FileTransferRequested?.Invoke(this, c),
                    WinStyle.ButtonKind.Secondary, "folder", compact: true, centered: true)
                : new WinStyle.Button("复制", () => vm.DuplicateCommand.Execute(c),
                    WinStyle.ButtonKind.Secondary, "doc.on.doc", compact: true, centered: true);
            if (c.SupportsFileTransfer)
            {
                thirdBtn.ToolTip = c.FileTransferHint;
            }

            var secondaryRow = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Distribution = NSStackViewDistribution.FillEqually,
                Spacing = 6,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            secondaryRow.AddArrangedSubview(editBtn);
            secondaryRow.AddArrangedSubview(testBtn);
            secondaryRow.AddArrangedSubview(thirdBtn);
            AddFill(col, secondaryRow);
        }

        // ── 连接信息 ──
        col.AddArrangedSubview(Gap(18));
        col.AddArrangedSubview(SectionLabel("连接信息"));
        col.AddArrangedSubview(Gap(6));

        var protoPill = new PillView(10.5f);
        var proto = c.Profile.Protocol;
        protoPill.ApplyProtocol(
            c.ProtocolName,
            v => ProtocolStyle.Tint(proto, v),
            ProtocolStyle.ColorIcon(proto),
            ProtocolStyle.Symbol(proto));

        var infoRows = new List<(string, NSView)>
        {
            ("设备名称", EllipsisPlain(c.Name, 12)),
            ("主机", HostValue(c.HostDisplay)),
            ("端口", MonoText(c.PortDisplay)),
            ("协议", protoPill),
            ("分组", EllipsisPlain(string.IsNullOrEmpty(c.GroupName) ? "未分组" : c.GroupName, 12)),
            ("凭据", CredentialValue(c.CredentialName)),
        };
        if (c.Tags.Count > 0)
        {
            infoRows.Add(("标签", TagChips(c.Tags)));
        }
        if (!string.IsNullOrWhiteSpace(c.Notes))
        {
            infoRows.Add(("备注", WrapValue(c.Notes)));
        }
        AddFill(col, FieldCard(infoRows));

        // ── 使用信息 ──
        col.AddArrangedSubview(Gap(16));
        col.AddArrangedSubview(SectionLabel("使用信息"));
        col.AddArrangedSubview(Gap(6));
        AddFill(col, FieldCard(new List<(string, NSView)>
        {
            ("创建时间", Muted(c.CreatedAtDisplay, 11.5f)),
            ("最近连接", Muted(vm.SelectedLastConnectedText, 11.5f)),
            ("上次时长", Muted(vm.SelectedLastDurationText, 11.5f)),
            ("连接次数", Muted(vm.SelectedTotalConnectionsText, 11.5f)),
        }));

        // ── 最近活动 ──
        col.AddArrangedSubview(Gap(16));
        var actHeader = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var actSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        actSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        actHeader.AddArrangedSubview(SectionLabel("最近活动"));
        actHeader.AddArrangedSubview(actSpacer);
        if (vm.SelectedItemHasHistory)
        {
            var okCount = vm.SelectedItemHistory.Count(h => h.ResultText == "成功");
            var failCount = vm.SelectedItemHistory.Count - okCount;
            actHeader.AddArrangedSubview(Muted($"{okCount} 成功 · {failCount} 失败", 10.5f));
        }
        AddFill(col, actHeader);
        col.AddArrangedSubview(Gap(6));

        if (vm.SelectedItemHasHistory)
        {
            col.AddArrangedSubview(Muted("最近 10 次连接（柱高 = 时长）", 10.5f));
            col.AddArrangedSubview(Gap(6));
            AddFill(col, SparklineCard(vm.SelectedItemSparkline.ToArray()));
            col.AddArrangedSubview(Gap(10));

            var history = vm.SelectedItemHistory.Take(6).ToArray();
            var hcard = Card();
            var hstack = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.Leading,
                Spacing = 0,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            hcard.AddSubview(hstack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                hstack.LeadingAnchor.ConstraintEqualTo(hcard.LeadingAnchor),
                hstack.TrailingAnchor.ConstraintEqualTo(hcard.TrailingAnchor),
                hstack.TopAnchor.ConstraintEqualTo(hcard.TopAnchor),
                hstack.BottomAnchor.ConstraintEqualTo(hcard.BottomAnchor),
            });
            for (var i = 0; i < history.Length; i++)
            {
                if (i > 0)
                {
                    var sep = Hairline();
                    hstack.AddArrangedSubview(sep);
                    sep.WidthAnchor.ConstraintEqualTo(hstack.WidthAnchor).Active = true;
                    sep.HeightAnchor.ConstraintEqualTo(1).Active = true;
                }

                var hr = HistoryRow(history[i]);
                hstack.AddArrangedSubview(hr);
                hr.WidthAnchor.ConstraintEqualTo(hstack.WidthAnchor).Active = true;
            }
            AddFill(col, hcard);

            col.AddArrangedSubview(Gap(8));
            var all = NSButton.CreateButton("查看全部历史 →", () => { vm.ViewAllHistoryCommand.Execute(null); });
            all.Bordered = false;
            all.ContentTintColor = Palette.BrandDefault(this);
            all.Font = NSFont.SystemFontOfSize(11.5f, NSFontWeight.Medium);
            col.AddArrangedSubview(all);
        }
        else
        {
            var emptyHist = new NSTextField
            {
                StringValue = "还没有连接历史。连接成功后这里会显示最近记录与时长。",
                Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(11.5f),
                TextColor = NSColor.SecondaryLabel,
                LineBreakMode = NSLineBreakMode.ByWordWrapping,
                PreferredMaxLayoutWidth = 264,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            emptyHist.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
            AddFill(col, emptyHist);
        }

        col.AddArrangedSubview(Gap(16));

        col.Menu = DetailMenu(vm, c);
        return new InspectorHost(ScrollHost(col, 16, 240));
    }

    private sealed class InspectorHost : NSView
    {
        private readonly NSView _leftLine = new() { TranslatesAutoresizingMaskIntoConstraints = false, WantsLayer = true };

        public InspectorHost(NSView content)
        {
            TranslatesAutoresizingMaskIntoConstraints = false;
            WantsLayer = true;
            SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
            AddSubview(_leftLine);
            AddSubview(content);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _leftLine.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                _leftLine.TopAnchor.ConstraintEqualTo(TopAnchor),
                _leftLine.BottomAnchor.ConstraintEqualTo(BottomAnchor),
                _leftLine.WidthAnchor.ConstraintEqualTo(1),

                content.LeadingAnchor.ConstraintEqualTo(_leftLine.TrailingAnchor),
                content.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                content.TopAnchor.ConstraintEqualTo(TopAnchor),
                content.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            });
            Refresh();
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh() => Palette.With(this, () =>
        {
            Layer!.BackgroundColor = Palette.InspectorBg(this).CGColor;
            _leftLine.Layer!.BackgroundColor = Palette.StrokeSubtle(this).CGColor;
        });
    }

    private static NSTextField MonoText(string text) => new()
    {
        StringValue = text,
        Bordered = false, Editable = false, Selectable = true, DrawsBackground = false,
        Font = NSFont.MonospacedSystemFont(12, NSFontWeight.Regular),
        TextColor = NSColor.Label,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    /// <summary>详情页右键菜单 —— 走「我的连接」既有命令。</summary>
    private NSMenu DetailMenu(ConnectionsPageViewModel vm, ConnectionItemViewModel c)
    {
        var m = new NSMenu();
        m.AddItem(WinStyle.MenuItem("连接", () => ConnectRequested?.Invoke(this, c), "play.fill"));
        if (!string.IsNullOrWhiteSpace(c.CopyableAddress))
        {
            m.AddItem(WinStyle.MenuItem("复制地址", () =>
            {
                var pb = NSPasteboard.GeneralPasteboard;
                pb.ClearContents();
                pb.WriteObjects([(Foundation.NSString)c.CopyableAddress]);
            }, "doc.on.doc"));
        }
        m.AddItem(NSMenuItem.SeparatorItem);
        m.AddItem(WinStyle.MenuItem("编辑连接…", () => vm.EditCommand.Execute(c), "pencil"));
        m.AddItem(WinStyle.MenuItem("创建副本", () => vm.DuplicateCommand.Execute(c), "plus.square.on.square"));
        m.AddItem(WinStyle.MenuItem("测试连接…", () => vm.TestConnectionCommand.Execute(c), "waveform.path.ecg"));
        m.AddItem(WinStyle.MenuItem(c.IsFavorite ? "取消收藏" : "收藏", () => vm.ToggleFavoriteCommand.Execute(c), c.IsFavorite ? "star.slash" : "star"));
        m.AddItem(NSMenuItem.SeparatorItem);
        m.AddItem(WinStyle.MenuItem("删除连接…", () => vm.DeleteCommand.Execute(c), "trash", danger: true));
        return m;
    }

    // ── 详情组件 ────────────────────────────────────────────────

    /// <summary>
    /// 协议图标块。<paramref name="connected"/> / <paramref name="active"/> 有值时，
    /// 右下角挂一枚在线状态徽标（绿=已连接、橙=会话活动中），与列表行保持一致。
    /// </summary>
    private static NSView IconTile(ProtocolType p, bool connected = false, bool active = false)
        => IconTile(p, connected, active, 40, null);

    private static NSView IconTile(ProtocolType p, bool connected, bool active, nfloat size)
        => IconTile(p, connected, active, size, null);

    private static NSView IconTile(ProtocolType p, bool connected, bool active, string? deviceIconKey)
        => IconTile(p, connected, active, 40, deviceIconKey);

    /// <summary>设备类型图标优先（<paramref name="deviceIconKey"/> 命中 <see cref="DeviceIconCatalog"/>
    /// 时），否则回落协议色块 + SF Symbol。设备图标本身已经是带渐变 / 阴影的完整画面，
    /// 不再叠协议色底——两层背景撞在一起只会显脏。</summary>
    private static NSView IconTile(ProtocolType p, bool connected, bool active, nfloat size, string? deviceIconKey)
    {
        var deviceIcon = deviceIconKey is not null ? DeviceIconCatalog.Get(deviceIconKey) : null;
        NSView tile;
        if (deviceIcon is not null)
        {
            var img = new NSImageView
            {
                Image = deviceIcon,
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            img.WidthAnchor.ConstraintEqualTo(size).Active = true;
            img.HeightAnchor.ConstraintEqualTo(size).Active = true;
            tile = img;
        }
        else
        {
            var tint = ProtocolStyle.Tint(p);
            var card = new CardView(() => tint.ColorWithAlphaComponent(0.16f), cornerRadius: size * 9f / 40f);
            card.WidthAnchor.ConstraintEqualTo(size).Active = true;
            card.HeightAnchor.ConstraintEqualTo(size).Active = true;

            var glyph = new NSImageView
            {
                Image = ProtocolStyle.Symbol(p),
                ContentTintColor = tint,
                TranslatesAutoresizingMaskIntoConstraints = false,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(size * 17f / 40f, NSFontWeight.Medium),
            };
            card.AddSubview(glyph);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                glyph.CenterXAnchor.ConstraintEqualTo(card.CenterXAnchor),
                glyph.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            });
            tile = card;
        }

        if (connected || active)
        {
            // 40pt 图标块上 9pt 太小要凑近看，这里用 12pt（按 size 等比例缩放）。
            // 必须**完全落在**图标块内部：之前挂到 tile 外沿（+3）会溢出父视图，
            // 被祖先裁掉一角，看着就不圆了。
            var badge = ProtocolStyle.StatusBadge(size * 12f / 40f);
            tile.AddSubview(badge);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                badge.TrailingAnchor.ConstraintEqualTo(tile.TrailingAnchor, -2),
                badge.BottomAnchor.ConstraintEqualTo(tile.BottomAnchor, -2),
            });
            ProtocolStyle.ApplyStatus(badge, connected, active);
        }

        return tile;
    }

    private static NSView StatusRow(string brushKey, string text)
    {
        var color = brushKey switch
        {
            "Status.Success" => NSColor.SystemGreen,
            "Status.Info" => NSColor.SystemBlue,
            "Status.Danger" => NSColor.SystemRed,
            _ => NSColor.TertiaryLabel,
        };
        var dot = new CardView(() => color, cornerRadius: 4);
        dot.WidthAnchor.ConstraintEqualTo(8).Active = true;
        dot.HeightAnchor.ConstraintEqualTo(8).Active = true;

        var row = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 7,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        row.AddArrangedSubview(dot);
        row.AddArrangedSubview(Styled(text, 12, NSFontWeight.Semibold, NSColor.SecondaryLabel));
        return row;
    }

    private NSView HostValue(string host)
    {
        var label = new NSTextField
        {
            StringValue = host,
            Bordered = false,
            Editable = false,
            Selectable = true,
            DrawsBackground = false,
            Font = NSFont.MonospacedSystemFont(12, NSFontWeight.Regular),
            TextColor = NSColor.Label,
            LineBreakMode = NSLineBreakMode.TruncatingMiddle,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        label.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        var copy = NSButton.CreateButton(string.Empty, () =>
        {
            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            pb.SetStringForType(host, "public.utf8-plain-text");
        });
        copy.Bordered = false;
        copy.Image = NSImage.GetSystemSymbol("doc.on.doc", null);
        copy.ContentTintColor = NSColor.SecondaryLabel;
        copy.SymbolConfiguration = NSImageSymbolConfiguration.Create(11, NSFontWeight.Regular);
        copy.ToolTip = "复制主机 / IP";
        copy.TranslatesAutoresizingMaskIntoConstraints = false;
        copy.WidthAnchor.ConstraintEqualTo(18).Active = true;
        copy.HeightAnchor.ConstraintEqualTo(18).Active = true;

        var row = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        row.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        row.AddArrangedSubview(label);
        row.AddArrangedSubview(copy);
        return row;
    }

    private static NSView CredentialValue(string name)
    {
        var icon = new NSImageView
        {
            Image = NSImage.GetSystemSymbol("key", null),
            ContentTintColor = NSColor.SecondaryLabel,
            TranslatesAutoresizingMaskIntoConstraints = false,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(11, NSFontWeight.Regular),
        };
        var row = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        row.AddArrangedSubview(icon);
        row.AddArrangedSubview(EllipsisPlain(string.IsNullOrEmpty(name) ? "未指定" : name, 12));
        row.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        return row;
    }

    private static NSTextField EllipsisPlain(string text, nfloat size)
    {
        var f = Plain(text, size);
        f.LineBreakMode = NSLineBreakMode.TruncatingTail;
        f.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        return f;
    }

    private static NSView TagChips(IReadOnlyList<TagChip> tags)
    {
        var wrap = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 5,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        wrap.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        foreach (var t in tags.Take(3))
        {
            var pill = new PillView(11f);
            var color = OrganizationStyle.ColorFromHex(t.Color) ?? Palette.StatusIdle(pill);
            pill.ApplyTag(t.Name, color, OrganizationStyle.TagSymbol(t.Icon));
            wrap.AddArrangedSubview(pill);
        }
        return wrap;
    }

    private static NSView WrapValue(string text)
    {
        var f = new NSTextField
        {
            StringValue = text,
            Bordered = false,
            Editable = false,
            Selectable = true,
            DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12),
            TextColor = NSColor.Label,
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            Alignment = NSTextAlignment.Left,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        f.PreferredMaxLayoutWidth = 185;
        f.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        return f;
    }

    /// <summary>标签左（右对齐窄列）/ 值右，圆角卡容器。行高自适应。</summary>
    private static NSView FieldCard(IReadOnlyList<(string Label, NSView Value)> rows)
    {
        var grid = new NSGridView
        {
            RowSpacing = 8,
            ColumnSpacing = 12,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        grid.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        foreach (var (label, value) in rows)
        {
            var l = Muted(label, 11.5f);
            l.Alignment = NSTextAlignment.Right;
            value.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
            grid.AddRow(new[] { l, value });
        }
        grid.GetColumn(0).Width = 50;
        grid.GetColumn(0).LeadingPadding = 0;
        grid.GetColumn(1).LeadingPadding = 0;

        var card = Card();
        card.SetContentCompressionResistancePriority(200, NSLayoutConstraintOrientation.Horizontal);
        card.AddSubview(grid);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            grid.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            grid.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            grid.TopAnchor.ConstraintEqualTo(card.TopAnchor, 10),
            grid.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -10),
        });
        return card;
    }

    private static NSView SparklineCard(IReadOnlyList<SparkBar> bars)
    {
        var card = Card();
        card.HeightAnchor.ConstraintEqualTo(60).Active = true;

        var row = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.Bottom,
            Distribution = NSStackViewDistribution.FillEqually,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        const int slots = 10;
        var pad = Math.Max(0, slots - bars.Count);
        for (var i = 0; i < pad; i++)
        {
            var empty = new CardView(() => NSColor.QuaternaryLabel.ColorWithAlphaComponent(0.35f), cornerRadius: 2);
            empty.HeightAnchor.ConstraintEqualTo(3).Active = true;
            row.AddArrangedSubview(empty);
        }

        foreach (var b in bars.TakeLast(slots))
        {
            var isFail = b.BrushKey == "Status.Danger";
            var bar = new CardView(
                () => isFail ? Palette.StatusDanger(card) : Palette.StatusSuccess(card),
                cornerRadius: 2.5f) { ToolTip = b.Tooltip };
            bar.HeightAnchor.ConstraintEqualTo((nfloat)Math.Max(5, b.Height * 38)).Active = true;
            row.AddArrangedSubview(bar);
        }

        card.AddSubview(row);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            row.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            row.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            row.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -10),
            row.TopAnchor.ConstraintGreaterThanOrEqualTo(card.TopAnchor, 10),
        });
        return card;
    }

    private static NSView HistoryRow(HistoryItemViewModel h)
    {
        var ok = h.ResultText == "成功";
        var row = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        var dot = new CardView(() => ok ? Palette.StatusSuccess(row) : Palette.StatusDanger(row), cornerRadius: 3);
        dot.WidthAnchor.ConstraintEqualTo(6).Active = true;
        dot.HeightAnchor.ConstraintEqualTo(6).Active = true;

        var when = Muted(h.StartedAtDisplay, 11);
        var result = Styled(h.ResultText, 11, NSFontWeight.Regular, ok ? NSColor.SecondaryLabel : Palette.StatusDanger(row));
        var dur = new NSTextField
        {
            StringValue = h.DurationDisplay,
            Bordered = false, Editable = false, Selectable = false, DrawsBackground = false,
            Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular),
            TextColor = NSColor.SecondaryLabel,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        row.AddSubview(dot);
        row.AddSubview(when);
        row.AddSubview(result);
        row.AddSubview(dur);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            row.HeightAnchor.ConstraintEqualTo(28),
            dot.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 12),
            dot.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            when.LeadingAnchor.ConstraintEqualTo(dot.TrailingAnchor, 8),
            when.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            result.LeadingAnchor.ConstraintEqualTo(when.TrailingAnchor, 8),
            result.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            dur.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -12),
            dur.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
        });
        return row;
    }

    /// <summary>纵向滚动区：<paramref name="content"/>（纵向 NSStackView，无左右 EdgeInsets）
    /// 左右贴到可视区留 <paramref name="hMargin"/> 边距，随窗口伸缩；子卡片用 AddFill 一起变宽。</summary>
    /// <param name="fillViewport">内容比视口矮时，是否把文档撑到视口高度（让内容里可拉伸的
    /// 部分吸收剩余空间）。首页用它填满全屏时的下半空白；连接详情页内容自成一体，保持自然高度。</param>
    private static NSView ScrollHost(NSView content, nfloat hMargin, nfloat minContentWidth,
        bool fillViewport = false)
    {
        var doc = new FlippedHost { TranslatesAutoresizingMaskIntoConstraints = false };
        doc.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            content.LeadingAnchor.ConstraintEqualTo(doc.LeadingAnchor, hMargin),
            content.TrailingAnchor.ConstraintEqualTo(doc.TrailingAnchor, -hMargin),
            content.TopAnchor.ConstraintEqualTo(doc.TopAnchor),
            content.BottomAnchor.ConstraintEqualTo(doc.BottomAnchor),
        });
        // 内容最小宽只做「建议」（低优先级）。若用必需优先级，这个值会沿
        // 内容 → 详情列 → NSSplitViewController → 窗口一路顶上去，被当成详情列的
        // fittingSize / 最大厚度，窗口就卡在 nav_max + list_max + 该值 拉不宽（"宽度锁定"）。
        var minW = content.WidthAnchor.ConstraintGreaterThanOrEqualTo(minContentWidth);
        minW.Priority = (float)NSLayoutPriority.DefaultLow;
        minW.Active = true;

        var scroll = new NSScrollView
        {
            DocumentView = doc,
            DrawsBackground = false,
            HasVerticalScroller = true,
            AutohidesScrollers = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var docW = doc.WidthAnchor.ConstraintEqualTo(scroll.ContentView.WidthAnchor);
        docW.Priority = 750;
        docW.Active = true;
        if (fillViewport)
        {
            // 文档至少和视口一样高 —— 否则窗口拉高（全屏）时内容仍停在顶部，下面留一大片空白。
            // 撑高之后由内容里垂直 hugging 最低的那块吸收空间（首页是「收藏 / 最近活动」两列）。
            doc.HeightAnchor.ConstraintGreaterThanOrEqualTo(scroll.ContentView.HeightAnchor).Active = true;
        }
        // 横向 hugging 与抗压缩均降到最低：既乐意被拉宽，也绝不因单行长文案把分栏或整窗顶宽抖动。
        content.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        doc.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        scroll.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        content.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
        doc.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
        scroll.SetContentCompressionResistancePriority(1, NSLayoutConstraintOrientation.Horizontal);
        return scroll;
    }

    /// <summary>把 <paramref name="child"/> 加进 <paramref name="stack"/> 并让其宽度跟随
    /// stack（随窗口伸缩）。必须先 AddArrangedSubview 再约束，否则无共同祖先。</summary>
    private static void AddFill(NSStackView stack, NSView child)
    {
        stack.AddArrangedSubview(child);
        child.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor).Active = true;
    }

    private sealed class FlippedHost : NSView
    {
        public override bool IsFlipped => true;
    }

    // ── 首页 ────────────────────────────────────────────────────


    private HomePageViewModel? _homeVm;

    /// <summary>连接项的右键菜单（首页卡片 / 行共用）。经 <see cref="HomePageViewModel.RequestConnectionAction"/>
    /// 桥接到「我的连接」既有命令。</summary>
    private NSMenu ConnMenu(ConnectionItemViewModel c)
    {
        var m = new NSMenu();
        void Add(string title, string action, string symbol, bool danger = false) =>
            m.AddItem(WinStyle.MenuItem(title, () => _homeVm?.RequestConnectionAction(c, action), symbol, danger));

        var active = c.IsConnected || c.HasActiveSession;
        Add(active ? "切换到会话" : "连接", HomeRowActions.Connect, active ? "arrow.up.forward.app" : "play.fill");
        if (active)
        {
            Add("断开连接", HomeRowActions.Disconnect, "xmark.circle", danger: true);
        }
        if (!string.IsNullOrWhiteSpace(c.CopyableAddress))
        {
            m.AddItem(WinStyle.MenuItem("复制地址", () =>
            {
                var pb = NSPasteboard.GeneralPasteboard;
                pb.ClearContents();
                pb.WriteObjects([(Foundation.NSString)c.CopyableAddress]);
            }, "doc.on.doc"));
        }
        m.AddItem(NSMenuItem.SeparatorItem);
        Add("编辑连接…", HomeRowActions.Edit, "pencil");
        Add("测试连接…", HomeRowActions.Test, "waveform.path.ecg");
        Add(c.IsFavorite ? "取消收藏" : "收藏", HomeRowActions.Favorite, c.IsFavorite ? "star.slash" : "star");
        m.AddItem(NSMenuItem.SeparatorItem);
        Add("在工作台中显示", HomeRowActions.Manage, "rectangle.stack");
        return m;
    }

    private NSView BuildHome(HomePageViewModel vm)
    {
        _homeVm = vm;
        var col = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 0,
            EdgeInsets = new NSEdgeInsets(34, 0, 32, 0),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        // 问候 + 日期 + 统计——裸铺在页面底衬上，不套卡片。这是页面标题区，跟下面真正的
        // 内容卡片（最近连接 / 收藏 / 活动）拉开「轻—重」节奏；全部套卡片会让首页从上到下
        // 密度均匀、显得堆叠，反而不如留白疏朗。左右留 22 跟卡片内边距一致，文字对齐。
        var greeting = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 0,
            EdgeInsets = new NSEdgeInsets(0, 22, 0, 22),
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        greeting.AddArrangedSubview(Big(string.IsNullOrEmpty(vm.Greeting) ? "欢迎" : vm.Greeting, 28));
        greeting.AddArrangedSubview(Gap(3));
        // 日期行详略由「设置 → 首页时间行」决定；含时间时由 StartHomeClock 秒级刷新。
        _homeDateLine = Styled(vm.DateLine ?? "", 13, NSFontWeight.Regular, NSColor.TertiaryLabel);
        greeting.AddArrangedSubview(_homeDateLine);
        greeting.AddArrangedSubview(Gap(7));
        greeting.AddArrangedSubview(Muted($"{vm.TotalConnections} 个连接  ·  {vm.ConnectedSessions} 个会话已连接", 12));
        AddFill(col, greeting);
        col.AddArrangedSubview(Gap(28));

        if (vm.IsFirstRun)
        {
            AddFill(col, HomeFirstRunCard());
            col.AddArrangedSubview(Gap(20));
        }

        // 最近连接：一排大卡片
        if (vm.HasRecent)
        {
            AddFill(col, HomeSectionHeader("最近连接", () => vm.ViewAllRecentCommand.Execute(null)));
            col.AddArrangedSubview(Gap(10));
            var cardsRow = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.Top,
                Distribution = NSStackViewDistribution.FillEqually,
                Spacing = 12,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            foreach (var r in vm.RecentItems.Take(3))
            {
                cardsRow.AddArrangedSubview(HomeRecentCard(r));
            }
            AddFill(col, cardsRow);
            col.AddArrangedSubview(Gap(24));
        }

        // 收藏 / 最近活动 —— 首页已全宽（列表列在首页折叠），恢复 Windows 的两列。
        // 不用 Distribution.FillEqually：它加的等宽约束优先级顶不过列卡里文本的抗压缩
        // 优先级（750），会把一列压成 ~60px。改为两卡显式必需等宽 + Distribution.Fill。
        var twoCol = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.Top,
            Distribution = NSStackViewDistribution.Fill,
            Spacing = 18,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var favCol = HomeColumnCard("收藏", "star",
            vm.HasFavorites ? vm.FavoriteItems.Select(HomeFavRow) : null,
            "还没有收藏的连接。在“我的连接”里点星标即可加入。",
            () => vm.ViewAllFavoritesCommand.Execute(null), "管理收藏", "Id.Favorite");
        var actCol = HomeColumnCard("最近活动", "clock.arrow.circlepath",
            vm.HasActivity ? vm.RecentHistory.Select(HomeActivityRow) : null,
            "还没有连接记录。",
            () => vm.ViewAllActivityCommand.Execute(null), "查看所有活动", "Id.History");
        twoCol.AddArrangedSubview(favCol);
        twoCol.AddArrangedSubview(actCol);
        favCol.WidthAnchor.ConstraintEqualTo(actCol.WidthAnchor).Active = true;
        favCol.HeightAnchor.ConstraintEqualTo(actCol.HeightAnchor).Active = true; // 两列齐平
        // 两列是首页唯一可拉伸的块：垂直 hugging 压到最低，窗口拉高（全屏）时由它们吸收剩余
        // 高度 —— 列表视口跟着变高、显示更多条目，而不是整页停在顶部、下面留一片空白。
        twoCol.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Vertical);
        foreach (var c in new[] { favCol, actCol })
        {
            c.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Vertical);
            // Alignment.Top 只保证顶对齐、不拉伸，补一条底部对齐让卡片随 twoCol 一起长高。
            c.BottomAnchor.ConstraintEqualTo(twoCol.BottomAnchor).Active = true;
        }
        AddFill(col, twoCol);

        if (vm.ShowSecurityTip)
        {
            col.AddArrangedSubview(Gap(20));
            AddFill(col, HomeSecurityCard(() => vm.DismissSecurityTipCommand.Execute(null)));
        }

        return ScrollHost(col, 40, 640, fillViewport: true);
    }

    private static NSView HomeSectionHeader(string title, Action? viewAll)
    {
        var row = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        row.AddArrangedSubview(SectionLabel(title));
        if (viewAll is not null)
        {
            var spacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            spacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            var link = NSButton.CreateButton("查看全部", () => viewAll());
            link.Bordered = false;
            link.ContentTintColor = Palette.BrandDefault(row);
            link.Font = NSFont.SystemFontOfSize(11.5f, NSFontWeight.Medium);
            row.AddArrangedSubview(spacer);
            row.AddArrangedSubview(link);
        }
        return row;
    }

    /// <summary>最近连接的大卡片：协议色左条 + 图标块 + 名称 / 主机 / 协议徽章。整卡可点。</summary>
    private NSView HomeRecentCard(ConnectionItemViewModel c)
    {
        var card = new TapRow(() => ConnectRequested?.Invoke(this, c)) { Menu = ConnMenu(c) };
        var border = CardView.Surface(12);
        card.AddSubview(border);

        // 悬停层压在卡片之上、内容之下：卡片是不透明的，TapRow 自己的底会被它盖住。
        var hover = new NSView { WantsLayer = true, TranslatesAutoresizingMaskIntoConstraints = false };
        hover.Layer!.CornerRadius = 10;
        card.AddSubview(hover);
        card.HoverLayerHost = hover;

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            card.HeightAnchor.ConstraintEqualTo(104),
            border.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor),
            border.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor),
            border.TopAnchor.ConstraintEqualTo(card.TopAnchor),
            border.BottomAnchor.ConstraintEqualTo(card.BottomAnchor),
            hover.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor),
            hover.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor),
            hover.TopAnchor.ConstraintEqualTo(card.TopAnchor),
            hover.BottomAnchor.ConstraintEqualTo(card.BottomAnchor),
        });

        var tint = ProtocolStyle.Tint(c.Profile.Protocol);
        var bar = new CardView(() => tint, cornerRadius: 1.5f);
        var tile = IconTile(c.Profile.Protocol, c.IsConnected, c.IsConnecting, 56, c.DeviceIconKey);
        var name = Plain(c.Name, 14);
        name.Font = NSFont.SystemFontOfSize(14, NSFontWeight.Semibold);
        name.LineBreakMode = NSLineBreakMode.TruncatingTail;
        var host = Muted(c.HostDisplay, 11);
        host.Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular);
        var proto = c.Profile.Protocol;
        var badge = new PillView(10f);
        badge.ApplyProtocol(c.ProtocolName, v => ProtocolStyle.Tint(proto, v), ProtocolStyle.ColorIcon(proto), ProtocolStyle.Symbol(proto));

        var txt = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 3,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        txt.AddArrangedSubview(name);
        txt.AddArrangedSubview(host);
        txt.AddArrangedSubview(badge);

        // 行尾的「…」：点开与右键同一套菜单。
        var more = MoreButton(() => ConnMenu(c));

        card.AddSubview(bar);
        card.AddSubview(tile);
        card.AddSubview(txt);
        card.AddSubview(more);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            bar.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor),
            bar.TopAnchor.ConstraintEqualTo(card.TopAnchor, 16),
            bar.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -16),
            bar.WidthAnchor.ConstraintEqualTo(3),
            tile.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 16),
            tile.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            more.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            more.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            txt.LeadingAnchor.ConstraintEqualTo(tile.TrailingAnchor, 12),
            txt.TrailingAnchor.ConstraintLessThanOrEqualTo(more.LeadingAnchor, -8),
            txt.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
        });
        return card;
    }

    /// <summary>收藏 / 最近活动列卡：标题行 + 「查看全部」 + 滚动列表 / 空态。
    /// <paramref name="identityKey"/> 命中 <see cref="IdentityIconCatalog"/> 时用彩色身份图标，
    /// 否则回落 <paramref name="symbol"/>（SF Symbol）。</summary>
    private NSView HomeColumnCard(string title, string symbol, IEnumerable<NSView>? rows, string emptyText,
        Action viewAll, string footerText, string? identityKey = null)
    {
        var card = Card();
        // 固定高度在内容少时会留下一大片空洞（收藏只有一两条时尤其明显）。
        // 只锁下限：取「刚好放得下 4 整行」——内层是滚动列表，高度太小会把最后一行切成半截，
        // 看着像没画完（行高 46 + 卡片头尾约 84）。
        // 不再锁上限：首页两列的垂直 hugging 最低，窗口（全屏）拉高时由它们吸收剩余高度，
        // 列表视口随卡片一起变大；锁上限会让卡片顶到值就不长，页面下部又空出来。
        card.HeightAnchor.ConstraintGreaterThanOrEqualTo(4 * 46 + 84).Active = true;

        var head = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 7,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var headIcon = identityKey is not null ? IdentityIconCatalog.Get(identityKey) : null;
        NSImageView headIconView;
        if (headIcon is not null)
        {
            headIconView = new NSImageView
            {
                Image = headIcon,
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            headIconView.WidthAnchor.ConstraintEqualTo(14).Active = true;
            headIconView.HeightAnchor.ConstraintEqualTo(14).Active = true;
        }
        else
        {
            headIconView = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(symbol, null),
                ContentTintColor = NSColor.SecondaryLabel,
                TranslatesAutoresizingMaskIntoConstraints = false,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Regular),
            };
        }

        head.AddArrangedSubview(headIconView);
        head.AddArrangedSubview(SectionLabel(title));
        var hspacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        hspacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
        head.AddArrangedSubview(hspacer);
        var link = NSButton.CreateButton("查看全部", () => viewAll());
        link.Bordered = false;
        link.ContentTintColor = Palette.BrandDefault(card);
        link.Font = NSFont.SystemFontOfSize(11.5f, NSFontWeight.Medium);
        head.AddArrangedSubview(link);

        NSView body;
        var rowList = rows?.ToArray();
        if (rowList is { Length: > 0 })
        {
            var listStack = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.Leading,
                Spacing = 2,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            foreach (var r in rowList)
            {
                listStack.AddArrangedSubview(r);
                r.WidthAnchor.ConstraintEqualTo(listStack.WidthAnchor).Active = true;
            }

            var doc = new FlippedHost { TranslatesAutoresizingMaskIntoConstraints = false };
            doc.AddSubview(listStack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                listStack.LeadingAnchor.ConstraintEqualTo(doc.LeadingAnchor),
                listStack.TrailingAnchor.ConstraintEqualTo(doc.TrailingAnchor),
                listStack.TopAnchor.ConstraintEqualTo(doc.TopAnchor),
                listStack.BottomAnchor.ConstraintEqualTo(doc.BottomAnchor),
            });
            var scroll = new NSScrollView
            {
                DocumentView = doc,
                DrawsBackground = false,
                HasVerticalScroller = true,
                AutohidesScrollers = true,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var homeDocW = doc.WidthAnchor.ConstraintEqualTo(scroll.ContentView.WidthAnchor);
            homeDocW.Priority = 490;
            homeDocW.Active = true;

            // 用 frame 布局把这个**内层** NSScrollView 包一层：它的约束若直接接进外层，
            // 会把详情列的最大厚度压成最小厚度，窗口就拉不宽（首页"宽度锁定"的真凶）。
            var host = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            scroll.TranslatesAutoresizingMaskIntoConstraints = true;
            scroll.AutoresizingMask = NSViewResizingMask.WidthSizable | NSViewResizingMask.HeightSizable;
            host.AddSubview(scroll);
            body = host;
        }
        else
        {
            // 空态原来是顶上飘一行灰字，看着像没加载完。改成居中的图标 + 说明。
            var glyph = new NSImageView
            {
                Image = NSImage.GetSystemSymbol(symbol, null),
                ContentTintColor = NSColor.QuaternaryLabel,
                TranslatesAutoresizingMaskIntoConstraints = false,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(22, NSFontWeight.Light),
            };
            var e = Muted(emptyText, 12);
            e.Alignment = NSTextAlignment.Center;
            e.LineBreakMode = NSLineBreakMode.ByWordWrapping;
            e.PreferredMaxLayoutWidth = 240;

            var stack = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Vertical,
                Alignment = NSLayoutAttribute.CenterX,
                Spacing = 10,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            stack.AddArrangedSubview(glyph);
            stack.AddArrangedSubview(e);

            var host = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
            host.AddSubview(stack);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                stack.CenterXAnchor.ConstraintEqualTo(host.CenterXAnchor),
                stack.CenterYAnchor.ConstraintEqualTo(host.CenterYAnchor),
                stack.LeadingAnchor.ConstraintGreaterThanOrEqualTo(host.LeadingAnchor, 12),
                stack.TrailingAnchor.ConstraintLessThanOrEqualTo(host.TrailingAnchor, -12),
                host.HeightAnchor.ConstraintGreaterThanOrEqualTo(120),
            });
            body = host;
        }

        var footSep = Hairline();
        var foot = NSButton.CreateButton(footerText, () => viewAll());
        // 直接 AddSubview + 约束的控件必须关掉 autoresizing 约束，否则与显式约束冲突，
        // 布局引擎会给出一个僵死的宽度 → 详情列长不大 → 窗口"宽度锁定"。
        foot.TranslatesAutoresizingMaskIntoConstraints = false;
        foot.Bordered = false;
        foot.ContentTintColor = NSColor.SecondaryLabel;
        foot.Font = NSFont.SystemFontOfSize(12);
        // 底部动作做成一条**浅灰圆角条**（对齐设计稿），而不是一行裸文字链。
        foot.WantsLayer = true;
        foot.Layer!.CornerRadius = 8;
        Palette.With(foot, () => foot.Layer.BackgroundColor = Palette.InsetFill(foot).CGColor);

        card.AddSubview(head);
        card.AddSubview(body);
        card.AddSubview(footSep);
        card.AddSubview(foot);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            head.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 16),
            head.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -14),
            head.TopAnchor.ConstraintEqualTo(card.TopAnchor, 14),
            body.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 10),
            body.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -8),
            body.TopAnchor.ConstraintEqualTo(head.BottomAnchor, 10),
            body.BottomAnchor.ConstraintEqualTo(footSep.TopAnchor, -6),
            footSep.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            footSep.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            footSep.HeightAnchor.ConstraintEqualTo(1),
            footSep.BottomAnchor.ConstraintEqualTo(foot.TopAnchor, -6),
            // 全宽横条（不是居中小按钮），高度固定 —— 设计稿里它是卡片底部的一条动作带。
            foot.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 12),
            foot.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            foot.HeightAnchor.ConstraintEqualTo(28),
            foot.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -10),
        });
        return card;
    }

    private NSView HomeFavRow(ConnectionItemViewModel c)
    {
        var tile = IconTile(c.Profile.Protocol, c.IsConnected, c.IsConnecting, 30, c.DeviceIconKey);

        var name = Plain(c.Name, 12);
        name.LineBreakMode = NSLineBreakMode.TruncatingTail;
        var host = Muted(c.HostDisplay, 11);
        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 1,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(name);
        stack.AddArrangedSubview(host);

        var row = new TapRow(() => ConnectRequested?.Invoke(this, c))
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            Menu = ConnMenu(c),
        };
        var more = MoreButton(() => ConnMenu(c));
        row.AddSubview(tile);
        row.AddSubview(stack);
        row.AddSubview(more);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            row.HeightAnchor.ConstraintEqualTo(46),
            tile.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 8),
            tile.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(tile.TrailingAnchor, 10),
            stack.TrailingAnchor.ConstraintLessThanOrEqualTo(more.LeadingAnchor, -6),
            stack.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            more.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -8),
            more.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
        });
        return row;
    }

    private static NSView HomeActivityRow(HistoryItemViewModel h)
    {
        var tile = IconTile(h.Protocol, false, false, 30, h.DeviceIconKey);

        var title = Plain(h.ActivityText, 12);
        title.LineBreakMode = NSLineBreakMode.TruncatingTail;
        var sub = Muted(h.HostProtocolLine, 11);
        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 1,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(title);
        stack.AddArrangedSubview(sub);

        var when = Styled(h.StartedAtDisplay, 11, NSFontWeight.Regular, NSColor.TertiaryLabel);

        var row = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        row.AddSubview(tile);
        row.AddSubview(stack);
        row.AddSubview(when);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            row.HeightAnchor.ConstraintEqualTo(46),
            tile.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 8),
            tile.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(tile.TrailingAnchor, 10),
            stack.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            when.LeadingAnchor.ConstraintGreaterThanOrEqualTo(stack.TrailingAnchor, 6),
            when.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -8),
            when.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
        });
        return row;
    }

    private NSView HomeFirstRunCard()
    {
        var card = Card();

        var t = Big("欢迎使用 RemoteFlow", 15);
        t.Font = NSFont.SystemFontOfSize(15, NSFontWeight.Semibold);
        var b = Muted("把 RDP、SSH、VNC 连接统一到一个工作台。先新建一个连接，或从设置的“数据与备份”导入既有清单。", 12);
        b.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        b.PreferredMaxLayoutWidth = 760;
        var s = Styled("密码与私钥由本地 AES-256-GCM 加密保险库保存，不写入连接库，也不随导出文件带走。", 11, NSFontWeight.Regular, NSColor.TertiaryLabel);
        s.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        s.PreferredMaxLayoutWidth = 760;
        var newBtn = new WinStyle.Button("新建连接", () => NewConnectionRequested?.Invoke(this, EventArgs.Empty),
            WinStyle.ButtonKind.Primary, "plus", compact: true);

        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(t);
        stack.AddArrangedSubview(b);
        stack.AddArrangedSubview(s);
        stack.AddArrangedSubview(Gap(4));
        stack.AddArrangedSubview(newBtn);

        card.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 22),
            stack.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -22),
            stack.TopAnchor.ConstraintEqualTo(card.TopAnchor, 20),
            stack.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -20),
        });
        return card;
    }

    private static NSView HomeSecurityCard(Action dismiss)
    {
        // 与页面里其它卡片一样用白面（盾牌图标保留提示色，表示这是一条安全提示）。
        CardView card = null!;
        card = new CardView(() => Palette.CardSurface(card), () => Palette.Hairline(card),
            12, elevated: true);

        var icon = new NSImageView
        {
            Image = NSImage.GetSystemSymbol("shield.lefthalf.filled", null),
            ContentTintColor = NSColor.SystemBlue,
            TranslatesAutoresizingMaskIntoConstraints = false,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(15, NSFontWeight.Regular),
        };
        var t = Plain("安全提示", 13);
        t.Font = NSFont.SystemFontOfSize(13, NSFontWeight.Semibold);
        var b = Styled("为保障连接安全，请定期更新密码，并为关键账号启用双因素认证。", 12,
            NSFontWeight.Regular, NSColor.SecondaryLabel);
        b.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        b.PreferredMaxLayoutWidth = 620;
        var txt = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.Leading,
            Spacing = 2,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        txt.AddArrangedSubview(t);
        txt.AddArrangedSubview(b);

        var close = NSButton.CreateButton(string.Empty, () => dismiss());
        close.TranslatesAutoresizingMaskIntoConstraints = false;
        close.Bordered = false;
        close.Image = NSImage.GetSystemSymbol("xmark", null);
        close.ContentTintColor = NSColor.SecondaryLabel;
        close.SymbolConfiguration = NSImageSymbolConfiguration.Create(10, NSFontWeight.Bold);

        card.AddSubview(icon);
        card.AddSubview(txt);
        card.AddSubview(close);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            icon.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 16),
            icon.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
            txt.LeadingAnchor.ConstraintEqualTo(icon.TrailingAnchor, 12),
            txt.TopAnchor.ConstraintEqualTo(card.TopAnchor, 13),
            txt.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -13),
            close.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -12),
            close.CenterYAnchor.ConstraintEqualTo(card.CenterYAnchor),
        });
        return card;
    }


    /// <summary>整行可点（打开连接）+ 悬停浅底。</summary>
    private sealed class TapRow : NSView
    {
        private readonly Action _onTap;
        private NSTrackingArea? _tracking;

        /// <summary>
        /// 悬停底色画在哪一层。默认画自己；但若行内压了一张不透明卡片（首页「最近连接」
        /// 大卡就是），自己的底会被卡片盖住、悬停完全看不见 —— 这时要指到卡片上面的那层。
        /// </summary>
        public NSView? HoverLayerHost { get; set; }

        public TapRow(Action onTap)
        {
            _onTap = onTap;
            WantsLayer = true;
            Layer!.CornerRadius = 6;
        }

        public override void ResetCursorRects() => AddCursorRect(Bounds, NSCursor.PointingHandCursor);

        private void Paint(bool on)
        {
            var host = HoverLayerHost ?? this;
            host.WantsLayer = true;
            Palette.With(host, () =>
                host.Layer!.BackgroundColor = on ? Palette.RowHover(host).CGColor : null);
        }

        public override void UpdateTrackingAreas()
        {
            base.UpdateTrackingAreas();
            if (_tracking is not null)
            {
                RemoveTrackingArea(_tracking);
            }

            _tracking = new NSTrackingArea(Bounds,
                NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow,
                this, null);
            AddTrackingArea(_tracking);
        }

        // 中性灰悬停显脏，改用强调色的极淡染色。
        public override void MouseEntered(NSEvent theEvent) => Paint(true);

        public override void MouseExited(NSEvent theEvent) => Paint(false);

        public override void MouseDown(NSEvent theEvent) => _onTap();
    }

    // ── 凭据 ────────────────────────────────────────────────────

    /// <summary>
    /// 凭据页（对齐 Windows 版）：标题 + 数量徽章 + 新建；搜索框 + 类型筛选；
    /// 一行加密说明；带列头的表格（名称 / 类型 / 用户名 / 保险库 / 引用 / 操作）。
    /// </summary>
    private NSView BuildCredentials(CredentialsPageViewModel vm)
    {
        _ = vm.LoadAsync();

        // ── 标题行：凭据 (N)  ……  ＋新建凭据 ──
        var title = Big("凭据", 24);
        var count = CountBadge();
        var titleSpacer = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        titleSpacer.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);

        var newButton = new WinStyle.Button("新建凭据", () => _ = vm.CreateCommand.ExecuteAsync(null),
            WinStyle.ButtonKind.Primary, "plus", compact: true);

        var titleRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 10,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        titleRow.AddArrangedSubview(title);
        titleRow.AddArrangedSubview(count);
        titleRow.AddArrangedSubview(titleSpacer);
        titleRow.AddArrangedSubview(newButton);

        // ── 搜索 + 类型筛选 ──
        var search = new NSSearchField
        {
            PlaceholderString = "搜索凭据名称、用户名或类型…",
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        search.Changed += (_, _) => vm.SearchText = search.StringValue;

        var filter = new NSPopUpButton { TranslatesAutoresizingMaskIntoConstraints = false };
        var menu = new NSMenu();
        foreach (var o in vm.TypeOptions)
        {
            var opt = o;
            menu.AddItem(new NSMenuItem(opt.Label, (_, _) => vm.TypeOption = opt));
        }

        filter.Menu = menu;
        filter.WidthAnchor.ConstraintEqualTo(150).Active = true;

        var filterRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 10,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        filterRow.AddArrangedSubview(search);
        filterRow.AddArrangedSubview(filter);
        search.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);

        // ── 加密说明 ──
        var shield = new NSImageView
        {
            Image = NSImage.GetSystemSymbol("lock.shield", null),
            ContentTintColor = NSColor.SystemGreen,
            TranslatesAutoresizingMaskIntoConstraints = false,
            SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Regular),
        };
        var noteRow = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
            Alignment = NSLayoutAttribute.CenterY,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        noteRow.AddArrangedSubview(shield);
        noteRow.AddArrangedSubview(Muted("密码 / 私钥由本地 AES-256-GCM 加密保险库保存，连接库只存引用，导出文件不带 Secret。", 11));

        // ── 表格 ──
        var table = new NSTableView
        {
            HeaderView = new NSTableHeaderView(),
            RowHeight = 48,
            BackgroundColor = NSColor.Clear,
            SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.Regular,
            Style = NSTableViewStyle.Inset,
            UsesAlternatingRowBackgroundColors = false,
        };
        foreach (var (id, header, width) in new[]
                 {
                     ("name", "名称", 220f), ("type", "类型", 130f), ("user", "用户名", 190f),
                     ("vault", "保险库状态", 130f), ("usage", "引用", 110f), ("ops", "操作", 80f),
                 })
        {
            table.AddColumn(new NSTableColumn(id)
            {
                Title = header,
                Width = width,
                MinWidth = width * 0.6f,
                ResizingMask = NSTableColumnResizing.Autoresizing,
            });
        }

        var empty = Centered(Icon("key", 34, NSColor.TertiaryLabel), "还没有凭据",
            "点“新建凭据”把常用账号 / 私钥交给钥匙串保管，连接时按需引用。");

        // 右键菜单：与「我的连接」保持一致的操作习惯，不用非得双击或去点行内小图标。
        table.Menu = new NSMenu { Delegate = new CredentialRowMenu(table, vm) };

        _credentialListSource = new CredentialListSource(table, vm.Items,
            onSelect: item => vm.SelectedItem = item,
            onActivate: item => _ = vm.EditCommand.ExecuteAsync(item),
            onDelete: item =>
            {
                vm.SelectedItem = item;
                _ = vm.DeleteCommand.ExecuteAsync(item);
            });

        void SyncCount()
        {
            ((NSTextField)count.Subviews[0]).StringValue = vm.Items.Count.ToString();
            empty.Hidden = vm.Items.Count > 0;
        }

        vm.Items.CollectionChanged += (_, _) =>
            NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncCount);
        SyncCount();

        var scroll = new NSScrollView
        {
            DocumentView = table,
            DrawsBackground = false,
            BorderType = NSBorderType.NoBorder,
            HasVerticalScroller = true,
            AutohidesScrollers = true,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var listCard = Card();
        listCard.AddSubview(scroll);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            scroll.LeadingAnchor.ConstraintEqualTo(listCard.LeadingAnchor, 1),
            scroll.TrailingAnchor.ConstraintEqualTo(listCard.TrailingAnchor, -1),
            scroll.TopAnchor.ConstraintEqualTo(listCard.TopAnchor, 1),
            scroll.BottomAnchor.ConstraintEqualTo(listCard.BottomAnchor, -1),
        });

        var root = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        root.AddSubview(titleRow);
        root.AddSubview(filterRow);
        root.AddSubview(noteRow);
        root.AddSubview(listCard);
        root.AddSubview(empty);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            titleRow.LeadingAnchor.ConstraintEqualTo(root.SafeAreaLayoutGuide.LeadingAnchor, 30),
            titleRow.TrailingAnchor.ConstraintEqualTo(root.SafeAreaLayoutGuide.TrailingAnchor, -30),
            titleRow.TopAnchor.ConstraintEqualTo(root.SafeAreaLayoutGuide.TopAnchor, 24),

            filterRow.LeadingAnchor.ConstraintEqualTo(titleRow.LeadingAnchor),
            filterRow.TrailingAnchor.ConstraintEqualTo(titleRow.TrailingAnchor),
            filterRow.TopAnchor.ConstraintEqualTo(titleRow.BottomAnchor, 16),

            noteRow.LeadingAnchor.ConstraintEqualTo(titleRow.LeadingAnchor),
            noteRow.TopAnchor.ConstraintEqualTo(filterRow.BottomAnchor, 10),

            listCard.LeadingAnchor.ConstraintEqualTo(titleRow.LeadingAnchor),
            listCard.TrailingAnchor.ConstraintEqualTo(titleRow.TrailingAnchor),
            listCard.TopAnchor.ConstraintEqualTo(noteRow.BottomAnchor, 12),
            listCard.BottomAnchor.ConstraintEqualTo(root.BottomAnchor, -24),

            empty.CenterXAnchor.ConstraintEqualTo(listCard.CenterXAnchor),
            empty.CenterYAnchor.ConstraintEqualTo(listCard.CenterYAnchor),
        });
        return root;
    }

    /// <summary>凭据行右键菜单：按右键落点的那一行构建，而不是当前选中行。</summary>
    private sealed class CredentialRowMenu : NSMenuDelegate
    {
        private readonly NSTableView _table;
        private readonly CredentialsPageViewModel _vm;

        public CredentialRowMenu(NSTableView table, CredentialsPageViewModel vm)
        {
            _table = table;
            _vm = vm;
        }

        public override void MenuWillHighlightItem(NSMenu menu, NSMenuItem? item)
        {
        }

        public override void NeedsUpdate(NSMenu menu)
        {
            menu.RemoveAllItems();

            var row = (int)_table.ClickedRow;
            if (row < 0 || row >= _vm.Items.Count)
            {
                menu.AddItem(WinStyle.MenuItem("新建凭据…", () => _ = _vm.CreateCommand.ExecuteAsync(null), "plus"));
                menu.AddItem(WinStyle.MenuItem("刷新列表", () => _ = _vm.RefreshCommand.ExecuteAsync(null), "arrow.clockwise"));
                return;
            }

            var item = _vm.Items[row];
            _table.SelectRow(row, byExtendingSelection: false);
            _vm.SelectedItem = item;

            menu.AddItem(WinStyle.MenuItem("编辑凭据…", () => _ = _vm.EditCommand.ExecuteAsync(item), "pencil"));
            menu.AddItem(WinStyle.MenuItem("创建副本", () => _ = _vm.DuplicateCommand.ExecuteAsync(item), "plus.square.on.square"));
            menu.AddItem(WinStyle.MenuItem("复制用户名", () =>
            {
                NSPasteboard.GeneralPasteboard.ClearContents();
                NSPasteboard.GeneralPasteboard.SetStringForType(item.Username, "public.utf8-plain-text");
            }, "doc.on.doc", enabled: !string.IsNullOrEmpty(item.Username)));
            menu.AddItem(NSMenuItem.SeparatorItem);
            menu.AddItem(WinStyle.MenuItem("新建凭据…", () => _ = _vm.CreateCommand.ExecuteAsync(null), "plus"));
            menu.AddItem(NSMenuItem.SeparatorItem);
            menu.AddItem(WinStyle.MenuItem("删除凭据…", () => _ = _vm.DeleteCommand.ExecuteAsync(item), "trash", danger: true));
        }
    }

    /// <summary>标题旁的数量胶囊（对齐 Windows 版「凭据 (5)」）。</summary>
    private static NSView CountBadge()
    {
        var pill = new CardView(() => NSColor.SecondaryLabel.ColorWithAlphaComponent(0.12f), cornerRadius: 9);
        var n = Styled("0", 11, NSFontWeight.Semibold, NSColor.SecondaryLabel);
        pill.AddSubview(n);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            n.CenterXAnchor.ConstraintEqualTo(pill.CenterXAnchor),
            n.CenterYAnchor.ConstraintEqualTo(pill.CenterYAnchor),
            pill.WidthAnchor.ConstraintGreaterThanOrEqualTo(22),
            pill.HeightAnchor.ConstraintEqualTo(18),
            pill.LeadingAnchor.ConstraintEqualTo(n.LeadingAnchor, -7),
            pill.TrailingAnchor.ConstraintEqualTo(n.TrailingAnchor, 7),
        });
        return pill;
    }

    // ── 容器切换 ────────────────────────────────────────────────

    private void Swap(NSView content)
    {
        _showingDetail = false;
        _showingHome = false;
        // 离开当前页面即停掉首页时钟；_homeDateLine 交给下一次 BuildHome 覆盖。
        _homeClockTimer?.Invalidate();
        _homeClockTimer = null;
        foreach (var v in _container.Subviews.ToArray())
        {
            v.RemoveFromSuperview();
        }

        content.TranslatesAutoresizingMaskIntoConstraints = false;
        _container.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            content.LeadingAnchor.ConstraintEqualTo(_container.LeadingAnchor),
            content.TrailingAnchor.ConstraintEqualTo(_container.TrailingAnchor),
            content.TopAnchor.ConstraintEqualTo(_container.TopAnchor),
            content.BottomAnchor.ConstraintEqualTo(_container.BottomAnchor),
        });
    }

    // ── 组件 ────────────────────────────────────────────────────

    private static NSView EmptyState(string title, string body, string symbol)
        => Centered(Icon(symbol, 44, NSColor.TertiaryLabel), title, body);

    private static NSView Centered(NSView top, string title, string? body = null)
    {
        var stack = new NSStackView
        {
            Orientation = NSUserInterfaceLayoutOrientation.Vertical,
            Alignment = NSLayoutAttribute.CenterX,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(top);
        var t = Plain(title, 17);
        t.Alignment = NSTextAlignment.Center;
        stack.AddArrangedSubview(t);
        if (!string.IsNullOrEmpty(body))
        {
            var b = Muted(body, 13);
            b.Alignment = NSTextAlignment.Center;
            stack.AddArrangedSubview(b);
        }

        var host = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        host.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.CenterXAnchor.ConstraintEqualTo(host.CenterXAnchor),
            stack.CenterYAnchor.ConstraintEqualTo(host.CenterYAnchor),
            stack.WidthAnchor.ConstraintLessThanOrEqualTo(360),
        });
        return host;
    }


    /// <summary>
    /// 圆角分组卡 / 分隔线容器。裸 CALayer 的 CGColor 在构造时就冻结，明暗切换不跟随
    /// （深色模式下会白底黑字看不见）—— 本类在 <c>ViewDidChangeEffectiveAppearance</c> 时
    /// 按当前外观重刷 layer 颜色。<paramref name="fill"/> 为 null 时只作分隔线（描边色填充）。
    /// </summary>
    private sealed class CardView : NSView
    {
        private readonly Func<NSColor>? _fill;
        private readonly Func<NSColor>? _border;

        private readonly bool _elevated;
        private readonly bool _glass;

        public CardView(Func<NSColor>? fill, Func<NSColor>? border = null, nfloat cornerRadius = default,
            bool elevated = false, bool glass = false)
        {
            _fill = fill;
            _border = border;
            _elevated = elevated;
            _glass = glass;
            WantsLayer = true;
            TranslatesAutoresizingMaskIntoConstraints = false;
            Layer!.CornerRadius = cornerRadius;
            if (border is not null)
            {
                Layer.BorderWidth = 1;
            }

            if (glass)
            {
                // 毛玻璃底：材质与左侧栏一致，铺在最底层、按同样圆角裁切 —— 卡片的 fill 留空，
                // 让磨砂自己透出后面的底色，全应用的「框」看上去就是同一种材质。
                var blur = new NSVisualEffectView
                {
                    Material = NSVisualEffectMaterial.Sidebar,
                    BlendingMode = NSVisualEffectBlendingMode.WithinWindow,
                    State = NSVisualEffectState.FollowsWindowActiveState,
                    TranslatesAutoresizingMaskIntoConstraints = false,
                };
                blur.WantsLayer = true;
                blur.Layer!.CornerRadius = cornerRadius;
                blur.Layer.MasksToBounds = true;
                AddSubview(blur, NSWindowOrderingMode.Below, null);
                NSLayoutConstraint.ActivateConstraints(new[]
                {
                    blur.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                    blur.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
                    blur.TopAnchor.ConstraintEqualTo(TopAnchor),
                    blur.BottomAnchor.ConstraintEqualTo(BottomAnchor),
                });
            }

            if (elevated && !glass)
            {
                Layer.ShadowOpacity = 0.04f;
                Layer.ShadowRadius = 8;
                Layer.ShadowOffset = new CGSize(0, -1);
            }
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        public override void ViewDidMoveToWindow()
        {
            base.ViewDidMoveToWindow();
            Refresh();
        }

        /// <summary>标准内容表面卡：调色板的卡片底 + 发丝描边 + 极轻投影。</summary>
        public static CardView Surface(nfloat cornerRadius)
        {
            // 设计稿的基调是「磨砂背景 + 白内容卡」：卡片用不透明白，配发丝描边与极轻投影，
            // 层次靠卡片"浮起来"，而不是全屏同一种材质。
            CardView card = null!;
            card = new CardView(() => Palette.CardSurface(card), () => Palette.Hairline(card),
                cornerRadius, elevated: true);
            card.Refresh();
            return card;
        }

        private void Refresh()
        {
            var prev = NSAppearance.CurrentAppearance;
            NSAppearance.CurrentAppearance = EffectiveAppearance;
            if (_fill is not null)
            {
                Layer!.BackgroundColor = _fill().CGColor;
            }
            if (_border is not null)
            {
                Layer!.BorderColor = _border().CGColor;
            }

            if (_elevated)
            {
                Layer!.ShadowColor = NSColor.Black.CGColor;
            }

            NSAppearance.CurrentAppearance = prev;
        }
    }

    // 分层靠**抬升**而不是**染色**：卡片用系统的内容表面色（浅色下接近白、
    // 深色下比窗口底稍亮），配细描边 + 极轻投影。
    // 之前是「灰底上再叠一层灰」，两者明度太近，整块看着发闷、像没渲染完；
    // 这也是 macOS 系统设置 / Finder 的分组做法，不是刺眼的"白卡压灰底"。
    private static CardView Card() => CardView.Surface(8);

    /// <summary>行尾的「…」更多按钮：点开与右键同一套菜单（设计稿里每张卡 / 每行都有）。
    /// 用 <c>PopUpMenuPositioningItem</c> 定位，不需要鼠标事件。</summary>
    private static NSButton MoreButton(Func<NSMenu?> menuFactory)
    {
        var b = NSButton.CreateButton(string.Empty, () => { });
        b.Bordered = false;
        b.Image = NSImage.GetSystemSymbol("ellipsis", null);
        b.ContentTintColor = NSColor.TertiaryLabel;
        b.SymbolConfiguration = NSImageSymbolConfiguration.Create(13, NSFontWeight.Regular);
        b.TranslatesAutoresizingMaskIntoConstraints = false;
        b.Activated += (_, _) =>
        {
            if (menuFactory() is { } menu)
            {
                NSMenu.PopUpContextMenu(menu, NSApplication.SharedApplication.CurrentEvent, b);
            }
        };
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            b.WidthAnchor.ConstraintEqualTo(24),
            b.HeightAnchor.ConstraintEqualTo(24),
        });
        return b;
    }

    /// <summary>把一段内容放进带内边距的毛玻璃卡片（首页问候区这类「裸铺」的区块用）。</summary>
    private static NSView CardWithContent(NSView content, nfloat padX, nfloat padY)
    {
        var card = Card();
        card.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            content.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, padX),
            content.TopAnchor.ConstraintEqualTo(card.TopAnchor, padY),
            content.TrailingAnchor.ConstraintLessThanOrEqualTo(card.TrailingAnchor, -padX),
            content.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -padY),
        });
        return card;
    }

    private static CardView Hairline()
    {
        CardView line = null!;
        line = new CardView(() => Palette.Hairline(line));
        return line;
    }

    private static NSProgressIndicator Spinner()
    {
        var p = new NSProgressIndicator
        {
            Style = NSProgressIndicatorStyle.Spinning,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        p.StartAnimation(null);
        p.WidthAnchor.ConstraintEqualTo(32).Active = true;
        p.HeightAnchor.ConstraintEqualTo(32).Active = true;
        return p;
    }

    private static NSImageView Icon(string symbol, nfloat size, NSColor tint) => new()
    {
        Image = NSImage.GetSystemSymbol(symbol, null),
        ContentTintColor = tint,
        TranslatesAutoresizingMaskIntoConstraints = false,
        SymbolConfiguration = NSImageSymbolConfiguration.Create(size, NSFontWeight.Regular),
    };

    private static NSTextField SectionLabel(string text) => new()
    {
        StringValue = text,
        Bordered = false,
        Editable = false,
        Selectable = false,
        DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(11, NSFontWeight.Semibold),
        TextColor = NSColor.SecondaryLabel,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private static NSTextField Big(string text, nfloat size) => Styled(text, size, NSFontWeight.Bold, NSColor.Label);

    private static NSTextField Plain(string text, nfloat size) => Styled(text, size, NSFontWeight.Regular, NSColor.Label);

    private static NSTextField Muted(string text, nfloat size)
        => Styled(text, size, NSFontWeight.Regular, NSColor.SecondaryLabel);

    private static NSTextField Styled(string text, nfloat size, nfloat weight, NSColor color) => new()
    {
        StringValue = text,
        Bordered = false,
        Editable = false,
        Selectable = false,
        DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(size, weight),
        TextColor = color,
        LineBreakMode = NSLineBreakMode.TruncatingTail,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    /// <summary>详情页「更多操作」弹出菜单用的菜单项。</summary>
    private static NSMenuItem MenuItem(string title, Action action)
    {
        var item = new NSMenuItem(title);
        item.Activated += (_, _) => action();
        return item;
    }

    private static NSView Gap(nfloat h)
    {
        var v = new NSView { TranslatesAutoresizingMaskIntoConstraints = false };
        v.HeightAnchor.ConstraintEqualTo(h).Active = true;
        return v;
    }

}
