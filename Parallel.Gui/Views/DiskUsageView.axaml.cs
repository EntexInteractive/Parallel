using Avalonia.Controls;
using Avalonia.Input;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class DiskUsageView : UserControl
{
    public DiskUsageView()
    {
        InitializeComponent();
        TreeList.DoubleTapped += (_, _) =>
        {
            if (DataContext is DiskUsageViewModel { SelectedRow: { } row }) row.ToggleCommand.Execute(null);
        };
        TreeList.KeyDown += OnTreeKeyDown;
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not DiskUsageViewModel { SelectedRow: { } row } vm) return;
        switch (e.Key)
        {
            case Key.Right when !row.IsExpanded && row.HasChildren:
                vm.Expand(row);
                e.Handled = true;
                break;
            case Key.Left when row.IsExpanded:
                vm.Collapse(row);
                e.Handled = true;
                break;
            case Key.Delete:
                vm.DeleteSelectedCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }
}
