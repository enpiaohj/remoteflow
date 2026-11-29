using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Pages;

/// <summary>
/// 「凭据」页面：左边按类型分组的列表，右边是选中凭据的详情。
/// 明文 Secret 只在用户点「显示」或「复制」时从保险库取出：显示 30 秒后自动隐藏，
/// 复制 30 秒后清空剪贴板（剪贴板仍是我们放进去的内容时才清）。视图模型不保存明文。
/// </summary>
public partial class CredentialsPage : UserControl
{
    public CredentialsPage()
    {
        InitializeComponent();

        // 多选模式：行单击切换勾选；Esc 退出。
        CredentialList.PreviewMouseLeftButtonDown += OnListMouseDown;
        CredentialList.KeyDown += OnListKeyDown;

        _hideSecretTimer.Tick += (_, _) => HideSecret();
        _clearClipboardTimer.Tick += (_, _) => ClearCopiedSecret();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => HideSecret();
        IsVisibleChanged += (_, _) => { if (IsVisible) { SelectFirstIfNone(); } };
    }

    // ── 显示 / 复制密钥 ──

    private static readonly TimeSpan SecretLifetime = TimeSpan.FromSeconds(30);
    private const string MaskedSecret = "••••••••••••";
    private readonly DispatcherTimer _hideSecretTimer = new() { Interval = SecretLifetime };
    private readonly DispatcherTimer _clearClipboardTimer = new() { Interval = SecretLifetime };

    /// <summary>复制进剪贴板的密钥的指纹（不留明文），到时比对后再清空。</summary>
    private byte[]? _copiedSecretHash;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyPropertyChanged oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (e.NewValue is INotifyPropertyChanged newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
        }

        if (e.OldValue is CredentialsPageViewModel oldPage)
        {
            oldPage.Items.CollectionChanged -= OnItemsChanged;
        }

        if (e.NewValue is CredentialsPageViewModel newPage)
        {
            newPage.Items.CollectionChanged += OnItemsChanged;
            SelectFirstIfNone();
        }
    }

    private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => Dispatcher.BeginInvoke(DispatcherPriority.Background, SelectFirstIfNone);

    /// <summary>主从视图：没有选中项时默认选中第一条，右边不空着。</summary>
    private void SelectFirstIfNone()
    {
        if (ViewModel is { SelectedItem: null, IsMultiSelect: false, Items.Count: > 0 } vm)
        {
            vm.SelectedItem = vm.Items[0];
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CredentialsPageViewModel.SelectedItem))
        {
            // 换了凭据：先把上一条显示着的明文遮回去。
            HideSecret();
            _ = RefreshFingerprintAsync();
        }
        else if (e.PropertyName == nameof(CredentialsPageViewModel.IsLoading)
                 && sender is CredentialsPageViewModel { IsLoading: false, SelectedItem: null, Items.Count: > 0 } vm)
        {
            // 主从视图：进页面默认选中第一条，右边不空着。
            vm.SelectedItem = vm.Items[0];
        }
    }

    private async void OnRevealSecretClick(object sender, RoutedEventArgs e)
    {
        if (_hideSecretTimer.IsEnabled)
        {
            HideSecret();
            return;
        }

        if (ViewModel is not { SelectedItem: { } item } vm)
        {
            return;
        }

        var secret = await vm.GetSecretForDisplayAsync(item);
        if (secret is null)
        {
            SecretText.Text = "保险库里没有这条凭据的密钥，请编辑后重新填写";
            return;
        }

        // 私钥很长，只显示第一行，完整内容用「复制」。
        var firstLine = secret.Split('\n')[0].TrimEnd('\r');
        SecretText.Text = firstLine.Length < secret.Length ? firstLine + " …" : firstLine;
        SecretText.Foreground = (System.Windows.Media.Brush)FindResource("Text.Primary");
        RevealSecretButton.Content = "隐藏";
        _hideSecretTimer.Stop();
        _hideSecretTimer.Start();
    }

    private void HideSecret()
    {
        _hideSecretTimer.Stop();
        SecretText.Text = MaskedSecret;
        SecretText.Foreground = (System.Windows.Media.Brush)FindResource("Text.Secondary");
        RevealSecretButton.Content = "显示";
    }

    private async void OnCopySecretClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedItem: { } item } vm)
        {
            return;
        }

        var secret = await vm.GetSecretForDisplayAsync(item);
        if (secret is null || !ClipboardText.TryCopy(secret))
        {
            return;
        }

        _copiedSecretHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        _clearClipboardTimer.Stop();
        _clearClipboardTimer.Start();
    }

    /// <summary>30 秒后清空剪贴板：只在剪贴板里仍是我们复制的密钥时才清，用户之后复制的别的内容不动。</summary>
    private void ClearCopiedSecret()
    {
        _clearClipboardTimer.Stop();
        if (_copiedSecretHash is null)
        {
            return;
        }

        try
        {
            if (Clipboard.ContainsText()
                && SHA256.HashData(Encoding.UTF8.GetBytes(Clipboard.GetText())).AsSpan().SequenceEqual(_copiedSecretHash))
            {
                Clipboard.Clear();
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // 剪贴板正被其他程序占用：放弃本次清理，不影响使用。
        }
        finally
        {
            _copiedSecretHash = null;
        }
    }

    /// <summary>选中 SSH 私钥时算出公钥指纹显示；其余类型隐藏这一行。快速切换时只采用最后一次的结果。</summary>
    private async Task RefreshFingerprintAsync()
    {
        var version = ++_fingerprintVersion;
        FingerprintRow.Visibility = Visibility.Collapsed;
        FingerprintText.Text = string.Empty;
        if (ViewModel is not { SelectedItem: { Credential.Type: Core.Models.CredentialType.SshPrivateKey } item } vm)
        {
            return;
        }

        var fingerprint = await vm.GetPrivateKeyFingerprintAsync(item, Protocol.Ssh.SshKeyFingerprint.TryCompute);
        if (version != _fingerprintVersion)
        {
            return;
        }

        FingerprintRow.Visibility = Visibility.Visible;
        FingerprintText.Text = fingerprint ?? "无法读取（私钥格式不认识或口令不对）";
    }

    private int _fingerprintVersion;

    private void OnCopyFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (FingerprintText.Text.StartsWith("SHA256:", StringComparison.Ordinal))
        {
            ClipboardText.TryCopy(FingerprintText.Text);
        }
    }

    /// <summary>详情窄于此宽度时两张卡片上下排。</summary>
    private const double DetailTwoColumnMinWidth = 860;

    private void OnDetailColumnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var stacked = e.NewSize.Width < DetailTwoColumnMinWidth;
        Grid.SetRow(UsageCard, stacked ? 1 : 0);
        Grid.SetColumn(UsageCard, stacked ? 0 : 2);
        Grid.SetColumnSpan(UsageCard, stacked ? 3 : 1);
        Grid.SetColumnSpan(AccountCard, stacked ? 3 : 1);
        UsageCard.Margin = stacked ? new Thickness(0, 16, 0, 0) : new Thickness(0);
    }

    /// <summary>「用在这些设备」里的一台：直接连接。</summary>
    private async void OnConnectUsageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConnectionItemViewModel item }
            && Window.GetWindow(this)?.DataContext is MainViewModel main)
        {
            await main.ConnectionsPage.ConnectAsync(item);
        }
    }

    /// <summary>「用在这些设备」里的一台：回到连接工作台并选中它。</summary>
    private async void OnShowInWorkbenchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConnectionItemViewModel item }
            && Window.GetWindow(this)?.DataContext is MainViewModel main)
        {
            await main.ShowInWorkbenchAsync(item.Id);
        }
    }

    private void OnCopyUsernameClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedItem is { } item)
        {
            ClipboardText.TryCopy(item.Username);
        }
    }

    private CredentialsPageViewModel? ViewModel => DataContext as CredentialsPageViewModel;

    /// <summary>行勾选框点击 = 切换该行选中（与点行同一入口）。</summary>
    private void OnRowCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CredentialItemViewModel item)
        {
            ViewModel?.ToggleSelect(item);
        }

        e.Handled = true;
    }

    /// <summary>批量「更改类型」：按当前合法目标弹出菜单（含 SSH 私钥时无可选项）。</summary>
    private async void OnChangeTypeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ViewModel is not { } vm)
        {
            return;
        }

        var menu = new ContextMenu();
        if (vm.ChangeTypeOptions.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "所选包含 SSH 私钥，无法批量更改类型",
                IsEnabled = false
            });
        }
        else
        {
            foreach (var option in vm.ChangeTypeOptions)
            {
                var target = option.Value;
                var item = new MenuItem { Header = option.Label };
                item.Click += async (_, _) => await vm.ChangeTypeSelectedAsync(target);
                menu.Items.Add(item);
            }
        }

        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>多选模式下行单击切换勾选；点勾选框本身不重复处理。</summary>
    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { IsMultiSelect: true } vm
            || e.OriginalSource is not DependencyObject source
            || e.ClickCount > 1)
        {
            return;
        }

        if (FindAncestor<CheckBox>(source) is not null)
        {
            return;
        }

        if (FindAncestor<ListBoxItem>(source)?.DataContext is CredentialItemViewModel item)
        {
            vm.ToggleSelect(item);
            e.Handled = true;
        }
    }

    private void OnRowContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: CredentialItemViewModel item }
            && ViewModel is { } viewModel)
        {
            // ContextMenu 不会自动改变 ListBox.SelectedItem；同步后编辑/删除完成时页面反馈仍对应右键行。
            viewModel.SelectedItem = item;
        }
    }

    private async void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (vm.IsMultiSelect)
        {
            if (e.Key == Key.Escape)
            {
                vm.ExitMultiSelectCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        // 与行右键菜单标注的快捷键一致：F2 编辑、Del 删除（删除仍会弹确认）。
        if (CredentialList.SelectedItem is not CredentialItemViewModel selected)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F2:
                e.Handled = true;
                await vm.EditCommand.ExecuteAsync(selected);
                break;

            case Key.Delete:
                e.Handled = true;
                await vm.DeleteCommand.ExecuteAsync(selected);
                break;
        }
    }

    private async void OnEditMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.EditCommand.ExecuteAsync(item);
        }
    }

    private async void OnDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.DeleteCommand.ExecuteAsync(item);
        }
    }

    private async void OnDuplicateMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item && ViewModel is { } viewModel)
        {
            await viewModel.DuplicateCommand.ExecuteAsync(item);
        }
    }

    /// <summary>「新建主机连接」：新连接直接引用该凭据，连接名预填为账户名。</summary>
    private void OnNewConnectionByAccountClick(object sender, RoutedEventArgs e)
        => ViewModel?.CreateConnectionFromCredential(ResolveItem(sender), useAccountAsName: true);

    // 空白处右键菜单：新建凭据 / 新建主机连接 / 刷新。
    private void OnBlankNewCredentialClick(object sender, RoutedEventArgs e)
        => ViewModel?.CreateCommand.Execute(null);

    private void OnBlankNewConnectionClick(object sender, RoutedEventArgs e)
        => ViewModel?.CreateConnectionCommand.Execute(null);

    private void OnBlankRefreshClick(object sender, RoutedEventArgs e)
        => ViewModel?.RefreshCommand.Execute(null);

    /// <summary>只复制用户名（含域）；密码与私钥不提供复制入口。</summary>
    private void OnCopyUsernameMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveItem(sender) is { } item)
        {
            ClipboardText.TryCopy(item.Username);
        }
    }

    /// <summary>从菜单项、菜单自身或 PlacementTarget 解析右键目标凭据。</summary>
    private static CredentialItemViewModel? ResolveItem(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        // 子菜单项（如「用此凭据新建主机连接」下的两项）的 Parent 是上级菜单项，一路向上找到菜单本身。
        DependencyObject? parent = item.Parent;
        while (parent is MenuItem parentItem)
        {
            parent = parentItem.Parent;
        }

        var menu = parent as ContextMenu;

        return item.DataContext as CredentialItemViewModel
            ?? menu?.DataContext as CredentialItemViewModel
            ?? (menu?.PlacementTarget as FrameworkElement)?
                .DataContext as CredentialItemViewModel;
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
