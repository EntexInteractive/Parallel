// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    public class SnapshotPickSettings : VaultSettings
    {
        [CommandArgument(0, "[SNAPSHOT]")]
        [Description("Snapshot ID (or prefix). Default: the latest snapshot of this machine.")]
        public string? Snapshot { get; init; }

        [CommandOption("--at|--before <TIME>")]
        [Description("Use the latest snapshot taken at or before this time, for example \"2026-03-01 18:00\".")]
        public DateTime? Before { get; init; }

        [CommandOption("--host <HOST>")]
        [Description("Pick snapshots made by this machine (default: this machine; '*' for any).")]
        public string? Host { get; init; }
    }

    public static class SnapshotPicker
    {
        /// <param name="paths">When given, only snapshots that backed up these paths (a snapshot made with 'sync --path' for another folder doesn't count).</param>
        public static async Task<(string Id, Snapshot Snapshot)> PickAsync(Repository repo, SnapshotPickSettings s, CancellationToken ct, IReadOnlyList<string>? paths = null)
        {
            if (!string.IsNullOrEmpty(s.Snapshot))
            {
                return await repo.FindSnapshotAsync(s.Snapshot, ct) ?? throw new CliException($"No snapshot matches '{s.Snapshot}'. See 'parallel snapshots list'.");
            }

            List<(string Id, Snapshot Snapshot)> all = await repo.LoadSnapshotsAsync(ct);
            string host = s.Host ?? Environment.MachineName;
            List<(string Id, Snapshot Snapshot)> Candidates(string h) => all
                .Where(x => h == "*" || x.Snapshot.Host.Equals(h, StringComparison.OrdinalIgnoreCase))
                .Where(x => s.Before == null || x.Snapshot.Time <= new DateTimeOffset(s.Before.Value))
                .Where(x => paths == null || paths.Count == 0 || paths.All(p => Covers(x.Snapshot, p)))
                .ToList();

            List<(string Id, Snapshot Snapshot)> candidates = Candidates(host);

            // A new or reinstalled machine has no snapshots of its own: offer the machines that do.
            if (candidates.Count == 0 && s.Host == null && all.Count > 0 && !Console.IsInputRedirected)
            {
                var hosts = all.GroupBy(x => x.Snapshot.Host, StringComparer.OrdinalIgnoreCase)
                    .Select(g => (Host: g.Key, Latest: g.Last().Snapshot, Count: g.Count()))
                    .OrderByDescending(h => h.Latest.Time)
                    .ToList();
                AnsiConsole.MarkupLine($"This machine ([bold]{Markup.Escape(Environment.MachineName)}[/]) has no backups in this vault yet.");
                host = AnsiConsole.Prompt(new SelectionPrompt<string>()
                    .Title("Which machine's backup do you want?")
                    .AddChoices(hosts.Select(h => h.Host))
                    .UseConverter(name =>
                    {
                        var h = hosts.First(x => x.Host == name);
                        return $"{Markup.Escape(name)} [grey]({SnapshotPaths.DisplayName(SnapshotPaths.OsOf(h.Latest))}, last backup {h.Latest.Time.ToLocalTime():g}, {h.Count} snapshot(s))[/]";
                    }));
                candidates = Candidates(host);
            }

            if (candidates.Count == 0)
            {
                string when = s.Before != null ? $" at or before {s.Before:g}" : string.Empty;
                List<string> others = all
                    .GroupBy(x => x.Snapshot.Host, StringComparer.OrdinalIgnoreCase)
                    .Select(g => $"  {g.Key} ({SnapshotPaths.DisplayName(SnapshotPaths.OsOf(g.Last().Snapshot))}, latest {g.Last().Snapshot.Time.ToLocalTime():g})")
                    .ToList();
                string hint = others.Count == 0
                    ? " The vault has no snapshots yet."
                    : $" Snapshots in this vault come from:\n{string.Join("\n", others)}\nPick one with --host <NAME>, or --host '*' for any machine.";
                throw new CliException($"No snapshot from host '{host}'{when}.{hint}");
            }

            return candidates[^1];
        }

        private static bool Covers(Snapshot snapshot, string path)
        {
            SnapshotOs os = SnapshotPaths.OsOf(snapshot);
            List<string> parts;
            try { parts = SnapshotPaths.Parse(path, os); }
            catch (ArgumentException) { return false; }

            StringComparison comparison = SnapshotPaths.Comparison(os);
            return snapshot.Paths.Any(source =>
            {
                try { return SnapshotPaths.StartsWith(parts, SnapshotPaths.Parse(source, os), comparison); }
                catch (ArgumentException) { return false; }
            });
        }
    }

    public sealed class RestoreSettings : SnapshotPickSettings
    {
        [CommandOption("-p|--path <PATH>")]
        [Description("Restore only these files or folders (repeatable). Default: everything in the snapshot.")]
        public string[] Paths { get; init; } = [];

        [CommandOption("--target <FOLDER>")]
        [Description("Restore into this folder instead of the original locations.")]
        public string? Target { get; init; }

        [CommandOption("--overwrite <MODE>")]
        [Description("What to do with existing files: if-changed (default), never, always.")]
        [DefaultValue("if-changed")]
        public string Overwrite { get; init; } = "if-changed";

        [CommandOption("--dry-run")]
        [Description("Only show what would be restored.")]
        public bool DryRun { get; init; }

        [CommandOption("--version <N>")]
        [Description("Restore version N of one --path, as numbered by 'parallel history'.")]
        public int? Version { get; init; }

        [CommandOption("--mirror")]
        [Description("Roll back: also move files that are not in the snapshot to the trash, so folders end up exactly as they were. See also 'parallel rollback'.")]
        public bool Mirror { get; init; }

        [CommandOption("--verbose")]
        public bool Verbose { get; init; }

        [CommandOption("--owner")]
        [Description("Restore file owners (uid/gid, as root) even for a snapshot from another machine.")]
        public bool Owner { get; init; }

        [CommandOption("--no-owner")]
        [Description("Never restore file owners.")]
        public bool NoOwner { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Do not ask for confirmation when restoring over original locations.")]
        public bool Yes { get; init; }

        public OverwriteMode Mode => Overwrite.ToLowerInvariant() switch
        {
            "if-changed" or "ifchanged" => OverwriteMode.IfChanged,
            "never" => OverwriteMode.Never,
            "always" => OverwriteMode.Always,
            _ => throw new CliException("--overwrite must be if-changed, never or always."),
        };
    }

    [Description("Restores files from a snapshot or one version of a file. Files are verified before they replace anything; nothing is deleted unless --mirror is given.")]
    public sealed class RestoreCommand(AppConfig config) : AsyncCommand<RestoreSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, RestoreSettings s, CancellationToken ct)
        {
            OverwriteMode mode = s.Mode;
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);

            (string id, Snapshot snapshot) = await PickAsync(repo, s, ct);
            SnapshotOs os = SnapshotPaths.OsOf(snapshot);
            AnsiConsole.MarkupLine($"Snapshot [bold]{id[..8]}[/] from {snapshot.Time.ToLocalTime():g} ({Markup.Escape(snapshot.Host)}, {SnapshotPaths.DisplayName(os)})");
            if (s.Target == null && !SnapshotPaths.IsNative(os))
                throw new CliException($"This snapshot was made on {SnapshotPaths.DisplayName(os)}, so its files can't go back to their original locations here. Add --target <FOLDER>.");
            if (s.Owner && s.NoOwner) throw new CliException("Use either --owner or --no-owner, not both.");

            string where = s.Target != null ? Path.GetFullPath(s.Target) : "the original locations";
            if (!s.DryRun && s.Target == null && mode != OverwriteMode.Never && !s.Yes && !Console.IsInputRedirected)
            {
                string what = s.Paths.Length > 0 ? string.Join(", ", s.Paths) : string.Join(", ", snapshot.Paths);
                if (!AnsiConsole.Confirm($"Restore {Markup.Escape(what)} to {where}? Changed files will be replaced by the snapshot version.", false)) return 1;
            }

            ConsoleProgress progress = new(s.Verbose || s.DryRun);
            RestoreOptions options = new()
            {
                Include = s.Paths, Target = s.Target, Overwrite = mode, DryRun = s.DryRun, Progress = progress,
                RestoreOwner = s.Owner ? true : s.NoOwner ? false : null,
                Mirror = s.Mirror, SkipOffloaded = s.Mirror,
                MirrorKeep = s.Mirror ? new PathFilter([.. Excludes.Defaults, .. config.ExcludesFor(vault)]) : null,
            };
            RestoreResult result = await progress.RunAsync(s.DryRun ? "Planning" : "Restoring", () => new RestoreEngine(repo, options).RunAsync(snapshot, ct));

            string verb = s.DryRun ? "Would restore" : "Restored";
            AnsiConsole.MarkupLine($"{verb} {result.Restored:N0} file(s), {Format.Bytes(result.Bytes)} to {Markup.Escape(where)}. " +
                                   $"{result.Unchanged:N0} already up to date, {result.Skipped:N0} skipped.");
            if (s.Mirror && result.Removed.Count > 0)
            {
                AnsiConsole.MarkupLine($"{(s.DryRun ? "Would move" : "Moved")} {result.Removed.Count:N0} item(s) that are not in the snapshot to the trash.");
                foreach (string removed in result.Removed.Take(s.DryRun ? 50 : 10)) AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(removed)}[/]");
            }

            if (result.Renamed.Count > 0)
            {
                AnsiConsole.MarkupLine($"[yellow]{result.Renamed.Count:N0} item(s) {(s.DryRun ? "would be" : "were")} stored under a different name, because this system can't hold the original name " +
                                       "(characters Windows doesn't allow, or names that differ only by upper/lower case):[/]");
                foreach ((string from, string to) in result.Renamed.Take(20)) AnsiConsole.MarkupLine($"  {Markup.Escape(from)} [grey]->[/] {Markup.Escape(to)}");
                if (result.Renamed.Count > 20) AnsiConsole.MarkupLine($"  [grey]... and {result.Renamed.Count - 20:N0} more (see the log)[/]");
            }

            if (result.Errors.Count == 0)
            {
                if (!s.DryRun) AnsiConsole.MarkupLine("[green]Restore complete.[/]");
                return 0;
            }

            AnsiConsole.MarkupLine($"[red]{result.Errors.Count:N0} item(s) could not be restored (existing files were left untouched):[/]");
            foreach (EngineError e in result.Errors.Take(20)) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(e.Path)}[/]: {Markup.Escape(e.Message)}");
            return 3;
        }

        private static async Task<(string Id, Snapshot Snapshot)> PickAsync(Repository repo, RestoreSettings s, CancellationToken ct)
        {
            if (s.Version is not { } number) return await SnapshotPicker.PickAsync(repo, s, ct, s.Paths);
            if (s.Paths.Length != 1) throw new CliException("--version needs exactly one --path.");
            if (!string.IsNullOrEmpty(s.Snapshot) || s.Before != null) throw new CliException("Use either --version or a snapshot / --at, not both.");

            string? host = s.Host == "*" ? null : s.Host ?? Environment.MachineName;
            FileHistoryResult history = await FileHistory.GetVersionsAsync(repo, s.Paths[0], host, ct);
            FileVersion version = history.Versions.FirstOrDefault(v => v.Number == number)
                                  ?? throw new CliException($"'{s.Paths[0]}' has no version {number}. See 'parallel history \"{s.Paths[0]}\"'.");
            if (!version.CanRestore) throw new CliException($"Version {number} records the deletion of '{s.Paths[0]}'; pick an earlier one.");
            return (version.SnapshotId, version.Snapshot);
        }
    }
}
