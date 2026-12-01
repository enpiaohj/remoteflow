using System.Windows;
using System.Windows.Controls;

namespace RemoteFlow.App.Views.Sessions;

/// <summary>PowerShell 会话上方的说明条：WinRM 不支持需要交互终端的程序。</summary>
public partial class PowerShellHintBar : UserControl
{
    public PowerShellHintBar() => InitializeComponent();

    /// <summary>用户选择了「不再显示此消息」。</summary>
    public event EventHandler? Dismissed;

    private void OnDismissClick(object sender, RoutedEventArgs e) => Dismissed?.Invoke(this, EventArgs.Empty);
}
