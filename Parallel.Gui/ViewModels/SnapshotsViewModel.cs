using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public sealed class SnapshotRow(string id, Snapshot snapshot)
{
    public string Id { get; } = id;
    public Snapshot Snapshot { get; } = snapshot;
    public string ShortId => Id[..8];
    public string TimeText => Snapshot.Time.ToLocalTime().ToString("g");
    public string Host => Snapshot.Host;
    public string OsText => SnapshotPaths.DisplayName(SnapshotPaths.OsOf(Snapshot));
    public string TagsText => string.Join(", ", Snapshot.Tags);
    public bool HasTags => Snapshot.Tags.Count > 0;
    public string SizeText => ByteSize.Format(Snapshot.Summary.Bytes);
    public string FilesText => $"{Snapshot.Summary.Files:N0} files";
    public string PathsText => string.Join("   ", Snapshot.Paths);
}

public sealed partial class SnapshotEntryRow(Node node) : ObservableObject
{
    public Node Node { get; } = node;
    public string Name => Node.Name;
    public bool IsDirectory => Node.Subtree != null;
    public StreamGeometry Icon => IsDirectory ? Icons.Folder : Icons.File;
    public string SizeText => Node.Type == NodeType.File ? ByteSize.Format(Node.Size) : Node.Type == NodeType.Symlink ? "→ " + Node.LinkTarget : string.Empty;
    public string ModifiedText => new DateTime(Node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime().ToString("g");
    public bool IsStale => Node.Extended?.ContainsKey(BackupEngine.StaleKey) == true;

    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>Lists a vault's snapshots, browses their contents, restores and forgets.</summary>
public partial class SnapshotsViewModel : VaultPageViewModel
{
    private Repository? _browseRepo;
    private string? _browseVault;
    private readonly List<(string Name, string TreeId)> _trail = [];
    private string? _rootTree;
    private int _browseVersion;
    private bool _autoDescend;

    public SnapshotsViewModel(VaultStore store, VaultSession session, IDialogService dialogs) : base(store, session, dialogs)
    {
    }

    public override string Title => "Snapshots";
    public override StreamGeometry Icon => Icons.History;

    public ObservableCollection<SnapshotRow> Snapshots { get; } = [];
    public ObservableCollection<SnapshotEntryRow> Entries { get; } = [];

    [ObservableProperty] public partial SnapshotRow? SelectedSnapshot { get; set; }
    [ObservableProperty] public partial string BrowsePath { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsLoadingTree { get; set; }

    public bool HasSnapshot => SelectedSnapshot != null;
    public bool CanGoUp => _trail.Count > 0;

    private SnapshotOs Os => SelectedSnapshot is { } s ? SnapshotPaths.OsOf(s.Snapshot) : SnapshotPaths.Current;

    public override void OnActivated()
    {
        base.OnActivated();
        if (Snapshots.Count == 0 && SelectedVaultName != null && !IsBusy) _ = RefreshAsync();
    }

    protected override void OnSelectedVaultChanged()
    {
        Snapshots.Clear();
        Entries.Clear();
        SelectedSnapshot = null;
        _ = CloseBrowseRepoAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        List<(string Id, Snapshot Snapshot)> loaded = [];
        await CloseBrowseRepoAsync();
        bool ok = await RunWithVaultAsync("Loading snapshots…", async (_, repo, ct) => loaded = await repo.LoadSnapshotsAsync(ct));
        if (!ok) return;

        string? keep = SelectedSnapshot?.Id;
        Snapshots.Clear();
        foreach ((string id, Snapshot snapshot) in Enumerable.Reverse(loaded)) Snapshots.Add(new SnapshotRow(id, snapshot));
        SelectedSnapshot = Snapshots.FirstOrDefault(s => s.Id == keep) ?? Snapshots.FirstOrDefault();
        StatusText = Snapshots.Count switch { 0 => "This vault has no snapshots yet.", 1 => "1 snapshot.", var n => $"{n} snapshots." };
    }

    partial void OnSelectedSnapshotChanged(SnapshotRow? value)
    {
        OnPropertyChanged(nameof(HasSnapshot));
        _trail.Clear();
        _rootTree = value?.Snapshot.Tree;
        _autoDescend = true;
        _ = LoadTreeAsync();
    }

    private async Task<Repository?> BrowseRepoAsync()
    {
        if (SelectedVault is not { } vault) return null;
        if (_browseRepo != null && _browseVault == vault.Name) return _browseRepo;
        await CloseBrowseRepoAsync();
        _browseRepo = await Task.Run(() => Session.OpenAsync(vault, CancellationToken.None));
        _browseVault = vault.Name;
        return _browseRepo;
    }

    private async Task CloseBrowseRepoAsync()
    {
        Repository? repo = _browseRepo;
        _browseRepo = null;
        _browseVault = null;
        if (repo != null) await repo.DisposeAsync();
    }

    private async Task LoadTreeAsync()
    {
        int version = ++_browseVersion;
        Entries.Clear();
        UpdateBrowsePath();
        string? treeId = _trail.Count > 0 ? _trail[^1].TreeId : _rootTree;
        if (treeId == null) return;

        IsLoadingTree = true;
        try
        {
            Repository? repo = await BrowseRepoAsync();
            if (repo == null) return;
            Tree tree = await Task.Run(() => repo.LoadTreeAsync(treeId, CancellationToken.None));
            if (version != _browseVersion) return;
            // On first open, skip down the single-folder chain (C: > Users > me) to where the backed-up folders begin.
            while (_autoDescend && tree.Nodes is [{ Subtree: { } only } single] && !IsSourcePath(_trail.Select(t => t.Name).ToList()))
            {
                _trail.Add((single.Name, only));
                tree = await Task.Run(() => repo.LoadTreeAsync(only, CancellationToken.None));
                if (version != _browseVersion) return;
            }

            _autoDescend = false;
            UpdateBrowsePath();
            foreach (Node node in tree.Nodes.OrderByDescending(n => n.Subtree != null).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
                Entries.Add(new SnapshotEntryRow(node));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusText = "Could not open the snapshot: " + ErrorText.Describe(ex);
        }
        finally
        {
            if (version == _browseVersion) IsLoadingTree = false;
        }
    }

    private bool IsSourcePath(List<string> parts)
    {
        if (SelectedSnapshot is not { } row || parts.Count == 0) return false;
        string path = SnapshotPaths.Format(parts, Os);
        return row.Snapshot.Paths.Any(p => string.Equals(p.TrimEnd('\\', '/'), path, SnapshotPaths.Comparison(Os)));
    }

    private void UpdateBrowsePath()
    {
        BrowsePath = _trail.Count == 0 ? "All backed-up locations" : SnapshotPaths.Format(_trail.Select(t => t.Name).ToList(), Os);
        OnPropertyChanged(nameof(CanGoUp));
    }

    [RelayCommand]
    private async Task OpenEntryAsync(SnapshotEntryRow? entry)
    {
        if (entry?.Node.Subtree is not { } subtree) return;
        _trail.Add((entry.Name, subtree));
        await LoadTreeAsync();
    }

    [RelayCommand]
    private async Task UpAsync()
    {
        if (_trail.Count == 0) return;
        _trail.RemoveAt(_trail.Count - 1);
        await LoadTreeAsync();
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (SelectedSnapshot is not { } row) return;
        SnapshotOs os = Os;
        List<string> current = _trail.Select(t => t.Name).ToList();
        List<string> include = Entries.Where(e => e.IsChecked).Select(e => SnapshotPaths.Format([.. current, e.Name], os)).ToList();
        if (include.Count == 0 && current.Count > 0) include.Add(SnapshotPaths.Format(current, os));

        string what = include.Count switch
        {
            0 => $"everything in snapshot {row.ShortId} ({row.TimeText})",
            1 => $"{include[0]} from snapshot {row.ShortId}",
            var n => $"{n} selected items from snapshot {row.ShortId}",
        };
        if (await Dialogs.ChooseRestoreAsync(what, SnapshotPaths.IsNative(os)) is not { } choice) return;

        if (!choice.DryRun && choice.Target == null && choice.Overwrite != OverwriteMode.Never &&
            !await Dialogs.ConfirmAsync("Restore to original locations",
                $"Restore {what} to the original locations? Changed files will be replaced by the snapshot version.", "Restore"))
            return;

        GuiProgress progress = new();
        DispatcherTimer timer = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            ProgressSnapshot p = progress.Snapshot();
            StatusText = $"{(choice.DryRun ? "Planning" : "Restoring")}… {p.ItemsDone:N0} items, {ByteSize.Format(p.BytesDone)}";
        });
        timer.Start();

        RestoreResult? result = null;
        bool ok = await RunWithVaultAsync(choice.DryRun ? "Planning restore…" : "Restoring…", async (_, repo, ct) =>
        {
            RestoreOptions options = new() { Include = include, Target = choice.Target, Overwrite = choice.Overwrite, DryRun = choice.DryRun, Progress = progress };
            result = await new RestoreEngine(repo, options).RunAsync(row.Snapshot, ct);
        });
        timer.Stop();
        if (!ok || result == null) return;

        string where = choice.Target ?? "the original locations";
        StringBuilder sb = new();
        sb.AppendLine($"{(choice.DryRun ? "Would restore" : "Restored")} {result.Restored:N0} file(s), {ByteSize.Format(result.Bytes)} to {where}.");
        sb.AppendLine($"{result.Unchanged:N0} already up to date, {result.Skipped:N0} skipped.");
        if (result.Renamed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{result.Renamed.Count:N0} item(s) {(choice.DryRun ? "would be" : "were")} stored under a different name, because this system can't hold the original name:");
            foreach ((string from, string to) in result.Renamed.Take(20)) sb.AppendLine($"  {from} → {to}");
            if (result.Renamed.Count > 20) sb.AppendLine($"  … and {result.Renamed.Count - 20:N0} more (see the log)");
        }

        if (result.Errors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{result.Errors.Count:N0} item(s) could not be restored (existing files were left untouched):");
            foreach (EngineError e in result.Errors.Take(20)) sb.AppendLine($"  {e.Path}: {e.Message}");
            foreach (EngineError e in result.Errors) Log.Warning("Restore error {Path}: {Message}", e.Path, e.Message);
        }

        StatusText = result.Errors.Count == 0 ? (choice.DryRun ? "Dry run complete." : "Restore complete.") : $"Restore finished with {result.Errors.Count:N0} error(s).";
        await Dialogs.ShowMessageAsync(choice.DryRun ? "Dry run" : "Restore", sb.ToString().TrimEnd());
    }

    [RelayCommand]
    private async Task ForgetAsync()
    {
        if (SelectedSnapshot is not { } row) return;
        if (!await Dialogs.ConfirmAsync("Forget snapshot",
                $"Forget snapshot {row.ShortId} from {row.TimeText} ({row.Host})? Its files stay in the vault until you prune on the Maintenance page.",
                "Forget", danger: true))
            return;

        bool ok = await RunWithVaultAsync("Forgetting snapshot…", (_, repo, ct) => SnapshotOperations.ForgetAsync(repo, [row.Id], ct));
        if (ok) Store.NotifySnapshotsChanged();
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    private async Task ApplyRetentionAsync()
    {
        if (SelectedVault is not { } vault) return;
        RetentionPolicy policy = vault.Retention.ToPolicy();
        if (policy.IsEmpty)
        {
            await Dialogs.ShowMessageAsync("Retention", "This vault's retention policy keeps nothing. Set it up on the Maintenance page first.");
            return;
        }

        List<(string Id, Snapshot Snapshot)> forget = policy.Apply(Snapshots.Reverse().Select(s => (s.Id, s.Snapshot))).Forget;
        if (forget.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Retention", "Every snapshot is kept by the retention policy; nothing to forget.");
            return;
        }

        if (!await Dialogs.ConfirmAsync("Apply retention policy",
                $"Forget {forget.Count:N0} of {Snapshots.Count:N0} snapshots that the retention policy does not keep, then prune the data only they used?",
                "Forget and prune", danger: true))
            return;

        RetentionResult? result = null;
        bool ok = await RunWithVaultAsync("Forgetting and pruning…", async (_, repo, ct) => result = await VaultJobs.ApplyRetentionAsync(repo, policy, null, ct));
        if (ok) Store.NotifySnapshotsChanged();
        if (ok && result != null)
        {
            await RefreshAsync();
            StatusText = $"Forgot {result.Forgotten:N0} snapshots and freed {ByteSize.Format(result.Pruned.BytesFreed)}.";
        }
    }
}
