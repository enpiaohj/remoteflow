using System.Windows;
using System.Windows.Input;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.Core.Models;
using RemoteFlow.App.Services;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>
/// 新建 / 编辑连接对话框。首屏只放必填字段，协议专项参数收进「高级设置」折叠区。
/// </summary>
public partial class ConnectionEditorDialog : Window
{
    private readonly DiscardChangesGuard _discardGuard;

    private readonly ConnectionEditorViewModel _viewModel;
    private readonly Func<Task<IReadOnlyList<Tag>>> _manageTags;

    /// <param name="manageTags">
    /// 弹出标签管理对话框、返回最新标签列表——由 <c>DialogService</c> 注入，
    /// 这样 <see cref="ConnectionEditorViewModel"/> 本身不需要持有任何服务引用，
    /// 保持它一贯的「纯数据」构造方式（数据由 DialogService 预先取好传入）。
    /// </param>
    public ConnectionEditorDialog(ConnectionEditorViewModel viewModel, Func<Task<IReadOnlyList<Tag>>> manageTags)
    {
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);
        _discardGuard = DiscardChangesGuard.Attach(this, () => OnCancelClick(this, new RoutedEventArgs()));

        _viewModel = viewModel;
        _manageTags = manageTags;
        DataContext = viewModel;

        // 无系统标题栏：窗口任意空白处都可拖动（不止标题区，与其它对话框一致）。
        DialogDrag.EnableWholeWindow(this);

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>校验通过后的连接配置。</summary>
    public ConnectionProfile? Result { get; private set; }

    /// <summary>用户是否选择了「保存并连接」。</summary>
    public bool ConnectImmediately { get; private set; }

    /// <summary>
    /// 凭据下拉展开时从第一行开始显示：WPF 默认把已选项滚到可视区，
    /// 选中的不是第一项时，第一行「＋ 新建凭据…」会被顶出可视区，要向上滚才能看到。
    /// </summary>
    private void OnCredentialDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not System.Windows.Controls.ComboBox combo)
        {
            return;
        }

        combo.Dispatcher.BeginInvoke(() =>
        {
            if (combo.Template.FindName("PART_Popup", combo) is System.Windows.Controls.Primitives.Popup { Child: { } child }
                && FindScrollViewer(child) is { } viewer)
            {
                viewer.ScrollToTop();
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => TrySave(connect: false);

    private void OnSaveAndConnectClick(object sender, RoutedEventArgs e) => TrySave(connect: true);

    private void TrySave(bool connect)
    {
        // 校验不通过时保持对话框打开，错误提示显示在底部操作区左侧。
        if (_viewModel.Build() is not { } profile)
        {
            return;
        }

        Result = profile;
        ConnectImmediately = connect;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_discardGuard.ConfirmDiscard())
        {
            return;
        }

        DialogResult = false;
        Close();
    }

    private async void OnManageTagsClick(object sender, RoutedEventArgs e)
    {
        var latestTags = await _manageTags();
        _viewModel.RefreshAvailableTags(latestTags);
    }
}
