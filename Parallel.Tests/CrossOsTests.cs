// Copyright 2026 Entex Interactive

using System.Text;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    public class SnapshotPathTests
    {
        [Fact]
        public void Parses_windows_paths_on_any_os()
        {
            Assert.Equal(["C:", "Users", "me", "Docs"], SnapshotPaths.Parse(@"C:\Users\me\..\me\Docs\", SnapshotOs.Windows));
            Assert.Equal(["C:", "Users", "me"], SnapshotPaths.Parse("C:/Users/me", SnapshotOs.Windows));
            Assert.Equal([@"\\nas\share", "photos"], SnapshotPaths.Parse(@"\\nas\share\photos", SnapshotOs.Windows));
        }

        [Fact]
        public void Parses_unix_paths_on_any_os()
        {
            // A backslash is an ordinary character in a Linux file name.
            Assert.Equal(["home", "me", @"a\b"], SnapshotPaths.Parse(@"/home/me/a\b", SnapshotOs.Linux));
            Assert.Equal(["home", "me"], SnapshotPaths.Parse("/home/x/../me/", SnapshotOs.Linux));
        }

        [Fact]
        public void Relative_paths_are_rejected_for_another_os()
        {
            SnapshotOs foreign = OperatingSystem.IsWindows() ? SnapshotOs.Linux : SnapshotOs.Windows;
            Assert.Throws<ArgumentException>(() => SnapshotPaths.Parse("Documents", foreign));
        }

        [Fact]
        public void Formats_in_the_snapshot_style()
        {
            Assert.Equal(@"C:\Users\me", SnapshotPaths.Format(["C:", "Users", "me"], SnapshotOs.Windows));
            Assert.Equal(@"C:\", SnapshotPaths.Format(["C:"], SnapshotOs.Windows));
            Assert.Equal("/home/me", SnapshotPaths.Format(["home", "me"], SnapshotOs.Linux));
        }

        [Fact]
        public void Infers_os_of_snapshots_without_the_field()
        {
            Assert.Equal(SnapshotOs.Windows, SnapshotPaths.OsOf(new Snapshot { Paths = [@"C:\Users\me"] }));
            Assert.Equal(SnapshotOs.Linux, SnapshotPaths.OsOf(new Snapshot { Paths = ["/home/me"] }));
            Assert.Equal(SnapshotOs.MacOS, SnapshotPaths.OsOf(new Snapshot { Os = "macos", Paths = ["/Users/me"] }));
        }
    }

    public class NameMapperTests
    {
        [Theory]
        [InlineData("normal.txt", "normal.txt")]
        [InlineData("50%.txt", "50%.txt")]
        [InlineData("a:b", "a%3Ab")]
        [InlineData("a%:b", "a%25%3Ab")]
        [InlineData(@"a\b", "a%5Cb")]
        [InlineData("what?", "what%3F")]
        [InlineData("trail.", "trail%2E")]
        [InlineData("space ", "space%20")]
        [InlineData("CON", "CON_")]
        [InlineData("nul.txt", "nul_.txt")]
        [InlineData("com1.tar.gz", "com1_.tar.gz")]
        [InlineData("console", "console")]
        public void Makes_names_windows_safe(string name, string expected)
        {
            Assert.Equal(expected, NameMapper.ForWindows(name));
        }

        [Fact]
        public void Keeps_case_variants_apart_on_case_insensitive_destinations()
        {
            string[] mapped = NameMapper.MapSiblings(["README", "Readme", "Readme (2)", "notes.txt", "NOTES.txt"], windowsRules: false, caseInsensitive: true);
            Assert.Equal(["README", "Readme (3)", "Readme (2)", "notes.txt", "NOTES (2).txt"], mapped);
            Assert.Equal(5, mapped.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void Leaves_names_alone_on_case_sensitive_destinations()
        {
            Assert.Equal(["README", "Readme"], NameMapper.MapSiblings(["README", "Readme"], windowsRules: false, caseInsensitive: false));
        }

        [Fact]
        public void Encoded_names_never_collide_with_real_ones()
        {
            string[] mapped = NameMapper.MapSiblings(["a%3Ab", "a:b"], windowsRules: true, caseInsensitive: true);
            Assert.Equal("a%3Ab", mapped[0]);
            Assert.NotEqual(mapped[0], mapped[1], StringComparer.OrdinalIgnoreCase);
        }
    }

    public class CrossOsRestoreTests
    {
        private static async Task<Node> FileNode(Repository repo, string name, string content)
        {
            byte[] data = Encoding.UTF8.GetBytes(content);
            (string id, _) = await repo.SaveBlobAsync(BlobType.Data, data);
            return new Node { Name = name, Type = NodeType.File, Size = data.Length, ModifiedTicks = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks, Content = [id] };
        }

        private static async Task<Node> DirNode(Repository repo, string name, params Node[] children)
        {
            string subtree = await repo.SaveTreeAsync(new Tree { Nodes = children.ToList() });
            return new Node { Name = name, Type = NodeType.Directory, ModifiedTicks = DateTime.UtcNow.Ticks, Subtree = subtree };
        }

        /// <summary>Writes a snapshot the way another machine would have, with the given root entries.</summary>
        private static async Task<Snapshot> SaveSnapshotAsync(Repository repo, string os, string host, List<string> paths, params Node[] roots)
        {
            string tree = await repo.SaveTreeAsync(new Tree { Nodes = roots.ToList() });
            await repo.FlushAsync();
            Snapshot snapshot = new() { Time = DateTimeOffset.Now, Host = host, Os = os, Paths = paths, Tree = tree };
            await repo.SaveSnapshotAsync(snapshot);
            return snapshot;
        }

        private static readonly string[] LinuxNames = [@"a\b", "a:b", "CON", "README", "Readme", "plain.txt", "trail.", "what?"];

        [Fact]
        public async Task Linux_names_restore_without_losing_anything()
        {
            await using TestVault v = await TestVault.CreateAsync();
            List<Node> files = new();
            foreach (string name in LinuxNames) files.Add(await FileNode(v.Repo, name, "content of " + name));
            Snapshot snapshot = await SaveSnapshotAsync(v.Repo, "linux", "linux-box", ["/data"], await DirNode(v.Repo, "data", files.ToArray()));

            string target = v.NewTarget();
            RestoreResult result = await new RestoreEngine(v.Repo, new RestoreOptions { Target = target }).RunAsync(snapshot);

            Assert.Empty(result.Errors);
            Assert.Equal(LinuxNames.Length, result.Restored);

            string dir = Path.Combine(target, "data");
            Dictionary<string, string> restored = Directory.GetFiles(dir).ToDictionary(f => Path.GetFileName(f), f => File.ReadAllText(f));
            Assert.Equal(LinuxNames.Select(n => "content of " + n).OrderBy(x => x, StringComparer.Ordinal), restored.Values.OrderBy(x => x, StringComparer.Ordinal));

            if (OperatingSystem.IsWindows())
            {
                // a\b, a:b, CON, one of README/Readme, trail., what?
                Assert.Equal(6, result.Renamed.Count);
                Assert.Equal("content of a:b", restored["a%3Ab"]);
                Assert.Equal("content of CON", restored["CON_"]);
            }
            else if (OperatingSystem.IsLinux())
            {
                Assert.Empty(result.Renamed);
                foreach (string name in LinuxNames) Assert.Equal("content of " + name, restored[name]);
            }
        }

        [Fact]
        public async Task Windows_snapshot_restores_with_a_windows_style_path_on_any_os()
        {
            await using TestVault v = await TestVault.CreateAsync();
            Node docs = await DirNode(v.Repo, "Docs", await FileNode(v.Repo, "x.txt", "hello"), await DirNode(v.Repo, "sub", await FileNode(v.Repo, "y.txt", "world")));
            Node other = await DirNode(v.Repo, "Music", await FileNode(v.Repo, "song.mp3", "la"));
            Node root = await DirNode(v.Repo, "C:", await DirNode(v.Repo, "Users", await DirNode(v.Repo, "me", docs, other)));
            Snapshot snapshot = await SaveSnapshotAsync(v.Repo, "windows", "win-box", [@"C:\Users\me"], root);

            string target = v.NewTarget();
            RestoreResult result = await new RestoreEngine(v.Repo, new RestoreOptions { Target = target, Include = [@"c:\users\ME\Docs"] }).RunAsync(snapshot);

            Assert.Empty(result.Errors);
            Assert.Equal(2, result.Restored);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(target, "Docs", "x.txt")));
            Assert.Equal("world", File.ReadAllText(Path.Combine(target, "Docs", "sub", "y.txt")));
            Assert.False(Directory.Exists(Path.Combine(target, "Music")));

            // Without --path the whole original path is recreated below the target.
            string full = v.NewTarget();
            await new RestoreEngine(v.Repo, new RestoreOptions { Target = full }).RunAsync(snapshot);
            Assert.Equal("la", File.ReadAllText(Path.Combine(full, "C", "Users", "me", "Music", "song.mp3")));
        }

        [Fact]
        public async Task Foreign_snapshot_needs_a_target()
        {
            await using TestVault v = await TestVault.CreateAsync();
            Snapshot snapshot = OperatingSystem.IsWindows()
                ? await SaveSnapshotAsync(v.Repo, "linux", "linux-box", ["/data"], await DirNode(v.Repo, "data", await FileNode(v.Repo, "f", "x")))
                : await SaveSnapshotAsync(v.Repo, "windows", "win-box", [@"C:\data"], await DirNode(v.Repo, "C:", await DirNode(v.Repo, "data", await FileNode(v.Repo, "f", "x"))));

            ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => new RestoreEngine(v.Repo, new RestoreOptions()).RunAsync(snapshot));
            Assert.Contains("target", ex.Message);
        }

        [Fact]
        public async Task Path_traversal_names_are_refused()
        {
            await using TestVault v = await TestVault.CreateAsync();
            Snapshot snapshot = await SaveSnapshotAsync(v.Repo, "linux", "evil", ["/data"], await DirNode(v.Repo, "data", await FileNode(v.Repo, "..", "x")));
            await Assert.ThrowsAsync<CorruptDataException>(() => new RestoreEngine(v.Repo, new RestoreOptions { Target = v.NewTarget() }).RunAsync(snapshot));
        }

        [Fact]
        public async Task Backup_records_the_os()
        {
            await using TestVault v = await TestVault.CreateAsync();
            v.Write("f.txt", "x");
            BackupResult result = await v.BackupAsync();
            Assert.Equal(SnapshotPaths.ToName(SnapshotPaths.Current), result.Snapshot.Os);
            Assert.Equal(SnapshotPaths.Current, SnapshotPaths.OsOf((await v.Repo.FindSnapshotAsync(result.SnapshotId))!.Value.Snapshot));
        }
    }
}
