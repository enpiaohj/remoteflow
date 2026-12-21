using System.Globalization;
using System.Windows;
using System.Windows.Input;
using RemoteFlow.App.Services;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>部署并启动网络加速的单一确认对话框，支持在确认的同时修改服务器 UDP 端口。</summary>
public partial class AccelerationDeployDialog : Window
{
    private AccelerationDeployDialog(string title, string message, int defaultPort, string confirmText)
    {
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);

        TitleText.Text = title;
        MessageText.Text = message;
        PortInput.Text = Math.Clamp(defaultPort, 1, 65535).ToString(CultureInfo.InvariantCulture);
        ConfirmButton.Content = confirmText;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        Loaded += (_, _) =>
        {
            PortInput.Focus();
            PortInput.SelectAll();
        };
    }

    public int? SelectedPort { get; private set; }

    public static int? Confirm(Window? owner, string title, string message, int defaultPort, string confirmText)
    {
        var dialog = new AccelerationDeployDialog(title, message, defaultPort, confirmText)
        {
            Owner = owner,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
        };
        return dialog.ShowDialog() == true ? dialog.SelectedPort : null;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            ErrorText.Text = "请输入 1–65535 之间的 UDP 端口号。";
            ErrorText.Visibility = Visibility.Visible;
            PortInput.Focus();
            PortInput.SelectAll();
            return;
        }

        SelectedPort = port;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
