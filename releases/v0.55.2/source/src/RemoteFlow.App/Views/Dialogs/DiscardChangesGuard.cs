using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>
/// 编辑类对话框的“放弃更改”保护：没有改过内容时 Esc / 取消 / 关闭直接退出；
/// 改过内容后先询问，选“继续编辑”则留在对话框里。
/// <para>
/// 不能给取消按钮设 <c>IsCancel</c>：WPF 在按钮的 Click 处理完之后还会无条件关闭窗口，
/// 处理程序里“拒绝关闭”不起作用。所以 Esc 由这里接管，再走和取消按钮同一个处理程序。
/// </para>
/// <para>
/// “改过”只认用户在控件上的操作（输入、选择、勾选），不看视图模型属性变化——
/// 对话框打开后视图模型还会异步填充列表、联动计算默认值，那些不算用户编辑。
/// 页签切换也不算。
/// </para>
/// </summary>
internal sealed class DiscardChangesGuard
{
    private readonly Window _window;
    private bool _tracking;
    private bool _confirmed;

    private DiscardChangesGuard(Window window) => _window = window;

    public bool IsDirty { get; private set; }

    /// <param name="window">要保护的对话框。</param>
    /// <param name="requestCancel">Esc 时执行的取消动作，应与“取消”按钮的处理程序相同。</param>
    public static DiscardChangesGuard Attach(Window window, Action requestCancel)
    {
        var guard = new DiscardChangesGuard(window);
        window.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(guard.OnChanged), true);
        window.AddHandler(PasswordBox.PasswordChangedEvent, new RoutedEventHandler(guard.OnChanged), true);
        window.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(guard.OnChanged), true);
        window.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(guard.OnChanged), true);
        window.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(guard.OnChanged), true);
        window.PreviewKeyDown += (_, e) =>
        {
            // 下拉框展开时 Esc 只收起下拉框。
            if (e.Key == Key.Escape && !e.Handled && !IsInsideOpenDropDown(e.OriginalSource))
            {
                e.Handled = true;
                requestCancel();
            }
        };
        window.Closing += guard.OnClosing;
        // 初始填充与初始焦点完成之后才开始记录。
        window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(
            () => guard._tracking = true, System.Windows.Threading.DispatcherPriority.ContextIdle);
        return guard;
    }

    /// <summary>可以关闭吗？有改动时询问用户；同意后本次关闭不再重复询问。</summary>
    public bool ConfirmDiscard()
    {
        if (!IsDirty || _confirmed)
        {
            return true;
        }

        if (MessageDialog.ShowConfirm(
                _window, "放弃更改？", "你修改了内容，关闭后这些更改不会保存。", "放弃更改", isDanger: true, cancelText: "继续编辑"))
        {
            _confirmed = true;
            return true;
        }

        return false;
    }

    private static bool IsInsideOpenDropDown(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = LogicalOrVisualParent(node))
        {
            if (node is ComboBox { IsDropDownOpen: true })
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? LogicalOrVisualParent(DependencyObject node)
        => (node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : null)
            ?? LogicalTreeHelper.GetParent(node);

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_tracking || e.OriginalSource is TabControl || e.OriginalSource is not UIElement source)
        {
            return;
        }

        // 只有用户正在操作的控件才算：焦点在其中，或鼠标正指着它。
        if (source.IsKeyboardFocusWithin || source.IsMouseOver)
        {
            IsDirty = true;
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 点“保存”（true）与已确认的取消（false）都设过 DialogResult，不再询问；
        // 这里只拦标题栏关闭、Alt+F4 这类没有经过取消按钮的关闭。
        if (_window.DialogResult is not null)
        {
            return;
        }

        if (!ConfirmDiscard())
        {
            e.Cancel = true;
        }
    }
}
