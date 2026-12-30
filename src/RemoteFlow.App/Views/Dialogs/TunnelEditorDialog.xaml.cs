using System.Windows;
using RemoteFlow.App.Services;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Views.Dialogs;

/// <summary>新建 / 编辑反向隧道。</summary>
public partial class TunnelEditorDialog : Window
{
    private readonly DiscardChangesGuard _discardGuard;

    private readonly TunnelEditorViewModel _viewModel;

    public TunnelEditorDialog(TunnelEditorViewModel viewModel)
    {
        InitializeComponent();
        WindowBackdrop.PrepareDialog(this);
        _discardGuard = DiscardChangesGuard.Attach(this, () => OnCancelClick(this, new RoutedEventArgs()));
        _viewModel = viewModel;
        DataContext = viewModel;
        DialogDrag.EnableWholeWindow(this);
        Loaded += (_, _) => NameBox.Focus();
    }

    public TunnelDefinition? Result { get; private set; }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Build() is { } tunnel)
        {
            Result = tunnel;
            DialogResult = true;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_discardGuard.ConfirmDiscard())
        {
            DialogResult = false;
        }
    }
}
