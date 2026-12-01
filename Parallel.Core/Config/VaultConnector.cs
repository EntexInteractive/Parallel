// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Repository;

namespace Parallel.Core.Config
{
    /// <summary>A problem with how a vault is configured: shown to the user as-is, without a stack trace.</summary>
    public sealed class VaultConfigException(string message) : Exception(message);

    /// <summary>Asks the user for a passphrase. Returns null when the user cancels or none can be asked for.</summary>
    public delegate Task<string?> PassphrasePrompt(VaultConfig vault, CancellationToken ct);

    /// <summary>The outcome of <see cref="VaultConnector.ConnectAsync"/>.</summary>
    public sealed record ConnectResult(bool Created, bool HasPassphrase);

    /// <summary>
    /// Connects configured vaults. Shared by the CLI and the desktop app; prompting is supplied by the caller.
    /// </summary>
    public static class VaultConnector
    {
        public const string PassphraseVariable = "PARALLEL_PASSWORD";
        public const int MinimumPassphraseLength = 8;

        public static IBackend CreateBackend(VaultConfig vault)
        {
            IBackend inner = vault.Type switch
            {
                VaultType.Local => new LocalBackend(vault.Path),
                VaultType.S3 => new S3Backend(
                    vault.Address ?? throw new VaultConfigException($"Vault '{vault.Name}' has no S3 endpoint."),
                    vault.Bucket ?? throw new VaultConfigException($"Vault '{vault.Name}' has no bucket."),
                    vault.Path, vault.Username ?? string.Empty, Secrets.Unprotect(vault.Secret) ?? string.Empty, vault.Region, vault.ForcePathStyle),
                VaultType.Sftp => new SftpBackend(
                    vault.Address ?? throw new VaultConfigException($"Vault '{vault.Name}' has no SFTP host."),
                    vault.Path, vault.Username ?? string.Empty, Secrets.Unprotect(vault.Secret), vault.PrivateKeyFile, vault.HostKey),
                _ => throw new VaultConfigException($"Unknown vault type {vault.Type}."),
            };

            return new RetryBackend(inner);
        }

        /// <summary>A local cache only helps when the vault is remote; a local folder or drive is read directly.</summary>
        public static RepositoryOptions OptionsFor(VaultConfig vault) => new() { CacheDirectory = vault.Type == VaultType.Local ? null : AppConfig.CacheDirectory };

        /// <summary>
        /// Gets the passphrase from a password file, PARALLEL_PASSWORD or the saved (protected) value. Null if there is none.
        /// </summary>
        public static string? TryGetPassphrase(VaultConfig vault, string? passwordFile = null)
        {
            if (!string.IsNullOrEmpty(passwordFile))
            {
                if (!File.Exists(passwordFile)) throw new VaultConfigException($"Password file not found: {passwordFile}");
                return File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
            }

            string? env = Environment.GetEnvironmentVariable(PassphraseVariable);
            if (!string.IsNullOrEmpty(env)) return env;

            string? saved = Secrets.Unprotect(vault.Passphrase);
            return string.IsNullOrEmpty(saved) ? null : saved;
        }

        /// <summary>
        /// Opens the vault at <paramref name="backend"/>. A vault without a passphrase opens directly;
        /// otherwise the known passphrase is used, or <paramref name="prompt"/> is asked for it once.
        /// A wrong passphrase throws <see cref="WrongPassphraseException"/>; callers that want to ask again simply call this again.
        /// </summary>
        /// <returns>The repository, and the passphrase that opened it (null if none was needed).</returns>
        public static async Task<(Repository.Repository Repo, string? Passphrase)> UnlockAsync(IBackend backend, VaultConfig vault, string? passwordFile, PassphrasePrompt? prompt, CancellationToken ct)
        {
            string? passphrase = TryGetPassphrase(vault, passwordFile);
            try
            {
                Repository.Repository repo = await Repository.Repository.OpenAsync(backend, passphrase, OptionsFor(vault), ct);
                return (repo, await repo.RequiresPassphraseAsync(ct) ? passphrase : null);
            }
            catch (PassphraseRequiredException) when (prompt != null)
            {
                passphrase = await prompt(vault, ct) ?? throw new OperationCanceledException("No passphrase was given.");
                return (await Repository.Repository.OpenAsync(backend, passphrase, OptionsFor(vault), ct), passphrase);
            }
        }

        /// <summary>Opens a configured vault and checks it is still the vault that was added.</summary>
        public static async Task<Repository.Repository> OpenAsync(VaultConfig vault, string? passwordFile, PassphrasePrompt? prompt, CancellationToken ct)
        {
            IBackend backend = CreateBackend(vault);
            (Repository.Repository repo, _) = await UnlockAsync(backend, vault, passwordFile, prompt, ct);
            try
            {
                EnsureSameVault(vault, repo);
            }
            catch
            {
                await repo.DisposeAsync();
                throw;
            }

            return repo;
        }

        public static void EnsureSameVault(VaultConfig vault, Repository.Repository repo)
        {
            if (vault.VaultId != null && vault.VaultId != repo.Config.Id)
                throw new VaultConfigException($"The storage for vault '{vault.Name}' now contains a different vault (id {repo.Config.Id[..8]}, expected {vault.VaultId[..8]}). Check the path.");
        }

        /// <summary>
        /// Connects a new vault configuration: opens the vault at its location, or creates one if the location is empty.
        /// Records the vault id, pins the SFTP host key and (optionally) saves the passphrase on <paramref name="vault"/>; the caller saves the configuration.
        /// </summary>
        /// <param name="trustHostKey">Asked to confirm an SFTP server's host key (SHA-256) on first connection.</param>
        /// <param name="unlockPrompt">Asked for the passphrase of an existing vault.</param>
        /// <param name="newPassphrase">Asked for the passphrase of a new vault; null creates it without one.</param>
        public static async Task<ConnectResult> ConnectAsync(VaultConfig vault, Func<string, Task<bool>> trustHostKey, PassphrasePrompt? unlockPrompt,
            Func<Task<string?>> newPassphrase, bool savePassphrase, string? passwordFile, Func<Task<Repository.Repository>, Task<Repository.Repository>>? whileCreating, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(vault.Region)) vault.Region = null;

            IBackend backend = CreateBackend(vault);
            await using (backend)
            {
                bool exists = await Repository.Repository.ExistsAsync(backend, ct);
                if (backend is RetryBackend { Inner: SftpBackend sftp } && sftp.ObservedHostKey != null)
                {
                    if (!await trustHostKey(sftp.ObservedHostKey)) throw new OperationCanceledException("The server's host key was not trusted.");
                    vault.HostKey = sftp.ObservedHostKey;
                }

                string? passphrase;
                Repository.Repository repo;
                if (exists)
                {
                    (repo, passphrase) = await UnlockAsync(backend, vault, passwordFile, unlockPrompt, ct);
                }
                else
                {
                    passphrase = await newPassphrase();
                    if (passphrase != null && passphrase.Length < MinimumPassphraseLength)
                        throw new VaultConfigException($"Use a passphrase of at least {MinimumPassphraseLength} characters.");
                    Task<Repository.Repository> init = Repository.Repository.InitAsync(backend, passphrase, options: OptionsFor(vault), ct: ct);
                    repo = whileCreating != null ? await whileCreating(init) : await init;
                }

                await using (repo)
                {
                    vault.VaultId = repo.Config.Id;
                }

                if (passphrase != null && savePassphrase) vault.Passphrase = Secrets.Protect(passphrase);
                return new ConnectResult(!exists, passphrase != null);
            }
        }
    }
}
