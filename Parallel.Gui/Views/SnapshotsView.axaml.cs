using Avalonia.Controls;
using Avalonia.Input;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class SnapshotsView : UserControl
{
    public SnapshotsView()
    {
        InitializeComponent();
    }

    private void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: SnapshotEntryRow entry } && DataContext is SnapshotsViewModel vm)
            vm.OpenEntryCommand.Execute(entry);
    }
}
