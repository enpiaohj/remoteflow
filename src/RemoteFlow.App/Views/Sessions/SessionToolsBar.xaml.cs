using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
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

        RdpToolsDock.Visibility = tab.ToolProtocol == ProtocolType.Rdp ? Visibility.Visible : Visibility.Collapsed;
        SshToolsDock.Visibility = tab.ToolProtocol == ProtocolType.Ssh ? Visibility.Visible : Visibility.Collapsed;
        VncToolsDock.Visibility = tab.ToolProtocol == ProtocolType.Vnc ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Mac 高速画面：标题栏画质快捷切换菜单。</summary>
    private void OnMacQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SessionTabViewModel { IsMacStream: true } tab)
        {
            return;
        }

        var menu = BuildMacQualityMenu(tab);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    internal static ContextMenu BuildMacQualityMenu(SessionTabViewModel tab)
    {
        var menu = new ContextMenu();
        foreach (var item in BuildMacQualityItems(tab))
            menu.Items.Add(item);
        return menu;
    }

    internal static IEnumerable<MenuItem> BuildMacQualityItems(SessionTabViewModel tab)
    {
        MenuItem Q(string label, MacStreamQuality q)
        {
            var mi = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = tab.MacQuality == q,
            };
            mi.Click += (_, _) => tab.SetMacQuality(q);
            return mi;
        }

        yield return Q("标清流畅（标准分辨率 · 省流低延迟）", MacStreamQuality.Smooth);
        yield return Q("高清均衡（1080p+ 清晰 · 推荐）", MacStreamQuality.Balanced);
        yield return Q("超清原画（原生高分屏 · 精细锐利）", MacStreamQuality.Retina);
    }

    internal static MenuItem BuildMacShortcutsSubmenu(SessionTabViewModel tab)
    {
        var sub = new MenuItem { Header = "发送 Mac 快捷键" }.WithIcon("Ui.Keyboard");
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
        AddShortcut("退出当前应用", "KeyQ", 8, "⌘ + Q");
        AddShortcut("强制退出应用", "Escape", 12, "⌥ + ⌘ + Esc");
        return sub;
    }

    /// <summary>「更多」：按会话类型列出不常驻的操作，每项带文字与快捷键。</summary>
    private void OnMoreToolsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kind } button || DataContext is not SessionTabViewModel tab)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var item in BuildMoreItems(kind, tab))
        {
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    internal static IEnumerable<Control> BuildMoreItems(string kind, SessionTabViewModel tab)
    {
        static MenuItem Item(string header, ICommand command, string icon, string? gesture = null)
            => new MenuItem { Header = header, Command = command, InputGestureText = gesture ?? string.Empty }.WithIcon(icon);

        switch (kind)
        {
            case "Rdp":
                yield return Item("缩放 / 适应窗口", tab.ToggleScalingCommand, "Ui.Scale");
                yield return Item("发送 Ctrl+Alt+Del", tab.SendCtrlAltDeleteCommand, "Ui.Keyboard");
                yield return Item("启动任务管理器", tab.SendTaskManagerCommand, "Ui.TaskManager");
                if (tab.CanOpenFileTransferTab || tab.CanOpenPowerShell)
                {
                    yield return new Separator();
                }

                if (tab.CanOpenFileTransferTab)
                {
                    yield return Item(tab.FileTransferTabToolTip, tab.OpenFileTransferTabCommand, "Ui.FileTransfer");
                }

                if (tab.CanOpenPowerShell)
                {
                    yield return Item("在此主机上打开 PowerShell 会话", tab.OpenPowerShellSessionCommand, "Ui.ProtocolSsh");
                }

                break;

            case "Ssh":
                yield return Item("复制选中内容", tab.CopySelectionCommand, "Ui.Copy", "Ctrl+Shift+C");
                yield return Item("粘贴", tab.PasteClipboardCommand, "Ui.Paste", "Ctrl+Shift+V");
                yield return Item("在输出中查找", tab.SearchTerminalCommand, "Ui.Search", "Ctrl+Shift+F");
                yield return new Separator();
                yield return Item("清屏", tab.ClearTerminalCommand, "Ui.Clear");
                break;

            case "Vnc":
                if (tab.IsMacStream)
                {
                    var ctrlCmd = new MenuItem
                    {
                        Header = "Ctrl 映射为 Command (⌘)",
                        IsCheckable = true,
                        IsChecked = tab.MacCtrlToCmd,
                    };
                    ctrlCmd.Click += (_, _) => tab.ToggleMacCtrlToCmd();
                    yield return ctrlCmd;

                    yield return BuildMacShortcutsSubmenu(tab);
                    yield return Item("将剪贴板内容作为键盘输入发送", tab.TypeClipboardCommand, "Ui.Paste");
                    yield return new Separator();

                    var restart = new MenuItem { Header = "重启 Mac 轻代理并重连" }.WithIcon("Ui.Refresh");
                    restart.Click += (_, _) => tab.RequestMacRestartAgent();
                    yield return restart;

                    var stdVnc = new MenuItem { Header = "以标准 VNC 打开（兼容锁屏）" }.WithIcon("Ui.ProtocolVnc");
                    stdVnc.Click += (_, _) => tab.RequestMacOpenStandardVnc();
                    yield return stdVnc;
                }
                else
                {
                    yield return Item("发送 Ctrl+Alt+Del", tab.SendCtrlAltDeleteCommand, "Ui.Keyboard");
                    yield return Item("将剪贴板内容作为键盘输入发送", tab.TypeClipboardCommand, "Ui.Paste");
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
