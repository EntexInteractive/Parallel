namespace Parallel.Core.Files.Scanning;

public sealed record ExtensionStat(string Extension, long Bytes, long Count);

public static class ExtensionStats
{
    /// <summary>Totals per file extension (lower-case, including the dot; empty for none), largest first.</summary>
    public static IReadOnlyList<ExtensionStat> Compute(FsNode root)
    {
        var totals = new Dictionary<string, (long Bytes, long Count)>(StringComparer.Ordinal);
        var stack = new Stack<FsNode>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            if (node.IsDirectory)
            {
                foreach (var child in node.Children) stack.Push(child);
                continue;
            }

            var ext = node.Extension;
            totals.TryGetValue(ext, out var t);
            totals[ext] = (t.Bytes + node.Size, t.Count + 1);
        }

        return totals
            .Select(kv => new ExtensionStat(kv.Key, kv.Value.Bytes, kv.Value.Count))
            .OrderByDescending(s => s.Bytes)
            .ToList();
    }
}
