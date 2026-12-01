using System.IO.Enumeration;
using System.Threading.Channels;

namespace Parallel.Core.Files.Scanning;

public sealed record ScanProgress(long Files, long Directories, long Bytes, string? CurrentPath);

/// <summary>
/// Builds an <see cref="FsNode"/> tree for a directory using several parallel workers.
/// Reparse points (symlinks / junctions) are skipped to avoid cycles and double counting.
/// </summary>
public sealed class DirectoryScanner
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public int MaxParallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

    public async Task<FsNode> ScanAsync(string rootPath, IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (fullPath.Length == 0 || !Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Directory not found: {rootPath}");
        // Keep the separator for drive roots such as "C:\".
        if (Path.GetPathRoot(fullPath) is { } pathRoot && pathRoot.TrimEnd('\\', '/') == fullPath)
            fullPath = pathRoot;

        var root = new FsNode(fullPath, null, isDirectory: true)
        {
            LastWriteUtc = Directory.GetLastWriteTimeUtc(fullPath),
        };

        var state = new ScanState { Pending = 1 };
        var channel = Channel.CreateUnbounded<FsNode>();
        channel.Writer.TryWrite(root);

        using var reportCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reporter = progress is null ? Task.CompletedTask : ReportLoopAsync(state, progress, reportCts.Token);

        var workers = new Task[MaxParallelism];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = Task.Run(() => WorkerAsync(channel, state, cancellationToken), cancellationToken);

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            channel.Writer.TryComplete();
            reportCts.Cancel();
            try { await reporter.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        await Task.Run(() => Rollup(root), cancellationToken).ConfigureAwait(false);
        progress?.Report(new ScanProgress(root.FileCount, root.DirectoryCount, root.Size, null));
        return root;
    }

    private static async Task WorkerAsync(Channel<FsNode> channel, ScanState state, CancellationToken ct)
    {
        await foreach (var dir in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                ProcessDirectory(dir, channel.Writer, state, ct);
            }
            finally
            {
                if (Interlocked.Decrement(ref state.Pending) == 0)
                    channel.Writer.TryComplete();
            }
        }
    }

    private readonly record struct EntryData(string Name, bool IsDirectory, long Length, DateTime LastWriteUtc);

    private static void ProcessDirectory(FsNode dir, ChannelWriter<FsNode> writer, ScanState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = dir.FullPath;
        state.CurrentPath = path;

        var children = new List<FsNode>();
        long files = 0, dirs = 0, bytes = 0;
        try
        {
            var entries = new FileSystemEnumerable<EntryData>(path,
                static (ref FileSystemEntry e) => new EntryData(
                    e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcDateTime),
                Options);

            foreach (var entry in entries)
            {
                if ((children.Count & 1023) == 1023) ct.ThrowIfCancellationRequested();

                var node = new FsNode(entry.Name, dir, entry.IsDirectory) { LastWriteUtc = entry.LastWriteUtc };
                children.Add(node);
                if (entry.IsDirectory)
                {
                    dirs++;
                    Interlocked.Increment(ref state.Pending);
                    writer.TryWrite(node);
                }
                else
                {
                    node.Size = entry.Length;
                    node.FileCount = 1;
                    files++;
                    bytes += entry.Length;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            dir.AccessDenied = true;
        }

        dir.ChildList = children.Count > 0 ? children : null;
        Interlocked.Add(ref state.Files, files);
        Interlocked.Add(ref state.Directories, dirs);
        Interlocked.Add(ref state.Bytes, bytes);
    }

    /// <summary>Aggregates sizes bottom-up and sorts children by size (descending).</summary>
    private static void Rollup(FsNode root)
    {
        var stack = new Stack<(FsNode Node, bool Visited)>();
        stack.Push((root, false));
        while (stack.TryPop(out var item))
        {
            var (node, visited) = item;
            if (!node.IsDirectory) continue;

            if (!visited)
            {
                stack.Push((node, true));
                foreach (var child in node.Children)
                    if (child.IsDirectory) stack.Push((child, false));
                continue;
            }

            long size = 0, fileCount = 0, dirCount = 0;
            var lastWrite = node.LastWriteUtc;
            foreach (var child in node.Children)
            {
                size += child.Size;
                fileCount += child.FileCount;
                if (child.IsDirectory) dirCount += 1 + child.DirectoryCount;
                if (child.LastWriteUtc > lastWrite) lastWrite = child.LastWriteUtc;
            }

            node.Size = size;
            node.FileCount = fileCount;
            node.DirectoryCount = dirCount;
            node.LastWriteUtc = lastWrite;
            node.ChildList?.Sort(static (a, b) => b.Size.CompareTo(a.Size));
        }
    }

    private static async Task ReportLoopAsync(ScanState state, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            progress.Report(new ScanProgress(
                Interlocked.Read(ref state.Files),
                Interlocked.Read(ref state.Directories),
                Interlocked.Read(ref state.Bytes),
                state.CurrentPath));
        }
    }

    private sealed class ScanState
    {
        public int Pending;
        public long Files;
        public long Directories;
        public long Bytes;
        public volatile string? CurrentPath;
    }
}
