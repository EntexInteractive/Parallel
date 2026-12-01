namespace Parallel.Core.Files.Cleaning;

/// <summary>
/// An editable description of a folder-based cleaner item. Used both for the user's own locations and
/// for edits to built-in presets (stored in settings).
/// </summary>
public sealed class CleanerLocation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Folders to clean. Segments may contain '*' wildcards (e.g. browser profile folders).</summary>
    public List<string> Paths { get; set; } = [];

    /// <summary>Only clean files not modified for this many days (0 = everything).</summary>
    public double MinAgeDays { get; set; }

    public bool IncludeSubfolders { get; set; } = true;

    /// <summary>Rule id for a user-created location.</summary>
    public string RuleId => CleanerRuleProvider.CustomPrefix + Id;

    /// <summary>Creates the rule for a user-created location.</summary>
    public CleanerRule ToRule() => new PathRule
    {
        Id = RuleId,
        Category = CleanerRuleProvider.Custom,
        Name = Name,
        Description = string.IsNullOrWhiteSpace(Description) ? string.Join(", ", Paths) : Description,
        Roots = Paths.ToList(),
        MinAge = TimeSpan.FromDays(Math.Max(0, MinAgeDays)),
        Recursive = IncludeSubfolders,
        RemoveEmptyDirectories = IncludeSubfolders,
        IsCustom = true,
    };

    /// <summary>Snapshot of a rule's current settings, for pre-filling the edit dialog.</summary>
    public static CleanerLocation FromRule(PathRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        Description = rule.Description,
        Paths = rule.Roots.ToList(),
        MinAgeDays = rule.MinAge.TotalDays,
        IncludeSubfolders = rule.Recursive,
    };
}

/// <summary>
/// Stops cleaner locations from pointing at folders whose contents must never be bulk-deleted.
/// </summary>
public static class CleanerPathGuard
{
    /// <summary>
    /// Validates every folder of a location. Paths in <paramref name="trusted"/> (a preset's own defaults)
    /// are accepted as-is; wildcard paths are checked against every folder they currently match.
    /// </summary>
    /// <returns>An error message, or null when all folders are acceptable.</returns>
    public static string? ValidateAll(IEnumerable<string> paths, IEnumerable<string>? trusted = null)
    {
        var list = paths.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (list.Count == 0) return "Add at least one folder.";

        var trustedSet = new HashSet<string>((trusted ?? []).Select(Normalize), Operations.PathNames.Comparer);
        foreach (var path in list)
        {
            if (trustedSet.Contains(Normalize(path))) continue;

            if (path.Contains('*'))
            {
                foreach (var match in PathPattern.Expand(path))
                    if (Validate(match) is { } wildcardError)
                        return $"\"{path}\" matches \"{match}\": {wildcardError}";
                continue;
            }

            if (Validate(path) is { } error) return error;
        }

        return null;
    }

    /// <returns>An error message, or null when the folder is acceptable.</returns>
    public static string? Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Choose a folder.";

        string full;
        try
        {
            full = Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return $"\"{path}\" isn't a valid folder path.";
        }

        if (!Directory.Exists(full)) return $"\"{full}\" doesn't exist.";

        var root = System.IO.Path.GetPathRoot(full);
        if (root is not null && Same(full, root)) return "A whole drive can't be cleaned.";

        foreach (var folder in ExactProtected())
            if (Same(full, folder))
                return $"\"{full}\" holds personal or important files and can't be cleaned as a whole. Pick a more specific subfolder.";

        foreach (var folder in SystemProtected())
            if (Operations.PathNames.IsSameOrInside(full, folder))
                return $"Folders inside \"{folder}\" belong to the operating system or installed programs and can't be cleaned.";

        return null;
    }

    private static string Normalize(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Contains('*')) return System.IO.Path.TrimEndingDirectorySeparator(trimmed);
        return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(trimmed));
    }

    private static bool Same(string a, string b) =>
        string.Equals(System.IO.Path.TrimEndingDirectorySeparator(a), System.IO.Path.TrimEndingDirectorySeparator(b),
            Operations.PathNames.Comparison);

    // Folders that may not be cleaned themselves (their subfolders are fine, e.g. Downloads\Installers).
    private static IEnumerable<string> ExactProtected()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] folders =
        [
            home,
            System.IO.Path.Combine(home, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            System.IO.Path.Combine(home, "AppData"),
            System.IO.Path.Combine(home, "Library"),
            System.IO.Path.Combine(home, ".config"),
            System.IO.Path.Combine(home, ".local"),
            System.IO.Path.Combine(home, ".ssh"),
            "/home", "/Users", "/var", "/opt", "/srv", "/mnt", "/media", "/Volumes",
        ];
        return folders.Where(f => !string.IsNullOrEmpty(f));
    }

    // System folders where nothing inside may be cleaned.
    private static IEnumerable<string> SystemProtected()
    {
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
        };
        if (!OperatingSystem.IsWindows())
            folders.AddRange(["/bin", "/sbin", "/usr", "/etc", "/lib", "/lib64", "/boot", "/System", "/Applications", "/Library", "/private/etc"]);
        return folders.Where(f => !string.IsNullOrEmpty(f));
    }
}
