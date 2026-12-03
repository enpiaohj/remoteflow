using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using RemoteFlow.Presentation.Host;

namespace RemoteFlow.App.Services;

/// <summary>任何右键 / 快捷菜单打开期间置位 <see cref="UiHold"/>，让后台刷新暂缓重建列表。</summary>
public static class ContextMenuHold
{
    private static readonly ConditionalWeakTable<ContextMenu, object> Open = [];
    private static bool _registered;

    public static void Register()
    {
        if (_registered)
        {
            return;
        }

        _registered = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(OnOpened));
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent, new RoutedEventHandler(OnClosed));
    }

    private static void OnOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && Open.TryAdd(menu, menu))
        {
            UiHold.Enter();
        }
    }

    private static void OnClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && Open.Remove(menu))
        {
            UiHold.Exit();
        }
    }
}
