// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;

namespace Parallel.Core.Backends
{
    /// <summary>
    /// Retries transient failures with exponential backoff. "Not found" is never retried and never invented.
    /// </summary>
    public sealed class RetryBackend : IBackend
    {
        private readonly IBackend _inner;
        private readonly int _attempts;
        private readonly TimeSpan _baseDelay;

        public RetryBackend(IBackend inner, int attempts = 6, TimeSpan? baseDelay = null)
        {
            _inner = inner;
            _attempts = Math.Max(1, attempts);
            _baseDelay = baseDelay ?? TimeSpan.FromSeconds(1);
        }

        public IBackend Inner => _inner;

        public string Location => _inner.Location;

        private async Task<T> RetryAsync<T>(Func<Task<T>> action, string what, CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await action();
                }
                catch (Exception ex) when (attempt < _attempts && ex is not BackendFileNotFoundException && ex is not OperationCanceledException && ex is not ArgumentException)
                {
                    TimeSpan delay = TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                    Log.Warning("Vault operation '{What}' failed (attempt {Attempt}/{Max}), retrying in {Delay}: {Error}", what, attempt, _attempts, delay, ex.Message);
                    await Task.Delay(delay, ct);
                }
            }
        }

        public Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            return RetryAsync(async () => { await _inner.PutAsync(kind, name, data, ct); return true; }, $"put {kind}/{name}", ct);
        }

        public Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default)
        {
            return RetryAsync(() => _inner.GetAsync(kind, name, offset, length, ct), $"get {kind}/{name}", ct);
        }

        public Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            return RetryAsync(() => _inner.StatAsync(kind, name, ct), $"stat {kind}/{name}", ct);
        }

        public async IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, [EnumeratorCancellation] CancellationToken ct = default)
        {
            // Listing is materialized so that a failure halfway can be retried from the start.
            List<BackendEntry> entries = await RetryAsync(async () =>
            {
                List<BackendEntry> list = new();
                await foreach (BackendEntry entry in _inner.ListAsync(kind, ct)) list.Add(entry);
                return list;
            }, $"list {kind}", ct);

            foreach (BackendEntry entry in entries) yield return entry;
        }

        public Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            return RetryAsync(async () => { await _inner.DeleteAsync(kind, name, ct); return true; }, $"delete {kind}/{name}", ct);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
