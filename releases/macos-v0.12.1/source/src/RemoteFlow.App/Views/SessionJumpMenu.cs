using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views;

/// <summary>点“N 个会话”：只有一个就直接切过去，多个时弹出列表挑选。</summary>
internal static class SessionJumpMenu
{
    public static void Show(FrameworkElement anchor)
    {
        if (Window.GetWindow(anchor)?.DataContext is not MainViewModel main)
        {
            return;
        }

        var sessions = main.Tabs.OfType<SessionTabViewModel>().ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        if (sessions.Count == 1)
        {
            main.SelectedTab = sessions[0];
            return;
        }

        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var session in sessions)
        {
            var item = new MenuItem { Header = $"{session.TabTitle} · {session.KindBadge}" };
            item.Click += (_, _) => main.SelectedTab = session;
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}
