using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Pages;

/// <summary>
/// 右侧详情面板。展示选中连接的信息与快速连接入口，不显示凭据密码。
/// </summary>
public partial class ConnectionDetailPanel : UserControl
{
    public ConnectionDetailPanel() => InitializeComponent();

    /// <summary>
    /// 拦截代理开关的本地翻转，交由 ViewModel 异步启停后经 OneWay 绑定驱动视觉状态，
    /// 避免 WPF CheckBox 本地写入 IsChecked 冲掉 OneWay 绑定或在启动失败时状态错位。
    /// </summary>
    private void OnProxySwitchPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            vm.ToggleAccelerationForRowCommand.Execute(item);
        }
    }

    private void OnProxySwitchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter
            && sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            vm.ToggleAccelerationForRowCommand.Execute(item);
        }
    }

    private void OnMacStreamSwitchPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            vm.ToggleMacStreamEnabledForRowCommand.Execute(item);
        }
    }

    private void OnMacStreamSwitchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter
            && sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            vm.ToggleMacStreamEnabledForRowCommand.Execute(item);
        }
    }

    /// <summary>复制主机 / IP 到剪贴板。</summary>
    private void OnCopyHostClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionItemViewModel item)
        {
            CopyHost(item);
        }
    }

    private void CopyHost(ConnectionItemViewModel item)
    {
        if (string.IsNullOrEmpty(item.CopyableAddress))
        {
            return;
        }

        ClipboardText.TryCopy(item.CopyableAddress);
    }

    private void OnDirectHighSpeedSwitchPreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            _ = vm.TogglePreferWinStreamAsync(item);
        }
    }

    private void OnDirectHighSpeedSwitchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter
            && sender is FrameworkElement { IsEnabled: true, DataContext: ConnectionItemViewModel item }
            && DataContext is ConnectionsPageViewModel vm)
        {
            e.Handled = true;
            _ = vm.TogglePreferWinStreamAsync(item);
        }
    }

    private void OnDirectFallbackRdpClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionItemViewModel item
            && DataContext is ConnectionsPageViewModel vm)
        {
            vm.OpenStandardRdpForItem(item);
        }
    }

    private void OnDirectSaveTransientClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ConnectionItemViewModel item
            && DataContext is ConnectionsPageViewModel vm)
        {
            _ = vm.SaveTransientP2pItemAsync(item);
        }
    }

    private void OnDirectDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectionsPageViewModel vm)
        {
            vm.RequestOpenDirectDiagnostics();
        }
    }

    /// <summary>「连接 ▾」：这台主机的其他打开方式（PowerShell / 文件传输）。有活动会话时另有
    /// 新建会话（跳过去重强制再开）/ 重新连接（断开全部后重连）/ 断开连接。
    /// 编辑、测试已在下方按钮行，不再重复。</summary>
    private void OnConnectMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button
            || button.DataContext is not ConnectionItemViewModel item
            || DataContext is not ConnectionsPageViewModel vm)
        {
            return;
        }

        var menu = new ContextMenu();
        if (item.HasActiveSession)
        {
            if (!item.IsWindowsDirectConnection && !item.IsMacStreamEnabled)
            {
                menu.Items.Add(new MenuItem { Header = "新建会话", Command = vm.NewSessionCommand, CommandParameter = item }.WithIcon("Ui.Add"));
            }
            menu.Items.Add(new MenuItem { Header = "重新连接", Command = vm.ReconnectItemCommand, CommandParameter = item }.WithIcon("Ui.Refresh"));
            menu.Items.Add(new MenuItem { Header = "断开连接", Command = vm.DisconnectItemCommand, CommandParameter = item }.WithIcon("Ui.Disconnected"));
            menu.Items.Add(new Separator());
        }

        foreach (var entry in BuildOpenWithItems(vm, item))
        {
            menu.Items.Add(entry);
        }
        if (menu.Items.Count == 0)
        {
            var copy = new MenuItem { Header = item.IsP2pConnection ? "复制设备识别码" : "复制主机地址" }.WithIcon("Ui.Copy");
            copy.Click += (_, _) => CopyHost(item);
            menu.Items.Add(copy);
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
    }

    /// <summary>「打开方式」菜单项：Mac 标准 VNC 回退置顶，其次 PowerShell 与文件传输（Windows 点对点直连不显示无关项）。</summary>
    internal static IEnumerable<MenuItem> BuildOpenWithItems(ConnectionsPageViewModel vm, ConnectionItemViewModel item)
    {
        if (item.CanFallbackStandardVnc)
        {
            var vncItem = new MenuItem
            {
                Header = "标准 VNC",
                ToolTip = "使用标准 VNC 协议连接（兼容远程锁屏与登录界面）",
                Command = vm.OpenStandardVncForRowCommand,
                CommandParameter = item,
            }.WithIcon("Ui.ProtocolVnc");
            yield return vncItem;
        }

        if (vm.CanOpenPowerShell(item) && !item.IsTransientP2pPeer)
        {
            yield return new MenuItem { Header = "PowerShell 会话", Command = vm.OpenPowerShellCommand, CommandParameter = item }.WithIcon("Ui.ProtocolSsh");
        }

        if (!item.IsLocalSelfDevice && item.SupportsFileTransfer)
        {
            yield return new MenuItem
            {
                Header = item.Profile.FileTransfer.ResolveChannel(item.Profile) == RemoteFlow.Core.Models.FileTransferChannel.P2pFile
                    ? "文件传输 (P2P)…"
                    : "文件传输…",
                Command = vm.OpenFileTransferCommand,
                CommandParameter = item,
                ToolTip = item.FileTransferHint
            }.WithIcon("Ui.FileTransfer");
        }
    }

    /// <summary>「更多」菜单：名称行旁按钮之外的低频动作。复制地址、收藏旁边已有按钮，不再重复。</summary>
    private void OnActionsMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button
            || button.DataContext is not ConnectionItemViewModel item
            || DataContext is not ConnectionsPageViewModel vm)
        {
            return;
        }

        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "创建副本", Command = vm.DuplicateCommand, CommandParameter = item }.WithIcon("Ui.Clipboard"));
        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "删除连接", Command = vm.DeleteCommand, CommandParameter = item }.WithIcon("Ui.Delete");
        MenuItemAssist.SetIsDanger(delete, true);
        menu.Items.Add(delete);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
    }

}
