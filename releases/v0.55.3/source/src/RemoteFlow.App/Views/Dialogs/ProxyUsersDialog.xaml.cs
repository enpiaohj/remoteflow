using System.Windows;
using System.Windows.Input;
using RemoteFlow.App.Services;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>远程代理多用户管理对话框（只做视图装配与事件桥接，逻辑在 ProxyUsersDialogViewModel）。</summary>
public partial class ProxyUsersDialog : Window
{
    private readonly ProxyUsersDialogViewModel _viewModel;

    private ProxyUsersDialog(ProxyUsersDialogViewModel viewModel)
    {
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);
        _viewModel = viewModel;
        DataContext = viewModel;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        Loaded += async (_, _) => await _viewModel.LoadAsync();
        Closed += (_, _) => _viewModel.Dispose();
    }

    public static void Show(Window? owner, ProxyUsersDialogViewModel viewModel)
    {
        var dialog = new ProxyUsersDialog(viewModel)
        {
            Owner = owner,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
        };
        dialog.ShowDialog();
    }

    private void OnNewUserKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.CanAddUser)
        {
            e.Handled = true;
            _ = _viewModel.AddUserCommand.ExecuteAsync(null);
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        Close();
        _viewModel.OpenSettingsCommand.Execute(null);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
