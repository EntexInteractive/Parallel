using Parallel.Core.Files.Scanning;

namespace Parallel.Core.Files.Treemap;

public readonly record struct TreemapTile(FsNode Node, RectD Rect);

public sealed class TreemapLayout
{
    /// <summary>Tiles that are drawn as solid blocks (files, plus directories whose children were too small).</summary>
    public List<TreemapTile> Leaves { get; } = [];

    /// <summary>Directories that were subdivided, parents before children.</summary>
    public List<TreemapTile> Directories { get; } = [];

    /// <summary>Rectangle of every node that was laid out.</summary>
    public Dictionary<FsNode, RectD> Bounds { get; } = [];

    public FsNode? HitTest(double x, double y)
    {
        foreach (var tile in Leaves)
            if (tile.Rect.Contains(x, y)) return tile.Node;
        return null;
    }

    /// <summary>Bounds of the node, or of its nearest ancestor that was laid out.</summary>
    public RectD? FindBounds(FsNode node)
    {
        for (var n = node; n is not null; n = n.Parent)
            if (Bounds.TryGetValue(n, out var r)) return r;
        return null;
    }
}

public static class TreemapBuilder
{
    public static TreemapLayout Build(FsNode root, RectD bounds, double minArea = 3)
    {
        var layout = new TreemapLayout();
        if (root.Size <= 0 || bounds.Width <= 0 || bounds.Height <= 0) return layout;

        var stack = new Stack<(FsNode Node, RectD Rect)>();
        stack.Push((root, bounds));
        var kids = new List<FsNode>();
        var weights = new List<double>();

        while (stack.TryPop(out var item))
        {
            var (node, rect) = item;
            layout.Bounds[node] = rect;

            if (!node.IsDirectory)
            {
                layout.Leaves.Add(new TreemapTile(node, rect));
                continue;
            }

            kids.Clear();
            weights.Clear();
            foreach (var child in node.Children)
            {
                if (child.Size <= 0) continue;
                kids.Add(child);
                weights.Add(child.Size);
            }

            if (kids.Count == 0)
            {
                layout.Leaves.Add(new TreemapTile(node, rect));
                continue;
            }

            layout.Directories.Add(new TreemapTile(node, rect));
            var rects = SquarifiedTreemap.Layout(weights, rect);
            for (int i = 0; i < rects.Length; i++)
                if (rects[i].Area >= minArea) stack.Push((kids[i], rects[i]));
        }

        return layout;
    }
}
