using System.Collections.Concurrent;
using Avalonia.Threading;
using Parallel.Core.Config;
using Parallel.Core.Repository;

namespace Parallel.Gui.Services;

/// <summary>
/// Opens vaults for the desktop app. Each operation opens the vault fresh (so changes made by the CLI or the service are seen),
/// but a passphrase typed in this session is remembered in memory so it is only asked for once.
/// </summary>
public sealed class VaultSession(IDialogService dialogs)
{
    private readonly ConcurrentDictionary<string, string> _passphrases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Opens <paramref name="vault"/>, asking for its passphrase if it is not saved. A wrong typed passphrase is asked for again;
    /// a wrong saved passphrase throws <see cref="WrongPassphraseException"/>.
    /// Throws <see cref="OperationCanceledException"/> if the user cancels the prompt.
    /// </summary>
    public async Task<Repository> OpenAsync(VaultConfig vault, CancellationToken ct)
    {
        string? error = null;
        while (true)
        {
            bool prompted = false;
            PassphrasePrompt prompt = async (v, _) =>
            {
                prompted = true;
                if (error == null && _passphrases.TryGetValue(v.Name, out string? remembered)) return remembered;
                string message = error ?? $"Enter the passphrase for vault \"{v.Name}\".";
                return await Dispatcher.UIThread.InvokeAsync(() => dialogs.PromptPassphraseAsync($"Unlock {v.Name}", message));
            };

            try
            {
                (Repository repo, string? used) = await VaultConnector.UnlockAsync(VaultConnector.CreateBackend(vault), vault, null, prompt, ct);
                try
                {
                    VaultConnector.EnsureSameVault(vault, repo);
                }
                catch
                {
                    await repo.DisposeAsync();
                    throw;
                }

                if (prompted && used != null) _passphrases[vault.Name] = used;
                return repo;
            }
            catch (WrongPassphraseException) when (prompted)
            {
                _passphrases.TryRemove(vault.Name, out _);
                error = "That passphrase is not right. Try again.";
            }
        }
    }

    /// <summary>
    /// Opens <paramref name="vault"/> without asking: with no passphrase, the saved one, or one typed earlier in this session.
    /// Returns null if a passphrase would have to be asked for (or the known one is wrong).
    /// </summary>
    public async Task<Repository?> TryOpenQuietlyAsync(VaultConfig vault, CancellationToken ct)
    {
        PassphrasePrompt prompt = (v, _) => Task.FromResult(_passphrases.TryGetValue(v.Name, out string? remembered) ? remembered : null);
        Repository repo;
        try
        {
            (repo, _) = await VaultConnector.UnlockAsync(VaultConnector.CreateBackend(vault), vault, null, prompt, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // No passphrase known.
        }
        catch (WrongPassphraseException)
        {
            return null;
        }

        try
        {
            VaultConnector.EnsureSameVault(vault, repo);
        }
        catch
        {
            await repo.DisposeAsync();
            throw;
        }

        return repo;
    }

    public bool HasPassphrase(string vaultName) => _passphrases.ContainsKey(vaultName);

    /// <summary>Remembers a passphrase the user just typed (for example when adding a vault without saving it).</summary>
    public void Remember(string vaultName, string passphrase) => _passphrases[vaultName] = passphrase;

    public void Forget(string vaultName) => _passphrases.TryRemove(vaultName, out _);
}
