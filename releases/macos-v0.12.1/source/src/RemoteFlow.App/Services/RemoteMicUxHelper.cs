using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace RemoteFlow.App.Services;

/// <summary>
/// MacStream 与 WinStream 共享的远程麦克风重定向 UI/UX 辅助类：
/// 确保 macOS（BlackHole 2ch）与 Windows（VB-CABLE）在对话框引导、安装中进度条、
/// 旧版本超时提示与微软专业规范中文术语上 100% 一致。
/// </summary>
internal static class RemoteMicUxHelper
{
    public const string InstallDialogTitle = "安装远程虚拟音频驱动";
    public const string InstallConfirmButtonText = "立即安装";
    public const string LocalMicErrorTitle = "无法访问本地麦克风";
    public const string MicUnsupportedTitle = "无法启用麦克风重定向";
    public const string DriverInstallResultTitle = "虚拟音频驱动安装";

    public static string BuildInstallPromptMessage(bool isMac)
    {
        if (isMac)
        {
            return "远程 macOS 设备尚未安装虚拟音频驱动程序（BlackHole 2ch），暂时无法启用本地麦克风重定向。\n\n"
                 + "是否立即在远程设备上自动下载并安装该驱动程序？\n\n"
                 + "• 安装包来自官方签名发行源，安装前将执行 SHA-256 完整性校验；\n"
                 + "• 安装时将在远程画面中弹出管理员身份验证窗口，完成验证后无需重启即可自动启用麦克风；\n"
                 + "• 您也可以随时在远程 Mac 顶部菜单栏“RemoteFlow → 安装虚拟音频驱动（BlackHole 2ch）…”中安装。";
        }

        return "远程 Windows 计算机尚未安装虚拟音频驱动程序（VB-CABLE），暂时无法启用本地麦克风重定向。\n\n"
             + "是否立即在远程计算机上自动下载并安装该驱动程序？\n\n"
             + "• 安装包来自官方 WHQL 签名发行源，安装前将执行 SHA-256 完整性校验；\n"
             + "• 如远程计算机已启用后台支持服务将静默安装，否则将弹出管理员身份验证（UAC）窗口；\n"
             + "• 安装完成后将自动保留远程计算机原有的默认扬声器设置。";
    }

    public static string BuildInstallingBannerText(bool isMac) => isMac
        ? "正在为远程 macOS 设备安装虚拟音频驱动程序（BlackHole 2ch）。请在远程画面中完成管理员身份验证，安装完成后将自动启用麦克风重定向…"
        : "正在为远程 Windows 计算机安装虚拟音频驱动程序（VB-CABLE）。如弹出管理员身份验证（UAC）窗口，请在远程画面中确认以继续…";

    public static string BuildLegacyRemoteMessage(bool isMac) => isMac
        ? "远程 macOS 轻代理响应超时，可能仍在使用不支持麦克风重定向的旧版本。\n\n请先将远程 Mac 轻代理更新至 v0.2.8 或更高版本后重试。"
        : "远程 Windows 计算机响应超时，可能仍在使用不支持麦克风重定向的旧版本 RemoteFlow。\n\n请将远程计算机上的 RemoteFlow 更新至最新版本后重试。";

    /// <summary>创建高辨识度、非阻断的顶部安装进度条（不遮挡远程画面的密码/UAC 交互）。</summary>
    public static Border CreateInstallingBanner(out TextBlock textBlock)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "Ui.Mic");
        icon.SetResourceReference(Shape.FillProperty, "Brand.Default");

        var badgeText = new TextBlock
        {
            Text = "安装中",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Brand.Default");

        var badge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 10, 0),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText,
        };
        badge.SetResourceReference(Border.BorderBrushProperty, "Brand.Default");

        textBlock = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

        var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(badge, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(badge);
        row.Children.Add(textBlock);

        var banner = new Border
        {
            Padding = new Thickness(16, 10, 16, 10),
            BorderThickness = new Thickness(0, 0, 0, 2),
            Visibility = Visibility.Collapsed,
            Child = row,
        };
        banner.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        banner.SetResourceReference(Border.BorderBrushProperty, "Brand.Default");
        return banner;
    }

    public static bool IsUserCanceledMessage(string? message)
        => !string.IsNullOrWhiteSpace(message)
           && (message.Contains("已取消", StringComparison.Ordinal)
               || message.Contains("canceled", StringComparison.OrdinalIgnoreCase));

    public static bool IsRebootRequiredMessage(string? message)
        => !string.IsNullOrWhiteSpace(message)
           && (message.Contains("重新启动", StringComparison.Ordinal)
               || message.Contains("重启", StringComparison.Ordinal));
}
