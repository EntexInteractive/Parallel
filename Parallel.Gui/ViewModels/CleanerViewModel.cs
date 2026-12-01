using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Cleaning;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Files.Operations;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public partial class CleanerViewModel : PageViewModel
{
    private readonly DeletionService _deletion;
    private readonly IDialogService _dialogs;
    private readonly SettingsStore _settings;

    private readonly VaultStore _store;

    public CleanerViewModel(DeletionService deletion, IDialogService dialogs, SettingsStore settings, VaultStore store)
    {
        _store = store;
        _deletion = deletion;
        _dialogs = dialogs;
        _settings = settings;
        RebuildRules();
    }

    public override string Title => "Cleaner";
    public override StreamGeometry Icon => Icons.Broom;

    /// <summary>All cleaner items in one list: the user's own locations first, then the presets.</summary>
    public ObservableCollection<CleanerRuleViewModel> Rules { get; } = [];

    private IEnumerable<CleanerRuleViewModel> AllRules => Rules;

    public bool IsElevated => Environment.IsPrivilegedProcess;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Select what to clean, then press Analyze.";
    [ObservableProperty] public partial CleanerRuleViewModel? SelectedRule { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalText))]
    public partial long TotalBytes { get; set; }

    public string TotalText => ByteSize.Format(TotalBytes);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHiddenRules), nameof(RestoreText))]
    public partial int HiddenRuleCount { get; set; }

    public bool HasHiddenRules => HiddenRuleCount > 0;
    public string RestoreText => $"Restore {HiddenRuleCount} hidden";

    /// <summary>
    /// Rebuilds the list from the presets (with the user's edits applied, hidden ones skipped) plus the
    /// user's own locations. Items whose settings didn't change keep their analysis results.
    /// </summary>
    private void RebuildRules()
    {
        var previous = Rules.ToDictionary(r => r.Rule.Id);
        var s = _settings.Current;
        var hidden = new HashSet<string>(s.HiddenCleanerRules);
        var presets = CleanerRuleProvider.GetRules();
        HiddenRuleCount = presets.Count(r => hidden.Contains(r.Id));

        var rules = s.CustomCleanerLocations.Select(l => l.ToRule())
            .Concat(presets
                .Where(r => !hidden.Contains(r.Id))
                .Select(r => r is PathRule path && s.CleanerPresetEdits.TryGetValue(r.Id, out var edit) ? path.WithEdits(edit) : r));

        var selectedId = SelectedRule?.Rule.Id;
        Rules.Clear();
        foreach (var rule in rules)
        {
            Rules.Add(previous.TryGetValue(rule.Id, out var vm) && Signature(vm.Rule) == Signature(rule)
                ? vm
                : CreateRule(rule));
        }

        SelectedRule = Rules.FirstOrDefault(r => r.Rule.Id == selectedId);
        UpdateTotal();
    }

    private static string Signature(CleanerRule rule) => rule is PathRule p
        ? string.Join("|", p.Name, p.Description, p.MinAge, p.Recursive, string.Join(";", p.Roots))
        : rule.Name;

    [RelayCommand]
    private async Task AddLocationAsync()
    {
        var edit = await _dialogs.EditCleanerLocationAsync(new CleanerLocation(), "Add location", [], canReset: false);
        if (edit?.Location is not { } location) return;

        _settings.Current.CustomCleanerLocations.Add(location);
        _settings.Current.CleanerRuleStates[location.RuleId] = true;
        _settings.Save();
        RebuildRules();
        StatusText = $"Added \"{location.Name}\". Press Analyze to see what's in it.";
    }

    [RelayCommand]
    private async Task EditRuleAsync(CleanerRuleViewModel? rule)
    {
        if (rule?.Rule is not PathRule current || IsBusy) return;
        var s = _settings.Current;

        if (rule.IsCustom)
        {
            if (FindLocation(rule) is not { } location) return;
            var edit = await _dialogs.EditCleanerLocationAsync(location, "Edit location", [], canReset: false);
            if (edit?.Location is not { } updated) return;
            s.CustomCleanerLocations[s.CustomCleanerLocations.IndexOf(location)] = updated;
        }
        else
        {
            // The preset's original folders are trusted even if the safety check would block them
            // (e.g. C:\Windows\Temp); anything the user adds is checked.
            var original = CleanerRuleProvider.GetRules().OfType<PathRule>().FirstOrDefault(r => r.Id == current.Id);
            var trusted = original?.Roots ?? [];
            var edit = await _dialogs.EditCleanerLocationAsync(CleanerLocation.FromRule(current), "Edit preset",
                trusted.ToList(), canReset: current.IsEdited);
            if (edit is null) return;

            if (edit.ResetToDefault) s.CleanerPresetEdits.Remove(current.Id);
            else if (edit.Location is { } updated) s.CleanerPresetEdits[current.Id] = updated;
        }

        _settings.Save();
        RebuildRules();
    }

    [RelayCommand]
    private async Task RemoveRuleAsync(CleanerRuleViewModel? rule)
    {
        if (rule is null || IsBusy) return;

        if (rule.IsCustom)
        {
            if (FindLocation(rule) is not { } location) return;
            if (!await _dialogs.ConfirmAsync("Remove location",
                    $"Remove \"{location.Name}\" from the cleaner? Nothing on disk is deleted.", "Remove", danger: true))
                return;
            _settings.Current.CustomCleanerLocations.Remove(location);
            _settings.Current.CleanerRuleStates.Remove(location.RuleId);
        }
        else
        {
            // Presets are only hidden, so they can be restored later.
            if (!_settings.Current.HiddenCleanerRules.Contains(rule.Rule.Id))
                _settings.Current.HiddenCleanerRules.Add(rule.Rule.Id);
            StatusText = $"Hid \"{rule.Name}\". Use \"Restore hidden\" to bring it back.";
        }

        _settings.Save();
        RebuildRules();
    }

    [RelayCommand]
    private void RestoreHidden()
    {
        _settings.Current.HiddenCleanerRules.Clear();
        _settings.Save();
        RebuildRules();
        StatusText = "Restored all hidden presets.";
    }

    private CleanerLocation? FindLocation(CleanerRuleViewModel? rule) =>
        rule is { Rule.IsCustom: true }
            ? _settings.Current.CustomCleanerLocations.FirstOrDefault(l => l.RuleId == rule.Rule.Id)
            : null;

    private CleanerRuleViewModel CreateRule(CleanerRule rule)
    {
        bool isChecked = _settings.Current.CleanerRuleStates.TryGetValue(rule.Id, out var saved) ? saved : rule.EnabledByDefault;
        return new CleanerRuleViewModel(rule, isChecked && rule.IsAvailable, OnRuleToggled);
    }

    private void OnRuleToggled(CleanerRuleViewModel rule)
    {
        _settings.Current.CleanerRuleStates[rule.Rule.Id] = rule.IsChecked;
        _settings.Save();
        UpdateTotal();
    }

    private void UpdateTotal() => TotalBytes = AllRules.Where(r => r.IsChecked).Sum(r => r.FoundBytes);

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task AnalyzeAsync(CancellationToken ct)
    {
        IsBusy = true;
        foreach (var r in AllRules) r.Reset();

        // A file may match several rules (e.g. a browser cache inside ~/.cache); count it once.
        var claimed = new HashSet<string>(PathNames.Comparer);
        long files = 0;
        var ignore = _store.IgnoreFilter();
        try
        {
            foreach (var rule in AllRules.Where(r => r.IsChecked && r.IsAvailable))
            {
                StatusText = $"Analyzing {rule.Name}…";
                rule.Status = "Analyzing…";
                var items = await rule.Rule.FindAsync(ignore, ct);
                var unique = items.Where(i => claimed.Add(i.Path)).ToList();
                rule.SetItems(unique);
                files += unique.Count;
            }

            UpdateTotal();
            StatusText = $"Found {ByteSize.Format(TotalBytes)} in {files:N0} files.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Analysis cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Analysis failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CleanAsync()
    {
        var targets = AllRules.Where(r => r.IsChecked && r.Items.Count > 0).ToList();
        if (targets.Count == 0)
        {
            StatusText = "Nothing to clean. Run Analyze first.";
            return;
        }

        long total = targets.Sum(t => t.FoundBytes);
        int count = targets.Sum(t => t.Items.Count);
        var message = $"Clean {ByteSize.Format(total)} ({count:N0} files) from {targets.Count} " +
                      (targets.Count == 1 ? "item?" : "items?");
        if (targets.Any(t => t.Rule.AlwaysPermanent))
            message += $"\n\nEmptying the {DialogService.TrashName} is always permanent.";
        var mode = await _dialogs.ConfirmDeleteAsync("Clean", message, _settings.Current.DefaultDeleteMode);
        if (mode is null) return;

        IsBusy = true;
        long removedBytes = 0;
        int failures = 0;
        try
        {
            foreach (var target in targets)
            {
                StatusText = $"Cleaning {target.Name}…";
                target.Status = "Cleaning…";
                var result = await target.Rule.CleanAsync(target.Items, _deletion, mode.Value);
                var deleted = new HashSet<string>(result.Deleted, PathNames.Comparer);
                removedBytes += target.Items.Where(i => deleted.Contains(i.Path)).Sum(i => i.Size);
                failures += result.Failures.Count;

                target.SetItems(target.Items.Where(i => !deleted.Contains(i.Path)).ToList());
                target.Status = result.Failures.Count == 0
                    ? "Cleaned"
                    : $"Cleaned, {result.Failures.Count:N0} skipped (in use or access denied)";
            }

            UpdateTotal();
            var verb = mode == DeleteMode.Trash ? $"Moved {ByteSize.Format(removedBytes)} to the {DialogService.TrashName}" : $"Freed {ByteSize.Format(removedBytes)}";
            StatusText = failures == 0 ? $"{verb}." : $"{verb}. {failures:N0} files were skipped (in use or access denied).";
        }
        catch (Exception ex)
        {
            StatusText = $"Cleaning failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class CleanerRuleViewModel : ObservableObject
{
    private readonly Action<CleanerRuleViewModel> _toggled;

    public CleanerRuleViewModel(CleanerRule rule, bool isChecked, Action<CleanerRuleViewModel> toggled)
    {
        Rule = rule;
        IsAvailable = rule.IsAvailable;
        IsChecked = isChecked;
        _toggled = toggled;
        Status = IsAvailable ? string.Empty : "Not found on this computer";
    }

    public CleanerRule Rule { get; }
    public string Name => Rule.Name;
    public string Description => Rule.Description;
    public bool RequiresAdmin => Rule.RequiresAdmin && !Environment.IsPrivilegedProcess;
    public bool IsCustom => Rule.IsCustom;
    public bool IsEdited => Rule.IsEdited;
    public bool IsEditable => Rule is PathRule;
    public string CategoryText => Rule.Category;
    public string RemoveTip => IsCustom ? "Remove this location" : "Hide this preset (you can restore it later)";
    public string EditTip => IsCustom ? "Edit this location" : "Edit this preset's folders and settings";
    public bool IsAvailable { get; }

    [ObservableProperty] public partial bool IsChecked { get; set; }
    [ObservableProperty] public partial string Status { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FoundText), nameof(TopItems))]
    public partial IReadOnlyList<CleanItem> Items { get; private set; } = [];

    public long FoundBytes { get; private set; }

    public string FoundText => Items.Count == 0 ? string.Empty : $"{ByteSize.Format(FoundBytes)} · {Items.Count:N0} files";

    /// <summary>The largest items, for the details list.</summary>
    public IReadOnlyList<CleanItemRow> TopItems =>
        Items.OrderByDescending(i => i.Size).Take(1000).Select(i => new CleanItemRow(i.Path, ByteSize.Format(i.Size))).ToList();

    partial void OnIsCheckedChanged(bool value) => _toggled?.Invoke(this);

    public void Reset()
    {
        SetItems([]);
        Status = IsAvailable ? string.Empty : "Not found on this computer";
    }

    public void SetItems(IReadOnlyList<CleanItem> items)
    {
        FoundBytes = items.Sum(i => i.Size);
        Items = items;
        Status = items.Count == 0 && IsAvailable ? "Nothing to clean" : string.Empty;
    }
}

public sealed record CleanItemRow(string Path, string SizeText);
