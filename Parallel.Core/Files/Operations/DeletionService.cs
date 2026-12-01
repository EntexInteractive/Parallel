namespace Parallel.Core.Files.Operations;

/// <summary>Single entry point for deleting things, either to the trash or permanently.</summary>
public sealed class DeletionService(ITrashService trash)
{
    public bool IsTrashSupported => trash.IsSupported;

    public async Task<DeletionResult> DeleteAsync(IReadOnlyList<string> paths, DeleteMode mode,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return DeletionResult.Empty;

        if (mode == DeleteMode.Trash)
        {
            // Never silently fall back to permanent deletion.
            if (!trash.IsSupported)
                return new DeletionResult([],
                    paths.Select(p => new OperationFailure(p, "The trash is not available on this system.")).ToList());
            return await trash.MoveToTrashAsync(paths, progress, cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() => DeletePermanently(paths, progress, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static DeletionResult DeletePermanently(IReadOnlyList<string> paths, IProgress<int>? progress,
        CancellationToken ct)
    {
        var deleted = new List<string>();
        var failures = new List<OperationFailure>();
        int done = 0;

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                DeleteOne(path);
                deleted.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(new OperationFailure(path, ex.Message));
            }

            if ((++done & 63) == 0 || done == paths.Count) progress?.Report(done);
        }

        return new DeletionResult(deleted, failures);
    }

    internal static void DeleteOne(string path)
    {
        var dirInfo = new DirectoryInfo(path);
        if (dirInfo.Exists)
        {
            // Symlinks/junctions: delete the link only, never the target's contents.
            if (dirInfo.LinkTarget is not null)
            {
                dirInfo.Delete();
                return;
            }

            try
            {
                dirInfo.Delete(recursive: true);
            }
            catch (UnauthorizedAccessException)
            {
                ClearReadOnly(dirInfo);
                dirInfo.Delete(recursive: true);
            }
            return;
        }

        var fileInfo = new FileInfo(path);
        if (!fileInfo.Exists) return; // already gone counts as success

        try
        {
            fileInfo.Delete();
        }
        catch (UnauthorizedAccessException) when (fileInfo.IsReadOnly)
        {
            fileInfo.IsReadOnly = false;
            fileInfo.Delete();
        }
    }

    private static void ClearReadOnly(DirectoryInfo dir)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var info in dir.EnumerateFileSystemInfos("*", options))
            if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
                info.Attributes &= ~FileAttributes.ReadOnly;
    }
}
