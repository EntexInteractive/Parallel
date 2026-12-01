using Parallel.Core.Files.Duplicates;

namespace Parallel.Tests.Files;

public class DuplicateFinderTests
{
    private static byte[] Random(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task Finds_ExactDuplicates_AndIgnoresSameSizeDifferentContent()
    {
        using var t = new TempDir();
        var small = Random(5000, 1);
        t.File("a/small1.bin", small);
        t.File("b/small2.bin", small);
        t.File("c/small3.bin", small);
        t.File("a/same-size-different.bin", Random(5000, 2));

        // Large files that only differ in the middle: the quick hash matches, the full hash must not.
        var large = Random(400_000, 3);
        var largeChanged = (byte[])large.Clone();
        largeChanged[200_000] ^= 0xFF;
        t.File("a/large1.bin", large);
        t.File("b/large2.bin", large);
        t.File("c/large-middle-changed.bin", largeChanged);

        t.File("unique.bin", Random(777, 4));

        var groups = await new DuplicateFinder().FindAsync([t.Path]);

        Assert.Equal(2, groups.Count);
        var largeGroup = groups[0]; // sorted by wasted bytes
        Assert.Equal(400_000, largeGroup.FileSize);
        Assert.Equal(["large1.bin", "large2.bin"], largeGroup.Files.Select(f => Path.GetFileName(f.Path)).Order());

        var smallGroup = groups[1];
        Assert.Equal(3, smallGroup.Files.Count);
        Assert.Equal(10_000, smallGroup.WastedBytes);
    }

    [Fact]
    public async Task OverlappingRoots_DoNotReportAFileAsItsOwnDuplicate()
    {
        using var t = new TempDir();
        t.File("sub/only.bin", Random(1000, 5));

        var groups = await new DuplicateFinder().FindAsync([t.Path, t.Combine("sub")]);

        Assert.Empty(groups);
    }

    [Fact]
    public async Task MinSize_FiltersSmallFiles()
    {
        using var t = new TempDir();
        t.File("x1.bin", 100);
        t.File("x2.bin", 100);

        var groups = await new DuplicateFinder().FindAsync([t.Path], new DuplicateOptions { MinSize = 101 });

        Assert.Empty(groups);
    }
}
