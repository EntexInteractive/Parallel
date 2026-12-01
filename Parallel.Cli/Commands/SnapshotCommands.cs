// Copyright 2026 Entex Interactive

using System.ComponentModel;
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
    public sealed class SnapshotListSettings : VaultSettings
    {
        [CommandOption("--host <HOST>")]
        [Description("Only snapshots of this machine.")]
        public string? Host { get; init; }
    }

    [Description("Lists snapshots.")]
    public sealed class SnapshotListCommand(AppConfig config) : AsyncCommand<SnapshotListSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, SnapshotListSettings s, CancellationToken ct)
        {
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                List<(string Id, Snapshot Snapshot)> snapshots = (await repo.LoadSnapshotsAsync(ct))
                    .Where(x => s.Host == null || x.Snapshot.Host.Equals(s.Host, StringComparison.OrdinalIgnoreCase)).ToList();

                AnsiConsole.MarkupLine($"[bold]{Markup.Escape(vault.Name)}[/]");
                Grid table = Grids.Create("ID", "Time", "Host", "OS", "Backs up", ">Files", ">Size", ">Errors");
                foreach ((string id, Snapshot snap) in snapshots)
                {
                    table.AddRow(id[..8], snap.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), Markup.Escape(snap.Host), SnapshotPaths.DisplayName(SnapshotPaths.OsOf(snap)),
                        Markup.Escape(Grids.DescribePaths(snap.Paths)), snap.Summary.Files.ToString("N0"), Format.Bytes(snap.Summary.Bytes),
                        snap.Summary.Errors == 0 ? "" : $"[yellow]{snap.Summary.Errors:N0}[/]");
                }

                AnsiConsole.Write(table);
                AnsiConsole.MarkupLine($"[grey]{snapshots.Count:N0} snapshot(s)[/]");
            }

            return 0;
        }
    }

    public sealed class SnapshotShowSettings : SnapshotPickSettings
    {
        [CommandOption("-p|--path <PATH>")]
        [Description("Folder inside the snapshot to list.")]
        public string? Path { get; init; }

        [CommandOption("-r|--recursive")]
        public bool Recursive { get; init; }
    }

    [Description("Lists the files in a snapshot.")]
    public sealed class SnapshotShowCommand(AppConfig config) : AsyncCommand<SnapshotShowSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, SnapshotShowSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            (string id, Snapshot snapshot) = await SnapshotPicker.PickAsync(repo, s, ct);

            SnapshotOs os = SnapshotPaths.OsOf(snapshot);
            Tree tree = await repo.LoadTreeAsync(snapshot.Tree, ct);
            List<string> parts = [];
            if (s.Path != null)
            {
                List<string> wanted;
                try { wanted = SnapshotPaths.Parse(s.Path, os); }
                catch (ArgumentException ex) { throw new CliException(ex.Message); }

                foreach (string part in wanted)
                {
                    Node? node = SnapshotPaths.FindChild(tree, part, os);
                    if (node?.Subtree == null) throw new CliException($"'{s.Path}' is not a folder in snapshot {id[..8]}.");
                    parts.Add(node.Name);
                    tree = await repo.LoadTreeAsync(node.Subtree, ct);
                }
            }

            AnsiConsole.MarkupLine($"Snapshot [bold]{id[..8]}[/] from {snapshot.Time.ToLocalTime():g} ({Markup.Escape(snapshot.Host)}, {SnapshotPaths.DisplayName(os)})");
            await PrintAsync(repo, tree, parts, os, s.Recursive, ct);
            return 0;
        }

        private static async Task PrintAsync(Repository repo, Tree tree, List<string> parts, SnapshotOs os, bool recursive, CancellationToken ct)
        {
            foreach (Node node in tree.Nodes)
            {
                List<string> childParts = [.. parts, node.Name];
                string path = SnapshotPaths.Format(childParts, os);
                string stale = node.Extended?.ContainsKey(BackupEngine.StaleKey) == true ? " [yellow](previous version: could not be read)[/]" : "";
                string size = node.Type == NodeType.File ? Format.Bytes(node.Size) : node.Type == NodeType.Symlink ? $"-> {Markup.Escape(node.LinkTarget ?? "")}" : "";
                string time = new DateTime(node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                AnsiConsole.MarkupLine($"{node.Type.ToString()[0]} {time} {size,10} {Markup.Escape(path)}{(node.Type == NodeType.Directory && childParts.Count > 1 ? os == SnapshotOs.Windows ? "\\" : "/" : "")}{stale}");
                if (recursive && node.Subtree != null) await PrintAsync(repo, await repo.LoadTreeAsync(node.Subtree, ct), childParts, os, true, ct);
            }
        }
    }

    public sealed class ForgetSettings : VaultSettings
    {
        [CommandArgument(0, "[SNAPSHOTS]")]
        [Description("Snapshot IDs to forget. Without IDs, the retention policy decides.")]
        public string[] Snapshots { get; init; } = [];

        [CommandOption("--keep-last <N>")] public int? KeepLast { get; init; }
        [CommandOption("--keep-hourly <N>")] public int? KeepHourly { get; init; }
        [CommandOption("--keep-daily <N>")] public int? KeepDaily { get; init; }
        [CommandOption("--keep-weekly <N>")] public int? KeepWeekly { get; init; }
        [CommandOption("--keep-monthly <N>")] public int? KeepMonthly { get; init; }
        [CommandOption("--keep-yearly <N>")] public int? KeepYearly { get; init; }

        [CommandOption("--keep-within-days <N>")]
        public int? KeepWithinDays { get; init; }

        [CommandOption("--prune")]
        [Description("Run prune afterwards to free the space.")]
        public bool Prune { get; init; }

        [CommandOption("--dry-run")]
        public bool DryRun { get; init; }

        [CommandOption("-y|--yes")]
        public bool Yes { get; init; }

        public RetentionPolicy Policy(RetentionConfig defaults)
        {
            bool any = KeepLast != null || KeepHourly != null || KeepDaily != null || KeepWeekly != null || KeepMonthly != null || KeepYearly != null || KeepWithinDays != null;
            if (!any) return defaults.ToPolicy();
            return new RetentionPolicy
            {
                Last = KeepLast ?? 0, Hourly = KeepHourly ?? 0, Daily = KeepDaily ?? 0, Weekly = KeepWeekly ?? 0, Monthly = KeepMonthly ?? 0, Yearly = KeepYearly ?? 0,
                Within = KeepWithinDays is > 0 ? TimeSpan.FromDays(KeepWithinDays.Value) : null,
            };
        }
    }

    [Description("Removes snapshots by ID or by retention policy (default policy: the vault's retention settings).")]
    public sealed class ForgetCommand(AppConfig config) : AsyncCommand<ForgetSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, ForgetSettings s, CancellationToken ct)
        {
            foreach (VaultConfig vault in VaultAccess.Select(config, s.Vault))
            {
                await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
                List<(string Id, Snapshot Snapshot)> all = await repo.LoadSnapshotsAsync(ct);

                List<(string Id, Snapshot Snapshot)> forget;
                if (s.Snapshots.Length > 0)
                {
                    forget = new();
                    foreach (string wanted in s.Snapshots)
                    {
                        List<(string Id, Snapshot Snapshot)> matches = all.Where(x => x.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (matches.Count != 1) throw new CliException($"'{wanted}' matches {matches.Count} snapshots.");
                        forget.Add(matches[0]);
                    }
                }
                else
                {
                    RetentionPolicy policy = s.Policy(vault.Retention);
                    AnsiConsole.MarkupLine($"{Markup.Escape(vault.Name)}: keeping {Markup.Escape(policy.ToString())}");
                    forget = policy.Apply(all).Forget;
                }

                if (forget.Count == 0)
                {
                    AnsiConsole.MarkupLine($"{Markup.Escape(vault.Name)}: nothing to forget.");
                    continue;
                }

                foreach ((string id, Snapshot snap) in forget) AnsiConsole.MarkupLine($"  forget [bold]{id[..8]}[/] {snap.Time.ToLocalTime():g} {Markup.Escape(snap.Host)}");
                if (s.DryRun) continue;

                if (!s.Yes && !Console.IsInputRedirected && !AnsiConsole.Confirm($"Forget {forget.Count} snapshot(s)?", false)) return 1;
                await SnapshotOperations.ForgetAsync(repo, forget.Select(f => f.Id), ct);
                AnsiConsole.MarkupLine($"[green]Forgot {forget.Count} snapshot(s).[/]{(s.Prune ? "" : " Run 'parallel prune' to free the space.")}");

                if (s.Prune) await PruneCommand.RunAsync(repo, dryRun: false, ct);
            }

            return 0;
        }
    }
}
