using Avalonia.Controls;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class DuplicatesView : UserControl
{
    public DuplicatesView()
    {
        InitializeComponent();
        ResultList.DoubleTapped += (_, _) =>
        {
            if (DataContext is DuplicatesViewModel vm && ResultList.SelectedItem is DuplicateFileViewModel file)
                vm.OpenFileCommand.Execute(file);
        };
    }
}
