// Copyright 2026 Entex Interactive

using System.Security.Cryptography;
using Parallel.Core.Backends;
using Parallel.Core.Chunking;
using Parallel.Core.Crypto;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Model;

namespace Parallel.Tests
{
    public class CryptoTests
    {
        [Fact]
        public void SealOpenRoundTrip()
        {
            MasterKey key = MasterKey.Generate();
            byte[] data = TestVault.Random(10_000, 1);
            Assert.Equal(data, key.Open(key.Seal(data)));
        }

        [Fact]
        public void TamperedDataIsRejected()
        {
            MasterKey key = MasterKey.Generate();
            byte[] sealedData = key.Seal(TestVault.Random(100, 2));
            sealedData[40] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => key.Open(sealedData));
        }

        [Fact]
        public void WrongKeyIsRejected()
        {
            byte[] sealedData = MasterKey.Generate().Seal([1, 2, 3]);
            Assert.ThrowsAny<CryptographicException>(() => MasterKey.Generate().Open(sealedData));
        }

        [Fact]
        public void KeyFileUnlocksOnlyWithItsPassphrase()
        {
            MasterKey key = MasterKey.Generate();
            KeyFile file = KeyFile.Create(key, "secret", KdfParameters.Fast);
            Assert.Equal(key.ToBytes(), file.TryUnlock("secret")!.ToBytes());
            Assert.Null(file.TryUnlock("Secret"));
        }

        [Fact]
        public void BlobIdsDependOnKey()
        {
            byte[] data = [1, 2, 3];
            Assert.NotEqual(MasterKey.Generate().BlobId(data), MasterKey.Generate().BlobId(data));
        }
    }

    public class ChunkerTests
    {
        private static async Task<List<byte[]>> ChunkAsync(FastCdc cdc, byte[] data, int readSize)
        {
            List<byte[]> chunks = new();
            await foreach (byte[] chunk in cdc.ChunkAsync(new TrickleStream(data, readSize))) chunks.Add(chunk);
            return chunks;
        }

        [Fact]
        public async Task ChunksReassembleAndRespectBounds()
        {
            FastCdc cdc = new(TestVault.SmallChunks);
            byte[] data = TestVault.Random(500_000, 3);
            List<byte[]> chunks = await ChunkAsync(cdc, data, 7777);

            Assert.Equal(data, chunks.SelectMany(c => c).ToArray());
            Assert.All(chunks.SkipLast(1), c => Assert.InRange(c.Length, TestVault.SmallChunks.MinSize, TestVault.SmallChunks.MaxSize));
            Assert.True(chunks.Count > 20);
        }

        [Fact]
        public async Task CutPointsDoNotDependOnReadSize()
        {
            FastCdc cdc = new(TestVault.SmallChunks);
            byte[] data = TestVault.Random(300_000, 4);
            List<int> a = (await ChunkAsync(cdc, data, 1)).Select(c => c.Length).ToList();
            List<int> b = (await ChunkAsync(cdc, data, 100_000)).Select(c => c.Length).ToList();
            Assert.Equal(a, b);
        }

        [Fact]
        public async Task InsertingABytesOnlyChangesNearbyChunks()
        {
            FastCdc cdc = new(TestVault.SmallChunks);
            byte[] data = TestVault.Random(400_000, 5);
            byte[] edited = [.. data[..200_000], 42, .. data[200_000..]];

            HashSet<string> before = (await ChunkAsync(cdc, data, 65536)).Select(c => Convert.ToHexString(SHA256.HashData(c))).ToHashSet();
            List<string> after = (await ChunkAsync(cdc, edited, 65536)).Select(c => Convert.ToHexString(SHA256.HashData(c))).ToList();
            Assert.True(after.Count(h => !before.Contains(h)) <= 3, "An insertion should only affect a few chunks.");
        }

        [Fact]
        public async Task EmptyStreamHasNoChunks()
        {
            Assert.Empty(await ChunkAsync(new FastCdc(TestVault.SmallChunks), [], 10));
        }

        /// <summary>Returns at most <c>readSize</c> bytes per read.</summary>
        private sealed class TrickleStream(byte[] data, int readSize) : MemoryStream(data)
        {
            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, readSize));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                base.ReadAsync(buffer[..Math.Min(buffer.Length, readSize)], cancellationToken);
        }
    }

    public class ExcludeTests
    {
        private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\data" : "/data";

        private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

        [Fact]
        public void NamePatternsMatchAnywhere()
        {
            Excludes ex = new(["*.tmp", "node_modules/", "Thumbs.db"]);
            Assert.True(ex.IsExcluded(P("a", "b.tmp"), "b.tmp", false));
            Assert.False(ex.IsExcluded(P("a", "b.tmpx"), "b.tmpx", false));
            Assert.True(ex.IsExcluded(P("x", "node_modules"), "node_modules", true));
            Assert.False(ex.IsExcluded(P("x", "node_modules"), "node_modules", false));
            Assert.True(ex.IsExcluded(P("Thumbs.db"), "Thumbs.db", false));
        }

        [Fact]
        public void WindowsRulesWithSpacesAndAbsolutePaths()
        {
            if (!OperatingSystem.IsWindows()) return; // Windows paths and case-insensitive matching.
            Excludes ex = new(["*.lnk", "desktop.ini", "Unreal Projects/", @"C:\Users\me\Saved Games\Respawn\Apex", @"E:\Dropbox\Videos\Resolve Project Backups"]);
            Assert.True(ex.IsExcluded(@"C:\Users\me\Desktop\Steam.lnk", "Steam.lnk", false));
            Assert.True(ex.IsExcluded(@"C:\Users\me\Music\Desktop.ini", "Desktop.ini", false));
            Assert.True(ex.IsExcluded(@"C:\Users\me\Documents\Unreal Projects", "Unreal Projects", true));
            Assert.False(ex.IsExcluded(@"C:\Users\me\Documents\Unreal Projects", "Unreal Projects", false));
            Assert.True(ex.IsExcluded(@"C:\Users\me\Saved Games\Respawn\Apex", "Apex", true));
            Assert.True(ex.IsExcluded(@"c:\users\me\saved games\respawn\apex", "apex", true));
            Assert.False(ex.IsExcluded(@"C:\Users\me\Saved Games\Respawn\Titanfall", "Titanfall", true));
            Assert.False(ex.IsExcluded(@"C:\Users\me\Saved Games\Respawn\Apex Legends", "Apex Legends", true));
            Assert.True(ex.IsExcluded(@"E:\Dropbox\Videos\Resolve Project Backups", "Resolve Project Backups", true));
            Assert.False(ex.IsExcluded(@"E:\Dropbox\Videos\Resolve", "Resolve", true));
        }

        [Fact]
        public void FullPathPatternsNeedASeparatorBoundary()
        {
            Excludes ex = new([P("cache")]);
            Assert.True(ex.IsExcluded(P("cache"), "cache", true));
            Assert.False(ex.IsExcluded(P("cache2"), "cache2", true));
        }

        [Fact]
        public void DoubleStarSpansFolders()
        {
            Excludes ex = new([P("logs", "**", "*.log")]);
            Assert.True(ex.IsExcluded(P("logs", "a", "b", "x.log"), "x.log", false));
            Assert.True(ex.IsExcluded(P("logs", "x.log"), "x.log", false));
            Assert.False(ex.IsExcluded(P("other", "x.log"), "x.log", false));
        }
    }

    public class RetentionTests
    {
        private static (string, Snapshot) Snap(string id, DateTimeOffset time) => (id, new Snapshot { Time = time, Host = "h", Paths = ["/p"] });

        [Fact]
        public void EmptyPolicyRefusesToForgetEverything()
        {
            Assert.Throws<InvalidOperationException>(() => new RetentionPolicy().Apply([Snap("a", DateTimeOffset.Now)]));
        }

        [Fact]
        public void KeepsNewestPerDayAndLast()
        {
            DateTimeOffset day = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
            List<(string, Snapshot)> snaps =
            [
                Snap("d1-early", day.AddHours(-3)), Snap("d1-late", day),
                Snap("d2", day.AddDays(1)), Snap("d3-a", day.AddDays(2)), Snap("d3-b", day.AddDays(2).AddHours(1)),
            ];

            (List<(string Id, Snapshot)> keep, List<(string Id, Snapshot)> forget) = new RetentionPolicy { Daily = 2 }.Apply(snaps, day.AddDays(3));
            Assert.Equal(["d3-b", "d2"], keep.Select(k => k.Id).ToList());
            Assert.Equal(3, forget.Count);

            (keep, _) = new RetentionPolicy { Last = 1, Daily = 3 }.Apply(snaps, day.AddDays(3));
            Assert.Equal(["d3-b", "d2", "d1-late"], keep.Select(k => k.Id).ToList());
        }

        [Fact]
        public void GroupsAreIndependent()
        {
            DateTimeOffset t = DateTimeOffset.Now;
            List<(string, Snapshot)> snaps =
            [
                ("a1", new Snapshot { Time = t, Host = "a", Paths = ["/x"] }),
                ("a0", new Snapshot { Time = t.AddHours(-1), Host = "a", Paths = ["/x"] }),
                ("b0", new Snapshot { Time = t.AddHours(-5), Host = "b", Paths = ["/x"] }),
            ];

            (List<(string Id, Snapshot)> keep, _) = new RetentionPolicy { Last = 1 }.Apply(snaps);
            Assert.Equal(["a1", "b0"], keep.Select(k => k.Id).OrderBy(x => x).ToList());
        }

        [Fact]
        public void RestorePointsAreAlwaysKept()
        {
            DateTimeOffset t = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
            List<(string, Snapshot)> snaps =
            [
                Snap("new", t),
                ("point", new Snapshot { Time = t.AddYears(-3), Host = "h", Paths = ["/p"], Tags = [SnapshotTags.RestorePoint], Name = "Before update" }),
                Snap("old", t.AddYears(-3).AddHours(1)),
            ];

            (List<(string Id, Snapshot)> keep, List<(string Id, Snapshot)> forget) = new RetentionPolicy { Last = 1 }.Apply(snaps, t);
            Assert.Equal(["new", "point"], keep.Select(k => k.Id).ToList());
            Assert.Equal(["old"], forget.Select(k => k.Id).ToList());
        }

        [Fact]
        public void AddingASourceDoesNotSplitTheHistory()
        {
            DateTimeOffset t = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
            List<(string, Snapshot)> snaps =
            [
                ("after-3", new Snapshot { Time = t, Host = "h", Paths = ["/p", "/q"] }),
                ("after-2", new Snapshot { Time = t.AddMinutes(-10), Host = "h", Paths = ["/p", "/q"] }),
                ("before-2", new Snapshot { Time = t.AddMinutes(-20), Host = "h", Paths = ["/p"] }),
                ("before-1", new Snapshot { Time = t.AddMinutes(-30), Host = "h", Paths = ["/p"] }),
            ];

            // One hourly bucket for the whole machine; the newest snapshot of the old source set is still kept as its last copy.
            (List<(string Id, Snapshot)> keep, _) = new RetentionPolicy { Hourly = 1 }.Apply(snaps, t);
            Assert.Equal(["after-3", "before-2"], keep.Select(k => k.Id).ToList());
        }

        [Fact]
        public void FileHistoryDefaults()
        {
            RetentionPolicy policy = new RetentionConfig().ToPolicy();
            DateTimeOffset now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
            List<(string, Snapshot)> snaps = new();
            // A version every 10 minutes for the last two days, then one per day for three years.
            for (int m = 0; m < 2 * 24 * 60; m += 10) snaps.Add(Snap($"m{m}", now.AddMinutes(-m)));
            for (int d = 2; d < 3 * 365; d++) snaps.Add(Snap($"d{d}", now.AddDays(-d)));

            (List<(string Id, Snapshot Snapshot)> keep, _) = policy.Apply(snaps, now);
            HashSet<string> kept = keep.Select(k => k.Id).ToHashSet();

            for (int m = 0; m < 24 * 60; m += 10) Assert.Contains($"m{m}", kept); // Everything from the last day.
            Assert.DoesNotContain("m1460", kept); // Day 2: only the newest per hour (m1450 in that hour).
            Assert.Contains("d20", kept); // Daily for 30 days.
            Assert.Contains(keep, k => k.Snapshot.Time < now.AddYears(-2)); // Monthly forever.
            Assert.True(keep.Count < 24 * 6 + 168 + 30 + 52 + 40, $"{keep.Count} kept");
        }

        [Fact]
        public void UnlimitedMeansEveryPeriod()
        {
            DateTimeOffset t = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
            List<(string, Snapshot)> snaps = Enumerable.Range(0, 30).Select(i => Snap($"m{i}", t.AddMonths(-i))).ToList();
            Assert.Equal(30, new RetentionPolicy { Monthly = RetentionPolicy.Unlimited }.Apply(snaps, t).Keep.Count);
            Assert.False(new RetentionPolicy { Monthly = RetentionPolicy.Unlimited }.IsEmpty);
        }

        [Fact]
        public void OldDefaultsAreMigrated()
        {
            AppConfig config = new() { Version = 2 };
            config.Vaults.Add(new VaultConfig { Name = "old", Retention = new RetentionConfig { Last = 0, Hourly = 0, Daily = 7, Weekly = 5, Monthly = 12, Yearly = 3, WithinDays = 0 } });
            config.Vaults.Add(new VaultConfig { Name = "custom", Retention = new RetentionConfig { Last = 0, Hourly = 0, Daily = 14, Weekly = 0, Monthly = 0, Yearly = 0, WithinDays = 0 } });

            AppConfig.Migrate(config);

            Assert.Equal(AppConfig.CurrentVersion, config.Version);
            Assert.Equal(168, config.Vaults[0].Retention.Hourly);
            Assert.Equal(14, config.Vaults[1].Retention.Daily);
            Assert.Equal(0, config.Vaults[1].Retention.Hourly);
        }
    }

    public class LocalBackendTests
    {
        [Fact]
        public async Task PutGetRangeListDelete()
        {
            string root = Path.Combine(Path.GetTempPath(), "parallel-tests", Guid.NewGuid().ToString("N"));
            try
            {
                LocalBackend backend = new(root);
                byte[] data = TestVault.Random(1000, 9);
                string name = Convert.ToHexStringLower(SHA256.HashData(data));

                await backend.PutAsync(FileKind.Pack, name, data);
                await backend.PutAsync(FileKind.Pack, name, data); // Idempotent.

                Assert.Equal(data, await backend.GetAsync(FileKind.Pack, name));
                Assert.Equal(data[100..150], await backend.GetAsync(FileKind.Pack, name, 100, 50));
                Assert.Equal(1000, await backend.StatAsync(FileKind.Pack, name));

                List<BackendEntry> listed = new();
                await foreach (BackendEntry e in backend.ListAsync(FileKind.Pack)) listed.Add(e);
                Assert.Equal([new BackendEntry(name, 1000)], listed);
                Assert.Empty(Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.AllDirectories));

                await Assert.ThrowsAsync<BackendFileNotFoundException>(() => backend.GetAsync(FileKind.Index, name));
                await backend.DeleteAsync(FileKind.Pack, name);
                Assert.Null(await backend.StatAsync(FileKind.Pack, name));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void RejectsNamesThatEscapeTheVault()
        {
            Assert.Throws<ArgumentException>(() => BackendLayout.RelativePath(FileKind.Index, "../../etc"));
        }
    }
}
