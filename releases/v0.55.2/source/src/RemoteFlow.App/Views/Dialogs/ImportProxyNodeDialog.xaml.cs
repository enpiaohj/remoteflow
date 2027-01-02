using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteFlow.App.Services;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>导入标准 hysteria2:// 分享链接的对话框（自动识别剪贴板 + 实时安全校验预览）。</summary>
public partial class ImportProxyNodeDialog : Window
{
    private ImportProxyNodeDialog()
    {
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        Loaded += (_, _) =>
        {
            TryPrefillFromClipboard();
            UriInput.Focus();
            UriInput.SelectAll();
        };
    }

    public ImportProxyNodeResult? Result { get; private set; }

    public static ImportProxyNodeResult? Prompt(Window? owner)
    {
        var dialog = new ImportProxyNodeDialog
        {
            Owner = owner,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
        };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private void TryPrefillFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText().Trim();
            if (text.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
            {
                UriInput.Text = text;
                AutoPasteHint.Visibility = Visibility.Visible;
            }
        }
        catch { /* 剪贴板暂不可用时静默忽略 */ }
    }

    private void OnUriTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = UriInput.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            PreviewCard.Visibility = Visibility.Collapsed;
            ErrorText.Visibility = Visibility.Collapsed;
            ImportButton.IsEnabled = false;
            return;
        }

        if (Hysteria2Uri.TryParse(text, out var node, out _, out var error) && node is not null)
        {
            PreviewTitle.Text = $"{node.Name}（{node.ServerHost}:{node.ServerPort} UDP）";
            var parts = new List<string>
            {
                string.IsNullOrEmpty(node.TlsFingerprintSha256)
                    ? "系统 CA 校验"
                    : $"TLS 指纹已固定（{node.TlsFingerprintSha256[..Math.Min(16, node.TlsFingerprintSha256.Length)]}…）",
                node.UpMbps > 0 && node.DownMbps > 0 ? $"Brutal {node.UpMbps}/{node.DownMbps} Mbps" : "BBR 自适应",
            };
            if (node.UseSalamanderObfs) parts.Add("Salamander 混淆");
            PreviewMeta.Text = string.Join(" · ", parts);

            PreviewCard.Visibility = Visibility.Visible;
            ErrorText.Visibility = Visibility.Collapsed;
            ImportButton.IsEnabled = true;
        }
        else
        {
            PreviewCard.Visibility = Visibility.Collapsed;
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            ImportButton.IsEnabled = false;
        }
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var text = UriInput.Text.Trim();
        if (!Hysteria2Uri.TryParse(text, out _, out _, out var error))
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        Result = new ImportProxyNodeResult(text, StartAfterImportBox.IsChecked == true);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
