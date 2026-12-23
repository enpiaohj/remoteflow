using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteFlow.App.Services;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.App.Views;
using RemoteFlow.App.Views.Dialogs;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Infrastructure;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Logging;
using RemoteFlow.Infrastructure.Proxy;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Updates;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Protocol.Rdp;
using RemoteFlow.Protocol.Ssh;
using RemoteFlow.Protocol.Vnc;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Infrastructure.Smb;
using RemoteFlow.Application.Vmware;
using RemoteFlow.Core.Vmware;
using RemoteFlow.Infrastructure.Vmware;
using AppFileTransfer = RemoteFlow.Application.FileTransfer;
using AppServices = RemoteFlow.Application.Services;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App;

/// <summary>
/// 应用入口与组合根（Composition Root）。
/// <para>
/// 所有依赖在此处一次性装配。分层依赖方向始终是
/// UI → Application → Core ← Infrastructure / Protocol.*，
/// UI 不直接引用任何协议实现细节。
/// </para>
/// </summary>
public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;
    private ILogger<App>? _logger;
    private TrayService? _tray;
    private ResourceMonitor? _resourceMonitor;

    /// <summary>主窗口第一次画到屏幕上的时刻（距进程启动，毫秒），只用于启动日志；随系统启动驻留托盘时为 0。</summary>
    private long _firstFrameMs;

    /// <summary>
    /// 会话退出标记（session-state.json）。启动时读上次状态并武装 cleanExit:false，
    /// OnExit 正常收尾后再写 cleanExit:true；进程崩溃 / 被杀时 OnExit 不执行，供下次启动识别异常退出。
    /// </summary>
    private SessionStateStore? _sessionStateStore;

    /// <summary>
    /// 单实例互斥体。两个 RemoteFlow 实例同时打开同一份 SQLite 与保险库会互相争锁，
    /// 轻则启动报错，重则 WAL 状态错乱。这里保证同一用户会话只运行一个实例，
    /// 已在运行时把已有窗口带到前台。
    /// </summary>
    private static readonly Mutex SingleInstanceMutex = new(initiallyOwned: false, @"Local\RemoteFlow.SingleInstance");
    private bool _ownsMutex;

    /// <summary>开发 / 测试用环境变量：指向一个目录时，数据与设置全部落在那里（见 <see cref="ResolvePaths"/>）。</summary>
    internal const string IsolatedDataDirectoryVariable = "REMOTEFLOW_DATA_DIR";

    private static bool IsIsolatedInstance()
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(IsolatedDataDirectoryVariable));

    /// <summary>进入退出流程的标记：此后界面异常处理器不再尝试弹窗。</summary>
    private bool _isShuttingDown;

    /// <summary>
    /// 供 XAML 创建的视图按需解析依赖。
    /// 视图由 WPF 实例化、无法构造注入，这是 WPF 下的惯用折中。
    /// </summary>
    public static IServiceProvider Services =>
        ((App)Current)._services ?? throw new InvalidOperationException("服务容器尚未初始化。");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RemoteFlow.App.Services.ContextMenuHold.Register();

        // 作为辅助进程为崩溃中的实例写转储：不做任何其他初始化。
        if (e.Args.Length > 0 && e.Args[0] == CrashDumpWriter.HelperArgument)
        {
            Shutdown(CrashDumpWriter.RunHelper(e.Args));
            return;
        }

        RemoteFlow.App.Services.AccessibleNames.Register();

        // 异常处理必须最先装好，否则启动过程中的失败会以无提示崩溃收场。
        RegisterGlobalExceptionHandlers();

        // 随系统启动（开机启动项带 --startup）：直接驻留托盘，不弹主窗口；手动打开则正常显示。
        var startHidden = e.Args.Contains(WpfLaunchOnStartupService.StartupArgument);

        // 更新后重启：旧进程还在退出途中，稍等它释放单实例互斥体，而不是把自己当成重复实例退掉。
        var afterUpdate = e.Args.Contains(WpfUpdateInstaller.AfterUpdateArgument)
            || e.Args.Contains(WpfUpdateInstaller.UpdateFailedArgument);

        // 用隔离数据目录（REMOTEFLOW_DATA_DIR）启动的实例与真实实例互不相干：不参与单实例互斥，
        // 也不监听「显示主窗口」事件——否则它会把真实实例的激活请求抢走，或被真实实例吞掉。
        var isolated = IsIsolatedInstance();

        if (!isolated && !TryAcquireSingleInstance(afterUpdate ? TimeSpan.FromSeconds(20) : TimeSpan.Zero))
        {
            // 随系统启动的重复实例不打扰；用户手动再次打开，则让已在运行的实例显示主窗口。
            if (!startHidden && !SignalExistingInstance())
            {
                ActivateExistingInstance();
            }

            Shutdown(0);
            return;
        }

        if (!isolated)
        {
            ListenForActivationRequests();
        }

        try
        {
            var startup = System.Diagnostics.Stopwatch.StartNew();
            var beforeStartup = SinceProcessStart();
            var paths = ResolvePaths();
            var loggerFactory = LoggingSetup.Create(paths.LogFileTemplate);
            _dumpDirectory = System.IO.Path.Combine(paths.DataDirectory, "crash-dumps");

            _services = BuildServiceProvider(paths, loggerFactory);
            _logger = _services.GetRequiredService<ILogger<App>>();

            LoggingSetup.SetDebug(_services.GetRequiredService<AppSettings>().LogLevel == AppLogLevel.Debug);
            _logger.LogInformation("RemoteFlow 启动，数据目录 {DataDirectory}", paths.DataDirectory);

            // 崩溃恢复标记：读上次退出状态 → 若异常退出写 recovery 日志 → 武装本次 cleanExit:false。
            InitializeSessionState(paths, loggerFactory);

            ApplyLanguage();
            var servicesReady = startup.ElapsedMilliseconds;
            InitializeDatabase();
            var databaseReady = startup.ElapsedMilliseconds;
            ApplyTheme();

            // 让全项目统一日期时间格式跟随用户设置（保存设置后会再次刷新）。
            DateTimeDisplay.Configure(_services.GetRequiredService<AppSettings>());

            var window = ShowMainWindow(startHidden);
            if (!isolated)
            {
                try { _services.GetRequiredService<UserProxyEnvironment>().RecoverStale(); }
                catch (Exception ex)
                {
                    // 环境变量原值可能含代理认证信息，不记录内容，不影响工作台的其他功能。
                    _logger.LogWarning("未能恢复上次遗留的命令行代理设置：{ErrorType}", ex.GetType().Name);
                    if (!startHidden) MessageDialog.ShowMessage(MainWindow, "命令行代理未恢复",
                        "上次的命令行代理设置未能恢复。请检查 Windows 用户环境变量；不要删除原有代理配置。", DialogKind.Warning);
                }
            }
            var windowShown = startup.ElapsedMilliseconds;
            // 排在界面队列末尾：此时首帧已经处理完，窗口可以响应输入。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => _logger?.LogInformation(
                "启动耗时：进程启动到应用入口 {Runtime} ms，服务装配 {Services} ms，数据库 {Database} ms，主窗口 {Window} ms"
                + "（视图模型 {ViewModel}，窗口构造 {Construct}，托盘 {Tray}，显示 {Show}，等待种子数据 {SeedWait}），首帧到可交互 {Idle} ms，"
                + "首帧画出 {FirstFrame} ms，可交互合计 {Total} ms",
                beforeStartup, servicesReady, databaseReady - servicesReady, windowShown - databaseReady,
                window.ViewModel, window.Construct, window.Tray, window.Show, window.SeedWait,
                startup.ElapsedMilliseconds - windowShown, _firstFrameMs, SinceProcessStart()));
            _resourceMonitor = new ResourceMonitor(
                _services.GetRequiredService<AppServices.SessionManager>(),
                _services.GetRequiredService<ILogger<ResourceMonitor>>());
            // 失败标记只读取一次；随系统启动（驻留托盘）时不弹窗打扰，留到下次手动打开再提示。
            var updateFailed = !startHidden && WpfUpdateInstaller.ConsumeFailureMarker();
            InitializeUpdates(afterUpdate, updateFailed);
            if (!startHidden)
            {
                ReportDatabaseIntegrity();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex, "应用启动失败");

            MessageBox.Show(
                $"RemoteFlow 启动失败：\n\n{ex.Message}",
                "启动失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(1);
        }
    }

    private static long SinceProcessStart()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (long)(DateTime.Now - process.StartTime).TotalMilliseconds;
    }

    // ── 单实例 ────────────────────────────────────────────────────

    private bool TryAcquireSingleInstance(TimeSpan wait)
    {
        try
        {
            // 已有实例持有互斥体时返回 false；常规启动不等待，更新后重启等旧进程退出。
            _ownsMutex = SingleInstanceMutex.WaitOne(wait, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例崩溃时未释放互斥体——本实例接管即可。
            _ownsMutex = true;
        }

        return _ownsMutex;
    }

    // 已在运行的实例监听这个事件；再次启动的实例置位它，请求显示主窗口。
    // 不能只靠「找到对方窗口并激活」：窗口隐藏在托盘时进程没有可见的主窗口句柄。
    private const string ActivationEventName = @"Local\RemoteFlow.Activate";
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWait;

    private void ListenForActivationRequests()
    {
        try
        {
            _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
            _activationWait = ThreadPool.RegisterWaitForSingleObject(
                _activationEvent,
                (_, _) => Dispatcher.BeginInvoke(() => _tray?.ShowMainWindow()),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception)
        {
            // 监听建不起来只影响「再次打开时唤出窗口」，退回按窗口句柄激活的老办法。
        }
    }

    /// <summary>通知已在运行的实例显示主窗口；对方没有在监听（旧版本）时返回 false。</summary>
    private static bool SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivationEventName, out var handle))
            {
                using (handle)
                {
                    return handle.Set();
                }
            }
        }
        catch (Exception)
        {
            // 打不开就走回退路径。
        }

        return false;
    }

    /// <summary>把已在运行的实例窗口带到前台。</summary>
    private static void ActivateExistingInstance()
    {
        try
        {
            var current = System.Diagnostics.Process.GetCurrentProcess();
            var other = System.Diagnostics.Process
                .GetProcessesByName(current.ProcessName)
                .FirstOrDefault(p => p.Id != current.Id && p.MainWindowHandle != nint.Zero);

            if (other?.MainWindowHandle is { } handle && handle != nint.Zero)
            {
                NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);
                NativeMethods.SetForegroundWindow(handle);
            }
        }
        catch
        {
            // 激活失败无关紧要：至少本实例不会重复启动。
        }
    }

    private static class NativeMethods
    {
        public const int SW_RESTORE = 9;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(nint hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ShowWindow(nint hWnd, int nCmdShow);
    }

    /// <summary>
    /// 解析数据目录。设置文件本身也在数据目录里，因此先用默认位置读一次设置，
    /// 若用户指定了自定义目录再据此重建路径。
    /// </summary>
    private static AppPaths ResolvePaths()
    {
        // 开发 / 测试用：REMOTEFLOW_DATA_DIR 指向某个目录时，数据库、保险库、设置与日志全部落在那里，
        // 完全不碰用户真实数据（例如用演示数据重拍 README 截图）。.NET 的 LocalApplicationData
        // 不认 LOCALAPPDATA 环境变量，所以需要这个显式开关；普通用户不会设置它。
        var isolatedDirectory = Environment.GetEnvironmentVariable(IsolatedDataDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(isolatedDirectory))
        {
            return new AppPaths(isolatedDirectory);
        }

        var defaultPaths = new AppPaths();

        using var bootstrapLoggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Warning));
        var bootstrapStore = new JsonSettingsStore(
            defaultPaths.SettingsPath,
            bootstrapLoggerFactory.CreateLogger<JsonSettingsStore>());

        var settings = bootstrapStore.Load();

        return string.IsNullOrWhiteSpace(settings.DataDirectory)
            ? defaultPaths
            : new AppPaths(settings.DataDirectory);
    }

    private static ServiceProvider BuildServiceProvider(AppPaths paths, ILoggerFactory loggerFactory)
    {
        var services = new ServiceCollection();

        services.AddSingleton(loggerFactory);
        services.AddLogging();
        services.AddSingleton(paths);

        // ── 设置 ──────────────────────────────────────────────────
        services.AddSingleton(sp => new JsonSettingsStore(
            paths.SettingsPath, sp.GetRequiredService<ILogger<JsonSettingsStore>>()));
        services.AddSingleton(sp => sp.GetRequiredService<JsonSettingsStore>().Load());

        // ── 持久化 ────────────────────────────────────────────────
        services.AddSingleton(sp => new RemoteFlowDatabase(
            paths.DatabasePath, sp.GetRequiredService<ILogger<RemoteFlowDatabase>>()));

        services.AddSingleton<IConnectionRepository, SqliteConnectionRepository>();
        services.AddSingleton<IGroupRepository, SqliteGroupRepository>();
        services.AddSingleton<ITagRepository, SqliteTagRepository>();
        services.AddSingleton<ICredentialRepository, SqliteCredentialRepository>();
        services.AddSingleton<IHistoryRepository, SqliteHistoryRepository>();
        services.AddSingleton<IHostKeyRepository, SqliteHostKeyRepository>();

        // ── 凭据保险库：全应用唯一接触明文 Secret 的组件 ─────────
        services.AddSingleton<ICredentialVault>(sp => new DpapiCredentialVault(
            paths.VaultPath, sp.GetRequiredService<ILogger<DpapiCredentialVault>>()));

        // ── 应用服务 ──────────────────────────────────────────────
        services.AddSingleton<AppServices.ConnectionService>();
        services.AddSingleton<AppServices.GroupService>();
        services.AddSingleton<AppServices.CredentialService>();
        services.AddSingleton<AppServices.RememberedCredentialService>();
        services.AddSingleton<AppServices.ConnectionSearchService>();
        services.AddSingleton<PresenceProbeService>();
        services.AddSingleton<IWakeOnLanSender, RemoteFlow.Infrastructure.Network.WakeOnLanSender>();
        services.AddSingleton<IMacAddressResolver, RemoteFlow.Infrastructure.Network.ArpMacAddressResolver>();
        services.AddSingleton<RemoteFlow.Core.Import.IRdpHistorySource, RemoteFlow.Infrastructure.Import.RdpHistoryReader>();
        services.AddSingleton<RemoteFlow.Application.Import.ConnectionImportService>();
        services.AddSingleton<AppServices.ImportExportService>();
        services.AddSingleton<AppServices.CredentialBackupService>();
        services.AddSingleton<LocalBackupService>();
        services.AddSingleton<LocalDataWiper>();
        services.AddCloudSync();
        services.AddSingleton<ISessionRouteFactory, SshJumpRouteFactory>();

        // 反向隧道：定义存 tunnels.json（不含秘密），服务装在本机。
        services.AddSingleton<RemoteFlow.Core.Tunnels.ITunnelStore>(_ => new RemoteFlow.Infrastructure.Tunnels.JsonTunnelStore(paths.TunnelsPath));
        services.AddSingleton<RemoteFlow.Core.Tunnels.IRemoteShellFactory, SshRemoteShellFactory>();
        services.AddSingleton<RemoteFlow.Core.Tunnels.ILocalTunnelHost, RemoteFlow.Infrastructure.Tunnels.WindowsTunnelHost>();
        services.AddSingleton<RemoteFlow.Application.Tunnels.TunnelDeploymentService>();
        services.AddSingleton<AppServices.SessionRouteResolver>();
        services.AddSingleton<AppServices.SessionManager>();

        // 高性能加速通道（Hysteria2 / QUIC + BBR + 内置纯 MIT Hysteria2 引擎）；SSH 仅作为控制面部署与调优。
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationConfigBuilder, RemoteFlow.Infrastructure.Acceleration.AccelerationConfigBuilder>();
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationSecretStore, RemoteFlow.Infrastructure.Acceleration.DpapiAccelerationSecretStore>();
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationEngine, RemoteFlow.Infrastructure.Acceleration.WindowsAccelerationEngine>();
        services.AddSingleton<WindowsProxyHelper>();
        services.AddSingleton<UserProxyEnvironment>();
        services.AddSingleton<RemoteFlow.Infrastructure.Proxy.ICommandLineProxySettings>(sp => sp.GetRequiredService<UserProxyEnvironment>());
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationSystemProxy, RemoteFlow.Infrastructure.Acceleration.WindowsAccelerationSystemProxy>();
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationDeployer>(sp => new AppServices.SshAccelerationDeployer(
            sp.GetRequiredService<RemoteFlow.Core.Tunnels.IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshAccelerationDeployer>>()));
        services.AddSingleton<RemoteFlow.Core.Acceleration.IAccelerationService, AppServices.AccelerationService>();

        // Mac 高速画面（纯 Swift ScreenCaptureKit + VideoToolbox H.264 轻代理；SSH 控制面支持经跳转主机部署）。
        services.AddSingleton<RemoteFlow.Core.MacStream.IMacStreamSecretStore, RemoteFlow.Infrastructure.MacStream.DpapiMacStreamSecretStore>();
        services.AddSingleton<RemoteFlow.Core.MacStream.IMacStreamDeployer>(sp => new AppServices.SshMacStreamDeployer(
            sp.GetRequiredService<RemoteFlow.Core.Tunnels.IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshMacStreamDeployer>>()));
        services.AddSingleton<RemoteFlow.Core.MacStream.IMacStreamService>(sp => new AppServices.MacStreamService(
            sp.GetRequiredService<RemoteFlow.Core.MacStream.IMacStreamDeployer>(),
            sp.GetRequiredService<RemoteFlow.Core.MacStream.IMacStreamSecretStore>(),
            sp.GetRequiredService<AppServices.CredentialService>(),
            sp.GetRequiredService<AppServices.ConnectionService>(),
            sp.GetRequiredService<AppServices.SessionRouteResolver>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.MacStreamService>>(),
            sp.GetService<RemoteFlow.Core.Cloud.ISyncChangeTracker>()));

        // P2P 点对点直连（appscloud.cn 纯信令协调，绝不中继流量；支持用户自有中继 SSH 一键部署）。
        services.AddSingleton<RemoteFlow.Core.P2p.IP2pRelayDeployer>(sp => new AppServices.SshP2pRelayDeployer(
            sp.GetRequiredService<RemoteFlow.Core.Tunnels.IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshP2pRelayDeployer>>()));
        services.AddSingleton<AppServices.P2pCoordinatorService>(sp => new AppServices.P2pCoordinatorService(
            sp.GetRequiredService<RemoteFlow.Core.P2p.IP2pSignalingClient>(),
            sp.GetRequiredService<RemoteFlow.Core.P2p.IP2pVaultContextProvider>(),
            sp.GetRequiredService<RemoteFlow.Core.P2p.IP2pRelaySecretStore>(),
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<JsonSettingsStore>(),
            sp.GetRequiredService<AppServices.CredentialService>(),
            () => sp.GetRequiredService<AppServices.SessionRouteResolver>(),
            sp.GetRequiredService<RemoteFlow.Core.P2p.IP2pRelayDeployer>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetService<RemoteFlow.Core.Cloud.ISyncChangeTracker>(),
            sp.GetRequiredService<ILogger<AppServices.P2pCoordinatorService>>()));
        services.AddSingleton<RemoteFlow.Core.P2p.IP2pService>(sp => sp.GetRequiredService<AppServices.P2pCoordinatorService>());
        services.AddSingleton<RemoteFlow.Core.P2p.IP2pRouteFactory>(sp => sp.GetRequiredService<AppServices.P2pCoordinatorService>());

        // ── 协议 Provider：新增协议只需在此追加一行 ───────────────
        services.AddSingleton<IConnectionProvider, RdpConnectionProvider>();
        services.AddSingleton<IConnectionProvider, SshConnectionProvider>();
        services.AddSingleton<IConnectionProvider, VncConnectionProvider>();
        // 附加会话种类（仅 Windows）：RDP 主机上的 PowerShell 远程会话。
        services.AddSingleton<RemoteFlow.Protocol.PowerShell.ElevatedTrustedHostsWriter>();
        services.AddSingleton<RemoteFlow.Protocol.PowerShell.ITrustedHostsWriter>(sp => sp.GetRequiredService<RemoteFlow.Protocol.PowerShell.ElevatedTrustedHostsWriter>());
        services.AddSingleton<RemoteFlow.Core.Sessions.IPowerShellTrustedHosts>(sp => sp.GetRequiredService<RemoteFlow.Protocol.PowerShell.ElevatedTrustedHostsWriter>());
        services.AddSingleton<ISessionKindProvider, RemoteFlow.Protocol.PowerShell.PowerShellSessionProvider>();
        services.AddSingleton<IRemotingEnabler, RemoteFlow.Protocol.PowerShell.PowerShellRemotingEnabler>();

        // VMware ESXi / vCenter：来源仓储、连接器（证书指纹固定）、服务。VncConnectionProvider 通过可选参数拿到连接器。
        services.AddSingleton<IVmwareSourceRepository, SqliteVmwareSourceRepository>();
        services.AddSingleton<IVmwareConnector, VmwareConnector>();
        services.AddSingleton<VmwareService>();

        // ── 文件传输：按连接选通道，新增通道只需在此追加一个工厂 ───
        services.AddSingleton<IRemoteFileSystemFactory, SftpFileSystemFactory>();
        services.AddSingleton<IRemoteFileSystemFactory, SmbFileSystemFactory>();
        services.AddSingleton<AppFileTransfer.IFileTransferConnector, AppFileTransfer.FileTransferConnector>();

        // ── UI 服务 ───────────────────────────────────────────────
        services.AddSingleton<ThemeService>();
        services.AddSingleton<RemoteFlow.Presentation.Host.IThemeService>(
            sp => sp.GetRequiredService<ThemeService>());
        services.AddSingleton<RemoteFlow.Presentation.Host.IUiDispatcher, WpfUiDispatcher>();
        services.AddSingleton<RemoteFlow.Presentation.Host.IUiTimerFactory, WpfUiTimerFactory>();
        services.AddSingleton<RemoteFlow.Presentation.Host.ILaunchOnStartupService, WpfLaunchOnStartupService>();
        services.AddSingleton<DefaultGroupResolver>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ITunnelDialogService>(sp => (DialogService)sp.GetRequiredService<IDialogService>());
        services.AddSingleton<ISshHostKeyPolicy, InteractiveSshHostKeyPolicy>();
        services.AddSingleton<ISshInteractiveAuthPrompt, InteractiveSshAuthPrompt>();
        services.AddSingleton<ISessionViewFactory, SessionViewFactory>();
        services.AddSingleton<IFileTransferLauncher, FileTransferLauncher>();

        // ── 应用内更新：发布源为公开仓库的 GitHub Releases，默认不自动检查 ──
        services.AddSingleton<IUpdateService>(_ => new GitHubUpdateService(
            GitHubUpdateService.CreateHttpClient(typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"),
            "win-x64.exe",
            archiveSuffix: "win-x64.zip"));
        services.AddSingleton<RemoteFlow.Presentation.Host.IUpdateInstaller, WpfUpdateInstaller>();
        services.AddSingleton<UpdateViewModel>();

        // ── ViewModel ─────────────────────────────────────────────
        services.AddSingleton<HomePageViewModel>();
        services.AddSingleton<ConnectionsPageViewModel>();
        services.AddSingleton<CredentialsPageViewModel>();
        services.AddSingleton<VmwarePageViewModel>();
        services.AddSingleton<TunnelsPageViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<CloudSyncViewModel>();
        services.AddSingleton<MainViewModel>();

        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    /// <summary>上次是否异常退出：决定启动时是否做数据库完整性检查。</summary>
    private bool _previousExitUnclean;

    /// <summary>完整性检查未通过时提示一次，说明副本位置与恢复办法。</summary>
    private void ReportDatabaseIntegrity()
    {
        var database = Services.GetRequiredService<RemoteFlowDatabase>();
        if (database.IntegrityIssue is null)
        {
            return;
        }

        MessageDialog.ShowMessage(
            MainWindow,
            "数据库可能已损坏",
            $"数据库完整性检查未通过，已保留一份副本，原文件未做任何修改。\n\n备份目录：{database.BackupDirectory}\n\n"
            + "若列表内容缺失或操作报错，请退出 RemoteFlow 后用该目录中的备份替换 remoteflow.db。",
            DialogKind.Warning);
    }

    private void InitializeDatabase()
    {
        var database = Services.GetRequiredService<RemoteFlowDatabase>();
        database.Initialize(verifyIntegrity: _previousExitUnclean);

        // 种子数据走仓储的 async API，放到线程池线程上跑（那里没有 DispatcherSynchronizationContext）。
        // 不在这里原地等：它与主窗口构造（XAML 解析）并行，页面数据加载前经 MainViewModel.StartupDataReady
        // 等它完成；主窗口显示后再确认一次结果，失败仍按启动失败处理。
        _startupSeed = Task.Run(SeedDefaultsIfEmptyAsync);
    }

    /// <summary>启动时的种子数据检查（见 <see cref="InitializeDatabase"/>）。</summary>
    private Task? _startupSeed;

    /// <summary>
    /// 首次运行时补齐必要的种子数据。
    /// <para>
    /// 分组：保证系统「未分组」存在；库中没有任何用户分组时创建默认分组「我的设备」
    /// （不再造 Windows / Linux 等业务含义分组，见 UI 分组优化提示词 §9 / §13）。
    /// 标签：库中没有标签时补几个常用标签，避免「新建连接」对话框的标签选择空白。
    /// 不创建任何示例连接或凭据。
    /// </para>
    /// </summary>
    private async Task SeedDefaultsIfEmptyAsync()
    {
        // 每次启动经 DefaultGroupResolver 校正永久内置分组：“我的设备”与“未分组”始终存在且身份固定。
        await Services.GetRequiredService<DefaultGroupResolver>().ResolveDefaultAsync();

        var tags = Services.GetRequiredService<ITagRepository>();
        if ((await tags.GetAllAsync()).Count == 0)
        {
            var defaultTags = new (string Name, string Color)[]
            {
                ("生产", "#C42B1C"),
                ("测试", "#9D5D00"),
                ("开发", "#0F7B0F")
            };

            foreach (var (name, color) in defaultTags)
            {
                await tags.AddAsync(new Tag { Name = name, Color = color });
            }
        }

        _logger?.LogInformation("种子数据检查完成");
    }

    /// <summary>
    /// 按设置中的语言配置界面文化。
    /// <para>
    /// V0.1 只内置简体中文；<see cref="AppSettings.Language"/> 已预留，
    /// 后续新增 <c>Strings.&lt;culture&gt;.resx</c> 后此处即可切换 UI 语言，无需改调用点。
    /// </para>
    /// </summary>
    private void ApplyLanguage()
    {
        var settings = Services.GetRequiredService<AppSettings>();

        var language = string.IsNullOrWhiteSpace(settings.Language) ? "zh-CN" : settings.Language;

        try
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
            System.Globalization.CultureInfo.CurrentUICulture = culture;
            System.Globalization.CultureInfo.CurrentCulture = culture;
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        }
        catch (CultureNotFoundException ex)
        {
            _logger?.LogWarning(ex, "无法识别的界面语言 {Language}，回退到简体中文", language);
        }

        // 让 WPF 文本元素继承当前文化（影响日期、数字等格式化）。
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(
                System.Windows.Markup.XmlLanguage.GetLanguage(
                    System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag)));
    }

    /// <summary>
    /// 更新相关的启动收尾：清理上次更新留下的旧版本文件；更新后首次启动时按当前设置重写开机启动项；
    /// 「自动检查更新」开启时（默认开启）启动定时检测。
    /// </summary>
    private void InitializeUpdates(bool afterUpdate, bool updateFailed)
    {
        // 清理上一次更新留下的旧版本文件。更新后重启时旧进程可能还在退出途中，后台重试几次。
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                WpfUpdateInstaller.CleanupPreviousVersion();
                if (attempt == 0)
                {
                    // 兜底自愈：以前的更新漏改的启动项 / 快捷方式（指向已被删除的旧版本文件）改指向当前文件。
                    WpfUpdateInstaller.RepairStaleEntries();
                }

                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }
        });

        if (updateFailed)
        {
            _logger?.LogWarning("上次退出时替换程序文件失败，已回到原版本");
            MessageDialog.ShowMessage(
                MainWindow,
                "更新未完成",
                "上次退出时没能完成更新（磁盘空间不足、文件被占用或所在目录没有写入权限），当前仍是原版本。\n\n可以在“关于”里重试，或打开下载页手动更新。",
                DialogKind.Warning);
            afterUpdate = false;
        }

        var settings = Services.GetRequiredService<AppSettings>();
        if (afterUpdate && settings.LaunchOnStartup)
        {
            // 更新可能改了文件名：退出时已把启动项改指向新文件，这里再写一次是兜底，保证它指向当前文件。
            try
            {
                Services.GetRequiredService<RemoteFlow.Presentation.Host.ILaunchOnStartupService>().SetEnabled(true);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "更新后重写开机启动项失败");
            }
        }

        Services.GetRequiredService<UpdateViewModel>()
            .StartAutomaticChecks(Services.GetRequiredService<RemoteFlow.Presentation.Host.IUiTimerFactory>());
    }

    private void ApplyTheme()
    {
        var theme = Services.GetRequiredService<ThemeService>();
        var settings = Services.GetRequiredService<AppSettings>();

        theme.SetTransparency(settings.WindowTransparency);
        theme.SetMaterial(settings.WindowMaterial);
        theme.Apply(settings.Theme);
        theme.StartListeningToSystemTheme();
    }

    // 首帧早于「可交互」：后者还要等推迟到首帧之后的内容处理完。
    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ((Window)sender!).ContentRendered -= OnFirstContentRendered;
        _firstFrameMs = SinceProcessStart();
    }

    /// <summary>主窗口启动各段耗时（毫秒），只用于启动日志。</summary>
    private readonly record struct MainWindowTiming(long ViewModel, long Construct, long Tray, long Show, long SeedWait);

    /// <param name="startHidden">随系统启动时为 true：只建托盘图标，不显示主窗口。</param>
    private MainWindowTiming ShowMainWindow(bool startHidden)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // 先单独解析视图模型（主窗口依赖它，解析结果是同一个单例），以便分开计时。
        Services.GetRequiredService<MainViewModel>().StartupDataReady = _startupSeed ?? Task.CompletedTask;
        var viewModelReady = watch.ElapsedMilliseconds;
        var window = Services.GetRequiredService<MainWindow>();
        var windowConstructed = watch.ElapsedMilliseconds;
        MainWindow = window;
        window.ContentRendered += OnFirstContentRendered;
        if (Environment.GetCommandLineArgs().Contains("--vmware-console-spike"))
        {
            window.Loaded += (_, _) => new RemoteFlow.App.Views.Dialogs.VmwareConsoleSpikeWindow
            {
                Owner = window
            }.Show();
        }

        // 托盘图标让「关闭即最小化」有一个明确的退出入口。
        // 菜单动作（新建连接 / 最近连接 / 切换会话 / 设置）统一收敛到 MainViewModel，托盘不重复实现。
        _tray = new TrayService(
            window,
            Services.GetRequiredService<MainViewModel>(),
            Services.GetRequiredService<AppServices.SessionManager>(),
            Services.GetRequiredService<AppServices.ConnectionService>(),
            Services.GetRequiredService<IDialogService>(),
            Services.GetRequiredService<SettingsPageViewModel>(),
            Services.GetRequiredService<AppSettings>(),
            Services.GetRequiredService<ILogger<TrayService>>());
        _tray.Initialize();
        var trayReady = watch.ElapsedMilliseconds;

        // 旧版本写入的开机启动项不带启动参数：升级一次，之后随系统启动才能被识别出来。
        try
        {
            WpfLaunchOnStartupService.UpgradeExistingRegistration();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "升级开机启动项失败");
        }

        if (startHidden)
        {
            _logger?.LogInformation("随系统启动：驻留托盘，不显示主窗口");
        }
        else
        {
            window.Show();
        }

        var shown = watch.ElapsedMilliseconds;

        // 种子数据检查此时通常早已完成；没完成就等它，失败抛出、按启动失败处理（与原先在启动早期等待时一致）。
        _startupSeed?.GetAwaiter().GetResult();
        var seedWaited = watch.ElapsedMilliseconds - shown;

        // 云同步：恢复会话并按周期后台同步（未启用云同步时内部直接空转）。
        Services.GetRequiredService<CloudSyncAutoRunner>().Start(TimeSpan.FromMinutes(3));
        return new MainWindowTiming(
            viewModelReady, windowConstructed - viewModelReady, trayReady - windowConstructed, shown - trayReady, seedWaited);
    }

    /// <summary>
    /// 崩溃恢复标记初始化（启动时调用）。
    /// <para>
    /// 先读上次退出状态：若上次异常退出（cleanExit=false），写一条 recovery 日志；
    /// 随后无条件把本次标记为「运行中未干净」（cleanExit:false）——若本次运行崩溃或被强杀，
    /// OnExit 不会把标记翻成 true，下次启动即可据此识别。
    /// 会话本就不跨重启持久化：这里只清标记 + 记录，不恢复任何会话；DB / TerminalAssets 的
    /// 遗留临时数据继续走各自既有自愈路径。
    /// </para>
    /// </summary>
    private void InitializeSessionState(AppPaths paths, ILoggerFactory loggerFactory)
    {
        _sessionStateStore = new SessionStateStore(
            paths.DataDirectory,
            loggerFactory.CreateLogger<SessionStateStore>());

        var previous = _sessionStateStore.Load();
        _previousExitUnclean = previous is { CleanExit: false };
        if (_previousExitUnclean)
        {
            // 本次不恢复任何会话（产品不跨重启持久化会话），仅标记 + recovery 日志。
            _logger?.LogInformation(
                "上次异常退出（标记于 {LastAt:o}），本次不恢复任何会话：不自动重连、不做跨重启恢复。",
                previous!.LastAt);
        }

        _sessionStateStore.Save(cleanExit: false, timestamp: DateTimeOffset.Now);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 进入退出流程后，界面异常处理不再尝试弹窗（此时资源系统已开始拆除）。
        _isShuttingDown = true;

        // 退出顺序（spec §6.1）：Graceful Close All → 释放共享资源 → 容器兜底释放 →
        // ClearAllPools → 写干净退出标记 → Logging Shutdown → Mutex 释放。全程异常安全（finally 兜底）。
        try
        {
            // 1) Graceful Close All：逐会话走统一关闭模板（各有界等待）。整体放到后台线程并设 5s 上限，
            //    极端情况下（例如 RDP 控件正卡在自身的模态证书对话框上）Disconnect 会长时间占住 UI 线程，
            //    此时超时后交由进程退出兜底（force 已由会话关闭模板内含），不让整个应用卡死在关闭流程里。
            // 退出时的批量关闭不需要资源采样。
            _resourceMonitor?.Dispose();

            // 0) 加速通道拥有独立引擎进程；优先停止并还原本机代理/TUN 设置。
            try
            {
                var accel = _services?.GetService<RemoteFlow.Core.Acceleration.IAccelerationService>();
                if (accel is not null)
                {
                    if (!Task.Run(async () => await accel.StopAsync()).Wait(TimeSpan.FromSeconds(5)))
                        _logger?.LogWarning("退出时等待加速通道停止超时，容器释放时将再次等待");
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "退出时停止加速通道失败");
            }

            var sessions = _services?.GetService<AppServices.SessionManager>();
            if (sessions is not null)
            {
                var closed = Task.Run(() => sessions.CloseAllAsync()).Wait(TimeSpan.FromSeconds(5));
                if (!closed)
                {
                    _logger?.LogWarning("关闭会话超时，进入强制退出");
                }
            }

            // 2) 释放共享资源：托盘 → 主视图模型 → 共享 WebView2 环境。
            //    WebView2：会话清理时各 SSH 终端视图已各自 Dispose 并 Release，
            //    这里禁止后续获取并丢弃环境引用；浏览器进程由 WebView2 运行时自行退出，不按进程名强杀。
            _services?.GetService<CloudSyncAutoRunner>()?.Dispose();
            _tray?.Dispose();
            _services?.GetService<MainViewModel>()?.Dispose();
            SharedWebView2Environment.Instance.Shutdown();

            _logger?.LogInformation("RemoteFlow 已退出");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "退出清理过程中出现异常");
        }
        finally
        {
            // 3) 容器兜底释放：SessionManager 只实现 IAsyncDisposable，容器同步 Dispose 会抛异常，
            //    因此走异步释放路径（二次 CloseAll，SessionManager 幂等）；同样设上限，避免卡住的会话拖住退出。
            try
            {
                if (_services is not null)
                {
                    Task.Run(async () => await _services.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "释放服务容器时出现异常");
            }

            // 4) 关闭连接池里所有 SQLite 连接，触发 WAL 校验点，
            //    让 -wal / -shm 文件不残留到下次启动（配合数据库层的启动重试）。
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            // 5) 干净退出标记：走到这里说明 OnExit 收尾（含上述兜底）已完成，翻成 cleanExit:true。
            //    若进程在本次运行中崩溃 / 被强杀，OnExit 不执行，启动时武装的 false 会保留 →
            //    下次启动写 recovery 日志。Save 契约「尽力而为、永不抛出」，无需再包 try/catch；
            //    即便写失败也只 LogWarning，不会阻断下方 Logging / Mutex 收尾。
            _sessionStateStore?.Save(cleanExit: true, timestamp: DateTimeOffset.Now);

            // 6) 关闭 Serilog，刷新并释放日志（须在 Save 之后，Save 失败还能记日志）。
            LoggingSetup.Shutdown();

            _activationWait?.Unregister(null);
            _activationEvent?.Dispose();

            // 7) 释放单实例互斥体。
            if (_ownsMutex)
            {
                SingleInstanceMutex.ReleaseMutex();
            }

            // 8) 应用内更新：落地程序文件必须放在最后——单文件应用运行期间动了 exe 会让延迟加载失败；
            //    拉起新版本也必须在释放互斥体之后，否则新进程会把自己当成重复实例直接退出。
            WpfUpdateInstaller.CompletePendingUpdateOnExit();
        }

        base.OnExit(e);
    }

    // ── 全局异常处理 ──────────────────────────────────────────────

    private void RegisterGlobalExceptionHandlers()
    {
        // UI 线程异常：记录并提示，尽量让应用继续可用而不是直接崩掉。
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 未观察的 Task 异常：只记录，不影响运行。
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "未观察的后台任务异常");
            args.SetObserved();
        };

        // 非 UI 线程的致命异常：只能记录，进程随后会终止。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                _logger?.LogCritical(exception, "未处理的致命异常，进程即将终止");
            }

            if (args.IsTerminating && _dumpDirectory is { } directory
                && CrashDumpWriter.RequestFromHelper(directory))
            {
                _logger?.LogCritical("已写入崩溃转储（仅本机，可能含少量运行时数据）：{Path}", directory);
            }

            LoggingSetup.Shutdown();
        };
    }

    private readonly ErrorDialogThrottle _errorDialogs = new();
    private string? _dumpDirectory;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "界面线程发生未处理异常");

        // 内存耗尽一类异常之后进程状态不可信：交给默认流程终止（随后写崩溃转储），不假装可以继续用。
        if (ErrorDialogThrottle.IsFatal(e.Exception))
        {
            return;
        }

        // 标记为已处理，避免单个界面错误导致整个应用退出、连带断开所有会话。
        e.Handled = true;

        // 退出流程中资源系统正在拆除，此时再弹窗会二次抛异常；仅记录即可。
        // 同一错误反复出现时只弹一次，避免弹窗一个接一个。
        if (_isShuttingDown || !_errorDialogs.TryOpen(e.Exception))
        {
            return;
        }

        try
        {
            MessageDialog.ShowMessage(
                MainWindow,
                "发生错误",
                $"操作未能完成：{e.Exception.Message}\n\n详细信息已写入日志，应用可以继续使用。",
                DialogKind.Error);
        }
        finally
        {
            _errorDialogs.Closed();
        }
    }
}
