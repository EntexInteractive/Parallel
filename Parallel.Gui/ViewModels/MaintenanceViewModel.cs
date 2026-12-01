using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Backends;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Files.Formatting;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

/// <summary>Retention policy, integrity check, prune, stale locks and vault statistics.</summary>
public partial class MaintenanceViewModel : VaultPageViewModel
{
    private bool _loading;

    public MaintenanceViewModel(VaultStore store, VaultSession session, IDialogService dialogs) : base(store, session, dialogs)
    {
        LoadSelected();
    }

    public override string Title => "Maintenance";
    public override StreamGeometry Icon => Icons.Wrench;

    [ObservableProperty] public partial decimal? KeepLast { get; set; }
    [ObservableProperty] public partial decimal? KeepHourly { get; set; }
    [ObservableProperty] public partial decimal? KeepDaily { get; set; }
    [ObservableProperty] public partial decimal? KeepWeekly { get; set; }
    [ObservableProperty] public partial decimal? KeepMonthly { get; set; }
    [ObservableProperty] public partial decimal? KeepYearly { get; set; }
    [ObservableProperty] public partial decimal? KeepWithinDays { get; set; }

    [ObservableProperty] public partial bool ReadData { get; set; }
    [ObservableProperty] public partial decimal? SubsetPercent { get; set; } = 100;
    [ObservableProperty] public partial bool PruneDryRun { get; set; }
    [ObservableProperty] public partial string Report { get; set; } = string.Empty;

    public bool HasReport => Report.Length > 0;
    partial void OnReportChanged(string value) => OnPropertyChanged(nameof(HasReport));

    protected override void OnSelectedVaultChanged()
    {
        LoadSelected();
        Report = string.Empty;
    }

    protected override void OnVaultsReloaded() => LoadSelected();

    private void LoadSelected()
    {
        _loading = true;
        try
        {
            RetentionConfig r = SelectedVault?.Retention ?? new RetentionConfig();
            KeepLast = r.Last;
            KeepHourly = r.Hourly;
            KeepDaily = r.Daily;
            KeepWeekly = r.Weekly;
            KeepMonthly = r.Monthly;
            KeepYearly = r.Yearly;
            KeepWithinDays = r.WithinDays;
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

    private static int N(decimal? value) => Math.Max(Core.Engine.RetentionPolicy.Unlimited, (int)(value ?? 0));

    partial void OnKeepLastChanged(decimal? value) => Save(v => v.Retention.Last = N(value));
    partial void OnKeepHourlyChanged(decimal? value) => Save(v => v.Retention.Hourly = N(value));
    partial void OnKeepDailyChanged(decimal? value) => Save(v => v.Retention.Daily = N(value));
    partial void OnKeepWeeklyChanged(decimal? value) => Save(v => v.Retention.Weekly = N(value));
    partial void OnKeepMonthlyChanged(decimal? value) => Save(v => v.Retention.Monthly = N(value));
    partial void OnKeepYearlyChanged(decimal? value) => Save(v => v.Retention.Yearly = N(value));
    partial void OnKeepWithinDaysChanged(decimal? value) => Save(v => v.Retention.WithinDays = N(value));

    /// <summary>Runs an engine operation with a progress bar driven by its item counts.</summary>
    private async Task<bool> RunWithProgressAsync(string busyText, Func<VaultConfig, Core.Repository.Repository, GuiProgress, CancellationToken, Task> work)
    {
        GuiProgress progress = new();
        ProgressValue = 0;
        ProgressIndeterminate = true;
        DispatcherTimer timer = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            ProgressSnapshot p = progress.Snapshot();
            if (p.Fraction is { } f)
            {
                ProgressIndeterminate = false;
                ProgressValue = f;
            }

            if (p.Message is { } m) StatusText = m;
        });
        timer.Start();
        try
        {
            return await RunWithVaultAsync(busyText, (v, repo, ct) => work(v, repo, progress, ct));
        }
        finally
        {
            timer.Stop();
            ProgressIndeterminate = false;
        }
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        CheckResult? r = null;
        bool readData = ReadData;
        double subset = Math.Clamp((double)(SubsetPercent ?? 100), 0.1, 100);
        bool ok = await RunWithProgressAsync("Checking…", async (_, repo, progress, ct) =>
            r = await new CheckEngine(repo, new CheckOptions { ReadData = readData, SubsetPercent = subset, Progress = progress }).RunAsync(ct));
        if (!ok || r == null) return;

        StringBuilder sb = new();
        sb.AppendLine(r.Ok ? "No problems found." : $"{r.Errors.Count:N0} problem(s) found.");
        sb.AppendLine($"{r.Snapshots:N0} snapshots, {r.Trees:N0} folders, {r.DataBlobs:N0} data chunks in {r.Packs:N0} packs.");
        if (readData) sb.AppendLine($"Read and verified {r.PacksRead:N0} packs ({subset:0.#}% of the data).");
        if (r.UnreferencedPacks > 0) sb.AppendLine($"{r.UnreferencedPacks:N0} packs are no longer used; prune to remove them.");
        foreach (string error in r.Errors.Take(50)) sb.AppendLine("  " + error);
        if (r.Errors.Count > 50) sb.AppendLine($"  … and {r.Errors.Count - 50:N0} more (see the log)");
        foreach (string error in r.Errors) Log.Warning("Check: {Error}", error);
        Report = sb.ToString().TrimEnd();
        StatusText = r.Ok ? "Check passed." : "Check found problems.";
    }

    [RelayCommand]
    private async Task PruneAsync()
    {
        bool dryRun = PruneDryRun;
        if (!dryRun && !await Dialogs.ConfirmAsync("Prune",
                "Remove data that no snapshot uses any more? Forgotten snapshots can no longer be restored afterwards.", "Prune", danger: true))
            return;

        PruneResult? r = null;
        bool ok = await RunWithProgressAsync(dryRun ? "Planning prune…" : "Pruning…", async (_, repo, progress, ct) =>
            r = await new PruneEngine(repo, new PruneOptions { DryRun = dryRun, Progress = progress }).RunAsync(ct));
        if (!ok || r == null) return;

        string verb = dryRun ? "Would delete" : "Deleted";
        Report = $"{r.Snapshots:N0} snapshots use {r.UsedBlobs:N0} chunks in {r.Packs:N0} packs.\n" +
                 $"{verb} {r.PacksDeleted:N0} unused packs and {(dryRun ? "repack" : "repacked")} {r.PacksRepacked:N0} partly used ones ({ByteSize.Format(r.BytesRepacked)}).\n" +
                 (r.OrphanPacks > 0 ? $"{r.OrphanPacks:N0} leftover packs from interrupted backups {(dryRun ? "would be" : "were")} removed.\n" : string.Empty) +
                 $"{(dryRun ? "Would free" : "Freed")} {ByteSize.Format(r.BytesFreed)}.";
        StatusText = dryRun ? "Dry run complete." : "Prune complete.";
    }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        int removed = 0;
        bool ok = await RunWithVaultAsync("Removing stale locks…", async (_, repo, ct) => removed = await Core.Repository.VaultLock.RemoveStaleAsync(repo, ct));
        if (ok) StatusText = removed == 0 ? "No stale locks found." : $"Removed {removed:N0} stale lock(s).";
    }

    [RelayCommand]
    private async Task StatsAsync()
    {
        string? text = null;
        bool ok = await RunWithVaultAsync("Reading statistics…", async (vault, repo, ct) =>
        {
            int snapshots = (await repo.LoadSnapshotsAsync(ct)).Count;
            long packBytes = 0, packCount = 0, leftover = 0;
            await foreach (BackendEntry entry in repo.Backend.ListAsync(FileKind.Pack, ct))
            {
                if (repo.Index.HasPack(entry.Name))
                {
                    packBytes += entry.Size;
                    packCount++;
                }
                else
                {
                    leftover += entry.Size;
                }
            }

            text = $"Vault {repo.Config.Id[..8]} at {vault.Describe()}\n" +
                   $"Created {repo.Config.Created.ToLocalTime():g}\n" +
                   $"{snapshots:N0} snapshots\n" +
                   $"{repo.Index.BlobCount:N0} unique chunks in {packCount:N0} packs, {ByteSize.Format(packBytes)} stored" +
                   (leftover > 0 ? $"\n{ByteSize.Format(leftover)} in leftover packs (prune removes them)" : string.Empty);
        });
        if (ok && text != null)
        {
            Report = text;
            StatusText = string.Empty;
        }
    }
}
