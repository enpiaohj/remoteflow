using System.Windows;

namespace RemoteFlow.App.Views;

/// <summary>
/// 浏览器式工作区标签头（<c>WorkspaceTabHeader</c>）的视觉状态附加属性：
/// 控制非激活标签间的智能竖向分隔线、固定页面与远端会话区的结构分区线。
/// </summary>
public static class TabHeaderAssist
{
    public static readonly DependencyProperty ShowRightDividerProperty = DependencyProperty.RegisterAttached(
        "ShowRightDivider",
        typeof(bool),
        typeof(TabHeaderAssist),
        new FrameworkPropertyMetadata(false));

    public static bool GetShowRightDivider(DependencyObject obj) => (bool)obj.GetValue(ShowRightDividerProperty);
    public static void SetShowRightDivider(DependencyObject obj, bool value) => obj.SetValue(ShowRightDividerProperty, value);

    public static readonly DependencyProperty ShowZoneDividerProperty = DependencyProperty.RegisterAttached(
        "ShowZoneDivider",
        typeof(bool),
        typeof(TabHeaderAssist),
        new FrameworkPropertyMetadata(false));

    public static bool GetShowZoneDivider(DependencyObject obj) => (bool)obj.GetValue(ShowZoneDividerProperty);
    public static void SetShowZoneDivider(DependencyObject obj, bool value) => obj.SetValue(ShowZoneDividerProperty, value);

    public static readonly DependencyProperty ZoneDividerOpacityProperty = DependencyProperty.RegisterAttached(
        "ZoneDividerOpacity",
        typeof(double),
        typeof(TabHeaderAssist),
        new FrameworkPropertyMetadata(0.85));

    public static double GetZoneDividerOpacity(DependencyObject obj) => (double)obj.GetValue(ZoneDividerOpacityProperty);
    public static void SetZoneDividerOpacity(DependencyObject obj, double value) => obj.SetValue(ZoneDividerOpacityProperty, value);
}
