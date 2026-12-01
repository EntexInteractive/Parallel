using Parallel.Core.Engine;
using Parallel.Core.Files.Operations;

namespace Parallel.Core.Files.Cleaning;

public sealed record CleanItem(string Path, long Size);

public abstract class CleanerRule
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;

    /// <summary>Needs elevated privileges to clean fully; the UI shows a warning.</summary>
    public bool RequiresAdmin { get; init; }

    public bool EnabledByDefault { get; init; } = true;

    /// <summary>Items are always deleted permanently (e.g. emptying the trash itself).</summary>
    public bool AlwaysPermanent { get; init; }

    /// <summary>Created by the user (editable and removable) rather than built in.</summary>
    public bool IsCustom { get; init; }

    /// <summary>A built-in rule whose settings the user changed.</summary>
    public bool IsEdited { get; init; }

    /// <summary>False when nothing exists for this rule on the current machine (e.g. browser not installed).</summary>
    public virtual bool IsAvailable => true;

    public abstract Task<IReadOnlyList<CleanItem>> FindAsync(CancellationToken cancellationToken = default);

    /// <summary>Like <see cref="FindAsync(CancellationToken)"/>, but leaves out items the ignore rules protect.</summary>
    public async Task<IReadOnlyList<CleanItem>> FindAsync(PathFilter ignore, CancellationToken cancellationToken = default)
    {
        var items = await FindAsync(cancellationToken).ConfigureAwait(false);
        return ignore.IsEmpty ? items : items.Where(i => !ignore.IsExcluded(i.Path, false)).ToList();
    }

    public virtual Task<DeletionResult> CleanAsync(IReadOnlyList<CleanItem> items, DeletionService deletion,
        DeleteMode mode, IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        deletion.DeleteAsync(items.Select(i => i.Path).ToList(), AlwaysPermanent ? DeleteMode.Permanent : mode,
            progress, cancellationToken);
}
