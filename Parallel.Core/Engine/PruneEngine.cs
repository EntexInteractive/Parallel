// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Core.Engine
{
    public sealed class PruneOptions
    {
        /// <summary>Repack a pack when less than this fraction of it is still used.</summary>
        public double RepackBelowUsedFraction { get; init; } = 0.5;

        public bool DryRun { get; init; }

        public IEngineProgress Progress { get; init; } = NullProgress.Instance;
    }

    public sealed class PruneResult
    {
        public int Snapshots { get; set; }
        public long UsedBlobs { get; set; }
        public int Packs { get; set; }
        public int PacksDeleted { get; set; }
        public int PacksRepacked { get; set; }
        public int OrphanPacks { get; set; }
        public long BytesFreed { get; set; }
        public long BytesRepacked { get; set; }
    }

    /// <summary>
    /// Removes data that no snapshot references.
    /// <para>Guarantees: holds an exclusive lock; aborts without deleting anything if any referenced data is missing;
    /// writes the new index before deleting old index files, and deletes packs last. An interruption at any point leaves a valid vault.</para>
    /// </summary>
    public sealed class PruneEngine
    {
        private readonly Repository.Repository _repo;
        private readonly PruneOptions _options;

        public PruneEngine(Repository.Repository repo, PruneOptions options)
        {
            _repo = repo;
            _options = options;
        }

        public async Task<PruneResult> RunAsync(CancellationToken ct = default)
        {
            PruneResult result = new();
            await using VaultLock vaultLock = await _repo.LockAsync(exclusive: true, ct);

            await _repo.ReloadIndexAsync(ct);
            List<(string Id, Snapshot Snapshot)> snapshots = await _repo.LoadSnapshotsAsync(ct);
            result.Snapshots = snapshots.Count;

            // 1. Mark everything reachable from any snapshot.
            HashSet<(BlobType, string)> used = new();
            HashSet<string> visitedTrees = new(StringComparer.Ordinal);
            foreach ((string id, Snapshot snapshot) in snapshots)
            {
                _options.Progress.Message($"Scanning snapshot {id[..8]} ({snapshot.Time.ToLocalTime():g})");
                await MarkTreeAsync(snapshot.Tree, used, visitedTrees, $"snapshot {id[..8]}", ct);
            }

            result.UsedBlobs = used.Count;

            // 2. Decide what happens to each pack. Each used blob is assigned to exactly one existing pack.
            Dictionary<string, long> listed = new(StringComparer.Ordinal);
            await foreach (BackendEntry entry in _repo.Backend.ListAsync(FileKind.Pack, ct)) listed[entry.Name] = entry.Size;

            List<PackEntry> indexed = _repo.Index.Packs.Where(p => listed.ContainsKey(p.Id)).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
            Dictionary<(BlobType, string), string> owner = new();
            foreach (PackEntry pack in indexed)
            {
                foreach (BlobEntry blob in pack.Blobs)
                {
                    if (used.Contains((blob.Type, blob.Id))) owner.TryAdd((blob.Type, blob.Id), pack.Id);
                }
            }

            List<(BlobType Type, string Id)> missing = used.Where(b => !owner.ContainsKey(b)).ToList();
            if (missing.Count > 0)
            {
                throw new CorruptDataException($"{missing.Count:N0} referenced blobs are not in any existing pack (for example {missing[0].Type} {missing[0].Id[..12]}). " +
                                               "Prune was aborted and nothing was deleted. Run 'parallel check' for details.");
            }

            List<PackEntry> keep = new();
            List<PackEntry> repack = new();
            List<string> delete = new();
            foreach (PackEntry pack in indexed)
            {
                List<BlobEntry> live = pack.Blobs.Where(b => owner.TryGetValue((b.Type, b.Id), out string? o) && o == pack.Id).ToList();
                long liveBytes = live.Sum(b => (long)b.Length);
                long totalBytes = Math.Max(1, pack.Blobs.Sum(b => (long)b.Length));

                if (live.Count == 0)
                {
                    delete.Add(pack.Id);
                    result.BytesFreed += pack.Size;
                }
                else if ((double)liveBytes / totalBytes < _options.RepackBelowUsedFraction)
                {
                    repack.Add(pack);
                    result.BytesRepacked += liveBytes;
                    result.BytesFreed += pack.Size - liveBytes;
                }
                else
                {
                    keep.Add(pack);
                }
            }

            HashSet<string> indexedIds = indexed.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            List<string> orphans = listed.Keys.Where(id => !indexedIds.Contains(id)).ToList();
            foreach (string orphan in orphans) result.BytesFreed += listed[orphan];

            result.Packs = listed.Count;
            result.PacksDeleted = delete.Count;
            result.PacksRepacked = repack.Count;
            result.OrphanPacks = orphans.Count;

            if (_options.DryRun) return result;

            // 3. Copy the still used blobs out of sparse packs.
            HashSet<string> before = _repo.Index.Packs.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            foreach (PackEntry pack in repack)
            {
                _options.Progress.Message($"Repacking {pack.Id[..12]}");
                byte[] data = await _repo.Backend.GetAsync(FileKind.Pack, pack.Id, ct: ct);
                if (Codec.Sha256(data) != pack.Id) throw new CorruptDataException($"Pack {pack.Id} does not match its hash; prune aborted before deleting anything. Run 'parallel check --read-data'.");

                foreach (BlobEntry blob in pack.Blobs)
                {
                    if (!owner.TryGetValue((blob.Type, blob.Id), out string? o) || o != pack.Id) continue;
                    _repo.VerifyBlob(blob, data);
                    await _repo.RepackBlobAsync(blob, data.AsSpan((int)blob.Offset, blob.Length).ToArray(), ct);
                }
            }

            await _repo.FlushAsync(ct);

            // 4. Write one consolidated index of everything that stays, then remove the old index files.
            List<PackEntry> finalPacks = keep.Concat(_repo.Index.Packs.Where(p => !before.Contains(p.Id))).ToList();

            HashSet<string> newIndexFiles = new(StringComparer.Ordinal);
            foreach (PackEntry[] batch in finalPacks.Chunk(5000))
            {
                newIndexFiles.Add(await _repo.SaveFileAsync(FileKind.Index, new IndexFile { Packs = batch.ToList() }, ct));
            }

            foreach (string name in await _repo.ListAsync(FileKind.Index, ct))
            {
                if (!newIndexFiles.Contains(name)) await _repo.Backend.DeleteAsync(FileKind.Index, name, ct);
            }

            // 5. Finally delete packs that nothing references any more.
            foreach (string id in delete.Concat(repack.Select(p => p.Id)).Concat(orphans))
            {
                await _repo.Backend.DeleteAsync(FileKind.Pack, id, ct);
            }

            await _repo.ReloadIndexAsync(ct);
            return result;
        }

        private async Task MarkTreeAsync(string treeId, HashSet<(BlobType, string)> used, HashSet<string> visited, string where, CancellationToken ct)
        {
            if (!visited.Add(treeId)) return;
            used.Add((BlobType.Tree, treeId));

            Tree tree;
            try
            {
                tree = await _repo.LoadTreeAsync(treeId, ct);
            }
            catch (Exception ex) when (ex is CorruptDataException or MissingBlobException or BackendFileNotFoundException)
            {
                throw new CorruptDataException($"Cannot read folder listing {treeId[..12]} in {where}: {ex.Message} Prune was aborted and nothing was deleted.", ex);
            }

            foreach (Node node in tree.Nodes)
            {
                if (node.Content != null) foreach (string id in node.Content) used.Add((BlobType.Data, id));
                if (node.Subtree != null) await MarkTreeAsync(node.Subtree, used, visited, where, ct);
            }
        }
    }
}
