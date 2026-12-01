using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Parallel.Core.Files.Cleaning;
using Parallel.Core.Files.Operations;

namespace Parallel.Gui.Services;

public partial interface IDialogService
{
    /// <returns>The chosen delete mode, or null if cancelled.</returns>
    Task<DeleteMode?> ConfirmDeleteAsync(string title, string message, DeleteMode defaultMode, bool allowModeChoice = true);

    Task<string?> PromptTextAsync(string title, string message, string initialText);
    Task<(ConflictResolution Resolution, bool ApplyToAll)> ResolveConflictAsync(ConflictInfo conflict);
    Task<string?> PickFolderAsync(string title);
    Task ShowMessageAsync(string title, string message);
    Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger = false);

    /// <summary>
    /// Shows the add/edit dialog for a cleaner location. <paramref name="trustedPaths"/> are a preset's
    /// default folders, which skip the safety check. Returns null if cancelled.
    /// </summary>
    Task<CleanerLocationEdit?> EditCleanerLocationAsync(CleanerLocation current, string title,
        IReadOnlyCollection<string> trustedPaths, bool canReset);
}

/// <summary>Result of the cleaner location dialog: either new settings, or "reset to default".</summary>
public sealed record CleanerLocationEdit(CleanerLocation? Location, bool ResetToDefault);

/// <summary>Small modal dialogs built in code so they need no XAML of their own.</summary>
public sealed partial class DialogService : IDialogService
{
    public static string TrashName => OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";

    private static Window? Owner =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public async Task<DeleteMode?> ConfirmDeleteAsync(string title, string message, DeleteMode defaultMode,
        bool allowModeChoice = true)
    {
        var trash = new RadioButton { Content = $"Move to {TrashName}", GroupName = "mode", IsChecked = defaultMode == DeleteMode.Trash };
        var permanent = new RadioButton
        {
            Content = "Delete permanently (cannot be undone)", GroupName = "mode",
            IsChecked = defaultMode == DeleteMode.Permanent,
        };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(message));
        if (allowModeChoice)
        {
            panel.Children.Add(trash);
            panel.Children.Add(permanent);
        }

        DeleteMode? result = null;
        var window = CreateWindow(title, panel);
        panel.Children.Add(Buttons(
            ("Cancel", false, () => window.Close()),
            ("Delete", true, () =>
            {
                result = !allowModeChoice ? defaultMode : permanent.IsChecked == true ? DeleteMode.Permanent : DeleteMode.Trash;
                window.Close();
            })));

        await ShowAsync(window);
        return result;
    }

    public async Task<string?> PromptTextAsync(string title, string message, string initialText)
    {
        var box = new TextBox { Text = initialText, MinWidth = 360 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(message));
        panel.Children.Add(box);

        string? result = null;
        var window = CreateWindow(title, panel);
        void Accept()
        {
            result = box.Text;
            window.Close();
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Accept();
        };
        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), ("OK", true, Accept)));

        window.Opened += (_, _) =>
        {
            box.Focus();
            // Select the name without its extension, like most file managers.
            var dot = initialText.LastIndexOf('.');
            box.SelectionStart = 0;
            box.SelectionEnd = dot > 0 ? dot : initialText.Length;
        };

        await ShowAsync(window);
        return result;
    }

    public async Task<(ConflictResolution Resolution, bool ApplyToAll)> ResolveConflictAsync(ConflictInfo conflict)
    {
        var applyAll = new CheckBox { Content = "Do this for all remaining conflicts" };
        var panel = new StackPanel { Spacing = 12 };
        var kind = conflict.IsDirectory ? "folder" : "file";
        panel.Children.Add(Text(
            $"A {kind} named \"{Path.GetFileName(conflict.DestinationPath)}\" already exists in\n{Path.GetDirectoryName(conflict.DestinationPath)}"));
        panel.Children.Add(applyAll);

        var result = ConflictResolution.Cancel;
        var window = CreateWindow("Item already exists", panel);
        Action Choose(ConflictResolution r) => () =>
        {
            result = r;
            window.Close();
        };
        panel.Children.Add(Buttons(
            ("Cancel", false, Choose(ConflictResolution.Cancel)),
            ("Skip", false, Choose(ConflictResolution.Skip)),
            ("Keep both", false, Choose(ConflictResolution.KeepBoth)),
            (conflict.IsDirectory ? "Merge" : "Replace", true, Choose(ConflictResolution.Overwrite))));

        await ShowAsync(window);
        return (result, applyAll.IsChecked == true);
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (Owner is not { } owner) return null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger = false)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(message));
        bool result = false;
        var window = CreateWindow(title, panel);
        var buttons = Buttons(("Cancel", false, () => window.Close()), (confirmText, true, () =>
        {
            result = true;
            window.Close();
        }));
        if (danger && buttons.Children[^1] is Button confirm)
        {
            confirm.Classes.Remove("primary");
            confirm.Classes.Add("danger");
        }
        panel.Children.Add(buttons);
        await ShowAsync(window);
        return result;
    }

    public async Task<CleanerLocationEdit?> EditCleanerLocationAsync(CleanerLocation current, string title,
        IReadOnlyCollection<string> trustedPaths, bool canReset)
    {
        var name = new TextBox { Text = current.Name, PlaceholderText = "e.g. Game screenshots cache" };
        var description = new TextBox { Text = current.Description, PlaceholderText = "Optional, shown under the title" };
        var paths = new TextBox
        {
            Text = string.Join(Environment.NewLine, current.Paths),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 96,
            VerticalContentAlignment = VerticalAlignment.Top,
            PlaceholderText = "One folder per line",
        };
        var browse = new Button { Content = "Add folder…", HorizontalAlignment = HorizontalAlignment.Left };
        var age = new NumericUpDown
        {
            Value = (decimal)current.MinAgeDays, Minimum = 0, Maximum = 3650, Increment = 1, FormatString = "0.##",
            Width = 140, HorizontalAlignment = HorizontalAlignment.Left,
        };
        var subfolders = new CheckBox { Content = "Include subfolders", IsChecked = current.IncludeSubfolders };
        var error = ErrorLine();

        var panel = new StackPanel { Spacing = 6, Width = 540 };
        panel.Children.Add(Text("Everything in these folders that matches the age filter is cleaned. Only use folders whose contents are safe to delete."));
        panel.Children.Add(Field("Title"));
        panel.Children.Add(name);
        panel.Children.Add(Field("Description"));
        panel.Children.Add(description);
        panel.Children.Add(Field("Folders"));
        panel.Children.Add(paths);
        panel.Children.Add(Hint("One per line. A * matches any folder name, e.g. ...\\User Data\\*\\Cache for every browser profile."));
        panel.Children.Add(browse);
        panel.Children.Add(Field("Only files not modified for at least (days, 0 = all files)"));
        panel.Children.Add(age);
        panel.Children.Add(subfolders);
        panel.Children.Add(error);

        CleanerLocationEdit? result = null;
        var window = CreateWindow(title, panel);

        browse.Click += async (_, _) =>
        {
            var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose a folder to clean",
                AllowMultiple = false,
            });
            if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } picked) return;
            var existing = (paths.Text ?? string.Empty).TrimEnd();
            paths.Text = existing.Length == 0 ? picked : existing + Environment.NewLine + picked;
            if (string.IsNullOrWhiteSpace(name.Text)) name.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(picked));
        };

        List<string> PathLines() => (paths.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        void Save()
        {
            var lines = PathLines();
            var problem = string.IsNullOrWhiteSpace(name.Text)
                ? "Give the location a title."
                : CleanerPathGuard.ValidateAll(lines, trustedPaths);
            if (problem is not null)
            {
                error.Text = problem;
                error.IsVisible = true;
                return;
            }

            result = new CleanerLocationEdit(new CleanerLocation
            {
                Id = current.Id,
                Name = name.Text!.Trim(),
                Description = description.Text?.Trim() ?? string.Empty,
                Paths = lines,
                MinAgeDays = (double)(age.Value ?? 0),
                IncludeSubfolders = subfolders.IsChecked == true,
            }, ResetToDefault: false);
            window.Close();
        }

        var buttons = Buttons(("Cancel", false, () => window.Close()), ("Save", true, Save));
        if (canReset)
        {
            var reset = new Button { Content = "Reset to default", MinWidth = 88 };
            reset.Classes.Add("ghost");
            reset.Click += (_, _) =>
            {
                result = new CleanerLocationEdit(null, ResetToDefault: true);
                window.Close();
            };
            buttons.Children.Insert(0, reset);
        }
        panel.Children.Add(buttons);

        window.Opened += (_, _) => name.Focus();
        await ShowAsync(window);
        return result;
    }

    /// <summary>Label above a field; same look as <c>TextBlock.field-label</c> on the pages.</summary>
    private static TextBlock Field(string label) => new()
    {
        Text = label, Margin = new Thickness(0, 8, 0, 0), Classes = { "field-label" },
    };

    /// <summary>Secondary explanation under a field or message.</summary>
    private static TextBlock Hint(string text)
    {
        var hint = Text(text);
        hint.Classes.Add("muted");
        hint.Classes.Add("small");
        return hint;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var panel = new StackPanel { Spacing = 12 };
        var scroll = new ScrollViewer { MaxHeight = 400, Content = Text(message) };
        panel.Children.Add(scroll);
        var window = CreateWindow(title, panel);
        panel.Children.Add(Buttons(("OK", true, () => window.Close())));
        await ShowAsync(window);
    }

    private static Window CreateWindow(string title, Control content)
    {
        if (content is Panel panel)
            panel.Children.Insert(0, new TextBlock { Text = title, Classes = { "dialog-title" } });
        return CreateWindowCore(title, content);
    }

    private static Window CreateWindowCore(string title, Control content) => new()
    {
        Title = title,
        Content = new Border { Padding = new Thickness(24, 20), Child = content },
        SizeToContent = SizeToContent.WidthAndHeight,
        MinWidth = 380,
        MaxWidth = 640,
        CanResize = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
    };

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 580 };

    private static StackPanel Buttons(params (string Text, bool IsDefault, Action OnClick)[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };
        foreach (var (text, isDefault, onClick) in buttons)
        {
            var button = new Button { Content = text, MinWidth = 88, IsDefault = isDefault, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (isDefault) button.Classes.Add(text.StartsWith("Delete", StringComparison.Ordinal) ? "danger" : "primary");
            button.Click += (_, _) => onClick();
            row.Children.Add(button);
        }
        return row;
    }

    private static Task ShowAsync(Window window) =>
        Owner is { } owner ? window.ShowDialog(owner) : ShowStandalone(window);

    private static Task ShowStandalone(Window window)
    {
        var tcs = new TaskCompletionSource();
        window.Closed += (_, _) => tcs.TrySetResult();
        window.Show();
        return tcs.Task;
    }
}
