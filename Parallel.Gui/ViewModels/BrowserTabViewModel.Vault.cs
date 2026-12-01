using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

/// <summary>Which rows the browser shows, by backup state.</summary>
public enum BrowserFilter
{
    All,
    BackedUp,
    ChangedOrNew,
    Ignored,
    Deleted,
    OnlineOnly,
}

/// <summary>
/// The browser as the centre of the app: per-file versions, restore, rollback, online-only files, and choosing what is backed up.
/// Reads use the status service's open vault; anything that writes opens the vault fresh (asking for a passphrase if needed).
/// </summary>
public sealed partial class BrowserTabViewModel
{
    public static IReadOnlyList<string> FilterNames { get; } = ["All items", "Backed up", "Changed or new", "Ignored", "Deleted", "Online-only"];

    /// <summary>The versions pane for the selected item (null when closed).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistoryOpen))]
    public partial VersionHistoryViewModel? History { get; set; }

    public bool IsHistoryOpen => History != null;

    [ObservableProperty] public partial int FilterIndex { get; set; }

    private BrowserFilter Filter => (BrowserFilter)FilterIndex;

    partial void OnFilterIndexChanged(int value) => _ = LoadAsync(keepSelection: true);

    private void ApplyFilter()
    {
        if (Filter == BrowserFilter.All) return;
        var keep = Entries.Where(Passes).ToList();
        if (keep.Count == Entries.Count) return;
        var selection = _selected;
        Entries.ResetWith(keep);
        _selected = selection.Where(keep.Contains).ToList();
        RestoreSelectionRequested?.Invoke(_selected);
        UpdateStatus();
    }

    private bool Passes(FileEntryViewModel e) => Filter switch
    {
        BrowserFilter.BackedUp => e.BackupState is BackupState.BackedUp or BackupState.Checking,
        BrowserFilter.ChangedOrNew => e.BackupState is BackupState.Changed or BackupState.New or BackupState.Checking,
        BrowserFilter.Ignored => e.BackupState == BackupState.Ignored,
        BrowserFilter.Deleted => e.BackupState == BackupState.Deleted || (e.IsDirectory && e.BackupState is BackupState.Changed or BackupState.Checking),
        BrowserFilter.OnlineOnly => e.BackupState == BackupState.Offloaded || (e.IsDirectory && e.BackupState is BackupState.Changed or BackupState.BackedUp or BackupState.Checking),
        _ => true,
    };

    private void OnSelectionChangedForVault()
    {
        // Follow the selection while the versions pane is open.
        if (History != null && _selectedWithGhosts is [var only] && !PathMap.Normalize(only.FullPath).Equals(PathMap.Normalize(History.FullPath), PathMap.Comparison))
            _ = ShowHistoryForAsync(only);
    }

    private void OnVersionsStatusChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (!IsBusy && CurrentPath.Length > 0) UpdateStatus();
    });

    /// <summary>What continuous versions are doing for the vault of the current folder.</summary>
    private string? VersionsNote()
    {
        if (CurrentPath.Length == 0 || Owner.BackupStatus.VaultFor(CurrentPath) is not { } vault) return null;
        return Owner.Versions.Status.TryGetValue(vault.Name, out string? status) ? status : null;
    }

    // ----- Version counts -----

    private async Task UpdateVersionCountsAsync(string folder, FolderBackupInfo info, CancellationToken ct)
    {
        if (!info.Inside || info.SnapshotTime == null) return;
        try
        {
            if (await Owner.BackupStatus.ViewAsync(info.VaultName, ct) is not { } view) return;
            Dictionary<string, int> counts = await Task.Run(() => FileHistory.CountVersionsAsync(view.Repo, view.Snapshots, folder, Environment.MachineName, ct), ct);
            if (ct.IsCancellationRequested) return;
            Dictionary<string, int> byName = new(counts, PathMap.Comparer);
            foreach (FileEntryViewModel entry in Entries)
            {
                if (byName.TryGetValue(entry.Name, out int n) && n > 0) entry.VersionsText = n == 1 ? "1" : n.ToString("N0");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Counting versions in {Folder} failed", folder);
        }
    }

    // ----- Versions pane -----

    [RelayCommand]
    private Task ShowHistory() => ShowHistoryForAsync(_selectedWithGhosts is [var only] ? only : null);

    [RelayCommand]
    private void CloseHistory() => History = null;

    internal async Task ShowHistoryForAsync(FileEntryViewModel? entry)
    {
        string path = entry?.FullPath ?? CurrentPath;
        bool isFolder = entry?.IsDirectory ?? true;
        VersionHistoryViewModel pane = new(this, path, entry?.Name ?? Header, isFolder);
        History = pane;
        await pane.LoadAsync();
    }

    // ----- Restore -----

    /// <summary>Restores the newest stored version of the selected items in place (deleted ones come back; changed files are replaced after asking).</summary>
    [RelayCommand]
    private async Task RestoreSelectedAsync()
    {
        IReadOnlyList<FileEntryViewModel> items = _selectedWithGhosts;
        if (items.Count == 0) return;
        bool replacing = items.Any(e => !e.IsGhost);
        if (replacing && !await Owner.Dialogs.ConfirmAsync("Restore",
                $"Replace {Describe(items)} with the newest version in the vault? The current state is saved as a version first, so you can go back to it.", "Restore"))
            return;

        await RestoreLatestAsync(items.Select(e => e.FullPath).ToList(), target: null, replacing);
    }

    [RelayCommand]
    private async Task RestoreSelectedAsCopyAsync()
    {
        IReadOnlyList<FileEntryViewModel> items = _selectedWithGhosts;
        if (items.Count == 0) return;
        if (await Owner.Dialogs.PickFolderAsync("Restore a copy into…") is not { } target) return;
        await RestoreLatestAsync(items.Select(e => e.FullPath).ToList(), target, replacing: false);
    }

    private async Task RestoreLatestAsync(IReadOnlyList<string> paths, string? target, bool replacing)
    {
        if (VaultForAction(paths[0]) is not { } vault) return;
        RestoreResult? result = null;
        await RunVaultJobAsync(vault, "Restoring…", async (config, repo, ct) =>
        {
            if (replacing) await SaveCurrentAsync(repo, config, vault, paths, ct);
            (string Id, Snapshot Snapshot) latest = LatestCovering(await repo.LoadSnapshotsAsync(ct), paths[0])
                ?? throw new InvalidOperationException("This computer has no backup of this folder in the vault yet.");
            result = await new RestoreEngine(repo, new RestoreOptions
            {
                Include = paths, Target = target, Overwrite = replacing ? OverwriteMode.IfChanged : OverwriteMode.Never, SkipOffloaded = false,
            }).RunAsync(latest.Snapshot, ct);
        });

        if (result != null) await ReportRestoreAsync("Restore", result, target);
    }

    /// <summary>Restores one version of a file (or a folder as it was then), in place or as a copy.</summary>
    internal async Task RestoreVersionAsync(string path, FileVersion version, string? target)
    {
        if (VaultForAction(path) is not { } vault) return;
        bool inPlace = target == null;
        if (inPlace && Path.Exists(path) && !await Owner.Dialogs.ConfirmAsync("Restore version",
                $"Replace \"{Path.GetFileName(path)}\" with version {version.Number} from {version.FirstSeen.ToLocalTime():g}? The current state is saved as a version first.", "Restore"))
            return;

        RestoreResult? result = null;
        await RunVaultJobAsync(vault, $"Restoring version {version.Number}…", async (config, repo, ct) =>
        {
            if (inPlace) await SaveCurrentAsync(repo, config, vault, [path], ct);
            result = await new RestoreEngine(repo, new RestoreOptions
            {
                Include = [path], Target = target, Overwrite = OverwriteMode.IfChanged,
            }).RunAsync(version.Snapshot, ct);
        });

        if (result != null) await ReportRestoreAsync("Restore version", result, target);
    }

    /// <summary>Extracts one version of a file to a temporary folder and opens it, without touching the original.</summary>
    internal async Task OpenVersionCopyAsync(string path, FileVersion version)
    {
        if (version.Node is not { Type: NodeType.File } node || VaultForAction(path) is not { } vault) return;
        string folder = Path.Combine(Path.GetTempPath(), "Parallel", "versions");
        string name = $"{Path.GetFileNameWithoutExtension(path)} (version {version.Number}, {version.FirstSeen.ToLocalTime():yyyy-MM-dd HHmm}){Path.GetExtension(path)}";
        string dest = Path.Combine(folder, name);
        bool ok = await RunVaultJobAsync(vault, "Opening a copy…", async (_, repo, ct) =>
        {
            Directory.CreateDirectory(folder);
            string temp = dest + ".part";
            await using (FileStream output = File.Create(temp)) await FileHistory.WriteContentAsync(repo, node, output, ct);
            File.Move(temp, dest, overwrite: true);
        }, notify: false);

        if (!ok) return;
        try { Core.Files.Platform.ShellIntegration.Open(dest); }
        catch (Exception ex) { StatusText = $"Saved a copy to {dest}, but could not open it: {ex.Message}"; }
    }

    /// <summary>Before replacing files, records their current state so the restore can be undone.</summary>
    private static async Task SaveCurrentAsync(Repository repo, AppConfig config, VaultConfig vault, IReadOnlyList<string> paths, CancellationToken ct)
    {
        List<string> present = paths.Where(Path.Exists).ToList();
        if (present.Count == 0) return;
        await VaultJobs.BackupAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore, tags: [SnapshotTags.Auto], changedPaths: present), ct);
    }

    private async Task ReportRestoreAsync(string title, RestoreResult result, string? target)
    {
        StringBuilder sb = new();
        sb.AppendLine($"Restored {result.Restored:N0} file(s), {ByteSize.Format(result.Bytes)}{(target != null ? $" to {target}" : "")}.");
        if (result.Unchanged > 0) sb.AppendLine($"{result.Unchanged:N0} already up to date.");
        if (result.Skipped > 0) sb.AppendLine($"{result.Skipped:N0} left as they were (a file with that name exists).");
        AppendErrors(sb, result.Errors, "could not be restored (existing files were left untouched)");
        StatusText = result.Errors.Count == 0 ? $"{title}: done." : $"{title}: {result.Errors.Count:N0} error(s).";
        if (result.Errors.Count > 0 || result.Skipped > 0 || target != null) await Owner.Dialogs.ShowMessageAsync(title, sb.ToString().TrimEnd());
    }

    // ----- Rollback and restore points -----

    [RelayCommand]
    private async Task CreateRestorePointAsync()
    {
        VaultConfig? vault = Owner.BackupStatus.VaultFor(CurrentPath) ?? await ChooseVaultAsync("Create restore point", "Which vault should hold the restore point?");
        if (vault == null) return;
        string? name = await Owner.Dialogs.PromptTextAsync("Create restore point",
            $"A restore point saves everything \"{vault.Name}\" backs up as it is right now. It is kept until you delete it.\n\nName:",
            $"Restore point {DateTime.Now:g}");
        if (string.IsNullOrWhiteSpace(name)) return;

        BackupResult? point = null;
        await RunVaultJobAsync(vault, "Creating restore point…", async (config, repo, ct) =>
            point = await VaultJobs.CreateRestorePointAsync(repo, vault, config.Ignore, name.Trim(), null, ct));
        if (point != null)
        {
            StatusText = $"Restore point \"{name.Trim()}\" created ({point.Snapshot.Summary.Files:N0} files).";
            if (point.Errors.Count > 0)
            {
                StringBuilder sb = new($"The restore point was created, but some items could not be read and kept their previous version:\n");
                AppendErrors(sb, point.Errors, "could not be read");
                await Owner.Dialogs.ShowMessageAsync("Create restore point", sb.ToString().TrimEnd());
            }
        }
    }

    /// <summary>Rolls the selected folder (or the current one) back to a restore point or an earlier version, after a preview.</summary>
    [RelayCommand]
    private async Task RollBackAsync()
    {
        string folder = _selectedWithGhosts is [{ IsDirectory: true } dir] ? dir.FullPath : CurrentPath;
        if (VaultForAction(folder) is not { } vault) return;
        if (await Owner.BackupStatus.ViewAsync(vault.Name, CancellationToken.None) is not { } view)
        {
            await Owner.Dialogs.ShowMessageAsync("Roll back", Owner.BackupStatus.ProblemOf(vault.Name) ?? $"Vault \"{vault.Name}\" can't be opened.");
            return;
        }

        List<(string Id, Snapshot Snapshot)> choices = view.Snapshots
            .Where(s => s.Snapshot.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && Covers(s.Snapshot, folder))
            .OrderByDescending(s => s.Snapshot.IsRestorePoint)
            .ThenByDescending(s => s.Snapshot.Time)
            .ToList();
        if (choices.Count == 0)
        {
            await Owner.Dialogs.ShowMessageAsync("Roll back", "There are no backups of this folder from this computer yet.");
            return;
        }

        List<string> labels = choices.Select(c => c.Snapshot.IsRestorePoint
            ? $"★ {c.Snapshot.Name ?? "Restore point"} — {c.Snapshot.Time.ToLocalTime():g}"
            : $"{c.Snapshot.Time.ToLocalTime():g}  ({c.Snapshot.Summary.FilesNew + c.Snapshot.Summary.FilesChanged:N0} changed)").ToList();
        if (await Owner.Dialogs.ChooseAsync("Roll back", $"Roll \"{folder}\" back to how it was at:", labels, "Preview") is not { } index) return;
        Snapshot snapshot = choices[index].Snapshot;

        RestoreResult? preview = null;
        bool ok = await RunVaultJobAsync(vault, "Working out what would change…", async (config, repo, ct) =>
            preview = (await VaultJobs.RollbackAsync(repo, vault, config.Ignore, snapshot, [folder], dryRun: true, null, ct)).Result, notify: false);
        if (!ok || preview == null) return;

        long replace = preview.WouldReplace.Count, add = preview.Restored - replace;
        if (preview.Restored == 0 && preview.Removed.Count == 0)
        {
            await Owner.Dialogs.ShowMessageAsync("Roll back", "This folder already matches that point in time.");
            return;
        }

        StringBuilder sb = new();
        sb.AppendLine($"Roll \"{folder}\" back to {labels[index].TrimStart('★', ' ')}:");
        sb.AppendLine();
        if (add > 0) sb.AppendLine($"• {add:N0} file(s) brought back");
        if (replace > 0) sb.AppendLine($"• {replace:N0} file(s) replaced by their earlier version");
        if (preview.Removed.Count > 0)
        {
            sb.AppendLine($"• {preview.Removed.Count:N0} item(s) that didn't exist then moved to the {DialogService.TrashName}:");
            foreach (string removed in preview.Removed.Take(8)) sb.AppendLine($"    {Path.GetRelativePath(folder, removed)}");
            if (preview.Removed.Count > 8) sb.AppendLine($"    … and {preview.Removed.Count - 8:N0} more");
        }

        sb.AppendLine();
        sb.AppendLine("A restore point of how things are now is made first, so you can undo this. Ignored files are not touched.");
        if (!await Owner.Dialogs.ConfirmAsync("Roll back", sb.ToString().TrimEnd(), "Roll back", danger: true)) return;

        RestoreResult? result = null;
        await RunVaultJobAsync(vault, "Rolling back…", async (config, repo, ct) =>
            result = (await VaultJobs.RollbackAsync(repo, vault, config.Ignore, snapshot, [folder], dryRun: false, null, ct)).Result);
        if (result == null) return;

        StringBuilder done = new($"Rolled back: {result.Restored:N0} file(s) restored, {result.Removed.Count:N0} item(s) moved to the {DialogService.TrashName}.\n");
        AppendErrors(done, result.Errors, "could not be rolled back");
        StatusText = result.Errors.Count == 0 ? "Rollback complete." : $"Rollback finished with {result.Errors.Count:N0} error(s).";
        await Owner.Dialogs.ShowMessageAsync("Roll back", done.ToString().TrimEnd());
    }

    // ----- Online-only -----

    [RelayCommand]
    private async Task FreeUpSpaceAsync()
    {
        List<FileEntryViewModel> items = _selected.Where(e => !e.IsGhost).ToList();
        if (items.Count == 0 || VaultForAction(items[0].FullPath) is not { } vault) return;
        string where = vault.Type == VaultType.Local ? $"the vault at {vault.Path} (keep that drive connected to open them)" : $"the vault \"{vault.Name}\"";
        if (!await Owner.Dialogs.ConfirmAsync("Free up space",
                $"Keep {Describe(items)} only in {where} and remove {(items.Count == 1 ? "it" : "them")} from this computer?\n\n" +
                "Everything is backed up and checked against the vault before anything is removed. Double-click an online-only item to download it again.",
                "Free up space"))
            return;

        OffloadResult? result = null;
        await RunVaultJobAsync(vault, "Backing up, verifying and freeing up space…", async (config, repo, ct) =>
            result = await Offload.FreeUpAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore), items.Select(e => e.FullPath).ToList(), ct));
        if (result == null) return;

        StatusText = $"Freed {ByteSize.Format(result.Bytes)} ({result.Freed.Count:N0} files).";
        if (result.Kept.Count > 0)
        {
            StringBuilder sb = new($"Freed {ByteSize.Format(result.Bytes)}. {result.Kept.Count:N0} item(s) were kept on this computer:\n");
            AppendErrors(sb, result.Kept, "");
            await Owner.Dialogs.ShowMessageAsync("Free up space", sb.ToString().TrimEnd());
        }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        List<FileEntryViewModel> items = _selectedWithGhosts.Where(e => e.IsGhost).ToList();
        if (items.Count == 0 || VaultForAction(items[0].FullPath) is not { } vault) return;
        RestoreResult? result = null;
        await RunVaultJobAsync(vault, "Downloading…", async (config, repo, ct) =>
            result = await Offload.DownloadAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore), items.Select(e => e.FullPath).ToList(), null, ct));
        if (result != null) await ReportRestoreAsync("Download", result, null);
    }

    [RelayCommand]
    private async Task DeleteFromVaultAsync()
    {
        List<FileEntryViewModel> items = _selectedWithGhosts.Where(e => e.IsOffloaded).ToList();
        if (items.Count == 0 || VaultForAction(items[0].FullPath) is not { } vault) return;
        if (!await Owner.Dialogs.ConfirmAsync("Delete from vault",
                $"Stop keeping {Describe(items)}? {(items.Count == 1 ? "It is" : "They are")} only in the vault, not on this computer. " +
                "Older versions stay restorable until the retention policy removes them.", "Delete from vault", danger: true))
            return;

        int removed = 0;
        await RunVaultJobAsync(vault, "Removing from the vault…", async (config, repo, ct) =>
            removed = await Offload.DeleteFromVaultAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore), items.Select(e => e.FullPath).ToList(), ct));
        StatusText = $"Removed {removed:N0} item(s) from the vault.";
    }

    // ----- What is backed up -----

    [RelayCommand]
    private async Task BackUpNowAsync()
    {
        string path = _selected is [var only] ? only.FullPath : CurrentPath;
        if (VaultForAction(path, quiet: true) is not { } vault)
        {
            await BackUpThisFolderAsync();
            return;
        }

        List<string> changed = _selected.Count > 0 ? _selected.Select(e => e.FullPath).ToList() : [CurrentPath];
        if (Owner.Versions.BackUpNow(vault.Name, changed))
        {
            StatusText = $"Saving a version to {vault.Name}…";
            return;
        }

        BackupResult? result = null;
        await RunVaultJobAsync(vault, "Backing up…", async (config, repo, ct) =>
            result = await VaultJobs.BackupAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore, tags: [SnapshotTags.Auto], changedPaths: changed), ct));
        if (result != null) StatusText = result.Skipped ? "Already up to date." : $"Version saved ({result.Snapshot.Summary.FilesNew + result.Snapshot.Summary.FilesChanged:N0} changed).";
    }

    /// <summary>Adds the selected folders (or the current one) to a vault's backed-up folders.</summary>
    [RelayCommand]
    private async Task BackUpThisFolderAsync()
    {
        List<string> paths = _selected.Count > 0 ? _selected.Select(e => e.FullPath).ToList() : [CurrentPath];
        if (paths.FirstOrDefault(p => Owner.BackupStatus.VaultFor(p) != null) is { } covered)
        {
            await Owner.Dialogs.ShowMessageAsync("Back up", $"\"{covered}\" is already backed up to {Owner.BackupStatus.VaultFor(covered)!.Name}.");
            return;
        }

        if (await ChooseVaultAsync("Back up", $"Back up {(paths.Count == 1 ? $"\"{paths[0]}\"" : $"{paths.Count:N0} items")} to which vault?") is not { } vault) return;
        Owner.Store.Update(vault.Name, v =>
        {
            foreach (string p in paths.Select(PathMap.Normalize))
            {
                // A folder that contains existing sources replaces them.
                v.Sources.RemoveAll(s => PathMap.IsUnder(PathMap.Normalize(s), p));
                v.Sources.Add(p);
            }
        });
        StatusText = $"Added to {vault.Name}; saving the first version…";
        if (!Owner.Versions.BackUpNow(vault.Name))
            await RunVaultJobAsync(vault, "Backing up…", (config, repo, ct) => VaultJobs.BackupAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore, tags: [SnapshotTags.Auto]), ct));
    }

    /// <summary>Stops backing up a source folder (its versions stay in the vault), or ignores an item inside one.</summary>
    [RelayCommand]
    private async Task StopBackingUpAsync()
    {
        if (_selected is not [var entry] || VaultForAction(entry.FullPath) is not { } vault) return;
        string path = PathMap.Normalize(entry.FullPath);
        bool isSource = vault.Sources.Any(s => PathMap.Normalize(s).Equals(path, PathMap.Comparison));
        if (!isSource)
        {
            await IgnoreAsync();
            return;
        }

        if (!await Owner.Dialogs.ConfirmAsync("Stop backing up",
                $"Stop backing up \"{path}\" to {vault.Name}? Its existing versions stay in the vault (the newest is always kept), but changes are no longer saved.", "Stop backing up"))
            return;
        Owner.Store.Update(vault.Name, v => v.Sources.RemoveAll(s => PathMap.Normalize(s).Equals(path, PathMap.Comparison)));
    }

    [RelayCommand]
    private async Task IgnoreAsync()
    {
        List<FileEntryViewModel> items = _selected.ToList();
        if (items.Count == 0 || VaultForAction(items[0].FullPath) is not { } vault) return;
        int? scope = await Owner.Dialogs.ChooseAsync("Ignore", $"Stop backing up {Describe(items)}? Versions already in the vault are kept.",
            [$"Only for vault \"{vault.Name}\"", "For every vault on this computer (global ignore rule)"], "Ignore");
        if (scope is not { } s) return;

        List<string> rules = items.Select(e => PathMap.Normalize(e.FullPath) + (e.IsDirectory ? Path.DirectorySeparatorChar.ToString() : "")).ToList();
        if (s == 0) Owner.Store.Update(vault.Name, v => v.Excludes.AddRange(rules.Where(r => !v.Excludes.Contains(r))));
        else Owner.Store.UpdateIgnore(list => list.AddRange(rules.Where(r => !list.Contains(r))));
        Owner.BackupStatus.Invalidate();
    }

    [RelayCommand]
    private async Task UnignoreAsync()
    {
        if (_selected is not [var entry] || VaultForAction(entry.FullPath) is not { } vault) return;
        AppConfig config = Owner.Store.LoadConfig();
        PathFilter all = new([.. Excludes.Defaults, .. config.ExcludesFor(vault)]);
        if (all.Explain(entry.FullPath, entry.IsDirectory) is not { } why)
        {
            StatusText = $"\"{entry.Name}\" is not ignored.";
            return;
        }

        bool inVault = vault.Excludes.Contains(why.Rule), global = config.Ignore.Contains(why.Rule);
        string exact = PathMap.Normalize(why.MatchedPath);
        bool isPathRule = PathMap.Normalize(why.Rule.TrimEnd('/', '\\')).Equals(exact, PathMap.Comparison);
        if (!isPathRule || (!inVault && !global))
        {
            string where = inVault ? $"vault \"{vault.Name}\"'s excludes (Backup page)" : global ? "the global ignore rules (Settings)" : "Parallel's built-in rules";
            await Owner.Dialogs.ShowMessageAsync("Ignored by a rule",
                $"\"{entry.Name}\" is ignored by the rule \"{why.Rule}\" in {where}, which may also cover other items. Change that rule to back it up.");
            return;
        }

        if (inVault) Owner.Store.Update(vault.Name, v => v.Excludes.Remove(why.Rule));
        if (global) Owner.Store.UpdateIgnore(list => list.Remove(why.Rule));
        Owner.BackupStatus.Invalidate();
        Owner.Versions.BackUpNow(vault.Name, [entry.FullPath]);
    }

    // ----- Helpers -----

    private VaultConfig? VaultForAction(string path, bool quiet = false)
    {
        VaultConfig? vault = Owner.BackupStatus.VaultFor(path);
        if (vault == null && !quiet) StatusText = "This isn't in a backed-up folder. Right-click → Back up this folder to start.";
        return vault;
    }

    private async Task<VaultConfig?> ChooseVaultAsync(string title, string message)
    {
        List<VaultConfig> vaults = Owner.Store.LoadVaults().ToList();
        if (vaults.Count == 0)
        {
            await Owner.Dialogs.ShowMessageAsync(title, "Add a vault on the Vaults page first.");
            return null;
        }

        if (vaults.Count == 1) return vaults[0];
        return await Owner.Dialogs.ChooseAsync(title, message, vaults.Select(v => $"{v.Name}  ({v.Describe()})").ToList(), "OK") is { } i ? vaults[i] : null;
    }

    /// <summary>Runs a vault operation with the busy bar. Returns false if it failed or was cancelled (an error was shown).</summary>
    private async Task<bool> RunVaultJobAsync(VaultConfig vault, string busyText, Func<AppConfig, Repository, CancellationToken, Task> work, bool notify = true)
    {
        if (IsBusy) return false;
        IsBusy = true;
        BusyText = busyText;
        Progress = 0;
        using var cts = _operationCts = new CancellationTokenSource();
        try
        {
            AppConfig config = Owner.Store.LoadConfig();
            VaultConfig current = config.Find(vault.Name) ?? vault;
            await Task.Run(async () =>
            {
                await using Repository repo = await Owner.Session.OpenAsync(current, cts.Token);
                await work(config, repo, cts.Token);
            }, cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[{Vault}] {Operation} failed", vault.Name, busyText);
            await Owner.Dialogs.ShowMessageAsync("Parallel", ErrorText.Describe(ex));
            return false;
        }
        finally
        {
            _operationCts = null;
            IsBusy = false;
            if (notify) Owner.Store.NotifySnapshotsChanged();
            await LoadAsync(keepSelection: true);
            if (History != null) _ = History.LoadAsync();
        }
    }

    private static (string Id, Snapshot Snapshot)? LatestCovering(List<(string Id, Snapshot Snapshot)> snapshots, string path) =>
        snapshots.Where(s => s.Snapshot.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && Covers(s.Snapshot, path))
            .Select(s => ((string, Snapshot)?)s).LastOrDefault();

    private static bool Covers(Snapshot snapshot, string path) => snapshot.Paths.Any(p => PathMap.IsUnder(PathMap.Normalize(path), PathMap.Normalize(p)));

    private static string Describe(IReadOnlyList<FileEntryViewModel> items) =>
        items is [var one] ? $"\"{one.Name}\"" : $"{items.Count:N0} items";

    private static void AppendErrors(StringBuilder sb, IReadOnlyList<EngineError> errors, string what)
    {
        if (errors.Count == 0) return;
        sb.AppendLine();
        if (what.Length > 0) sb.AppendLine($"{errors.Count:N0} item(s) {what}:");
        foreach (EngineError e in errors.Take(20)) sb.AppendLine($"  {e.Path}: {e.Message}");
        if (errors.Count > 20) sb.AppendLine($"  … and {errors.Count - 20:N0} more (see the log)");
    }
}
