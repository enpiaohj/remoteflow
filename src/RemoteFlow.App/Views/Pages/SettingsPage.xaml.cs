using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Pages;

/// <summary>
/// 「设置」页面。只负责应用级默认配置，不承担高频连接操作。
/// </summary>
public partial class SettingsPage : UserControl
{
    private bool _cloudInitialized;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    // 首次显示时拉取一次已恢复的云会话状态，让面板反映后台 AutoRunner 的登录结果。
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_cloudInitialized)
        {
            return;
        }

        _cloudInitialized = true;
        if (DataContext is SettingsPageViewModel vm)
        {
            await vm.Cloud.InitializeAsync();
        }
    }

    private CloudSyncViewModel? Cloud => (DataContext as SettingsPageViewModel)?.Cloud;

    // PasswordBox.Password 不支持绑定；这里把各口令框单向推给 ViewModel。
    private void CloudPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (Cloud is { } cloud && sender is PasswordBox box)
        {
            cloud.Password = box.Password;
        }
    }

    private void CloudPasswordConfirmBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (Cloud is { } cloud && sender is PasswordBox box)
        {
            cloud.PasswordConfirm = box.Password;
        }
    }

    private void CloudUnlockPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (Cloud is { } cloud && sender is PasswordBox box)
        {
            cloud.UnlockPassword = box.Password;
        }
    }

    // 云同步登录表单回车提交：在邮箱框按回车时若密码为空则跳到密码框，否则直接触发登录。
    private void CloudSignInInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Cloud is not { } cloud)
        {
            return;
        }

        e.Handled = true;
        cloud.Password = CloudPasswordBox.Password;

        if (ReferenceEquals(sender, CloudEmailBox) && string.IsNullOrEmpty(CloudPasswordBox.Password))
        {
            CloudPasswordBox.Focus();
            return;
        }

        if (!cloud.IsBusy && cloud.ConnectCommand.CanExecute(null))
        {
            cloud.ConnectCommand.Execute(null);
        }
    }

    private void CloudUnlockPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Cloud is not { } cloud)
        {
            return;
        }

        e.Handled = true;
        cloud.UnlockPassword = CloudUnlockPasswordBox.Password;
        if (!cloud.IsBusy && cloud.UnlockCommand.CanExecute(null))
        {
            cloud.UnlockCommand.Execute(null);
        }
    }

    private void CloudRecoveryKeyBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Cloud is not { } cloud)
        {
            return;
        }

        e.Handled = true;
        if (!cloud.IsBusy && cloud.RestoreWithRecoveryKeyCommand.CanExecute(null))
        {
            cloud.RestoreWithRecoveryKeyCommand.Execute(null);
        }
    }

    // 服务地址默认只读；左键三击进入可编辑（无界面提示，属刻意隐藏的高级操作）。
    private void CloudServerUrlBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 3 && Cloud is { } cloud && sender is TextBox box)
        {
            cloud.UnlockServerUrlField();
            box.IsReadOnly = false;
            box.Focus();
            box.SelectAll();
            e.Handled = true;
        }
    }
}
