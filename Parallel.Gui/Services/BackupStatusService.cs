using System.Collections.Concurrent;
using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Model;
using Parallel.Core.Repository;

namespace Parallel.Gui.Services;

/// <summary>What the browser needs to colour one folder's entries.</summary>
public sealed class FolderBackupInfo
{
    public required string VaultName { get; init; }

    /// <summary>The folder lies inside a backed-up source (otherwise it only contains sources).</summary>
    public required bool Inside { get; init; }

    /// <summary>The vault's sources at or below this folder (only used when <see cref="Inside"/> is false).</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    public required PathFilter Filter { get; init; }

    /// <summary>Null when the vault has no snapshot of this folder yet (everything in it is new).</summary>
    public SnapshotComparer? Comparer { get; init; }

    public Tree? Folder { get; init; }
    public DateTimeOffset? SnapshotTime { get; init; }

    /// <summary>Set when the vault could not be opened without asking (for the status bar).</summary>
    public string? Problem { get; init; }

    public bool IsSkipped(string path, bool isDirectory) => Comparer?.IsSkipped(path, isDirectory) ?? Filter.IsExcluded(path, isDirectory);
}

/// <summary>An open vault, as the browser sees it: its snapshots and the rules that decide what is backed up.</summary>
public sealed record VaultView(VaultConfig Vault, Repository Repo, IReadOnlyList<(string Id, Snapshot Snapshot)> Snapshots, PathFilter Filter);

/// <summary>
/// Backup status for the file browser. Vaults are opened read-only and kept open (never asking for a passphrase: only saved
/// ones and ones typed earlier in this session are used); the snapshot list is re-read every minute or after this app changes it.
/// </summary>
public sealed class BackupStatusService
{
    private static readonly TimeSpan SnapshotRefresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(2);

    private readonly VaultStore _store;
    private readonly VaultSession _session;
    private readonly ConcurrentDictionary<string, VaultState> _vaults = new(StringComparer.OrdinalIgnoreCase);

    public BackupStatusService(VaultStore store, VaultSession session)
    {
        _store = store;
        _session = session;
        _store.SnapshotsChanged += Invalidate;
        _store.Changed += Invalidate;
    }

    /// <summary>Raised (on any thread) when cached status may be out of date.</summary>
    public event Action? Invalidated;

    public void Invalidate()
    {
        foreach (VaultState state in _vaults.Values) state.Stale = true;
        Invalidated?.Invoke();
    }

    private sealed class VaultState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Repository? Repo { get; set; }
        public string? VaultId { get; set; }
        public List<(string Id, Snapshot Snapshot)> Snapshots { get; set; } = [];
        public DateTime LoadedAt { get; set; }
        public bool Stale { get; set; }
        public DateTime FailedAt { get; set; }
        public string? Problem { get; set; }
        public bool NeedsPassphrase { get; set; }
        public ConcurrentDictionary<string, Tree> Trees { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Status information for <paramref name="folder"/>, or null when nothing configured backs it up.</summary>
    public async Task<FolderBackupInfo?> GetAsync(string folder, CancellationToken ct)
    {
        folder = PathMap.Normalize(folder);
        AppConfig config = _store.LoadConfig();
        string host = Environment.MachineName;

        FolderBackupInfo? best = null;
        foreach (VaultConfig vault in config.Vaults)
        {
            List<string> sources = vault.Sources.Select(PathMap.Normalize).ToList();
            bool inside = sources.Any(s => PathMap.IsUnder(folder, s));
            List<string> below = inside ? [] : sources.Where(s => PathMap.IsUnder(s, folder) && !s.Equals(folder, PathMap.Comparison)).ToList();
            if (!inside && below.Count == 0) continue;

            PathFilter filter = new([.. Excludes.Defaults, .. config.ExcludesFor(vault)]);
            FolderBackupInfo info;
            try
            {
                info = await InfoForAsync(vault, folder, host, inside, below, filter, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Backup status for {Folder} from vault {Vault} failed", folder, vault.Name);
                info = new FolderBackupInfo { VaultName = vault.Name, Inside = inside, Sources = below, Filter = filter, Problem = ErrorText.Describe(ex) };
            }

            // Prefer the vault with the newest snapshot; any vault that can be read beats one that cannot.
            if (best == null || Rank(info) > Rank(best)) best = info;
        }

        return best;
    }

    /// <summary>The vault that backs up <paramref name="path"/> (the one with the closest source), or null.</summary>
    public VaultConfig? VaultFor(string path)
    {
        path = PathMap.Normalize(path);
        return _store.LoadConfig().Vaults
            .Select(v => (Vault: v, Source: v.Sources.Select(PathMap.Normalize).Where(s => PathMap.IsUnder(path, s)).MaxBy(s => s.Length)))
            .Where(x => x.Source != null)
            .OrderByDescending(x => x.Source!.Length)
            .ThenByDescending(x => x.Vault.Enabled)
            .Select(x => x.Vault)
            .FirstOrDefault();
    }

    /// <summary>
    /// The open, read-only view of a vault used for status (opened without asking). Null if it can't be opened quietly.
    /// The repository stays owned by this service: don't dispose it, and use a fresh one (VaultSession) to write.
    /// </summary>
    public async Task<VaultView?> ViewAsync(string vaultName, CancellationToken ct)
    {
        AppConfig config = _store.LoadConfig();
        if (config.Find(vaultName) is not { } vault) return null;
        VaultState state = _vaults.GetOrAdd(vault.Name, _ => new VaultState());
        await state.Gate.WaitAsync(ct);
        try
        {
            if (!await EnsureOpenAsync(vault, state, ct)) return null;
            return new VaultView(vault, state.Repo!, state.Snapshots, new PathFilter([.. Excludes.Defaults, .. config.ExcludesFor(vault)]));
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>Why the vault could not be opened quietly, if it could not.</summary>
    public string? ProblemOf(string vaultName) => _vaults.TryGetValue(vaultName, out VaultState? state) ? state.Problem : null;

    private static long Rank(FolderBackupInfo info) =>
        info.Problem != null ? long.MinValue : info.SnapshotTime?.UtcTicks ?? long.MinValue + 1;

    private async Task<FolderBackupInfo> InfoForAsync(VaultConfig vault, string folder, string host, bool inside, List<string> below, PathFilter filter, CancellationToken ct)
    {
        VaultState state = _vaults.GetOrAdd(vault.Name, _ => new VaultState());
        FolderBackupInfo Unavailable(string problem) =>
            new() { VaultName = vault.Name, Inside = inside, Sources = below, Filter = filter, Problem = problem };

        await state.Gate.WaitAsync(ct);
        (string Id, Snapshot Snapshot)? latest;
        try
        {
            if (!await EnsureOpenAsync(vault, state, ct)) return Unavailable(state.Problem ?? "Vault not available.");
            latest = state.Snapshots
                .Where(s => s.Snapshot.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
                .Where(s => s.Snapshot.Paths.Any(p => PathMap.IsUnder(folder, p) || PathMap.IsUnder(p, folder)))
                .Select(s => ((string, Snapshot)?)s)
                .LastOrDefault();
        }
        finally
        {
            state.Gate.Release();
        }

        if (latest is not { } found)
            return new FolderBackupInfo { VaultName = vault.Name, Inside = inside, Sources = below, Filter = filter };

        SnapshotComparer comparer = new(state.Repo!, found.Snapshot.Tree, filter, state.Trees, AppConfig.Directory);
        Tree? tree;
        try
        {
            tree = await comparer.FindFolderAsync(folder, ct);
        }
        catch (MissingBlobException)
        {
            // Pruned by the CLI or the service since the index was read.
            state.Stale = true;
            state.Snapshots = [];
            throw;
        }

        return new FolderBackupInfo
        {
            VaultName = vault.Name, Inside = inside, Sources = below, Filter = filter,
            Comparer = comparer, Folder = tree, SnapshotTime = found.Snapshot.Time,
        };
    }

    private async Task<bool> EnsureOpenAsync(VaultConfig vault, VaultState state, CancellationToken ct)
    {
        if (state.Repo != null && state.VaultId != vault.VaultId)
        {
            await state.Repo.DisposeAsync();
            state.Repo = null;
        }

        if (state.Repo == null)
        {
            bool canRetry = state.NeedsPassphrase
                ? _session.HasPassphrase(vault.Name) || VaultConnector.TryGetPassphrase(vault) != null
                : DateTime.UtcNow - state.FailedAt >= RetryAfterFailure;
            if (!canRetry) return false;

            try
            {
                state.Repo = await _session.TryOpenQuietlyAsync(vault, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                state.Problem = ErrorText.Describe(ex);
                state.NeedsPassphrase = false;
                state.FailedAt = DateTime.UtcNow;
                return false;
            }

            if (state.Repo == null)
            {
                state.Problem = $"Unlock vault \"{vault.Name}\" (Snapshots page) to see backup status.";
                state.NeedsPassphrase = true;
                return false;
            }

            state.VaultId = vault.VaultId;
            state.NeedsPassphrase = false;
            state.Problem = null;
            state.Snapshots = await state.Repo.LoadSnapshotsAsync(ct);
            state.LoadedAt = DateTime.UtcNow;
            state.Stale = false;
            return true;
        }

        if (state.Stale || DateTime.UtcNow - state.LoadedAt >= SnapshotRefresh)
        {
            List<(string Id, Snapshot Snapshot)> snapshots = await state.Repo.LoadSnapshotsAsync(ct);
            HashSet<string> known = state.Snapshots.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            // New snapshots can reference packs written after the index was read; a forget may mean a prune.
            if (state.Stale || snapshots.Count != known.Count || snapshots.Any(s => !known.Contains(s.Id))) await state.Repo.ReloadIndexAsync(ct);
            state.Snapshots = snapshots;
            state.LoadedAt = DateTime.UtcNow;
            state.Stale = false;
        }

        return true;
    }
}
