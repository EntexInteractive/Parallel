using Parallel.Core.Files.Cleaning;
using Parallel.Core.Files.Operations;

namespace Parallel.Tests.Files;

public class CleanerTests
{
    [Fact]
    public async Task PathRule_RespectsMinimumAge()
    {
        using var t = new TempDir();
        var oldFile = t.File("cache/old.tmp", 100);
        var newFile = t.File("cache/new.tmp", 100);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-3));

        var rule = new PathRule
        {
            Id = "test", Category = "Test", Name = "Test",
            Roots = [t.Combine("cache")], MinAge = TimeSpan.FromDays(1),
        };

        var items = await rule.FindAsync();

        Assert.Equal([oldFile], items.Select(i => i.Path));
        Assert.True(File.Exists(newFile));
    }

    [Fact]
    public async Task PathRule_Clean_DeletesFilesAndEmptyFoldersButKeepsRoot()
    {
        using var t = new TempDir();
        t.File("cache/a/b/1.bin", 10);
        t.File("cache/a/2.bin", 10);
        var root = t.Combine("cache");
        var rule = new PathRule { Id = "test", Category = "Test", Name = "Test", Roots = [root] };

        var items = await rule.FindAsync();
        var result = await rule.CleanAsync(items, new DeletionService(new NoTrash()), DeleteMode.Permanent);

        Assert.Equal(2, result.Deleted.Count);
        Assert.Empty(result.Failures);
        Assert.True(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void PathPattern_ExpandsWildcardSegments()
    {
        using var t = new TempDir();
        t.Dir("profiles/default/cache2");
        t.Dir("profiles/work/cache2");
        t.Dir("profiles/nocache");

        var expanded = PathPattern.Expand(Path.Combine(t.Path, "profiles", "*", "cache2")).Order().ToList();

        Assert.Equal(
            [Path.Combine(t.Path, "profiles", "default", "cache2"), Path.Combine(t.Path, "profiles", "work", "cache2")],
            expanded);
    }

    [Fact]
    public void RuleProvider_ReturnsUniqueIds()
    {
        var rules = CleanerRuleProvider.GetRules();
        Assert.NotEmpty(rules);
        Assert.Equal(rules.Count, rules.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public async Task DeletionService_RefusesTrashWhenUnsupported()
    {
        using var t = new TempDir();
        var file = t.File("keep.txt", 10);

        var result = await new DeletionService(new NoTrash()).DeleteAsync([file], DeleteMode.Trash);

        Assert.Single(result.Failures);
        Assert.True(File.Exists(file));
    }

    private sealed class NoTrash : ITrashService
    {
        public bool IsSupported => false;

        public Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

public class CleanerPathGuardTests
{
    [Fact]
    public void Accepts_SpecificFolder()
    {
        using var t = new TempDir();
        Assert.Null(CleanerPathGuard.Validate(t.Dir("cache")));
    }

    [Fact]
    public void Rejects_MissingFolder_AndBlank()
    {
        Assert.NotNull(CleanerPathGuard.Validate(""));
        Assert.NotNull(CleanerPathGuard.Validate(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid())));
    }

    [Fact]
    public void Rejects_DriveRoot_Home_AndSystemFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.NotNull(CleanerPathGuard.Validate(Path.GetPathRoot(home)));
        Assert.NotNull(CleanerPathGuard.Validate(home));
        Assert.NotNull(CleanerPathGuard.Validate(home + Path.DirectorySeparatorChar));

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (Directory.Exists(documents)) Assert.NotNull(CleanerPathGuard.Validate(documents));

        if (OperatingSystem.IsWindows())
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Assert.NotNull(CleanerPathGuard.Validate(Path.Combine(windows, "System32")));
        }
        else
        {
            Assert.NotNull(CleanerPathGuard.Validate("/usr/share"));
        }
    }

    [Fact]
    public void CustomLocation_BecomesRule()
    {
        using var t = new TempDir();
        var loc = new CleanerLocation { Name = "Game logs", Paths = [t.Path], MinAgeDays = 7, IncludeSubfolders = false };

        var rule = Assert.IsType<PathRule>(loc.ToRule());

        Assert.True(rule.IsCustom);
        Assert.Equal(CleanerRuleProvider.Custom, rule.Category);
        Assert.Equal(TimeSpan.FromDays(7), rule.MinAge);
        Assert.False(rule.Recursive);
        Assert.StartsWith(CleanerRuleProvider.CustomPrefix, rule.Id);
    }

    [Fact]
    public void PresetEdits_KeepIdAndBehaviour()
    {
        using var t = new TempDir();
        var preset = new PathRule
        {
            Id = "x", Category = "System", Name = "Thumbs", Roots = ["/nowhere"], SearchPattern = "*.db",
            RequiresAdmin = true, EnabledByDefault = false,
        };

        var edited = preset.WithEdits(new CleanerLocation { Name = "My thumbs", Paths = [t.Path], MinAgeDays = 2 });

        Assert.Equal("x", edited.Id);
        Assert.Equal("*.db", edited.SearchPattern);
        Assert.True(edited.RequiresAdmin);
        Assert.False(edited.EnabledByDefault);
        Assert.True(edited.IsEdited);
        Assert.Equal([t.Path], edited.Roots);
        Assert.Equal("My thumbs", edited.Name);
    }

    [Fact]
    public void ValidateAll_TrustsPresetDefaults_ButChecksNewPaths()
    {
        var windowsTemp = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp")
            : "/usr/share";

        Assert.NotNull(CleanerPathGuard.ValidateAll([windowsTemp]));
        Assert.Null(CleanerPathGuard.ValidateAll([windowsTemp], trusted: [windowsTemp]));
        Assert.NotNull(CleanerPathGuard.ValidateAll([]));
    }

    [Fact]
    public void ValidateAll_RejectsWildcardsThatMatchProtectedFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.NotNull(CleanerPathGuard.ValidateAll([Path.Combine(home, "*")]));

        using var t = new TempDir();
        t.Dir("p1/cache");
        t.Dir("p2/cache");
        Assert.Null(CleanerPathGuard.ValidateAll([Path.Combine(t.Path, "*", "cache")]));
    }

    [Fact]
    public void Downloads_Preset_IsOffByDefault()
    {
        var downloads = Assert.Single(CleanerRuleProvider.GetRules(), r => r.Id == "user.downloads");
        Assert.False(downloads.EnabledByDefault);
    }
}
