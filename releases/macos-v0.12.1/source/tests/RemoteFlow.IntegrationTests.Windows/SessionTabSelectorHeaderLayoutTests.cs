using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RemoteFlow.App.Views.Sessions;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>
/// 收起态头部的真实布局测量。
/// <para>
/// 头部宽度上限 380（ToggleButton MaxWidth），加入会话数角标与关闭按钮后余量很小；
/// 而 <c>Button.Icon</c> 样式自带 <c>MinWidth=36</c> —— 只写 Width=24 会被样式最小值覆盖。
/// 这类「样式最小值盖过局部设定」的问题静态断言看不出来，必须真实测量。
/// </para>
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class SessionTabSelectorHeaderLayoutTests
{
    /// <summary>头部内容区宽度：MaxWidth 380 − 模板 Padding 左右各 10 − 边框 1×2。</summary>
    private const double ContentWidth = 358;

    /// <summary>
    /// 最坏排布下的宽度上限：长标题 + 两位数角标 + × 同时出现。
    /// 头部超 380 会把最右的下拉箭头挤出可视区，因此必须真实测量。
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("5")]
    [InlineData("12")]
    [InlineData("99+")]
    public void 头部不超出宽度上限(string? count)
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (selector, _, close, badge) = BuildSelector();

                // 让 × 与角标都出现，测量「最坏排布」而不是默认的收起态。
                close.Visibility = Visibility.Visible;
                badge.IsHitTestVisible = false;
                // 路径标记也算进最坏排布。
                ((FrameworkElement)selector.FindName("HeaderRouteBadge")).Visibility = Visibility.Visible;

                if (count is not null)
                {
                    ((TextBlock)selector.FindName("HeaderCountText")).Text = count;
                    badge.Visibility = Visibility.Visible;
                }

                // 长标题逼出宽度上限，才是真正的溢出场景。
                ((TextBlock)selector.FindName("HeaderTitle")).Text = "上海-生产-数据库-主节点-01-灾备-华东区域-一号机房-归档历史库-只读副本";
                Relayout(selector);

                // 关闭按钮必须是 24，而不是 Button.Icon 的 MinWidth=36。
                Assert.Equal(24d, close.ActualWidth);
                Assert.Equal(24d, close.ActualHeight);

                // 用无限宽度测量读真实需求宽度（ActualWidth 会被外层拉伸填满）。
                selector.Measure(new Size(double.PositiveInfinity, 36));
                var desired = selector.DesiredSize.Width;
                Assert.True(
                    desired <= 380 + 0.5,
                    $"角标为“{count ?? "无"}”时头部需求宽度 {desired} 超出 380 上限");
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    /// <summary>
    /// 角标必须排在图标右侧、完全不重叠：压在框形图标右上角会切断协议图标的框线
    /// （实测压掉 37%~55% 笔迹），协议因此难以辨认。
    /// </summary>
    [Fact]
    public void 角标排在图标右侧且不重叠()
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (selector, toggle, _, badge) = BuildSelector();
                badge.Visibility = Visibility.Visible;
                ((TextBlock)selector.FindName("HeaderCountText")).Text = "99+";
                Relayout(selector);

                var panel = FindHeaderPanel(toggle);
                var icon = (System.Windows.Shapes.Path)selector.FindName("HeaderIcon");

                Rect Bounds(FrameworkElement e) =>
                    e.TransformToAncestor(panel).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

                var iconRect = Bounds(icon);
                var badgeRect = Bounds(badge);
                var overlap = Rect.Intersect(iconRect, badgeRect);

                Assert.True(overlap.IsEmpty, $"角标与图标重叠 {overlap.Width:F1}×{overlap.Height:F1}");
                Assert.True(
                    badgeRect.X >= iconRect.Right,
                    $"角标左缘 {badgeRect.X:F1} 应不早于图标右缘 {iconRect.Right:F1}");

                // 高度 16 是 10px 字号的排版下限，再矮会在非整数 DPI 缩放下裁切文字。
                Assert.Equal(16d, badge.ActualHeight);
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    /// <summary>只有一个标签（折叠态）时，常见长度的会话名要能完整显示、不被省略号截断。</summary>
    [Theory]
    [InlineData("20-11-TAO-DC-01-2016")]
    [InlineData("上海-生产-数据库-主节点-01")]
    [InlineData("CA服务器")]
    public void 常见会话名完整显示不被省略(string title)
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (selector, _, close, _) = BuildSelector();
                close.Visibility = Visibility.Visible;
                var header = (TextBlock)selector.FindName("HeaderTitle");
                header.Text = title;
                Relayout(selector);

                // 不受宽度限制时文字本身需要多宽；实际布局宽度必须不小于它，否则就被截断了。
                header.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var natural = header.DesiredSize.Width - header.Margin.Left - header.Margin.Right; // DesiredSize 含外边距，ActualWidth 不含
                Assert.True(
                    header.ActualWidth + 0.5 >= natural,
                    $"会话名“{title}”被截断：实际宽度 {header.ActualWidth}，完整需要 {natural}");
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    /// <summary>
    /// 标题栏空间不足、头部被压窄时：标题必须省略而不是被裁成半个字，
    /// 关闭按钮与下拉箭头仍完整留在可视区内（此前横向 StackPanel 会把它们挤出去）。
    /// </summary>
    [Theory]
    [InlineData(200)]
    [InlineData(160)]
    public void 头部被压窄时标题省略且箭头完整可见(double width)
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (selector, toggle, close, _) = BuildSelector();
                close.Visibility = Visibility.Visible;
                var header = (TextBlock)selector.FindName("HeaderTitle");
                header.Text = "上海-生产-数据库-主节点-01-灾备";
                selector.Measure(new Size(width, 36));
                selector.Arrange(new Rect(0, 0, width, 36));
                selector.UpdateLayout();

                header.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var natural = header.DesiredSize.Width - header.Margin.Left - header.Margin.Right;
                Assert.True(header.ActualWidth + 0.5 < natural, $"宽度 {width} 时标题应收缩省略，实际 {header.ActualWidth}，完整 {natural}");

                var arrow = (Button)selector.FindName("SelectorArrow");
                var arrowRect = arrow.TransformToAncestor(toggle).TransformBounds(new Rect(0, 0, arrow.ActualWidth, arrow.ActualHeight));
                var closeRect = close.TransformToAncestor(toggle).TransformBounds(new Rect(0, 0, close.ActualWidth, close.ActualHeight));
                Assert.True(arrowRect.Right <= toggle.ActualWidth + 0.5, $"下拉箭头右缘 {arrowRect.Right:F1} 超出头部 {toggle.ActualWidth:F1}");
                Assert.True(closeRect.Right <= arrowRect.Left + 0.5, "关闭按钮应完整排在箭头左侧");
                Assert.Equal(24d, arrow.ActualWidth);
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    [Fact]
    public void 关闭按钮排在箭头之前()
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (selector, toggle, close, _) = BuildSelector();
                close.Visibility = Visibility.Visible;
                Relayout(selector);

                // 头部子元素顺序（箭头为独立按钮，点击只展开选择列表）：
                // 图标盒 → 标题 → 状态点 → 关闭按钮 → 下拉箭头。
                // 箭头排在最后，因此它的位置不随 × 的出现与消失而改变。
                var panel = FindHeaderPanel(toggle);
                var children = panel.Children.OfType<FrameworkElement>().ToList();

                var closeIndex = children.IndexOf(close);
                Assert.True(closeIndex >= 0, "关闭按钮不在头部面板内");

                var last = children[^1];
                Assert.Same(selector.FindName("SelectorArrow"), Assert.IsType<Button>(last));
                Assert.True(
                    ReferenceEquals(last, children[^1]) && closeIndex < children.Count - 1,
                    "关闭按钮应排在下拉箭头之前，使箭头位置恒定。");
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    [Fact]
    public void 角标与关闭按钮默认隐藏且角标不吃点击()
    {
        UiTestHost.RunOnSta(() =>
        {
            UiTestHost.LoadAppResources();
            try
            {
                var (_, _, close, badge) = BuildSelector();

                // 没有会话时不显示角标；工作台头部没有可关闭项，× 也不显示。
                Assert.Equal(Visibility.Collapsed, badge.Visibility);
                Assert.Equal(Visibility.Collapsed, close.Visibility);

                // 角标叠在图标上，不能吃掉点击（否则点图标区域不会展开列表）。
                Assert.False(badge.IsHitTestVisible);
            }
            finally
            {
                UiTestHost.RestoreAppResources();
            }
        });
    }

    /// <summary>构造选择器并完成一次离屏布局。</summary>
    private static (SessionTabSelector Selector, ToggleButton Toggle, Button Close, Border Badge) BuildSelector()
    {
        var selector = new SessionTabSelector();
        Relayout(selector);

        return (
            selector,
            (ToggleButton)selector.FindName("SelectorToggle"),
            (Button)selector.FindName("HeaderClose"),
            (Border)selector.FindName("HeaderCountBadge"));
    }

    private static void Relayout(FrameworkElement element)
    {
        element.Measure(new Size(400, 36));
        element.Arrange(new Rect(0, 0, 400, 36));
        element.UpdateLayout();
    }

    /// <summary>头部内容面板（ToggleButton 模板内的 ContentPresenter 之子，兼容外层分隔线/指示条 Grid 包装）。</summary>
    private static Panel FindHeaderPanel(ToggleButton toggle)
    {
        var root = (Border)toggle.Template.FindName("Root", toggle)!;
        var presenter = FindDescendant<ContentPresenter>(root)
            ?? throw new InvalidOperationException("未在 SessionTabSelector 模板中找到 ContentPresenter");
        return (Panel)presenter.Content;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
