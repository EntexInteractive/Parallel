// Copyright 2026 Entex Interactive

using Parallel.Core.Engine;
using Parallel.Core.Model;

namespace Parallel.Core.Config
{
    /// <summary>The result of applying a retention policy: how many snapshots were forgotten and what pruning freed.</summary>
    public sealed record RetentionResult(int Forgotten, PruneResult Pruned);

    /// <summary>
    /// Backup and retention runs for a configured vault, shared by the command line and the desktop app.
    /// </summary>
    public static class VaultJobs
    {
        /// <summary>
        /// Backup options for a vault's configured sources, excludes and file-system settings.
        /// <paramref name="globalIgnore"/> is <see cref="AppConfig.Ignore"/>, applied before the vault's own excludes.
        /// </summary>
        public static BackupOptions BackupOptionsFor(VaultConfig vault, IReadOnlyList<string> globalIgnore, IEngineProgress? progress = null, IReadOnlyList<string>? tags = null,
            bool alwaysSnapshot = false, IReadOnlyList<string>? changedPaths = null, string? name = null) => new()
        {
            Sources = vault.Sources,
            Excludes = [.. globalIgnore, .. vault.Excludes],
            UseVss = vault.UseVss,
            OneFileSystem = vault.OneFileSystem,
            Tags = tags?.ToArray() ?? [],
            AlwaysSnapshot = alwaysSnapshot,
            ChangedPaths = changedPaths,
            Name = name,
            Progress = progress ?? NullProgress.Instance,
        };

        /// <summary>A named snapshot of all the vault's sources that retention never removes.</summary>
        public static Task<BackupResult> CreateRestorePointAsync(Repository.Repository repo, VaultConfig vault, IReadOnlyList<string> globalIgnore, string name, IEngineProgress? progress, CancellationToken ct) =>
            BackupAsync(repo, BackupOptionsFor(vault, globalIgnore, progress, [SnapshotTags.RestorePoint], alwaysSnapshot: true, name: name), ct);

        /// <summary>
        /// Rolls folders back to a snapshot: restores what changed and moves what the snapshot does not have to the trash.
        /// Unless <paramref name="dryRun"/>, a restore point named "Before rollback" is made first, so the rollback can itself be undone.
        /// Freed-up files are left in the vault. Ignored files are never touched.
        /// </summary>
        /// <param name="paths">Folders or files to roll back; empty for everything in the snapshot.</param>
        public static async Task<(RestoreResult Result, string? SafetyPoint)> RollbackAsync(Repository.Repository repo, VaultConfig vault, IReadOnlyList<string> globalIgnore,
            Snapshot snapshot, IReadOnlyList<string> paths, bool dryRun, IEngineProgress? progress, CancellationToken ct)
        {
            string? safety = null;
            if (!dryRun && vault.Sources.Count > 0)
            {
                BackupResult point = await BackupAsync(repo, BackupOptionsFor(vault, globalIgnore, null, [SnapshotTags.RestorePoint, SnapshotTags.BeforeRollback], alwaysSnapshot: true,
                    name: $"Before rollback {DateTime.Now:yyyy-MM-dd HH:mm}"), ct);
                safety = point.SnapshotId;
            }

            RestoreResult result = await new RestoreEngine(repo, new RestoreOptions
            {
                Include = paths,
                Overwrite = OverwriteMode.IfChanged,
                Mirror = true,
                MirrorKeep = new PathFilter([.. Excludes.Defaults, .. globalIgnore, .. vault.Excludes]),
                SkipOffloaded = true,
                DryRun = dryRun,
                Progress = progress ?? NullProgress.Instance,
            }).RunAsync(snapshot, ct);
            return (result, safety);
        }

        /// <summary>
        /// Saves a version after files changed (from a <see cref="ChangeWatcher"/> batch), then forgets versions the retention policy no longer keeps.
        /// Pruning (repacking data) is left to the user: it is slow and needs the vault to itself.
        /// </summary>
        public static async Task<(BackupResult Backup, int Forgotten)> SaveVersionAsync(Repository.Repository repo, VaultConfig vault, IReadOnlyList<string> globalIgnore,
            ChangeBatch batch, IEngineProgress? progress, CancellationToken ct)
        {
            BackupResult backup = await BackupAsync(repo, BackupOptionsFor(vault, globalIgnore, progress, [SnapshotTags.Auto], changedPaths: batch.FullScan ? null : batch.Paths), ct);
            int forgotten = 0;
            RetentionPolicy policy = vault.Retention.ToPolicy();
            if (!backup.Skipped && !policy.IsEmpty)
            {
                List<(string Id, Snapshot Snapshot)> forget = policy.Apply(await repo.LoadSnapshotsAsync(ct)).Forget;
                if (forget.Count > 0)
                {
                    try
                    {
                        await SnapshotOperations.ForgetAsync(repo, forget.Select(f => f.Id), ct);
                        forgotten = forget.Count;
                    }
                    catch (Repository.VaultLockedException)
                    {
                        // Another machine is using the vault; forget next time.
                    }
                }
            }

            return (backup, forgotten);
        }

        public static Task<BackupResult> BackupAsync(Repository.Repository repo, BackupOptions options, CancellationToken ct) =>
            new BackupEngine(repo, options, AppConfig.Directory).RunAsync(ct);

        /// <summary>Forgets the snapshots the policy does not keep, then prunes the data only they used.</summary>
        public static async Task<RetentionResult> ApplyRetentionAsync(Repository.Repository repo, RetentionPolicy policy, IEngineProgress? progress, CancellationToken ct)
        {
            List<(string Id, Snapshot Snapshot)> forget = policy.Apply(await repo.LoadSnapshotsAsync(ct)).Forget;
            await SnapshotOperations.ForgetAsync(repo, forget.Select(f => f.Id), ct);
            PruneResult pruned = await new PruneEngine(repo, new PruneOptions { Progress = progress ?? NullProgress.Instance }).RunAsync(ct);
            return new RetentionResult(forget.Count, pruned);
        }
    }
}
