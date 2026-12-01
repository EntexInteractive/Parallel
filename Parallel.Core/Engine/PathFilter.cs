// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// <see cref="Excludes"/> applied to whole paths: an item is excluded when it matches a rule itself or lies inside an excluded folder.
    /// Folder results are cached, so checking many files below the same folders stays cheap. Thread-safe.
    /// </summary>
    public sealed class PathFilter
    {
        private readonly Excludes _excludes;
        private readonly ConcurrentDictionary<string, bool> _folders = new(PathMap.Comparer);

        public PathFilter(IEnumerable<string> patterns)
        {
            _excludes = new Excludes(patterns);
        }

        public static PathFilter None { get; } = new([]);

        public bool IsEmpty => _excludes.IsEmpty;

        public bool IsExcluded(string fullPath, bool isDirectory)
        {
            if (_excludes.IsEmpty) return false;
            if (isDirectory) return IsFolderExcluded(fullPath);
            return IsParentExcluded(fullPath) || _excludes.IsExcluded(fullPath, Path.GetFileName(fullPath), false);
        }

        /// <summary>Why an item is excluded: the matching rule and the path it matched (the item or a folder above it). Null if it is not.</summary>
        public (string Rule, string MatchedPath)? Explain(string fullPath, bool isDirectory)
        {
            if (_excludes.IsEmpty) return null;
            string? path = Path.TrimEndingDirectorySeparator(fullPath);
            bool dir = isDirectory;
            while (!string.IsNullOrEmpty(path))
            {
                string name = Path.GetFileName(path);
                if (name.Length > 0 && _excludes.Match(path, name, dir) is { } rule) return (rule, path);
                path = Path.GetDirectoryName(path);
                dir = true;
            }

            return null;
        }

        private bool IsParentExcluded(string path) => Path.GetDirectoryName(path) is { Length: > 0 } parent && IsFolderExcluded(parent);

        private bool IsFolderExcluded(string folder)
        {
            if (_folders.TryGetValue(folder, out bool known)) return known;
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            bool excluded = IsParentExcluded(Path.TrimEndingDirectorySeparator(folder)) || (name.Length > 0 && _excludes.IsExcluded(folder, name, true));
            if (_folders.Count > 100_000) _folders.Clear();
            _folders[folder] = excluded;
            return excluded;
        }
    }
}
