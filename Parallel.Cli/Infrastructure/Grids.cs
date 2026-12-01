// Copyright 2026 Entex Interactive

using Spectre.Console;

namespace Parallel.Cli.Infrastructure
{
    /// <summary>
    /// Borderless column layouts (Spectre grids) used instead of tables.
    /// </summary>
    public static class Grids
    {
        /// <summary>
        /// A grid with a grey header row. A header starting with '&gt;' makes that column right-aligned (the '&gt;' is not shown).
        /// </summary>
        public static Grid Create(params string[] headers)
        {
            Grid grid = new();
            foreach (string header in headers)
            {
                GridColumn column = new GridColumn().PadRight(2);
                if (header.StartsWith('>')) column.RightAligned();
                grid.AddColumn(column);
            }

            grid.AddRow(headers.Select(h => $"[grey]{Markup.Escape(h.TrimStart('>'))}[/]").ToArray());
            return grid;
        }

        /// <summary>Folder names of a snapshot's paths, for example "Documents, Pictures +3 more".</summary>
        public static string DescribePaths(IReadOnlyList<string> paths)
        {
            static string Leaf(string path)
            {
                string trimmed = path.TrimEnd('\\', '/');
                int cut = trimmed.LastIndexOfAny(['\\', '/']);
                return cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : path;
            }

            List<string> names = paths.Select(Leaf).ToList();
            return names.Count <= 2 ? string.Join(", ", names) : $"{names[0]}, {names[1]} +{names.Count - 2} more";
        }
    }
}
