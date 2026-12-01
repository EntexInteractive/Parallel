using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Hashing;
using Parallel.Core.Engine;
using Parallel.Core.Files.Operations;

namespace Parallel.Core.Files.Duplicates;

public sealed record DuplicateOptions
{
    /// <summary>Files smaller than this are ignored. Zero-byte files are always ignored.</summary>
    public long MinSize { get; init; } = 1;
    public bool IncludeHidden { get; init; } = true;
    public int Parallelism { get; init; } = 4;

    /// <summary>Files and folders to skip (the global ignore rules). Excluded folders are not entered.</summary>
    public PathFilter Ignore { get; init; } = PathFilter.None;
}

public enum DuplicateStage
{
    Enumerating,
    QuickHash,
    FullHash,
    Done,
}

public sealed record DuplicateProgress(DuplicateStage Stage, long Processed, long Total);

public sealed record DuplicateFile(string Path, long Size, DateTime LastWriteUtc);

public sealed record DuplicateGroup(string Hash, long FileSize, IReadOnlyList<DuplicateFile> Files)
{
    public long WastedBytes => FileSize * (Files.Count - 1);
}

/// <summary>
/// Finds identical files: group by size, then by a hash of the first and last 64 KB,
/// then by a full XxHash128 of the content.
/// </summary>
public sealed class DuplicateFinder
{
    private const int ChunkSize = 64 * 1024;

    public async Task<IReadOnlyList<DuplicateGroup>> FindAsync(IEnumerable<string> roots, DuplicateOptions? options = null,
        IProgress<DuplicateProgress>? progress = null, CancellationToken ct = default)
    {
        options ??= new DuplicateOptions();
        var rootList = roots.ToList();

        // 1. Enumerate and group by size.
        var bySize = await Task.Run(() => Enumerate(rootList, options, progress, ct), ct).ConfigureAwait(false);
        var candidates = bySize.Values.Where(g => g.Count > 1).SelectMany(g => g).ToList();

        // 2. Quick hash (first + last chunk) for same-size files.
        var quick = await HashAllAsync(candidates, QuickHash, DuplicateStage.QuickHash, options, progress, ct)
            .ConfigureAwait(false);
        var quickGroups = candidates
            .Where(quick.ContainsKey)
            .GroupBy(f => (f.Size, Hash: quick[f]))
            .Where(g => g.Count() > 1)
            .ToList();

        // 3. Full hash, unless the quick hash already covered the whole file.
        var needFull = quickGroups.Where(g => g.Key.Size > 2L * ChunkSize).SelectMany(g => g).ToList();
        var full = await HashAllAsync(needFull, FullHashAsync, DuplicateStage.FullHash, options, progress, ct)
            .ConfigureAwait(false);

        var results = new List<DuplicateGroup>();
        foreach (var group in quickGroups)
        {
            if (group.Key.Size <= 2L * ChunkSize)
            {
                results.Add(new DuplicateGroup(group.Key.Hash, group.Key.Size, group.ToList()));
                continue;
            }

            foreach (var sub in group.Where(full.ContainsKey).GroupBy(f => full[f]).Where(g => g.Count() > 1))
                results.Add(new DuplicateGroup(sub.Key, group.Key.Size, sub.ToList()));
        }

        progress?.Report(new DuplicateProgress(DuplicateStage.Done, results.Count, results.Count));
        return results.OrderByDescending(g => g.WastedBytes).ThenBy(g => g.Files[0].Path, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<long, List<DuplicateFile>> Enumerate(List<string> roots, DuplicateOptions options,
        IProgress<DuplicateProgress>? progress, CancellationToken ct)
    {
        var skip = FileAttributes.ReparsePoint;
        if (!options.IncludeHidden) skip |= FileAttributes.Hidden | FileAttributes.System;
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = skip,
        };

        var seen = new HashSet<string>(PathNames.Comparer);
        var bySize = new Dictionary<long, List<DuplicateFile>>();
        long count = 0;
        long minSize = Math.Max(1, options.MinSize);

        foreach (var root in roots)
        {
            if (!Directory.Exists(root) || options.Ignore.IsExcluded(root, true)) continue;
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                List<FileSystemInfo> entries;
                try { entries = dir.EnumerateFileSystemInfos("*", enumeration).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo sub)
                    {
                        if (!options.Ignore.IsExcluded(sub.FullName, true)) pending.Push(sub);
                        continue;
                    }

                    if (entry is not FileInfo file) continue;
                    if (++count % 2000 == 0) progress?.Report(new DuplicateProgress(DuplicateStage.Enumerating, count, 0));
                    if (file.Length < minSize || options.Ignore.IsExcluded(file.FullName, false) || !seen.Add(file.FullName)) continue;

                    if (!bySize.TryGetValue(file.Length, out var list))
                        bySize[file.Length] = list = [];
                    list.Add(new DuplicateFile(file.FullName, file.Length, file.LastWriteTimeUtc));
                }
            }
        }

        progress?.Report(new DuplicateProgress(DuplicateStage.Enumerating, count, count));
        return bySize;
    }

    private static async Task<ConcurrentDictionary<DuplicateFile, string>> HashAllAsync(List<DuplicateFile> files,
        Func<DuplicateFile, CancellationToken, ValueTask<string>> hash, DuplicateStage stage, DuplicateOptions options,
        IProgress<DuplicateProgress>? progress, CancellationToken ct)
    {
        var results = new ConcurrentDictionary<DuplicateFile, string>();
        long done = 0;
        progress?.Report(new DuplicateProgress(stage, 0, files.Count));

        await System.Threading.Tasks.Parallel.ForEachAsync(files,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallelism), CancellationToken = ct },
            async (file, token) =>
            {
                try
                {
                    results[file] = await hash(file, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Unreadable files simply can't be confirmed as duplicates.
                }

                var n = Interlocked.Increment(ref done);
                if (n % 50 == 0 || n == files.Count) progress?.Report(new DuplicateProgress(stage, n, files.Count));
            }).ConfigureAwait(false);

        return results;
    }

    private static ValueTask<string> QuickHash(DuplicateFile file, CancellationToken ct)
    {
        using var handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            var hasher = new XxHash64();
            long length = RandomAccess.GetLength(handle);
            if (length <= 2L * ChunkSize)
            {
                long offset = 0;
                int read;
                while ((read = RandomAccess.Read(handle, buffer.AsSpan(0, ChunkSize), offset)) > 0)
                {
                    hasher.Append(buffer.AsSpan(0, read));
                    offset += read;
                }
            }
            else
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(0, ChunkSize), 0);
                hasher.Append(buffer.AsSpan(0, read));
                read = RandomAccess.Read(handle, buffer.AsSpan(0, ChunkSize), length - ChunkSize);
                hasher.Append(buffer.AsSpan(0, read));
            }

            return ValueTask.FromResult(hasher.GetCurrentHashAsUInt64().ToString("x16"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<string> FullHashAsync(DuplicateFile file, CancellationToken ct)
    {
        await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
        var hasher = new XxHash128();
        await hasher.AppendAsync(stream, ct).ConfigureAwait(false);
        return hasher.GetCurrentHashAsUInt128().ToString("x32");
    }
}
