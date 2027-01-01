using AppKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 顶部菜单栏状态图标（对齐 Windows 托盘图标 <c>TrayService</c>）：
/// 支持快速唤出主窗口、打开命令面板、新建连接、打开设置与彻底退出。
/// </summary>
public sealed class MacStatusBarService : IDisposable
{
    private readonly NSStatusItem _item;

    public MacStatusBarService(MainWindowController mainWindow, IServiceProvider services)
    {
        _item = NSStatusBar.SystemStatusBar.CreateStatusItem(NSStatusItemLength.Square);
        if (_item.Button is { } btn)
        {
            btn.Image = NSImage.GetSystemSymbol("display", "RemoteFlow");
            btn.ToolTip = "RemoteFlow";
        }

        var menu = new NSMenu();
        menu.AddItem(new NSMenuItem("显示 RemoteFlow 主窗口", (_, _) => mainWindow.ShowAndActivate()));
        menu.AddItem(new NSMenuItem("命令面板 (⌘K)…", (_, _) =>
        {
            mainWindow.ShowAndActivate();
            mainWindow.OpenCommandPalette();
        }));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(new NSMenuItem("新建连接…", (_, _) =>
        {
            mainWindow.ShowAndActivate();
            mainWindow.BeginNewConnection();
        }));
        menu.AddItem(new NSMenuItem("设置…", (_, _) =>
        {
            mainWindow.ShowAndActivate();
            mainWindow.OpenSettings();
        }));
        menu.AddItem(NSMenuItem.SeparatorItem);
        menu.AddItem(new NSMenuItem("退出 RemoteFlow", (_, _) => NSApplication.SharedApplication.Terminate(null)));
        _item.Menu = menu;
    }

    public void Dispose()
    {
        NSStatusBar.SystemStatusBar.RemoveStatusItem(_item);
    }
}
