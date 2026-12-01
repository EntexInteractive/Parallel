using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Operations;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public partial class SettingsViewModel : PageViewModel
{
    private readonly SettingsStore _store;
    private readonly VaultStore _vaults;
    private readonly IDialogService _dialogs;

    public SettingsViewModel(SettingsStore store, DeletionService deletion, VaultStore vaults, IDialogService dialogs)
    {
        _store = store;
        _vaults = vaults;
        _dialogs = dialogs;
        var s = store.Current;
        ShowBackupStatus = s.ShowBackupStatus;
        LoadIgnore();
        Theme = s.Theme;
        UseTrash = s.DefaultDeleteMode == DeleteMode.Trash;
        ShowHiddenFiles = s.ShowHiddenFiles;
        DuplicateMinSizeKb = s.DuplicateMinSizeBytes / 1024m;
        TrashAvailable = deletion.IsTrashSupported;
    }

    public override string Title => "Settings";
    public override StreamGeometry Icon => Icons.Settings;

    public IReadOnlyList<string> Themes { get; } = ["Default", "Light", "Dark"];
    public string TrashName => DialogService.TrashName;
    public bool TrashAvailable { get; }
    public string SettingsPath => _store.FilePath;

    [ObservableProperty] public partial string Theme { get; set; }
    [ObservableProperty] public partial bool UseTrash { get; set; }
    [ObservableProperty] public partial bool ShowHiddenFiles { get; set; }
    [ObservableProperty] public partial decimal? DuplicateMinSizeKb { get; set; }
    [ObservableProperty] public partial bool ShowBackupStatus { get; set; }

    /// <summary>Global ignore rules, shared with the CLI through Configuration.json.</summary>
    public ObservableCollection<string> IgnoreRules { get; } = [];
    public bool HasNoIgnoreRules => IgnoreRules.Count == 0;

    public override void OnActivated() => LoadIgnore();

    private void LoadIgnore()
    {
        IgnoreRules.Clear();
        try
        {
            foreach (string rule in _vaults.LoadIgnore()) IgnoreRules.Add(rule);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Warning(ex, "Could not read the ignore rules");
        }

        OnPropertyChanged(nameof(HasNoIgnoreRules));
    }

    [RelayCommand]
    private async Task AddIgnoreRuleAsync()
    {
        string? pattern = await _dialogs.PromptTextAsync("Add ignore rule",
            "'name/' skips folders with that name, '*.tmp' skips matching names, and a full path skips that path ('**' spans folders).", string.Empty);
        if (string.IsNullOrWhiteSpace(pattern)) return;
        pattern = pattern.Trim();
        _vaults.UpdateIgnore(list =>
        {
            if (!list.Contains(pattern)) list.Add(pattern);
        });
        LoadIgnore();
    }

    [RelayCommand]
    private void RemoveIgnoreRule(string pattern)
    {
        _vaults.UpdateIgnore(list => list.Remove(pattern));
        LoadIgnore();
    }

    partial void OnShowBackupStatusChanged(bool value)
    {
        _store.Current.ShowBackupStatus = value;
        _store.Save();
    }

    partial void OnThemeChanged(string value)
    {
        _store.Current.Theme = value;
        App.ApplyTheme(value);
        _store.Save();
    }

    partial void OnUseTrashChanged(bool value)
    {
        _store.Current.DefaultDeleteMode = value ? DeleteMode.Trash : DeleteMode.Permanent;
        _store.Save();
    }

    partial void OnShowHiddenFilesChanged(bool value)
    {
        _store.Current.ShowHiddenFiles = value;
        _store.Save();
    }

    partial void OnDuplicateMinSizeKbChanged(decimal? value)
    {
        _store.Current.DuplicateMinSizeBytes = (long)((value ?? 0) * 1024);
        _store.Save();
    }
}
