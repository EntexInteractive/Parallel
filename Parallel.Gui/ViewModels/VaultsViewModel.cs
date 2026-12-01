using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public sealed partial class VaultItemViewModel(VaultConfig vault, VaultsViewModel owner) : ObservableObject
{
    public string Name { get; } = vault.Name;
    public string Location { get; } = vault.Describe();
    public string TypeText { get; } = vault.Type switch { VaultType.Local => "Local", VaultType.S3 => "S3", _ => "SFTP" };
    public string SourcesText { get; } = vault.Sources.Count switch { 0 => "Nothing selected to back up", 1 => "1 source", var n => $"{n} sources" };
    public string PassphraseText { get; } = vault.Passphrase != null ? "Passphrase saved on this computer" : "Passphrase asked when needed (or none)";
    public VaultsViewModel Owner { get; } = owner;

    [ObservableProperty] public partial bool Enabled { get; set; } = vault.Enabled;

    partial void OnEnabledChanged(bool value) => Owner.SetEnabled(Name, value);
}

/// <summary>Adds, connects and manages vaults.</summary>
public partial class VaultsViewModel : VaultPageViewModel
{
    public VaultsViewModel(VaultStore store, VaultSession session, IDialogService dialogs) : base(store, session, dialogs)
    {
        RebuildItems();
    }

    public override string Title => "Vaults";
    public override StreamGeometry Icon => Icons.Vault;

    public ObservableCollection<VaultItemViewModel> Items { get; } = [];

    protected override void OnVaultsReloaded() => RebuildItems();

    private void RebuildItems()
    {
        // Called from the base constructor before Items exists.
        if (Items is null) return;
        Items.Clear();
        foreach (VaultConfig vault in Store.LoadVaults()) Items.Add(new VaultItemViewModel(vault, this));
    }

    internal void SetEnabled(string name, bool enabled) => Store.Update(name, v => v.Enabled = enabled);

    [RelayCommand]
    private async Task AddAsync()
    {
        if (IsBusy) return;
        if (await Dialogs.AddVaultAsync(VaultNames.ToList()) is not { } request) return;
        VaultConfig vault = request.Vault;

        IsBusy = true;
        StatusText = $"Connecting to {vault.Describe()}…";
        CancellationToken ct = BeginCancellable();
        string? typed = null;
        try
        {
            ConnectResult result = await Task.Run(() => VaultConnector.ConnectAsync(vault,
                trustHostKey: key => Dispatcher.UIThread.InvokeAsync(() => Dialogs.ConfirmAsync("Trust this server?",
                    $"Server host key (SHA-256):\n{key}\n\nFuture connections to a server with a different key will be refused.", "Trust")),
                unlockPrompt: async (v, _) => typed = await Dispatcher.UIThread.InvokeAsync(() =>
                    Dialogs.PromptPassphraseAsync($"Unlock {v.Name}", "Found an existing vault at this location. Enter its passphrase.")),
                newPassphrase: async () =>
                {
                    NewPassphraseChoice? choice = await Dispatcher.UIThread.InvokeAsync(() =>
                        Dialogs.ChooseNewPassphraseAsync("New vault", remote: vault.Type != VaultType.Local, allowNone: true));
                    if (choice is null) throw new OperationCanceledException();
                    return typed = choice.Passphrase;
                },
                savePassphrase: request.SavePassphrase, passwordFile: null, whileCreating: null, ct), ct);

            Store.Add(vault);
            if (typed != null && !request.SavePassphrase) Session.Remember(vault.Name, typed);
            StatusText = result.Created ? $"Created vault '{vault.Name}'." : $"Connected existing vault '{vault.Name}'.";
            await Dialogs.ShowMessageAsync("Vault ready",
                $"{StatusText}\n\nNext, choose what to back up on the Backup page.\n\nTip: save the recovery sheet (Vaults → Recovery sheet) somewhere off this computer. " +
                "It has everything you need to restore on a new machine.");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Adding vault {Vault} failed", vault.Name);
            StatusText = "Failed: " + ErrorText.Describe(ex);
            await Dialogs.ShowMessageAsync("Could not add the vault", ErrorText.Describe(ex));
        }
        finally
        {
            IsBusy = false;
            EndCancellable();
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(VaultItemViewModel item)
    {
        if (!await Dialogs.ConfirmAsync("Remove vault",
                $"Remove '{item.Name}' from this computer? The backups stored in the vault are not touched; you can add it again later.", "Remove", danger: true))
            return;
        Session.Forget(item.Name);
        Store.Remove(item.Name);
        StatusText = $"Removed '{item.Name}' from this computer.";
    }

    [RelayCommand]
    private async Task RecoverySheetAsync(VaultItemViewModel item)
    {
        if (Store.Find(item.Name) is not { } vault) return;
        IsBusy = true;
        StatusText = "Preparing the recovery sheet…";
        try
        {
            string sheet = await Task.Run(() => RecoverySheet.BuildAsync(vault, CancellationToken.None));
            StatusText = string.Empty;
            await Dialogs.ShowTextAsync("Recovery sheet",
                "Everything needed to restore this vault on a new machine. It contains secrets: print it or store it away from this computer.",
                sheet, $"parallel-recovery-{vault.Name}.txt");
        }
        catch (Exception ex)
        {
            StatusText = "Failed: " + ErrorText.Describe(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ChangePassphraseAsync(VaultItemViewModel item)
    {
        SelectedVaultName = item.Name;
        string? message = null;
        bool ok = await RunWithVaultAsync("Changing passphrase…", async (vault, repo, ct) =>
        {
            bool wasProtected = await repo.RequiresPassphraseAsync(ct);
            NewPassphraseChoice? choice = await Dispatcher.UIThread.InvokeAsync(() =>
                Dialogs.ChooseNewPassphraseAsync(wasProtected ? "Add a passphrase" : "Protect this vault", remote: vault.Type != VaultType.Local, allowNone: false));
            if (choice?.Passphrase is not { } passphrase) throw new OperationCanceledException();

            await repo.AddKeyAsync(passphrase, ct: ct);
            if (!wasProtected)
            {
                // Only now does the passphrase actually protect anything.
                await repo.RemoveUnprotectedKeysAsync(passphrase, ct);
                Store.Update(vault.Name, v => v.Passphrase = Secrets.Protect(passphrase));
                message = "The vault now requires this passphrase. Other computers that use it will be asked for it.";
            }
            else
            {
                if (vault.Passphrase != null) Store.Update(vault.Name, v => v.Passphrase = Secrets.Protect(passphrase));
                else Session.Remember(vault.Name, passphrase);
                message = "New passphrase added. Old passphrases keep working.";
            }
        });
        if (ok && message != null)
        {
            StatusText = message;
            await Dialogs.ShowMessageAsync("Passphrase", message);
        }
    }

    [RelayCommand]
    private async Task RemovePassphraseAsync(VaultItemViewModel item)
    {
        if (!await Dialogs.ConfirmAsync("Stop requiring a passphrase",
                $"Anyone with access to the storage of '{item.Name}' will be able to read every backup in it. Continue?", "Remove passphrase", danger: true))
            return;

        SelectedVaultName = item.Name;
        bool changed = false;
        bool ok = await RunWithVaultAsync("Removing passphrase…", async (vault, repo, ct) =>
        {
            if (!await repo.RequiresPassphraseAsync(ct)) return;
            await repo.AddKeyAsync(null, ct: ct);
            Store.Update(vault.Name, v => v.Passphrase = null);
            Session.Forget(vault.Name);
            changed = true;
        });
        if (ok) StatusText = changed ? "The vault no longer needs a passphrase." : "This vault already has no passphrase.";
    }
}
