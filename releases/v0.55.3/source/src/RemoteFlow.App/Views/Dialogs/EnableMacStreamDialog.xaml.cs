using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteFlow.App.Services;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>
/// 「启用高速画面」统一配置向导：将原本分散的部署代理、接入同步令牌与启用对等直连 (P2P) 收敛为单一入口。
/// </summary>
public partial class EnableMacStreamDialog : Window
{
    private readonly MacStreamSetupPrompt _prompt;

    public sealed record SshOption(
        Guid Id,
        string Name,
        string Host,
        string? JumpHostDisplay = null,
        bool IsLikelyMac = false)
    {
        public static SshOption None { get; } = new(
            MacStreamOptions.UnlinkedSshId,
            "无",
            string.Empty);

        public bool IsNone => Id == MacStreamOptions.UnlinkedSshId;

        public string Display => IsNone || string.IsNullOrWhiteSpace(Host) ? Name : $"{Name} ({Host})";

        public override string ToString() => Display;
    }

    private EnableMacStreamDialog(MacStreamSetupPrompt prompt)
    {
        _prompt = prompt;
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);

        SubtitleText.Text = $"{prompt.ConnectionName} · {prompt.Host}";
        PortInput.Text = (prompt.DefaultPort is >= 1024 and <= 65535 ? prompt.DefaultPort : 15900).ToString();

        var options = new List<SshOption> { SshOption.None };
        options.AddRange(prompt.SshCandidates.Select(c =>
            new SshOption(c.Id, c.Name, c.Host, c.JumpHostDisplay, c.IsLikelyMac)));
        SshCombo.ItemsSource = options;

        var pre = !prompt.IsSshExplicitlyUnlinked && prompt.PreselectedSshId is { } pid
            ? options.FirstOrDefault(o => !o.IsNone && o.Id == pid)
            : null;
        if (pre is not null)
        {
            // 部署前已经关联了有效 Mac SSH（及可选跳转主机）：直接沿用并展示摘要，避免重复选择。
            SshCombo.SelectedItem = pre;
            ShowPreconfiguredSshSummary(pre, prompt.EffectiveJumpHostDisplay ?? pre.JumpHostDisplay);
        }
        else if (!prompt.IsSshExplicitlyUnlinked
                 && options.FirstOrDefault(o => !o.IsNone && o.IsLikelyMac) is { } likelyMac)
        {
            SshCombo.SelectedItem = likelyMac;
            ShowSshPicker();
        }
        else
        {
            // 未关联或显式选择「无」，且无可明确识别的 Mac SSH 时，默认停在「无（脱机安装脚本）」，绝不误选无关主机。
            SshCombo.SelectedItem = SshOption.None;
            ShowSshPicker();
        }

        if (!prompt.IsCloudSignedIn)
        {
            CloudHintText.Text = "当前未登录云账号，请先在设置中登录后再启用对等直连 (P2P)。";
            CloudHintText.SetResourceReference(TextBlock.ForegroundProperty, "Status.Warning");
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
                && fe is not PasswordBox)
            {
                DragMove();
            }
        };

        Loaded += (_, _) =>
        {
            if (SshCombo.SelectedItem is SshOption { IsNone: false }
                && P2pRadio.IsChecked == true
                && prompt.IsCloudSignedIn)
            {
                CloudPasswordInput.Focus();
            }
            else
            {
                ConfirmButton.Focus();
            }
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

    private void ShowPreconfiguredSshSummary(SshOption selected, string? jumpDisplay)
    {
        PreconfiguredSshText.Text = $"已关联：{selected.Display}";
        if (!string.IsNullOrWhiteSpace(jumpDisplay))
        {
            PreconfiguredJumpText.Text = $"跳转主机：{jumpDisplay}";
            PreconfiguredJumpText.Visibility = Visibility.Visible;
        }
        else
        {
            PreconfiguredJumpText.Visibility = Visibility.Collapsed;
        }
        PreconfiguredSshCard.Visibility = Visibility.Visible;
        SshPickerPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowSshPicker()
    {
        PreconfiguredSshCard.Visibility = Visibility.Collapsed;
        SshPickerPanel.Visibility = Visibility.Visible;
        UpdateSelectedJumpHint();
    }

    private void OnChangeSshClick(object sender, RoutedEventArgs e)
    {
        ShowSshPicker();
        SshCombo.Focus();
    }

    private void OnSshSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyModeUi();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyModeUi();
    }

    private void UpdateSelectedJumpHint()
    {
        if (SshCombo.SelectedItem is SshOption { IsNone: false } selected)
        {
            var jump = selected.JumpHostDisplay ?? _prompt.EffectiveJumpHostDisplay;
            if (!string.IsNullOrWhiteSpace(jump))
            {
                SelectedJumpHintText.Text = $"跳转主机：{jump}";
                SelectedJumpHintText.Visibility = Visibility.Visible;
                return;
            }
        }
        SelectedJumpHintText.Visibility = Visibility.Collapsed;
    }

    private void ApplyModeUi()
    {
        var isOffline = SshCombo.SelectedItem is not SshOption selected || selected.IsNone;
        OfflineScriptPanel.Visibility = isOffline ? Visibility.Visible : Visibility.Collapsed;
        ModeSectionPanel.Visibility = isOffline ? Visibility.Collapsed : Visibility.Visible;
        ConfirmButton.Content = isOffline ? "导出脱机脚本" : "启用";
        ConfirmButton.IsEnabled = true;

        if (!isOffline)
        {
            var isP2p = P2pRadio.IsChecked == true;
            CloudPasswordPanel.Visibility = isP2p ? Visibility.Visible : Visibility.Collapsed;
            ForceDeployCheck.IsEnabled = !isP2p;
            if (isP2p)
            {
                ForceDeployCheck.IsChecked = true;
            }
        }

        UpdateSelectedJumpHint();
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (SshCombo.SelectedItem is not SshOption selected)
        {
            ShowError("请选择 SSH 管理连接，或选择“无”以导出脱机安装脚本。");
            return;
        }

        if (!int.TryParse(PortInput.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            ShowError("代理端口必须介于 1024 到 65535 之间。");
            PortInput.Focus();
            return;
        }

        if (selected.IsNone)
        {
            Result = new MacStreamSetupResult(
                MacStreamOptions.UnlinkedSshId,
                port,
                IncludeP2p: false,
                ForceDeployOrUpdate: false,
                CloudPassword: null);
            CloudPasswordInput.Clear();
            DialogResult = true;
            Close();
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
