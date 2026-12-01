using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Config;
using Parallel.Core.Repository;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

/// <summary>
/// Base for the backup pages: a vault picker over the shared configuration, plus a busy state with cancellation
/// for running one engine operation at a time.
/// </summary>
public abstract partial class VaultPageViewModel : PageViewModel
{
    private CancellationTokenSource? _cts;

    protected VaultPageViewModel(VaultStore store, VaultSession session, IDialogService dialogs)
    {
        Store = store;
        Session = session;
        Dialogs = dialogs;
        store.Changed += ReloadVaults;
        ReloadVaults();
    }

    protected VaultStore Store { get; }
    protected VaultSession Session { get; }
    protected IDialogService Dialogs { get; }

    public ObservableCollection<string> VaultNames { get; } = [];

    [ObservableProperty] public partial string? SelectedVaultName { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    /// <summary>Progress of the running operation, 0..1; ignored while <see cref="ProgressIndeterminate"/>.</summary>
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; } = true;

    public bool IsIdle => !IsBusy;
    public bool HasVaults => VaultNames.Count > 0;
    public bool HasNoVaults => VaultNames.Count == 0;

    /// <summary>The selected vault's current configuration (reloaded from disk).</summary>
    protected VaultConfig? SelectedVault => SelectedVaultName is { } name ? Store.Find(name) : null;

    public override void OnActivated() => ReloadVaults();

    protected void ReloadVaults()
    {
        string? keep = SelectedVaultName;
        IReadOnlyList<VaultConfig> vaults;
        try
        {
            vaults = Store.LoadVaults();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            StatusText = "Could not read the configuration: " + ex.Message;
            vaults = [];
        }

        List<string> names = vaults.Select(v => v.Name).ToList();
        if (!names.SequenceEqual(VaultNames))
        {
            VaultNames.Clear();
            foreach (string name in names) VaultNames.Add(name);
        }

        SelectedVaultName = keep != null && names.Contains(keep) ? keep : names.FirstOrDefault();
        OnPropertyChanged(nameof(HasVaults));
        OnPropertyChanged(nameof(HasNoVaults));
        OnVaultsReloaded();
    }

    protected virtual void OnVaultsReloaded()
    {
    }

    partial void OnSelectedVaultNameChanged(string? value) => OnSelectedVaultChanged();

    /// <summary>Called when the user picks another vault.</summary>
    protected virtual void OnSelectedVaultChanged()
    {
    }

    /// <summary>
    /// Opens the selected vault and runs <paramref name="work"/> on a background thread. Errors are shown in a dialog.
    /// Returns false if nothing ran, the user cancelled, or it failed.
    /// </summary>
    protected async Task<bool> RunWithVaultAsync(string busyText, Func<VaultConfig, Repository, CancellationToken, Task> work)
    {
        if (IsBusy || SelectedVault is not { } vault) return false;

        IsBusy = true;
        StatusText = busyText;
        CancellationToken ct = BeginCancellable();
        try
        {
            await Task.Run(async () =>
            {
                await using Repository repo = await Session.OpenAsync(vault, ct);
                await work(vault, repo, ct);
            }, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[{Vault}] {Operation} failed", vault.Name, busyText);
            StatusText = "Failed: " + ErrorText.Describe(ex);
            await Dialogs.ShowMessageAsync(Title, ErrorText.Describe(ex));
            return false;
        }
        finally
        {
            IsBusy = false;
            EndCancellable();
        }
    }

    /// <summary>Starts a cancellation scope for an operation the page's Cancel button can stop.</summary>
    protected CancellationToken BeginCancellable()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    protected void EndCancellable()
    {
        _cts?.Dispose();
        _cts = null;
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();
}
