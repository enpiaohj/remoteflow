using RemoteFlow.Core.Models;
using RemoteFlow.Presentation.ViewModels;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class CommandPaletteViewModelTests
{
    private static readonly ConnectionProfile Web01 = new() { Name = "web-01", Host = "web-01.example.com", Protocol = ProtocolType.Ssh, LastConnectedAt = DateTimeOffset.Now.AddMinutes(-5) };
    private static readonly ConnectionProfile Db = new() { Name = "db-primary", Host = "db-primary.example.com", Protocol = ProtocolType.Ssh };
    private static readonly ConnectionProfile Dc = new() { Name = "dc-01", Host = "dc-01.example.com", Protocol = ProtocolType.Rdp, Favorite = true };

    private static CommandPaletteViewModel Open(string query = "")
    {
        var vm = new CommandPaletteViewModel(() => []);
        vm.Open([Web01, Db, Dc], query);
        return vm;
    }

    [Fact]
    public void 空查询列出最近连接与常用操作并选中第一项()
    {
        var vm = Open();

        Assert.True(vm.IsOpen);
        Assert.Contains(vm.Items, i => i.Group == CommandPaletteViewModel.GroupRecent && i.Profile == Web01);
        Assert.DoesNotContain(vm.Items, i => i.Profile == Db); // 从没连过，不算最近
        Assert.Contains(vm.Items, i => i.Kind == CommandPaletteItemKind.Action);
        Assert.Same(vm.Items[0], vm.Selected);
        Assert.True(vm.Items[0].IsFirstInGroup);
    }

    [Fact]
    public void 按名称和主机搜索设备_名称开头优先()
    {
        var vm = Open("d");

        var devices = vm.Items.Where(i => i.Kind == CommandPaletteItemKind.Device).Select(i => i.Profile!.Name).ToList();
        Assert.Equal(["db-primary", "dc-01"], devices.Take(2).OrderBy(n => n).ToList());

        vm.Query = "example.com";
        Assert.Equal(3, vm.Items.Count(i => i.Kind == CommandPaletteItemKind.Device));
    }

    [Fact]
    public void 单个词不出现直接连接()
    {
        var vm = Open("web");

        Assert.DoesNotContain(vm.Items, i => i.Kind == CommandPaletteItemKind.QuickConnect);
    }

    [Fact]
    public void 写明协议的地址只给一个直接连接()
    {
        var vm = Open("ssh deploy@192.0.2.10");

        var quick = Assert.Single(vm.Items, i => i.Kind == CommandPaletteItemKind.QuickConnect);
        Assert.Equal(ProtocolType.Ssh, quick.Protocol);
        Assert.Equal("deploy", quick.Target!.Username);
        Assert.Contains(vm.Items, i => i.ActionKey == CommandPaletteViewModel.ActionSaveAsDevice);
    }

    [Fact]
    public void 没写协议的地址给出三种协议_按端口推断的排第一()
    {
        var vm = Open("192.0.2.10:22");

        var quick = vm.Items.Where(i => i.Kind == CommandPaletteItemKind.QuickConnect).ToList();
        Assert.Equal(3, quick.Count);
        Assert.Equal(ProtocolType.Ssh, quick[0].Protocol);
    }

    [Fact]
    public void 大于号开头只看操作()
    {
        var vm = Open(">设置");

        Assert.All(vm.Items, i => Assert.Equal(CommandPaletteItemKind.Action, i.Kind));
        Assert.Contains(vm.Items, i => i.Page == NavigationPage.Settings);
    }

    [Fact]
    public void 方向键在结果间移动且不越界()
    {
        var vm = Open();

        vm.MoveSelection(-1);
        Assert.Same(vm.Items[0], vm.Selected);
        vm.MoveSelection(100);
        Assert.Same(vm.Items[^1], vm.Selected);
    }

    [Fact]
    public void 执行后关闭面板并交出选中项()
    {
        var vm = Open("db");
        CommandPaletteItem? executed = null;
        vm.ExecuteRequested += (_, item) => executed = item;

        vm.ExecuteCommand.Execute(null);

        Assert.False(vm.IsOpen);
        Assert.Same(Db, executed!.Profile);
    }

    [Fact]
    public void 没有结果时标记为空()
    {
        var vm = Open(">完全不存在的操作");

        Assert.True(vm.IsEmpty);
        Assert.Null(vm.Selected);
    }
}
