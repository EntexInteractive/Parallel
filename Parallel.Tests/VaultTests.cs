// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    public class BackupRestoreTests
    {
        private sealed class RecordingProgress : IEngineProgress
        {
            public (long Items, long Bytes) LastExpect;
            public void Expect(long items, long bytes) => LastExpect = (items, bytes);
            public void Item(string path, ItemStatus status, long bytes) { }
            public void Error(string path, string message) { }
            public void Message(string message) { }
        }

        [Fact]
        public async Task ProgressTotalComesFromTheSourcesNotTheLastSnapshot()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "12345");
            v.Write("sub/b.bin", TestVault.Random(10_000, 1));
            v.Write("skip/c.tmp", "excluded");
            await v.BackupAsync();

            v.Write("sub/new-video.bin", TestVault.Random(200_000, 2)); // Added since the last snapshot.
            RecordingProgress progress = new();
            BackupOptions options = new() { Sources = [v.Source], Host = "test-host", Excludes = ["*.tmp"], Progress = progress, AlwaysSnapshot = true };
            await new BackupEngine(v.Repo, options).RunAsync();

            Assert.Equal((3L, 5L + 10_000 + 200_000), progress.LastExpect);
        }

        [Fact]
        public async Task EverySnapshotRestoresExactly()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "version 1");
            v.Write("docs/big.bin", TestVault.Random(300_000, 1));
            v.Write("docs/empty.txt", []);
            v.Write("revert.txt", "A");
            v.Write("gone.txt", "will be deleted");
            Directory.CreateDirectory(v.Path_("empty-folder"));
            var state1 = TestVault.Capture(v.Source);
            string snap1 = (await v.BackupAsync()).SnapshotId;

            v.Write("a.txt", "version 2 is longer");
            File.Delete(v.Path_("gone.txt"));
            File.Move(v.Path_("docs/big.bin"), v.Path_("docs/renamed.bin"));
            v.Write("new/deep/file.txt", "new");
            v.Write("revert.txt", "B");
            var state2 = TestVault.Capture(v.Source);
            string snap2 = (await v.BackupAsync()).SnapshotId;

            v.Write("revert.txt", "A"); // A -> B -> A must keep all three states.
            var state3 = TestVault.Capture(v.Source);
            string snap3 = (await v.BackupAsync()).SnapshotId;

            foreach ((string snap, var state) in new[] { (snap1, state1), (snap2, state2), (snap3, state3) })
            {
                string target = v.NewTarget();
                RestoreResult result = await v.RestoreAsync(snap, target);
                Assert.Empty(result.Errors);
                TestVault.AssertSameTree(state, TestVault.Capture(v.RestoredSource(target)));
            }
        }

        [Fact]
        public async Task RestoresFileMetadata()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("f.txt", "x");
            DateTime stamp = new(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(v.Path_("f.txt"), stamp);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(v.Path_("f.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else File.SetAttributes(v.Path_("f.txt"), FileAttributes.Hidden);

            string snap = (await v.BackupAsync()).SnapshotId;
            string target = v.NewTarget();
            await v.RestoreAsync(snap, target);

            string restored = Path.Combine(v.RestoredSource(target), "f.txt");
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(restored));
            if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(restored).HasFlag(UnixFileMode.UserExecute));
            else Assert.True(File.GetAttributes(restored).HasFlag(FileAttributes.Hidden));
        }

        [Fact]
        public async Task SymlinksAreStoredNotFollowed()
        {
            if (OperatingSystem.IsWindows()) return; // Creating symlinks needs Developer Mode or admin on Windows.

            await using TestVault v = await TestVault.CreateAsync();
            v.Write("real/data.txt", "data");
            File.CreateSymbolicLink(v.Path_("link.txt"), "real/data.txt");
            Directory.CreateSymbolicLink(v.Path_("loop"), v.Source); // Would recurse forever if followed.

            string snap = (await v.BackupAsync()).SnapshotId;
            string target = v.NewTarget();
            Assert.Empty((await v.RestoreAsync(snap, target)).Errors);

            string restored = v.RestoredSource(target);
            Assert.Equal("real/data.txt", new FileInfo(Path.Combine(restored, "link.txt")).LinkTarget);
            Assert.Equal(v.Source, new DirectoryInfo(Path.Combine(restored, "loop")).LinkTarget);
        }

        [Fact]
        public async Task InPlaceRestoreRevertsChangesAndRespectsOverwriteMode()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("f.txt", "original");
            string snap = (await v.BackupAsync()).SnapshotId;

            v.Write("f.txt", "edited later");
            File.SetLastWriteTimeUtc(v.Path_("f.txt"), DateTime.UtcNow.AddDays(1)); // Newer than the backup.

            RestoreResult never = await v.RestoreAsync(snap, null, OverwriteMode.Never);
            Assert.Equal("edited later", File.ReadAllText(v.Path_("f.txt")));
            Assert.Equal(1, never.Skipped);

            RestoreResult restored = await v.RestoreAsync(snap, null, OverwriteMode.IfChanged);
            Assert.Equal("original", File.ReadAllText(v.Path_("f.txt")));
            Assert.Equal(1, restored.Restored);

            RestoreResult again = await v.RestoreAsync(snap, null, OverwriteMode.IfChanged);
            Assert.Equal(1, again.Unchanged);
        }

        [Fact]
        public async Task RestoreOfASubfolderToATarget()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("keep/one.txt", "1");
            v.Write("keep/sub/two.txt", "2");
            v.Write("other/three.txt", "3");
            string snap = (await v.BackupAsync()).SnapshotId;

            string target = v.NewTarget();
            await v.RestoreAsync(snap, target, include: [v.Path_("keep")]);
            TestVault.AssertSameTree(TestVault.Capture(v.Path_("keep")), TestVault.Capture(Path.Combine(target, "keep")));
            Assert.False(Directory.Exists(Path.Combine(target, "other")));
        }

        [Fact]
        public async Task FailedRestoreNeverDamagesTheExistingFile()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("f.bin", TestVault.Random(50_000, 7));
            string snap = (await v.BackupAsync()).SnapshotId;

            v.Write("f.bin", "precious newer work");
            foreach (string pack in backend.Contents.Keys.Where(k => k.StartsWith("blobs/")).ToList())
            {
                backend.Corrupt(pack, b => { b = b.ToArray(); b[10] ^= 0xFF; return b; });
            }

            await using Repository fresh = await v.OpenAsync(); // No tree cache: must read damaged packs.
            RestoreResult result = await v.RestoreAsync(snap, null, OverwriteMode.Always, fresh);

            Assert.NotEmpty(result.Errors);
            Assert.Equal("precious newer work", File.ReadAllText(v.Path_("f.bin")));
            Assert.Empty(Directory.EnumerateFiles(v.Source, "*.parallel-tmp-*", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task UnchangedFilesAreNotReadAgain()
        {
            await using TestVault v = await TestVault.CreateAsync();
            for (int i = 0; i < 20; i++) v.Write($"f{i}.bin", TestVault.Random(20_000, i));
            await v.BackupAsync();

            await using Repository second = await v.OpenAsync();
            BackupResult result = await v.BackupAsync(second);
            Assert.Equal(20, result.Snapshot.Summary.FilesUnchanged);
            Assert.Equal(0, result.Snapshot.Summary.FilesNew + result.Snapshot.Summary.FilesChanged);
            Assert.True(result.Snapshot.Summary.BytesAdded < 5_000, "Only folder listings should be written.");
        }

        [Fact]
        public async Task UnchangedBackupSavesNoSnapshot()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "one");
            v.Write("sub/b.txt", "two");
            BackupResult first = await v.BackupAsync(always: false);
            Assert.False(first.Skipped);

            BackupResult same = await v.BackupAsync(always: false);
            Assert.True(same.Skipped);
            Assert.Equal(first.SnapshotId, same.SnapshotId);
            Assert.Equal(2, same.Snapshot.Summary.FilesUnchanged);
            Assert.Single(await v.Repo.LoadSnapshotsAsync());

            // Activity next to the source (in a folder above it) is not a change to the backup.
            File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(v.Source)!, "unrelated.txt"), "x");
            Directory.SetLastWriteTimeUtc(System.IO.Path.GetDirectoryName(v.Source)!, DateTime.UtcNow.AddMinutes(5));
            Assert.True((await v.BackupAsync(always: false)).Skipped);

            v.Write("sub/c.txt", "three");
            BackupResult changed = await v.BackupAsync(always: false);
            Assert.False(changed.Skipped);
            Assert.NotEqual(first.SnapshotId, changed.SnapshotId);

            BackupResult forced = await v.BackupAsync(always: true);
            Assert.False(forced.Skipped);
            Assert.Equal(3, (await v.Repo.LoadSnapshotsAsync()).Count);
        }

        [Fact]
        public async Task ContentChangesWithSameSizeAndTimeAreFoundByRehash()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("f.txt", "AAAA");
            DateTime stamp = File.GetLastWriteTimeUtc(v.Path_("f.txt"));
            await v.BackupAsync();

            v.Write("f.txt", "BBBB");
            File.SetLastWriteTimeUtc(v.Path_("f.txt"), stamp);
            string snap = (await v.BackupAsync(rehash: true)).SnapshotId;

            string target = v.NewTarget();
            await v.RestoreAsync(snap, target);
            Assert.Equal("BBBB", File.ReadAllText(Path.Combine(v.RestoredSource(target), "f.txt")));
        }

        [Fact]
        public async Task IdenticalFilesAreStoredOnce()
        {
            await using TestVault v = await TestVault.CreateAsync();
            byte[] data = TestVault.Random(200_000, 3);
            v.Write("a.bin", data);
            await v.BackupAsync();
            long first = v.Repo.BytesWritten;

            await using Repository second = await v.OpenAsync();
            v.Write("copy/b.bin", data);
            await v.BackupAsync(second);
            Assert.True(second.BytesWritten < first / 10, $"Duplicate content was stored again ({second.BytesWritten} bytes).");
        }

        [Fact]
        public async Task ExcludedPathsAreSkipped()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("keep.txt", "k");
            v.Write("skip.tmp", "s");
            v.Write("node_modules/x.js", "x");
            string snap = (await v.BackupAsync(excludes: ["*.tmp", "node_modules/"])).SnapshotId;

            string target = v.NewTarget();
            await v.RestoreAsync(snap, target);
            Assert.Equal(["keep.txt"], TestVault.Capture(v.RestoredSource(target)).Keys.ToList());
        }

        [Fact]
        public async Task LockedFileKeepsItsPreviousVersionAndIsReported()
        {
            if (!OperatingSystem.IsWindows()) return; // Mandatory locks are a Windows behavior.

            await using TestVault v = await TestVault.CreateAsync();
            v.Write("locked.txt", "v1");
            await v.BackupAsync();

            v.Write("locked.txt", "v2");
            BackupResult result;
            using (new FileStream(v.Path_("locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = await v.BackupAsync();
            }

            Assert.Contains(result.Errors, e => e.Path.EndsWith("locked.txt"));
            string target = v.NewTarget();
            await v.RestoreAsync(result.SnapshotId, target);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(v.RestoredSource(target), "locked.txt")));
        }

        [Fact]
        public async Task MissingSourceIsAnErrorAndKeepsPreviousData()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("f.txt", "data");
            await v.BackupAsync();

            string moved = v.Source + "-unplugged";
            Directory.Move(v.Source, moved);
            BackupResult result = await v.BackupAsync();
            Directory.Move(moved, v.Source);

            Assert.NotEmpty(result.Errors);
            string target = v.NewTarget();
            await v.RestoreAsync(result.SnapshotId, target);
            Assert.Equal("data", File.ReadAllText(Path.Combine(v.RestoredSource(target), "f.txt")));
        }

        [Fact]
        public async Task WrongPassphraseIsRejected()
        {
            await using TestVault v = await TestVault.CreateAsync();
            await Assert.ThrowsAsync<WrongPassphraseException>(() => Repository.OpenAsync(v.Backend, "nope"));
        }

        [Fact]
        public async Task TwoMachinesCanBackUpAtTheSameTime()
        {
            await using TestVault v = await TestVault.CreateAsync();
            for (int i = 0; i < 10; i++) v.Write($"f{i}.bin", TestVault.Random(30_000, i));

            await using Repository a = await v.OpenAsync();
            await using Repository b = await v.OpenAsync();
            BackupResult[] results = await Task.WhenAll(v.BackupAsync(a, "machine-a"), v.BackupAsync(b, "machine-b"));

            await using Repository reader = await v.OpenAsync();
            Assert.Equal(2, (await reader.LoadSnapshotsAsync()).Count);
            foreach (BackupResult r in results)
            {
                string target = v.NewTarget();
                Assert.Empty((await v.RestoreAsync(r.SnapshotId, target, repo: reader)).Errors);
                TestVault.AssertSameTree(TestVault.Capture(v.Source), TestVault.Capture(v.RestoredSource(target)));
            }

            Assert.True((await new CheckEngine(reader, new CheckOptions { ReadData = true }).RunAsync()).Ok);
        }

        [Fact]
        public async Task WorksOnALocalFolderVault()
        {
            string vaultDir = Path.Combine(Path.GetTempPath(), "parallel-tests", Guid.NewGuid().ToString("N"), "vault");
            await using TestVault v = await TestVault.CreateAsync(new LocalBackend(vaultDir));
            v.Write("x/y.bin", TestVault.Random(100_000, 11));
            string snap = (await v.BackupAsync()).SnapshotId;

            await using Repository reopened = await v.OpenAsync();
            string target = v.NewTarget();
            await v.RestoreAsync(snap, target, repo: reopened);
            TestVault.AssertSameTree(TestVault.Capture(v.Source), TestVault.Capture(v.RestoredSource(target)));
            Assert.True((await new CheckEngine(reopened, new CheckOptions { ReadData = true }).RunAsync()).Ok);
            Directory.Delete(Path.GetDirectoryName(vaultDir)!, true);
        }
    }

    public class PruneTests
    {
        [Fact]
        public async Task PruneKeepsSharedDataAndRemovesUnreferencedData()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("shared.bin", TestVault.Random(100_000, 1));
            v.Write("only-old.bin", TestVault.Random(100_000, 2));
            string snap1 = (await v.BackupAsync()).SnapshotId;

            File.Delete(v.Path_("only-old.bin"));
            v.Write("copy-of-shared.bin", File.ReadAllBytes(v.Path_("shared.bin")));
            var state2 = TestVault.Capture(v.Source);
            string snap2 = (await v.BackupAsync()).SnapshotId;

            int blobsBefore = v.Repo.Index.BlobCount;
            await SnapshotOperations.ForgetAsync(v.Repo, [snap1]);
            // Repack every pack with unused data, so the result does not depend on how chunks were interleaved into packs.
            PruneResult result = await new PruneEngine(v.Repo, new PruneOptions { RepackBelowUsedFraction = 1.0 }).RunAsync();

            Assert.True(result.BytesFreed > 90_000, $"Freed {result.BytesFreed} bytes");
            Assert.True(v.Repo.Index.BlobCount < blobsBefore);
            Assert.True((await new CheckEngine(v.Repo, new CheckOptions { ReadData = true }).RunAsync()).Ok);

            await using Repository fresh = await v.OpenAsync();
            string target = v.NewTarget();
            Assert.Empty((await v.RestoreAsync(snap2, target, repo: fresh)).Errors);
            TestVault.AssertSameTree(state2, TestVault.Capture(v.RestoredSource(target)));
        }

        [Fact]
        public async Task DryRunChangesNothing()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("f.bin", TestVault.Random(80_000, 1));
            string snap = (await v.BackupAsync()).SnapshotId;
            await SnapshotOperations.ForgetAsync(v.Repo, [snap]);

            List<string> before = backend.Contents.Keys.OrderBy(k => k).ToList();
            PruneResult result = await new PruneEngine(v.Repo, new PruneOptions { DryRun = true }).RunAsync();
            Assert.True(result.PacksDeleted > 0);
            Assert.Equal(before, backend.Contents.Keys.OrderBy(k => k).ToList());
        }

        [Fact]
        public async Task PruneIsRefusedWhileABackupHoldsALock()
        {
            await using TestVault v = await TestVault.CreateAsync();
            await using Repository other = await v.OpenAsync();
            await using (await other.LockAsync(exclusive: false))
            {
                await Assert.ThrowsAsync<VaultLockedException>(() => new PruneEngine(v.Repo, new PruneOptions()).RunAsync());
            }

            await new PruneEngine(v.Repo, new PruneOptions()).RunAsync(); // Works once the lock is released.
        }

        [Fact]
        public async Task PruneAbortsWithoutDeletingWhenReferencedDataIsMissing()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("a.bin", TestVault.Random(200_000, 1));
            v.Write("b.bin", TestVault.Random(200_000, 2));
            string old = (await v.BackupAsync()).SnapshotId;
            File.Delete(v.Path_("b.bin"));
            await v.BackupAsync();
            await SnapshotOperations.ForgetAsync(v.Repo, [old]);

            // Delete a pack that holds data the remaining snapshot still needs (a chunk of a.bin).
            (string _, Snapshot latest) = (await v.Repo.FindSnapshotAsync("latest"))!.Value;
            Tree root = await v.Repo.LoadTreeAsync(latest.Tree);
            Node node = root.Nodes.Single();
            while (node.Type == NodeType.Directory) node = (await v.Repo.LoadTreeAsync(node.Subtree!)).Nodes.First(n => n.Type == NodeType.Directory || n.Name == "a.bin");
            Assert.True(v.Repo.Index.TryGet(BlobType.Data, node.Content![0], out BlobLocation location));
            await backend.DeleteAsync(FileKind.Pack, location.PackId);
            List<string> before = backend.Contents.Keys.Where(k => !k.StartsWith("locks/")).OrderBy(k => k).ToList();

            await using Repository fresh = await v.OpenAsync();
            await Assert.ThrowsAsync<CorruptDataException>(() => new PruneEngine(fresh, new PruneOptions()).RunAsync());
            Assert.Equal(before, backend.Contents.Keys.Where(k => !k.StartsWith("locks/")).OrderBy(k => k).ToList());
        }

        [Fact]
        public async Task RepackKeepsEveryLiveBlob()
        {
            await using TestVault v = await TestVault.CreateAsync();
            // Many small files share packs; deleting most of them leaves sparse packs.
            for (int i = 0; i < 40; i++) v.Write($"f{i}.bin", TestVault.Random(6_000, i));
            string old = (await v.BackupAsync()).SnapshotId;
            for (int i = 0; i < 40; i++) if (i % 5 != 0) File.Delete(v.Path_($"f{i}.bin"));
            var state = TestVault.Capture(v.Source);
            string current = (await v.BackupAsync()).SnapshotId;

            await SnapshotOperations.ForgetAsync(v.Repo, [old]);
            PruneResult result = await new PruneEngine(v.Repo, new PruneOptions { RepackBelowUsedFraction = 0.9 }).RunAsync();
            Assert.True(result.PacksRepacked > 0);

            await using Repository fresh = await v.OpenAsync();
            Assert.True((await new CheckEngine(fresh, new CheckOptions { ReadData = true }).RunAsync()).Ok);
            string target = v.NewTarget();
            await v.RestoreAsync(current, target, repo: fresh);
            TestVault.AssertSameTree(state, TestVault.Capture(v.RestoredSource(target)));
        }
    }

    public class FaultTests
    {
        /// <summary>Fails selected writes, like a dropped connection or full disk.</summary>
        private sealed class FailingBackend : MemoryBackend
        {
            public Func<FileKind, int, bool> ShouldFail { get; set; } = (_, _) => false;
            private int _puts;

            public override Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
            {
                if (ShouldFail(kind, Interlocked.Increment(ref _puts))) throw new IOException("Simulated network failure");
                return base.PutAsync(kind, name, data, ct);
            }
        }

        [Fact]
        public async Task InterruptedBackupLeavesNoSnapshotAndTheVaultRecovers()
        {
            FailingBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            for (int i = 0; i < 10; i++) v.Write($"f{i}.bin", TestVault.Random(40_000, i));

            backend.ShouldFail = (kind, n) => kind == FileKind.Pack && n > 4;
            await Assert.ThrowsAnyAsync<Exception>(() => v.BackupAsync());

            backend.ShouldFail = (_, _) => false;
            await using Repository fresh = await v.OpenAsync();
            Assert.Empty(await fresh.LoadSnapshotsAsync());

            string snap = (await v.BackupAsync(fresh)).SnapshotId;
            await new PruneEngine(fresh, new PruneOptions()).RunAsync();
            Assert.True((await new CheckEngine(fresh, new CheckOptions { ReadData = true }).RunAsync()).Ok);

            string target = v.NewTarget();
            await v.RestoreAsync(snap, target, repo: fresh);
            TestVault.AssertSameTree(TestVault.Capture(v.Source), TestVault.Capture(v.RestoredSource(target)));
        }

        [Fact]
        public async Task FailureWhileSavingTheSnapshotKeepsTheVaultConsistent()
        {
            FailingBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("f.bin", TestVault.Random(40_000, 1));

            backend.ShouldFail = (kind, _) => kind == FileKind.Snapshot;
            await Assert.ThrowsAnyAsync<Exception>(() => v.BackupAsync());
            backend.ShouldFail = (_, _) => false;

            await using Repository fresh = await v.OpenAsync();
            Assert.Empty(await fresh.LoadSnapshotsAsync());
            Assert.True((await new CheckEngine(fresh, new CheckOptions { ReadData = true }).RunAsync()).Ok);
        }

        [Fact]
        public async Task CheckFindsDamagedData()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("f.bin", TestVault.Random(100_000, 1));
            await v.BackupAsync();

            Assert.True((await new CheckEngine(v.Repo, new CheckOptions { ReadData = true }).RunAsync()).Ok);

            string pack = backend.Contents.Keys.First(k => k.StartsWith("blobs/"));
            backend.Corrupt(pack, b => { b = b.ToArray(); b[b.Length / 2] ^= 1; return b; });

            CheckResult result = await new CheckEngine(v.Repo, new CheckOptions { ReadData = true }).RunAsync();
            Assert.False(result.Ok);
            Assert.Contains(result.Errors, e => e.Contains("does not match its hash"));
        }

        [Fact]
        public async Task CheckFindsMissingPacks()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("f.bin", TestVault.Random(100_000, 1));
            await v.BackupAsync();

            string pack = backend.Contents.Keys.First(k => k.StartsWith("blobs/"));
            await backend.DeleteAsync(FileKind.Pack, pack[(pack.LastIndexOf('/') + 1)..]);
            Assert.False((await new CheckEngine(v.Repo, new CheckOptions()).RunAsync()).Ok);
        }
    }
}
