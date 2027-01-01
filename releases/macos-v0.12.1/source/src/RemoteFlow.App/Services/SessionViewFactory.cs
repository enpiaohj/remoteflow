using System.Windows;
using Microsoft.Extensions.Logging;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.App.Views.Sessions;
using RemoteFlow.Core.Models;
using RemoteFlow.Protocol.Rdp;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Protocol.Vnc;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Services;

/// <summary>
/// 按协议创建对应的会话宿主视图。
/// <para>
/// 存在的意义：会话视图由 XAML 触发创建，无法走构造注入，
/// 因此把依赖集中到本工厂，视图侧只需要一次工厂调用。
/// </para>
/// </summary>
public interface ISessionViewFactory
{
    /// <summary>为会话创建承载视图。协议不受支持时返回一个说明性占位视图。</summary>
    FrameworkElement Create(SessionTabViewModel tab);
}

public sealed class SessionViewFactory(
    AppSettings settings,
    ThemeService theme,
    IDialogService dialogs,
    ILoggerFactory loggerFactory,
    JsonSettingsStore settingsStore) : ISessionViewFactory
{
    public FrameworkElement Create(SessionTabViewModel tab) => tab.Session switch
    {
        RdpSession rdp => new RdpSessionView(rdp, tab, loggerFactory.CreateLogger<RdpSessionView>()),

        WinStreamSession winStream => new WinStreamSessionView(
            winStream,
            tab,
            dialogs,
            loggerFactory.CreateLogger<WinStreamSessionView>(),
            openStandardRdpFallback: profile =>
            {
                if (System.Windows.Application.Current?.MainWindow?.DataContext is MainViewModel main)
                    main.ConnectionsPage.OpenStandardRdpForProfile(profile);
            }),

        // SSH 与 PowerShell 远程都是字节流终端，共用一个视图。
        ITerminalSession terminal => new TerminalSessionView(
            terminal, tab, settings, theme, dialogs, loggerFactory.CreateLogger<TerminalSessionView>(), settingsStore),

        VncSession vnc => new VncSessionView(
            vnc,
            tab,
            dialogs,
            loggerFactory.CreateLogger<VncSessionView>(),
            detectMacStreamAsync: (profile, ct) =>
                System.Windows.Application.Current?.MainWindow?.DataContext is MainViewModel main
                    ? main.ConnectionsPage.TryDetectRemoteMacStreamSilentlyAsync(profile, ct)
                    : Task.FromResult<RemoteFlow.Core.MacStream.MacStreamProbeStatus?>(null),
            adoptAndSwitchMacStreamAsync: (sessionId, profile) =>
                System.Windows.Application.Current?.MainWindow?.DataContext is MainViewModel main
                    ? main.SwitchVncTabToMacStreamAsync(sessionId, profile)
                    : Task.FromResult(false)),

        MacStreamSession macStream => new MacStreamSessionView(
            macStream,
            tab,
            dialogs,
            loggerFactory.CreateLogger<MacStreamSessionView>(),
            openStandardVncFallback: profile =>
            {
                if (System.Windows.Application.Current?.MainWindow?.DataContext is MainViewModel main)
                    _ = main.OpenStandardVncSessionAsync(profile);
            },
            updateMacAgentAsync: profile =>
                System.Windows.Application.Current?.MainWindow?.DataContext is MainViewModel main
                    ? main.ConnectionsPage.UpdateMacStreamForProfileAsync(profile)
                    : Task.FromResult(false)),

        _ => new System.Windows.Controls.TextBlock
        {
            Text = $"暂不支持 {tab.Protocol} 协议的会话显示。",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = System.Windows.Media.Brushes.Gray
        }
    };
}
