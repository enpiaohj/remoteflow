using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.WinStream;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>
/// 会话工具条：显示在标题栏行（Tab 条右侧）的会话级操作区。
/// <para>
/// 内容自会话视图内的常驻条迁移而来（状态入口 / 主机名 / 协议专属操作 / 全屏档切换）。
/// DataContext 为选中的 <see cref="SessionTabViewModel"/>；协议专属分组（RDP / SSH / VNC）
/// 按 <see cref="SessionTabViewModel.Protocol"/> 显隐。状态入口点击通过
/// <see cref="SessionTabViewModel.StatusEntryRequested"/> 通知宿主打开质量详情 Flyout
/// （Flyout 定位与生命周期仍由会话视图管理）。
/// </para>
/// </summary>
public sealed partial class SessionToolsBar : UserControl
{
    public SessionToolsBar()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ApplyProtocolVisibility();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        => ApplyProtocolVisibility();

    /// <summary>按会话协议显示对应的工具分组，其余隐藏。</summary>
    private void ApplyProtocolVisibility()
    {
        if (DataContext is not SessionTabViewModel tab)
        {
            return;
        }

        var isFast = tab.IsFastStream;
        StreamToolsDock.Visibility = isFast ? Visibility.Visible : Visibility.Collapsed;
        RdpToolsDock.Visibility = !isFast && tab.ToolProtocol == ProtocolType.Rdp ? Visibility.Visible : Visibility.Collapsed;
        SshToolsDock.Visibility = !isFast && tab.ToolProtocol == ProtocolType.Ssh ? Visibility.Visible : Visibility.Collapsed;
        VncToolsDock.Visibility = !isFast && tab.ToolProtocol == ProtocolType.Vnc ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnStreamQualityClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SessionTabViewModel tab) return;
        if (tab.IsMacStream) OnMacQualityClick(sender, e);
        else if (tab.IsWinStream) OnWinStreamQualityClick(sender, e);
    }

    private static void OpenAnchoredMenu(Button button, ContextMenu menu)
    {
        menu.PlacementTarget = button;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 0;
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = static (popupSize, targetSize, _) =>
        [
            new CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, targetSize.Height + 2),
                PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, -popupSize.Height - 2),
                PopupPrimaryAxis.Horizontal),
        ];
        menu.IsOpen = true;
    }

    private void OnStreamScaleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SessionTabViewModel tab) return;
        OpenAnchoredMenu(button, BuildStreamScaleMenu(tab));
    }

    internal static ContextMenu BuildStreamScaleMenu(SessionTabViewModel tab)
    {
        var menu = new ContextMenu();
        MenuItem S(string label, string toolTip, VncScaleMode mode)
        {
            var mi = new MenuItem { Header = label, ToolTip = toolTip, IsCheckable = true, IsChecked = tab.VncScale == mode };
            mi.Click += (_, _) => tab.SetVncScale(mode);
            return mi;
        }
        menu.Items.Add(S("实际大小", "按 1:1 物理像素显示", VncScaleMode.Original));
        menu.Items.Add(S("适应窗口", "保持纵横比缩放以适应窗口", VncScaleMode.FitToWindow));
        menu.Items.Add(S("填充窗口", "拉伸画面以填满整个窗口", VncScaleMode.Fill));
        return menu;
    }

    private void OnMacCtrlToCmdClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is SessionTabViewModel { IsMacStream: true } tab)
            tab.ToggleMacCtrlToCmd();
    }

    /// <summary>Mac 高速画面：标题栏画质快捷切换菜单。</summary>
    private void OnMacQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SessionTabViewModel { IsMacStream: true } tab)
        {
            return;
        }

        OpenAnchoredMenu(button, BuildMacQualityMenu(tab));
    }

    /// <summary>Windows 高速画面：标题栏画质快捷切换菜单。</summary>
    private void OnWinStreamQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SessionTabViewModel { IsWinStream: true } tab)
        {
            return;
        }

        OpenAnchoredMenu(button, BuildWinStreamQualityMenu(tab));
    }

    internal static ContextMenu BuildWinStreamQualityMenu(SessionTabViewModel tab)
    {
        var menu = new ContextMenu();
        foreach (var item in BuildWinStreamQualityItems(tab))
            menu.Items.Add(item);
        return menu;
    }

    internal static IEnumerable<Control> BuildWinStreamQualityItems(SessionTabViewModel tab)
    {
        MenuItem Q(string label, string toolTip, WinStreamQuality q)
        {
            var mi = new MenuItem { Header = label, ToolTip = toolTip, IsCheckable = true, IsChecked = tab.WinStreamQuality == q };
            mi.Click += (_, _) => tab.SetWinStreamQuality(q);
            return mi;
        }

        yield return Q("流畅优先", "优先保障低延迟与流畅度（最高 720p）", WinStreamQuality.Smooth);
        yield return Q("高清均衡（推荐）", "清晰度与流畅度均衡（最高 1440p）", WinStreamQuality.Balanced);
        yield return Q("超清原画", "以原生分辨率与高码率输出画面", WinStreamQuality.Ultra);
        yield return new Separator();
        foreach (var item in BuildRefreshAndTrueColorItems(tab, supports144: true))
            yield return item;
        yield return new Separator();
        var setDefault = new MenuItem
        {
            Header = "设为默认画质",
            ToolTip = "将当前画质设为新连接设备的默认配置",
        }.WithIcon("Ui.Pin");
        setDefault.Click += (_, _) => tab.SaveCurrentQualityAsGlobalDefault();
        yield return setDefault;
    }

    internal static ContextMenu BuildMacQualityMenu(SessionTabViewModel tab)
    {
        var menu = new ContextMenu();
        foreach (var item in BuildMacQualityItems(tab))
            menu.Items.Add(item);
        return menu;
    }

    internal static IEnumerable<Control> BuildMacQualityItems(SessionTabViewModel tab)
    {
        MenuItem Q(string label, string toolTip, MacStreamQuality q)
        {
            var mi = new MenuItem
            {
                Header = label,
                ToolTip = toolTip,
                IsCheckable = true,
                IsChecked = tab.MacQuality == q,
            };
            mi.Click += (_, _) => tab.SetMacQuality(q);
            return mi;
        }

        yield return Q("流畅优先", "优先保障低延迟与流畅度", MacStreamQuality.Smooth);
        yield return Q("高清均衡（推荐）", "清晰度与流畅度均衡", MacStreamQuality.Balanced);
        yield return Q("超清原画", "Retina 原生分辨率高码率输出", MacStreamQuality.Retina);
        yield return new Separator();
        foreach (var item in BuildRefreshAndTrueColorItems(tab, supports144: false))
            yield return item;
        yield return new Separator();
        var setDefault = new MenuItem
        {
            Header = "设为默认画质",
            ToolTip = "将当前画质设为新连接设备的默认配置",
        }.WithIcon("Ui.Pin");
        setDefault.Click += (_, _) => tab.SaveCurrentQualityAsGlobalDefault();
        yield return setDefault;
    }

    private static IEnumerable<Control> BuildRefreshAndTrueColorItems(SessionTabViewModel tab, bool supports144)
    {
        var fpsSub = new MenuItem
        {
            Header = tab.StreamTargetFps > 0 ? $"刷新率：{tab.StreamTargetFps} Hz" : "刷新率：自动",
            ToolTip = "设置远程画面的目标刷新率",
        }.WithIcon("Ui.FastStream");

        MenuItem F(string label, int fps)
        {
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = tab.StreamTargetFps == fps };
            mi.Click += (_, _) => tab.SetStreamRefreshRate(fps);
            return mi;
        }

        fpsSub.Items.Add(F("自动", 0));
        fpsSub.Items.Add(F("60 Hz", 60));
        fpsSub.Items.Add(F("90 Hz", 90));
        fpsSub.Items.Add(F("120 Hz", 120));
        if (supports144)
            fpsSub.Items.Add(F("144 Hz", 144));
        yield return fpsSub;

        var singleLayer = new MenuItem
        {
            Header = "单层真彩",
            IsCheckable = true,
            IsChecked = tab.StreamSingleLayerHighRefresh,
            ToolTip = "以高码率视频流直接输出，不叠加静态无损补丁层；关闭后静止时自动叠加 4:4:4 无损文字层。",
        };
        singleLayer.Click += (_, _) => tab.ToggleStreamSingleLayerHighRefresh();
        yield return singleLayer;

        var resSub = new MenuItem
        {
            Header = tab.StreamResolutionMenuHeader,
            ToolTip = "更改远程会话的显示分辨率。若物理显示器不支持目标分辨率，将自动启用虚拟显示器；断开连接后恢复原有设置。",
        }.WithIcon("Ui.Resolution");

        var resMatchLocal = new MenuItem
        {
            Header = "自动（推荐）",
            ToolTip = "自动匹配客户端窗口分辨率，断开连接后恢复原有显示设置",
            IsCheckable = true,
            IsChecked = tab.StreamAdaptResolution && string.IsNullOrEmpty(tab.StreamResolutionPreset),
        };
        resMatchLocal.Click += (_, _) => tab.SetStreamResolutionMode(adaptResolution: true, preset: string.Empty);
        resSub.Items.Add(resMatchLocal);

        var resNative = new MenuItem
        {
            Header = "远程默认",
            ToolTip = "保持远程设备当前的显示分辨率",
            IsCheckable = true,
            IsChecked = !tab.StreamAdaptResolution,
        };
        resNative.Click += (_, _) => tab.SetStreamResolutionMode(adaptResolution: false, preset: string.Empty);
        resSub.Items.Add(resNative);
        resSub.Items.Add(new Separator());

        void AddResPreset(string label, string preset, string? toolTip = null)
        {
            var mi = new MenuItem
            {
                Header = label,
                ToolTip = toolTip,
                IsCheckable = true,
                IsChecked = tab.StreamAdaptResolution
                            && string.Equals(tab.StreamResolutionPreset, preset, StringComparison.OrdinalIgnoreCase),
            };
            mi.Click += (_, _) => tab.SetStreamResolutionMode(adaptResolution: true, preset: preset);
            resSub.Items.Add(mi);
        }

        AddResPreset("3840 × 2160", "3840x2160", "4K 超高清");
        AddResPreset("2560 × 1600", "2560x1600", "WQXGA (16:10)");
        AddResPreset("2560 × 1440", "2560x1440", "QHD (2K)");
        AddResPreset("1920 × 1200", "1920x1200", "WUXGA (16:10)");
        AddResPreset("1920 × 1080", "1920x1080", "全高清 (1080p)");
        AddResPreset("1600 × 900", "1600x900");
        AddResPreset("1440 × 900", "1440x900");
        yield return resSub;

        var scaleSub = new MenuItem
        {
            Header = tab.StreamDisplayScaleMenuHeader,
            ToolTip = "更改远程会话中文本、应用和其他项目的大小；断开连接后恢复原有设置。",
        }.WithIcon("Ui.Scale");

        void AddScaleOption(string label, int pct, string? toolTip = null)
        {
            var mi = new MenuItem
            {
                Header = label,
                ToolTip = toolTip,
                IsCheckable = true,
                IsChecked = tab.StreamDisplayScalePercent == pct,
            };
            mi.Click += (_, _) => tab.SetStreamDisplayScalePercent(pct);
            scaleSub.Items.Add(mi);
        }

        AddScaleOption("自动（推荐）", 0, tab.StreamAutoScaleOptionToolTip);
        scaleSub.Items.Add(new Separator());
        AddScaleOption("100%", 100);
        AddScaleOption("125%", 125);
        AddScaleOption("150%", 150);
        AddScaleOption("175%", 175);
        AddScaleOption("200%", 200);
        yield return scaleSub;
    }

    internal static MenuItem BuildMacShortcutsSubmenu(SessionTabViewModel tab)
    {
        var sub = new MenuItem { Header = "Mac 快捷键", ToolTip = "向远程 Mac 发送常用系统快捷键" }.WithIcon("Ui.Keyboard");
        void AddShortcut(string header, string code, int mods, string gesture)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            mi.Click += (_, _) => tab.SendMacShortcut(code, mods);
            sub.Items.Add(mi);
        }

        AddShortcut("聚焦搜索", "Space", 8, "⌘ + Space");
        AddShortcut("切换应用", "Tab", 8, "⌘ + Tab");
        AddShortcut("切换输入法", "Space", 2, "⌃ + Space");
        sub.Items.Add(new Separator());
        AddShortcut("锁定屏幕", "KeyQ", 10, "⌃ + ⌘ + Q");
        AddShortcut("退出应用", "KeyQ", 8, "⌘ + Q");
        AddShortcut("强制退出", "Escape", 12, "⌥ + ⌘ + Esc");
        return sub;
    }

    /// <summary>「更多」：按会话类型列出不常驻的操作，每项带文字与快捷键。</summary>
    private void OnMoreToolsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind } button || DataContext is not SessionTabViewModel tab)
        {
            return;
        }

        var menu = new ContextMenu();
        foreach (var item in BuildMoreItems(kind, tab))
        {
            menu.Items.Add(item);
        }

        OpenAnchoredMenu(button, menu);
    }

    internal static IEnumerable<Control> BuildMoreItems(string kind, SessionTabViewModel tab)
    {
        static MenuItem Item(string header, ICommand command, string icon, string? gesture = null, string? toolTip = null)
            => new MenuItem
            {
                Header = header,
                Command = command,
                InputGestureText = gesture ?? string.Empty,
                ToolTip = toolTip,
            }.WithIcon(icon);

        switch (kind)
        {
            case "Stream":
                if (tab.CanOpenFileTransferTab)
                {
                    yield return Item("文件传输", tab.OpenFileTransferTabCommand, "Ui.FileTransfer", toolTip: tab.FileTransferTabToolTip);
                    yield return new Separator();
                }

                if (tab.IsWinStream)
                {
                    yield return Item("发送 Ctrl+Alt+Del", tab.SendCtrlAltDeleteCommand, "Ui.Keyboard");
                    yield return Item("任务管理器", tab.SendTaskManagerCommand, "Ui.TaskManager", toolTip: "打开远程任务管理器");
                    yield return new Separator();
                    var refreshWin = new MenuItem { Header = "刷新画面", ToolTip = "立即请求远程刷新关键帧" }.WithIcon("Ui.Refresh");
                    refreshWin.Click += (_, _) => tab.RequestWinStreamRefreshFrame();
                    yield return refreshWin;
                }
                else if (tab.IsMacStream)
                {
                    yield return BuildMacShortcutsSubmenu(tab);
                    yield return Item("键入剪贴板文本", tab.TypeClipboardCommand, "Ui.Paste", toolTip: "将本地剪贴板文本作为键盘输入发送到远程设备");
                    yield return new Separator();
                    var refreshMac = new MenuItem { Header = "刷新画面", ToolTip = "立即请求远程刷新关键帧" }.WithIcon("Ui.Refresh");
                    refreshMac.Click += (_, _) => tab.RequestMacRefreshFrame();
                    yield return refreshMac;
                    var restart = new MenuItem { Header = "重启轻代理", ToolTip = "重新启动远程 Mac 轻代理并自动重新连接" }.WithIcon("Ui.Refresh");
                    restart.Click += (_, _) => tab.RequestMacRestartAgent();
                    yield return restart;
                    var stdVnc = new MenuItem { Header = "标准 VNC", ToolTip = "改用标准 VNC 协议打开此设备" }.WithIcon("Ui.ProtocolVnc");
                    stdVnc.Click += (_, _) => tab.RequestMacOpenStandardVnc();
                    yield return stdVnc;
                }
                break;

            case "Rdp":
                yield return Item("缩放显示", tab.ToggleScalingCommand, "Ui.Scale", toolTip: "在适应窗口与实际大小之间切换");
                yield return Item("发送 Ctrl+Alt+Del", tab.SendCtrlAltDeleteCommand, "Ui.Keyboard");
                yield return Item("任务管理器", tab.SendTaskManagerCommand, "Ui.TaskManager", toolTip: "打开远程任务管理器");
                if (tab.CanOpenFileTransferTab || tab.CanOpenPowerShell)
                {
                    yield return new Separator();
                }

                if (tab.CanOpenFileTransferTab)
                {
                    yield return Item("文件传输", tab.OpenFileTransferTabCommand, "Ui.FileTransfer", toolTip: tab.FileTransferTabToolTip);
                }

                if (tab.CanOpenPowerShell)
                {
                    yield return Item("PowerShell", tab.OpenPowerShellSessionCommand, "Ui.ProtocolSsh", toolTip: "在新标签页中打开此主机的 PowerShell 会话");
                }

                break;

            case "Ssh":
                yield return Item("复制", tab.CopySelectionCommand, "Ui.Copy", "Ctrl+Shift+C", "复制选中内容");
                yield return Item("粘贴", tab.PasteClipboardCommand, "Ui.Paste", "Ctrl+Shift+V", "粘贴剪贴板内容");
                yield return Item("查找", tab.SearchTerminalCommand, "Ui.Search", "Ctrl+Shift+F", "在终端输出中查找文本");
                yield return new Separator();
                yield return Item("清除屏幕", tab.ClearTerminalCommand, "Ui.Clear");
                break;

            case "Vnc":
                if (tab.IsMacStream)
                {
                    var ctrlCmd = new MenuItem
                    {
                        Header = "Ctrl 映射为 Command",
                        ToolTip = "将本地 Ctrl 键映射为 macOS Command (⌘) 键",
                        IsCheckable = true,
                        IsChecked = tab.MacCtrlToCmd,
                    };
                    ctrlCmd.Click += (_, _) => tab.ToggleMacCtrlToCmd();
                    yield return ctrlCmd;

                    yield return BuildMacShortcutsSubmenu(tab);
                    yield return Item("键入剪贴板文本", tab.TypeClipboardCommand, "Ui.Paste", toolTip: "将本地剪贴板文本作为键盘输入发送到远程设备");
                    yield return new Separator();

                    var restart = new MenuItem { Header = "重启轻代理", ToolTip = "重新启动远程 Mac 轻代理并自动重新连接" }.WithIcon("Ui.Refresh");
                    restart.Click += (_, _) => tab.RequestMacRestartAgent();
                    yield return restart;

                    var stdVnc = new MenuItem { Header = "标准 VNC", ToolTip = "改用标准 VNC 协议打开此设备" }.WithIcon("Ui.ProtocolVnc");
                    stdVnc.Click += (_, _) => tab.RequestMacOpenStandardVnc();
                    yield return stdVnc;
                }
                else
                {
                    yield return Item("发送 Ctrl+Alt+Del", tab.SendCtrlAltDeleteCommand, "Ui.Keyboard");
                    yield return Item("键入剪贴板文本", tab.TypeClipboardCommand, "Ui.Paste", toolTip: "将本地剪贴板文本作为键盘输入发送到远程设备");
                    if (tab.IsVmwareConsole)
                    {
                        yield return Item(tab.VmwareResolutionLabel, tab.CycleVmwareResolutionCommand, "Ui.Resolution");
                    }
                }

                break;
        }
    }

    private void OnStatusEntryClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is SessionTabViewModel tab)
        {
            tab.RaiseStatusEntryRequested();
        }
    }
}
