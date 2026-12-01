// Copyright 2026 Entex Interactive

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Parallel.Core.Backends;
using Parallel.Core.Chunking;
using Parallel.Core.Crypto;
using Parallel.Core.Model;

namespace Parallel.Core.Repository
{
    public sealed class RepositoryOptions
    {
        /// <summary>Target size of a pack file.</summary>
        public int PackSize { get; init; } = 32 * 1024 * 1024;

        /// <summary>Maximum number of pack uploads in flight.</summary>
        public int UploadConcurrency { get; init; } = 4;

        /// <summary>Write an index file after this many new packs, so an interrupted backup keeps its dedupe progress.</summary>
        public int PacksPerIndex { get; init; } = 32;

        /// <summary>Local cache folder for index, snapshot and tree data. Null disables caching.</summary>
        public string? CacheDirectory { get; init; }
    }

    /// <summary>
    /// An opened, unlocked vault.
    /// </summary>
    public sealed class Repository : IAsyncDisposable
    {
        private readonly MasterKey _key;
        private readonly RepositoryOptions _options;
        private readonly string? _cache;
        private readonly Packer _dataPacker;
        private readonly Packer _treePacker;
        private readonly ConcurrentDictionary<(BlobType, string), byte> _pending = new();
        private readonly List<PackEntry> _unindexedPacks = new();
        private readonly object _indexLock = new();
        private readonly SemaphoreSlim _uploadSlots;
        private readonly List<Task> _uploads = new();
        private Exception? _uploadError;
        private readonly ConcurrentDictionary<string, Snapshot> _snapshotCatalog = new(StringComparer.Ordinal);
        private readonly TreeCache _treeCache = new(64L * 1024 * 1024);
        private HashSet<string> _indexNames = new(StringComparer.Ordinal);

        public IBackend Backend { get; }
        public RepoConfig Config { get; }
        public MasterIndex Index { get; private set; } = new();
        public FastCdc Chunker { get; }

        /// <summary>Total encrypted bytes written to new packs by this instance.</summary>
        public long BytesWritten => Interlocked.Read(ref _bytesWritten);

        private long _bytesWritten;

        private Repository(IBackend backend, RepoConfig config, MasterKey key, RepositoryOptions options)
        {
            Backend = backend;
            Config = config;
            _key = key;
            _options = options;
            Chunker = new FastCdc(config.Chunker);
            _uploadSlots = new SemaphoreSlim(Math.Max(1, options.UploadConcurrency));
            _dataPacker = new Packer(this, BlobType.Data);
            _treePacker = new Packer(this, BlobType.Tree);

            if (!string.IsNullOrEmpty(options.CacheDirectory))
            {
                _cache = Path.Combine(options.CacheDirectory, config.Id);
                Directory.CreateDirectory(_cache);
            }
        }

        #region Init / open

        /// <summary>Returns true if the backend already contains a vault.</summary>
        public static async Task<bool> ExistsAsync(IBackend backend, CancellationToken ct = default)
        {
            return await backend.StatAsync(FileKind.Config, "config", ct) != null;
        }

        /// <summary>
        /// Creates a new, empty vault protected by <paramref name="passphrase"/>.
        /// With no passphrase (null or empty), anyone with access to the storage can open the vault.
        /// </summary>
        public static async Task<Repository> InitAsync(IBackend backend, string? passphrase, KdfParameters? kdf = null, RepositoryOptions? options = null, ChunkerParameters? chunker = null, CancellationToken ct = default)
        {
            if (await ExistsAsync(backend, ct)) throw new InvalidOperationException($"A vault already exists at {backend.Location}.");

            RepoConfig config = new()
            {
                Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                Created = DateTimeOffset.UtcNow,
                Chunker = chunker ?? ChunkerParameters.CreateDefault(BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8))),
            };

            MasterKey key = MasterKey.Generate();
            byte[] keyFile = Json.Serialize(string.IsNullOrEmpty(passphrase) ? KeyFile.Unprotected(key) : KeyFile.Create(key, passphrase, kdf ?? KdfParameters.Default));

            // Key first: a config without a key would be a vault nobody can open.
            await backend.PutAsync(FileKind.Key, Codec.Sha256(keyFile), keyFile, ct);
            await backend.PutAsync(FileKind.Config, "config", Json.Serialize(config), ct);

            Log.Information("Created vault {Id} at {Location}", config.Id, backend.Location);
            return new Repository(backend, config, key, options ?? new RepositoryOptions());
        }

        /// <summary>
        /// Opens an existing vault and loads its index.
        /// A vault without a passphrase opens with any <paramref name="passphrase"/>, including null.
        /// </summary>
        /// <exception cref="PassphraseRequiredException">The vault needs a passphrase and none was given.</exception>
        /// <exception cref="WrongPassphraseException">The passphrase does not unlock the vault.</exception>
        public static async Task<Repository> OpenAsync(IBackend backend, string? passphrase, RepositoryOptions? options = null, CancellationToken ct = default)
        {
            byte[] configBytes;
            try
            {
                configBytes = await backend.GetAsync(FileKind.Config, "config", ct: ct);
            }
            catch (BackendFileNotFoundException)
            {
                throw new VaultNotFoundException(backend.Location);
            }

            RepoConfig config;
            try
            {
                config = Json.Deserialize<RepoConfig>(configBytes);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new CorruptDataException($"The vault config at {backend.Location} is not valid JSON.", ex);
            }

            if (config.Version != RepoConfig.CurrentVersion)
                throw new NotSupportedException($"Vault format version {config.Version} is not supported by this version of Parallel (expected {RepoConfig.CurrentVersion}).");
            ChunkerParameters c = config.Chunker;
            if (string.IsNullOrEmpty(config.Id) || c.MinSize < 64 || c.MinSize >= c.AverageSize || c.AverageSize >= c.MaxSize)
                throw new CorruptDataException($"The vault config at {backend.Location} is incomplete or damaged.");

            List<(string Name, KeyFile File)> keys = await ReadKeysAsync(backend, ct);
            MasterKey? key = keys.Where(k => !k.File.IsProtected).Select(k => k.File.TryUnlock(string.Empty)).FirstOrDefault(k => k != null);
            if (key == null)
            {
                if (string.IsNullOrEmpty(passphrase)) throw new PassphraseRequiredException();
                foreach ((_, KeyFile file) in keys.Where(k => k.File.IsProtected))
                {
                    key = file.TryUnlock(passphrase);
                    if (key != null) break;
                }
            }

            if (key == null) throw new WrongPassphraseException();

            Repository repo = new(backend, config, key, options ?? new RepositoryOptions());
            await repo.ReloadIndexAsync(ct);
            return repo;
        }

        private static async Task<List<(string Name, KeyFile File)>> ReadKeysAsync(IBackend backend, CancellationToken ct)
        {
            List<(string, KeyFile)> keys = new();
            await foreach (BackendEntry entry in backend.ListAsync(FileKind.Key, ct))
            {
                byte[] bytes = await backend.GetAsync(FileKind.Key, entry.Name, ct: ct);
                if (Codec.Sha256(bytes) != entry.Name)
                {
                    Log.Warning("Key file {Name} is corrupt, skipping.", entry.Name);
                    continue;
                }

                keys.Add((entry.Name, Json.Deserialize<KeyFile>(bytes)));
            }

            return keys;
        }

        /// <summary>True if opening the vault needs a passphrase (it has no passphrase-free key file).</summary>
        public async Task<bool> RequiresPassphraseAsync(CancellationToken ct = default)
        {
            return (await ReadKeysAsync(Backend, ct)).All(k => k.File.IsProtected);
        }

        /// <summary>
        /// Adds another key file: for a new passphrase, or (null) one that needs no passphrase.
        /// Existing passphrases keep working until their key files are removed.
        /// </summary>
        public async Task<string> AddKeyAsync(string? passphrase, KdfParameters? kdf = null, CancellationToken ct = default)
        {
            KeyFile file = string.IsNullOrEmpty(passphrase) ? KeyFile.Unprotected(_key) : KeyFile.Create(_key, passphrase, kdf ?? KdfParameters.Default);
            byte[] keyFile = Json.Serialize(file);
            string name = Codec.Sha256(keyFile);
            await Backend.PutAsync(FileKind.Key, name, keyFile, ct);
            return name;
        }

        /// <summary>
        /// Makes the vault require a passphrase by deleting its passphrase-free key files.
        /// Refuses unless a stored key file opens with <paramref name="passphrase"/>, so the vault is never left without a usable key.
        /// </summary>
        /// <returns>The number of key files removed.</returns>
        public async Task<int> RemoveUnprotectedKeysAsync(string passphrase, CancellationToken ct = default)
        {
            List<(string Name, KeyFile File)> keys = await ReadKeysAsync(Backend, ct);
            byte[] expected = _key.ToBytes();
            bool verified = keys.Any(k => k.File.IsProtected && k.File.TryUnlock(passphrase) is MasterKey m && m.ToBytes().AsSpan().SequenceEqual(expected));
            if (!verified) throw new InvalidOperationException("No stored key opens with this passphrase; not removing the passphrase-free key.");

            int removed = 0;
            foreach ((string name, _) in keys.Where(k => !k.File.IsProtected))
            {
                await Backend.DeleteAsync(FileKind.Key, name, ct);
                removed++;
            }

            return removed;
        }

        #endregion

        #region Encrypted files (index, snapshots, locks)

        /// <summary>Encrypts and stores an object. Returns its name (SHA-256 of the stored bytes).</summary>
        public async Task<string> SaveFileAsync<T>(FileKind kind, T value, CancellationToken ct = default)
        {
            byte[] stored = _key.Seal(Codec.Encode(Json.Serialize(value)));
            string name = Codec.Sha256(stored);
            await Backend.PutAsync(kind, name, stored, ct);
            if (kind is FileKind.Index or FileKind.Snapshot) WriteCache(kind.ToString(), name, stored);
            if (kind == FileKind.Index) lock (_indexLock) _indexNames.Add(name);
            return name;
        }

        /// <summary>Loads, verifies and decrypts an object.</summary>
        public async Task<T> LoadFileAsync<T>(FileKind kind, string name, CancellationToken ct = default)
        {
            bool cacheable = kind is FileKind.Index or FileKind.Snapshot;
            byte[]? stored = cacheable ? ReadCache(kind.ToString(), name) : null;
            if (stored == null || Codec.Sha256(stored) != name)
            {
                stored = await Backend.GetAsync(kind, name, ct: ct);
                if (Codec.Sha256(stored) != name) throw new CorruptDataException($"{kind} file {name} does not match its hash.");
                if (cacheable) WriteCache(kind.ToString(), name, stored);
            }

            try
            {
                return Json.Deserialize<T>(Codec.Decode(_key.Open(stored)));
            }
            catch (CryptographicException ex)
            {
                throw new CorruptDataException($"{kind} file {name} failed authentication.", ex);
            }
        }

        public async Task<List<string>> ListAsync(FileKind kind, CancellationToken ct = default)
        {
            List<string> names = new();
            await foreach (BackendEntry entry in Backend.ListAsync(kind, ct)) names.Add(entry.Name);
            return names;
        }

        /// <summary>Re-reads every index file from the vault.</summary>
        public async Task ReloadIndexAsync(CancellationToken ct = default)
        {
            MasterIndex index = new();
            List<string> names = await ListAsync(FileKind.Index, ct);
            await System.Threading.Tasks.Parallel.ForEachAsync(names, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (name, token) =>
            {
                IndexFile file = await LoadFileAsync<IndexFile>(FileKind.Index, name, token);
                foreach (PackEntry pack in file.Packs) index.Add(pack);
            });

            Index = index;
            _indexNames = names.ToHashSet(StringComparer.Ordinal);
            PruneCache(FileKind.Index.ToString(), names);
        }

        /// <summary>
        /// Re-reads the index if other processes or machines added or removed index files since it was read (a backup or a prune).
        /// A long-lived handle must call this before relying on <see cref="Index"/> to decide which data is already stored.
        /// </summary>
        /// <returns>True if the index was reloaded.</returns>
        public async Task<bool> ReloadIndexIfChangedAsync(CancellationToken ct = default)
        {
            List<string> names = await ListAsync(FileKind.Index, ct);
            lock (_indexLock)
            {
                // Index files this handle wrote itself are already in memory.
                if (names.Count == _indexNames.Count && names.All(_indexNames.Contains)) return false;
            }

            await ReloadIndexAsync(ct);
            return true;
        }

        #endregion

        #region Snapshots

        public async Task<string> SaveSnapshotAsync(Snapshot snapshot, CancellationToken ct = default)
        {
            return await SaveFileAsync(FileKind.Snapshot, snapshot, ct);
        }

        /// <summary>Loads all snapshots, oldest first.</summary>
        public async Task<List<(string Id, Snapshot Snapshot)>> LoadSnapshotsAsync(CancellationToken ct = default)
        {
            // Snapshot files never change once written, so each is decrypted once per open vault; only the listing is re-read.
            List<string> names = await ListAsync(FileKind.Snapshot, ct);
            HashSet<string> live = names.ToHashSet(StringComparer.Ordinal);
            foreach (string gone in _snapshotCatalog.Keys.Where(k => !live.Contains(k)).ToList()) _snapshotCatalog.TryRemove(gone, out _);

            List<string> missing = names.Where(n => !_snapshotCatalog.ContainsKey(n)).ToList();
            await System.Threading.Tasks.Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (name, token) =>
            {
                _snapshotCatalog[name] = await LoadFileAsync<Snapshot>(FileKind.Snapshot, name, token);
            });

            PruneCache(FileKind.Snapshot.ToString(), names);
            return names.Select(n => (Id: n, Snapshot: _snapshotCatalog[n])).OrderBy(s => s.Snapshot.Time).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        }

        /// <summary>Finds a snapshot by full ID or unique prefix.</summary>
        public async Task<(string Id, Snapshot Snapshot)?> FindSnapshotAsync(string idOrPrefix, CancellationToken ct = default)
        {
            List<(string Id, Snapshot Snapshot)> all = await LoadSnapshotsAsync(ct);
            if (idOrPrefix.Equals("latest", StringComparison.OrdinalIgnoreCase)) return all.Count == 0 ? null : all[^1];

            List<(string Id, Snapshot Snapshot)> matches = all.Where(s => s.Id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1) throw new ArgumentException($"Snapshot ID prefix '{idOrPrefix}' is ambiguous.");
            return matches.Count == 1 ? matches[0] : null;
        }

        #endregion

        #region Blobs

        /// <summary>Computes the blob ID that <paramref name="plaintext"/> would have in this vault.</summary>
        public string ComputeBlobId(ReadOnlySpan<byte> plaintext) => _key.BlobId(plaintext);

        /// <summary>
        /// Stores a blob unless an identical one already exists.
        /// </summary>
        /// <returns>The blob ID and whether new data was added.</returns>
        public async Task<(string Id, bool Added)> SaveBlobAsync(BlobType type, ReadOnlyMemory<byte> plaintext, CancellationToken ct = default)
        {
            ThrowIfUploadFailed();
            string id = _key.BlobId(plaintext.Span);
            if (Index.Has(type, id) || !_pending.TryAdd((type, id), 0)) return (id, false);

            byte[] sealedBlob = _key.Seal(Codec.Encode(plaintext.Span));
            Packer packer = type == BlobType.Data ? _dataPacker : _treePacker;
            await packer.AddAsync(id, sealedBlob, plaintext.Length, ct);
            return (id, true);
        }

        /// <summary>
        /// Copies an already verified, encrypted blob into a new pack (used when repacking). Bypasses dedupe on purpose.
        /// </summary>
        internal async Task RepackBlobAsync(BlobEntry blob, byte[] sealedBlob, CancellationToken ct = default)
        {
            ThrowIfUploadFailed();
            Packer packer = blob.Type == BlobType.Data ? _dataPacker : _treePacker;
            await packer.AddAsync(blob.Id, sealedBlob, blob.RawLength, ct);
        }

        /// <summary>Loads a blob and verifies that its content matches its ID.</summary>
        public async Task<byte[]> LoadBlobAsync(BlobType type, string id, CancellationToken ct = default)
        {
            byte[]? cached = type == BlobType.Tree ? ReadCache("Tree", id) : null;
            if (cached != null)
            {
                try
                {
                    return OpenBlob(type, id, cached);
                }
                catch (CorruptDataException)
                {
                    DeleteCache("Tree", id);
                }
            }

            if (!Index.TryGet(type, id, out BlobLocation location)) throw new MissingBlobException(id);
            byte[] sealedBlob;
            try
            {
                sealedBlob = await Backend.GetAsync(FileKind.Pack, location.PackId, location.Offset, location.Length, ct);
            }
            catch (BackendFileNotFoundException ex)
            {
                throw new CorruptDataException($"Pack {location.PackId[..12]} holding {type} blob {id[..12]} is missing from the vault.", ex);
            }

            byte[] plaintext = OpenBlob(type, id, sealedBlob);
            if (type == BlobType.Tree) WriteCache("Tree", id, sealedBlob);
            return plaintext;
        }

        private byte[] OpenBlob(BlobType type, string id, byte[] sealedBlob)
        {
            byte[] plaintext;
            try
            {
                plaintext = Codec.Decode(_key.Open(sealedBlob));
            }
            catch (CryptographicException ex)
            {
                throw new CorruptDataException($"{type} blob {id} failed authentication.", ex);
            }

            if (_key.BlobId(plaintext) != id) throw new CorruptDataException($"{type} blob {id} content does not match its ID.");
            return plaintext;
        }

        public async Task<string> SaveTreeAsync(Tree tree, CancellationToken ct = default)
        {
            tree.Nodes.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return (await SaveBlobAsync(BlobType.Tree, Json.Serialize(tree), ct)).Id;
        }

        /// <summary>Loads a tree. Each call returns a new object, so callers may change it; the verified bytes are cached in memory.</summary>
        public async Task<Tree> LoadTreeAsync(string id, CancellationToken ct = default)
        {
            if (!_treeCache.TryGet(id, out byte[]? plaintext))
            {
                plaintext = await LoadBlobAsync(BlobType.Tree, id, ct);
                _treeCache.Add(id, plaintext);
            }

            return Json.Deserialize<Tree>(plaintext);
        }

        /// <summary>
        /// Uploads all pending packs and writes the index for them. Must be called before saving a snapshot that references new blobs.
        /// </summary>
        public async Task FlushAsync(CancellationToken ct = default)
        {
            await _dataPacker.FinishAsync(ct);
            await _treePacker.FinishAsync(ct);

            Task[] uploads;
            lock (_uploads) uploads = _uploads.ToArray();
            await Task.WhenAll(uploads);
            ThrowIfUploadFailed();

            await WriteIndexAsync(force: true, ct);
        }

        private void ThrowIfUploadFailed()
        {
            Exception? error = Volatile.Read(ref _uploadError);
            if (error != null) throw new VaultWriteException(error);
        }

        private async Task WriteIndexAsync(bool force, CancellationToken ct)
        {
            List<PackEntry> packs;
            lock (_indexLock)
            {
                if (_unindexedPacks.Count == 0 || (!force && _unindexedPacks.Count < _options.PacksPerIndex)) return;
                packs = _unindexedPacks.ToList();
                _unindexedPacks.Clear();
            }

            try
            {
                await SaveFileAsync(FileKind.Index, new IndexFile { Packs = packs }, ct);
            }
            catch
            {
                lock (_indexLock) _unindexedPacks.AddRange(packs);
                throw;
            }
        }

        /// <summary>
        /// Builds a pack from sealed blobs and uploads it. Layout: blobs | sealed header | header length (uint32 LE).
        /// </summary>
        internal async Task<PackEntry> WritePackAsync(byte[] body, List<BlobEntry> blobs, CancellationToken ct)
        {
            byte[] header = _key.Seal(Codec.Encode(Json.Serialize(new PackHeader { Blobs = blobs })));
            byte[] pack = new byte[body.Length + header.Length + 4];
            body.CopyTo(pack, 0);
            header.CopyTo(pack, body.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(pack.AsSpan(pack.Length - 4), (uint)header.Length);

            string id = Codec.Sha256(pack);
            await Backend.PutAsync(FileKind.Pack, id, pack, ct);
            Interlocked.Add(ref _bytesWritten, pack.Length);
            return new PackEntry { Id = id, Size = pack.Length, Blobs = blobs };
        }

        /// <summary>Reads the header of a pack (used by check and index repair).</summary>
        public async Task<PackHeader> ReadPackHeaderAsync(byte[] pack)
        {
            if (pack.Length < 4 + MasterKey.Overhead) throw new CorruptDataException("Pack is too small.");
            int headerLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(pack.AsSpan(pack.Length - 4));
            if (headerLength <= 0 || headerLength > pack.Length - 4) throw new CorruptDataException("Pack header length is invalid.");
            try
            {
                byte[] plaintext = Codec.Decode(_key.Open(pack.AsSpan(pack.Length - 4 - headerLength, headerLength)));
                return await Task.FromResult(Json.Deserialize<PackHeader>(plaintext));
            }
            catch (CryptographicException ex)
            {
                throw new CorruptDataException("Pack header failed authentication.", ex);
            }
        }

        /// <summary>Verifies every blob inside a downloaded pack.</summary>
        public void VerifyBlob(BlobEntry blob, ReadOnlySpan<byte> pack)
        {
            if (blob.Offset < 0 || blob.Offset + blob.Length > pack.Length) throw new CorruptDataException($"Blob {blob.Id} lies outside its pack.");
            byte[] plaintext = OpenBlob(blob.Type, blob.Id, pack.Slice((int)blob.Offset, blob.Length).ToArray());
            if (plaintext.Length != blob.RawLength) throw new CorruptDataException($"Blob {blob.Id} has the wrong length.");
        }

        private sealed class Packer
        {
            private readonly Repository _repo;
            private readonly BlobType _type;
            private readonly SemaphoreSlim _gate = new(1, 1);
            private MemoryStream _body = new();
            private List<BlobEntry> _blobs = new();
            private List<string> _ids = new();

            public Packer(Repository repo, BlobType type)
            {
                _repo = repo;
                _type = type;
            }

            public async Task AddAsync(string id, byte[] sealedBlob, int rawLength, CancellationToken ct)
            {
                await _gate.WaitAsync(ct);
                try
                {
                    _blobs.Add(new BlobEntry { Id = id, Type = _type, Offset = _body.Length, Length = sealedBlob.Length, RawLength = rawLength });
                    _ids.Add(id);
                    _body.Write(sealedBlob);
                    if (_body.Length >= _repo._options.PackSize) await StartUploadAsync(ct);
                }
                finally
                {
                    _gate.Release();
                }
            }

            public async Task FinishAsync(CancellationToken ct)
            {
                await _gate.WaitAsync(ct);
                try
                {
                    if (_blobs.Count > 0) await StartUploadAsync(ct);
                }
                finally
                {
                    _gate.Release();
                }
            }

            private async Task StartUploadAsync(CancellationToken ct)
            {
                byte[] body = _body.ToArray();
                List<BlobEntry> blobs = _blobs;
                List<string> ids = _ids;
                _body = new MemoryStream();
                _blobs = new List<BlobEntry>();
                _ids = new List<string>();

                // Back-pressure: wait for a free upload slot before accepting more data.
                await _repo._uploadSlots.WaitAsync(ct);
                Task upload = Task.Run(async () =>
                {
                    try
                    {
                        PackEntry pack = await _repo.WritePackAsync(body, blobs, ct);
                        _repo.Index.Add(pack);
                        lock (_repo._indexLock) _repo._unindexedPacks.Add(pack);
                        foreach (string id in ids) _repo._pending.TryRemove((_type, id), out _);
                        await _repo.WriteIndexAsync(force: false, ct);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref _repo._uploadError, ex, null);
                        Log.Error(ex, "Pack upload failed");
                    }
                    finally
                    {
                        _repo._uploadSlots.Release();
                    }
                }, CancellationToken.None);

                lock (_repo._uploads)
                {
                    _repo._uploads.RemoveAll(t => t.IsCompleted);
                    _repo._uploads.Add(upload);
                }
            }
        }

        #endregion

        #region Locks

        /// <summary>
        /// Takes a lock on the vault. Shared locks (backup, restore, check) may coexist; an exclusive lock (prune, forget) may not coexist with any other lock.
        /// </summary>
        public Task<VaultLock> LockAsync(bool exclusive, CancellationToken ct = default) => VaultLock.AcquireAsync(this, exclusive, ct);

        #endregion

        #region Cache

        private string? CachePath(string kind, string name) => _cache == null ? null : Path.Combine(_cache, kind, name);

        private byte[]? ReadCache(string kind, string name)
        {
            string? path = CachePath(kind, name);
            if (path == null || !File.Exists(path)) return null;
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (IOException)
            {
                return null;
            }
        }

        private void WriteCache(string kind, string name, byte[] data)
        {
            string? path = CachePath(kind, name);
            if (path == null || File.Exists(path)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = $"{path}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(temp, data);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "Cache write failed for {Path}", path);
            }
        }

        private void DeleteCache(string kind, string name)
        {
            string? path = CachePath(kind, name);
            if (path != null && File.Exists(path)) File.Delete(path);
        }

        /// <summary>Removes cached files that no longer exist in the vault.</summary>
        private void PruneCache(string kind, IReadOnlyCollection<string> live)
        {
            if (_cache == null) return;
            string folder = Path.Combine(_cache, kind);
            if (!Directory.Exists(folder)) return;
            HashSet<string> keep = live.ToHashSet(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                if (!keep.Contains(Path.GetFileName(file)))
                {
                    try { File.Delete(file); } catch (IOException) { }
                }
            }
        }

        #endregion

        public async ValueTask DisposeAsync()
        {
            Task[] uploads;
            lock (_uploads) uploads = _uploads.ToArray();
            try { await Task.WhenAll(uploads); } catch { /* reported via _uploadError */ }
        }
    }
}
