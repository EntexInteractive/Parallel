// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using Parallel.Core.Model;

namespace Parallel.Core.Repository
{
    public readonly record struct BlobLocation(string PackId, BlobType Type, long Offset, int Length, int RawLength);

    /// <summary>
    /// In-memory view of all index files: which pack holds each blob.
    /// </summary>
    public sealed class MasterIndex
    {
        private readonly ConcurrentDictionary<(BlobType, string), BlobLocation> _blobs = new();
        private readonly ConcurrentDictionary<string, PackEntry> _packs = new();

        public int BlobCount => _blobs.Count;

        public IEnumerable<PackEntry> Packs => _packs.Values;

        public void Add(PackEntry pack)
        {
            _packs[pack.Id] = pack;
            foreach (BlobEntry blob in pack.Blobs)
            {
                _blobs.TryAdd((blob.Type, blob.Id), new BlobLocation(pack.Id, blob.Type, blob.Offset, blob.Length, blob.RawLength));
            }
        }

        public bool Has(BlobType type, string id) => _blobs.ContainsKey((type, id));

        public bool TryGet(BlobType type, string id, out BlobLocation location) => _blobs.TryGetValue((type, id), out location);

        public bool HasPack(string packId) => _packs.ContainsKey(packId);

        public PackEntry? GetPack(string packId) => _packs.TryGetValue(packId, out PackEntry? pack) ? pack : null;
    }
}
