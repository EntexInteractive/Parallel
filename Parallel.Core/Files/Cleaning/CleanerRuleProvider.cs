namespace Parallel.Core.Files.Cleaning;

/// <summary>The built-in cleaning rules for the current operating system.</summary>
public static class CleanerRuleProvider
{
    public const string System = "System";
    public const string Browsers = "Browsers";
    public const string Developer = "Developer caches";
    public const string Custom = "Custom";
    public const string Files = "Files";
    public const string CustomPrefix = "custom.";

    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    public static IReadOnlyList<CleanerRule> GetRules()
    {
        var rules = new List<CleanerRule>();
        if (OperatingSystem.IsWindows()) AddWindows(rules);
        else if (OperatingSystem.IsMacOS()) AddMac(rules);
        else AddLinux(rules);

        rules.Add(new PathRule
        {
            Id = "user.downloads", Category = Files, Name = "Old downloads",
            Description = "Files in your Downloads folder that haven't been modified for 30 days.",
            Roots = [Path.Combine(Home, "Downloads")], MinAge = TimeSpan.FromDays(30), EnabledByDefault = false,
        });

        AddBrowsers(rules);
        AddDeveloper(rules);
        return rules;
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string XdgCache =>
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } c ? c : Path.Combine(Home, ".cache");

    private static void AddWindows(List<CleanerRule> rules)
    {
        if (!OperatingSystem.IsWindows()) return;
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        rules.Add(new PathRule
        {
            Id = "win.user-temp", Category = System, Name = "User temporary files",
            Description = "Files in your temp folder that haven't been modified for 24 hours.",
            Roots = [Path.GetTempPath()], MinAge = OneDay,
        });
        rules.Add(new PathRule
        {
            Id = "win.system-temp", Category = System, Name = "Windows temporary files",
            Description = @"Files in C:\Windows\Temp older than 24 hours.",
            Roots = [Path.Combine(windir, "Temp")], MinAge = OneDay, RequiresAdmin = true,
        });
        rules.Add(new PathRule
        {
            Id = "win.thumbcache", Category = System, Name = "Thumbnail & icon cache",
            Description = "Explorer thumbnail databases. Windows rebuilds them; files in use are skipped.",
            Roots = [Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer")],
            SearchPattern = "*cache_*.db", Recursive = false, RemoveEmptyDirectories = false,
        });
        rules.Add(new PathRule
        {
            Id = "win.crashdumps", Category = System, Name = "Crash dumps",
            Description = "Memory dumps written when applications crash.",
            Roots = [Path.Combine(LocalAppData, "CrashDumps")],
        });
        rules.Add(new PathRule
        {
            Id = "win.wer", Category = System, Name = "Windows Error Reporting",
            Description = "Archived and queued error reports.",
            Roots =
            [
                Path.Combine(LocalAppData, "Microsoft", "Windows", "WER"),
                Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"),
                Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"),
            ],
            RequiresAdmin = true,
        });
        rules.Add(new WindowsRecycleBinRule
        {
            Id = "win.recyclebin", Category = System, Name = "Recycle Bin",
            Description = "Permanently empties the Recycle Bin on all drives.",
            AlwaysPermanent = true, EnabledByDefault = false,
        });
    }

    private static void AddMac(List<CleanerRule> rules)
    {
        var library = Path.Combine(Home, "Library");
        rules.Add(new PathRule
        {
            Id = "mac.user-caches", Category = System, Name = "User caches",
            Description = "~/Library/Caches. Applications recreate these as needed.",
            Roots = [Path.Combine(library, "Caches")], MinAge = OneDay,
        });
        rules.Add(new PathRule
        {
            Id = "mac.user-logs", Category = System, Name = "User logs",
            Description = "~/Library/Logs older than 24 hours.",
            Roots = [Path.Combine(library, "Logs")], MinAge = OneDay,
        });
        rules.Add(new PathRule
        {
            Id = "mac.temp", Category = System, Name = "Temporary files",
            Description = "Your per-user temp folder, files older than 24 hours.",
            Roots = [Path.GetTempPath()], MinAge = OneDay,
        });
        rules.Add(new PathRule
        {
            Id = "mac.trash", Category = System, Name = "Trash",
            Description = "Permanently empties ~/.Trash (may require Full Disk Access).",
            Roots = [Path.Combine(Home, ".Trash")], AlwaysPermanent = true, EnabledByDefault = false,
        });
    }

    private static void AddLinux(List<CleanerRule> rules)
    {
        rules.Add(new PathRule
        {
            Id = "linux.thumbnails", Category = System, Name = "Thumbnail cache",
            Description = "Thumbnails generated by file managers.",
            Roots = [Path.Combine(XdgCache, "thumbnails")],
        });
        rules.Add(new PathRule
        {
            Id = "linux.user-cache", Category = System, Name = "User cache (~/.cache)",
            Description = "Application caches older than 24 hours. Applications recreate these as needed.",
            Roots = [XdgCache], MinAge = OneDay,
        });
        rules.Add(new PathRule
        {
            Id = "linux.tmp", Category = System, Name = "Temporary files",
            Description = "Your files in /tmp older than 24 hours.",
            Roots = [Path.GetTempPath()], MinAge = OneDay,
        });
        var trash = Operations.FreedesktopTrashService.DefaultTrashDirectory();
        rules.Add(new PathRule
        {
            Id = "linux.trash", Category = System, Name = "Trash",
            Description = "Permanently empties your trash.",
            Roots = [Path.Combine(trash, "files"), Path.Combine(trash, "info")],
            AlwaysPermanent = true, EnabledByDefault = false,
        });
    }

    private static void AddBrowsers(List<CleanerRule> rules)
    {
        // Chromium-based browsers share the same profile layout.
        (string Id, string Name, string Windows, string Mac, string Linux)[] chromium =
        [
            ("chrome", "Google Chrome", @"Google\Chrome\User Data", "Google/Chrome", "google-chrome"),
            ("edge", "Microsoft Edge", @"Microsoft\Edge\User Data", "Microsoft Edge", "microsoft-edge"),
            ("brave", "Brave", @"BraveSoftware\Brave-Browser\User Data", "BraveSoftware/Brave-Browser", "BraveSoftware/Brave-Browser"),
            ("vivaldi", "Vivaldi", @"Vivaldi\User Data", "Vivaldi", "vivaldi"),
        ];

        foreach (var b in chromium)
        {
            IReadOnlyList<string> roots;
            if (OperatingSystem.IsWindows())
            {
                var data = Path.Combine(LocalAppData, b.Windows);
                roots =
                [
                    Path.Combine(data, "*", "Cache"),
                    Path.Combine(data, "*", "Code Cache"),
                    Path.Combine(data, "*", "GPUCache"),
                    Path.Combine(data, "*", "Service Worker", "CacheStorage"),
                ];
            }
            else if (OperatingSystem.IsMacOS())
            {
                roots = [Path.Combine(Home, "Library", "Caches", b.Mac)];
            }
            else
            {
                roots = [Path.Combine(XdgCache, b.Linux)];
            }

            rules.Add(new PathRule
            {
                Id = $"browser.{b.Id}", Category = Browsers, Name = $"{b.Name} cache",
                Description = $"Cached web content for {b.Name}. Close the browser first for best results.",
                Roots = roots,
            });
        }

        IReadOnlyList<string> firefox = OperatingSystem.IsWindows()
            ? [Path.Combine(LocalAppData, "Mozilla", "Firefox", "Profiles", "*", "cache2")]
            : OperatingSystem.IsMacOS()
                ? [Path.Combine(Home, "Library", "Caches", "Firefox", "Profiles", "*", "cache2")]
                : [Path.Combine(XdgCache, "mozilla", "firefox", "*", "cache2")];
        rules.Add(new PathRule
        {
            Id = "browser.firefox", Category = Browsers, Name = "Firefox cache",
            Description = "Cached web content for Firefox. Close the browser first for best results.",
            Roots = firefox,
        });
    }

    private static void AddDeveloper(List<CleanerRule> rules)
    {
        bool win = OperatingSystem.IsWindows(), mac = OperatingSystem.IsMacOS();
        var localShare = Path.Combine(Home, ".local", "share");

        rules.Add(new PathRule
        {
            Id = "dev.npm", Category = Developer, Name = "npm cache",
            Description = "Downloaded npm packages. npm re-downloads them when needed.",
            Roots = [win ? Path.Combine(LocalAppData, "npm-cache") : Path.Combine(Home, ".npm", "_cacache")],
            EnabledByDefault = false,
        });
        rules.Add(new PathRule
        {
            Id = "dev.nuget-http", Category = Developer, Name = "NuGet HTTP cache",
            Description = "Cached NuGet feed responses and packages (not the global packages folder).",
            Roots = [win ? Path.Combine(LocalAppData, "NuGet", "v3-cache") : Path.Combine(localShare, "NuGet", "v3-cache")],
            EnabledByDefault = false,
        });
        rules.Add(new PathRule
        {
            Id = "dev.pip", Category = Developer, Name = "pip cache",
            Description = "Downloaded Python wheels and sources.",
            Roots =
            [
                win ? Path.Combine(LocalAppData, "pip", "Cache")
                    : mac ? Path.Combine(Home, "Library", "Caches", "pip")
                        : Path.Combine(XdgCache, "pip"),
            ],
            EnabledByDefault = false,
        });
        rules.Add(new PathRule
        {
            Id = "dev.gradle", Category = Developer, Name = "Gradle caches",
            Description = "Gradle dependency and build caches.",
            Roots = [Path.Combine(Home, ".gradle", "caches")],
            EnabledByDefault = false,
        });
    }
}
