// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    public sealed class CheckOptions
    {
        /// <summary>Download packs and verify every blob, not just the structure.</summary>
        public bool ReadData { get; init; }

        /// <summary>Percentage (1-100) of packs to read when <see cref="ReadData"/> is set.</summary>
        public double SubsetPercent { get; init; } = 100;

        public IEngineProgress Progress { get; init; } = NullProgress.Instance;
    }

    public sealed class CheckResult
    {
        public int Snapshots { get; set; }
        public int Trees { get; set; }
        public long DataBlobs { get; set; }
        public int Packs { get; set; }
        public int PacksRead { get; set; }
        public int UnreferencedPacks { get; set; }
        public List<string> Errors { get; } = new();
        public bool Ok => Errors.Count == 0;
    }

    /// <summary>
    /// Verifies a vault. Never modifies or deletes anything.
    /// </summary>
    public sealed class CheckEngine
    {
        private readonly Repository.Repository _repo;
        private readonly CheckOptions _options;
        private readonly CheckResult _result = new();

        public CheckEngine(Repository.Repository repo, CheckOptions options)
        {
            _repo = repo;
            _options = options;
        }

        private void Error(string message)
        {
            _result.Errors.Add(message);
            _options.Progress.Error("vault", message);
        }

        public async Task<CheckResult> RunAsync(CancellationToken ct = default)
        {
            await using VaultLock vaultLock = await _repo.LockAsync(exclusive: false, ct);

            // Index files.
            MasterIndex index = new();
            foreach (string name in await _repo.ListAsync(FileKind.Index, ct))
            {
                try
                {
                    foreach (PackEntry pack in (await _repo.LoadFileAsync<IndexFile>(FileKind.Index, name, ct)).Packs) index.Add(pack);
                }
                catch (Exception ex) when (ex is CorruptDataException or BackendFileNotFoundException)
                {
                    Error($"Index file {name[..12]} is damaged: {ex.Message}");
                }
            }

            // Packs present and of the right size.
            Dictionary<string, long> listed = new(StringComparer.Ordinal);
            await foreach (BackendEntry entry in _repo.Backend.ListAsync(FileKind.Pack, ct)) listed[entry.Name] = entry.Size;
            _result.Packs = listed.Count;

            foreach (PackEntry pack in index.Packs)
            {
                if (!listed.TryGetValue(pack.Id, out long size)) Error($"Pack {pack.Id[..12]} is in the index but missing from the vault.");
                else if (pack.Size > 0 && size != pack.Size) Error($"Pack {pack.Id[..12]} has size {size:N0}, expected {pack.Size:N0}.");
            }

            _result.UnreferencedPacks = listed.Keys.Count(id => !index.HasPack(id));
            if (_result.UnreferencedPacks > 0)
                _options.Progress.Message($"{_result.UnreferencedPacks:N0} packs are not referenced by the index (left by an interrupted backup; prune removes them).");

            // Snapshots and their trees.
            HashSet<string> visited = new(StringComparer.Ordinal);
            HashSet<string> dataSeen = new(StringComparer.Ordinal);
            foreach (string name in await _repo.ListAsync(FileKind.Snapshot, ct))
            {
                Snapshot snapshot;
                try
                {
                    snapshot = await _repo.LoadFileAsync<Snapshot>(FileKind.Snapshot, name, ct);
                }
                catch (Exception ex) when (ex is CorruptDataException or BackendFileNotFoundException)
                {
                    Error($"Snapshot {name[..8]} is damaged: {ex.Message}");
                    continue;
                }

                _result.Snapshots++;
                _options.Progress.Message($"Checking snapshot {name[..8]} ({snapshot.Time.ToLocalTime():g})");
                await CheckTreeAsync(index, snapshot.Tree, string.Empty, name[..8], visited, dataSeen, ct);
            }

            _result.DataBlobs = dataSeen.Count;

            if (_options.ReadData) await ReadPacksAsync(index, listed, ct);
            return _result;
        }

        private async Task CheckTreeAsync(MasterIndex index, string treeId, string path, string snapshot, HashSet<string> visited, HashSet<string> dataSeen, CancellationToken ct)
        {
            if (!visited.Add(treeId)) return;
            _result.Trees++;

            if (!index.Has(BlobType.Tree, treeId))
            {
                Error($"Snapshot {snapshot}: folder listing for '{path}/' is missing from the index.");
                return;
            }

            Tree tree;
            try
            {
                tree = await _repo.LoadTreeAsync(treeId, ct);
            }
            catch (Exception ex) when (ex is CorruptDataException or MissingBlobException or BackendFileNotFoundException or IOException)
            {
                Error($"Snapshot {snapshot}: folder listing for '{path}/' cannot be read: {ex.Message}");
                return;
            }

            foreach (Node node in tree.Nodes)
            {
                string childPath = $"{path}/{node.Name}";
                if (node.Content != null)
                {
                    foreach (string id in node.Content)
                    {
                        if (!dataSeen.Add(id)) continue;
                        if (!index.Has(BlobType.Data, id)) Error($"Snapshot {snapshot}: data for '{childPath}' is missing (blob {id[..12]}).");
                    }
                }

                if (node.Subtree != null) await CheckTreeAsync(index, node.Subtree, childPath, snapshot, visited, dataSeen, ct);
            }
        }

        private async Task ReadPacksAsync(MasterIndex index, Dictionary<string, long> listed, CancellationToken ct)
        {
            List<PackEntry> packs = index.Packs.Where(p => listed.ContainsKey(p.Id)).ToList();
            double fraction = Math.Clamp(_options.SubsetPercent, 0, 100) / 100.0;
            if (fraction < 1)
            {
                packs = packs.OrderBy(_ => Random.Shared.Next()).Take(Math.Max(1, (int)Math.Ceiling(packs.Count * fraction))).ToList();
            }

            int done = 0;
            await System.Threading.Tasks.Parallel.ForEachAsync(packs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (pack, token) =>
            {
                List<string> problems = new();
                try
                {
                    byte[] data = await _repo.Backend.GetAsync(FileKind.Pack, pack.Id, ct: token);
                    if (Codec.Sha256(data) != pack.Id) problems.Add($"Pack {pack.Id[..12]} does not match its hash (the file is damaged).");
                    else
                    {
                        PackHeader header = await _repo.ReadPackHeaderAsync(data);
                        HashSet<(BlobType, string)> inHeader = header.Blobs.Select(b => (b.Type, b.Id)).ToHashSet();
                        foreach (BlobEntry blob in pack.Blobs)
                        {
                            if (!inHeader.Contains((blob.Type, blob.Id))) problems.Add($"Pack {pack.Id[..12]}: blob {blob.Id[..12]} is in the index but not in the pack header.");
                            try
                            {
                                _repo.VerifyBlob(blob, data);
                            }
                            catch (CorruptDataException ex)
                            {
                                problems.Add($"Pack {pack.Id[..12]}: {ex.Message}");
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is CorruptDataException or BackendFileNotFoundException or IOException)
                {
                    problems.Add($"Pack {pack.Id[..12]} cannot be read: {ex.Message}");
                }

                lock (_result)
                {
                    foreach (string problem in problems) Error(problem);
                    _result.PacksRead++;
                    done++;
                    if (done % 25 == 0) _options.Progress.Message($"Read {done:N0} / {packs.Count:N0} packs");
                }
            });
        }
    }

    public static class SnapshotOperations
    {
        /// <summary>
        /// Deletes the given snapshots (only the snapshot files; run prune to free space).
        /// </summary>
        public static async Task ForgetAsync(Repository.Repository repo, IEnumerable<string> snapshotIds, CancellationToken ct = default)
        {
            await using VaultLock vaultLock = await repo.LockAsync(exclusive: true, ct);
            foreach (string id in snapshotIds) await repo.Backend.DeleteAsync(FileKind.Snapshot, id, ct);
        }
    }
}
