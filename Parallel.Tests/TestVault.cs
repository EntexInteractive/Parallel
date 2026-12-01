// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Chunking;
using Parallel.Core.Crypto;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    /// <summary>
    /// A temporary vault plus a temporary source folder. Uses small chunks and packs so tests exercise many of each.
    /// </summary>
    public sealed class TestVault : IAsyncDisposable
    {
        public const string Passphrase = "correct horse battery staple";

        public static readonly ChunkerParameters SmallChunks = new(12345, 1024, 4096, 16384);

        public static readonly RepositoryOptions SmallPacks = new() { PackSize = 64 * 1024, UploadConcurrency = 2, PacksPerIndex = 4 };

        public IBackend Backend { get; }
        public Repository Repo { get; private set; } = null!;
        public string Root { get; }
        public string Source { get; }

        private TestVault(IBackend backend)
        {
            Backend = backend;
            Root = Path.Combine(Path.GetTempPath(), "parallel-tests", Guid.NewGuid().ToString("N"));
            Source = Path.Combine(Root, "source");
            Directory.CreateDirectory(Source);
        }

        public static async Task<TestVault> CreateAsync(IBackend? backend = null)
        {
            TestVault vault = new(backend ?? new MemoryBackend());
            vault.Repo = await Repository.InitAsync(vault.Backend, Passphrase, KdfParameters.Fast, SmallPacks, SmallChunks);
            return vault;
        }

        /// <summary>Opens a second, independent handle on the same vault (like another process or machine).</summary>
        public Task<Repository> OpenAsync(IBackend? backend = null) => Repository.OpenAsync(backend ?? Backend, Passphrase, SmallPacks);

        public string Path_(string relative) => Path.Combine(Source, relative.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string relative, byte[] data)
        {
            string path = Path_(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            File.WriteAllBytes(path, data);
        }

        public void Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

        public static byte[] Random(int length, int seed)
        {
            byte[] data = new byte[length];
            new Random(seed).NextBytes(data);
            return data;
        }

        public async Task<BackupResult> BackupAsync(Repository? repo = null, string? host = null, bool rehash = false, IReadOnlyList<string>? excludes = null, bool always = true)
        {
            BackupOptions options = new() { Sources = [Source], Host = host ?? "test-host", Rehash = rehash, Excludes = excludes ?? [], Parallelism = 4, AlwaysSnapshot = always };
            return await new BackupEngine(repo ?? Repo, options).RunAsync();
        }

        public async Task<RestoreResult> RestoreAsync(string snapshotId, string? target, OverwriteMode overwrite = OverwriteMode.IfChanged, Repository? repo = null, IReadOnlyList<string>? include = null)
        {
            Repository r = repo ?? Repo;
            (string Id, Snapshot Snapshot)? found = await r.FindSnapshotAsync(snapshotId);
            Assert.NotNull(found);
            RestoreOptions options = new() { Target = target, Overwrite = overwrite, Include = include ?? [] };
            return await new RestoreEngine(r, options).RunAsync(found.Value.Snapshot);
        }

        public string NewTarget() => Path.Combine(Root, "restore-" + Guid.NewGuid().ToString("N")[..8]);

        /// <summary>Where a restore to <paramref name="target"/> places the source folder.</summary>
        public string RestoredSource(string target)
        {
            return Path.Combine([target, .. PathMap.ToComponents(Source).Select(PathMap.Sanitize)]);
        }

        /// <summary>Relative path → content (null for folders) for everything below <paramref name="dir"/>.</summary>
        public static SortedDictionary<string, byte[]?> Capture(string dir)
        {
            SortedDictionary<string, byte[]?> result = new(StringComparer.Ordinal);
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(dir, entry).Replace('\\', '/');
                result[relative] = Directory.Exists(entry) ? null : File.ReadAllBytes(entry);
            }

            return result;
        }

        public static void AssertSameTree(SortedDictionary<string, byte[]?> expected, SortedDictionary<string, byte[]?> actual)
        {
            Assert.Equal(expected.Keys.ToList(), actual.Keys.ToList());
            foreach ((string key, byte[]? value) in expected)
            {
                if (value == null) Assert.Null(actual[key]);
                else Assert.True(value.AsSpan().SequenceEqual(actual[key]), $"Content differs: {key}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Repo.DisposeAsync();
            try
            {
                foreach (string file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
