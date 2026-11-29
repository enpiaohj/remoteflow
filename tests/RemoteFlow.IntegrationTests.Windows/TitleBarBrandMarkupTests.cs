using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace RemoteFlow.IntegrationTests;

/// <summary>
/// S2「标签即标题栏」外壳：窗口最顶行就是标签栏，没有左栏，内容区贴边铺满。
/// 回归：旧版“图标栏 + 标题栏”连成倒 L 形外框，内容区是嵌在里面的圆角卡片，
/// 两者明暗只差几级，左上角看起来像一条拐弯的接缝。这些测试防止外框和嵌入卡片回来。
/// </summary>
public sealed class TitleBarBrandMarkupTests
{
    [Fact]
    public void 没有左栏列_标题栏横跨整行()
    {
        var markup = ReadMainWindow();

        Assert.DoesNotContain("RailColumn", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Nav.RailItem", markup, StringComparison.Ordinal);
        var titleBar = Regex.Match(
            markup,
            "<Grid Grid\\.Row=\"0\"\\s+Background=\"\\{DynamicResource Bg\\.Sidebar\\}\"",
            RegexOptions.Singleline);
        Assert.True(titleBar.Success, "标题栏应在 Row 0 且不再限定列（没有左栏后横跨整行）。");
    }

    [Fact]
    public void 内容区贴边铺满_不是嵌入外框的圆角卡片()
    {
        var markup = ReadMainWindow();

        // 圆角卡片 + 一圈描边就是左上角接缝的来源。
        Assert.DoesNotContain("Value=\"12,12,0,0\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<Setter Property=\"BorderThickness\" Value=\"1,1,1,0\" />", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void 当前标签与内容区同底色_连成一体()
    {
        var markup = ReadMainWindow();

        var style = Regex.Match(markup, "<Style x:Key=\"WorkspaceTabHeader\".*?</Style>", RegexOptions.Singleline);
        Assert.True(style.Success, "未找到标签样式 WorkspaceTabHeader。");
        Assert.Contains("Value=\"{DynamicResource Bg.Workspace}\"", style.Value, StringComparison.Ordinal);

        // 选中态只换底色、不加品牌色描边；品牌色描边只留给键盘焦点（可访问性），不随选中出现。
        var checkedTrigger = Regex.Match(style.Value, "<Trigger Property=\"IsChecked\" Value=\"True\">.*?</Trigger>", RegexOptions.Singleline);
        Assert.True(checkedTrigger.Success, "标签样式应有选中态触发器。");
        Assert.DoesNotContain("Brand.Default", checkedTrigger.Value, StringComparison.Ordinal);
        var focusTrigger = Regex.Match(style.Value, "<Trigger Property=\"IsKeyboardFocused\" Value=\"True\">.*?</Trigger>", RegexOptions.Singleline);
        Assert.Single(Regex.Matches(style.Value, "Brand\\.Default"));
        Assert.Contains("Brand.Default", focusTrigger.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Logo菜单按钮有可读名称()
    {
        var markup = ReadMainWindow();

        var button = Regex.Match(markup, "<Button x:Name=\"LogoMenuButton\"[^>]*>", RegexOptions.Singleline);
        Assert.True(button.Success, "标题栏左上角应是 Logo 菜单按钮。");
        Assert.Contains("AutomationProperties.Name=\"RemoteFlow 菜单\"", button.Value, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnLogoMenuClick\"", button.Value, StringComparison.Ordinal);
    }

    private static string ReadMainWindow()
    {
        var relative = new[] { "src", "RemoteFlow.App", "Views", "MainWindow.xaml" };
        foreach (var root in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory }.Distinct())
        {
            for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. relative]);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }
        }

        throw new FileNotFoundException($"未找到 {Path.Combine(relative)}。");
    }
}
