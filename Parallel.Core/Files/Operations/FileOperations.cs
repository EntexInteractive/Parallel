namespace Parallel.Core.Files.Operations;

public enum ConflictResolution
{
    Skip,
    Overwrite,
    KeepBoth,
    Cancel,
}

public sealed record ConflictInfo(string SourcePath, string DestinationPath, bool IsDirectory);

public delegate Task<ConflictResolution> ConflictResolver(ConflictInfo conflict);

public sealed record TransferResult(
    IReadOnlyList<string> Completed,
    IReadOnlyList<OperationFailure> Failures,
    bool Cancelled);

/// <summary>Copy / move / rename / create operations with progress and conflict handling.</summary>
public sealed class FileOperations
{
    private const int StreamCopyThreshold = 8 * 1024 * 1024;
    private const int BufferSize = 1024 * 1024;

    private static readonly EnumerationOptions ChildOptions = new()
    {
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
    };

    public Task<TransferResult> CopyAsync(IReadOnlyList<string> sources, string destinationDirectory,
        ConflictResolver resolver, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        TransferAsync(sources, destinationDirectory, move: false, resolver, progress, ct);

    public Task<TransferResult> MoveAsync(IReadOnlyList<string> sources, string destinationDirectory,
        ConflictResolver resolver, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        TransferAsync(sources, destinationDirectory, move: true, resolver, progress, ct);

    /// <returns>The new full path.</returns>
    public string Rename(string path, string newName)
    {
        if (!PathNames.IsValidFileName(newName))
            throw new ArgumentException($"'{newName}' is not a valid name.", nameof(newName));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full) ?? throw new IOException("Cannot rename a drive root.");
        var target = Path.Combine(parent, newName);
        if (string.Equals(full, target, StringComparison.Ordinal)) return full;

        // Allow case-only renames on case-insensitive file systems.
        bool caseOnly = string.Equals(full, target, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && PathExistence.Exists(target))
            throw new IOException($"An item named '{newName}' already exists.");

        if (Directory.Exists(full))
        {
            if (caseOnly)
            {
                var temp = full + ".rename-" + Guid.NewGuid().ToString("N")[..8];
                Directory.Move(full, temp);
                Directory.Move(temp, target);
            }
            else
            {
                Directory.Move(full, target);
            }
        }
        else
        {
            File.Move(full, target);
        }

        return target;
    }

    /// <returns>The full path of the created directory.</returns>
    public string CreateDirectory(string parentDirectory, string name = "New folder")
    {
        if (!PathNames.IsValidFileName(name))
            throw new ArgumentException($"'{name}' is not a valid name.", nameof(name));
        var path = PathNames.GetUniquePath(Path.Combine(parentDirectory, name));
        Directory.CreateDirectory(path);
        return path;
    }

    private async Task<TransferResult> TransferAsync(IReadOnlyList<string> sources, string destinationDirectory,
        bool move, ConflictResolver resolver, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var destDir = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(destDir))
            throw new DirectoryNotFoundException($"Destination not found: {destDir}");

        var completed = new List<string>();
        var failures = new List<OperationFailure>();
        var counter = new ProgressCounter(progress)
        {
            Total = await Task.Run(() => sources.Sum(MeasureSafe), ct).ConfigureAwait(false),
        };

        foreach (var rawSource in sources)
        {
            if (ct.IsCancellationRequested) return new TransferResult(completed, failures, true);

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawSource));
            bool isDir = Directory.Exists(source);
            if (!isDir && !File.Exists(source))
            {
                failures.Add(new OperationFailure(source, "Item no longer exists."));
                continue;
            }

            var dest = Path.Combine(destDir, Path.GetFileName(source));
            bool sameLocation = string.Equals(source, dest, PathNames.Comparison);

            if (isDir && !sameLocation && PathNames.IsSameOrInside(destDir, source))
            {
                failures.Add(new OperationFailure(source, "A folder cannot be copied or moved into itself."));
                continue;
            }

            bool merge = false;
            if (sameLocation)
            {
                if (move) continue; // moving onto itself is a no-op
                dest = PathNames.GetUniquePath(dest); // Copy into the same folder => "name (2)"
            }
            else if (PathExistence.Exists(dest))
            {
                var resolution = await resolver(new ConflictInfo(source, dest, isDir)).ConfigureAwait(false);
                switch (resolution)
                {
                    case ConflictResolution.Cancel:
                        return new TransferResult(completed, failures, true);
                    case ConflictResolution.Skip:
                        counter.Add(MeasureSafe(source));
                        continue;
                    case ConflictResolution.KeepBoth:
                        dest = PathNames.GetUniquePath(dest);
                        break;
                    case ConflictResolution.Overwrite:
                        if (isDir && Directory.Exists(dest)) merge = true;
                        else if (isDir) File.Delete(dest); // a file is in the way of a folder
                        else if (Directory.Exists(dest))
                        {
                            failures.Add(new OperationFailure(source, "A folder with the same name is in the way."));
                            continue;
                        }
                        break;
                }
            }

            try
            {
                int failuresBefore = failures.Count;
                await Task.Run(() =>
                {
                    if (move && !merge && TryFastMove(source, dest, isDir))
                    {
                        counter.Add(MeasureSafe(dest));
                        return;
                    }

                    if (isDir) CopyDirectory(source, dest, counter, failures, ct);
                    else CopyFile(source, dest, counter, ct);

                    if (!move || !PathExistence.Exists(source)) return;
                    // Only remove the source when everything inside it was copied.
                    if (failures.Count == failuresBefore) DeletionService.DeleteOne(source);
                    else failures.Add(new OperationFailure(source, "Some items could not be moved; the source was kept."));
                }, ct).ConfigureAwait(false);
                completed.Add(dest);
            }
            catch (OperationCanceledException)
            {
                return new TransferResult(completed, failures, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(new OperationFailure(source, ex.Message));
            }
        }

        return new TransferResult(completed, failures, false);
    }

    private static bool TryFastMove(string source, string dest, bool isDir)
    {
        try
        {
            if (isDir) Directory.Move(source, dest);
            else File.Move(source, dest, overwrite: true); // File.Move handles cross-volume moves itself
            return true;
        }
        catch (IOException) when (isDir)
        {
            // Typically a cross-volume directory move: fall back to copy + delete.
            return false;
        }
    }

    private static void CopyDirectory(string source, string dest, ProgressCounter counter,
        List<OperationFailure> failures, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", ChildOptions))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(dest, entry.Name);
            try
            {
                if (entry.LinkTarget is not null)
                {
                    failures.Add(new OperationFailure(entry.FullName, "Symbolic links are not copied."));
                    continue;
                }

                if (entry is DirectoryInfo)
                    CopyDirectory(entry.FullName, target, counter, failures, ct);
                else
                    CopyFile(entry.FullName, target, counter, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(new OperationFailure(entry.FullName, ex.Message));
            }
        }
    }

    private static void CopyFile(string source, string dest, ProgressCounter counter, CancellationToken ct)
    {
        counter.Current = source;
        var info = new FileInfo(source);
        if (info.Length < StreamCopyThreshold)
        {
            File.Copy(source, dest, overwrite: true);
            counter.Add(info.Length);
            return;
        }

        var temp = dest + ".partial";
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
                       FileOptions.SequentialScan))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
            {
                output.SetLength(info.Length);
                var buffer = new byte[BufferSize];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    counter.Add(read);
                }
            }

            File.Move(temp, dest, overwrite: true);
            File.SetLastWriteTimeUtc(dest, info.LastWriteTimeUtc);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    private static long MeasureSafe(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private sealed class ProgressCounter(IProgress<OperationProgress>? progress)
    {
        private long _done;
        private long _lastReport = Environment.TickCount64;

        public long Total { get; init; }
        public string? Current { get; set; }

        public void Add(long bytes)
        {
            var done = Interlocked.Add(ref _done, bytes);
            var now = Environment.TickCount64;
            if (progress is null || (now - _lastReport < 100 && done < Total)) return;
            _lastReport = now;
            progress.Report(new OperationProgress(done, Total, Current));
        }
    }
}
