using Parallel.Core.Files.Scanning;

namespace Parallel.Tests.Files;

public class ScannerTests
{
    [Fact]
    public async Task Scan_AggregatesSizesAndCounts()
    {
        using var t = new TempDir();
        t.File("a.txt", 100);
        t.File("sub/b.bin", 2000);
        t.File("sub/deeper/c.bin", 3000);
        t.File("other/d.txt", 50);
        t.Dir("empty");

        var root = await new DirectoryScanner().ScanAsync(t.Path);

        Assert.Equal(5150, root.Size);
        Assert.Equal(4, root.FileCount);
        Assert.Equal(4, root.DirectoryCount); // sub, sub/deeper, other, empty

        // Children are sorted largest first.
        Assert.Equal(["sub", "a.txt", "other", "empty"], root.Children.Select(c => c.Name));
        var sub = root.Children[0];
        Assert.Equal(5000, sub.Size);
        Assert.Equal(Path.Combine(t.Path, "sub"), sub.FullPath);
    }

    [Fact]
    public async Task Scan_Cancellation_Throws()
    {
        using var t = new TempDir();
        for (int i = 0; i < 20; i++) t.File($"d{i}/f.txt", 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DirectoryScanner().ScanAsync(t.Path, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task RemoveFromTree_UpdatesAncestors()
    {
        using var t = new TempDir();
        t.File("x/y/big.bin", 1000);
        t.File("x/small.bin", 10);

        var root = await new DirectoryScanner().ScanAsync(t.Path);
        var y = root.Children[0].Children.Single(c => c.Name == "y");
        y.RemoveFromTree();

        Assert.Equal(10, root.Size);
        Assert.Equal(1, root.FileCount);
        Assert.Equal(1, root.DirectoryCount);
    }

    [Fact]
    public async Task ExtensionStats_GroupsByExtension()
    {
        using var t = new TempDir();
        t.File("a.TXT", 10);
        t.File("b.txt", 20);
        t.File("c.bin", 5);
        t.File("noext", 1);

        var stats = ExtensionStats.Compute(await new DirectoryScanner().ScanAsync(t.Path));

        Assert.Equal(new ExtensionStat(".txt", 30, 2), stats[0]);
        Assert.Equal(new ExtensionStat(".bin", 5, 1), stats[1]);
        Assert.Equal(new ExtensionStat("", 1, 1), stats[2]);
    }
}
