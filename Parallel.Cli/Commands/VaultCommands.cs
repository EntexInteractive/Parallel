// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Backends;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli.Commands
{
    public sealed class VaultAddSettings : CommandSettings
    {
        [CommandArgument(0, "[NAME]")]
        [Description("A short name for the vault.")]
        public string? Name { get; init; }

        [CommandOption("--type <TYPE>")]
        [Description("local, s3 or sftp.")]
        public VaultType? Type { get; init; }

        [CommandOption("--path <PATH>")]
        [Description("Local: vault folder. SFTP: absolute folder on the server. S3: key prefix in the bucket.")]
        public string? Path { get; init; }

        [CommandOption("--address <ADDRESS>")]
        [Description("S3 endpoint URL, or SFTP host[[:port]].")]
        public string? Address { get; init; }

        [CommandOption("--bucket <BUCKET>")]
        public string? Bucket { get; init; }

        [CommandOption("--region <REGION>")]
        public string? Region { get; init; }

        [CommandOption("--username <USER>")]
        [Description("S3 access key, or SFTP user.")]
        public string? Username { get; init; }

        [CommandOption("--key-file <FILE>")]
        [Description("SFTP private key file (instead of a password).")]
        public string? KeyFile { get; init; }

        [CommandOption("--password-file <FILE>")]
        [Description("Read the vault passphrase from a file.")]
        public string? PasswordFile { get; init; }

        [CommandOption("--no-save-passphrase")]
        [Description("Do not store the passphrase; you will be asked for it every time (or set PARALLEL_PASSWORD).")]
        public bool NoSavePassphrase { get; init; }

        [CommandOption("--no-passphrase")]
        [Description("Create the vault without a passphrase: anyone with access to the storage can read the backups.")]
        public bool NoPassphrase { get; init; }
    }

    [Description("Connects a vault, creating it if the location is empty.")]
    public sealed class VaultAddCommand(AppConfig config) : AsyncCommand<VaultAddSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, VaultAddSettings s, CancellationToken ct)
        {
            string name = s.Name ?? AnsiConsole.Ask<string>("Vault name:");
            if (config.Find(name) != null) throw new CliException($"A vault named '{name}' already exists.");

            VaultType type = s.Type ?? AnsiConsole.Prompt(new SelectionPrompt<VaultType>().Title("Where should backups be stored?")
                .AddChoices(VaultType.Local, VaultType.S3, VaultType.Sftp)
                .UseConverter(t => t switch { VaultType.Local => "Local folder, external drive or mounted NAS", VaultType.S3 => "S3-compatible bucket (AWS, Storj, Wasabi, MinIO...)", _ => "SSH server (SFTP)" }));

            VaultConfig vault = new() { Name = name, Type = type };
            switch (type)
            {
                case VaultType.Local:
                    vault.Path = System.IO.Path.GetFullPath(s.Path ?? AnsiConsole.Ask<string>("Vault folder (for example E:\\ParallelVault):"));
                    break;

                case VaultType.S3:
                    vault.Address = s.Address ?? AnsiConsole.Ask<string>("Endpoint URL (for example https://s3.us-east-1.amazonaws.com):");
                    vault.Bucket = s.Bucket ?? AnsiConsole.Ask<string>("Bucket:");
                    vault.Path = s.Path ?? AnsiConsole.Ask("Prefix inside the bucket:", "parallel");
                    vault.Region = s.Region ?? AnsiConsole.Prompt(new TextPrompt<string>("Region [grey](optional)[/]:").AllowEmpty());
                    vault.Username = s.Username ?? AnsiConsole.Ask<string>("Access key:");
                    vault.Secret = Secrets.Protect(AnsiConsole.Prompt(new TextPrompt<string>("Secret key:").Secret()));
                    break;

                case VaultType.Sftp:
                    vault.Address = s.Address ?? AnsiConsole.Ask<string>("Host[:port]:");
                    vault.Username = s.Username ?? AnsiConsole.Ask<string>("User:");
                    vault.Path = s.Path ?? AnsiConsole.Ask<string>("Absolute folder on the server (for example /srv/backup/parallel):");
                    vault.PrivateKeyFile = s.KeyFile;
                    string prompt = s.KeyFile != null ? "Key passphrase [grey](empty if none)[/]:" : "Password:";
                    vault.Secret = Secrets.Protect(AnsiConsole.Prompt(new TextPrompt<string>(prompt).Secret().AllowEmpty()));
                    break;
            }

            bool foundShown = false;
            ConnectResult connected = await VaultConnector.ConnectAsync(vault,
                trustHostKey: key =>
                {
                    AnsiConsole.MarkupLine($"Server host key (SHA-256): [bold]{key}[/]");
                    return Task.FromResult(AnsiConsole.Confirm("Trust this server? Future connections to a server with a different key will be refused."));
                },
                unlockPrompt: (v, _) =>
                {
                    AnsiConsole.MarkupLine("[green]Found an existing vault at this location.[/]");
                    foundShown = true;
                    return Task.FromResult<string?>(VaultAccess.PromptPassphrase(v));
                },
                newPassphrase: () =>
                {
                    AnsiConsole.MarkupLine("No vault here yet; creating a new one.");
                    return Task.FromResult(ChooseNewPassphrase(vault, s));
                },
                savePassphrase: !s.NoSavePassphrase, passwordFile: s.PasswordFile,
                whileCreating: init => AnsiConsole.Status().StartAsync("Creating vault...", _ => init), ct);

            if (!connected.Created && !foundShown) AnsiConsole.MarkupLine("[green]Found an existing vault at this location.[/]");
            if (!connected.Created && !connected.HasPassphrase) AnsiConsole.MarkupLine("This vault has no passphrase.");

            config.Vaults.Add(vault);
            config.Save();

            AnsiConsole.MarkupLine($"[green]Vault '{Markup.Escape(name)}' is ready[/] ({Markup.Escape(vault.Describe())}).");
            AnsiConsole.MarkupLine("Next: choose what to back up with [bold]parallel backup add <path>[/], then run [bold]parallel sync[/].");
            AnsiConsole.MarkupLine($"[grey]Tip: 'parallel vaults recovery {Markup.Escape(name)}' prints everything you need to restore on a new machine. Keep a copy off this computer.[/]");
            return 0;
        }

        private static string? ChooseNewPassphrase(VaultConfig vault, VaultAddSettings s)
        {
            if (s.NoPassphrase)
            {
                if (s.PasswordFile != null) throw new CliException("Use either --no-passphrase or --password-file, not both.");
                return null;
            }

            if (s.PasswordFile != null) return VaultAccess.TryGetPassphrase(vault, s.PasswordFile);
            if (Console.IsInputRedirected) throw new CliException("Give --password-file or --no-passphrase when creating a vault non-interactively.");

            bool remote = vault.Type != VaultType.Local;
            const string Protect = "Protect it with a passphrase";
            const string Open = "No passphrase";
            string choice = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title("Should the backups need a passphrase to open?\n" +
                       "[grey]With a passphrase, nobody can read the backups without it (you will need it to restore on a new machine).\n" +
                       "Without one, anyone who gets hold of the storage can read them, like Windows File History or Time Machine.[/]")
                .AddChoices(Protect, Open)
                .UseConverter(c => c == Protect
                    ? Protect + (remote ? " (recommended for cloud and SSH storage)" : " (recommended if the drive leaves your home)")
                    : Open + (remote ? " (anyone with the storage login can read your files)" : " (just plug the drive in to restore)")));

            if (choice == Open)
            {
                if (remote && !AnsiConsole.Confirm("[yellow]Anyone with access to this account or server, including the provider, will be able to read your backups. Continue without a passphrase?[/]", false))
                    return AskNewPassphrase();
                return null;
            }

            return AskNewPassphrase();
        }

        private static string AskNewPassphrase()
        {
            AnsiConsole.MarkupLine("[yellow]If you lose the passphrase, the backups cannot be recovered by anyone. Write it down somewhere that is not this computer.[/]");
            while (true)
            {
                string first = AnsiConsole.Prompt(new TextPrompt<string>("New vault passphrase:").Secret()
                    .Validate(p => p.Length >= 8 ? ValidationResult.Success() : ValidationResult.Error("Use at least 8 characters.")));
                string second = AnsiConsole.Prompt(new TextPrompt<string>("Repeat passphrase:").Secret());
                if (first == second) return first;
                AnsiConsole.MarkupLine("[red]The passphrases do not match.[/]");
            }
        }
    }

    [Description("Lists configured vaults.")]
    public sealed class VaultListCommand(AppConfig config) : Command<EmptyCommandSettings>
    {
        public override int Execute(CommandContext context, EmptyCommandSettings settings, CancellationToken ct)
        {
            if (config.Vaults.Count == 0)
            {
                AnsiConsole.MarkupLine("No vaults configured. Add one with [bold]parallel vaults add[/].");
                return 0;
            }

            Grid table = Grids.Create(">#", "Name", "Location", ">Sources", "Enabled");
            for (int i = 0; i < config.Vaults.Count; i++)
            {
                VaultConfig v = config.Vaults[i];
                table.AddRow((i + 1).ToString(), Markup.Escape(v.Name), Markup.Escape(v.Describe()), v.Sources.Count.ToString(), v.Enabled ? "yes" : "[grey]no[/]");
            }

            AnsiConsole.Write(table);
            return 0;
        }
    }

    public class VaultNameSettings : CommandSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = string.Empty;
    }

    [Description("Removes a vault from this machine's configuration. The data in the vault is not touched.")]
    public sealed class VaultRemoveCommand(AppConfig config) : Command<VaultNameSettings>
    {
        public override int Execute(CommandContext context, VaultNameSettings settings, CancellationToken ct)
        {
            VaultConfig vault = config.Find(settings.Name) ?? throw new CliException($"No vault named '{settings.Name}'.");
            config.Vaults.Remove(vault);
            config.Save();
            AnsiConsole.MarkupLine($"Removed '{Markup.Escape(vault.Name)}' from this machine. Its stored backups were not changed.");
            return 0;
        }
    }

    public sealed class VaultToggleSettings : VaultNameSettings
    {
        [CommandOption("--off")]
        [Description("Disable instead of enable.")]
        public bool Off { get; init; }
    }

    [Description("Enables or disables a vault for commands run without --vault and for the service.")]
    public sealed class VaultEnableCommand(AppConfig config) : Command<VaultToggleSettings>
    {
        public override int Execute(CommandContext context, VaultToggleSettings settings, CancellationToken ct)
        {
            VaultConfig vault = config.Find(settings.Name) ?? throw new CliException($"No vault named '{settings.Name}'.");
            vault.Enabled = !settings.Off;
            config.Save();
            AnsiConsole.MarkupLine($"Vault '{Markup.Escape(vault.Name)}' is now {(vault.Enabled ? "enabled" : "disabled")}.");
            return 0;
        }
    }

    public sealed class VaultPasswdSettings : VaultSettings
    {
        [CommandOption("--none")]
        [Description("Stop requiring a passphrase: anyone with access to the storage can then read the backups.")]
        public bool None { get; init; }
    }

    [Description("Adds a passphrase to a vault (old passphrases keep working), or with --none stops requiring one.")]
    public sealed class VaultPasswdCommand(AppConfig config) : AsyncCommand<VaultPasswdSettings>
    {
        public override async Task<int> ExecuteAsync(CommandContext context, VaultPasswdSettings s, CancellationToken ct)
        {
            VaultConfig vault = VaultAccess.SelectOne(config, s.Vault);
            await using Repository repo = await VaultAccess.OpenAsync(vault, s.PasswordFile, ct);
            bool wasProtected = await repo.RequiresPassphraseAsync(ct);

            if (s.None)
            {
                if (!wasProtected)
                {
                    AnsiConsole.MarkupLine("This vault already has no passphrase.");
                    return 0;
                }

                if (!AnsiConsole.Confirm("[yellow]Anyone with access to the storage will be able to read every backup in this vault. Continue?[/]", false)) return 1;
                await repo.AddKeyAsync(null, ct: ct);
                vault.Passphrase = null;
                config.Save();
                AnsiConsole.MarkupLine("[green]The vault no longer needs a passphrase.[/] Run [bold]parallel vaults passwd[/] to protect it again.");
                return 0;
            }

            string first = AnsiConsole.Prompt(new TextPrompt<string>("New passphrase:").Secret().Validate(p => p.Length >= 8 ? ValidationResult.Success() : ValidationResult.Error("Use at least 8 characters.")));
            if (AnsiConsole.Prompt(new TextPrompt<string>("Repeat passphrase:").Secret()) != first) throw new CliException("The passphrases do not match.");

            await repo.AddKeyAsync(first, ct: ct);
            if (!wasProtected)
            {
                // Only now does the passphrase actually protect anything.
                await repo.RemoveUnprotectedKeysAsync(first, ct);
                vault.Passphrase = Secrets.Protect(first);
                config.Save();
                AnsiConsole.MarkupLine("[green]The vault now requires this passphrase.[/] Other machines that use it will be asked for it; " +
                                       "to save it there, run [bold]parallel vaults remove[/] and [bold]parallel vaults add[/] on each of them.");
                return 0;
            }

            if (vault.Passphrase != null) vault.Passphrase = Secrets.Protect(first);
            config.Save();
            AnsiConsole.MarkupLine("[green]New passphrase added.[/]");
            return 0;
        }
    }
}
