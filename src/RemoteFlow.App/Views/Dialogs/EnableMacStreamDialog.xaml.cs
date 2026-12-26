using System.Windows;
using System.Windows.Input;
using RemoteFlow.App.Services;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>
/// 「启用高速画面」统一配置向导：将原本分散的部署代理、接入同步令牌与启用对等直连 (P2P) 收敛为单一入口。
/// </summary>
public partial class EnableMacStreamDialog : Window
{
    private readonly MacStreamSetupPrompt _prompt;

    private sealed record SshOption(Guid Id, string Name, string Host)
    {
        public string Display => string.IsNullOrWhiteSpace(Host) ? Name : $"{Name} ({Host})";
    }

    private EnableMacStreamDialog(MacStreamSetupPrompt prompt)
    {
        _prompt = prompt;
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);

        SubtitleText.Text = $"{prompt.ConnectionName} · {prompt.Host}";
        PortInput.Text = (prompt.DefaultPort is >= 1024 and <= 65535 ? prompt.DefaultPort : 15900).ToString();

        var options = prompt.SshCandidates.Select(c => new SshOption(c.Id, c.Name, c.Host)).ToList();
        SshCombo.ItemsSource = options;
        if (options.Count > 0)
        {
            var pre = prompt.PreselectedSshId is { } pid
                ? options.FirstOrDefault(o => o.Id == pid)
                : null;
            SshCombo.SelectedItem = pre ?? options[0];
        }
        else
        {
            ShowError("尚未配置 SSH 连接。请先新建指向此 Mac 的 SSH 连接。");
            ConfirmButton.IsEnabled = false;
        }

        if (!prompt.IsCloudSignedIn)
        {
            CloudHintText.Text = "当前未登录云账号，请先在设置中登录后再启用对等直连 (P2P)。";
            CloudHintText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Status.Warning");
        }

        if (prompt.DefaultIncludeP2p && prompt.IsCloudSignedIn)
            P2pRadio.IsChecked = true;
        else
            LanOnlyRadio.IsChecked = true;

        ApplyModeUi();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is FrameworkElement fe
                && fe is not System.Windows.Controls.Primitives.TextBoxBase
                && fe is not System.Windows.Controls.PasswordBox)
            {
                DragMove();
            }
        };

        Loaded += (_, _) =>
        {
            if (P2pRadio.IsChecked == true && prompt.IsCloudSignedIn)
                CloudPasswordInput.Focus();
            else
                ConfirmButton.Focus();
        };
    }

    public MacStreamSetupResult? Result { get; private set; }

    public static MacStreamSetupResult? Prompt(Window? owner, MacStreamSetupPrompt prompt)
    {
        var dialog = new EnableMacStreamDialog(prompt)
        {
            Owner = owner,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
        };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyModeUi();
    }

    private void ApplyModeUi()
    {
        var isP2p = P2pRadio.IsChecked == true;
        CloudPasswordPanel.Visibility = isP2p ? Visibility.Visible : Visibility.Collapsed;
        ForceDeployCheck.IsEnabled = !isP2p;
        if (isP2p)
        {
            ForceDeployCheck.IsChecked = true;
        }
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (SshCombo.SelectedItem is not SshOption selected)
        {
            ShowError("请选择用于管理此 Mac 的 SSH 连接。");
            return;
        }

        if (!int.TryParse(PortInput.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            ShowError("代理端口必须介于 1024 到 65535 之间。");
            PortInput.Focus();
            return;
        }

        var includeP2p = P2pRadio.IsChecked == true;
        string? cloudPassword = null;
        if (includeP2p)
        {
            if (!_prompt.IsCloudSignedIn)
            {
                ShowError("请先登录云账号，或切换为“局域网或 SSH 隧道”。");
                return;
            }
            cloudPassword = CloudPasswordInput.Password;
            if (string.IsNullOrEmpty(cloudPassword))
            {
                ShowError("请输入云账号密码以签发对等直连 (P2P) 令牌。");
                CloudPasswordInput.Focus();
                return;
            }
        }

        Result = new MacStreamSetupResult(
            selected.Id,
            port,
            includeP2p,
            ForceDeployOrUpdate: includeP2p || ForceDeployCheck.IsChecked == true,
            cloudPassword);
        CloudPasswordInput.Clear();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CloudPasswordInput.Clear();
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
