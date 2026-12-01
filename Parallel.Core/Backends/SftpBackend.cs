// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Parallel.Core.Backends
{
    /// <summary>
    /// A vault on an SSH server, accessed over SFTP.
    /// </summary>
    public sealed class SftpBackend : IBackend
    {
        private const int PoolSize = 4;

        private readonly ConnectionInfo _connection;
        private readonly string _root;
        private readonly string? _expectedHostKey;
        private readonly ConcurrentBag<SftpClient> _idle = new();
        private readonly List<SftpClient> _all = new();
        private readonly SemaphoreSlim _slots = new(PoolSize, PoolSize);
        private readonly ConcurrentDictionary<string, bool> _knownDirs = new();

        /// <summary>
        /// The SHA-256 fingerprint (base64) of the server's host key, seen on the first connection.
        /// </summary>
        public string? ObservedHostKey { get; private set; }

        /// <param name="host">Host name, optionally with ":port".</param>
        /// <param name="root">Absolute vault folder on the server.</param>
        /// <param name="username">Login user.</param>
        /// <param name="password">Password, or the passphrase of <paramref name="privateKeyFile"/>.</param>
        /// <param name="privateKeyFile">Optional private key file for key authentication.</param>
        /// <param name="hostKeySha256">Expected host key fingerprint. When set, connections to a server with any other key are refused.</param>
        public SftpBackend(string host, string root, string username, string? password, string? privateKeyFile, string? hostKeySha256)
        {
            int port = 22;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && int.TryParse(host[(colon + 1)..], out int parsed))
            {
                port = parsed;
                host = host[..colon];
            }

            List<AuthenticationMethod> methods = new();
            if (!string.IsNullOrEmpty(privateKeyFile))
            {
                PrivateKeyFile key = string.IsNullOrEmpty(password) ? new PrivateKeyFile(privateKeyFile) : new PrivateKeyFile(privateKeyFile, password);
                methods.Add(new PrivateKeyAuthenticationMethod(username, key));
            }
            else
            {
                methods.Add(new PasswordAuthenticationMethod(username, password ?? string.Empty));
            }

            _connection = new ConnectionInfo(host, port, username, methods.ToArray());
            _root = "/" + root.Replace('\\', '/').Trim('/');
            _expectedHostKey = hostKeySha256;
        }

        public string Location => $"sftp://{_connection.Username}@{_connection.Host}:{_connection.Port}{_root}";

        private string FullPath(FileKind kind, string name) => $"{_root}/{BackendLayout.RelativePath(kind, name)}";

        private SftpClient CreateClient()
        {
            SftpClient client = new(_connection);
            client.HostKeyReceived += (_, e) =>
            {
                ObservedHostKey = e.FingerPrintSHA256;
                e.CanTrust = string.IsNullOrEmpty(_expectedHostKey) || string.Equals(e.FingerPrintSHA256, _expectedHostKey, StringComparison.Ordinal);
            };
            client.Connect();
            lock (_all) _all.Add(client);
            return client;
        }

        private async Task<T> UseAsync<T>(Func<SftpClient, T> action, CancellationToken ct)
        {
            await _slots.WaitAsync(ct);
            SftpClient? client = null;
            try
            {
                if (!_idle.TryTake(out client)) client = await Task.Run(CreateClient, ct);
                if (!client.IsConnected) await Task.Run(client.Connect, ct);
                SftpClient c = client;
                return await Task.Run(() => action(c), ct);
            }
            finally
            {
                if (client != null) _idle.Add(client);
                _slots.Release();
            }
        }

        private void EnsureDirectory(SftpClient client, string dir)
        {
            if (_knownDirs.ContainsKey(dir)) return;
            string current = string.Empty;
            foreach (string part in dir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current += "/" + part;
                if (_knownDirs.ContainsKey(current)) continue;
                if (!client.Exists(current))
                {
                    try
                    {
                        client.CreateDirectory(current);
                    }
                    catch (SshException) when (client.Exists(current))
                    {
                        // Created concurrently.
                    }
                }

                _knownDirs[current] = true;
            }
        }

        public Task PutAsync(FileKind kind, string name, ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            byte[] bytes = data.ToArray();
            return UseAsync(client =>
            {
                if (client.Exists(path)) return true;
                EnsureDirectory(client, path[..path.LastIndexOf('/')]);

                string temp = $"{path}.tmp-{Guid.NewGuid():N}";
                try
                {
                    using (MemoryStream ms = new(bytes, writable: false))
                    {
                        client.UploadFile(ms, temp);
                    }

                    try
                    {
                        client.RenameFile(temp, path);
                    }
                    catch (SshException) when (client.Exists(path))
                    {
                        // Same content already stored by another writer.
                    }
                }
                finally
                {
                    if (client.Exists(temp)) client.DeleteFile(temp);
                }

                return true;
            }, ct);
        }

        public Task<byte[]> GetAsync(FileKind kind, string name, long offset = 0, int length = -1, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            return UseAsync(client =>
            {
                SftpFileStream stream;
                try
                {
                    stream = client.OpenRead(path);
                }
                catch (SftpPathNotFoundException)
                {
                    throw new BackendFileNotFoundException(path);
                }

                using (stream)
                {
                    long available = stream.Length - offset;
                    int count = length < 0 ? checked((int)available) : length;
                    if (offset < 0 || count > available) throw new IOException($"Read past end of {path}");
                    stream.Seek(offset, SeekOrigin.Begin);
                    byte[] buffer = new byte[count];
                    stream.ReadExactly(buffer);
                    return buffer;
                }
            }, ct);
        }

        public Task<long?> StatAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            return UseAsync(client =>
            {
                try
                {
                    return (long?)client.GetAttributes(path).Size;
                }
                catch (SftpPathNotFoundException)
                {
                    return null;
                }
            }, ct);
        }

        public async IAsyncEnumerable<BackendEntry> ListAsync(FileKind kind, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (kind == FileKind.Config) yield break;

            string folder = $"{_root}/{BackendLayout.Folder(kind)}";
            List<BackendEntry> entries = await UseAsync(client =>
            {
                List<BackendEntry> result = new();
                if (!client.Exists(folder)) return result;

                Stack<string> pending = new();
                pending.Push(folder);
                while (pending.Count > 0)
                {
                    foreach (ISftpFile file in client.ListDirectory(pending.Pop()))
                    {
                        if (file.Name is "." or "..") continue;
                        if (file.IsDirectory)
                        {
                            if (kind == FileKind.Pack) pending.Push(file.FullName);
                            continue;
                        }

                        if (BackendLayout.IsListedName(file.Name)) result.Add(new BackendEntry(file.Name, file.Length));
                    }
                }

                return result;
            }, ct);

            foreach (BackendEntry entry in entries) yield return entry;
        }

        public Task DeleteAsync(FileKind kind, string name, CancellationToken ct = default)
        {
            string path = FullPath(kind, name);
            return UseAsync(client =>
            {
                try
                {
                    client.DeleteFile(path);
                }
                catch (SftpPathNotFoundException)
                {
                    // Already gone.
                }

                return true;
            }, ct);
        }

        public ValueTask DisposeAsync()
        {
            lock (_all)
            {
                foreach (SftpClient client in _all)
                {
                    if (client.IsConnected) client.Disconnect();
                    client.Dispose();
                }

                _all.Clear();
            }

            return ValueTask.CompletedTask;
        }
    }
}
