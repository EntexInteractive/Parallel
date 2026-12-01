// Copyright 2026 Entex Interactive

using Parallel.Core.Engine;
using Parallel.Core.Model;

namespace Parallel.Tests
{
    public class FileHistoryTests
    {
        [Fact]
        public async Task ChangesBackAndForthAreSeparateVersions()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("notes.txt", "A");
            await v.BackupAsync();
            await v.BackupAsync(); // Unchanged: extends version 1.
            v.Write("notes.txt", "B");
            await v.BackupAsync();
            v.Write("notes.txt", "A");
            await v.BackupAsync();

            FileHistoryResult history = await FileHistory.GetVersionsAsync(v.Repo, v.Path_("notes.txt"), null);

            Assert.Empty(history.Warnings);
            Assert.Equal([VersionKind.Added, VersionKind.Changed, VersionKind.Changed], history.Versions.Select(x => x.Kind));
            Assert.Equal(2, history.Versions[0].Snapshots);
            Assert.Equal("A", await ReadAsync(v, history.Versions[0].Node!));
            Assert.Equal("B", await ReadAsync(v, history.Versions[1].Node!));
            Assert.Equal("A", await ReadAsync(v, history.Versions[2].Node!));
        }

        [Fact]
        public async Task DeletionAndRecreationAreVersions()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("keep.txt", "x");
            v.Write("doc.txt", "first");
            await v.BackupAsync();
            File.Delete(v.Path_("doc.txt"));
            await v.BackupAsync();
            await v.BackupAsync();
            v.Write("doc.txt", "second");
            await v.BackupAsync();

            FileHistoryResult history = await FileHistory.GetVersionsAsync(v.Repo, v.Path_("doc.txt"), null);

            Assert.Equal([VersionKind.Added, VersionKind.Deleted, VersionKind.Added], history.Versions.Select(x => x.Kind));
            Assert.Null(history.Versions[1].Node);
            Assert.False(history.Versions[1].CanRestore);
            Assert.Equal(2, history.Versions[1].Snapshots);
        }

        [Fact]
        public async Task NeverBackedUpPathHasNoVersions()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "a");
            await v.BackupAsync();

            Assert.Empty((await FileHistory.GetVersionsAsync(v.Repo, v.Path_("missing.txt"), null)).Versions);
            Assert.Empty((await FileHistory.GetVersionsAsync(v.Repo, v.Path_("a.txt"), "other-host")).Versions);
        }

        [Fact]
        public async Task UnchangedFoldersAreNotReloaded()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("deep/er/still/file.txt", "1");
            v.Write("other/changing.txt", "0");
            await v.BackupAsync();
            for (int i = 1; i <= 10; i++)
            {
                v.Write("other/changing.txt", i.ToString()); // The root changes every time; deep/ never does.
                await v.BackupAsync();
            }

            List<(string Id, Snapshot Snapshot)> snapshots = await v.Repo.LoadSnapshotsAsync();
            int loads = 0;
            FileHistoryResult fast = await FileHistory.GetVersions(snapshots, v.Path_("deep/er/still/file.txt"), null, (id, ct) =>
            {
                loads++;
                return v.Repo.LoadTreeAsync(id, ct);
            }, CancellationToken.None);

            Assert.Single(fast.Versions);
            Assert.Equal(11, fast.Versions[0].Snapshots);

            // Depth from the virtual root: the temp path's components plus deep/er/still. A full walk would load all of them 11 times.
            int depth = PathMap.ToComponents(v.Path_("deep/er/still/file.txt")).Count;
            Assert.True(loads < depth * 11, $"{loads} tree loads for {depth} levels over 11 snapshots");

            // And the result matches a walk without the shortcut.
            FileHistoryResult other = await FileHistory.GetVersions(snapshots, v.Path_("other/changing.txt"), null, (id, ct) => v.Repo.LoadTreeAsync(id, ct), CancellationToken.None);
            Assert.Equal(11, other.Versions.Count);
        }

        [Fact]
        public async Task RestorePointsAreReported()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "a");
            await v.BackupAsync();
            BackupOptions options = new() { Sources = [v.Source], Host = "test-host", AlwaysSnapshot = true, Tags = [SnapshotTags.RestorePoint], Name = "Before update" };
            await new BackupEngine(v.Repo, options).RunAsync();

            FileHistoryResult history = await FileHistory.GetVersionsAsync(v.Repo, v.Path_("a.txt"), null);

            Assert.Single(history.Versions);
            Assert.Equal(["Before update"], history.Versions[0].RestorePoints);
        }

        [Fact]
        public async Task SingleFileRestoresToTarget()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("dir/one.txt", "one");
            v.Write("dir/two.txt", "two");
            BackupResult backup = await v.BackupAsync();
            string target = v.NewTarget();

            await v.RestoreAsync(backup.SnapshotId, target, include: [v.Path_("dir/one.txt")]);

            Assert.Equal(["one.txt"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
            Assert.Equal("one", File.ReadAllText(Path.Combine(target, "one.txt")));
        }

        [Fact]
        public async Task SnapshotListFollowsForget()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "a");
            BackupResult first = await v.BackupAsync();
            await v.BackupAsync();
            Assert.Equal(2, (await v.Repo.LoadSnapshotsAsync()).Count);

            await SnapshotOperations.ForgetAsync(v.Repo, [first.SnapshotId]);

            Assert.Single(await v.Repo.LoadSnapshotsAsync());
        }

        private static async Task<string> ReadAsync(TestVault v, Node node)
        {
            using MemoryStream stream = new();
            await FileHistory.WriteContentAsync(v.Repo, node, stream);
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}
