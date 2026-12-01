// Copyright 2026 Entex Interactive

using System.ComponentModel;
using System.Security.Cryptography;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;
using Tree = Parallel.Core.Model.Tree;

namespace Parallel.Cli.Commands
{
    public sealed class PruneSettings : VaultSettings
    {
        [CommandOption("--dry-run")]
        [Description("Only show what would be removed.")]
        public bool DryRun { get; init; }
    }

    [Description("Frees space by deleting data that no snapshot uses. Never touches data a snapshot still needs.")]
    public sealed class PruneCommand(AppConfig config) : AsyncCommand<PruneSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, PruneSettings s, CancellationToken ct)
        {
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                AnsiConsole.MarkupLine($"[bold]{Markup.Escape(vault.Name)}[/]");
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                await RunAsync(repo, s.DryRun, ct);
            }

            return 0;
        }

        public static async Task RunAsync(Repository repo, bool dryRun, CancellationToken ct)
        {
            ConsoleProgress progress = new(false);
            PruneResult r = await progress.RunAsync(dryRun ? "Planning prune" : "Pruning", () => new PruneEngine(repo, new PruneOptions { DryRun = dryRun, Progress = progress }).RunAsync(ct));
            string verb = dryRun ? "Would free" : "Freed";
            AnsiConsole.MarkupLine($"{r.Snapshots:N0} snapshot(s) use {r.UsedBlobs:N0} blobs. {verb} {Format.Bytes(r.BytesFreed)}: " +
                                   $"{r.PacksDeleted:N0} unused packs, {r.PacksRepacked:N0} repacked ({Format.Bytes(r.BytesRepacked)} copied), {r.OrphanPacks:N0} left by interrupted backups.");
        }
    }

    public sealed class CheckSettings : VaultSettings
    {
        [CommandOption("--read-data")]
        [Description("Download and verify all stored data, not only the structure.")]
        public bool ReadData { get; init; }

        [CommandOption("--subset <PERCENT>")]
        [Description("With --read-data: verify a random percentage of the data (for example 10).")]
        public double? Subset { get; init; }
    }

    [Description("Verifies the vault. Reports problems; never changes anything.")]
    public sealed class CheckCommand(AppConfig config) : AsyncCommand<CheckSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, CheckSettings s, CancellationToken ct)
        {
            int exit = 0;
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                AnsiConsole.MarkupLine($"[bold]{Markup.Escape(vault.Name)}[/]");
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                ConsoleProgress progress = new(false);
                CheckOptions options = new() { ReadData = s.ReadData || s.Subset != null, SubsetPercent = s.Subset ?? 100, Progress = progress };
                CheckResult r = await progress.RunAsync("Checking", () => new CheckEngine(repo, options).RunAsync(ct));

                string read = options.ReadData ? $", read and verified {r.PacksRead:N0} packs" : " (structure only; add --read-data to verify the data itself)";
                AnsiConsole.MarkupLine($"{r.Snapshots:N0} snapshots, {r.Trees:N0} folder listings, {r.DataBlobs:N0} data chunks, {r.Packs:N0} packs{read}.");
                if (r.Ok)
                {
                    AnsiConsole.MarkupLine("[green]No problems found.[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine($"[red]{r.Errors.Count:N0} problem(s) found.[/] Snapshots that use the damaged data cannot be fully restored. Nothing was changed; keep a second vault for anything you cannot lose.");
                    exit = 3;
                }
            }

            return exit;
        }
    }

    public sealed class HistorySettings : VaultSettings
    {
        [CommandArgument(0, "<FILE>")]
        [Description("The file's path as it was on the machine that backed it up, e.g. C:\\Users\\me\\notes.txt or /home/me/notes.txt.")]
        public string File { get; init; } = string.Empty;

        [CommandOption("--host <HOST>")]
        [Description("Only snapshots of this machine (default: all machines).")]
        public string? Host { get; init; }
    }

    [Description("Shows every stored version of a file or folder: when it changed, was deleted or was freed up.")]
    public sealed class HistoryCommand(AppConfig config) : AsyncCommand<HistorySettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, HistorySettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);

            FileHistoryResult history = await FileHistory.GetVersionsAsync(repo, s.File, s.Host, ct);
            foreach (string warning in history.Warnings) AnsiConsole.MarkupLineInterpolated($"[yellow]{warning}[/]");
            if (history.Versions.Count == 0) throw new CliException($"'{s.File}' is not in any snapshot.");

            Grid table = Grids.Create(">Version", "What", "Modified", ">Size", "From", "Until", "Snapshot", "Restore points");
            foreach (FileVersion v in history.Versions)
            {
                string modified = v.Node == null ? "" : new DateTime(v.Node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                string size = v.Node is { Type: NodeType.File } ? Format.Bytes(v.Node.Size) : "";
                table.AddRow(v.Number.ToString(), v.Kind.ToString(), modified, size,
                    v.FirstSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), v.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    v.SnapshotId[..8], string.Join(", ", v.RestorePoints));
            }

            AnsiConsole.Write(table);
            AnsiConsole.MarkupLine("[grey]Restore a version with: parallel restore <SNAPSHOT> --path \"<file>\" [[--target <folder>]][/]");
            return 0;
        }
    }

    public sealed class DuplicatesSettings : CommandSettings
    {
        [CommandArgument(0, "<FOLDER>")]
        public string Folder { get; init; } = string.Empty;
    }

    [Description("Finds files with identical content in a folder (read-only).")]
    public sealed class DuplicatesCommand : AsyncCommand<DuplicatesSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, DuplicatesSettings s, CancellationToken ct)
        {
            string root = Path.GetFullPath(s.Folder);
            if (!Directory.Exists(root)) throw new CliException($"Folder not found: {root}");

            EnumerationOptions options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            List<IGrouping<long, FileInfo>> sameSize = new DirectoryInfo(root).EnumerateFiles("*", options).Where(f => f.Length > 0).GroupBy(f => f.Length).Where(g => g.Count() > 1).ToList();

            List<(string Hash, List<FileInfo> Files)> groups = new();
            await AnsiConsole.Status().StartAsync("Hashing candidates...", async _ =>
            {
                foreach (IGrouping<long, FileInfo> group in sameSize)
                {
                    Dictionary<string, List<FileInfo>> byHash = new();
                    foreach (FileInfo file in group)
                    {
                        try
                        {
                            await using FileStream stream = file.OpenRead();
                            string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                            if (!byHash.TryGetValue(hash, out List<FileInfo>? list)) byHash[hash] = list = new();
                            list.Add(file);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Skip unreadable files.
                        }
                    }

                    groups.AddRange(byHash.Where(kv => kv.Value.Count > 1).Select(kv => (kv.Key, kv.Value)));
                }
            });

            long wasted = 0;
            foreach ((string _, List<FileInfo> files) in groups.OrderByDescending(g => g.Files[0].Length * (g.Files.Count - 1)))
            {
                wasted += files[0].Length * (files.Count - 1);
                AnsiConsole.MarkupLine($"[bold]{Format.Bytes(files[0].Length)}[/] x {files.Count}");
                foreach (FileInfo f in files) AnsiConsole.MarkupLine($"  {Markup.Escape(f.FullName)}");
            }

            AnsiConsole.MarkupLine($"{groups.Count:N0} sets of duplicates, {Format.Bytes(wasted)} could be reclaimed. Nothing was changed.");
            return 0;
        }
    }

    [Description("Removes lock files left behind by crashed processes.")]
    public sealed class UnlockCommand(AppConfig config) : AsyncCommand<VaultSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, VaultSettings s, CancellationToken ct)
        {
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                int removed = await VaultLock.RemoveStaleAsync(repo, ct);
                AnsiConsole.MarkupLine($"{Markup.Escape(vault.Name)}: removed {removed} stale lock(s).");
            }

            return 0;
        }
    }
}
