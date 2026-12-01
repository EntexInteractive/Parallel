// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Config;
using Parallel.Core.Repository;
using Spectre.Console;

namespace Parallel.Cli.Infrastructure
{
    /// <summary>A user-facing error: printed without a stack trace.</summary>
    public sealed class CliException(string message) : Exception(message);

    /// <summary>
    /// Connects configured vaults, asking for passphrases on the console. The logic itself lives in <see cref="VaultConnector"/>.
    /// </summary>
    public static class VaultAccess
    {
        public const string PassphraseVariable = VaultConnector.PassphraseVariable;

        public static IBackend CreateBackend(VaultConfig vault) => VaultConnector.CreateBackend(vault);

        public static RepositoryOptions OptionsFor(VaultConfig vault) => VaultConnector.OptionsFor(vault);

        public static string? TryGetPassphrase(VaultConfig vault, string? passwordFile) => VaultConnector.TryGetPassphrase(vault, passwordFile);

        public static string PromptPassphrase(VaultConfig vault)
        {
            if (Console.IsInputRedirected)
                throw new CliException($"Vault '{vault.Name}' needs its passphrase. Use --password-file, set {PassphraseVariable}, or save it with 'parallel vaults add'.");

            return AnsiConsole.Prompt(new TextPrompt<string>($"Passphrase for vault [bold]{Markup.Escape(vault.Name)}[/]:").Secret());
        }

        public static readonly PassphrasePrompt ConsolePrompt = (vault, _) => Task.FromResult<string?>(PromptPassphrase(vault));

        /// <inheritdoc cref="VaultConnector.UnlockAsync"/>
        public static Task<(Repository Repo, string? Passphrase)> UnlockAsync(IBackend backend, VaultConfig vault, string? passwordFile, bool allowPrompt, CancellationToken ct) =>
            VaultConnector.UnlockAsync(backend, vault, passwordFile, allowPrompt ? ConsolePrompt : null, ct);

        public static Task<Repository> OpenAsync(VaultConfig vault, string? passwordFile, CancellationToken ct) =>
            VaultConnector.OpenAsync(vault, passwordFile, ConsolePrompt, ct);

        /// <summary>The named vault, or every enabled vault when no name is given.</summary>
        public static List<VaultConfig> Select(AppConfig config, string? name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                return [config.Find(name) ?? throw new CliException($"No vault named '{name}'. See 'parallel vaults list'.")];
            }

            List<VaultConfig> enabled = config.Vaults.Where(v => v.Enabled).ToList();
            if (enabled.Count == 0) throw new CliException("No vaults are configured. Add one with 'parallel vaults add'.");
            return enabled;
        }

        /// <summary>Exactly one vault: the named one, or the only enabled one.</summary>
        public static VaultConfig SelectOne(AppConfig config, string? name)
        {
            List<VaultConfig> vaults = Select(config, name);
            if (vaults.Count > 1) throw new CliException($"Several vaults are configured; choose one with --vault ({string.Join(", ", vaults.Select(v => v.Name))}).");
            return vaults[0];
        }
    }
}
