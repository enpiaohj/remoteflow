using System.Runtime.InteropServices;
using AppKit;
using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteFlow.App.Mac.Host;
using RemoteFlow.Application.Services;
using RemoteFlow.Application.Vmware;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Acceleration;
using RemoteFlow.Core.FileTransfer;
using RemoteFlow.Core.MacStream;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.P2p;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Core.Vmware;
using RemoteFlow.Infrastructure;
using RemoteFlow.Infrastructure.Data;
using RemoteFlow.Infrastructure.Logging;
using RemoteFlow.Infrastructure.Mac.Acceleration;
using RemoteFlow.Infrastructure.Mac.Security;
using RemoteFlow.Infrastructure.Mac.Tunnels;
using RemoteFlow.Infrastructure.Security;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Infrastructure.Sync;
using RemoteFlow.Infrastructure.Tunnels;
using RemoteFlow.Infrastructure.Updates;
using RemoteFlow.Infrastructure.Vmware;
using RemoteFlow.Presentation.Host;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Protocol.Ssh;
using RemoteFlow.Protocol.Vnc;
using AppFileTransfer = RemoteFlow.Application.FileTransfer;
using AppServices = RemoteFlow.Application.Services;

namespace RemoteFlow.App.Mac;

/// <summary>
/// macOS 客户端入口 + 组合根。DI 图与 WPF 版 <c>App.xaml.cs</c> 全面对齐，
/// 平台服务使用 AppKit / Keychain / LaunchAgent 实现。
/// </summary>
[Register("AppDelegate")]
public sealed class AppDelegate : NSApplicationDelegate
{
    internal const string IsolatedDataDirectoryVariable = "REMOTEFLOW_DATA_DIR";

    private ServiceProvider? _services;
    private ILogger<AppDelegate>? _logger;
    private MainWindowController? _mainWindow;
    private MacStatusBarService? _statusBar;

    /// <summary>「显示 / 隐藏连接列表」菜单项 —— 首页 / 凭据页无列表列时由主窗口禁用。</summary>
    internal NSMenuItem? ToggleListMenuItem { get; private set; }

    private NSMenuItem? _toggleSidebarMenuItem;
    private NSMenuItem? _screenFullScreenMenuItem;

    public override void DidFinishLaunching(NSNotification notification)
    {
        BuildMainMenu();

        try
        {
            var paths = ResolvePaths();
            var loggerFactory = LoggingSetup.Create(paths.LogFileTemplate);

            _services = BuildServiceProvider(paths, loggerFactory);
            _logger = _services.GetRequiredService<ILogger<AppDelegate>>();

            var settings = _services.GetRequiredService<AppSettings>();
            LoggingSetup.SetDebug(settings.LogLevel == AppLogLevel.Debug);
            DateTimeDisplay.Configure(settings);
            StreamDecoderRuntime.CurrentMode = settings.StreamDecoderMode;
            _services.GetRequiredService<IThemeService>().Apply(settings.Theme);
            _logger.LogInformation("RemoteFlow (macOS) 启动，数据目录 {DataDirectory}", paths.DataDirectory);

            InitializeDatabase(_services);

            var startHidden = Environment.GetCommandLineArgs().Contains(MacLaunchOnStartupService.StartupArgument);
            _mainWindow = new MainWindowController(_services);
            _statusBar = new MacStatusBarService(_mainWindow, _services);

            if (!startHidden)
            {
                _mainWindow.Window.MakeKeyAndOrderFront(null);
                NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
            }

            SeedTagsInBackground(_services);
            // 延后到首帧消息循环之后再解析云同步与更新服务，避免阻塞主窗口首次绘制。
            var sp = _services;
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    sp.GetRequiredService<CloudSyncAutoRunner>().Start(TimeSpan.FromMinutes(3));
                    sp.GetRequiredService<UpdateViewModel>()
                        .StartAutomaticChecks(sp.GetRequiredService<IUiTimerFactory>());
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "延后启动后台同步/更新服务失败");
                }
            });
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex, "应用启动失败");
            new NSAlert
            {
                MessageText = "RemoteFlow 启动失败",
                InformativeText = ex.Message,
                AlertStyle = NSAlertStyle.Critical,
            }.RunModal();
            NSApplication.SharedApplication.Terminate(this);
        }
    }

    public override void WillTerminate(NSNotification notification)
    {
        try
        {
            var sessions = _services?.GetService<AppServices.SessionManager>();
            if (sessions is not null)
            {
                Task.Run(async () => await sessions.CloseAllAsync()).Wait(TimeSpan.FromSeconds(5));
            }
        }
        catch { }

        try
        {
            var accel = _services?.GetService<IAccelerationService>();
            if (accel is not null)
            {
                Task.Run(async () => await accel.StopAsync()).Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch { }

        try
        {
            var p2p = _services?.GetService<AppServices.P2pCoordinatorService>();
            if (p2p is not null)
            {
                Task.Run(async () => await p2p.DisposeAsync()).Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch { }

        _statusBar?.Dispose();
        _services?.GetService<CloudSyncAutoRunner>()?.Dispose();

        try
        {
            if (_services is not null)
            {
                Task.Run(async () => await _services.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
            }
        }
        catch { }

        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        catch { }

        LoggingSetup.Shutdown();
    }

    public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender)
    {
        var settings = _services?.GetService<AppSettings>();
        return settings?.CloseBehavior != WindowCloseBehavior.MinimizeToTray;
    }

    public override bool ApplicationShouldHandleReopen(NSApplication sender, bool hasVisibleWindows)
    {
        if (!hasVisibleWindows)
        {
            _mainWindow?.ShowAndActivate();
        }
        return true;
    }

    // ── 原生菜单栏 ───────────────────────────────────────────────

    private void BuildMainMenu()
    {
        var menubar = new NSMenu();

        var appItem = new NSMenuItem();
        menubar.AddItem(appItem);
        var appMenu = new NSMenu();
        appItem.Submenu = appMenu;
        appMenu.AddItem(new NSMenuItem("关于 RemoteFlow", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.OpenAbout()));
        appMenu.AddItem(NSMenuItem.SeparatorItem);
        appMenu.AddItem(new NSMenuItem("设置…", ",", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.OpenSettings()));
        appMenu.AddItem(NSMenuItem.SeparatorItem);
        appMenu.AddItem(new NSMenuItem("退出 RemoteFlow", "q",
            (_, _) => NSApplication.SharedApplication.Terminate(null)));

        var fileItem = new NSMenuItem();
        menubar.AddItem(fileItem);
        var fileMenu = new NSMenu("文件");
        fileItem.Submenu = fileMenu;
        fileMenu.AddItem(new NSMenuItem("新建连接…", "n", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.BeginNewConnection()));
        fileMenu.AddItem(new NSMenuItem("命令面板…", "k", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.OpenCommandPalette()));
        fileMenu.AddItem(NSMenuItem.SeparatorItem);
        fileMenu.AddItem(new NSMenuItem("断开会话", "w", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.DisconnectCurrentSession())
        {
            KeyEquivalentModifierMask = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask,
        });

        var editItem = new NSMenuItem();
        menubar.AddItem(editItem);
        var editMenu = new NSMenu("编辑");
        editItem.Submenu = editMenu;
        editMenu.AddItem(new NSMenuItem("剪切", "x") { Action = new ObjCRuntime.Selector("cut:") });
        editMenu.AddItem(new NSMenuItem("拷贝", "c") { Action = new ObjCRuntime.Selector("copy:") });
        editMenu.AddItem(new NSMenuItem("粘贴", "v") { Action = new ObjCRuntime.Selector("paste:") });
        editMenu.AddItem(new NSMenuItem("全选", "a") { Action = new ObjCRuntime.Selector("selectAll:") });
        editMenu.AddItem(NSMenuItem.SeparatorItem);
        editMenu.AddItem(new NSMenuItem("搜索连接…", "f", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.FocusSearch()));

        var viewItem = new NSMenuItem();
        menubar.AddItem(viewItem);
        var viewMenu = new NSMenu("显示");
        viewItem.Submenu = viewMenu;
        viewMenu.Delegate = new ViewMenuDelegate(this);
        _toggleSidebarMenuItem = new NSMenuItem("显示 / 隐藏边栏", "s", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.ToggleSidebarPane())
        {
            KeyEquivalentModifierMask = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask,
        };
        viewMenu.AddItem(_toggleSidebarMenuItem);
        viewMenu.AutoEnablesItems = false;
        ToggleListMenuItem = new NSMenuItem("显示 / 隐藏连接资源与列表", "l", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.ToggleListPane())
        {
            KeyEquivalentModifierMask = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask,
        };
        viewMenu.AddItem(ToggleListMenuItem);
        viewMenu.AddItem(NSMenuItem.SeparatorItem);
        _screenFullScreenMenuItem = new NSMenuItem("进入 / 退出全屏", "f", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.ToggleScreenFullScreen())
        {
            KeyEquivalentModifierMask = NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask,
        };
        viewMenu.AddItem(_screenFullScreenMenuItem);

        var windowItem = new NSMenuItem();
        menubar.AddItem(windowItem);
        var windowMenu = new NSMenu("窗口");
        windowItem.Submenu = windowMenu;
        windowMenu.AddItem(new NSMenuItem("最小化", "m") { Action = new ObjCRuntime.Selector("performMiniaturize:") });
        windowMenu.AddItem(new NSMenuItem("缩放") { Action = new ObjCRuntime.Selector("performZoom:") });
        NSApplication.SharedApplication.WindowsMenu = windowMenu;

        var helpItem = new NSMenuItem();
        menubar.AddItem(helpItem);
        var helpMenu = new NSMenu("帮助");
        helpItem.Submenu = helpMenu;
        helpMenu.AddItem(new NSMenuItem("RemoteFlow 帮助与快捷键", "?", (_, _) =>
            (NSApplication.SharedApplication.Delegate as AppDelegate)?._mainWindow?.OpenHelp()));

        NSApplication.SharedApplication.MainMenu = menubar;
    }

    private void RefreshViewMenuTitles()
    {
        if (_mainWindow is not { } w) return;

        if (_toggleSidebarMenuItem is { } sidebar)
            sidebar.Title = w.IsSidebarCollapsed ? "显示边栏" : "隐藏边栏";

        if (_screenFullScreenMenuItem is { } full)
            full.Title = w.IsNativeFullScreen ? "退出全屏" : "进入全屏";

        if (ToggleListMenuItem is { } list)
        {
            list.Enabled = w.IsListApplicable;
            list.Title = w.IsListVisible ? "隐藏连接资源与列表" : "显示连接资源与列表";
        }
    }

    private sealed class ViewMenuDelegate(AppDelegate owner) : NSMenuDelegate
    {
        public override void MenuWillOpen(NSMenu menu) => owner.RefreshViewMenuTitles();
    }

    // ── 路径与 DI ────────────────────────────────────────────────

    private static AppPaths ResolvePaths()
    {
        var isolated = Environment.GetEnvironmentVariable(IsolatedDataDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(isolated))
        {
            return new AppPaths(isolated);
        }

        return new AppPaths();
    }

    private static void InitializeDatabase(IServiceProvider services)
    {
        services.GetRequiredService<RemoteFlowDatabase>().Initialize();
    }

    private static void SeedTagsInBackground(IServiceProvider services)
        => Task.Run(async () =>
        {
            try
            {
                await services.GetRequiredService<DefaultGroupResolver>().ResolveDefaultAsync();
            }
            catch { }

            try
            {
                var tags = services.GetRequiredService<ITagRepository>();
                if ((await tags.GetAllAsync()).Count == 0)
                {
                    foreach (var (name, color) in new[]
                             { ("生产", "#C42B1C"), ("测试", "#9D5D00"), ("开发", "#0F7B0F") })
                    {
                        await tags.AddAsync(new Tag { Name = name, Color = color });
                    }
                }
            }
            catch { }
        });

    private static ServiceProvider BuildServiceProvider(AppPaths paths, ILoggerFactory loggerFactory)
    {
        var services = new ServiceCollection();

        services.AddSingleton(loggerFactory);
        services.AddLogging();
        services.AddSingleton(paths);

        services.AddSingleton(sp => new JsonSettingsStore(
            paths.SettingsPath, sp.GetRequiredService<ILogger<JsonSettingsStore>>()));
        services.AddSingleton(sp => sp.GetRequiredService<JsonSettingsStore>().Load());

        services.AddSingleton(sp => new RemoteFlowDatabase(
            paths.DatabasePath, sp.GetRequiredService<ILogger<RemoteFlowDatabase>>()));

        services.AddSingleton<IConnectionRepository, SqliteConnectionRepository>();
        services.AddSingleton<IGroupRepository, SqliteGroupRepository>();
        services.AddSingleton<ITagRepository, SqliteTagRepository>();
        services.AddSingleton<ICredentialRepository, SqliteCredentialRepository>();
        services.AddSingleton<IHistoryRepository, SqliteHistoryRepository>();
        services.AddSingleton<IHostKeyRepository, SqliteHostKeyRepository>();

        services.AddSingleton<ICredentialVault>(sp => new KeychainCredentialVault(
            sp.GetRequiredService<ILogger<KeychainCredentialVault>>()));

        services.AddSingleton<AppServices.ConnectionService>();
        services.AddSingleton<AppServices.GroupService>();
        services.AddSingleton<AppServices.CredentialService>();
        services.AddSingleton<AppServices.RememberedCredentialService>();
        services.AddSingleton<AppServices.ConnectionSearchService>();
        services.AddSingleton<PresenceProbeService>();
        services.AddSingleton<IWakeOnLanSender, RemoteFlow.Infrastructure.Network.WakeOnLanSender>();
        services.AddSingleton<RemoteFlow.Application.Import.ConnectionImportService>();
        services.AddSingleton<AppServices.ImportExportService>();
        services.AddSingleton<AppServices.CredentialBackupService>();
        services.AddSingleton<LocalBackupService>();
        services.AddSingleton<LocalDataWiper>();

        // 加速与 MacStream 密钥存储（先注册，供 AddCloudSync 里的同步源消费）
        services.AddSingleton<IAccelerationSecretStore, VaultAccelerationSecretStore>();
        services.AddSingleton<IMacStreamSecretStore, VaultMacStreamSecretStore>();

        services.AddCloudSync();
        services.AddSingleton<ISessionRouteFactory, SshJumpRouteFactory>();

        // 反向隧道（macOS LaunchAgent + OpenSSH）
        services.AddSingleton<ITunnelStore>(_ => new JsonTunnelStore(paths.TunnelsPath));
        services.AddSingleton<IRemoteShellFactory, SshRemoteShellFactory>();
        services.AddSingleton<ILocalTunnelHost, MacTunnelHost>();
        services.AddSingleton<RemoteFlow.Application.Tunnels.TunnelDeploymentService>();

        // 网络加速（Hysteria2）
        services.AddSingleton<IAccelerationConfigBuilder, MacAccelerationConfigBuilder>();
        services.AddSingleton<IAccelerationEngine, MacAccelerationEngine>();
        services.AddSingleton<IAccelerationSystemProxy, MacAccelerationSystemProxy>();
        services.AddSingleton<IAccelerationDeployer>(sp => new AppServices.SshAccelerationDeployer(
            sp.GetRequiredService<IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshAccelerationDeployer>>()));
        services.AddSingleton<IAccelerationService, AppServices.AccelerationService>();

        // Mac 高速画面
        services.AddSingleton<IMacStreamDeployer>(sp => new AppServices.SshMacStreamDeployer(
            sp.GetRequiredService<IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshMacStreamDeployer>>()));
        services.AddSingleton<IMacStreamService>(sp => new AppServices.MacStreamService(
            sp.GetRequiredService<IMacStreamDeployer>(),
            sp.GetRequiredService<IMacStreamSecretStore>(),
            sp.GetRequiredService<AppServices.CredentialService>(),
            sp.GetRequiredService<AppServices.ConnectionService>(),
            sp.GetRequiredService<AppServices.SessionRouteResolver>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.MacStreamService>>(),
            sp.GetService<RemoteFlow.Core.Cloud.ISyncChangeTracker>(),
            sp.GetService<AppsCloudClient>(),
            sp.GetService<RemoteFlow.Core.Cloud.IVaultKeyStore>(),
            sp.GetService<IP2pVaultContextProvider>(),
            sp.GetService<AppSettings>(),
            sp.GetService<IP2pService>()));

        // P2P 点对点直连 + 自有中继 SSH 一键部署
        services.AddSingleton<IP2pRelayDeployer>(sp => new AppServices.SshP2pRelayDeployer(
            sp.GetRequiredService<IRemoteShellFactory>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetRequiredService<ILogger<AppServices.SshP2pRelayDeployer>>()));
        services.AddSingleton<AppServices.P2pCoordinatorService>(sp => new AppServices.P2pCoordinatorService(
            sp.GetRequiredService<IP2pSignalingClient>(),
            sp.GetRequiredService<IP2pVaultContextProvider>(),
            sp.GetRequiredService<IP2pRelaySecretStore>(),
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<JsonSettingsStore>(),
            sp.GetRequiredService<AppServices.CredentialService>(),
            () => sp.GetRequiredService<AppServices.SessionRouteResolver>(),
            sp.GetRequiredService<IP2pRelayDeployer>(),
            sp.GetRequiredService<ISshHostKeyPolicy>(),
            sp.GetRequiredService<ISshInteractiveAuthPrompt>(),
            sp.GetService<RemoteFlow.Core.Cloud.ISyncChangeTracker>(),
            sp.GetRequiredService<ILogger<AppServices.P2pCoordinatorService>>()));
        services.AddSingleton<IP2pService>(sp => sp.GetRequiredService<AppServices.P2pCoordinatorService>());
        services.AddSingleton<IP2pRouteFactory>(sp => sp.GetRequiredService<AppServices.P2pCoordinatorService>());

        services.AddSingleton<AppServices.SessionRouteResolver>();
        services.AddSingleton<ISshHostKeyPolicy, InteractiveSshHostKeyPolicy>();
        services.AddSingleton<ISshInteractiveAuthPrompt, InteractiveSshAuthPrompt>();
        services.AddSingleton<AppServices.SessionManager>();

        // 协议 Provider
        services.AddSingleton<IConnectionProvider, SshConnectionProvider>();
        services.AddSingleton<IConnectionProvider, VncConnectionProvider>();
        services.AddSingleton<IConnectionProvider, RemoteFlow.Protocol.Rdp.Mac.RdpConnectionProvider>();
        services.AddSingleton<ISessionKindProvider, WinStreamSessionProvider>();
        services.AddSingleton<ISessionKindProvider, WinStreamTunnelSessionProvider>();

        // VMware ESXi / vCenter
        services.AddSingleton<IVmwareSourceRepository, SqliteVmwareSourceRepository>();
        services.AddSingleton<IVmwareConnector, VmwareConnector>();
        services.AddSingleton<VmwareService>();

        // 文件传输（SFTP + 原生 P2P 独立文件通道）
        services.AddSingleton<IRemoteFileSystemFactory, SftpFileSystemFactory>();
        services.AddSingleton<IRemoteFileSystemFactory, RemoteFlow.P2p.P2pFileSystemFactory>();
        services.AddSingleton<AppFileTransfer.IFileTransferConnector, AppFileTransfer.FileTransferConnector>();

        services.AddSingleton<DefaultGroupResolver>();

        // 平台服务（AppKit）
        services.AddSingleton<IUiDispatcher, AppKitUiDispatcher>();
        services.AddSingleton<IUiTimerFactory, AppKitUiTimerFactory>();
        services.AddSingleton<IThemeService, AppKitThemeService>();
        services.AddSingleton<ILaunchOnStartupService, MacLaunchOnStartupService>();
        services.AddSingleton<AppKitDialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<AppKitDialogService>());
        services.AddSingleton<ITunnelDialogService>(sp => sp.GetRequiredService<AppKitDialogService>());

        // 应用内更新（GitHub Releases macOS DMG）
        var archSuffix = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "macos-arm64.dmg"
            : "macos-x64.dmg";
        var appVersion = NSBundle.MainBundle.InfoDictionary?["CFBundleShortVersionString"]?.ToString()
            ?? typeof(AppDelegate).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        services.AddSingleton<IUpdateService>(_ => new GitHubUpdateService(
            GitHubUpdateService.CreateHttpClient(appVersion),
            archSuffix));
        services.AddSingleton<IUpdateInstaller, MacUpdateInstaller>();
        services.AddSingleton<UpdateViewModel>();

        // 共享 ViewModel
        services.AddSingleton<HomePageViewModel>();
        services.AddSingleton<ConnectionsPageViewModel>();
        services.AddSingleton<CredentialsPageViewModel>();
        services.AddSingleton<VmwarePageViewModel>();
        services.AddSingleton<TunnelsPageViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<CloudSyncViewModel>();
        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }
}
