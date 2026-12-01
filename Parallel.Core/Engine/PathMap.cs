// Copyright 2026 Entex Interactive

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Converts between absolute paths and the component lists stored in snapshot trees.
    /// <para>Windows paths start with the volume ("C:" or "\\server\share"); Unix paths start below "/".</para>
    /// </summary>
    public static class PathMap
    {
        public static StringComparison Comparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        public static StringComparer Comparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        /// <summary>Returns a full path without a trailing separator (except for a root).</summary>
        public static string Normalize(string path)
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? string.Empty;
            if (full.Length > root.Length) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }

        public static List<string> ToComponents(string fullPath)
        {
            string normalized = Normalize(fullPath);
            string root = Path.GetPathRoot(normalized) ?? string.Empty;
            List<string> parts = new();

            string rootName = root.TrimEnd('\\', '/');
            if (rootName.Length > 0) parts.Add(rootName);

            parts.AddRange(normalized[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
            return parts;
        }

        /// <summary>Rebuilds an absolute path for the current OS from stored components.</summary>
        public static string FromComponents(IReadOnlyList<string> parts)
        {
            if (parts.Count == 0) return OperatingSystem.IsWindows() ? throw new InvalidOperationException("Empty path.") : "/";

            if (IsWindowsRoot(parts[0]))
            {
                if (!OperatingSystem.IsWindows()) throw new InvalidOperationException($"Snapshot path '{string.Join('\\', parts)}' is a Windows path; use --target to restore it on this system.");
                return parts[0] + "\\" + string.Join('\\', parts.Skip(1));
            }

            if (OperatingSystem.IsWindows()) throw new InvalidOperationException($"Snapshot path '/{string.Join('/', parts)}' is a Unix path; use --target to restore it on this system.");
            return "/" + string.Join('/', parts);
        }

        /// <summary>Makes a stored component safe to use as a folder name under a restore target.</summary>
        public static string Sanitize(string component)
        {
            string s = component.Replace(":", string.Empty).Replace('\\', '_').Replace('/', '_').Trim('_');
            return s.Length == 0 ? "root" : s;
        }

        public static bool IsWindowsRoot(string component) =>
            (component.Length == 2 && component[1] == ':' && char.IsLetter(component[0])) || component.StartsWith(@"\\", StringComparison.Ordinal);

        /// <summary>True if <paramref name="path"/> equals <paramref name="root"/> or lies below it.</summary>
        public static bool IsUnder(string path, string root)
        {
            if (path.Equals(root, Comparison)) return true;
            if (!path.StartsWith(root, Comparison)) return false;
            char last = root[^1];
            if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar) return true;
            char next = path[root.Length];
            return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
        }
    }
}
