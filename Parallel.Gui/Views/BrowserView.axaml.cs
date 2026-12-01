using Avalonia.Controls;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class BrowserView : UserControl
{
    public BrowserView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is BrowserViewModel vm)
        {
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BrowserViewModel.IsSplit)) UpdateColumns(vm.IsSplit);
            };
            UpdateColumns(vm.IsSplit);
        }
    }

    // The right pane gets an equal share when visible, and no space when hidden.
    private void UpdateColumns(bool split) =>
        PaneGrid.ColumnDefinitions[2].Width = split ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
}
