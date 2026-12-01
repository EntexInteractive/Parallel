// Copyright 2026 Entex Interactive

using System.Text;
using System.Text.RegularExpressions;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Exclude rules.
    /// <list type="bullet">
    /// <item><c>name/</c> excludes directories called <c>name</c> anywhere.</item>
    /// <item><c>*.tmp</c>, <c>desktop.ini</c> match file or directory names anywhere (* and ? wildcards).</item>
    /// <item>Absolute patterns (<c>/proc</c>, <c>C:\Temp\**\*.log</c>) match full paths; ** spans folders.</item>
    /// </list>
    /// </summary>
    public sealed class Excludes
    {
        private readonly List<(Regex Regex, bool DirOnly, bool FullPath, string Pattern)> _rules = new();

        public Excludes(IEnumerable<string> patterns)
        {
            RegexOptions options = RegexOptions.CultureInvariant | (OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase);
            foreach (string raw in patterns)
            {
                string pattern = raw.Trim();
                if (pattern.Length == 0 || pattern.StartsWith('#')) continue;

                bool dirOnly = pattern.EndsWith('/') || pattern.EndsWith('\\');
                if (dirOnly) pattern = pattern.TrimEnd('/', '\\');
                if (pattern.Length == 0) continue;

                string normalized = pattern.Replace('\\', '/');
                bool fullPath = Path.IsPathRooted(pattern) || normalized.StartsWith('/') || normalized.Contains('/');
                if (fullPath && !Path.IsPathRooted(pattern) && !normalized.StartsWith('/')) normalized = "**/" + normalized;

                _rules.Add((new Regex("^" + GlobToRegex(normalized) + "$", options), dirOnly, fullPath, raw.Trim()));
            }
        }

        /// <summary>True when there are no rules at all.</summary>
        public bool IsEmpty => _rules.Count == 0;

        public static IReadOnlyList<string> Defaults
        {
            get
            {
                List<string> list = ["*.parallel-tmp-*"];
                if (OperatingSystem.IsWindows())
                {
                    list.AddRange(["pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log.tmp", "System Volume Information/", "$Recycle.Bin/"]);
                }
                else if (OperatingSystem.IsMacOS())
                {
                    list.AddRange(["/dev", "/private/var/vm", "/Volumes", "/System/Volumes", ".Trashes/", ".Spotlight-V100/", ".fseventsd/", ".DS_Store"]);
                }
                else
                {
                    list.AddRange(["/proc", "/sys", "/dev", "/run", "/tmp", "/var/tmp", "/var/run", "/var/lock", "lost+found/", "/swapfile"]);
                }

                return list;
            }
        }

        public bool IsExcluded(string fullPath, string name, bool isDirectory) => Match(fullPath, name, isDirectory) != null;

        /// <summary>The first rule that excludes the item, as written, or null.</summary>
        public string? Match(string fullPath, string name, bool isDirectory)
        {
            string forward = fullPath.Replace('\\', '/');
            foreach ((Regex regex, bool dirOnly, bool full, string pattern) in _rules)
            {
                if (dirOnly && !isDirectory) continue;
                if (regex.IsMatch(full ? forward : name)) return pattern;
            }

            return null;
        }

        private static string GlobToRegex(string glob)
        {
            StringBuilder sb = new();
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    // "**/" matches zero or more folders.
                    bool slash = i + 2 < glob.Length && glob[i + 2] == '/';
                    sb.Append(slash ? "(?:.*/)?" : ".*");
                    i += slash ? 2 : 1;
                }
                else if (c == '*') sb.Append("[^/]*");
                else if (c == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(c.ToString()));
            }

            return sb.ToString();
        }
    }
}
