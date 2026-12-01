// Copyright 2026 Entex Interactive

using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    /// <summary>Change hints, online-only files and rollback.</summary>
    public class VersionsTests
    {
        private static BackupOptions Options(TestVault v, IReadOnlyList<string>? changed = null, IReadOnlyList<string>? excludes = null) =>
            new() { Sources = [v.Source], Host = "test-host", AlwaysSnapshot = true, ChangedPaths = changed, Excludes = excludes ?? [], Parallelism = 2 };

        [Fact]
        public async Task HintedBackupMatchesFullBackup()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a/one.txt", "1");
            v.Write("b/deep/two.txt", "2");
            v.Write("c/three.txt", "3");
            await v.BackupAsync();

            v.Write("a/one.txt", "1 changed");
            v.Write("a/new.txt", "new");
            File.Delete(v.Path_("c/three.txt"));
            BackupResult hinted = await new BackupEngine(v.Repo, Options(v, [v.Path_("a/one.txt"), v.Path_("a/new.txt"), v.Path_("c/three.txt")])).RunAsync();
            BackupResult full = await new BackupEngine(v.Repo, Options(v)).RunAsync();

            Assert.Equal(full.Snapshot.Tree, hinted.Snapshot.Tree);
        }

        [Fact]
        public async Task HintedBackupSkipsUnhintedFolders()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a/one.txt", "1");
            v.Write("b/two.txt", "2");
            await v.BackupAsync();

            v.Write("b/two.txt", "2 changed"); // Not reported: an incomplete hint leaves it for the next full scan.
            v.Write("a/one.txt", "1 changed");
            await new BackupEngine(v.Repo, Options(v, [v.Path_("a/one.txt")])).RunAsync();

            Assert.Equal(2, (await FileHistory.GetVersionsAsync(v.Repo, v.Path_("a/one.txt"), null)).Versions.Count);
            Assert.Single((await FileHistory.GetVersionsAsync(v.Repo, v.Path_("b/two.txt"), null)).Versions);

            await v.BackupAsync();
            Assert.Equal(2, (await FileHistory.GetVersionsAsync(v.Repo, v.Path_("b/two.txt"), null)).Versions.Count);
        }

        [Fact]
        public async Task FreedFilesSurviveBackupsAndPruneAndComeBack()
        {
            await using TestVault v = await TestVault.CreateAsync();
            byte[] big = TestVault.Random(50_000, 7);
            v.Write("docs/big.bin", big);
            v.Write("docs/sub/note.txt", "note");
            v.Write("keep.txt", "keep");
            await v.BackupAsync();

            OffloadResult freed = await Offload.FreeUpAsync(v.Repo, Options(v), [v.Path_("docs")]);

            Assert.Empty(freed.Kept);
            Assert.Equal(2, freed.Freed.Count);
            Assert.False(Directory.Exists(v.Path_("docs")));
            Assert.True(File.Exists(v.Path_("keep.txt")));

            for (int i = 0; i < 10; i++)
            {
                v.Write("keep.txt", $"keep {i}");
                await v.BackupAsync();
            }

            await SnapshotOperations.ForgetAsync(v.Repo, (await v.Repo.LoadSnapshotsAsync()).SkipLast(1).Select(s => s.Id));
            await new PruneEngine(v.Repo, new PruneOptions()).RunAsync();

            FileHistoryResult history = await FileHistory.GetVersionsAsync(v.Repo, v.Path_("docs/big.bin"), null);
            Assert.Equal(VersionKind.Offloaded, history.Versions[^1].Kind);

            RestoreResult back = await Offload.DownloadAsync(v.Repo, Options(v), [v.Path_("docs")]);
            Assert.Empty(back.Errors);
            Assert.Equal(big, File.ReadAllBytes(v.Path_("docs/big.bin")));
            Assert.Equal("note", File.ReadAllText(v.Path_("docs/sub/note.txt")));

            // Back on disk: no longer freed.
            Node? node = await TreeEdit.FindAsync(v.Repo, (await v.Repo.LoadSnapshotsAsync())[^1].Snapshot.Tree, v.Path_("docs/big.bin"), CancellationToken.None);
            Assert.NotNull(node);
            Assert.False(FileHistory.IsOffloaded(node));
        }

        [Fact]
        public async Task ChangedFileIsNotFreed()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "a");
            await v.BackupAsync();

            // Locked for writing elsewhere is hard to fake; a file outside the backup is the simplest refusal.
            await Assert.ThrowsAsync<ArgumentException>(() => Offload.FreeUpAsync(v.Repo, Options(v), [Path.Combine(v.Root, "elsewhere.txt")]));
            await Assert.ThrowsAsync<ArgumentException>(() => Offload.FreeUpAsync(v.Repo, Options(v), [v.Source]));

            OffloadResult ignored = await Offload.FreeUpAsync(v.Repo, Options(v, excludes: ["*.log"]), [v.Path_("x.log")]);
            Assert.Empty(ignored.Freed);
            Assert.Single(ignored.Kept);
        }

        [Fact]
        public async Task DeleteFromVaultLetsFreedFilesExpire()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("old.txt", "old");
            v.Write("keep.txt", "keep");
            await v.BackupAsync();
            await Offload.FreeUpAsync(v.Repo, Options(v), [v.Path_("old.txt")]);

            Assert.Equal(1, await Offload.DeleteFromVaultAsync(v.Repo, Options(v), [v.Path_("old.txt")]));
            await v.BackupAsync();

            Node? node = await TreeEdit.FindAsync(v.Repo, (await v.Repo.LoadSnapshotsAsync())[^1].Snapshot.Tree, v.Path_("old.txt"), CancellationToken.None);
            Assert.Null(node);
            Assert.Equal(VersionKind.Deleted, (await FileHistory.GetVersionsAsync(v.Repo, v.Path_("old.txt"), null)).Versions[^1].Kind);
        }

        [Fact]
        public async Task RollbackRestoresExactlyAndCanBeUndone()
        {
            await using TestVault v = await TestVault.CreateAsync();
            VaultConfig vault = new() { Name = "t", Sources = [v.Source], Excludes = ["*.tmp"] };
            v.Write("docs/a.txt", "a");
            v.Write("docs/b.txt", "b");
            BackupResult point = await VaultJobs.CreateRestorePointAsync(v.Repo, vault, [], "Before update", null, CancellationToken.None);
            Assert.True(point.Snapshot.IsRestorePoint);
            Assert.Equal("Before update", point.Snapshot.Name);

            // Something breaks things.
            v.Write("docs/a.txt", "broken");
            File.Delete(v.Path_("docs/b.txt"));
            v.Write("docs/junk.txt", "junk");
            v.Write("docs/newdir/x.txt", "x");
            v.Write("docs/work.tmp", "ignored files stay");
            string trash = Path.Combine(v.Root, "trash");

            (RestoreResult preview, string? none) = await VaultJobs.RollbackAsync(v.Repo, vault, [], point.Snapshot, [], dryRun: true, null, CancellationToken.None);
            Assert.Null(none);
            Assert.Equal("broken", File.ReadAllText(v.Path_("docs/a.txt"))); // A dry run changes nothing.
            Assert.Contains(v.Path_("docs/junk.txt"), preview.Removed);
            Assert.Contains(v.Path_("docs/newdir"), preview.Removed);
            Assert.DoesNotContain(v.Path_("docs/work.tmp"), preview.Removed);

            RestoreResult done = await new RestoreEngine(v.Repo, new RestoreOptions
            {
                Mirror = true, MirrorKeep = new PathFilter(["*.tmp"]), SkipOffloaded = true, TrashDirectory = trash,
            }).RunAsync(point.Snapshot);
            Assert.Empty(done.Errors);

            Assert.Equal("a", File.ReadAllText(v.Path_("docs/a.txt")));
            Assert.Equal("b", File.ReadAllText(v.Path_("docs/b.txt")));
            Assert.False(File.Exists(v.Path_("docs/junk.txt")));
            Assert.False(Directory.Exists(v.Path_("docs/newdir")));
            Assert.True(File.Exists(v.Path_("docs/work.tmp")));
            Assert.Contains(Directory.EnumerateFiles(trash, "junk.txt", SearchOption.AllDirectories), _ => true);
        }

        [Fact]
        public async Task RollbackMakesASafetyPoint()
        {
            await using TestVault v = await TestVault.CreateAsync();
            VaultConfig vault = new() { Name = "t", Sources = [v.Source] };
            v.Write("a.txt", "a");
            BackupResult point = await VaultJobs.CreateRestorePointAsync(v.Repo, vault, [], "p", null, CancellationToken.None);
            v.Write("a.txt", "b");

            (_, string? safety) = await VaultJobs.RollbackAsync(v.Repo, vault, [], point.Snapshot, [v.Path_("a.txt")], dryRun: false, null, CancellationToken.None);

            Assert.NotNull(safety);
            Assert.Equal("a", File.ReadAllText(v.Path_("a.txt")));
            (string Id, Snapshot Snapshot)? saved = await v.Repo.FindSnapshotAsync(safety);
            Assert.True(saved!.Value.Snapshot.IsRestorePoint);
            Assert.Contains(SnapshotTags.BeforeRollback, saved.Value.Snapshot.Tags);
        }

        [Fact]
        public async Task WatcherBatchesChanges()
        {
            await using TestVault v = await TestVault.CreateAsync();
            using ChangeWatcher watcher = new([v.Source], new PathFilter(["*.tmp"]), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5));
            Assert.Equal(1, watcher.Watching);

            v.Write("one.txt", "1");
            v.Write("skip.tmp", "x");
            v.Write("two.txt", "2");
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            ChangeBatch batch = await watcher.WaitAsync(cts.Token);

            Assert.False(batch.FullScan);
            Assert.Contains(batch.Paths, p => p.EndsWith("one.txt", StringComparison.Ordinal));
            Assert.Contains(batch.Paths, p => p.EndsWith("two.txt", StringComparison.Ordinal));
            Assert.DoesNotContain(batch.Paths, p => p.EndsWith(".tmp", StringComparison.Ordinal));

            watcher.RequestFullScan();
            Assert.True((await watcher.WaitAsync(cts.Token)).FullScan);
        }
    }
}
