using Avalonia.Threading;
using Parallel.Core.Config;
using Parallel.Core.Engine;

namespace Parallel.Gui.Services;

/// <summary>
/// Reads and writes the vault configuration shared with the command-line tool (Configuration.json).
/// Every change reloads the file first, so edits made by the CLI or the service in the meantime are kept.
/// </summary>
public sealed class VaultStore
{
    private readonly Lock _gate = new();

    /// <summary>Raised on the UI thread after the configuration was changed through this store.</summary>
    public event Action? Changed;

    /// <summary>Raised (on any thread) after this app saved or removed snapshots, so views showing backup state can refresh.</summary>
    public event Action? SnapshotsChanged;

    public void NotifySnapshotsChanged() => SnapshotsChanged?.Invoke();

    public AppConfig LoadConfig()
    {
        lock (_gate) return AppConfig.Load();
    }

    /// <summary>The global ignore rules (<see cref="AppConfig.Ignore"/>).</summary>
    public IReadOnlyList<string> LoadIgnore()
    {
        lock (_gate) return AppConfig.Load().Ignore;
    }

    /// <summary>A filter for the global ignore rules, used by the duplicate finder and the cleaner.</summary>
    public PathFilter IgnoreFilter() => new(LoadIgnore());

    public void UpdateIgnore(Action<List<string>> change)
    {
        lock (_gate)
        {
            AppConfig config = AppConfig.Load();
            change(config.Ignore);
            config.Save();
        }

        RaiseChanged();
    }

    public IReadOnlyList<VaultConfig> LoadVaults()
    {
        lock (_gate) return AppConfig.Load().Vaults;
    }

    public VaultConfig? Find(string name)
    {
        lock (_gate) return AppConfig.Load().Find(name);
    }

    /// <summary>Applies <paramref name="change"/> to the current copy of one vault and saves. Returns false if it no longer exists.</summary>
    public bool Update(string vaultName, Action<VaultConfig> change)
    {
        lock (_gate)
        {
            AppConfig config = AppConfig.Load();
            VaultConfig? vault = config.Find(vaultName);
            if (vault is null) return false;
            change(vault);
            config.Save();
        }

        RaiseChanged();
        return true;
    }

    public void Add(VaultConfig vault)
    {
        lock (_gate)
        {
            AppConfig config = AppConfig.Load();
            if (config.Find(vault.Name) != null) throw new VaultConfigException($"A vault named '{vault.Name}' already exists.");
            config.Vaults.Add(vault);
            config.Save();
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Changed?.Invoke();
        else Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    public void Remove(string vaultName)
    {
        lock (_gate)
        {
            AppConfig config = AppConfig.Load();
            config.Vaults.RemoveAll(v => v.Name.Equals(vaultName, StringComparison.OrdinalIgnoreCase));
            config.Save();
        }

        RaiseChanged();
    }
}
