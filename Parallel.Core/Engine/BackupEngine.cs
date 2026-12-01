// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    public sealed class BackupOptions
    {
        /// <summary>Files and folders to back up.</summary>
        public IReadOnlyList<string> Sources { get; init; } = [];

        /// <summary>Exclude patterns (see <see cref="Excludes"/>). Defaults are added automatically.</summary>
        public IReadOnlyList<string> Excludes { get; init; } = [];

        public bool UseDefaultExcludes { get; init; } = true;

        /// <summary>Re-read every file instead of trusting size and modification time.</summary>
        public bool Rehash { get; init; }

        /// <summary>Do not descend into other file systems (mount points).</summary>
        public bool OneFileSystem { get; init; }

        /// <summary>Use a Volume Shadow Copy on Windows so locked files can be read.</summary>
        public bool UseVss { get; init; }

        /// <summary>Snapshot to compare against for change detection. Defaults to the latest snapshot of the same host and paths.</summary>
        public string? ParentSnapshotId { get; init; }

        public string Host { get; init; } = Environment.MachineName;

        public IReadOnlyList<string> Tags { get; init; } = [];

        /// <summary>A name for the snapshot (restore points).</summary>
        public string? Name { get; init; }

        /// <summary>Save a snapshot even when nothing changed since the parent snapshot.</summary>
        public bool AlwaysSnapshot { get; init; }

        /// <summary>
        /// Paths known to have changed since the parent snapshot (from a file watcher), or null to scan everything.
        /// Folders with no changed path inside them are not listed again; their previous listing is reused as it is.
        /// Only use this when the list is complete: a change it misses stays unrecorded until the next full scan.
        /// </summary>
        public IReadOnlyList<string>? ChangedPaths { get; init; }

        public int Parallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

        public IEngineProgress Progress { get; init; } = NullProgress.Instance;
    }

    public sealed class BackupResult
    {
        /// <summary>The new snapshot, or the parent snapshot when <see cref="Skipped"/>.</summary>
        public required string SnapshotId { get; init; }

        /// <summary>What was backed up. When <see cref="Skipped"/>, this was not saved; its summary still describes this run.</summary>
        public required Snapshot Snapshot { get; init; }

        /// <summary>Nothing changed since the parent snapshot, so no new snapshot was saved.</summary>
        public bool Skipped { get; init; }

        public required IReadOnlyList<EngineError> Errors { get; init; }
    }

    /// <summary>
    /// Creates a snapshot of the source paths.
    /// <para>Guarantees: nothing in the vault is modified or deleted; the snapshot file is written only after all its data and index files are stored;
    /// unreadable items are reported as errors and keep their previous version instead of disappearing from the snapshot.</para>
    /// </summary>
    public sealed class BackupEngine
    {
        public const string StaleKey = "parallel.stale";

        /// <summary>
        /// Marks a file the user removed from disk on purpose ("free up space"). While it stays missing, each backup carries it forward,
        /// so the newest snapshot always holds it and retention never loses it.
        /// </summary>
        public const string OffloadedKey = "parallel.offloaded";

        private readonly Repository.Repository _repo;
        private readonly BackupOptions _options;
        private readonly Excludes _excludes;
        private readonly List<EngineError> _errors = new();
        private readonly SnapshotSummary _summary = new();
        private readonly SemaphoreSlim _fileSlots;
        private readonly SemaphoreSlim _dirSlots;
        private readonly string? _cacheDir;
        private Func<string, string>? _readPathMapper;
        private readonly List<string>? _changedPaths;
        private long _files, _dirs, _bytes, _new, _changed, _unchanged, _reused;

        public BackupEngine(Repository.Repository repo, BackupOptions options, string? cacheDirectory = null)
        {
            _repo = repo;
            _options = options;
            IEnumerable<string> patterns = options.UseDefaultExcludes ? Excludes.Defaults.Concat(options.Excludes) : options.Excludes;
            if (cacheDirectory != null) _cacheDir = PathMap.Normalize(cacheDirectory);
            _excludes = new Excludes(patterns);
            _fileSlots = new SemaphoreSlim(Math.Max(1, options.Parallelism));
            _dirSlots = new SemaphoreSlim(Math.Max(1, options.Parallelism));
            _changedPaths = options.ChangedPaths?.Select(PathMap.Normalize).Distinct(PathMap.Comparer).ToList();
        }

        public async Task<BackupResult> RunAsync(CancellationToken ct = default)
        {
            if (_options.Sources.Count == 0) throw new ArgumentException("No source paths were given.");
            Stopwatch sw = Stopwatch.StartNew();

            List<string> sources = _options.Sources.Select(PathMap.Normalize).Distinct(PathMap.Comparer).OrderBy(s => s, StringComparer.Ordinal).ToList();
            // A source inside another source is already covered.
            sources = sources.Where(s => !sources.Any(o => !o.Equals(s, PathMap.Comparison) && PathMap.IsUnder(s, o))).ToList();

            await using VaultLock vaultLock = await _repo.LockAsync(exclusive: false, ct);

            // With the lock held no prune can run; make sure "already stored" is not based on data a prune removed meanwhile.
            await _repo.ReloadIndexIfChangedAsync(ct);

            using IDisposable? vss = OperatingSystem.IsWindows() && _options.UseVss ? VssSession.TryCreate(sources, _options.Progress) : null;
            if (OperatingSystem.IsWindows() && vss is VssSession session) _readPathMapper = session.Map;

            (string Id, Snapshot Snapshot)? parent = await FindParentAsync(sources, ct);
            Tree? parentRoot = null;
            if (parent != null)
            {
                _options.Progress.Message($"Comparing against snapshot {parent.Value.Id[..8]} from {parent.Value.Snapshot.Time.ToLocalTime():g}");
                _options.Progress.Expect(parent.Value.Snapshot.Summary.Files, parent.Value.Snapshot.Summary.Bytes);
                parentRoot = await TryLoadTreeAsync(parent.Value.Snapshot.Tree, "(snapshot root)", ct);
            }

            VirtualDir root = new();
            foreach (string source in sources)
            {
                VirtualDir current = root;
                List<string> parts = PathMap.ToComponents(source);
                for (int i = 0; i < parts.Count; i++)
                {
                    if (!current.Children.TryGetValue(parts[i], out VirtualDir? child))
                    {
                        child = new VirtualDir { Path = i == 0 && PathMap.IsWindowsRoot(parts[0]) ? parts[0] + Path.DirectorySeparatorChar : PathMap.FromComponents(parts.Take(i + 1).ToList()) };
                        current.Children[parts[i]] = child;
                    }

                    current = child;
                }

                current.IsSource = true;
            }

            // Count what there is to back up alongside the backup, so progress has a real total (the previous snapshot is only a guess).
            using CancellationTokenSource scanCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task scan = _changedPaths == null ? Task.Run(() => EstimateAsync(sources, scanCancel.Token), scanCancel.Token) : Task.CompletedTask;
            string rootTree;
            try
            {
                rootTree = await SaveVirtualAsync(root, parentRoot, ct);
            }
            finally
            {
                scanCancel.Cancel();
                try { await scan; } catch (OperationCanceledException) { }
            }

            await _repo.FlushAsync(ct);

            _summary.Files = _files;
            _summary.Directories = _dirs;
            _summary.Bytes = _bytes;
            if (_reused > 0 && parent is { } previous)
            {
                // Folders reused without listing were not counted; carry the totals forward (corrected by the next full scan).
                _summary.Files = Math.Max(_files, previous.Snapshot.Summary.Files + _new);
                _summary.Directories = Math.Max(_dirs, previous.Snapshot.Summary.Directories);
                _summary.Bytes = Math.Max(_bytes, previous.Snapshot.Summary.Bytes);
            }

            _summary.FilesNew = _new;
            _summary.FilesChanged = _changed;
            _summary.FilesUnchanged = _unchanged;
            _summary.Errors = _errors.Count;
            _summary.Seconds = sw.Elapsed.TotalSeconds;
            _summary.BytesAdded = _repo.BytesWritten;

            Snapshot snapshot = new()
            {
                Time = DateTimeOffset.Now,
                Host = _options.Host,
                Os = SnapshotPaths.ToName(SnapshotPaths.Current),
                User = Environment.UserName,
                Paths = sources,
                Tree = rootTree,
                Parent = parent?.Id,
                Tags = _options.Tags.ToList(),
                Name = string.IsNullOrWhiteSpace(_options.Name) ? null : _options.Name.Trim(),
                Summary = _summary,
            };

            // Trees are content-addressed, so an identical root tree means identical files, folders and metadata.
            if (!_options.AlwaysSnapshot && parent is { } p && p.Snapshot.Tree == rootTree && new HashSet<string>(p.Snapshot.Paths, StringComparer.Ordinal).SetEquals(sources))
            {
                _options.Progress.Message($"Nothing changed since snapshot {p.Id[..8]}; no new snapshot was saved.");
                return new BackupResult { SnapshotId = p.Id, Snapshot = snapshot, Skipped = true, Errors = _errors.ToList() };
            }

            string id = await _repo.SaveSnapshotAsync(snapshot, ct);
            return new BackupResult { SnapshotId = id, Snapshot = snapshot, Errors = _errors.ToList() };
        }

        /// <summary>
        /// Walks the sources (names and sizes only, same excludes, no links followed) and reports the totals to progress.
        /// Unreadable folders are skipped; this is only an estimate.
        /// </summary>
        private Task EstimateAsync(List<string> sources, CancellationToken ct)
        {
            long items = 0, bytes = 0;
            EnumerationOptions options = new() { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false };
            Stack<string> pending = new();
            foreach (string source in sources)
            {
                try
                {
                    FileSystemInfo info = File.GetAttributes(source).HasFlag(FileAttributes.Directory) ? new DirectoryInfo(source) : new FileInfo(source);
                    if (info is DirectoryInfo && info.LinkTarget == null) pending.Push(source);
                    else
                    {
                        items++;
                        if (info is FileInfo file && info.LinkTarget == null) bytes += file.Length;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = pending.Pop();
                try
                {
                    foreach (FileSystemInfo info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
                    {
                        bool isDir = info.Attributes.HasFlag(FileAttributes.Directory) && info.LinkTarget == null;
                        string path = Path.Combine(dir, info.Name);
                        if (_cacheDir != null && PathMap.IsUnder(path, _cacheDir)) continue;
                        if (_excludes.IsExcluded(path, info.Name, isDir)) continue;
                        if (isDir)
                        {
                            pending.Push(path);
                            continue;
                        }

                        items++;
                        if (info is FileInfo file && info.LinkTarget == null) bytes += file.Length;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                }
            }

            _options.Progress.Expect(items, bytes);
            return Task.CompletedTask;
        }

        private async Task<(string Id, Snapshot Snapshot)?> FindParentAsync(List<string> sources, CancellationToken ct)
        {
            List<(string Id, Snapshot Snapshot)> snapshots = await _repo.LoadSnapshotsAsync(ct);
            if (_options.ParentSnapshotId != null)
            {
                return snapshots.FirstOrDefault(s => s.Id.StartsWith(_options.ParentSnapshotId, StringComparison.OrdinalIgnoreCase)) is { Id: not null } found
                    ? found
                    : throw new ArgumentException($"Parent snapshot '{_options.ParentSnapshotId}' not found.");
            }

            HashSet<string> wanted = sources.ToHashSet(PathMap.Comparer);
            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                Snapshot s = snapshots[i].Snapshot;
                if (s.Host.Equals(_options.Host, StringComparison.OrdinalIgnoreCase) && wanted.SetEquals(s.Paths)) return snapshots[i];
            }

            // Fall back to any snapshot of this host: unchanged subtrees still match by name.
            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                if (snapshots[i].Snapshot.Host.Equals(_options.Host, StringComparison.OrdinalIgnoreCase)) return snapshots[i];
            }

            return null;
        }

        private sealed class VirtualDir
        {
            public string Path { get; init; } = string.Empty;
            public bool IsSource { get; set; }
            public SortedDictionary<string, VirtualDir> Children { get; } = new(StringComparer.Ordinal);
        }

        private async Task<string> SaveVirtualAsync(VirtualDir dir, Tree? parentTree, CancellationToken ct)
        {
            Tree tree = new();
            foreach ((string name, VirtualDir child) in dir.Children)
            {
                Node? parentNode = parentTree?.Find(name);
                if (child.IsSource)
                {
                    Node? node = await BackupItemAsync(child.Path, name, parentNode, rootDevice: null, isSource: true, ct);
                    if (node != null) tree.Nodes.Add(node);
                    continue;
                }

                // A folder above a source is not itself backed up; it is only the path to the sources. Keep its metadata from
                // the previous snapshot so unrelated activity in it (say, the home folder) does not count as a change.
                Node dirNode;
                if (parentNode is { Type: NodeType.Directory })
                {
                    dirNode = parentNode.Clone();
                }
                else
                {
                    try
                    {
                        dirNode = FileMeta.Stat(ReadPath(child.Path), name);
                        dirNode.Type = NodeType.Directory;
                    }
                    catch (Exception)
                    {
                        dirNode = new Node { Name = name, Type = NodeType.Directory };
                    }
                }

                Tree? parentSub = parentNode?.Subtree != null ? await TryLoadTreeAsync(parentNode.Subtree, child.Path, ct) : null;
                dirNode.Subtree = await SaveVirtualAsync(child, parentSub, ct);
                tree.Nodes.Add(dirNode);
            }

            return await _repo.SaveTreeAsync(tree, ct);
        }

        private string ReadPath(string path) => _readPathMapper?.Invoke(path) ?? path;

        private async Task<Tree?> TryLoadTreeAsync(string id, string path, CancellationToken ct)
        {
            try
            {
                return await _repo.LoadTreeAsync(id, ct);
            }
            catch (Exception ex) when (ex is CorruptDataException or MissingBlobException)
            {
                Log.Warning("Previous listing of {Path} is unreadable ({Error}); every file below it will be re-read.", path, ex.Message);
                return null;
            }
        }

        private void AddError(string path, string message)
        {
            lock (_errors) _errors.Add(new EngineError(path, message));
            Log.Warning("{Path}: {Message}", path, message);
            _options.Progress.Error(path, message);
        }

        /// <summary>
        /// Backs up one item. Returns null only for an item that does not exist and has no previous version.
        /// </summary>
        private async Task<Node?> BackupItemAsync(string path, string name, Node? parentNode, ulong? rootDevice, bool isSource, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Node node;
            try
            {
                node = FileMeta.Stat(ReadPath(path), name);
            }
            catch (FileNotFoundException) when (!isSource)
            {
                return null; // Deleted between listing and reading.
            }
            catch (Exception ex)
            {
                AddError(path, isSource ? $"Source is not accessible: {ex.Message}" : ex.Message);
                return CarryForward(parentNode);
            }

            switch (node.Type)
            {
                case NodeType.Directory:
                    Interlocked.Increment(ref _dirs);
                    rootDevice ??= node.Device;
                    if (_options.OneFileSystem && rootDevice != null && node.Device != null && node.Device != rootDevice)
                    {
                        _options.Progress.Message($"Not crossing into another file system: {path}");
                        node.Subtree = await _repo.SaveTreeAsync(new Tree(), ct);
                        return node;
                    }

                    if (parentNode is { Type: NodeType.Directory, Subtree: { } previousTree } && !NeedsListing(path) && _repo.Index.Has(BlobType.Tree, previousTree))
                    {
                        node.Subtree = previousTree;
                        Interlocked.Increment(ref _reused);
                        return node;
                    }

                    node.Subtree = await BackupDirectoryAsync(path, parentNode?.Type == NodeType.Directory ? parentNode.Subtree : null, rootDevice, ct);
                    return node;

                case NodeType.File:
                    return await BackupFileAsync(path, node, parentNode, ct);

                default:
                    _options.Progress.Item(path, ItemStatus.Unchanged, 0);
                    return node;
            }
        }

        /// <summary>With <see cref="BackupOptions.ChangedPaths"/>: whether a folder holds a change (or is inside a changed folder).</summary>
        private bool NeedsListing(string folder)
        {
            if (_changedPaths == null) return true;
            foreach (string changed in _changedPaths)
            {
                if (PathMap.IsUnder(changed, folder) || PathMap.IsUnder(folder, changed)) return true;
            }

            return false;
        }

        private static Node? CarryForward(Node? parentNode)
        {
            if (parentNode == null) return null;
            parentNode.Extended ??= new();
            parentNode.Extended[StaleKey] = "read-error";
            return parentNode;
        }

        private async Task<string> BackupDirectoryAsync(string path, string? parentTreeId, ulong? rootDevice, CancellationToken ct)
        {
            Tree? parentTree = parentTreeId != null ? await TryLoadTreeAsync(parentTreeId, path, ct) : null;

            List<(string Name, string Path, bool IsDir)> entries = new();
            try
            {
                EnumerationOptions options = new() { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
                foreach (FileSystemInfo info in new DirectoryInfo(ReadPath(path)).EnumerateFileSystemInfos("*", options))
                {
                    string childPath = Path.Combine(path, info.Name);
                    bool isDir = info.Attributes.HasFlag(FileAttributes.Directory) && info.LinkTarget == null;
                    if (_cacheDir != null && PathMap.IsUnder(childPath, _cacheDir)) continue;
                    if (_excludes.IsExcluded(childPath, info.Name, isDir)) continue;
                    entries.Add((info.Name, childPath, isDir));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                AddError(path, $"Cannot list directory: {ex.Message}");
                if (parentTreeId != null && parentTree != null) return parentTreeId; // Keep the previous listing instead of recording an empty folder.
                return await _repo.SaveTreeAsync(new Tree(), ct);
            }

            Node?[] nodes = new Node?[entries.Count];

            // Files in parallel; directories recurse one at a time (each recursion is parallel inside).
            List<Task> fileTasks = new();
            for (int i = 0; i < entries.Count; i++)
            {
                (string name, string childPath, bool isDir) = entries[i];
                if (isDir) continue;
                int slot = i;
                await _fileSlots.WaitAsync(ct);
                fileTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        nodes[slot] = await BackupItemAsync(childPath, name, parentTree?.Find(name), rootDevice, false, ct);
                    }
                    finally
                    {
                        _fileSlots.Release();
                    }
                }, ct));
            }

            // Subfolders run in parallel while a folder slot is free, otherwise inline (depth first).
            // Never waiting for a slot means no deadlock, and memory stays bounded by depth x slots.
            for (int i = 0; i < entries.Count; i++)
            {
                (string name, string childPath, bool isDir) = entries[i];
                if (!isDir) continue;
                int slot = i;
                if (_dirSlots.Wait(0))
                {
                    fileTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            nodes[slot] = await BackupItemAsync(childPath, name, parentTree?.Find(name), rootDevice, false, ct);
                        }
                        finally
                        {
                            _dirSlots.Release();
                        }
                    }, ct));
                }
                else
                {
                    nodes[i] = await BackupItemAsync(childPath, name, parentTree?.Find(name), rootDevice, false, ct);
                }
            }

            await Task.WhenAll(fileTasks);

            List<Node> listed = nodes.Where(n => n != null).Select(n => n!).ToList();

            // A file the user freed up is meant to be missing from disk: keep it until it is downloaded again or deleted from the vault.
            if (parentTree != null)
            {
                HashSet<string> present = listed.Select(n => n.Name).ToHashSet(PathMap.Comparer);
                foreach (Node previous in parentTree.Nodes)
                {
                    if (previous.Extended?.ContainsKey(OffloadedKey) != true || present.Contains(previous.Name)) continue;
                    if (previous.Content != null && !previous.Content.All(id => _repo.Index.Has(BlobType.Data, id))) continue;
                    listed.Add(previous);
                    Interlocked.Increment(ref _files);
                    Interlocked.Add(ref _bytes, previous.Size);
                }
            }

            Tree tree = new() { Nodes = listed };
            return await _repo.SaveTreeAsync(tree, ct);
        }

        private static bool Unchanged(Node current, Node? previous)
        {
            return previous is { Type: NodeType.File, Content: not null } &&
                   previous.Size == current.Size &&
                   previous.ModifiedTicks == current.ModifiedTicks &&
                   (previous.ChangedTicks == null || current.ChangedTicks == null || previous.ChangedTicks == current.ChangedTicks) &&
                   (previous.Inode == null || current.Inode == null || previous.Inode == current.Inode) &&
                   (previous.Extended == null || !previous.Extended.ContainsKey(StaleKey));
        }

        private async Task<Node> BackupFileAsync(string path, Node node, Node? parentNode, CancellationToken ct)
        {
            Interlocked.Increment(ref _files);
            Interlocked.Add(ref _bytes, node.Size);

            if (!_options.Rehash && Unchanged(node, parentNode) && parentNode!.Content!.All(id => _repo.Index.Has(BlobType.Data, id)))
            {
                node.Content = parentNode.Content;
                Interlocked.Increment(ref _unchanged);
                _options.Progress.Item(path, ItemStatus.Unchanged, node.Size);
                return node;
            }

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    (List<string> content, long length) = await ChunkFileAsync(ReadPath(path), ct);
                    Node after = FileMeta.Stat(ReadPath(path), node.Name);
                    bool stable = after.Size == length && after.ModifiedTicks == node.ModifiedTicks;
                    if (!stable && attempt < 3)
                    {
                        node = after;
                        continue; // Changed while reading; try again.
                    }

                    if (!stable) AddError(path, "File kept changing while it was read; the stored copy may be inconsistent.");

                    node.Size = length;
                    node.Content = content;
                    bool isNew = parentNode is not { Type: NodeType.File };
                    if (isNew) Interlocked.Increment(ref _new);
                    else Interlocked.Increment(ref _changed);
                    _options.Progress.Item(path, isNew ? ItemStatus.New : ItemStatus.Changed, length);
                    return node;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !ct.IsCancellationRequested)
                {
                    AddError(path, $"Cannot read file: {ex.Message}");
                    return CarryForward(parentNode) ?? MarkUnreadable(node);
                }
            }
        }

        private static Node MarkUnreadable(Node node)
        {
            node.Content = null;
            node.Type = NodeType.Other;
            node.Extended ??= new();
            node.Extended[StaleKey] = "read-error";
            return node;
        }

        private async Task<(List<string> Content, long Length)> ChunkFileAsync(string path, CancellationToken ct)
        {
            List<string> content = new();
            long length = 0;
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            _options.Progress.FileStarted(path, stream.Length);
            try
            {
                await foreach (byte[] chunk in _repo.Chunker.ChunkAsync(stream, ct))
                {
                    (string id, _) = await _repo.SaveBlobAsync(BlobType.Data, chunk, ct);
                    content.Add(id);
                    length += chunk.Length;
                    _options.Progress.FileProgress(path, length);
                }
            }
            finally
            {
                _options.Progress.FileFinished(path);
            }

            return (content, length);
        }
    }
}
