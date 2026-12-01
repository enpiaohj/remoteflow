using RemoteFlow.Infrastructure.Tunnels;

namespace RemoteFlow.App;

/// <summary>
/// 程序入口。以隧道服务方式启动时（见 <see cref="TunnelServiceEntry"/>）不创建任何界面，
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

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
