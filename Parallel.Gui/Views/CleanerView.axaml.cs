using Avalonia.Controls;
using Avalonia.Input;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class CleanerView : UserControl
{
    public CleanerView()
    {
        InitializeComponent();
    }

    private void OnRulePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { Tag: CleanerRuleViewModel rule } && DataContext is CleanerViewModel vm)
            vm.SelectedRule = rule;
    }
}
