using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Model;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public sealed record BackupErrorRow(string Path, string Message);

/// <summary>What a vault backs up, and "Back up now" with live progress.</summary>
public partial class BackupViewModel : VaultPageViewModel
{
    private bool _loading;
    private GuiProgress? _progress;
    private DispatcherTimer? _timer;
    private int _errorsShown;
    private DateTime _started;

    public BackupViewModel(VaultStore store, VaultSession session, IDialogService dialogs, NavigationService navigation)
        : base(store, session, dialogs)
    {
        Navigation = navigation;
        LoadSelected();
    }

    private NavigationService Navigation { get; }

    public override string Title => "Backup";
    public override StreamGeometry Icon => Icons.Backup;

    public ObservableCollection<string> Sources { get; } = [];
    public ObservableCollection<string> Excludes { get; } = [];
    public ObservableCollection<string> GlobalIgnore { get; } = [];
    public bool HasGlobalIgnore => GlobalIgnore.Count > 0;
    public ObservableCollection<BackupErrorRow> Errors { get; } = [];
    public string DefaultExcludesText => "Always excluded: " + string.Join("   ", Core.Engine.Excludes.Defaults);

    [ObservableProperty] public partial bool UseVss { get; set; }
    [ObservableProperty] public partial bool OneFileSystem { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial bool ContinuousVersions { get; set; }
    [ObservableProperty] public partial string Location { get; set; } = string.Empty;

    [ObservableProperty] public partial string ProgressText { get; set; } = string.Empty;
    [ObservableProperty] public partial string CurrentFile { get; set; } = string.Empty;
    [ObservableProperty] public partial string ResultText { get; set; } = "No backup run yet in this session.";
    [ObservableProperty] public partial bool HasErrors { get; set; }

    public bool HasSources => Sources.Count > 0;
    public bool VssSupported => OperatingSystem.IsWindows();

    protected override void OnSelectedVaultChanged() => LoadSelected();

    protected override void OnVaultsReloaded() => LoadSelected();

    private void LoadSelected()
    {
        if (IsBusy) return;
        _loading = true;
        try
        {
            VaultConfig? vault = SelectedVault;
            Sources.Clear();
            Excludes.Clear();
            GlobalIgnore.Clear();
            foreach (string g in Store.LoadIgnore()) GlobalIgnore.Add(g);
            OnPropertyChanged(nameof(HasGlobalIgnore));
            if (vault != null)
            {
                foreach (string s in vault.Sources) Sources.Add(s);
                foreach (string e in vault.Excludes) Excludes.Add(e);
            }

            UseVss = vault?.UseVss ?? true;
            OneFileSystem = vault?.OneFileSystem ?? false;
            Enabled = vault?.Enabled ?? true;
            ContinuousVersions = vault?.ContinuousVersions ?? true;
            Location = vault?.Describe() ?? string.Empty;
            OnPropertyChanged(nameof(HasSources));
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save(Action<VaultConfig> change)
    {
        if (_loading || SelectedVaultName is not { } name) return;
        Store.Update(name, change);
    }

    partial void OnUseVssChanged(bool value) => Save(v => v.UseVss = value);
    partial void OnOneFileSystemChanged(bool value) => Save(v => v.OneFileSystem = value);
    partial void OnEnabledChanged(bool value) => Save(v => v.Enabled = value);
    partial void OnContinuousVersionsChanged(bool value) => Save(v => v.ContinuousVersions = value);

    [RelayCommand]
    private void GoToSettings() => Navigation.NavigateTo<SettingsViewModel>();

    [RelayCommand]
    private async Task AddSourceAsync()
    {
        if (SelectedVaultName is not { } name) return;
        if (await Dialogs.PickFolderAsync("Choose a folder to back up") is not { } picked) return;
        string full = PathMap.Normalize(picked);
        if (Sources.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
        Store.Update(name, v =>
        {
            if (!v.Sources.Contains(full, StringComparer.OrdinalIgnoreCase)) v.Sources.Add(full);
        });
    }

    [RelayCommand]
    private void RemoveSource(string source)
    {
        if (SelectedVaultName is { } name) Store.Update(name, v => v.Sources.Remove(source));
    }

    [RelayCommand]
    private async Task AddExcludeAsync()
    {
        if (SelectedVaultName is not { } name) return;
        string? pattern = await Dialogs.PromptTextAsync("Add exclude pattern",
            "'name/' skips folders with that name, '*.tmp' skips matching names, and a full path skips that path ('**' spans folders).", string.Empty);
        if (string.IsNullOrWhiteSpace(pattern)) return;
        pattern = pattern.Trim();
        Store.Update(name, v =>
        {
            if (!v.Excludes.Contains(pattern)) v.Excludes.Add(pattern);
        });
    }

    [RelayCommand]
    private void RemoveExclude(string pattern)
    {
        if (SelectedVaultName is { } name) Store.Update(name, v => v.Excludes.Remove(pattern));
    }

    [RelayCommand]
    private async Task BackUpNowAsync()
    {
        if (SelectedVault is not { } vault) return;
        if (vault.Sources.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Nothing to back up", "Add at least one folder to back up first.");
            return;
        }

        Errors.Clear();
        HasErrors = false;
        _errorsShown = 0;
        _progress = new GuiProgress();
        _started = DateTime.Now;
        ProgressValue = 0;
        ProgressIndeterminate = true;
        ProgressText = "Opening vault…";
        CurrentFile = string.Empty;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => UpdateProgress());
        _timer.Start();

        BackupResult? result = null;
        GuiProgress progress = _progress;
        IReadOnlyList<string> globalIgnore = Store.LoadIgnore();
        bool ok = await RunWithVaultAsync("Backing up…", async (v, repo, ct) =>
        {
            result = await VaultJobs.BackupAsync(repo, VaultJobs.BackupOptionsFor(v, globalIgnore, progress), ct);
        });
        if (result is { Skipped: false }) Store.NotifySnapshotsChanged();

        _timer.Stop();
        UpdateProgress();
        CurrentFile = string.Empty;
        ProgressIndeterminate = false;

        if (ok && result != null)
        {
            ProgressValue = 1;
            SnapshotSummary sum = result.Snapshot.Summary;
            string duration = TimeFormat.Duration(DateTime.Now - _started);
            ResultText = result.Skipped
                ? $"Nothing changed since snapshot {result.SnapshotId[..8]}, so no new snapshot was saved. ({duration})"
                : $"Snapshot {result.SnapshotId[..8]} saved: {sum.Files:N0} files ({ByteSize.Format(sum.Bytes)}), " +
                  $"{sum.FilesNew:N0} new, {sum.FilesChanged:N0} changed, {ByteSize.Format(sum.BytesAdded)} added to the vault in {duration}.";
            StatusText = result.Errors.Count == 0 ? "Backup complete." : $"Backup complete with {result.Errors.Count:N0} error(s).";
        }
        else
        {
            ResultText = StatusText;
        }

        LoadSelected();
    }

    private void UpdateProgress()
    {
        if (_progress is null) return;
        ProgressSnapshot p = _progress.Snapshot();
        if (p.Fraction is { } fraction)
        {
            ProgressIndeterminate = false;
            ProgressValue = fraction;
        }

        if (p.ItemsDone > 0 || p.ItemsExpected > 0)
        {
            string total = p.ItemsExpected > 0 ? $" of {p.ItemsExpected:N0}" : string.Empty;
            string bytes = p.BytesExpected > 0 ? $"{ByteSize.Format(p.BytesDone)} of {ByteSize.Format(p.BytesExpected)}" : ByteSize.Format(p.BytesDone);
            ProgressText = $"{p.ItemsDone:N0}{total} items · {bytes} · {p.New:N0} new, {p.Changed:N0} changed" +
                           (p.Errors > 0 ? $" · {p.Errors:N0} errors" : string.Empty);
        }
        else if (p.Message is { } message)
        {
            ProgressText = message;
        }

        CurrentFile = p.CurrentFile ?? string.Empty;
        foreach ((string path, string message) in _progress.ErrorsSince(_errorsShown))
        {
            Errors.Add(new BackupErrorRow(path, message));
            _errorsShown++;
        }

        HasErrors = Errors.Count > 0;
    }
}
