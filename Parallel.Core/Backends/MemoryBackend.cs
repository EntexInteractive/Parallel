// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Parallel.Core.Backends
{
    /// <summary>
    /// An in-memory vault. Used by tests.
    /// </summary>
    public class MemoryBackend : IBackend
    {
        protected readonly ConcurrentDictionary<string, byte[]> Files = new();

        public string Location => "memory";

        public IReadOnlyDictionary<string, byte[]> Contents => Files;

        public virtual Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Files.TryAdd(BackendLayout.RelativePath(kind, name), data.ToArray());
            return Task.CompletedTask;
        }

        public virtual Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default)
        {
            string path = BackendLayout.RelativePath(kind, name);
            if (!Files.TryGetValue(path, out byte[]? data)) throw new BackendFileNotFoundException(path);
            int count = length < 0 ? data.Length - (int)offset : length;
            if (offset < 0 || offset + count > data.Length) throw new IOException($"Read past end of {path}");
            return Task.FromResult(data.AsSpan((int)offset, count).ToArray());
        }

        public Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            return Task.FromResult(Files.TryGetValue(BackendLayout.RelativePath(kind, name), out byte[]? data) ? data.Length : (long?)null);
        }

        public async IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (kind == FileKind.Config) yield break;
            string prefix = BackendLayout.Folder(kind) + "/";
            foreach (KeyValuePair<string, byte[]> kv in Files.ToArray())
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                yield return new BackendEntry(kv.Key[(kv.Key.LastIndexOf('/') + 1)..], kv.Value.Length);
            }

            await Task.CompletedTask;
        }

        public virtual Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            Files.TryRemove(BackendLayout.RelativePath(kind, name), out _);
            return Task.CompletedTask;
        }

        /// <summary>Overwrites a stored file. Only for tests that simulate corruption.</summary>
        public void Corrupt(string relativePath, Func<byte[], byte[]> mutate)
        {
            Files[relativePath] = mutate(Files[relativePath]);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
