// Copyright 2026 Entex Interactive

using System.Diagnostics;
using System.Security.Cryptography;
using Parallel.Core.Backends;
using Parallel.Core.Model;

namespace Parallel.Core.Repository
{
    /// <summary>
    /// A lock file in the vault. It is refreshed periodically and removed on dispose.
    /// Locks that are not refreshed for <see cref="StaleAfter"/>, or whose process no longer exists on this host, are ignored.
    /// </summary>
    public sealed class VaultLock : IAsyncDisposable
    {
        public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(5);

        private readonly Repository _repo;
        private readonly bool _exclusive;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _refresher;
        private string _name;

        private VaultLock(Repository repo, bool exclusive, string name)
        {
            _repo = repo;
            _exclusive = exclusive;
            _name = name;
            _refresher = Task.Run(RefreshLoopAsync);
        }

        internal static async Task<VaultLock> AcquireAsync(Repository repo, bool exclusive, CancellationToken ct)
        {
            await ThrowIfConflictAsync(repo, exclusive, ownName: null, ct);
            string name = await WriteAsync(repo, exclusive, ct);

            // Re-check after writing to catch a competing writer that raced us.
            try
            {
                await ThrowIfConflictAsync(repo, exclusive, name, ct);
            }
            catch
            {
                await repo.Backend.DeleteAsync(FileKind.Lock, name, CancellationToken.None);
                throw;
            }

            return new VaultLock(repo, exclusive, name);
        }

        private static async Task<string> WriteAsync(Repository repo, bool exclusive, CancellationToken ct)
        {
            LockFile file = new()
            {
                Host = Environment.MachineName,
                User = Environment.UserName,
                Pid = Environment.ProcessId,
                Time = DateTimeOffset.UtcNow,
                Exclusive = exclusive,
                Nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            };
            return await repo.SaveFileAsync(FileKind.Lock, file, ct);
        }

        private static async Task ThrowIfConflictAsync(Repository repo, bool exclusive, string? ownName, CancellationToken ct)
        {
            foreach (string name in await repo.ListAsync(FileKind.Lock, ct))
            {
                if (name == ownName) continue;

                LockFile other;
                try
                {
                    other = await repo.LoadFileAsync<LockFile>(FileKind.Lock, name, ct);
                }
                catch (Exception ex) when (ex is CorruptDataException or BackendFileNotFoundException)
                {
                    continue; // Removed while listing, or unreadable garbage.
                }

                if (IsStale(other)) continue;
                if (exclusive || other.Exclusive)
                {
                    string kind = other.Exclusive ? "an exclusive" : "a";
                    throw new VaultLockedException($"The vault is locked: {kind} lock is held by {other.User}@{other.Host} (pid {other.Pid}) since {other.Time.ToLocalTime():g}. " +
                                                   $"If that process is gone the lock expires {StaleAfter.TotalMinutes:N0} minutes after its last refresh.");
                }
            }
        }

        internal static bool IsStale(LockFile file)
        {
            if (DateTimeOffset.UtcNow - file.Time > StaleAfter) return true;
            if (!string.Equals(file.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
            if (file.Pid == Environment.ProcessId) return false;
            try
            {
                using Process process = Process.GetProcessById(file.Pid);
                return process.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        /// <summary>Removes locks that are stale. Returns how many were removed.</summary>
        public static async Task<int> RemoveStaleAsync(Repository repo, CancellationToken ct = default)
        {
            int removed = 0;
            foreach (string name in await repo.ListAsync(FileKind.Lock, ct))
            {
                try
                {
                    if (!IsStale(await repo.LoadFileAsync<LockFile>(FileKind.Lock, name, ct))) continue;
                }
                catch (CorruptDataException)
                {
                    // Unreadable lock: remove it.
                }

                await repo.Backend.DeleteAsync(FileKind.Lock, name, ct);
                removed++;
            }

            return removed;
        }

        private async Task RefreshLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(RefreshEvery, _stop.Token);
                    string fresh = await WriteAsync(_repo, _exclusive, _stop.Token);
                    string old = _name;
                    _name = fresh;
                    await _repo.Backend.DeleteAsync(FileKind.Lock, old, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to refresh vault lock");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _refresher; } catch (OperationCanceledException) { }
            await _repo.Backend.DeleteAsync(FileKind.Lock, _name, CancellationToken.None);
            _stop.Dispose();
        }
    }
}
