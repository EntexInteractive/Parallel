// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Backends;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    [Description("Shows how big a vault is: what your snapshots hold, what is stored, and how full the drive is.")]
    public sealed class StatsCommand(AppConfig config) : AsyncCommand<VaultSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, VaultSettings s, CancellationToken ct)
        {
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                await ShowAsync(vault, repo, ct);
                AnsiConsole.WriteLine();
            }

            return 0;
        }

        private static async Task ShowAsync(VaultConfig vault, Repository repo, CancellationToken ct)
        {
            List<(string Id, Snapshot Snapshot)> snapshots = await repo.LoadSnapshotsAsync(ct);

            // What is actually in storage, per folder.
            Dictionary<FileKind, (long Count, long Bytes)> stored = new();
            HashSet<string> packFiles = new(StringComparer.Ordinal);
            long leftoverBytes = 0;
            foreach (FileKind kind in new[] { FileKind.Pack, FileKind.Index, FileKind.Snapshot, FileKind.Key, FileKind.Lock })
            {
                long count = 0, bytes = 0;
                await foreach (BackendEntry entry in repo.Backend.ListAsync(kind, ct))
                {
                    count++;
                    bytes += entry.Size;
                    if (kind == FileKind.Pack && !repo.Index.HasPack(entry.Name)) leftoverBytes += entry.Size;
                }

                stored[kind] = (count, bytes);
            }

            long storedTotal = stored.Values.Sum(v => v.Bytes);

            // Unique content, counting each blob once even if an interrupted backup stored it twice.
            long uniqueRaw = 0, uniqueStored = 0;
            foreach (PackEntry pack in repo.Index.Packs)
            {
                foreach (BlobEntry blob in pack.Blobs)
                {
                    if (!repo.Index.TryGet(blob.Type, blob.Id, out BlobLocation location) || location.PackId != pack.Id) continue;
                    uniqueRaw += blob.RawLength;
                    uniqueStored += blob.Length;
                }
            }

            long allSnapshotsBytes = snapshots.Sum(x => x.Snapshot.Summary.Bytes);

            // The newest snapshot of each machine and source set: what a full restore of everything current would take.
            List<(string Id, Snapshot Snapshot)> latest = snapshots
                .GroupBy(x => x.Snapshot.Host.ToUpperInvariant() + "\n" + string.Join("\n", x.Snapshot.Paths.OrderBy(p => p, StringComparer.Ordinal)))
                .Select(g => g.MaxBy(x => x.Snapshot.Time))
                .OrderBy(x => x.Snapshot.Host, StringComparer.OrdinalIgnoreCase)
                .ToList();

            AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(vault.Name)}[/] [grey]({repo.Config.Id[..8]})[/]").LeftJustified());
            Grid grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(3)).AddColumn();
            grid.AddRow("Storage", $"{vault.Type}: {Markup.Escape(vault.Describe())}");
            grid.AddRow("Created", repo.Config.Created.ToLocalTime().ToString("g"));

            if (snapshots.Count == 0)
            {
                grid.AddRow("Snapshots", "none yet");
            }
            else
            {
                int hosts = snapshots.Select(x => x.Snapshot.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                DateTimeOffset oldest = snapshots.Min(x => x.Snapshot.Time), newest = snapshots.Max(x => x.Snapshot.Time);
                grid.AddRow("Snapshots", $"{snapshots.Count:N0} from {hosts:N0} machine(s), {oldest.ToLocalTime():g} to {newest.ToLocalTime():g}");
                grid.AddRow("Latest backups", $"{Format.Bytes(latest.Sum(x => x.Snapshot.Summary.Bytes))} in {latest.Sum(x => x.Snapshot.Summary.Files):N0} files [grey](newest snapshot of each machine and folder set)[/]");
                grid.AddRow("All snapshots", $"{Format.Bytes(allSnapshotsBytes)} [grey](restoring every snapshot separately)[/]");
            }

            grid.AddRow("Unique data", $"{Format.Bytes(uniqueRaw)} [grey]before compression[/]");
            grid.AddRow("Vault size", $"[bold]{Format.Bytes(storedTotal)}[/] [grey](data {Format.Bytes(stored[FileKind.Pack].Bytes)} in {stored[FileKind.Pack].Count:N0} packs, " +
                                      $"index {Format.Bytes(stored[FileKind.Index].Bytes)}, snapshots {Format.Bytes(stored[FileKind.Snapshot].Bytes)})[/]");

            if (uniqueRaw > 0 && allSnapshotsBytes > 0)
            {
                double dedupe = (double)allSnapshotsBytes / uniqueRaw;
                double compression = uniqueStored > 0 ? (double)uniqueRaw / uniqueStored : 1;
                double overall = storedTotal > 0 ? (double)allSnapshotsBytes / storedTotal : 0;
                grid.AddRow("Space saving", $"{overall:0.#}x [grey](dedupe {dedupe:0.#}x, compression {compression:0.##}x)[/]");
            }

            if (leftoverBytes > 0)
            {
                grid.AddRow("Leftovers", $"[yellow]{Format.Bytes(leftoverBytes)}[/] from interrupted backups; [bold]parallel prune[/] frees it");
            }

            if (vault.Type == VaultType.Local && FindDrive(vault.Path) is DriveInfo drive)
            {
                long total = drive.TotalSize, free = drive.AvailableFreeSpace, used = total - drive.TotalFreeSpace;
                grid.AddRow($"Drive {Markup.Escape(drive.Name)}", $"{Format.Bytes(used)} of {Format.Bytes(total)} used ({Percent(used, total)}), {Format.Bytes(free)} free ({Percent(free, total)})");
                grid.AddRow("Vault share", $"{Percent(storedTotal, total)} of the drive");
                AnsiConsole.Write(grid);
                double Share(long part) => total > 0 ? 100.0 * Math.Max(0, part) / total : 0;
                AnsiConsole.Write(new BreakdownChart().Width(Math.Min(80, AnsiConsole.Profile.Width - 2))
                    .UseValueFormatter((value, culture) => value is > 0 and < 0.1 ? "<0.1%" : value.ToString("0.0", culture) + "%")
                    .AddItem("Vault", Share(storedTotal), Color.Green)
                    .AddItem("Other files", Share(used - storedTotal), Color.Grey)
                    .AddItem("Free", Share(drive.TotalFreeSpace), Color.Grey23));
            }
            else
            {
                AnsiConsole.Write(grid);
            }

            if (latest.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[bold]Latest snapshot per machine[/]");
                Grid table = Grids.Create("Machine", "OS", "Backs up", ">Snapshots", "Latest", ">Files", ">Size");
                foreach ((string id, Snapshot snapshot) in latest)
                {
                    int count = snapshots.Count(x => x.Snapshot.Host.Equals(snapshot.Host, StringComparison.OrdinalIgnoreCase) && x.Snapshot.Paths.SequenceEqual(snapshot.Paths));
                    table.AddRow(Markup.Escape(snapshot.Host), SnapshotPaths.DisplayName(SnapshotPaths.OsOf(snapshot)), Markup.Escape(Grids.DescribePaths(snapshot.Paths)), $"{count:N0}",
                        $"{snapshot.Time.ToLocalTime():g}", $"{snapshot.Summary.Files:N0}", Format.Bytes(snapshot.Summary.Bytes));
                }

                AnsiConsole.Write(table);
            }
        }

        private static string Percent(long part, long total)
        {
            if (total <= 0) return "?";
            double percent = 100.0 * part / total;
            return percent is > 0 and < 0.1 ? "<0.1%" : $"{percent:0.0}%";
        }

        /// <summary>The mounted drive that holds <paramref name="path"/> (the longest matching mount point, so it also works on Linux and macOS).</summary>
        private static DriveInfo? FindDrive(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return DriveInfo.GetDrives()
                    .Where(d => d.IsReady && full.StartsWith(d.RootDirectory.FullName, comparison))
                    .MaxBy(d => d.RootDirectory.FullName.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }
}
