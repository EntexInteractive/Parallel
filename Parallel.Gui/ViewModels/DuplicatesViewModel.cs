using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Duplicates;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Files.Operations;
using Parallel.Core.Files.Platform;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public partial class DuplicatesViewModel : PageViewModel
{
    private readonly DuplicateFinder _finder;
    private readonly DeletionService _deletion;
    private readonly IDialogService _dialogs;
    private readonly SettingsStore _settings;
    private List<DuplicateGroupViewModel> _groups = [];

    private readonly VaultStore _store;

    public DuplicatesViewModel(DuplicateFinder finder, DeletionService deletion, IDialogService dialogs,
        SettingsStore settings, VaultStore store)
    {
        _store = store;
        _finder = finder;
        _deletion = deletion;
        _dialogs = dialogs;
        _settings = settings;
        MinSizeKb = settings.Current.DuplicateMinSizeBytes / 1024m;
    }

    public override string Title => "Duplicates";
    public override StreamGeometry Icon => Icons.Copy;

    public ObservableCollection<string> Folders { get; } = [];

    /// <summary>Flattened list of group headers and file rows.</summary>
    public RangeObservableCollection<object> Rows { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveFolderCommand))]
    public partial string? SelectedFolder { get; set; }

    [ObservableProperty] public partial decimal? MinSizeKb { get; set; }
    [ObservableProperty] public partial bool IsScanning { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Add one or more folders, then press Scan.";
    [ObservableProperty] public partial string SummaryText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasMarked { get; set; }
    [ObservableProperty] public partial bool HasGroups { get; set; }

    public override void OnNavigatedTo(object? parameter)
    {
        if (parameter is not string path) return;
        Folders.Clear();
        Folders.Add(path);
        if (!IsScanning) ScanCommand.Execute(null);
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        var path = await _dialogs.PickFolderAsync("Add a folder to search for duplicates");
        if (path is not null && !Folders.Contains(path, PathNames.Comparer)) Folders.Add(path);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveFolder))]
    private void RemoveFolder()
    {
        if (SelectedFolder is not null) Folders.Remove(SelectedFolder);
    }

    private bool CanRemoveFolder() => SelectedFolder is not null;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken ct)
    {
        if (Folders.Count == 0)
        {
            await AddFolderAsync();
            if (Folders.Count == 0) return;
        }

        long minBytes = (long)((MinSizeKb ?? 0) * 1024);
        _settings.Current.DuplicateMinSizeBytes = minBytes;
        _settings.Save();

        IsScanning = true;
        SetGroups([]);
        var progress = new Progress<DuplicateProgress>(p =>
        {
            if (!IsScanning) return;
            StatusText = p.Stage switch
            {
                DuplicateStage.Enumerating => $"Listing files… {p.Processed:N0}",
                DuplicateStage.QuickHash => $"Comparing candidates… {p.Processed:N0} / {p.Total:N0}",
                DuplicateStage.FullHash => $"Verifying contents… {p.Processed:N0} / {p.Total:N0}",
                _ => StatusText,
            };
        });

        try
        {
            var options = new DuplicateOptions { MinSize = Math.Max(1, minBytes), IncludeHidden = _settings.Current.ShowHiddenFiles, Ignore = _store.IgnoreFilter() };
            var groups = await _finder.FindAsync(Folders.ToList(), options, progress, ct);
            SetGroups(groups.Select(g => new DuplicateGroupViewModel(g, this)).ToList());
            StatusText = groups.Count == 0
                ? "No duplicates found."
                : $"Found {groups.Count:N0} groups of duplicates, {ByteSize.Format(groups.Sum(g => g.WastedBytes))} reclaimable.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void SetGroups(List<DuplicateGroupViewModel> groups)
    {
        _groups = groups;
        var rows = new List<object>();
        foreach (var g in groups)
        {
            rows.Add(g);
            rows.AddRange(g.Files);
        }
        Rows.ResetWith(rows);
        HasGroups = groups.Count > 0;
        UpdateSummary();
    }

    internal void UpdateSummary()
    {
        var marked = _groups.SelectMany(g => g.Files).Where(f => f.IsMarked).ToList();
        HasMarked = marked.Count > 0;
        SummaryText = marked.Count == 0
            ? string.Empty
            : $"{marked.Count:N0} files marked · {ByteSize.Format(marked.Sum(f => f.File.Size))}";
    }

    internal void Warn(string message) => StatusText = message;

    [RelayCommand]
    private void MarkAllButNewest() => MarkAllBut(g => g.Files.MaxBy(f => f.File.LastWriteUtc)!);

    [RelayCommand]
    private void MarkAllButOldest() => MarkAllBut(g => g.Files.MinBy(f => f.File.LastWriteUtc)!);

    [RelayCommand]
    private void MarkAllButShortestPath() =>
        MarkAllBut(g => g.Files.OrderBy(f => f.File.Path.Length).ThenBy(f => f.File.Path, StringComparer.Ordinal).First());

    [RelayCommand]
    private void ClearMarks()
    {
        foreach (var g in _groups) g.SetMarks(_ => false);
        UpdateSummary();
    }

    private void MarkAllBut(Func<DuplicateGroupViewModel, DuplicateFileViewModel> keep)
    {
        foreach (var g in _groups)
        {
            var kept = keep(g);
            g.SetMarks(f => !ReferenceEquals(f, kept));
        }
        UpdateSummary();
    }

    [RelayCommand]
    private void Reveal(DuplicateFileViewModel? file)
    {
        if (file is null) return;
        try { ShellIntegration.Reveal(file.File.Path); }
        catch (Exception ex) { StatusText = ex.Message; }
    }

    [RelayCommand]
    private void OpenFile(DuplicateFileViewModel? file)
    {
        if (file is null) return;
        try { ShellIntegration.Open(file.File.Path); }
        catch (Exception ex) { StatusText = ex.Message; }
    }

    [RelayCommand]
    private async Task DeleteMarkedAsync()
    {
        var marked = _groups.SelectMany(g => g.Files).Where(f => f.IsMarked).ToList();
        if (marked.Count == 0) return;

        // Final safety net: never delete every copy in a group.
        if (_groups.Any(g => g.Files.All(f => f.IsMarked)))
        {
            StatusText = "Every group must keep at least one copy.";
            return;
        }

        var mode = await _dialogs.ConfirmDeleteAsync("Delete duplicates",
            $"Delete {marked.Count:N0} duplicate files ({ByteSize.Format(marked.Sum(f => f.File.Size))})? " +
            "One copy of each file is kept.", _settings.Current.DefaultDeleteMode);
        if (mode is null) return;

        IsScanning = true;
        StatusText = "Deleting…";
        try
        {
            var result = await _deletion.DeleteAsync(marked.Select(f => f.File.Path).ToList(), mode.Value);
            var deleted = new HashSet<string>(result.Deleted, PathNames.Comparer);
            long bytes = marked.Where(f => deleted.Contains(f.File.Path)).Sum(f => f.File.Size);

            foreach (var g in _groups) g.RemoveFiles(deleted);
            SetGroups(_groups.Where(g => g.Files.Count > 1).ToList());

            StatusText = $"Deleted {deleted.Count:N0} files ({ByteSize.Format(bytes)})." +
                         (result.Failures.Count > 0 ? $" {result.Failures.Count:N0} could not be deleted." : string.Empty);
            if (result.Failures.Count > 0)
                await _dialogs.ShowMessageAsync("Some files could not be deleted",
                    string.Join("\n", result.Failures.Take(50).Select(f => $"{f.Path}: {f.Error}")));
        }
        finally
        {
            IsScanning = false;
        }
    }
}

public sealed class DuplicateGroupViewModel
{
    private readonly DuplicatesViewModel _owner;

    public DuplicateGroupViewModel(DuplicateGroup group, DuplicatesViewModel owner)
    {
        Group = group;
        _owner = owner;
        Files = group.Files.Select(f => new DuplicateFileViewModel(f, this)).ToList();
    }

    public DuplicateGroup Group { get; }
    public List<DuplicateFileViewModel> Files { get; private set; }

    public string Title => Path.GetFileName(Group.Files[0].Path);
    public string Detail => $"{Files.Count} copies × {ByteSize.Format(Group.FileSize)}";
    public string Reclaimable => $"{ByteSize.Format(Group.FileSize * (Files.Count - 1))} reclaimable";

    internal bool SuppressChecks { get; private set; }

    public void SetMarks(Func<DuplicateFileViewModel, bool> marked)
    {
        SuppressChecks = true;
        foreach (var f in Files) f.IsMarked = marked(f);
        SuppressChecks = false;
    }

    public void RemoveFiles(HashSet<string> deleted) =>
        Files = Files.Where(f => !deleted.Contains(f.File.Path)).ToList();

    internal void OnMarkChanged(DuplicateFileViewModel file)
    {
        if (SuppressChecks) return;
        if (file.IsMarked && Files.All(f => f.IsMarked))
        {
            _owner.Warn("At least one copy in each group must be kept.");
            Dispatcher.UIThread.Post(() => file.IsMarked = false);
        }
        _owner.UpdateSummary();
    }
}

public sealed partial class DuplicateFileViewModel : ObservableObject
{
    public DuplicateFileViewModel(DuplicateFile file, DuplicateGroupViewModel group)
    {
        File = file;
        Group = group;
    }

    public DuplicateFile File { get; }
    public DuplicateGroupViewModel Group { get; }

    public string FileName => Path.GetFileName(File.Path);
    public string Folder => Path.GetDirectoryName(File.Path) ?? string.Empty;
    public string ModifiedText => File.LastWriteUtc.ToLocalTime().ToString("g");

    [ObservableProperty] public partial bool IsMarked { get; set; }

    partial void OnIsMarkedChanged(bool value) => Group.OnMarkChanged(this);
}
