// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    public sealed class RecoverySettings : VaultNameSettings
    {
        [CommandOption("--out <FILE>")]
        [Description("Also write the sheet to this file (then print it and store it away from this computer).")]
        public string? Out { get; init; }
    }

    /// <summary>
    /// Prints what is needed to restore after this machine is lost: where the vault is, how to log in to it, and the passphrase.
    /// Everything it shows is otherwise only saved on this machine.
    /// </summary>
    [Description("Prints a recovery sheet: everything needed to restore this vault's backups on a new machine.")]
    public sealed class RecoveryCommand(AppConfig config) : AsyncCommand<RecoverySettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, RecoverySettings s, CancellationToken ct)
        {
            VaultConfig vault = config.Find(s.Name) ?? throw new CliException($"No vault named '{s.Name}'. See 'parallel vaults list'.");

            string sheet = await RecoverySheet.BuildAsync(vault, ct);
            AnsiConsole.WriteLine(sheet);
            if (s.Out != null)
            {
                string path = System.IO.Path.GetFullPath(s.Out);
                await File.WriteAllTextAsync(path, sheet, ct);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                AnsiConsole.MarkupLine($"[yellow]Written to {Markup.Escape(path)}. It contains secrets: print it or move it off this computer, then delete it.[/]");
            }

            return 0;
        }
    }
}
