namespace Parallel.Core.Files.Operations;

public interface ITrashService
{
    bool IsSupported { get; }

    /// <summary>Moves files/directories to the trash. Progress reports the number of items processed.</summary>
    Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);
}

public static class TrashServiceFactory
{
    public static ITrashService Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsTrashService();
        if (OperatingSystem.IsMacOS()) return new MacTrashService();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD()) return new FreedesktopTrashService();
        return new UnsupportedTrashService();
    }

    private sealed class UnsupportedTrashService : ITrashService
    {
        public bool IsSupported => false;

        public Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeletionResult([],
                paths.Select(p => new OperationFailure(p, "Trash is not supported on this platform.")).ToList()));
    }
}
