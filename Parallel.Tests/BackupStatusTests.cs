// Copyright 2026 Entex Interactive

using Parallel.Core.Engine;
using Parallel.Core.Files.Cleaning;
using Parallel.Core.Files.Duplicates;
using Parallel.Core.Model;
using Parallel.Tests.Files;

namespace Parallel.Tests
{
    /// <summary>The browser's backup status (disk compared with the latest snapshot) and the global ignore rules.</summary>
    public class BackupStatusTests
    {
        private static async Task<(SnapshotComparer Comparer, Tree Folder)> CompareAsync(TestVault v, BackupResult backup, IReadOnlyList<string>? excludes = null)
        {
            SnapshotComparer comparer = new(v.Repo, backup.Snapshot.Tree, new PathFilter([.. Excludes.Defaults, .. excludes ?? []]));
            Tree? folder = await comparer.FindFolderAsync(v.Source, CancellationToken.None);
            Assert.NotNull(folder);
            return (comparer, folder);
        }

        private static BackupState FileState(Tree folder, string path) =>
            SnapshotComparer.CompareFile(new FileInfo(path), SnapshotComparer.Find(folder, Path.GetFileName(path)));

        [Fact]
        public async Task FilesAreBackedUpChangedOrNew()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("same.txt", "same");
            v.Write("edited.txt", "before");
            BackupResult backup = await v.BackupAsync();

            v.Write("edited.txt", "after, and longer");
            v.Write("added.txt", "new");
            (_, Tree folder) = await CompareAsync(v, backup);

            Assert.Equal(BackupState.BackedUp, FileState(folder, v.Path_("same.txt")));
            Assert.Equal(BackupState.Changed, FileState(folder, v.Path_("edited.txt")));
            Assert.Equal(BackupState.New, FileState(folder, v.Path_("added.txt")));
        }

        [Fact]
        public async Task FolderIsBackedUpUntilAnythingBelowItChanges()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("docs/a.txt", "a");
            v.Write("docs/deep/b.txt", "b");
            v.Write("docs/deep/gone.txt", "will be deleted");
            v.Write("docs/cache/junk.tmp", "ignored");
            BackupResult backup = await v.BackupAsync(excludes: ["cache/"]);
            (SnapshotComparer comparer, Tree folder) = await CompareAsync(v, backup, ["cache/"]);
            Node docs = SnapshotComparer.Find(folder, "docs")!;

            Assert.Equal(BackupState.BackedUp, await comparer.CompareFolderAsync(v.Path_("docs"), docs, CancellationToken.None));

            // Changes inside an ignored folder do not count.
            v.Write("docs/cache/more.tmp", "still ignored");
            Assert.Equal(BackupState.BackedUp, await comparer.CompareFolderAsync(v.Path_("docs"), docs, CancellationToken.None));

            // A deletion deep inside does.
            File.Delete(v.Path_("docs/deep/gone.txt"));
            Assert.Equal(BackupState.Changed, await comparer.CompareFolderAsync(v.Path_("docs"), docs, CancellationToken.None));
        }

        [Fact]
        public async Task DeletedItemsAreStillInTheSnapshot()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("keep.txt", "keep");
            v.Write("old/report.txt", "report");
            BackupResult backup = await v.BackupAsync();
            Directory.Delete(v.Path_("old"), recursive: true);

            (SnapshotComparer comparer, Tree folder) = await CompareAsync(v, backup);
            List<string> deleted = folder.Nodes.Where(n => !Path.Exists(Path.Combine(v.Source, n.Name))).Select(n => n.Name).ToList();

            Assert.Equal(["old"], deleted);
            Assert.False(comparer.IsSkipped(v.Path_("old"), true));
        }

        [Fact]
        public async Task MissingFolderInSnapshotIsNull()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("a.txt", "a");
            BackupResult backup = await v.BackupAsync();
            SnapshotComparer comparer = new(v.Repo, backup.Snapshot.Tree, PathFilter.None);

            Assert.Null(await comparer.FindFolderAsync(Path.Combine(v.Source, "not-there"), CancellationToken.None));
        }

        [Fact]
        public void PathFilterExcludesEverythingInsideAnExcludedFolder()
        {
            string root = Path.Combine(Path.GetTempPath(), "filter-root");
            PathFilter filter = new(["node_modules/", "*.log"]);

            Assert.True(filter.IsExcluded(Path.Combine(root, "app", "node_modules"), true));
            Assert.True(filter.IsExcluded(Path.Combine(root, "app", "node_modules", "pkg", "index.js"), false));
            Assert.True(filter.IsExcluded(Path.Combine(root, "build.log"), false));
            Assert.False(filter.IsExcluded(Path.Combine(root, "app", "index.js"), false));
            // A folder-only rule does not hide a file with that name.
            Assert.False(filter.IsExcluded(Path.Combine(root, "node_modules"), false));
        }

        [Fact]
        public async Task DuplicateFinderSkipsIgnoredFolders()
        {
            using TempDir t = new();
            byte[] data = TestVault.Random(5000, 7);
            t.File("a/one.bin", data);
            t.File("b/two.bin", data);
            t.File("skip/three.bin", data);

            var groups = await new DuplicateFinder().FindAsync([t.Path], new DuplicateOptions { Ignore = new PathFilter([t.Combine("skip")]) });

            Assert.Single(groups);
            Assert.Equal(["one.bin", "two.bin"], groups[0].Files.Select(f => Path.GetFileName(f.Path)).Order());
        }

        [Fact]
        public async Task CleanerSkipsIgnoredFiles()
        {
            using TempDir t = new();
            t.File("cache/a.tmp", 10);
            t.File("cache/keep/b.tmp", 10);
            PathRule rule = new() { Id = "test", Category = "Test", Name = "Test", Roots = [t.Combine("cache")] };

            var items = await rule.FindAsync(new PathFilter(["keep/"]));

            Assert.Equal(["a.tmp"], items.Select(i => Path.GetFileName(i.Path)));
        }
    }
}
