using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Views;

/// <summary>
/// The list's selection is owned by the view (ListBox) and mirrored into the view model, which avoids
/// sharing one SelectionModel between recycled views when switching tabs.
/// </summary>
public partial class BrowserTabView : UserControl
{
    private BrowserTabViewModel? _vm;
    private bool _restoring;

    public BrowserTabView()
    {
        InitializeComponent();
        EntryList.SelectionChanged += (_, _) =>
        {
            if (_restoring || _vm is null || !ReferenceEquals(EntryList.ItemsSource, _vm.Entries)) return;
            _vm.SetSelection(EntryList.SelectedItems?.OfType<FileEntryViewModel>().ToList() ?? []);
        };
        EntryList.DoubleTapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: FileEntryViewModel entry })
                _vm?.OpenEntry(entry);
        };
        EntryList.AddHandler(PointerPressedEvent, OnPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.RestoreSelectionRequested -= Restore;
        _vm = DataContext as BrowserTabViewModel;
        if (_vm is null) return;

        _vm.RestoreSelectionRequested += Restore;
        var vm = _vm;
        _restoring = true;
        // Let the ItemsSource binding switch over first, then re-apply this tab's selection.
        Dispatcher.UIThread.Post(() =>
        {
            _restoring = false;
            if (ReferenceEquals(_vm, vm)) Restore(vm.SelectedEntries);
        });
    }

    private void Restore(IReadOnlyList<FileEntryViewModel> entries)
    {
        if (EntryList.SelectedItems is not { } selected) return;
        _restoring = true;
        try
        {
            selected.Clear();
            foreach (var entry in entries) selected.Add(entry);
        }
        finally
        {
            _restoring = false;
        }

        _vm?.SetSelection(entries);
        if (entries.Count > 0) EntryList.ScrollIntoView(entries[0]);
    }

    // Mouse back/forward buttons.
    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsXButton1Pressed)
        {
            _vm?.GoBackCommand.Execute(null);
            e.Handled = true;
        }
        else if (props.IsXButton2Pressed)
        {
            _vm?.GoForwardCommand.Execute(null);
            e.Handled = true;
        }
    }
}
