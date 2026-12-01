using Avalonia.Controls;
using Avalonia.Layout;

namespace Parallel.Gui.Services;

public partial interface IDialogService
{
    /// <summary>Lets the user pick one of <paramref name="options"/>. Returns its index, or null if cancelled.</summary>
    Task<int?> ChooseAsync(string title, string message, IReadOnlyList<string> options, string confirmText, int selected = 0);
}

public sealed partial class DialogService
{
    public async Task<int?> ChooseAsync(string title, string message, IReadOnlyList<string> options, string confirmText, int selected = 0)
    {
        if (options.Count == 0) return null;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(message));
        var list = new ListBox
        {
            ItemsSource = options,
            SelectedIndex = Math.Clamp(selected, 0, options.Count - 1),
            MaxHeight = 320,
            MinWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        panel.Children.Add(list);

        int? result = null;
        var window = CreateWindow(title, panel);
        list.DoubleTapped += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            result = list.SelectedIndex;
            window.Close();
        };
        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), (confirmText, true, () =>
        {
            if (list.SelectedIndex >= 0) result = list.SelectedIndex;
            window.Close();
        })));
        await ShowAsync(window);
        return result;
    }
}
