using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace RemoteFlow.App.Views;

/// <summary>
/// 筛选胶囊（<c>Filter.Pill.ComboBox</c>）里的「×」：点一下把这一个筛选恢复为首项「全部」，
/// 其余筛选不动。选中项通过 SelectedItem 双向绑定回写视图模型，不需要额外的命令。
/// </summary>
public static class FilterPillAssist
{
    /// <summary>为 false 时胶囊不显示「×」（如排序胶囊：排序不是筛选）。</summary>
    public static readonly DependencyProperty ShowClearProperty = DependencyProperty.RegisterAttached(
        "ShowClear", typeof(bool), typeof(FilterPillAssist), new PropertyMetadata(true));

    public static bool GetShowClear(DependencyObject obj) => (bool)obj.GetValue(ShowClearProperty);

    public static void SetShowClear(DependencyObject obj, bool value) => obj.SetValue(ShowClearProperty, value);

    /// <summary>挂在模板里的「×」按钮上：点击时把所在胶囊恢复为首项。</summary>
    public static readonly DependencyProperty IsClearButtonProperty = DependencyProperty.RegisterAttached(
        "IsClearButton", typeof(bool), typeof(FilterPillAssist), new PropertyMetadata(false, OnIsClearButtonChanged));

    public static bool GetIsClearButton(DependencyObject obj) => (bool)obj.GetValue(IsClearButtonProperty);

    public static void SetIsClearButton(DependencyObject obj, bool value) => obj.SetValue(IsClearButtonProperty, value);

    private static void OnIsClearButtonChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button)
        {
            return;
        }

        button.Click -= OnClearClick;
        if (e.NewValue is true)
        {
            button.Click += OnClearClick;
        }
    }

    private static void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { TemplatedParent: ComboBox { Items.Count: > 0 } combo })
        {
            combo.SelectedIndex = 0;
            e.Handled = true;
        }
    }
}
