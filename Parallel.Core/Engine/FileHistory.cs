// Copyright 2026 Entex Interactive

using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    /// <summary>What happened to a path in one version.</summary>
    public enum VersionKind
    {
        /// <summary>First seen in the vault.</summary>
        Added,

        /// <summary>Its content changed.</summary>
        Changed,

        /// <summary>Gone from disk (the previous version can still be restored).</summary>
        Deleted,

        /// <summary>Removed from disk on purpose and kept only in the vault.</summary>
        Offloaded,
    }

    /// <summary>
    /// One distinct state of a path. It lasts from <see cref="FirstSeen"/> until the next version (or <see cref="LastSeen"/>, the newest snapshot that had it).
    /// </summary>
    public sealed class FileVersion
    {
        /// <summary>1 for the oldest version.</summary>
        public int Number { get; init; }

        public VersionKind Kind { get; init; }

        /// <summary>The stored entry; null for <see cref="VersionKind.Deleted"/>.</summary>
        public Node? Node { get; init; }

        /// <summary>The first snapshot that had this version: restore it from here.</summary>
        public required string SnapshotId { get; init; }

        public required Snapshot Snapshot { get; init; }

        public DateTimeOffset FirstSeen { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public int Snapshots { get; set; } = 1;

        /// <summary>Names of restore points that hold this version.</summary>
        public List<string> RestorePoints { get; } = new();

        public bool CanRestore => Node != null;
    }

    public sealed class FileHistoryResult
    {
        /// <summary>Oldest first.</summary>
        public List<FileVersion> Versions { get; } = new();

        /// <summary>Snapshots that could not be read (damaged trees); they were skipped.</summary>
        public List<string> Warnings { get; } = new();
    }

    /// <summary>
    /// Lists the versions of one path across a vault's snapshots. Read-only.
    /// <para>Walks snapshots oldest first. Tree IDs are content hashes, so when the walk reaches the same tree as in the previous snapshot,
    /// the result below it must be the same and the walk stops early: a long history of a mostly unchanged folder costs few tree loads.</para>
    /// </summary>
    public static class FileHistory
    {
        /// <param name="path">The path as written on the machine that made the snapshots.</param>
        /// <param name="host">Only snapshots of this machine; null for all.</param>
        public static async Task<FileHistoryResult> GetVersionsAsync(Repository.Repository repo, string path, string? host, CancellationToken ct = default)
        {
            return await GetVersions(await repo.LoadSnapshotsAsync(ct), path, host, (id, token) => repo.LoadTreeAsync(id, token), ct);
        }

        /// <summary>The same, over an already loaded snapshot list.</summary>
        public static async Task<FileHistoryResult> GetVersionsAsync(Repository.Repository repo, IReadOnlyList<(string Id, Snapshot Snapshot)> snapshots, string path, string? host, CancellationToken ct = default)
        {
            return await GetVersions(snapshots, path, host, (id, token) => repo.LoadTreeAsync(id, token), ct);
        }

        internal static async Task<FileHistoryResult> GetVersions(IReadOnlyList<(string Id, Snapshot Snapshot)> snapshots, string path, string? host,
            Func<string, CancellationToken, Task<Tree>> loadTree, CancellationToken ct)
        {
            FileHistoryResult result = new();
            FileVersion? current = null;
            string? currentKey = null;
            Walk previous = new();

            foreach ((string id, Snapshot snapshot) in snapshots.OrderBy(s => s.Snapshot.Time).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (host != null && !snapshot.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) continue;

                SnapshotOs os = SnapshotPaths.OsOf(snapshot);
                List<string> parts;
                try { parts = SnapshotPaths.Parse(path, os); }
                catch (ArgumentException) { continue; } // Written for another OS's paths.

                // A snapshot that did not back up this path says nothing about it (e.g. one made with --path for another folder).
                if (!Covers(snapshot, parts, os)) continue;

                Walk walk;
                try
                {
                    walk = await ResolveAsync(snapshot.Tree, parts, os, previous, loadTree, ct);
                }
                catch (Exception ex) when (ex is CorruptDataException or MissingBlobException)
                {
                    result.Warnings.Add($"Snapshot {id[..8]} ({snapshot.Time.ToLocalTime():yyyy-MM-dd HH:mm}) could not be read: {ex.Message}");
                    continue;
                }

                previous = walk;
                Node? node = walk.Result;
                string key = KeyOf(node);
                if (current != null && key == currentKey)
                {
                    current.LastSeen = snapshot.Time;
                    current.Snapshots++;
                    AddRestorePoint(current, snapshot);
                    continue;
                }

                if (current == null && node == null) continue; // Not there yet.

                VersionKind kind = node == null ? VersionKind.Deleted
                    : IsOffloaded(node) ? VersionKind.Offloaded
                    : current == null ? VersionKind.Added
                    : current.Kind == VersionKind.Deleted ? VersionKind.Added
                    : VersionKind.Changed;

                // Offloading or downloading a file does not change it; the content is the same version.
                current = new FileVersion
                {
                    Number = result.Versions.Count + 1,
                    Kind = kind,
                    Node = node,
                    SnapshotId = id,
                    Snapshot = snapshot,
                    FirstSeen = snapshot.Time,
                    LastSeen = snapshot.Time,
                };
                AddRestorePoint(current, snapshot);
                currentKey = key;
                result.Versions.Add(current);
            }

            return result;
        }

        /// <summary>
        /// How many restorable versions each item directly inside <paramref name="folder"/> has (deletions don't count), in one pass.
        /// Snapshots in which the folder's listing did not change cost one comparison.
        /// </summary>
        public static async Task<Dictionary<string, int>> CountVersionsAsync(Repository.Repository repo, IReadOnlyList<(string Id, Snapshot Snapshot)> snapshots, string folder,
            string? host, CancellationToken ct = default)
        {
            Dictionary<string, int> counts = new(StringComparer.Ordinal);
            Dictionary<string, string> lastKey = new(StringComparer.Ordinal);
            Walk previous = new();
            string? previousListing = null;

            foreach ((_, Snapshot snapshot) in snapshots.OrderBy(s => s.Snapshot.Time).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (host != null && !snapshot.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) continue;
                SnapshotOs os = SnapshotPaths.OsOf(snapshot);
                List<string> parts;
                try { parts = SnapshotPaths.Parse(folder, os); }
                catch (ArgumentException) { continue; }
                if (!Covers(snapshot, parts, os)) continue;

                Walk walk;
                try
                {
                    walk = await ResolveAsync(snapshot.Tree, parts, os, previous, (id, token) => repo.LoadTreeAsync(id, token), ct);
                }
                catch (Exception ex) when (ex is CorruptDataException or MissingBlobException)
                {
                    continue;
                }

                previous = walk;
                string? listing = walk.Result is { Type: NodeType.Directory, Subtree: { } sub } ? sub : null;
                if (listing == previousListing) continue;
                previousListing = listing;

                Tree tree;
                try
                {
                    tree = listing == null ? new Tree() : await repo.LoadTreeAsync(listing, ct);
                }
                catch (Exception ex) when (ex is CorruptDataException or MissingBlobException)
                {
                    continue;
                }

                HashSet<string> seen = new(StringComparer.Ordinal);
                foreach (Node node in tree.Nodes)
                {
                    seen.Add(node.Name);
                    string key = KeyOf(node);
                    if (lastKey.TryGetValue(node.Name, out string? last) && last == key) continue;
                    lastKey[node.Name] = key;
                    // Freeing up a file keeps the same content: not a new version.
                    if (last != null && last.Replace("|offloaded", "") == key.Replace("|offloaded", "")) continue;
                    counts[node.Name] = counts.GetValueOrDefault(node.Name) + 1;
                }

                foreach (string gone in lastKey.Keys.Where(k => !seen.Contains(k)).ToList()) lastKey[gone] = "-";
            }

            return counts;
        }

        /// <summary>Streams one stored version's content (verified chunk by chunk).</summary>
        public static async Task WriteContentAsync(Repository.Repository repo, Node node, Stream output, CancellationToken ct = default)
        {
            if (node.Type != NodeType.File) throw new InvalidOperationException($"'{node.Name}' is not a file.");
            foreach (string id in node.Content ?? [])
            {
                byte[] data = await repo.LoadBlobAsync(BlobType.Data, id, ct);
                await output.WriteAsync(data, ct);
            }
        }

        public static bool IsOffloaded(Node node) => node.Extended?.ContainsKey(BackupEngine.OffloadedKey) == true;

        /// <summary>What makes two entries the same version. Metadata-only changes (times, attributes) are not new versions.</summary>
        internal static string KeyOf(Node? node)
        {
            if (node == null) return "-";
            string offloaded = IsOffloaded(node) ? "|offloaded" : "";
            return node.Type switch
            {
                NodeType.File => "f:" + string.Join(',', node.Content ?? []) + offloaded,
                NodeType.Directory => "d:" + node.Subtree,
                NodeType.Symlink => "l:" + node.LinkTarget,
                _ => "o:" + node.Size + ":" + node.ModifiedTicks,
            };
        }

        private static bool Covers(Snapshot snapshot, List<string> parts, SnapshotOs os)
        {
            StringComparison comparison = SnapshotPaths.Comparison(os);
            foreach (string source in snapshot.Paths)
            {
                List<string> sourceParts;
                try { sourceParts = SnapshotPaths.Parse(source, os); }
                catch (ArgumentException) { continue; }

                // The path is inside a source, or is a folder that contains one.
                if (SnapshotPaths.StartsWith(parts, sourceParts, comparison) || SnapshotPaths.StartsWith(sourceParts, parts, comparison)) return true;
            }

            return false;
        }

        private static void AddRestorePoint(FileVersion version, Snapshot snapshot)
        {
            if (snapshot.IsRestorePoint) version.RestorePoints.Add(snapshot.Name ?? snapshot.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        }

        /// <summary>The trees visited while finding a path, and what was found.</summary>
        private sealed class Walk
        {
            public List<string> TreeIds { get; } = new();
            public Node? Result { get; set; }
        }

        private static async Task<Walk> ResolveAsync(string rootTree, List<string> parts, SnapshotOs os, Walk previous, Func<string, CancellationToken, Task<Tree>> loadTree, CancellationToken ct)
        {
            Walk walk = new();
            string treeId = rootTree;
            for (int depth = 0; depth < parts.Count; depth++)
            {
                if (depth < previous.TreeIds.Count && previous.TreeIds[depth] == treeId)
                {
                    // Same listing as last time from here down: same answer.
                    walk.TreeIds.AddRange(previous.TreeIds.Skip(depth));
                    walk.Result = previous.Result;
                    return walk;
                }

                walk.TreeIds.Add(treeId);
                Tree tree = await loadTree(treeId, ct);
                Node? node = SnapshotPaths.FindChild(tree, parts[depth], os);
                if (node == null) return walk;
                if (depth == parts.Count - 1)
                {
                    walk.Result = node;
                    return walk;
                }

                if (node.Type != NodeType.Directory || node.Subtree == null) return walk;
                treeId = node.Subtree;
            }

            return walk;
        }
    }
}
