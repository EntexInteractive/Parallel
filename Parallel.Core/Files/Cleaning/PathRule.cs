using Parallel.Core.Files.Operations;

namespace Parallel.Core.Files.Cleaning;

/// <summary>
/// Cleans files below one or more folders. Root paths may contain '*' segments
/// (e.g. browser profile folders), which are expanded at run time.
/// </summary>
public sealed class PathRule : CleanerRule
{
    public required IReadOnlyList<string> Roots { get; init; }
    public string SearchPattern { get; init; } = "*";
    public bool Recursive { get; init; } = true;

    /// <summary>Only files not modified within this period are cleaned (protects files in use).</summary>
    public TimeSpan MinAge { get; init; } = TimeSpan.Zero;

    /// <summary>Remove folders that become empty after cleaning (never the root folders themselves).</summary>
    public bool RemoveEmptyDirectories { get; init; } = true;

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public override bool IsAvailable => ExpandedRoots().Any();

    /// <summary>A copy of this preset with the user's edits applied (behavioural flags are kept).</summary>
    public PathRule WithEdits(CleanerLocation edit) => new()
    {
        Id = Id,
        Category = Category,
        Name = string.IsNullOrWhiteSpace(edit.Name) ? Name : edit.Name,
        Description = edit.Description,
        Roots = edit.Paths.ToList(),
        SearchPattern = SearchPattern,
        Recursive = edit.IncludeSubfolders,
        MinAge = TimeSpan.FromDays(Math.Max(0, edit.MinAgeDays)),
        RemoveEmptyDirectories = RemoveEmptyDirectories && edit.IncludeSubfolders,
        RequiresAdmin = RequiresAdmin,
        EnabledByDefault = EnabledByDefault,
        AlwaysPermanent = AlwaysPermanent,
        Time = Time,
        IsEdited = true,
    };

    public IEnumerable<string> ExpandedRoots() =>
        Roots.SelectMany(PathPattern.Expand).Distinct(PathNames.Comparer);

    public override Task<IReadOnlyList<CleanItem>> FindAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<CleanItem>>(() =>
        {
            var cutoff = Time.GetUtcNow().UtcDateTime - MinAge;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = Recursive,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            var items = new List<CleanItem>();
            foreach (var root in ExpandedRoots())
            {
                IEnumerable<FileInfo> files;
                try { files = new DirectoryInfo(root).EnumerateFiles(SearchPattern, options); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (file.LastWriteTimeUtc <= cutoff)
                        items.Add(new CleanItem(file.FullName, file.Length));
                }
            }

            return items;
        }, cancellationToken);

    public override async Task<DeletionResult> CleanAsync(IReadOnlyList<CleanItem> items, DeletionService deletion,
        DeleteMode mode, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = await base.CleanAsync(items, deletion, mode, progress, cancellationToken).ConfigureAwait(false);
        if (RemoveEmptyDirectories)
            RemoveEmptyParents(result.Deleted, ExpandedRoots().ToList());
        return result;
    }

    /// <summary>Walks up from each deleted file and removes directories that are now empty.</summary>
    private static void RemoveEmptyParents(IEnumerable<string> deletedFiles, List<string> roots)
    {
        var candidates = new HashSet<string>(PathNames.Comparer);
        foreach (var file in deletedFiles)
            if (Path.GetDirectoryName(file) is { } dir) candidates.Add(dir);

        foreach (var start in candidates.OrderByDescending(d => d.Length))
        {
            for (var dir = start; dir is not null; dir = Path.GetDirectoryName(dir))
            {
                var root = roots.FirstOrDefault(r => PathNames.IsSameOrInside(dir, r));
                if (root is null || string.Equals(Path.TrimEndingDirectorySeparator(dir),
                        Path.TrimEndingDirectorySeparator(root), PathNames.Comparison))
                    break;

                try
                {
                    if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) break;
                    Directory.Delete(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break;
                }
            }
        }
    }
}

public static class PathPattern
{
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>Expands '*' wildcards in directory segments and returns the directories that exist.</summary>
    public static IEnumerable<string> Expand(string pattern)
    {
        int star = pattern.IndexOf('*');
        if (star < 0)
        {
            if (Directory.Exists(pattern)) yield return pattern;
            yield break;
        }

        int segStart = pattern.LastIndexOfAny(Separators, star) + 1;
        int segEnd = pattern.IndexOfAny(Separators, star);
        var parent = pattern[..Math.Max(0, segStart - 1)];
        var segment = segEnd < 0 ? pattern[segStart..] : pattern[segStart..segEnd];
        var rest = segEnd < 0 ? string.Empty : pattern[(segEnd + 1)..];
        if (parent.Length == 0 || !Directory.Exists(parent)) yield break;

        IEnumerable<string> matches;
        try
        {
            matches = Directory.EnumerateDirectories(parent, segment,
                new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var match in matches)
        foreach (var expanded in Expand(rest.Length == 0 ? match : Path.Combine(match, rest)))
            yield return expanded;
    }
}
