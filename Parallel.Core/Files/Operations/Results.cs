namespace Parallel.Core.Files.Operations;

public enum DeleteMode
{
    /// <summary>Move to the OS recycle bin / trash (recoverable).</summary>
    Trash,

    /// <summary>Delete immediately (not recoverable).</summary>
    Permanent,
}

public sealed record OperationFailure(string Path, string Error);

public sealed record DeletionResult(IReadOnlyList<string> Deleted, IReadOnlyList<OperationFailure> Failures)
{
    public static DeletionResult Empty { get; } = new([], []);
}

public sealed record OperationProgress(long BytesDone, long BytesTotal, string? CurrentItem)
{
    public double Fraction => BytesTotal <= 0 ? 0 : Math.Clamp((double)BytesDone / BytesTotal, 0, 1);
}

internal static class PathExistence
{
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
