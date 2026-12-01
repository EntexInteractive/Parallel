using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Repository;

namespace Parallel.Gui.Services;

/// <summary>
/// Saves a new version shortly after files change, for every vault with <see cref="VaultConfig.ContinuousVersions"/> on, while the app runs.
/// <para>Each vault gets a <see cref="ChangeWatcher"/> on its sources. A full comparison runs at start-up (changes made while the app
/// was closed), when the watcher may have missed events, and when the user asks for a backup. Old versions are forgotten after each
/// save according to the vault's retention policy; pruning stays a manual step.</para>
/// <para>Vaults are opened without asking: one that needs a passphrase that is not saved (or typed this session) is skipped and
/// reported in <see cref="Status"/>.</para>
/// </summary>
public sealed class ContinuousVersionService : IAsyncDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryOpen = TimeSpan.FromMinutes(5);

    private readonly VaultStore _store;
    private readonly VaultSession _session;
    private readonly Dictionary<string, Runner> _runners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private bool _started;

    public ContinuousVersionService(VaultStore store, VaultSession session)
    {
        _store = store;
        _session = session;
        _store.Changed += () => { if (_started) Reconcile(); };
    }

    /// <summary>Raised (on any thread) when <see cref="Status"/> changes.</summary>
    public event Action? StatusChanged;

    /// <summary>One line per vault, for the status bar.</summary>
    public IReadOnlyDictionary<string, string> Status
    {
        get
        {
            lock (_gate) return _runners.ToDictionary(r => r.Key, r => r.Value.Status, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Start()
    {
        _started = true;
        Reconcile();
    }

    /// <summary>Saves a version now: of everything, or (faster) after the given paths changed.</summary>
    public bool BackUpNow(string vaultName, IReadOnlyList<string>? changed = null)
    {
        lock (_gate)
        {
            if (!_runners.TryGetValue(vaultName, out Runner? runner)) return false;
            runner.Request(changed);
            return true;
        }
    }

    /// <summary>Starts, restarts (sources or rules changed) or stops a runner per vault to match the configuration.</summary>
    private void Reconcile()
    {
        AppConfig config = _store.LoadConfig();
        lock (_gate)
        {
            Dictionary<string, string> wanted = config.Vaults
                .Where(v => v.Enabled && v.ContinuousVersions && v.Sources.Count > 0)
                .ToDictionary(v => v.Name, v => Signature(config, v), StringComparer.OrdinalIgnoreCase);

            foreach ((string name, Runner runner) in _runners.ToList())
            {
                if (wanted.TryGetValue(name, out string? sig) && sig == runner.Signature) continue;
                _runners.Remove(name);
                _ = runner.DisposeAsync().AsTask();
            }

            foreach ((string name, string sig) in wanted)
            {
                if (_runners.ContainsKey(name)) continue;
                Runner runner = new(this, name, sig);
                _runners[name] = runner;
                runner.Start();
            }
        }

        StatusChanged?.Invoke();
    }

    private static string Signature(AppConfig config, VaultConfig v) =>
        string.Join("\n", [v.VaultId ?? "", .. v.Sources, "|", .. config.ExcludesFor(v)]);

    public async ValueTask DisposeAsync()
    {
        List<Runner> runners;
        lock (_gate)
        {
            runners = _runners.Values.ToList();
            _runners.Clear();
        }

        foreach (Runner runner in runners) await runner.DisposeAsync();
    }

    private sealed class Runner(ContinuousVersionService owner, string vaultName, string signature) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private ChangeWatcher? _watcher;
        private Task? _loop;

        public string Signature { get; } = signature;
        public string Status { get; private set; } = "Starting…";

        public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

        public void Request(IReadOnlyList<string>? changed)
        {
            if (_watcher == null) return;
            if (changed == null) _watcher.RequestFullScan();
            else _watcher.RequestPaths(changed);
        }

        private void SetStatus(string status)
        {
            Status = status;
            owner.StatusChanged?.Invoke();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            Repository? repo = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    AppConfig config = owner._store.LoadConfig();
                    VaultConfig? vault = config.Find(vaultName);
                    if (vault == null) return;
                    IReadOnlyList<string> ignore = config.Ignore;

                    if (repo == null)
                    {
                        try
                        {
                            repo = await owner._session.TryOpenQuietlyAsync(vault, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            SetStatus($"Not saving versions: {ErrorText.Describe(ex)}");
                            await Task.Delay(RetryOpen, ct);
                            continue;
                        }

                        if (repo == null)
                        {
                            SetStatus("Not saving versions: unlock the vault once (or save its passphrase).");
                            await Task.Delay(RetryOpen, ct);
                            continue;
                        }

                        _watcher ??= new ChangeWatcher(vault.Sources, new PathFilter([.. Excludes.Defaults, .. config.ExcludesFor(vault)]), Quiet, MaxDelay, AppConfig.Directory);
                        _watcher.RequestFullScan(); // Catch up on what changed while the app was closed.
                        SetStatus("Watching for changes");
                    }

                    ChangeBatch batch = await _watcher!.WaitAsync(ct);
                    SetStatus(batch.FullScan ? "Checking everything for changes…" : $"Saving {batch.Paths.Count:N0} changed item(s)…");
                    try
                    {
                        (BackupResult backup, int forgotten) = await VaultJobs.SaveVersionAsync(repo, vault, ignore, batch, null, ct);
                        string when = DateTime.Now.ToString("t");
                        SetStatus(backup.Skipped ? $"Up to date ({when})" : $"Version saved at {when}" + (backup.Errors.Count > 0 ? $", {backup.Errors.Count:N0} item(s) could not be read" : ""));
                        if (!backup.Skipped || forgotten > 0) owner._store.NotifySnapshotsChanged();
                    }
                    catch (VaultLockedException)
                    {
                        SetStatus("Vault busy (another program is pruning); trying again shortly.");
                        _watcher.RequestPaths(batch.Paths, batch.FullScan);
                        await Task.Delay(TimeSpan.FromMinutes(1), ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warning(ex, "[{Vault}] Saving a version failed", vaultName);
                        SetStatus($"Saving a version failed: {ErrorText.Describe(ex)}");
                        _watcher.RequestPaths(batch.Paths, batch.FullScan);
                        await repo.DisposeAsync();
                        repo = null; // Reopen: the vault may have been unplugged or changed.
                        await Task.Delay(TimeSpan.FromMinutes(1), ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (repo != null) await repo.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { if (_loop != null) await _loop; } catch { /* already logged */ }
            _watcher?.Dispose();
            _cts.Dispose();
        }
    }
}
