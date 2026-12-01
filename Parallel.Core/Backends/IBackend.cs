// Copyright 2026 Entex Interactive

namespace Parallel.Core.Backends
{
    /// <summary>
    /// The kinds of files stored in a vault. Each kind lives in its own folder.
    /// </summary>
    public enum FileKind
    {
        Config,
        Key,
        Pack,
        Index,
        Snapshot,
        Lock,
    }

    /// <summary>
    /// A file listed from a backend.
    /// </summary>
    public readonly record struct BackendEntry(string Name, long Size);

    /// <summary>
    /// Raised when a requested file does not exist. Backends must throw this (and only this) for missing files,
    /// so that transient errors are never mistaken for "not found".
    /// </summary>
    public sealed class BackendFileNotFoundException : Exception
    {
        public BackendFileNotFoundException(string path) : base($"File not found in vault: {path}") { }
    }

    /// <summary>
    /// Minimal storage API for a vault.
    /// <para>Every file except <see cref="FileKind.Config"/> is named after the SHA-256 of its content and is never modified after it is written.</para>
    /// </summary>
    public interface IBackend : IAsyncDisposable
    {
        /// <summary>A human readable location, used in messages.</summary>
        string Location { get; }

        /// <summary>
        /// Atomically writes a file. Readers never observe a partially written file.
        /// If a file with the same name already exists the call succeeds without changing it
        /// (names are content hashes, so the existing file has the same content).
        /// </summary>
        Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default);

        /// <summary>
        /// Reads a whole file, or a byte range of it when <paramref name="length"/> is not negative.
        /// </summary>
        /// <exception cref="BackendFileNotFoundException">The file does not exist.</exception>
        Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default);

        /// <summary>Gets the size of a file, or null if it does not exist.</summary>
        Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default);

        /// <summary>Lists all files of a kind.</summary>
        IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, CancellationToken ct = default);

        /// <summary>Deletes a file. Deleting a missing file is not an error.</summary>
        Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default);
    }

    /// <summary>
    /// Maps file kinds and names to relative paths inside a vault.
    /// </summary>
    public static class BackendLayout
    {
        public static string Folder(FileKind kind) => kind switch
        {
            FileKind.Config => string.Empty,
            FileKind.Key => "keys",
            FileKind.Pack => "blobs",
            FileKind.Index => "index",
            FileKind.Snapshot => "snapshots",
            FileKind.Lock => "locks",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        /// <summary>
        /// Gets the relative path of a file, using '/' as the separator.
        /// </summary>
        public static string RelativePath(FileKind kind, string name)
        {
            ValidateName(kind, name);
            return kind switch
            {
                FileKind.Config => "config",
                FileKind.Pack => $"blobs/{name[..2]}/{name}",
                _ => $"{Folder(kind)}/{name}",
            };
        }

        /// <summary>
        /// Rejects names that could escape the vault folder.
        /// </summary>
        public static void ValidateName(FileKind kind, string name)
        {
            if (kind == FileKind.Config) return;
            if (name.Length < 4) throw new ArgumentException($"Invalid vault file name: '{name}'", nameof(name));
            foreach (char c in name)
            {
                bool ok = c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-' or '_';
                if (!ok) throw new ArgumentException($"Invalid vault file name: '{name}'", nameof(name));
            }
        }

        /// <summary>
        /// Returns true for a valid listed name (skips temp files and foreign files).
        /// </summary>
        public static bool IsListedName(string name)
        {
            if (name.Length != 64) return false;
            foreach (char c in name)
            {
                if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            }

            return true;
        }
    }
}
