using System.ComponentModel;
using System.IO;
using System.Xml.Linq;
using RemoteFlow.App.Views.Dialogs;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class OrganizationIconResourceTests
{
    [Fact]
    public void 组织图标字典包含完整分组和标签Geometry资源()
    {
        var path = FindProjectFile("src", "RemoteFlow.App", "Themes", "OrganizationIcons.xaml");
        var document = XDocument.Load(path);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var keys = document.Root!
            .Elements(presentation + "Geometry")
            .Select(element => (string?)element.Attribute(x + "Key"))
            .Where(key => key is not null)
            .Cast<string>()
            .ToArray();

        Assert.Equal(14, keys.Count(key => key.StartsWith("GroupIcon.", StringComparison.Ordinal)));
        Assert.Equal(10, keys.Count(key => key.StartsWith("TagIcon.", StringComparison.Ordinal)));
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void 应用合并组织图标且资源树按语义键绘制而非字体文件夹()
    {
        var app = File.ReadAllText(FindProjectFile("src", "RemoteFlow.App", "App.xaml"));
        Assert.Contains("Themes/OrganizationIcons.xaml", app, StringComparison.Ordinal);
        Assert.Contains("ResourceKeyToGeometryConverter", app, StringComparison.Ordinal);

        var tree = File.ReadAllText(FindProjectFile(
            "src", "RemoteFlow.App", "Views", "Pages", "ConnectionResourceTree.xaml"));
        // 分组图标由 GroupFolderIcon 按语义资源键（GroupIcon.*）绘制双色文件夹，不用字体字符。
        Assert.Contains("IconKey=\"{Binding IconResourceKey}\"", tree, StringComparison.Ordinal);
        Assert.Contains("views:GroupFolderIcon", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{StaticResource Icon.Folder}\"", tree, StringComparison.Ordinal);
    }

    [Fact]
    public void 分组和标签编辑入口包含图标选择器()
    {
        var group = File.ReadAllText(FindProjectFile(
            "src", "RemoteFlow.App", "Views", "Dialogs", "GroupEditorDialog.xaml"));
        var tag = File.ReadAllText(FindProjectFile(
            "src", "RemoteFlow.App", "Views", "Dialogs", "TagEditorDialog.xaml"));

        Assert.Contains("IconOptions", group, StringComparison.Ordinal);
        Assert.Contains("IconOptions", tag, StringComparison.Ordinal);
        // 分组图标选择器用与资源树相同的双色文件夹预览；标签仍按语义键取几何。
        Assert.Contains("views:GroupFolderIcon", group, StringComparison.Ordinal);
        Assert.Contains("IconKey=\"{Binding Key}\"", group, StringComparison.Ordinal);
        Assert.Contains("KeyToGeometry", tag, StringComparison.Ordinal);
    }

    [Fact]
    public void 图标编辑器在选择变化时通知实时预览()
    {
        Assert.True(typeof(INotifyPropertyChanged).IsAssignableFrom(typeof(GroupEditorDialog)));
        Assert.True(typeof(INotifyPropertyChanged).IsAssignableFrom(typeof(TagEditorDialog)));
    }

    [Fact]
    public void 页面列表包含全部页面入口且再点当前页也会导航()
    {
        var mainWindow = File.ReadAllText(FindProjectFile(
            "src", "RemoteFlow.App", "Views", "MainWindow.xaml"));
        var code = File.ReadAllText(FindProjectFile(
            "src", "RemoteFlow.App", "Views", "MainWindow.xaml.cs"));

        // 页面入口在页面标签的下拉列表里：首页 / 连接工作台 / 虚拟化 / 凭据 / 反向隧道 / 设置；
        // Logo 菜单只留使用指南、版本与检查更新。合起来仍覆盖全部页面，一个不少。
        // 「关于」（含软件更新）已并入 设置 → 关于，不单独占一个入口。
        string[] MenuPages(string key)
        {
            var menu = System.Text.RegularExpressions.Regex.Match(
                mainWindow, $"<ContextMenu x:Key=\"{key}\".*?</ContextMenu>",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(menu.Success, $"未找到菜单 {key}。");
            return System.Text.RegularExpressions.Regex.Matches(
                    menu.Value, "Tag=\"\\{x:Static vm:NavigationPage\\.(\\w+)\\}\" Click=\"OnLogoMenuNavigate\"")
                .Select(m => m.Groups[1].Value).ToArray();
        }

        Assert.Equal(["Home", "Connections", "Vmware", "Credentials", "Tunnels", "Settings"], MenuPages("PageMenu"));
        Assert.Equal(["Help"], MenuPages("LogoMenu"));

        // 页面标签与它的小箭头都能打开页面列表。
        Assert.Contains("Click=\"OnPageMenuArrowClick\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("PreviewMouseLeftButtonUp=\"OnPageTabPreviewMouseUp\"", mainWindow, StringComparison.Ordinal);

        // 已在当前页时再点也必须导航（从会话标签回到页面并刷新）：处理函数不能先判断是否已选中。
        var handler = System.Text.RegularExpressions.Regex.Match(
            code, "private void OnLogoMenuNavigate\\(.*?\\n    \\}",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(handler.Success, "未找到 OnLogoMenuNavigate。");
        Assert.Contains("_viewModel.NavigateTo(page);", handler.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("IsChecked", handler.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void 会话标签与测试连接对话框使用设备图标而非协议字形()
    {
        var model = new TestConnectionDialogModel(new RemoteFlow.Core.Models.ConnectionProfile
        {
            Name = "dc",
            Host = "dc.example.com",
            Port = 3389,
            Protocol = RemoteFlow.Core.Models.ProtocolType.Rdp,
            DeviceType = RemoteFlow.Core.Models.DeviceType.DomainController,
        });
        var expected = RemoteFlow.Presentation.ViewModels.DeviceTypeCatalog.Resolve(
            RemoteFlow.Core.Models.DeviceType.DomainController)!;
        Assert.Equal(expected.IconResourceKey, model.DeviceIconKey);

        foreach (var file in new[]
                 {
                     FindProjectFile("src", "RemoteFlow.App", "Views", "MainWindow.xaml"),
                     FindProjectFile("src", "RemoteFlow.App", "Views", "Sessions", "SessionTabSelector.xaml"),
                     FindProjectFile("src", "RemoteFlow.App", "Views", "Dialogs", "TestConnectionDialog.xaml"),
                 })
        {
            Assert.Contains("DeviceIconKey", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    private static string FindProjectFile(params string[] segments)
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory }.Distinct())
        {
            for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. segments]);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"未找到 {Path.Combine(segments)}。");
    }
}
