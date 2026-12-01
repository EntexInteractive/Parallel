// Copyright 2026 Entex Interactive

using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    public sealed class OffloadResult
    {
        /// <summary>Files removed from disk (now kept only in the vault).</summary>
        public List<string> Freed { get; } = new();

        /// <summary>Bytes freed on disk.</summary>
        public long Bytes { get; set; }

        /// <summary>Items left on disk, with the reason (changed after the backup, not verified, ...).</summary>
        public List<EngineError> Kept { get; } = new();

        /// <summary>The snapshot that records the freed files.</summary>
        public string? SnapshotId { get; set; }
    }

    /// <summary>
    /// "Free up space": keep files only in the vault, like an online-only file in Dropbox.
    /// <para>Order matters and is never shortened: back up, verify the disk against the stored copy, read the stored copy back,
    /// record the files as freed in a new snapshot, and only then delete them. If anything fails, the file stays on disk.
    /// Later backups carry freed files forward (see <see cref="BackupEngine.OffloadedKey"/>), so retention and prune never lose them.</para>
    /// </summary>
    public static class Offload
    {
        /// <param name="backup">Backup options for the vault (its sources and excludes). The paths must be inside its sources.</param>
        public static async Task<OffloadResult> FreeUpAsync(Repository.Repository repo, BackupOptions backup, IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            OffloadResult result = new();
            List<string> targets = paths.Select(PathMap.Normalize).Distinct(PathMap.Comparer).ToList();
            foreach (string path in targets)
            {
                if (!backup.Sources.Any(s => PathMap.IsUnder(path, PathMap.Normalize(s)))) throw new ArgumentException($"'{path}' is not in a backed-up folder of this vault.");
                if (backup.Sources.Any(s => PathMap.Normalize(s).Equals(path, PathMap.Comparison))) throw new ArgumentException($"'{path}' is a backed-up folder itself; free up the files inside it instead.");
            }

            // Held throughout, so a prune can't remove the trees written below before the snapshot that uses them is saved.
            await using VaultLock vaultLock = await repo.LockAsync(exclusive: false, ct);

            // 1. Back up exactly what is on disk now.
            BackupResult backedUp = await new BackupEngine(repo, With(backup, targets, [.. backup.Tags, SnapshotTags.Auto])).RunAsync(ct);
            HashSet<string> failed = backedUp.Errors.Select(e => PathMap.Normalize(e.Path)).ToHashSet(PathMap.Comparer);
            Snapshot snapshot = backedUp.Snapshot;
            if (backedUp.Skipped)
            {
                (string Id, Snapshot Snapshot)? parent = await repo.FindSnapshotAsync(backedUp.SnapshotId, ct);
                snapshot = parent?.Snapshot ?? throw new InvalidOperationException("The snapshot just made is missing.");
            }

            // 2 + 3. Verify each file on disk against the stored copy, and the stored copy itself.
            List<(string Path, Node Node)> verified = new();
            string root = snapshot.Tree;
            foreach (string target in targets)
            {
                Node? node = await TreeEdit.FindAsync(repo, root, target, ct);
                if (node == null)
                {
                    result.Kept.Add(new EngineError(target, "Not in the backup (ignored, or could not be read)."));
                    continue;
                }

                await VerifyAsync(repo, target, node, failed, verified, result, ct);
            }

            if (verified.Count == 0) return result;

            // 4. Record them as freed.
            HashSet<string> marked = verified.Select(v => v.Path).ToHashSet(PathMap.Comparer);
            foreach (string target in targets)
            {
                root = await TreeEdit.EditAsync(repo, root, target, node => MarkAsync(repo, node, target, marked, ct), ct);
            }

            await repo.FlushAsync(ct);
            Snapshot freed = Copy(snapshot, root, backedUp.SnapshotId, [.. snapshot.Tags.Where(t => t != SnapshotTags.RestorePoint), "offload"]);
            result.SnapshotId = await repo.SaveSnapshotAsync(freed, ct);

            // 5. Delete, but only what still matches what was verified.
            foreach ((string path, Node node) in verified)
            {
                try
                {
                    FileInfo info = new(path);
                    if (!info.Exists) continue;
                    if (info.Length != node.Size || info.LastWriteTimeUtc.Ticks != node.ModifiedTicks)
                    {
                        result.Kept.Add(new EngineError(path, "Changed after it was backed up; kept on disk. It will be backed up again."));
                        continue;
                    }

                    if (info.IsReadOnly) info.IsReadOnly = false;
                    info.Delete();
                    result.Freed.Add(path);
                    result.Bytes += node.Size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Kept.Add(new EngineError(path, $"Could not delete: {ex.Message}"));
                }
            }

            foreach (string target in targets.Where(Directory.Exists)) RemoveEmptyFolders(target);
            return result;
        }

        /// <summary>Brings freed files back from the newest snapshot that has them. Existing files are not replaced.</summary>
        public static async Task<RestoreResult> DownloadAsync(Repository.Repository repo, BackupOptions backup, IReadOnlyList<string> paths, IEngineProgress? progress = null, CancellationToken ct = default)
        {
            (string Id, Snapshot Snapshot) latest = await LatestAsync(repo, backup, ct) ?? throw new InvalidOperationException("This machine has no backups in the vault.");
            RestoreResult restored = await new RestoreEngine(repo, new RestoreOptions
            {
                Include = paths,
                Overwrite = OverwriteMode.Never,
                Progress = progress ?? NullProgress.Instance,
            }).RunAsync(latest.Snapshot, ct);

            // Record that they are back, so the vault no longer treats them as freed.
            if (restored.Errors.Count == 0) await new BackupEngine(repo, With(backup, paths, [.. backup.Tags, SnapshotTags.Auto])).RunAsync(ct);
            return restored;
        }

        /// <summary>
        /// Stops keeping freed files: the next snapshot no longer has them, and their older versions expire with the retention policy.
        /// Only freed items that are not on disk are affected.
        /// </summary>
        public static async Task<int> DeleteFromVaultAsync(Repository.Repository repo, BackupOptions backup, IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            (string Id, Snapshot Snapshot) latest = await LatestAsync(repo, backup, ct) ?? throw new InvalidOperationException("This machine has no backups in the vault.");
            await using VaultLock vaultLock = await repo.LockAsync(exclusive: false, ct);
            string root = latest.Snapshot.Tree;
            int removed = 0;
            foreach (string path in paths.Select(PathMap.Normalize))
            {
                if (File.Exists(path) || Directory.Exists(path)) continue;
                root = await TreeEdit.EditAsync(repo, root, path, node =>
                {
                    if (!FileHistory.IsOffloaded(node)) return Task.FromResult<Node?>(node);
                    removed++;
                    return Task.FromResult<Node?>(null);
                }, ct);
            }

            if (removed == 0) return 0;
            await repo.FlushAsync(ct);
            await repo.SaveSnapshotAsync(Copy(latest.Snapshot, root, latest.Id, [SnapshotTags.Auto, "delete-from-vault"]), ct);
            return removed;
        }

        private static async Task<(string Id, Snapshot Snapshot)?> LatestAsync(Repository.Repository repo, BackupOptions backup, CancellationToken ct)
        {
            HashSet<string> sources = backup.Sources.Select(PathMap.Normalize).ToHashSet(PathMap.Comparer);
            List<(string Id, Snapshot Snapshot)> mine = (await repo.LoadSnapshotsAsync(ct)).Where(s => s.Snapshot.Host.Equals(backup.Host, StringComparison.OrdinalIgnoreCase)).ToList();
            return mine.LastOrDefault(s => sources.SetEquals(s.Snapshot.Paths)) is { Id: not null } full ? full : mine.Count > 0 ? mine[^1] : null;
        }

        private static async Task VerifyAsync(Repository.Repository repo, string path, Node node, HashSet<string> failed, List<(string, Node)> verified, OffloadResult result, CancellationToken ct)
        {
            if (FileHistory.IsOffloaded(node) && !File.Exists(path) && !Directory.Exists(path)) return; // Already freed.
            if (node.Extended?.ContainsKey(BackupEngine.StaleKey) == true || failed.Contains(path))
            {
                result.Kept.Add(new EngineError(path, "Could not be backed up just now."));
                return;
            }

            switch (node.Type)
            {
                case NodeType.File:
                    try
                    {
                        if (!await RestoreEngine.MatchesContentAsync(repo, node, path, ct))
                        {
                            result.Kept.Add(new EngineError(path, "Differs from the stored copy (changed while backing up)."));
                            return;
                        }

                        foreach (string id in node.Content ?? []) await repo.LoadBlobAsync(BlobType.Data, id, ct); // Verified against its ID.
                        verified.Add((path, node));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CorruptDataException or MissingBlobException)
                    {
                        result.Kept.Add(new EngineError(path, $"Could not be verified: {ex.Message}"));
                    }

                    break;

                case NodeType.Directory when node.Subtree != null:
                    Tree tree = await repo.LoadTreeAsync(node.Subtree, ct);
                    foreach (Node child in tree.Nodes) await VerifyAsync(repo, Path.Combine(path, child.Name), child, failed, verified, result, ct);
                    break;

                default:
                    break; // Links and special files stay where they are.
            }
        }

        /// <summary>Marks a verified file, or a folder and the verified files inside it, as freed.</summary>
        private static async Task<Node?> MarkAsync(Repository.Repository repo, Node node, string path, HashSet<string> verified, CancellationToken ct)
        {
            if (node.Type == NodeType.File)
            {
                if (!verified.Contains(path)) return node;
                Node copy = node.Clone();
                copy.Extended ??= new();
                copy.Extended[BackupEngine.OffloadedKey] = DateTimeOffset.UtcNow.ToString("O");
                return copy;
            }

            if (node.Type != NodeType.Directory || node.Subtree == null) return node;
            Tree tree = await repo.LoadTreeAsync(node.Subtree, ct);
            bool allFreed = true;
            for (int i = 0; i < tree.Nodes.Count; i++)
            {
                Node child = tree.Nodes[i];
                Node? marked = await MarkAsync(repo, child, Path.Combine(path, child.Name), verified, ct);
                tree.Nodes[i] = marked!;
                if (!FileHistory.IsOffloaded(marked!) && marked!.Type is NodeType.File or NodeType.Directory) allFreed = false;
            }

            Node dir = node.Clone();
            dir.Subtree = await repo.SaveTreeAsync(tree, ct);
            if (allFreed)
            {
                // The folder disappears from disk too; mark it so the next backup keeps it.
                dir.Extended ??= new();
                dir.Extended[BackupEngine.OffloadedKey] = DateTimeOffset.UtcNow.ToString("O");
            }

            return dir;
        }

        private static void RemoveEmptyFolders(string folder)
        {
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(folder)) RemoveEmptyFolders(sub);
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static BackupOptions With(BackupOptions o, IReadOnlyList<string> changed, IReadOnlyList<string> tags) => new()
        {
            Sources = o.Sources, Excludes = o.Excludes, UseDefaultExcludes = o.UseDefaultExcludes, OneFileSystem = o.OneFileSystem, UseVss = o.UseVss,
            Host = o.Host, Tags = tags.Distinct().ToList(), AlwaysSnapshot = true, ChangedPaths = changed, Parallelism = o.Parallelism, Progress = o.Progress,
        };

        private static Snapshot Copy(Snapshot s, string tree, string parent, List<string> tags) => new()
        {
            Time = DateTimeOffset.Now, Host = s.Host, Os = s.Os, User = s.User, Paths = s.Paths.ToList(), Tree = tree, Parent = parent, Tags = tags, Summary = s.Summary,
        };
    }

    /// <summary>Finds and replaces one node in a snapshot, writing new trees along its path. Unchanged trees are reused.</summary>
    public static class TreeEdit
    {
        public static async Task<Node?> FindAsync(Repository.Repository repo, string rootTree, string path, CancellationToken ct)
        {
            Tree tree = await repo.LoadTreeAsync(rootTree, ct);
            List<string> parts = PathMap.ToComponents(path);
            for (int i = 0; i < parts.Count; i++)
            {
                Node? node = SnapshotComparer.Find(tree, parts[i]);
                if (node == null) return null;
                if (i == parts.Count - 1) return node;
                if (node.Subtree == null) return null;
                tree = await repo.LoadTreeAsync(node.Subtree, ct);
            }

            return null;
        }

        /// <param name="edit">Returns the replacement node, or null to remove it.</param>
        /// <returns>The new root tree ID (the same one if nothing changed or the path is not there).</returns>
        public static async Task<string> EditAsync(Repository.Repository repo, string rootTree, string path, Func<Node, Task<Node?>> edit, CancellationToken ct)
        {
            return await EditAsync(repo, rootTree, PathMap.ToComponents(path), 0, edit, ct) ?? rootTree;
        }

        private static async Task<string?> EditAsync(Repository.Repository repo, string treeId, List<string> parts, int depth, Func<Node, Task<Node?>> edit, CancellationToken ct)
        {
            Tree tree = await repo.LoadTreeAsync(treeId, ct);
            Node? node = SnapshotComparer.Find(tree, parts[depth]);
            if (node == null) return null;
            int index = tree.Nodes.IndexOf(node);

            if (depth == parts.Count - 1)
            {
                Node? replacement = await edit(node);
                if (replacement == null) tree.Nodes.RemoveAt(index);
                else tree.Nodes[index] = replacement;
            }
            else
            {
                if (node.Subtree == null) return null;
                string? sub = await EditAsync(repo, node.Subtree, parts, depth + 1, edit, ct);
                if (sub == null || sub == node.Subtree) return null;
                Node copy = node.Clone();
                copy.Subtree = sub;
                tree.Nodes[index] = copy;
            }

            return await repo.SaveTreeAsync(tree, ct);
        }
    }
}
