// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    internal static class VersionCommandHelpers
    {
        /// <summary>The vault that backs up <paramref name="path"/>, or the one named / the only one.</summary>
        public static VaultConfig VaultFor(AppConfig config, string? name, string path)
        {
            if (name != null) return VaultAccess.SelectOne(config, name);
            string full = PathMap.Normalize(path);
            return config.Vaults.Where(v => v.Sources.Any(s => PathMap.IsUnder(full, PathMap.Normalize(s)))).OrderByDescending(v => v.Enabled).FirstOrDefault()
                   ?? throw new CliException($"'{full}' is not in a backed-up folder. Add one with 'parallel backup add <FOLDER>'.");
        }

        public static void PrintErrors(IReadOnlyList<EngineError> errors, string what)
        {
            if (errors.Count == 0) return;
            AnsiConsole.MarkupLine($"[yellow]{errors.Count:N0} item(s) {what}:[/]");
            foreach (EngineError e in errors.Take(20)) AnsiConsole.MarkupLine($"  [yellow]{Markup.Escape(e.Path)}[/]: {Markup.Escape(e.Message)}");
            if (errors.Count > 20) AnsiConsole.MarkupLine($"  [grey]... and {errors.Count - 20:N0} more (see the log)[/]");
        }
    }

    // ----- Restore points -----

    public sealed class PointCreateSettings : VaultSettings
    {
        [CommandArgument(0, "[NAME]")]
        [Description("A name, for example \"Before Windows update\". Default: the date and time.")]
        public string? Name { get; init; }
    }

    [Description("Saves everything the vault backs up, as it is now, as a restore point. Restore points are never removed by the retention policy.")]
    public sealed class PointCreateCommand(AppConfig config) : AsyncCommand<PointCreateSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, PointCreateSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            if (vault.Sources.Count == 0) throw new CliException($"Vault '{vault.Name}' has no folders to back up. Add one with 'parallel backup add <FOLDER>'.");
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            string name = string.IsNullOrWhiteSpace(s.Name) ? $"Restore point {DateTime.Now:g}" : s.Name.Trim();

            ConsoleProgress progress = new(false);
            BackupResult result = await progress.RunAsync("Creating restore point", () => VaultJobs.CreateRestorePointAsync(repo, vault, config.Ignore, name, progress, ct));
            AnsiConsole.MarkupLine($"[green]Restore point[/] [bold]{Markup.Escape(name)}[/] ({result.SnapshotId[..8]}): {result.Snapshot.Summary.Files:N0} files, {Format.Bytes(result.Snapshot.Summary.Bytes)}.");
            VersionCommandHelpers.PrintErrors(result.Errors, "could not be read and kept their previous version");
            return result.Errors.Count == 0 ? 0 : 3;
        }
    }

    [Description("Lists restore points.")]
    public sealed class PointListCommand(AppConfig config) : AsyncCommand<VaultSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, VaultSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            List<(string Id, Snapshot Snapshot)> points = (await repo.LoadSnapshotsAsync(ct)).Where(p => p.Snapshot.IsRestorePoint).ToList();
            if (points.Count == 0)
            {
                AnsiConsole.MarkupLine("No restore points yet. Create one with [bold]parallel point create \"Before update\"[/].");
                return 0;
            }

            Grid table = Grids.Create("ID", "Name", "Time", "Host", ">Files", ">Size");
            foreach ((string id, Snapshot p) in points)
                table.AddRow(id[..8], Markup.Escape(p.Name ?? ""), p.Time.ToLocalTime().ToString("g"), Markup.Escape(p.Host), p.Summary.Files.ToString("N0"), Format.Bytes(p.Summary.Bytes));
            AnsiConsole.Write(table);
            return 0;
        }
    }

    public sealed class PointDeleteSettings : VaultSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Restore point ID (or prefix), from 'parallel point list'.")]
        public string Id { get; init; } = string.Empty;
    }

    [Description("Deletes a restore point. Its data stays until 'parallel prune' if nothing else uses it.")]
    public sealed class PointDeleteCommand(AppConfig config) : AsyncCommand<PointDeleteSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, PointDeleteSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            (string id, Snapshot point) = await repo.FindSnapshotAsync(s.Id, ct) ?? throw new CliException($"No restore point matches '{s.Id}'.");
            if (!point.IsRestorePoint) throw new CliException($"{id[..8]} is not a restore point. Remove ordinary snapshots with 'parallel snapshots forget'.");
            await SnapshotOperations.ForgetAsync(repo, [id], ct);
            AnsiConsole.MarkupLine($"Deleted restore point [bold]{Markup.Escape(point.Name ?? id[..8])}[/].");
            return 0;
        }
    }

    // ----- Rollback -----

    public sealed class RollbackSettings : SnapshotPickSettings
    {
        [CommandOption("-p|--path <PATH>")]
        [Description("Only roll back these folders or files (repeatable). Default: everything the snapshot backed up.")]
        public string[] Paths { get; init; } = [];

        [CommandOption("--dry-run")]
        [Description("Only show what would change.")]
        public bool DryRun { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Do not ask for confirmation.")]
        public bool Yes { get; init; }
    }

    [Description("Puts folders back exactly as they were at a restore point or earlier time: changed files are restored and files that did not exist then go to the trash. A restore point of the current state is made first.")]
    public sealed class RollbackCommand(AppConfig config) : AsyncCommand<RollbackSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, RollbackSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            (string id, Snapshot snapshot) = await SnapshotPicker.PickAsync(repo, s, ct, s.Paths);
            if (!SnapshotPaths.IsNative(SnapshotPaths.OsOf(snapshot))) throw new CliException("That snapshot is from another operating system; use 'parallel restore --target' instead.");
            string label = snapshot.IsRestorePoint ? $"restore point \"{snapshot.Name}\" ({snapshot.Time.ToLocalTime():g})" : $"snapshot {id[..8]} ({snapshot.Time.ToLocalTime():g})";

            (RestoreResult preview, _) = await VaultJobs.RollbackAsync(repo, vault, config.Ignore, snapshot, s.Paths, dryRun: true, null, ct);
            AnsiConsole.MarkupLine($"Rolling back to {Markup.Escape(label)}:");
            AnsiConsole.MarkupLine($"  {preview.Restored - preview.WouldReplace.Count:N0} file(s) brought back, {preview.WouldReplace.Count:N0} replaced by their earlier version, " +
                                   $"{preview.Removed.Count:N0} item(s) moved to the trash.");
            foreach (string removed in preview.Removed.Take(s.DryRun ? 100 : 10)) AnsiConsole.MarkupLine($"  [grey]remove {Markup.Escape(removed)}[/]");
            if (s.DryRun) return 0;
            if (preview.Restored == 0 && preview.Removed.Count == 0)
            {
                AnsiConsole.MarkupLine("[green]Already matches; nothing to do.[/]");
                return 0;
            }

            if (!s.Yes && !Console.IsInputRedirected && !AnsiConsole.Confirm("Roll back now? A restore point of the current state is made first.", false)) return 1;

            ConsoleProgress progress = new(false);
            (RestoreResult result, string? safety) = await progress.RunAsync("Rolling back", () => VaultJobs.RollbackAsync(repo, vault, config.Ignore, snapshot, s.Paths, dryRun: false, progress, ct));
            AnsiConsole.MarkupLine($"[green]Rolled back.[/] {result.Restored:N0} file(s) restored, {result.Removed.Count:N0} item(s) moved to the trash.");
            if (safety != null) AnsiConsole.MarkupLine($"[grey]Undo with: parallel rollback {safety[..8]}{(s.Paths.Length > 0 ? " " + string.Join(" ", s.Paths.Select(p => $"--path \"{p}\"")) : "")}[/]");
            VersionCommandHelpers.PrintErrors(result.Errors, "could not be rolled back");
            return result.Errors.Count == 0 ? 0 : 3;
        }
    }

    // ----- Online-only -----

    public sealed class OffloadSettings : VaultSettings
    {
        [CommandArgument(0, "<PATH>")]
        [Description("Files or folders inside a backed-up folder.")]
        public string[] Paths { get; init; } = [];

        [CommandOption("--delete-from-vault")]
        [Description("Instead: stop keeping these freed-up items (they are no longer on this computer). Older versions expire with the retention policy.")]
        public bool DeleteFromVault { get; init; }
    }

    [Description("Frees up space: keeps files only in the vault and removes them from this computer, after backing them up and verifying the stored copy.")]
    public sealed class OffloadCommand(AppConfig config) : AsyncCommand<OffloadSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, OffloadSettings s, CancellationToken ct)
        {
            if (s.Paths.Length == 0) throw new CliException("Name at least one file or folder.");
            VaultConfig vault = VersionCommandHelpers.VaultFor(config, s.Vault, s.Paths[0]);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            BackupOptions options = VaultJobs.BackupOptionsFor(vault, config.Ignore);

            if (s.DeleteFromVault)
            {
                int removed = await Offload.DeleteFromVaultAsync(repo, options, s.Paths, ct);
                AnsiConsole.MarkupLine(removed == 0 ? "Nothing to do: only freed-up items that are not on this computer can be removed." : $"No longer keeping {removed:N0} item(s).");
                return 0;
            }

            OffloadResult result = await AnsiConsole.Status().StartAsync("Backing up, verifying and freeing up space...", _ => Offload.FreeUpAsync(repo, options, s.Paths, ct));
            AnsiConsole.MarkupLine($"[green]Freed {Format.Bytes(result.Bytes)}[/] ({result.Freed.Count:N0} file(s)). Get them back with [bold]parallel download <PATH>[/].");
            VersionCommandHelpers.PrintErrors(result.Kept, "were kept on this computer");
            return result.Kept.Count == 0 ? 0 : 3;
        }
    }

    public sealed class DownloadSettings : VaultSettings
    {
        [CommandArgument(0, "<PATH>")]
        [Description("Freed-up files or folders to bring back.")]
        public string[] Paths { get; init; } = [];
    }

    [Description("Brings freed-up (online-only) files back onto this computer.")]
    public sealed class DownloadCommand(AppConfig config) : AsyncCommand<DownloadSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, DownloadSettings s, CancellationToken ct)
        {
            if (s.Paths.Length == 0) throw new CliException("Name at least one file or folder.");
            VaultConfig vault = VersionCommandHelpers.VaultFor(config, s.Vault, s.Paths[0]);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            ConsoleProgress progress = new(false);
            RestoreResult result = await progress.RunAsync("Downloading", () => Offload.DownloadAsync(repo, VaultJobs.BackupOptionsFor(vault, config.Ignore), s.Paths, progress, ct));
            AnsiConsole.MarkupLine($"[green]Downloaded[/] {result.Restored:N0} file(s), {Format.Bytes(result.Bytes)}." + (result.Skipped > 0 ? $" {result.Skipped:N0} already on this computer." : ""));
            VersionCommandHelpers.PrintErrors(result.Errors, "could not be downloaded");
            return result.Errors.Count == 0 ? 0 : 3;
        }
    }
}
