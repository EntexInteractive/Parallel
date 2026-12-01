// Copyright 2026 Entex Interactive

using Parallel.Core.Model;

namespace Parallel.Core.Engine
{
    /// <summary>The operating system a snapshot was made on.</summary>
    public enum SnapshotOs
    {
        Windows,
        Linux,
        MacOS,
    }

    /// <summary>
    /// Paths inside a snapshot, independent of the OS Parallel is running on.
    /// <para>A snapshot made on Windows stores components like ["C:", "Users", "me"]; one made on Linux stores ["home", "me"].
    /// These helpers let a user on any OS name paths the way the snapshot's own OS writes them.</para>
    /// </summary>
    public static class SnapshotPaths
    {
        public static SnapshotOs Current =>
            OperatingSystem.IsWindows() ? SnapshotOs.Windows : OperatingSystem.IsMacOS() ? SnapshotOs.MacOS : SnapshotOs.Linux;

        public static string ToName(SnapshotOs os) => os switch
        {
            SnapshotOs.Windows => "windows",
            SnapshotOs.MacOS => "macos",
            _ => "linux",
        };

        public static string DisplayName(SnapshotOs os) => os switch
        {
            SnapshotOs.Windows => "Windows",
            SnapshotOs.MacOS => "macOS",
            _ => "Linux",
        };

        /// <summary>The OS a snapshot came from: the recorded value, or inferred from its paths.</summary>
        public static SnapshotOs OsOf(Snapshot snapshot)
        {
            switch (snapshot.Os?.ToLowerInvariant())
            {
                case "windows": return SnapshotOs.Windows;
                case "linux": return SnapshotOs.Linux;
                case "macos": return SnapshotOs.MacOS;
            }

            return snapshot.Paths.Any(IsWindowsPath) ? SnapshotOs.Windows : SnapshotOs.Linux;
        }

        public static bool IsWindowsPath(string path) =>
            (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0])) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

        /// <summary>True if paths from <paramref name="os"/> can be written in place on the current system.</summary>
        public static bool IsNative(SnapshotOs os) => (os == SnapshotOs.Windows) == OperatingSystem.IsWindows();

        /// <summary>How names in a snapshot from <paramref name="os"/> compare (the file system it came from).</summary>
        public static StringComparison Comparison(SnapshotOs os) => os == SnapshotOs.Linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        public static StringComparer Comparer(SnapshotOs os) => os == SnapshotOs.Linux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        /// <summary>
        /// Splits a path written in the style of <paramref name="os"/> into snapshot components.
        /// Relative paths are only accepted for snapshots of the current OS.
        /// </summary>
        public static List<string> Parse(string input, SnapshotOs os)
        {
            if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Empty path.");
            if (IsNative(os) && (os == Current || input.StartsWith('/'))) return PathMap.ToComponents(input);

            List<string> parts = new();
            IEnumerable<string> rest;
            if (os == SnapshotOs.Windows)
            {
                string[] pieces = input.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
                if (input.Length >= 2 && input[1] == ':' && char.IsAsciiLetter(input[0]))
                {
                    parts.Add(char.ToUpperInvariant(input[0]) + ":");
                    rest = input[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
                }
                else if ((input.StartsWith(@"\\", StringComparison.Ordinal) || input.StartsWith("//", StringComparison.Ordinal)) && pieces.Length >= 2)
                {
                    parts.Add($@"\\{pieces[0]}\{pieces[1]}");
                    rest = pieces.Skip(2);
                }
                else
                {
                    throw new ArgumentException($"'{input}' is not a full Windows path. This snapshot is from Windows; write the path as it was there, for example C:\\Users\\me\\Documents.");
                }
            }
            else
            {
                if (!input.StartsWith('/')) throw new ArgumentException($"'{input}' is not a full path. This snapshot is from {DisplayName(os)}; write the path as it was there, for example /home/me/Documents.");
                rest = input.Split('/', StringSplitOptions.RemoveEmptyEntries);
            }

            int fixedCount = parts.Count;
            foreach (string piece in rest)
            {
                if (piece == ".") continue;
                if (piece == "..")
                {
                    if (parts.Count > fixedCount) parts.RemoveAt(parts.Count - 1);
                    continue;
                }

                parts.Add(piece);
            }

            return parts;
        }

        /// <summary>Writes snapshot components as a path in the style of <paramref name="os"/>.</summary>
        public static string Format(IReadOnlyList<string> parts, SnapshotOs os)
        {
            if (os != SnapshotOs.Windows) return "/" + string.Join('/', parts);
            if (parts.Count == 0) return @"\";
            return parts[0] + "\\" + string.Join('\\', parts.Skip(1));
        }

        /// <summary>True if <paramref name="prefix"/> equals the start of <paramref name="parts"/>.</summary>
        public static bool StartsWith(IReadOnlyList<string> parts, IReadOnlyList<string> prefix, StringComparison comparison)
        {
            if (prefix.Count > parts.Count) return false;
            for (int i = 0; i < prefix.Count; i++)
            {
                if (!parts[i].Equals(prefix[i], comparison)) return false;
            }

            return true;
        }

        /// <summary>Finds a child by name: exact match first, then using the snapshot OS's comparison.</summary>
        public static Node? FindChild(Tree tree, string name, SnapshotOs os) =>
            tree.Find(name) ?? tree.Nodes.FirstOrDefault(n => n.Name.Equals(name, Comparison(os)));
    }
}
