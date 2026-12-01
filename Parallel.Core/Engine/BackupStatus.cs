// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using Parallel.Core.Model;

namespace Parallel.Core.Engine
{
    /// <summary>How an item on disk compares with the latest snapshot that should contain it.</summary>
    public enum BackupState
    {
        /// <summary>Not inside anything that is backed up (or the status is not known).</summary>
        None,

        /// <summary>Skipped by an ignore or exclude rule.</summary>
        Ignored,

        /// <summary>In the snapshot and unchanged since (for a folder: everything in it).</summary>
        BackedUp,

        /// <summary>In the snapshot, but changed since (for a folder: something in it changed, was added or was deleted).</summary>
        Changed,

        /// <summary>Not in the snapshot yet.</summary>
        New,

        /// <summary>In the snapshot but no longer on disk.</summary>
        Deleted,

        /// <summary>A folder whose contents are still being compared.</summary>
        Checking,

        /// <summary>Freed up: removed from disk on purpose and kept only in the vault ("online-only").</summary>
        Offloaded,
    }

    /// <summary>
    /// Compares folders on disk with a snapshot, using the same rules as <see cref="BackupEngine"/> (size and modification time,
    /// same excludes, links not followed). Read-only. Trees are cached, since they never change once written. Thread-safe.
    /// </summary>
    public sealed class SnapshotComparer
    {
        private readonly Repository.Repository _repo;
        private readonly ConcurrentDictionary<string, Tree> _trees;
        private readonly string? _skipDirectory;

        /// <param name="repo">An open vault.</param>
        /// <param name="rootTree">The snapshot's root tree.</param>
        /// <param name="filter">Default excludes, global ignore rules and the vault's excludes.</param>
        /// <param name="treeCache">A cache shared by comparers of the same vault, or null for a private one.</param>
        /// <param name="skipDirectory">A folder the backup never includes (Parallel's own configuration folder).</param>
        public SnapshotComparer(Repository.Repository repo, string rootTree, PathFilter filter, ConcurrentDictionary<string, Tree>? treeCache = null, string? skipDirectory = null)
        {
            _repo = repo;
            RootTree = rootTree;
            Filter = filter;
            _trees = treeCache ?? new ConcurrentDictionary<string, Tree>(StringComparer.Ordinal);
            _skipDirectory = skipDirectory == null ? null : PathMap.Normalize(skipDirectory);
        }

        public string RootTree { get; }
        public PathFilter Filter { get; }

        /// <summary>The snapshot's listing of <paramref name="folder"/>, or null if the snapshot does not have that folder.</summary>
        public async Task<Tree?> FindFolderAsync(string folder, CancellationToken ct)
        {
            Tree tree = await LoadAsync(RootTree, ct);
            foreach (string part in PathMap.ToComponents(folder))
            {
                if (Find(tree, part) is not { Type: NodeType.Directory, Subtree: { } subtree }) return null;
                tree = await LoadAsync(subtree, ct);
            }

            return tree;
        }

        public static Node? Find(Tree? tree, string name)
        {
            if (tree == null) return null;
            return tree.Find(name) ?? (PathMap.Comparison == StringComparison.Ordinal ? null : tree.Nodes.FirstOrDefault(n => n.Name.Equals(name, PathMap.Comparison)));
        }

        /// <summary>Whether a file or link on disk matches its snapshot node. Folders are compared with <see cref="CompareFolderAsync"/>.</summary>
        public static BackupState CompareFile(FileSystemInfo info, Node? node)
        {
            if (node == null) return BackupState.New;
            if (node.Extended?.ContainsKey(BackupEngine.StaleKey) == true) return BackupState.Changed;
            if (info.LinkTarget != null) return node.Type == NodeType.Symlink && node.LinkTarget == info.LinkTarget ? BackupState.BackedUp : BackupState.Changed;
            if (node.Type == NodeType.Other) return BackupState.None; // Online-only placeholder: never read, so not really backed up.
            if (node.Type != NodeType.File || info is not FileInfo file) return BackupState.Changed;
            return node.Size == file.Length && node.ModifiedTicks == file.LastWriteTimeUtc.Ticks ? BackupState.BackedUp : BackupState.Changed;
        }

        /// <summary>
        /// Compares a folder and everything below it. Stops at the first difference.
        /// Returns <see cref="BackupState.BackedUp"/> or <see cref="BackupState.Changed"/>.
        /// </summary>
        public async Task<BackupState> CompareFolderAsync(string folder, Node node, CancellationToken ct)
        {
            if (node.Type != NodeType.Directory || node.Subtree == null) return BackupState.Changed;
            if (node.Extended?.ContainsKey(BackupEngine.StaleKey) == true) return BackupState.Changed;
            return await SameAsync(folder, await LoadAsync(node.Subtree, ct), ct) ? BackupState.BackedUp : BackupState.Changed;
        }

        private async Task<bool> SameAsync(string folder, Tree tree, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                EnumerationOptions options = new() { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return true; // The backup could not list it either and kept the previous listing.
            }

            HashSet<string> seen = new(PathMap.Comparer);
            List<(string Path, Node Node)> folders = new();
            foreach (FileSystemInfo info in entries)
            {
                bool isDir = info.Attributes.HasFlag(FileAttributes.Directory) && info.LinkTarget == null;
                string path = Path.Combine(folder, info.Name);
                if (IsSkipped(path, isDir)) continue;

                Node? node = Find(tree, info.Name);
                if (node == null) return false;
                seen.Add(node.Name);
                if (isDir)
                {
                    if (node.Type != NodeType.Directory || node.Subtree == null) return false;
                    folders.Add((path, node));
                }
                else if (CompareFile(info, node) == BackupState.Changed)
                {
                    return false;
                }
            }

            // Anything left in the snapshot was deleted, unless a rule now skips it.
            foreach (Node node in tree.Nodes)
            {
                if (!seen.Contains(node.Name) && !IsSkipped(Path.Combine(folder, node.Name), node.Type == NodeType.Directory)) return false;
            }

            foreach ((string path, Node node) in folders)
            {
                if (await CompareFolderAsync(path, node, ct) != BackupState.BackedUp) return false;
            }

            return true;
        }

        public bool IsSkipped(string path, bool isDirectory) =>
            (_skipDirectory != null && PathMap.IsUnder(path, _skipDirectory)) || Filter.IsExcluded(path, isDirectory);

        private async Task<Tree> LoadAsync(string id, CancellationToken ct)
        {
            if (_trees.TryGetValue(id, out Tree? cached)) return cached;
            Tree tree = await _repo.LoadTreeAsync(id, ct);
            if (_trees.Count > 20_000) _trees.Clear();
            _trees[id] = tree;
            return tree;
        }
    }
}
