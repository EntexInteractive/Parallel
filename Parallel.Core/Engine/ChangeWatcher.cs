// Copyright 2026 Entex Interactive

namespace Parallel.Core.Engine
{
    /// <summary>What changed since the last batch. <see cref="FullScan"/> means changes may have been missed, so everything must be compared.</summary>
    public sealed record ChangeBatch(IReadOnlyList<string> Paths, bool FullScan);

    /// <summary>
    /// Watches backup sources and hands out batches of changed paths once things have been quiet for a while.
    /// <para>A burst of saves becomes one batch: a batch is ready after <c>quiet</c> without changes, or <c>maxDelay</c> after its first change.
    /// When the operating system drops events (buffer overflow) or a watcher fails, the next batch asks for a full scan.</para>
    /// </summary>
    public sealed class ChangeWatcher : IDisposable
    {
        /// <summary>Above this many paths a full scan is cheaper than checking each one.</summary>
        public const int MaxPaths = 5000;

        private readonly List<FileSystemWatcher> _watchers = new();
        private readonly HashSet<string> _paths = new(PathMap.Comparer);
        private readonly object _lock = new();
        private readonly PathFilter _filter;
        private readonly string? _skipDirectory;
        private readonly TimeSpan _quiet;
        private readonly TimeSpan _maxDelay;
        private readonly SemaphoreSlim _signal = new(0);
        private DateTime _first, _last;
        private bool _fullScan;

        /// <param name="sources">Files and folders to watch (folders recursively).</param>
        /// <param name="filter">Ignored paths never start a batch.</param>
        /// <param name="skipDirectory">A folder never backed up (Parallel's own configuration and cache).</param>
        public ChangeWatcher(IEnumerable<string> sources, PathFilter filter, TimeSpan quiet, TimeSpan maxDelay, string? skipDirectory = null)
        {
            _filter = filter;
            _quiet = quiet;
            _maxDelay = maxDelay;
            _skipDirectory = skipDirectory == null ? null : PathMap.Normalize(skipDirectory);

            foreach (string source in sources.Select(PathMap.Normalize).Distinct(PathMap.Comparer))
            {
                FileSystemWatcher watcher;
                if (Directory.Exists(source))
                {
                    watcher = new FileSystemWatcher(source) { IncludeSubdirectories = true };
                }
                else if (Path.GetDirectoryName(source) is { } dir && Directory.Exists(dir))
                {
                    watcher = new FileSystemWatcher(dir, Path.GetFileName(source)) { IncludeSubdirectories = false };
                }
                else
                {
                    continue; // Not there (yet); the full scans will notice when it appears.
                }

                watcher.InternalBufferSize = 64 * 1024;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime;
                watcher.Changed += (_, e) => Add(e.FullPath);
                watcher.Created += (_, e) => Add(e.FullPath);
                watcher.Deleted += (_, e) => Add(e.FullPath);
                watcher.Renamed += (_, e) =>
                {
                    Add(e.OldFullPath);
                    Add(e.FullPath);
                };
                watcher.Error += (_, _) => RequestFullScan();
                try
                {
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    watcher.Dispose();
                    Log.Warning(ex, "Cannot watch {Path} for changes", source);
                }
            }
        }

        /// <summary>The number of sources being watched.</summary>
        public int Watching => _watchers.Count;

        /// <summary>Asks for a batch that compares everything, right away (e.g. at startup or when the user asks for a backup).</summary>
        public void RequestFullScan()
        {
            lock (_lock)
            {
                if (!_fullScan && _paths.Count == 0) _first = DateTime.UtcNow;
                _fullScan = true;
                _last = DateTime.UtcNow - _quiet; // Asked for: no need to wait for quiet.
            }

            _signal.Release();
        }

        /// <summary>Adds paths to the next batch (for example ones a failed backup did not save), handed out without waiting for quiet.</summary>
        public void RequestPaths(IEnumerable<string> paths, bool fullScan = false)
        {
            lock (_lock)
            {
                if (_paths.Count == 0 && !_fullScan) _first = DateTime.UtcNow - _maxDelay;
                foreach (string path in paths)
                {
                    if (_paths.Count > MaxPaths) break;
                    _paths.Add(PathMap.Normalize(path));
                }

                _fullScan |= fullScan;
                _last = DateTime.UtcNow - _quiet;
            }

            _signal.Release();
        }

        /// <summary>Waits for changes, then for them to settle, and returns them.</summary>
        public async Task<ChangeBatch> WaitAsync(CancellationToken ct)
        {
            while (true)
            {
                await _signal.WaitAsync(ct);
                while (true)
                {
                    TimeSpan wait;
                    lock (_lock)
                    {
                        if (_paths.Count == 0 && !_fullScan) break; // Already handed out.
                        DateTime now = DateTime.UtcNow;
                        TimeSpan sinceLast = now - _last;
                        TimeSpan sinceFirst = now - _first;
                        if (sinceLast >= _quiet || sinceFirst >= _maxDelay)
                        {
                            ChangeBatch batch = new(_paths.ToList(), _fullScan || _paths.Count > MaxPaths);
                            _paths.Clear();
                            _fullScan = false;
                            while (_signal.CurrentCount > 0) _signal.Wait(0);
                            return batch;
                        }

                        wait = Min(_quiet - sinceLast, _maxDelay - sinceFirst);
                    }

                    await Task.Delay(wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait, ct);
                }
            }
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private void Add(string path)
        {
            if (_skipDirectory != null && PathMap.IsUnder(path, _skipDirectory)) return;
            bool isDir = Directory.Exists(path);
            if (_filter.IsExcluded(path, isDir)) return;

            lock (_lock)
            {
                if (_paths.Count == 0 && !_fullScan) _first = DateTime.UtcNow;
                _last = DateTime.UtcNow;
                if (_paths.Count <= MaxPaths) _paths.Add(path);
            }

            _signal.Release();
        }

        public void Dispose()
        {
            foreach (FileSystemWatcher watcher in _watchers) watcher.Dispose();
            _watchers.Clear();
            _signal.Dispose();
        }
    }
}
