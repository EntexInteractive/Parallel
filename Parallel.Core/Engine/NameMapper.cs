// Copyright 2026 Entex Interactive

using System.Text;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Chooses destination names for restored items so that nothing is lost when a snapshot is restored on a different file system:
    /// names Windows can't store are encoded, and names that differ only by case get a numbered suffix on case-insensitive destinations.
    /// </summary>
    public static class NameMapper
    {
        private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        private static bool IsInvalidOnWindows(char c) => c < 32 || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';

        private static string Encode(char c) => "%" + ((int)c).ToString("X2");

        /// <summary>Returns a name Windows can store. Valid names are returned unchanged.</summary>
        public static string ForWindows(string name)
        {
            bool trailing = name.EndsWith('.') || name.EndsWith(' ');
            if (trailing || name.Any(IsInvalidOnWindows))
            {
                StringBuilder sb = new(name.Length + 8);
                for (int i = 0; i < name.Length; i++)
                {
                    char c = name[i];
                    bool last = i == name.Length - 1;
                    sb.Append(IsInvalidOnWindows(c) || c == '%' || (last && c is '.' or ' ') ? Encode(c) : c.ToString());
                }

                name = sb.ToString();
            }

            int dot = name.IndexOf('.');
            string stem = dot < 0 ? name : name[..dot];
            if (Reserved.Contains(stem.TrimEnd(' '))) name = stem + "_" + (dot < 0 ? string.Empty : name[dot..]);
            return name;
        }

        /// <summary>
        /// Maps the names of one folder's entries to destination names, keeping them distinct.
        /// Entries that keep their own name win; the rest get " (2)", " (3)"... before the extension.
        /// </summary>
        public static string[] MapSiblings(IReadOnlyList<string> names, bool windowsRules, bool caseInsensitive)
        {
            StringComparer comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            string Key(string n) => caseInsensitive ? n.Normalize(NormalizationForm.FormC) : n;

            string[] mapped = names.Select(n => windowsRules ? ForWindows(n) : n).ToArray();
            string?[] result = new string?[names.Count];
            HashSet<string> used = new(comparer);

            // Pass 1: unchanged names first, then mapped ones, so a real "a (2)" is never pushed aside by a suffix.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    if (result[i] != null || (pass == 0) != (mapped[i] == names[i])) continue;
                    if (used.Add(Key(mapped[i]))) result[i] = mapped[i];
                }
            }

            for (int i = 0; i < names.Count; i++)
            {
                if (result[i] != null) continue;
                string name = mapped[i];
                int dot = name.LastIndexOf('.');
                if (dot <= 0) dot = name.Length;
                for (int n = 2; ; n++)
                {
                    string candidate = name[..dot] + $" ({n})" + name[dot..];
                    if (used.Add(Key(candidate)))
                    {
                        result[i] = candidate;
                        break;
                    }
                }
            }

            return result!;
        }
    }
}
