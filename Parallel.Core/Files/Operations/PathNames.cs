namespace Parallel.Core.Files.Operations;

public static class PathNames
{
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Returns <paramref name="desiredPath"/> or "name (2).ext", "name (3).ext"… if it already exists.</summary>
    public static string GetUniquePath(string desiredPath)
    {
        if (!PathExistence.Exists(desiredPath)) return desiredPath;

        var dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        var isDir = Directory.Exists(desiredPath);
        var name = Path.GetFileName(desiredPath);
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? string.Empty : Path.GetExtension(name);

        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!PathExistence.Exists(candidate)) return candidate;
        }
    }

    /// <summary>True when <paramref name="path"/> equals or is inside <paramref name="directory"/>.</summary>
    public static bool IsSameOrInside(string path, string directory)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var d = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(p, d, Comparison)) return true;
        return p.StartsWith(d + Path.DirectorySeparatorChar, Comparison);
    }

    public static bool IsValidFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        // Windows disallows these even though GetInvalidFileNameChars() on Unix doesn't list them.
        (!OperatingSystem.IsWindows() || !name.EndsWith('.') && !name.EndsWith(' '));
}
