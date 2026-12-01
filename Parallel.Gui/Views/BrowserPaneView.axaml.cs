using Avalonia.Controls;
using Avalonia.Input;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

public partial class BrowserPaneView : UserControl
{
    public BrowserPaneView()
    {
        InitializeComponent();
        // Whichever pane holds keyboard focus is the target for sidebar navigation.
        AddHandler(GotFocusEvent, (_, _) => (DataContext as BrowserPaneViewModel)?.Activate(), handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => (DataContext as BrowserPaneViewModel)?.Activate(),
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }
}
