using Parallel.Core.Files.Scanning;
using Parallel.Core.Files.Treemap;

namespace Parallel.Tests.Files;

public class TreemapTests
{
    private const double Tolerance = 1e-6;

    [Theory]
    [InlineData(new double[] { 6, 6, 4, 3, 2, 2, 1 }, 600, 400)]
    [InlineData(new double[] { 1 }, 100, 50)]
    [InlineData(new double[] { 5, 1, 3, 9, 2 }, 50, 300)]
    [InlineData(new double[] { 1000, 1, 1, 1, 1, 1 }, 800, 600)]
    public void Layout_AreasAreProportionalAndInsideBounds(double[] weights, double w, double h)
    {
        var bounds = new RectD(10, 20, w, h);
        var rects = SquarifiedTreemap.Layout(weights, bounds);
        double total = weights.Sum();

        for (int i = 0; i < weights.Length; i++)
        {
            var r = rects[i];
            Assert.Equal(bounds.Area * weights[i] / total, r.Area, 3);
            Assert.True(r.X >= bounds.X - Tolerance && r.Y >= bounds.Y - Tolerance);
            Assert.True(r.Right <= bounds.Right + Tolerance && r.Bottom <= bounds.Bottom + Tolerance);
        }

        Assert.Equal(bounds.Area, rects.Sum(r => r.Area), 3);
    }

    [Fact]
    public void Layout_RectanglesDoNotOverlap()
    {
        double[] weights = [7, 5, 5, 3, 2, 1, 1, 1];
        var rects = SquarifiedTreemap.Layout(weights, new RectD(0, 0, 300, 200));

        for (int i = 0; i < rects.Length; i++)
        for (int j = i + 1; j < rects.Length; j++)
        {
            var a = rects[i];
            var b = rects[j];
            double ox = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
            double oy = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
            Assert.False(ox > Tolerance && oy > Tolerance, $"Rect {i} overlaps rect {j}");
        }
    }

    [Fact]
    public void Layout_IgnoresZeroWeights()
    {
        var rects = SquarifiedTreemap.Layout([0, 4, 0], new RectD(0, 0, 10, 10));
        Assert.Equal(0, rects[0].Area);
        Assert.Equal(100, rects[1].Area, 6);
        Assert.Equal(0, rects[2].Area);
    }

    [Fact]
    public async Task Builder_ProducesLeafPerFileAndHitTests()
    {
        using var t = new TempDir();
        t.File("big.bin", 7000);
        t.File("d/one.bin", 2000);
        t.File("d/two.bin", 1000);
        var root = await new DirectoryScanner().ScanAsync(t.Path);

        var layout = TreemapBuilder.Build(root, new RectD(0, 0, 200, 100));

        Assert.Equal(3, layout.Leaves.Count);
        Assert.Equal(20000 * 0.7, layout.Leaves.Single(l => l.Node.Name == "big.bin").Rect.Area, 3);
        var d = root.Children.Single(c => c.Name == "d");
        Assert.Contains(layout.Directories, x => ReferenceEquals(x.Node, d));

        var leaf = layout.Leaves[0];
        var hit = layout.HitTest(leaf.Rect.X + leaf.Rect.Width / 2, leaf.Rect.Y + leaf.Rect.Height / 2);
        Assert.Same(leaf.Node, hit);
    }
}
