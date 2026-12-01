// Copyright 2026 Entex Interactive

using System.Runtime.CompilerServices;

namespace Parallel.Core.Backends
{
    /// <summary>
    /// A vault on a local or mounted file system (external drive, NAS share).
    /// </summary>
    public sealed class LocalBackend : IBackend
    {
        private readonly string _root;

        public LocalBackend(string root)
        {
            _root = Path.GetFullPath(root);
        }

        public string Location => _root;

        private string FullPath(FileKind kind, string name)
        {
            return Path.Combine(_root, BackendLayout.RelativePath(kind, name).Replace('/', Path.DirectorySeparatorChar));
        }

        public async Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            if (File.Exists(path)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = $"{path}.tmp-{Guid.NewGuid():N}";
            try
            {
                await using (FileStream fs = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                {
                    await fs.WriteAsync(data, ct);
                    await fs.FlushAsync(ct);
                    fs.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(temp, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Another writer stored the same content-addressed file first.
                }
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public async Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            FileStream fs;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.Asynchronous);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new BackendFileNotFoundException(path);
            }

            await using (fs)
            {
                long available = fs.Length - offset;
                if (offset < 0 || available < 0) throw new IOException($"Read past end of {path}");
                int count = length < 0 ? checked((int)available) : length;
                if (count > available) throw new IOException($"Read past end of {path}");

                byte[] buffer = new byte[count];
                fs.Position = offset;
                await fs.ReadExactlyAsync(buffer, ct);
                return buffer;
            }
        }

        public Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            FileInfo fi = new(FullPath(kind, name));
            return Task.FromResult(fi.Exists ? fi.Length : (long?)null);
        }

        public async IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, [EnumeratorCancellation] CancellationToken ct = default)
        {
            string folder = Path.Combine(_root, BackendLayout.Folder(kind));
            if (kind == FileKind.Config || !Directory.Exists(folder)) yield break;

            SearchOption option = kind == FileKind.Pack ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (string file in Directory.EnumerateFiles(folder, "*", option))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                if (!BackendLayout.IsListedName(name)) continue;
                yield return new BackendEntry(name, new FileInfo(file).Length);
            }

            await Task.CompletedTask;
        }

        public Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            if (File.Exists(path))
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
