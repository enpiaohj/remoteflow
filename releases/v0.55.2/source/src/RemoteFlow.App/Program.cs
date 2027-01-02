using RemoteFlow.App.Services;
using RemoteFlow.Infrastructure.Tunnels;
using RemoteFlow.Infrastructure.Windows.WinStream;

namespace RemoteFlow.App;

/// <summary>
/// 程序入口。以隧道服务或 WinStream 后台常驻被控与控制台特权服务/Worker 方式启动时不创建任何界面，
/// 也不走单实例、日志、更新等界面程序的启动步骤。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (TunnelServiceEntry.IsServiceCommand(args))
        {
            return TunnelServiceEntry.Run(args);
        }

        if (WinStreamServiceEntry.IsWinStreamServiceCommand(args))
        {
            return WinStreamServiceEntry.Run(args, WindowsResidentP2pHostRunner.RunAsync);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
