using System.ServiceProcess;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>
/// 以 Windows 服务方式运行隧道的入口。安装时把主程序复制到 <c>Program Files</c>，
/// 服务以 <c>--tunnel-service 隧道标识</c> 启动它；这条路径不创建任何界面。
/// </summary>
public static class TunnelServiceEntry
{
    public const string Argument = "--tunnel-service";

    public static bool IsServiceCommand(string[] args)
        => args.Length > 0 && string.Equals(args[0], Argument, StringComparison.Ordinal);

    public static int Run(string[] args)
    {
        // 只接受隧道标识，数据目录由它推出，不从命令行接受任意路径。
        if (args.Length != 2 || !WindowsTunnelScripts.IsShortId(args[1]))
        {
            return 2;
        }

        // 手工运行时服务管理器不会回应：直接返回，不弹系统错误框。
        if (Environment.UserInteractive)
        {
            return 3;
        }

        ServiceBase.Run(new TunnelWindowsService(args[1], Path.Combine(WindowsTunnelHost.Root, args[1])));
        return 0;
    }

    private sealed class TunnelWindowsService : ServiceBase
    {
        private readonly string _directory;
        private CancellationTokenSource? _stopping;
        private Task? _running;

        public TunnelWindowsService(string shortId, string directory)
        {
            ServiceName = WindowsTunnelScripts.ServiceName(shortId);
            _directory = directory;
            CanShutdown = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            // 配置读不到时让启动直接失败，服务管理器会记录并按恢复策略重试。
            var supervisor = new TunnelSupervisor(
                TunnelServiceConfig.Load(_directory), Path.Combine(_directory, "logs", "service.log"));
            _stopping = new CancellationTokenSource();
            var token = _stopping.Token;
            _running = Task.Run(() => supervisor.RunAsync(token));
            // 监护循环意外退出时让进程以失败结束，由服务管理器重新启动。
            _running.ContinueWith(
                _ => Environment.Exit(1), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        protected override void OnStop() => Shutdown();

        protected override void OnShutdown() => Shutdown();

        private void Shutdown()
        {
            _stopping?.Cancel();
            try
            {
                _running?.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
                // 停止过程中的异常不阻止服务停下。
            }

            _stopping?.Dispose();
            _stopping = null;
        }
    }
}
