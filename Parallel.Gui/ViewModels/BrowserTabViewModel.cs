using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Files.Operations;
using Parallel.Core.Files.Platform;
using Parallel.Core.Model;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public enum SortColumn
{
    Name,
    Size,
    Modified,
    Type,
}

public sealed partial class FileEntryViewModel : ObservableObject
{
    private FileEntryViewModel(FileSystemInfo info)
    {
        Info = info;
        Name = info.Name;
        FullPath = info.FullName;
        IsDirectory = info is DirectoryInfo;
        IsLink = info.LinkTarget != null;
        Size = info is FileInfo f ? f.Length : 0;
        Modified = info.LastWriteTime;
        IsHidden = info.Attributes.HasFlag(FileAttributes.Hidden) || info.Name.StartsWith('.');
        Extension = IsDirectory ? string.Empty : Path.GetExtension(info.Name);
    }

    private FileEntryViewModel(Node node, string fullPath)
    {
        Name = node.Name;
        FullPath = fullPath;
        IsDirectory = node.Type == NodeType.Directory;
        IsLink = node.Type == NodeType.Symlink;
        Size = node.Type == NodeType.File ? node.Size : 0;
        Modified = new DateTime(node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime();
        Extension = IsDirectory ? string.Empty : Path.GetExtension(node.Name);
        IsGhost = true;
        Node = node;
        BackupState = FileHistory.IsOffloaded(node) ? BackupState.Offloaded : BackupState.Deleted;
    }

    public static FileEntryViewModel From(FileSystemInfo info) => new(info);

    /// <summary>A row for an item that is in the vault but no longer on disk (deleted, or freed up on purpose).</summary>
    public static FileEntryViewModel Deleted(Node node, string fullPath) => new(node, fullPath);

    /// <summary>The vault's entry for a ghost row.</summary>
    public Node? Node { get; }

    /// <summary>What was read from disk; null for a deleted item.</summary>
    public FileSystemInfo? Info { get; }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsLink { get; }
    public long Size { get; }
    public DateTime Modified { get; }
    public bool IsHidden { get; }
    public string Extension { get; }

    /// <summary>Only in the vault: shown so deleted items can be seen, but file operations skip it.</summary>
    public bool IsGhost { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackedUp), nameof(IsNotBackedUp), nameof(IsDeleted), nameof(IsOffloaded), nameof(IsIgnored), nameof(StatusText), nameof(TypeText))]
    public partial BackupState BackupState { get; set; }

    [ObservableProperty] public partial string? BackupTip { get; set; }

    /// <summary>How many versions the vault has ("" when not known).</summary>
    [ObservableProperty] public partial string VersionsText { get; set; } = string.Empty;

    public bool IsBackedUp => BackupState == BackupState.BackedUp;
    public bool IsNotBackedUp => BackupState is BackupState.Changed or BackupState.New;
    public bool IsDeleted => BackupState == BackupState.Deleted;
    public bool IsOffloaded => BackupState == BackupState.Offloaded;
    public bool IsIgnored => BackupState == BackupState.Ignored;

    public string StatusText => BackupState switch
    {
        BackupState.BackedUp => "Backed up",
        BackupState.Changed => IsDirectory ? "Has changes" : "Changed",
        BackupState.New => "New",
        BackupState.Deleted => "Deleted",
        BackupState.Offloaded => "Online-only",
        BackupState.Ignored => "Ignored",
        BackupState.Checking => "Checking…",
        _ => string.Empty,
    };

    public string SizeText => IsDirectory ? string.Empty : ByteSize.Format(Size);
    public string ModifiedText => Modified.ToString("g");
    public string TypeText => IsDirectory ? "Folder" : Extension.Length > 1 ? Extension[1..].ToUpperInvariant() + " file" : "File";
    public StreamGeometry Icon => IsDirectory ? Icons.Folder : Icons.File;
    public double Opacity => IsOffloaded ? 0.9 : IsGhost ? 0.8 : IsHidden ? 0.55 : 1;

}

public sealed partial class BrowserTabViewModel : ObservableObject, IDisposable
{
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private readonly DispatcherTimer _refreshTimer;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _operationCts;
    private IReadOnlyList<FileEntryViewModel> _selected = [];
    private IReadOnlyList<FileEntryViewModel> _selectedWithGhosts = [];
    private string? _selectAfterLoad;

    public BrowserTabViewModel(BrowserPaneViewModel pane)
    {
        Pane = pane;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = LoadAsync(keepSelection: true);
        };
        Owner.BackupStatus.Invalidated += OnBackupStatusInvalidated;
        Owner.Versions.StatusChanged += OnVersionsStatusChanged;
    }

    private string? _backupNote;

    private void OnBackupStatusInvalidated() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (CurrentPath.Length == 0) return;
            _refreshTimer.Stop();
            _refreshTimer.Start();
        });

    public BrowserPaneViewModel Pane { get; }
    private BrowserViewModel Owner => Pane.Owner;

    public RangeObservableCollection<FileEntryViewModel> Entries { get; } = [];
    public IReadOnlyList<FileEntryViewModel> SelectedEntries => _selected;

    /// <summary>Raised when the view should select these entries (after a reload or new folder).</summary>
    public event Action<IReadOnlyList<FileEntryViewModel>>? RestoreSelectionRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Header))]
    public partial string CurrentPath { get; private set; } = string.Empty;

    [ObservableProperty] public partial string PathText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string BusyText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameHeader), nameof(SizeHeader), nameof(ModifiedHeader), nameof(TypeHeader))]
    public partial SortColumn SortColumn { get; set; } = SortColumn.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameHeader), nameof(SizeHeader), nameof(ModifiedHeader), nameof(TypeHeader))]
    public partial bool SortDescending { get; set; }

    public string Header => Path.GetFileName(Path.TrimEndingDirectorySeparator(CurrentPath)) is { Length: > 0 } name ? name : CurrentPath;

    public string NameHeader => HeaderFor(SortColumn.Name, "Name");
    public string SizeHeader => HeaderFor(SortColumn.Size, "Size");
    public string ModifiedHeader => HeaderFor(SortColumn.Modified, "Modified");
    public string TypeHeader => HeaderFor(SortColumn.Type, "Type");

    private string HeaderFor(SortColumn column, string text) =>
        SortColumn == column ? $"{text} {(SortDescending ? "↓" : "↑")}" : text;

    public void Activate() => Pane.Activate();

    // ----- Navigation -----

    public void Navigate(string path, bool addToHistory = true)
    {
        string full;
        try
        {
            full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            StatusText = $"Invalid path: {path}";
            return;
        }

        if (!Directory.Exists(full))
        {
            StatusText = $"Folder not found: {full}";
            PathText = CurrentPath;
            return;
        }

        if (addToHistory && CurrentPath.Length > 0 && !string.Equals(CurrentPath, full, PathNames.Comparison))
        {
            _back.Push(CurrentPath);
            _forward.Clear();
        }

        CurrentPath = full;
        PathText = full;
        _selected = [];
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
        GoUpCommand.NotifyCanExecuteChanged();
        Watch(full);
        _ = LoadAsync(keepSelection: false);
    }

    [RelayCommand]
    private void NavigateToPathText() => Navigate(PathText);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack()
    {
        if (_back.Count == 0) return;
        _forward.Push(CurrentPath);
        Navigate(_back.Pop(), addToHistory: false);
    }

    private bool CanGoBack() => _back.Count > 0;

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward()
    {
        if (_forward.Count == 0) return;
        _back.Push(CurrentPath);
        Navigate(_forward.Pop(), addToHistory: false);
    }

    private bool CanGoForward() => _forward.Count > 0;

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (Directory.GetParent(Path.TrimEndingDirectorySeparator(CurrentPath)) is not { } parent) return;
        var from = CurrentPath;
        Navigate(parent.FullName);
        _selectAfterLoad = from;
    }

    private bool CanGoUp() => CurrentPath.Length > 0 && Directory.GetParent(Path.TrimEndingDirectorySeparator(CurrentPath)) is not null;

    [RelayCommand]
    private Task Refresh() => LoadAsync(keepSelection: true);

    // ----- Loading -----

    private async Task LoadAsync(bool keepSelection)
    {
        var reselect = new HashSet<string>(PathNames.Comparer);
        if (keepSelection) reselect.UnionWith(_selected.Select(e => e.FullPath));

        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        var path = CurrentPath;
        bool showHidden = Owner.Settings.Current.ShowHiddenFiles;
        IsLoading = true;

        try
        {
            var entries = await Task.Run(() => ReadDirectory(path, showHidden, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            // _selectAfterLoad may be set right after Navigate() started this load.
            if (_selectAfterLoad is { } extra) reselect.Add(extra);
            _selectAfterLoad = null;

            Entries.ResetWith(Sort(entries));
            _selected = Entries.Where(e => reselect.Contains(e.FullPath)).ToList();
            RestoreSelectionRequested?.Invoke(_selected);
            _backupNote = null;
            UpdateStatus();
            _ = UpdateBackupStatusAsync(path, entries, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Entries.ResetWith([]);
            StatusText = $"Cannot open folder: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) IsLoading = false;
        }
    }

    private static List<FileEntryViewModel> ReadDirectory(string path, bool showHidden, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
        };

        var list = new List<FileEntryViewModel>();
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
        {
            if ((list.Count & 511) == 0) ct.ThrowIfCancellationRequested();
            if (!showHidden && !OperatingSystem.IsWindows() && info.Name.StartsWith('.')) continue;
            list.Add(FileEntryViewModel.From(info));
        }
        return list;
    }

    // ----- Backup status -----

    private sealed record Classified(List<(FileEntryViewModel Entry, BackupState State)> States, List<FileEntryViewModel> Deleted,
        List<(FileEntryViewModel Entry, Node Node)> Folders);

    /// <summary>Colours the entries by backup state: immediate for files, then folder by folder (each needs a full comparison).</summary>
    private async Task UpdateBackupStatusAsync(string path, IReadOnlyList<FileEntryViewModel> entries, CancellationToken ct)
    {
        if (!Owner.Settings.Current.ShowBackupStatus) return;

        FolderBackupInfo? info;
        Classified classified;
        try
        {
            info = await Owner.BackupStatus.GetAsync(path, ct);
            if (info is null || ct.IsCancellationRequested) return;
            if (info.Problem is { } problem)
            {
                _backupNote = problem;
                UpdateStatus();
                return;
            }

            classified = await Task.Run(() => Classify(path, info, entries), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Backup status for {Path} failed", path);
            return;
        }

        if (ct.IsCancellationRequested) return;
        foreach ((FileEntryViewModel entry, BackupState state) in classified.States) SetState(entry, state, info);
        if (classified.Deleted.Count > 0)
        {
            foreach (var ghost in classified.Deleted) SetState(ghost, ghost.BackupState, info);
            var keep = _selected;
            Entries.ResetWith(Sort(Entries.Concat(classified.Deleted)).ToList());
            _selected = keep;
            RestoreSelectionRequested?.Invoke(_selected);
        }

        _backupNote = info.SnapshotTime is { } time
            ? $"Backup status from {info.VaultName}, {time.ToLocalTime():g}"
            : $"Not backed up to {info.VaultName} yet";
        int deletedCount = classified.Deleted.Count(d => d.IsDeleted), offloadedCount = classified.Deleted.Count(d => d.IsOffloaded);
        if (deletedCount > 0) _backupNote += $"  ·  {deletedCount:N0} deleted";
        if (offloadedCount > 0) _backupNote += $"  ·  {offloadedCount:N0} online-only";
        UpdateStatus();
        _ = UpdateVersionCountsAsync(path, info, ct);
        ApplyFilter();

        if (info.Comparer is not { } comparer) return;
        foreach ((FileEntryViewModel entry, Node node) in classified.Folders)
        {
            try
            {
                BackupState state = await Task.Run(() => comparer.CompareFolderAsync(entry.FullPath, node, ct), ct);
                if (ct.IsCancellationRequested) return;
                SetState(entry, state, info);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Comparing {Path} with the vault failed", entry.FullPath);
                SetState(entry, BackupState.None, info);
            }
        }

        ApplyFilter();
    }

    private static Classified Classify(string path, FolderBackupInfo info, IReadOnlyList<FileEntryViewModel> entries)
    {
        List<(FileEntryViewModel, BackupState)> states = [];
        List<(FileEntryViewModel, Node)> folders = [];
        HashSet<string> names = new(PathMap.Comparer);
        foreach (var entry in entries)
        {
            names.Add(entry.Name);
            // Above the backed-up folders only the sources themselves get a state.
            if (!info.Inside && !info.Sources.Any(s => s.Equals(PathMap.Normalize(entry.FullPath), PathMap.Comparison))) continue;

            bool isFolder = entry.IsDirectory && !entry.IsLink;
            if (info.IsSkipped(entry.FullPath, isFolder))
            {
                states.Add((entry, BackupState.Ignored));
                continue;
            }

            Node? node = SnapshotComparer.Find(info.Folder, entry.Name);
            if (isFolder)
            {
                if (node is { Type: NodeType.Directory })
                {
                    states.Add((entry, BackupState.Checking));
                    folders.Add((entry, node));
                }
                else
                {
                    states.Add((entry, node == null ? BackupState.New : BackupState.Changed));
                }
            }
            else if (entry.Info is { } fileInfo)
            {
                states.Add((entry, SnapshotComparer.CompareFile(fileInfo, node)));
            }
        }

        List<FileEntryViewModel> deleted = [];
        if (info.Inside && info.Folder is { } tree)
        {
            foreach (Node node in tree.Nodes)
            {
                if (names.Contains(node.Name)) continue;
                string full = Path.Combine(path, node.Name);
                if (info.IsSkipped(full, node.Type == NodeType.Directory) || Path.Exists(full)) continue; // Path.Exists: hidden items.
                deleted.Add(FileEntryViewModel.Deleted(node, full));
            }
        }

        return new Classified(states, deleted, folders);
    }

    internal static void SetState(FileEntryViewModel entry, BackupState state, FolderBackupInfo info)
    {
        entry.BackupState = state;
        string when = info.SnapshotTime is { } t ? $" ({t.ToLocalTime():g})" : string.Empty;
        entry.BackupTip = state switch
        {
            BackupState.BackedUp => $"Backed up to {info.VaultName}{when}",
            BackupState.Changed when entry.IsDirectory => "Something in this folder changed since the last backup",
            BackupState.Changed => "Changed since the last backup",
            BackupState.New => "Not backed up yet",
            BackupState.Deleted => $"Deleted from this computer, still in {info.VaultName}{when}. Right-click to restore it or see its versions.",
            BackupState.Offloaded => $"Online-only: kept in {info.VaultName}, not on this computer. Double-click to download it.",
            BackupState.Ignored => info.Filter.Explain(entry.FullPath, entry.IsDirectory && !entry.IsLink) is { } why
                ? $"Not backed up: ignore rule \"{why.Rule}\"" + (PathMap.Normalize(why.MatchedPath).Equals(PathMap.Normalize(entry.FullPath), PathMap.Comparison) ? "" : $" matches {why.MatchedPath}")
                : "Not backed up: skipped by an ignore rule",
            BackupState.Checking => "Comparing with the vault…",
            _ => "Not in a backed-up folder. Right-click → Back up this folder.",
        };
    }

    private IEnumerable<FileEntryViewModel> Sort(IEnumerable<FileEntryViewModel> items)
    {
        var names = StringComparer.CurrentCultureIgnoreCase;
        var folderFirst = items.OrderByDescending(e => e.IsDirectory);
        return (SortColumn, SortDescending) switch
        {
            (SortColumn.Size, false) => folderFirst.ThenBy(e => e.Size).ThenBy(e => e.Name, names),
            (SortColumn.Size, true) => folderFirst.ThenByDescending(e => e.Size).ThenBy(e => e.Name, names),
            (SortColumn.Modified, false) => folderFirst.ThenBy(e => e.Modified),
            (SortColumn.Modified, true) => folderFirst.ThenByDescending(e => e.Modified),
            (SortColumn.Type, false) => folderFirst.ThenBy(e => e.Extension, names).ThenBy(e => e.Name, names),
            (SortColumn.Type, true) => folderFirst.ThenByDescending(e => e.Extension, names).ThenBy(e => e.Name, names),
            (_, true) => folderFirst.ThenByDescending(e => e.Name, names),
            _ => folderFirst.ThenBy(e => e.Name, names),
        };
    }

    [RelayCommand]
    private void SortBy(string column)
    {
        if (!Enum.TryParse<SortColumn>(column, out var c)) return;
        if (c == SortColumn) SortDescending = !SortDescending;
        else
        {
            SortColumn = c;
            SortDescending = c is SortColumn.Size or SortColumn.Modified;
        }

        var keep = _selected;
        Entries.ResetWith(Sort(Entries.ToList()).ToList());
        _selected = keep;
        RestoreSelectionRequested?.Invoke(_selected);
    }

    private void Watch(string path)
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            watcher.Created += OnFileSystemChanged;
            watcher.Deleted += OnFileSystemChanged;
            watcher.Renamed += OnFileSystemChanged;
            watcher.Changed += OnFileSystemChanged;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Not every location can be watched (e.g. some network shares); manual refresh still works.
        }
    }

    private void OnFileSystemChanged(object sender, FileSystemEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            _refreshTimer.Stop();
            _refreshTimer.Start();
        });

    // ----- Selection -----

    public void SetSelection(IReadOnlyList<FileEntryViewModel> selected)
    {
        // Deleted items exist only in the vault; file operations never see them, vault actions (restore, history) do.
        _selectedWithGhosts = selected;
        _selected = selected.Any(e => e.IsGhost) ? selected.Where(e => !e.IsGhost).ToList() : selected;
        UpdateStatus();
        OnSelectionChangedForVault();
    }

    private void UpdateStatus()
    {
        var text = $"{Entries.Count(e => !e.IsGhost):N0} items";
        if (_selected.Count > 0)
        {
            text += $"  ·  {_selected.Count:N0} selected";
            long bytes = _selected.Where(e => !e.IsDirectory).Sum(e => e.Size);
            if (bytes > 0) text += $" ({ByteSize.Format(bytes)})";
        }
        if (_backupNote is { } note) text += $"  ·  {note}";
        if (VersionsNote() is { } versions) text += $"  ·  {versions}";
        StatusText = text;
    }

    private IReadOnlyList<string> SelectedPaths => _selected.Select(e => e.FullPath).ToList();

    /// <summary>Selected folder, or the current folder when nothing (or a file) is selected.</summary>
    private string TargetFolder => _selected is [{ IsDirectory: true } only] ? only.FullPath : CurrentPath;

    // ----- Opening -----

    public void OpenEntry(FileEntryViewModel entry)
    {
        if (entry.IsGhost)
        {
            _ = entry.IsOffloaded ? DownloadAsync() : ShowHistoryForAsync(entry);
            return;
        }

        if (entry.IsDirectory)
        {
            Navigate(entry.FullPath);
            return;
        }

        try { ShellIntegration.Open(entry.FullPath); }
        catch (Exception ex) { StatusText = $"Could not open {entry.Name}: {ex.Message}"; }
    }

    [RelayCommand]
    private void OpenSelected()
    {
        if (_selected is [var single])
        {
            OpenEntry(single);
            return;
        }

        foreach (var file in _selected.Where(e => !e.IsDirectory).Take(10)) OpenEntry(file);
    }

    [RelayCommand]
    private void OpenInNewTab()
    {
        foreach (var dir in _selected.Where(e => e.IsDirectory).Take(10)) Pane.OpenTab(dir.FullPath);
    }

    [RelayCommand]
    private void Reveal()
    {
        try { ShellIntegration.Reveal(_selected.Count > 0 ? _selected[0].FullPath : CurrentPath); }
        catch (Exception ex) { StatusText = ex.Message; }
    }

    [RelayCommand]
    private void AnalyzeHere() => Owner.Navigation.NavigateTo<DiskUsageViewModel>(TargetFolder);

    [RelayCommand]
    private void FindDuplicatesHere() => Owner.Navigation.NavigateTo<DuplicatesViewModel>(TargetFolder);

    // ----- Clipboard / transfers -----

    [RelayCommand]
    private void Copy()
    {
        if (_selected.Count == 0) return;
        Owner.Clipboard = new BrowserClipboard(SelectedPaths, IsCut: false);
        StatusText = $"Copied {_selected.Count:N0} items to the clipboard.";
    }

    [RelayCommand]
    private void Cut()
    {
        if (_selected.Count == 0) return;
        Owner.Clipboard = new BrowserClipboard(SelectedPaths, IsCut: true);
        StatusText = $"Cut {_selected.Count:N0} items.";
    }

    [RelayCommand]
    private async Task PasteAsync()
    {
        if (Owner.Clipboard is not { } clip || IsBusy) return;
        await TransferAsync(clip.Paths, CurrentPath, clip.IsCut);
        if (clip.IsCut) Owner.Clipboard = null;
    }

    [RelayCommand]
    private async Task CopyToOtherPaneAsync()
    {
        if (Owner.OtherPane?.SelectedTab is { } other && _selected.Count > 0)
            await TransferAsync(SelectedPaths, other.CurrentPath, move: false);
    }

    [RelayCommand]
    private async Task MoveToOtherPaneAsync()
    {
        if (Owner.OtherPane?.SelectedTab is { } other && _selected.Count > 0)
            await TransferAsync(SelectedPaths, other.CurrentPath, move: true);
    }

    private async Task TransferAsync(IReadOnlyList<string> sources, string destination, bool move)
    {
        if (IsBusy) return;
        IsBusy = true;
        Progress = 0;
        BusyText = $"{(move ? "Moving" : "Copying")} {sources.Count:N0} items…";
        using var cts = _operationCts = new CancellationTokenSource();

        ConflictResolution? applyToAll = null;
        ConflictResolver resolver = async conflict =>
        {
            if (applyToAll is { } remembered) return remembered;
            var (resolution, all) = await Dispatcher.UIThread.InvokeAsync(() => Owner.Dialogs.ResolveConflictAsync(conflict));
            if (all) applyToAll = resolution;
            return resolution;
        };

        var progress = new Progress<OperationProgress>(p =>
        {
            Progress = p.Fraction * 100;
            BusyText = $"{(move ? "Moving" : "Copying")} {ByteSize.Format(p.BytesDone)} of {ByteSize.Format(p.BytesTotal)}  {Path.GetFileName(p.CurrentItem)}";
        });

        try
        {
            var result = move
                ? await Owner.Operations.MoveAsync(sources, destination, resolver, progress, cts.Token)
                : await Owner.Operations.CopyAsync(sources, destination, resolver, progress, cts.Token);

            StatusText = result.Cancelled
                ? "Operation cancelled."
                : $"{(move ? "Moved" : "Copied")} {result.Completed.Count:N0} items.";
            await ShowFailuresAsync(result.Failures);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Owner.Dialogs.ShowMessageAsync("Operation failed", ex.Message);
        }
        finally
        {
            _operationCts = null;
            IsBusy = false;
            await LoadAsync(keepSelection: true);
        }
    }

    [RelayCommand]
    private void CancelOperation() => _operationCts?.Cancel();

    // ----- Delete / rename / create -----

    [RelayCommand]
    private Task DeleteAsync() => DeleteCoreAsync(permanentByDefault: false);

    [RelayCommand]
    private Task DeletePermanentlyAsync() => DeleteCoreAsync(permanentByDefault: true);

    private async Task DeleteCoreAsync(bool permanentByDefault)
    {
        if (_selected.Count == 0 || IsBusy) return;
        var items = _selected;
        var message = items is [var one]
            ? $"Delete \"{one.Name}\"{(one.IsDirectory ? " and everything in it" : string.Empty)}?"
            : $"Delete {items.Count:N0} items?";
        var mode = await Owner.Dialogs.ConfirmDeleteAsync("Delete", message,
            permanentByDefault ? DeleteMode.Permanent : Owner.Settings.Current.DefaultDeleteMode);
        if (mode is null) return;

        IsBusy = true;
        BusyText = "Deleting…";
        Progress = 0;
        try
        {
            var progress = new Progress<int>(n => Progress = 100.0 * n / items.Count);
            var result = await Owner.Deletion.DeleteAsync(items.Select(e => e.FullPath).ToList(), mode.Value, progress);
            StatusText = mode == DeleteMode.Trash
                ? $"Moved {result.Deleted.Count:N0} items to the {DialogService.TrashName}."
                : $"Deleted {result.Deleted.Count:N0} items.";
            await ShowFailuresAsync(result.Failures);
        }
        finally
        {
            IsBusy = false;
            await LoadAsync(keepSelection: false);
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (_selected is not [var entry]) return;
        var name = await Owner.Dialogs.PromptTextAsync("Rename", $"New name for \"{entry.Name}\":", entry.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == entry.Name) return;

        try
        {
            _selectAfterLoad = Owner.Operations.Rename(entry.FullPath, name.Trim());
            await LoadAsync(keepSelection: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await Owner.Dialogs.ShowMessageAsync("Rename failed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task NewFolderAsync()
    {
        var name = await Owner.Dialogs.PromptTextAsync("New folder", "Folder name:", "New folder");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            _selectAfterLoad = Owner.Operations.CreateDirectory(CurrentPath, name.Trim());
            await LoadAsync(keepSelection: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await Owner.Dialogs.ShowMessageAsync("Could not create folder", ex.Message);
        }
    }

    private Task ShowFailuresAsync(IReadOnlyList<OperationFailure> failures)
    {
        if (failures.Count == 0) return Task.CompletedTask;
        var lines = failures.Take(50).Select(f => $"{f.Path}: {f.Error}");
        if (failures.Count > 50) lines = lines.Append($"…and {failures.Count - 50:N0} more");
        return Owner.Dialogs.ShowMessageAsync($"{failures.Count:N0} items could not be processed", string.Join("\n", lines));
    }

    public void Dispose()
    {
        Owner.BackupStatus.Invalidated -= OnBackupStatusInvalidated;
        Owner.Versions.StatusChanged -= OnVersionsStatusChanged;
        _watcher?.Dispose();
        _refreshTimer.Stop();
        _loadCts?.Cancel();
        _operationCts?.Cancel();
    }
}
