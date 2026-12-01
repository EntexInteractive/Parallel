using Parallel.Core.Files.Operations;

namespace Parallel.Tests.Files;

public class OperationsTests
{
    private static ConflictResolver Always(ConflictResolution r) => _ => Task.FromResult(r);

    [Fact]
    public async Task Copy_CopiesFilesAndFolders()
    {
        using var t = new TempDir();
        var file = t.File("src/a.txt", 10);
        var folder = t.Dir("src/folder");
        t.File("src/folder/inner/b.txt", 20);
        var dest = t.Dir("dest");

        var result = await new FileOperations().CopyAsync([file, folder], dest, Always(ConflictResolution.Cancel));

        Assert.Empty(result.Failures);
        Assert.True(File.Exists(Path.Combine(dest, "a.txt")));
        Assert.Equal(20, new FileInfo(Path.Combine(dest, "folder", "inner", "b.txt")).Length);
        Assert.True(File.Exists(file)); // source untouched
    }

    [Theory]
    [InlineData(ConflictResolution.Skip, 5, "a.txt")]
    [InlineData(ConflictResolution.Overwrite, 10, "a.txt")]
    [InlineData(ConflictResolution.KeepBoth, 5, "a (2).txt", "a.txt")]
    public async Task Copy_HandlesConflicts(ConflictResolution resolution, int expectedSize, params string[] expectedFiles)
    {
        using var t = new TempDir();
        var src = t.File("src/a.txt", 10);
        var dest = t.Dir("dest");
        t.File("dest/a.txt", 5);

        await new FileOperations().CopyAsync([src], dest, Always(resolution));

        Assert.Equal(expectedFiles, Directory.GetFiles(dest).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(expectedSize, new FileInfo(Path.Combine(dest, "a.txt")).Length);
    }

    [Fact]
    public async Task Copy_IntoSameFolder_CreatesNumberedCopy()
    {
        using var t = new TempDir();
        var src = t.File("a.txt", 10);

        var result = await new FileOperations().CopyAsync([src], t.Path, Always(ConflictResolution.Cancel));

        Assert.Equal([t.Combine("a (2).txt")], result.Completed);
    }

    [Fact]
    public async Task Move_MovesAndRemovesSource()
    {
        using var t = new TempDir();
        var folder = t.Dir("src/folder");
        t.File("src/folder/x.bin", 30);
        var dest = t.Dir("dest");

        var result = await new FileOperations().MoveAsync([folder], dest, Always(ConflictResolution.Cancel));

        Assert.Empty(result.Failures);
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(dest, "folder", "x.bin")));
    }

    [Fact]
    public async Task Move_FolderIntoItself_Fails()
    {
        using var t = new TempDir();
        var folder = t.Dir("folder");
        var inner = t.Dir("folder/inner");

        var result = await new FileOperations().MoveAsync([folder], inner, Always(ConflictResolution.Cancel));

        Assert.Single(result.Failures);
        Assert.True(Directory.Exists(inner));
    }

    [Fact]
    public void Rename_And_CreateDirectory()
    {
        using var t = new TempDir();
        var ops = new FileOperations();
        var file = t.File("old.txt", 1);

        var renamed = ops.Rename(file, "new.txt");
        Assert.True(File.Exists(renamed));
        Assert.Throws<ArgumentException>(() => ops.Rename(renamed, "bad/name"));

        var first = ops.CreateDirectory(t.Path);
        var second = ops.CreateDirectory(t.Path);
        Assert.Equal("New folder", Path.GetFileName(first));
        Assert.Equal("New folder (2)", Path.GetFileName(second));
    }

    [Fact]
    public async Task FreedesktopTrash_MovesItemAndWritesTrashInfo()
    {
        using var t = new TempDir();
        var file = t.File("docs/report.txt", 10);
        t.File("docs2/report.txt", 10);
        var trashDir = t.Combine("Trash");
        var trash = new FreedesktopTrashService(trashDir, sameVolume: (_, _) => true,
            now: () => new DateTime(2026, 11, 27, 13, 5, 0));

        var result = await trash.MoveToTrashAsync([file, t.Combine("docs2/report.txt")]);

        Assert.Equal(2, result.Deleted.Count);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(Path.Combine(trash.FilesDirectory, "report.txt")));
        Assert.True(File.Exists(Path.Combine(trash.FilesDirectory, "report.2.txt")));
        var info = File.ReadAllText(Path.Combine(trash.InfoDirectory, "report.txt.trashinfo"));
        Assert.StartsWith("[Trash Info]\n", info);
        Assert.Contains("DeletionDate=2026-11-27T13:05:00", info);
    }

    [Fact]
    public void TrashInfo_EncodesPath()
    {
        var info = FreedesktopTrashService.BuildTrashInfo("/home/me/My File#1.txt", new DateTime(2026, 1, 2, 3, 4, 5));
        Assert.Equal("[Trash Info]\nPath=/home/me/My%20File%231.txt\nDeletionDate=2026-01-02T03:04:05\n", info);
    }
}
