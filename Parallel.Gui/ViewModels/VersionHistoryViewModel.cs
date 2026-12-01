using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Model;

namespace Parallel.Gui.ViewModels;

/// <summary>One row of the version timeline.</summary>
public sealed class VersionRow(FileVersion version, bool isFolder, bool isCurrent)
{
    public FileVersion Version { get; } = version;

    public string Title => Version.Kind switch
    {
        VersionKind.Deleted => "Deleted",
        VersionKind.Offloaded => "Freed up (online-only)",
        VersionKind.Added => Version.Number == 1 ? "First backed up" : "Created again",
        _ => isFolder ? "Contents changed" : "Changed",
    } + (isCurrent ? "  ·  current" : "");

    public string WhenText => Version.FirstSeen.ToLocalTime().ToString("g");

    public string Detail
    {
        get
        {
            List<string> parts = [];
            if (Version.Node is { Type: NodeType.File } node)
            {
                parts.Add(ByteSize.Format(node.Size));
                parts.Add("modified " + new DateTime(node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime().ToString("g"));
            }

            if (Version.LastSeen > Version.FirstSeen) parts.Add("until " + Version.LastSeen.ToLocalTime().ToString("g"));
            return string.Join("  ·  ", parts);
        }
    }

    public string RestorePointText => Version.RestorePoints.Count == 0 ? string.Empty : "★ " + string.Join(", ", Version.RestorePoints.Distinct());
    public bool HasRestorePoint => Version.RestorePoints.Count > 0;
    public bool CanRestore => Version.CanRestore && !isCurrent;
    public bool CanOpen => Version.Node is { Type: NodeType.File };
    public bool CanSaveCopy => Version.CanRestore;
}

/// <summary>
/// The browser's details pane: an item's backup status, why, and every version the vault has of it.
/// </summary>
public sealed partial class VersionHistoryViewModel(BrowserTabViewModel tab, string fullPath, string name, bool isFolder) : ObservableObject
{
    private CancellationTokenSource? _cts;

    public string FullPath { get; } = fullPath;
    public string Name { get; } = name;
    public bool IsFolder { get; } = isFolder;

    public ObservableCollection<VersionRow> Versions { get; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string Summary { get; set; } = string.Empty;
    [ObservableProperty] public partial string? Message { get; set; }

    public async Task LoadAsync()
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsLoading = true;
        Message = null;
        try
        {
            BrowserViewModel owner = tab.Pane.Owner;
            if (owner.BackupStatus.VaultFor(FullPath) is not { } vault)
            {
                Versions.Clear();
                Summary = "Not backed up";
                Message = "This isn't in a folder that is backed up. Right-click → Back up this folder to start keeping versions.";
                return;
            }

            AppConfig config = owner.Store.LoadConfig();
            PathFilter filter = new([.. Excludes.Defaults, .. config.ExcludesFor(vault)]);
            string? ignored = filter.Explain(FullPath, IsFolder) is { } why ? $"Ignored by the rule \"{why.Rule}\": changes are not backed up." : null;

            if (await owner.BackupStatus.ViewAsync(vault.Name, cts.Token) is not { } view)
            {
                Summary = $"Backed up to {vault.Name}";
                Message = owner.BackupStatus.ProblemOf(vault.Name) ?? $"Vault \"{vault.Name}\" can't be opened right now.";
                return;
            }

            FileHistoryResult history = await Task.Run(() => FileHistory.GetVersionsAsync(view.Repo, view.Snapshots, FullPath, Environment.MachineName, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            Versions.Clear();
            for (int i = history.Versions.Count - 1; i >= 0; i--) Versions.Add(new VersionRow(history.Versions[i], IsFolder, isCurrent: i == history.Versions.Count - 1 && Path.Exists(FullPath)));

            int restorable = history.Versions.Count(v => v.CanRestore);
            Summary = restorable switch
            {
                0 => $"No versions in {vault.Name} yet",
                1 => $"1 version in {vault.Name}",
                _ => $"{restorable:N0} versions in {vault.Name}",
            };
            List<string> notes = [];
            if (ignored != null) notes.Add(ignored);
            if (history.Versions.Count == 0) notes.Add("It will be saved with the next version (shortly after it changes).");
            if (history.Warnings.Count > 0) notes.Add($"{history.Warnings.Count:N0} backup(s) could not be read; run a check on the Maintenance page.");
            Message = notes.Count == 0 ? null : string.Join("\n", notes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Loading versions of {Path} failed", FullPath);
            Message = "Could not load versions: " + Services.ErrorText.Describe(ex);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) IsLoading = false;
        }
    }

    [RelayCommand]
    private Task Restore(VersionRow? row) => row == null ? Task.CompletedTask : tab.RestoreVersionAsync(FullPath, row.Version, target: null);

    [RelayCommand]
    private async Task SaveCopy(VersionRow? row)
    {
        if (row == null) return;
        if (await tab.Pane.Owner.Dialogs.PickFolderAsync("Save this version into…") is not { } target) return;
        await tab.RestoreVersionAsync(FullPath, row.Version, target);
    }

    [RelayCommand]
    private Task Open(VersionRow? row) => row == null ? Task.CompletedTask : tab.OpenVersionCopyAsync(FullPath, row.Version);

    [RelayCommand]
    private Task Refresh() => LoadAsync();
}
