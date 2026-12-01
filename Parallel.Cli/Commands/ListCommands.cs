// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Engine;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    public class ListEditSettings : VaultSettings
    {
        [CommandArgument(0, "<VALUE>")]
        public string Value { get; init; } = string.Empty;
    }

    public sealed class ListShowSettings : VaultSettings
    {
    }

    public sealed class IgnoreEditSettings : ListEditSettings
    {
        [CommandOption("-g|--global")]
        [Description("Change the global ignore rules, which apply to every vault (and to the desktop app's duplicates and cleaner).")]
        public bool Global { get; init; }
    }

    /// <summary>Shared logic for editing a per-vault list (sources, excludes).</summary>
    public abstract class ListCommandBase(AppConfig config)
    {
        protected AppConfig Config { get; } = config;

        protected abstract string Noun { get; }

        protected abstract List<string> Items(VaultConfig vault);

        protected virtual string Normalize(string value) => value;

        protected int Add(VaultSettings s, string value)
        {
            string normalized = Normalize(value);
            foreach (VaultConfig vault in VaultAccess.Select(Config, s.Vault))
            {
                List<string> items = Items(vault);
                if (items.Contains(normalized, PathMap.Comparer))
                {
                    AnsiConsole.MarkupLine($"[grey]{Markup.Escape(vault.Name)}: already has {Markup.Escape(normalized)}[/]");
                    continue;
                }

                items.Add(normalized);
                AnsiConsole.MarkupLine($"{Markup.Escape(vault.Name)}: added {Noun} [bold]{Markup.Escape(normalized)}[/]");
            }

            Config.Save();
            return 0;
        }

        protected int Remove(VaultSettings s, string value)
        {
            string normalized = Normalize(value);
            bool any = false;
            foreach (VaultConfig vault in VaultAccess.Select(Config, s.Vault))
            {
                int removed = Items(vault).RemoveAll(i => i.Equals(normalized, PathMap.Comparison) || i.Equals(value, PathMap.Comparison));
                if (removed > 0)
                {
                    any = true;
                    AnsiConsole.MarkupLine($"{Markup.Escape(vault.Name)}: removed {Noun} {Markup.Escape(normalized)}");
                }
            }

            if (!any) throw new CliException($"'{value}' is not in the {Noun} list.");
            Config.Save();
            return 0;
        }

        protected int Show(VaultSettings s)
        {
            foreach (VaultConfig vault in VaultAccess.Select(Config, s.Vault))
            {
                AnsiConsole.MarkupLine($"[bold]{Markup.Escape(vault.Name)}[/]");
                List<string> items = Items(vault);
                if (items.Count == 0) AnsiConsole.MarkupLine("  [grey](none)[/]");
                foreach (string item in items) AnsiConsole.MarkupLine($"  {Markup.Escape(item)}");
            }

            return 0;
        }
    }

    public sealed class SourcesLogic(AppConfig config) : ListCommandBase(config)
    {
        protected override string Noun => "source";

        protected override List<string> Items(VaultConfig vault) => vault.Sources;

        protected override string Normalize(string value)
        {
            string full = PathMap.Normalize(value);
            if (!Directory.Exists(full) && !File.Exists(full)) throw new CliException($"Path not found: {full}");
            return full;
        }

        public int DoAdd(VaultSettings s, string v) => Add(s, v);
        public int DoRemove(VaultSettings s, string v) => Remove(s, v);
        public int DoShow(VaultSettings s) => Show(s);
    }

    public sealed class ExcludesLogic(AppConfig config) : ListCommandBase(config)
    {
        protected override string Noun => "exclude pattern";

        protected override List<string> Items(VaultConfig vault) => vault.Excludes;

        public int DoAdd(IgnoreEditSettings s, string v)
        {
            if (!s.Global) return Add(s, v);
            if (Config.Ignore.Contains(v, PathMap.Comparer))
            {
                AnsiConsole.MarkupLine($"[grey]Global ignore rules already have {Markup.Escape(v)}[/]");
                return 0;
            }

            Config.Ignore.Add(v);
            Config.Save();
            AnsiConsole.MarkupLine($"Added global ignore rule [bold]{Markup.Escape(v)}[/]");
            return 0;
        }

        public int DoRemove(IgnoreEditSettings s, string v)
        {
            if (!s.Global) return Remove(s, v);
            if (Config.Ignore.RemoveAll(i => i.Equals(v, PathMap.Comparison)) == 0) throw new CliException($"'{v}' is not a global ignore rule.");
            Config.Save();
            AnsiConsole.MarkupLine($"Removed global ignore rule {Markup.Escape(v)}");
            return 0;
        }

        public int DoShow(VaultSettings s)
        {
            AnsiConsole.MarkupLine("[bold]Global[/] [grey](every vault)[/]");
            if (Config.Ignore.Count == 0) AnsiConsole.MarkupLine("  [grey](none)[/]");
            foreach (string item in Config.Ignore) AnsiConsole.MarkupLine($"  {Markup.Escape(item)}");
            Show(s);
            AnsiConsole.MarkupLine($"[grey]Always excluded on this system: {Markup.Escape(string.Join("  ", Excludes.Defaults))}[/]");
            return 0;
        }
    }

    [Description("Adds a file or folder to back up.")]
    public sealed class SourcesAddCommand(SourcesLogic logic) : Command<ListEditSettings>
    {
        public override int Execute(CommandContext c, ListEditSettings s, CancellationToken ct) => logic.DoAdd(s, s.Value);
    }

    [Description("Stops backing up a file or folder. Existing snapshots keep it.")]
    public sealed class SourcesRemoveCommand(SourcesLogic logic) : Command<ListEditSettings>
    {
        public override int Execute(CommandContext c, ListEditSettings s, CancellationToken ct) => logic.DoRemove(s, s.Value);
    }

    [Description("Shows what is backed up.")]
    public sealed class SourcesListCommand(SourcesLogic logic) : Command<ListShowSettings>
    {
        public override int Execute(CommandContext c, ListShowSettings s, CancellationToken ct) => logic.DoShow(s);
    }

    [Description("Adds an exclude pattern: 'name/' (folders), '*.tmp' (names), or an absolute path ('**' spans folders). --global applies it to every vault.")]
    public sealed class IgnoreAddCommand(ExcludesLogic logic) : Command<IgnoreEditSettings>
    {
        public override int Execute(CommandContext c, IgnoreEditSettings s, CancellationToken ct) => logic.DoAdd(s, s.Value);
    }

    [Description("Removes an exclude pattern.")]
    public sealed class IgnoreRemoveCommand(ExcludesLogic logic) : Command<IgnoreEditSettings>
    {
        public override int Execute(CommandContext c, IgnoreEditSettings s, CancellationToken ct) => logic.DoRemove(s, s.Value);
    }

    [Description("Shows exclude patterns.")]
    public sealed class IgnoreListCommand(ExcludesLogic logic) : Command<ListShowSettings>
    {
        public override int Execute(CommandContext c, ListShowSettings s, CancellationToken ct) => logic.DoShow(s);
    }
}
