// Copyright 2026 Entex Interactive

using System.Security.Cryptography;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    public enum OverwriteMode
    {
        /// <summary>Never touch an existing file.</summary>
        Never,

        /// <summary>Replace an existing file only if its content differs from the snapshot (default).</summary>
        IfChanged,

        /// <summary>Always rewrite existing files.</summary>
        Always,
    }

    public sealed class RestoreOptions
    {
        /// <summary>Only restore these paths (as recorded in the snapshot). Empty restores everything.</summary>
        public IReadOnlyList<string> Include { get; init; } = [];

        /// <summary>Restore below this folder instead of the original locations.</summary>
        public string? Target { get; init; }

        public OverwriteMode Overwrite { get; init; } = OverwriteMode.IfChanged;

        /// <summary>
        /// Restore file owners (uid/gid, only when running as root). Null: only for snapshots made by this machine,
        /// because numeric IDs can belong to different users on another machine.
        /// </summary>
        public bool? RestoreOwner { get; init; }

        /// <summary>Only report what would be restored (and, with <see cref="Mirror"/>, removed).</summary>
        public bool DryRun { get; init; }

        /// <summary>
        /// Roll back: inside the backed-up folders being restored, also remove files and folders that are not in the snapshot,
        /// so they end up exactly as they were. Removed items go to the Recycle Bin on Windows, or to <see cref="TrashDirectory"/>.
        /// Items <see cref="MirrorKeep"/> excludes (ignored files, which were never backed up) are left alone.
        /// </summary>
        public bool Mirror { get; init; }

        /// <summary>With <see cref="Mirror"/>: paths that are never removed (the ignore rules used for backups).</summary>
        public PathFilter? MirrorKeep { get; init; }

        /// <summary>With <see cref="Mirror"/>, where removed items are moved when there is no Recycle Bin. Null: Parallel's trash folder.</summary>
        public string? TrashDirectory { get; init; }

        /// <summary>Leave files that were freed up (kept only in the vault) where they are instead of downloading them.</summary>
        public bool SkipOffloaded { get; init; }

        public int Parallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

        public IEngineProgress Progress { get; init; } = NullProgress.Instance;
    }

    public sealed class RestoreResult
    {
        public long Restored { get; set; }
        public long Unchanged { get; set; }
        public long Skipped { get; set; }
        public long Bytes { get; set; }
        public List<EngineError> Errors { get; } = new();

        /// <summary>Items stored under a different name because the destination can't hold the original one.</summary>
        public List<(string Source, string Destination)> Renamed { get; } = new();

        /// <summary>With <see cref="RestoreOptions.Mirror"/>: items that were (or, in a dry run, would be) removed because the snapshot doesn't have them.</summary>
        public List<string> Removed { get; } = new();

        /// <summary>Files that would be replaced (dry run only).</summary>
        public List<string> WouldReplace { get; } = new();
    }

    /// <summary>
    /// Restores files from a snapshot.
    /// <para>Guarantees: a file is written to a temporary name, every chunk is verified, and only then is it moved over the destination.
    /// A failure removes only the temporary file. Existing files are never deleted, except by <see cref="RestoreOptions.Mirror"/>, which moves them to the trash.</para>
    /// </summary>
    public sealed class RestoreEngine
    {
        private const string TempMarker = ".parallel-tmp-";

        private readonly Repository.Repository _repo;
        private readonly RestoreOptions _options;
        private readonly RestoreResult _result = new();
        private List<List<string>> _include = new();
        private SnapshotOs _os;
        private StringComparison _comparison;
        private bool _restoreOwner;
        private bool _caseInsensitiveDest;

        private readonly List<(Node Node, string Dest, string Source)> _files = new();
        private readonly List<(Node Node, string Dest, string Source)> _links = new();
        private readonly List<(Node Node, string Dest, int Depth, bool ApplyMeta)> _dirs = new();
        private readonly List<(string Dest, int Depth, HashSet<string> Names)> _mirrorDirs = new();
        private List<List<string>> _snapshotRoots = new();

        public RestoreEngine(Repository.Repository repo, RestoreOptions options)
        {
            _repo = repo;
            _options = options;
        }

        public async Task<RestoreResult> RunAsync(Snapshot snapshot, CancellationToken ct = default)
        {
            _os = SnapshotPaths.OsOf(snapshot);
            _comparison = SnapshotPaths.Comparison(_os);
            if (string.IsNullOrEmpty(_options.Target) && !SnapshotPaths.IsNative(_os))
                throw new ArgumentException($"This snapshot was made on {SnapshotPaths.DisplayName(_os)} (host {snapshot.Host}). Choose a folder to restore it into with a target.");

            _include = _options.Include.Select(p => SnapshotPaths.Parse(p, _os)).ToList();
            _restoreOwner = _options.RestoreOwner ?? (_os == SnapshotPaths.Current && snapshot.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase));

            await using VaultLock vaultLock = await _repo.LockAsync(exclusive: false, ct);

            _snapshotRoots = snapshot.Paths.Select(p => { try { return SnapshotPaths.Parse(p, _os); } catch (ArgumentException) { return new List<string> { p }; } }).ToList();
            string probeAt = !string.IsNullOrEmpty(_options.Target) ? Path.GetFullPath(_options.Target)
                : _snapshotRoots.Count > 0 ? PathMap.FromComponents(_snapshotRoots[0])
                : Environment.CurrentDirectory;
            _caseInsensitiveDest = IsCaseInsensitive(probeAt);
            await PlanAsync(await _repo.LoadTreeAsync(snapshot.Tree, ct), [], [], ct);

            if (_include.Count > 0 && _files.Count + _links.Count + _dirs.Count == 0)
                throw new ArgumentException($"None of the requested paths exist in the snapshot: {string.Join(", ", _options.Include)}");

            if (_options.DryRun)
            {
                foreach ((Node node, string dest, _) in _files)
                {
                    bool exists = File.Exists(dest);
                    if (exists && _options.Overwrite == OverwriteMode.Never) Interlocked.Increment(ref _skipped);
                    else if (exists && _options.Overwrite == OverwriteMode.IfChanged && await MatchesAsync(node, dest, ct)) Interlocked.Increment(ref _unchanged);
                    else
                    {
                        if (exists) _result.WouldReplace.Add(dest);
                        _restored++;
                        _bytes += node.Size;
                        _options.Progress.Item(dest, ItemStatus.Restored, node.Size);
                    }
                }

                if (_options.Mirror) RemoveExtras(dryRun: true);

                return Finish();
            }

            _options.Progress.Expect(_files.Count + _links.Count, _files.Sum(f => f.Node.Size));

            foreach ((_, string dest, _, _) in _dirs.OrderBy(d => d.Depth))
            {
                try
                {
                    if (File.Exists(dest)) throw new IOException("A file with this name already exists; not replacing it with a folder.");
                    Directory.CreateDirectory(dest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AddError(dest, ex.Message);
                }
            }

            await System.Threading.Tasks.Parallel.ForEachAsync(_files, new ParallelOptions { MaxDegreeOfParallelism = _options.Parallelism, CancellationToken = ct },
                async (item, token) => await RestoreFileAsync(item.Node, item.Dest, token));

            foreach ((Node node, string dest, _) in _links) RestoreLink(node, dest);

            if (_options.Mirror) RemoveExtras(dryRun: false);

            // Directory times last (writing children changes them), deepest first.
            // Folders above the backed up paths (C:\, /home, ...) are only created, never modified.
            foreach ((Node node, string dest, _, _) in _dirs.Where(d => d.ApplyMeta).OrderByDescending(d => d.Depth))
            {
                try
                {
                    if (Directory.Exists(dest)) FileMeta.Apply(dest, node, _restoreOwner);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Log.Debug("Could not set metadata on {Path}: {Error}", dest, ex.Message);
                }
            }

            return Finish();
        }

        private RestoreResult Finish()
        {
            _result.Restored = Interlocked.Read(ref _restored);
            _result.Unchanged = Interlocked.Read(ref _unchanged);
            _result.Skipped = Interlocked.Read(ref _skipped);
            _result.Bytes = Interlocked.Read(ref _bytes);
            return _result;
        }

        private void AddError(string path, string message)
        {
            lock (_result) _result.Errors.Add(new EngineError(path, message));
            Log.Warning("{Path}: {Message}", path, message);
            _options.Progress.Error(path, message);
        }

        #region Planning

        private enum Selection
        {
            None,
            Ancestor,
            Included,
        }

        private Selection Select(List<string> parts)
        {
            if (_include.Count == 0) return Selection.Included;
            Selection result = Selection.None;
            foreach (List<string> include in _include)
            {
                if (SnapshotPaths.StartsWith(parts, include, _comparison)) return Selection.Included;
                if (SnapshotPaths.StartsWith(include, parts, _comparison)) result = Selection.Ancestor;
            }

            return result;
        }

        /// <param name="parts">Path of the item in the snapshot.</param>
        /// <param name="mapped">The same path with destination-safe names.</param>
        private string Destination(List<string> parts, List<string> mapped)
        {
            if (string.IsNullOrEmpty(_options.Target)) return PathMap.FromComponents(mapped);

            string target = Path.GetFullPath(_options.Target);

            // Keep the included folder's own name: --path C:\Users\me\Docs --target D:\R => D:\R\Docs\...
            // Without --path, the full original path is recreated below the target: D:\R\C\Users\me\...
            List<string>? include = _include.FirstOrDefault(i => SnapshotPaths.StartsWith(parts, i, _comparison));
            int start = include != null ? Math.Max(include.Count - 1, 0) : 0;
            return Path.Combine([target, .. mapped.Skip(start).Select((name, i) => start + i == 0 ? PathMap.Sanitize(name) : name)]);
        }

        private async Task PlanAsync(Tree tree, List<string> parts, List<string> mappedParts, CancellationToken ct)
        {
            // Top-level Windows components are volumes ("C:", "\\server\share"), not names.
            bool volumes = parts.Count == 0 && _os == SnapshotOs.Windows;
            string[] names = volumes
                ? tree.Nodes.Select(n => n.Name).ToArray()
                : NameMapper.MapSiblings(tree.Nodes.Select(n => n.Name).ToList(), OperatingSystem.IsWindows(), _caseInsensitiveDest);

            for (int index = 0; index < tree.Nodes.Count; index++)
            {
                Node node = tree.Nodes[index];
                ValidateName(node.Name, volumes);
                List<string> childParts = [.. parts, node.Name];
                List<string> childMapped = [.. mappedParts, names[index]];
                string source = SnapshotPaths.Format(childParts, _os);
                Selection selection = Select(childParts);
                if (selection == Selection.None) continue;

                string? dest = selection == Selection.Included ? Destination(childParts, childMapped) : null;
                if (dest != null && names[index] != node.Name)
                {
                    _result.Renamed.Add((source, dest));
                    Log.Information("Restoring {Source} as {Destination}", source, dest);
                }

                if (_options.SkipOffloaded && FileHistory.IsOffloaded(node))
                {
                    Log.Debug("Leaving freed-up item in the vault: {Path}", source);
                    continue;
                }

                if (node.Type == NodeType.Directory)
                {
                    bool insideSource = _snapshotRoots.Any(r => SnapshotPaths.StartsWith(childParts, r, _comparison));
                    bool applyMeta = !string.IsNullOrEmpty(_options.Target) || insideSource;
                    if (dest != null) _dirs.Add((node, dest, childParts.Count, applyMeta));
                    if (node.Subtree != null)
                    {
                        Tree sub;
                        try
                        {
                            sub = await _repo.LoadTreeAsync(node.Subtree, ct);
                        }
                        catch (Exception ex) when (ex is CorruptDataException or MissingBlobException)
                        {
                            AddError(source, $"Folder listing is damaged in the vault: {ex.Message}");
                            continue;
                        }

                        // Only folders that were backed up are mirrored; the folders above a source (C:\, /home) hold other things too.
                        if (_options.Mirror && dest != null && insideSource)
                        {
                            string[] subNames = NameMapper.MapSiblings(sub.Nodes.Select(n => n.Name).ToList(), OperatingSystem.IsWindows(), _caseInsensitiveDest);
                            _mirrorDirs.Add((dest, childParts.Count, subNames.ToHashSet(_caseInsensitiveDest ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)));
                        }

                        await PlanAsync(sub, childParts, childMapped, ct);
                    }

                    continue;
                }

                if (dest == null) continue;
                switch (node.Type)
                {
                    case NodeType.File:
                        _files.Add((node, dest, source));
                        break;
                    case NodeType.Symlink:
                        _links.Add((node, dest, source));
                        break;
                    default:
                        Interlocked.Increment(ref _skipped);
                        Log.Debug("Not restoring special file {Path}", source);
                        break;
                }
            }
        }

        /// <summary>Mirror: removes what is on disk in the restored folders but not in the snapshot. Deepest folders first.</summary>
        private void RemoveExtras(bool dryRun)
        {
            string? trash = null;
            foreach ((string dir, _, HashSet<string> names) in _mirrorDirs.OrderByDescending(d => d.Depth))
            {
                List<FileSystemInfo> entries;
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    EnumerationOptions options = new() { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false };
                    entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AddError(dir, $"Cannot list folder to remove extra files: {ex.Message}");
                    continue;
                }

                foreach (FileSystemInfo entry in entries)
                {
                    if (names.Contains(entry.Name) || entry.Name.Contains(TempMarker, StringComparison.Ordinal)) continue;
                    bool isDir = entry.Attributes.HasFlag(FileAttributes.Directory) && entry.LinkTarget == null;
                    if (_options.MirrorKeep?.IsExcluded(entry.FullName, isDir) == true) continue;

                    lock (_result) _result.Removed.Add(entry.FullName);
                    _options.Progress.Item(entry.FullName, ItemStatus.Removed, 0);
                    if (dryRun) continue;
                    try
                    {
                        Trash.Move(entry.FullName, isDir, ref trash, _options.TrashDirectory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        AddError(entry.FullName, $"Could not remove: {ex.Message}");
                    }
                }
            }
        }

        private static void ValidateName(string name, bool isVolume)
        {
            // A tampered snapshot must not be able to write outside the destination.
            // Other characters (like '\' in a Linux name) are legal somewhere and are handled by NameMapper.
            if (name is "" or "." or ".." || name.Contains('\0') || (!isVolume && name.Contains('/')))
                throw new CorruptDataException($"Invalid name in snapshot: '{name}'");
        }

        /// <summary>
        /// Whether names that differ only by case refer to the same file at <paramref name="path"/> (or its nearest existing parent).
        /// Probed rather than assumed: a USB drive on Linux can be case-insensitive, and Windows folders can be case-sensitive.
        /// </summary>
        private bool IsCaseInsensitive(string path)
        {
            bool fallback = !OperatingSystem.IsLinux();
            try
            {
                string? dir = path;
                while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                if (dir == null) return fallback;

                foreach (string entry in Directory.EnumerateFileSystemEntries(dir).Take(100))
                {
                    string name = Path.GetFileName(entry);
                    string swapped = new(name.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToArray());
                    if (swapped == name) continue;
                    string other = Path.Combine(dir, swapped);
                    return File.Exists(other) || Directory.Exists(other);
                }

                if (_options.DryRun) return fallback;
                string probe = "parallel-case-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
                string probePath = Path.Combine(dir, probe);
                File.WriteAllBytes(probePath, []);
                try
                {
                    return File.Exists(Path.Combine(dir, probe.ToUpperInvariant()));
                }
                finally
                {
                    File.Delete(probePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return fallback;
            }
        }

        #endregion

        #region Files

        private Task<bool> MatchesAsync(Node node, string path, CancellationToken ct) => MatchesContentAsync(_repo, node, path, ct);

        /// <summary>True if the file at <paramref name="path"/> has exactly the content stored for <paramref name="node"/> (read and chunked in full).</summary>
        public static async Task<bool> MatchesContentAsync(Repository.Repository repo, Node node, string path, CancellationToken ct = default)
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length != node.Size || node.Content == null) return false;

            int index = 0;
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await foreach (byte[] chunk in repo.Chunker.ChunkAsync(stream, ct))
            {
                if (index >= node.Content.Count || repo.ComputeBlobId(chunk) != node.Content[index]) return false;
                index++;
            }

            return index == node.Content.Count;
        }

        private async Task RestoreFileAsync(Node node, string dest, CancellationToken ct)
        {
            string? temp = null;
            try
            {
                if (Directory.Exists(dest)) throw new IOException("A folder with this name already exists; not replacing it with a file.");

                bool replacing = File.Exists(dest);
                if (replacing)
                {
                    if (_options.Overwrite == OverwriteMode.Never)
                    {
                        Interlocked.Increment(ref _skipped);
                        _options.Progress.Item(dest, ItemStatus.Skipped, 0);
                        return;
                    }

                    if (_options.Overwrite == OverwriteMode.IfChanged && await MatchesAsync(node, dest, ct))
                    {
                        FileMeta.Apply(dest, node, _restoreOwner);
                        Interlocked.Increment(ref _unchanged);
                        _options.Progress.Item(dest, ItemStatus.Unchanged, node.Size);
                        return;
                    }
                }

                string dir = Path.GetDirectoryName(dest)!;
                Directory.CreateDirectory(dir);
                temp = Path.Combine(dir, Path.GetFileName(dest) + TempMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));

                long written = 0;
                _options.Progress.FileStarted(dest, node.Size);
                try
                {
                    await using FileStream output = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                    foreach (string id in node.Content ?? [])
                    {
                        byte[] data = await _repo.LoadBlobAsync(BlobType.Data, id, ct); // Verified against its ID.
                        await output.WriteAsync(data, ct);
                        written += data.Length;
                        _options.Progress.FileProgress(dest, written);
                    }

                    await output.FlushAsync(ct);
                    // Replacing an existing file: make the new content durable before the rename, so a power cut can't leave an empty file
                    // where the old one was. A new file has nothing to lose, and syncing thousands of them is slow.
                    if (replacing) output.Flush(flushToDisk: true);
                }
                finally
                {
                    _options.Progress.FileFinished(dest);
                }

                if (written != node.Size) throw new CorruptDataException($"Restored size {written} does not match the recorded size {node.Size}.");

                if (OperatingSystem.IsWindows() && File.Exists(dest))
                {
                    FileAttributes attributes = File.GetAttributes(dest);
                    if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(dest, attributes & ~FileAttributes.ReadOnly);
                }

                File.Move(temp, dest, overwrite: true);
                temp = null;

                try
                {
                    FileMeta.Apply(dest, node, _restoreOwner);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning("Restored {Path} but could not set its metadata: {Error}", dest, ex.Message);
                }

                Interlocked.Increment(ref _restored);
                Interlocked.Add(ref _bytes, written);
                _options.Progress.Item(dest, ItemStatus.Restored, written);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CorruptDataException or MissingBlobException)
            {
                AddError(dest, ex.Message);
            }
            finally
            {
                if (temp != null)
                {
                    try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private long _restored, _unchanged, _skipped, _bytes;

        private void RestoreLink(Node node, string dest)
        {
            try
            {
                FileSystemInfo existing = new FileInfo(dest);
                if (existing.Exists || Directory.Exists(dest))
                {
                    FileSystemInfo info = Directory.Exists(dest) ? new DirectoryInfo(dest) : existing;
                    if (info.LinkTarget == null)
                    {
                        AddError(dest, "A real file or folder exists here; not replacing it with a symbolic link.");
                        return;
                    }

                    if (info.LinkTarget == node.LinkTarget || _options.Overwrite == OverwriteMode.Never)
                    {
                        Interlocked.Increment(ref _skipped);
                        return;
                    }

                    info.Delete(); // Removes only the link itself.
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                bool isDir = node.Extended?.ContainsKey(FileMeta.LinkIsDirectoryKey) == true;
                if (isDir) Directory.CreateSymbolicLink(dest, node.LinkTarget!);
                else File.CreateSymbolicLink(dest, node.LinkTarget!);

                try { FileMeta.Apply(dest, node, _restoreOwner); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                Interlocked.Increment(ref _restored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddError(dest, $"Cannot create symbolic link: {ex.Message}");
            }
        }

        #endregion
    }
}
