namespace Parallel.Core.Files.Scanning;

/// <summary>
/// A file or directory in a scanned tree. Only the name is stored per node; the full path is
/// rebuilt from the parent chain so that trees with millions of entries stay compact.
/// </summary>
public sealed class FsNode
{
    internal List<FsNode>? ChildList;

    public FsNode(string name, FsNode? parent, bool isDirectory)
    {
        Name = name;
        Parent = parent;
        IsDirectory = isDirectory;
    }

    public string Name { get; }
    public FsNode? Parent { get; private set; }
    public bool IsDirectory { get; }

    /// <summary>Size in bytes (aggregated for directories).</summary>
    public long Size { get; internal set; }

    /// <summary>Number of files in the subtree (1 for a file).</summary>
    public long FileCount { get; internal set; }

    /// <summary>Number of directories below this node (not counting itself).</summary>
    public long DirectoryCount { get; internal set; }

    public DateTime LastWriteUtc { get; internal set; }

    /// <summary>True when the directory could not be (fully) enumerated.</summary>
    public bool AccessDenied { get; internal set; }

    /// <summary>Children, sorted by size descending once the scan has completed.</summary>
    public IReadOnlyList<FsNode> Children => (IReadOnlyList<FsNode>?)ChildList ?? [];

    public string Extension => IsDirectory ? string.Empty : System.IO.Path.GetExtension(Name).ToLowerInvariant();

    public int Depth
    {
        get
        {
            int depth = 0;
            for (var n = Parent; n is not null; n = n.Parent) depth++;
            return depth;
        }
    }

    public string FullPath
    {
        get
        {
            if (Parent is null) return Name;
            var parts = new List<string>();
            for (var n = this; n is not null; n = n.Parent) parts.Add(n.Name);
            parts.Reverse();
            return System.IO.Path.Combine(parts.ToArray());
        }
    }

    public bool IsAncestorOf(FsNode other)
    {
        for (var n = other.Parent; n is not null; n = n.Parent)
            if (ReferenceEquals(n, this)) return true;
        return false;
    }

    /// <summary>Detaches this node from its parent and subtracts its totals from every ancestor.</summary>
    public void RemoveFromTree()
    {
        var parent = Parent ?? throw new InvalidOperationException("The root node cannot be removed.");
        parent.ChildList?.Remove(this);
        long dirs = IsDirectory ? 1 + DirectoryCount : 0;
        for (var a = parent; a is not null; a = a.Parent)
        {
            a.Size -= Size;
            a.FileCount -= FileCount;
            a.DirectoryCount -= dirs;
        }
        Parent = null;
    }

    public override string ToString() => FullPath;
}
