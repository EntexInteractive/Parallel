using Parallel.Core.Engine;

namespace Parallel.Gui.Services;

/// <summary>A consistent copy of the progress counters, taken on the UI thread.</summary>
public readonly record struct ProgressSnapshot(
    long ItemsDone, long ItemsExpected, long BytesDone, long BytesExpected,
    long New, long Changed, long Unchanged, long Errors, string? CurrentFile, string? Message)
{
    /// <summary>0..1, or null while the total is not known yet.</summary>
    public double? Fraction => BytesExpected > 0 ? Math.Clamp((double)BytesDone / BytesExpected, 0, 1)
        : ItemsExpected > 0 ? Math.Clamp((double)ItemsDone / ItemsExpected, 0, 1) : null;
}

/// <summary>
/// Collects engine progress. The engine reports from several worker threads at once, so everything is guarded by a lock;
/// the UI polls <see cref="Snapshot"/> on a timer instead of being called for every file.
/// </summary>
public sealed class GuiProgress : IEngineProgress
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _inFlight = new();
    private readonly List<(string Path, string Message)> _errors = new();
    private long _items, _expectedItems, _bytes, _expectedBytes, _new, _changed, _unchanged;
    private string? _current, _message;

    public void Expect(long items, long bytes)
    {
        lock (_gate)
        {
            _expectedItems = items;
            _expectedBytes = bytes;
        }
    }

    public void Item(string path, ItemStatus status, long bytes)
    {
        lock (_gate)
        {
            _items++;
            _bytes += bytes;
            switch (status)
            {
                case ItemStatus.New: _new++; break;
                case ItemStatus.Changed: _changed++; break;
                case ItemStatus.Unchanged: _unchanged++; break;
            }
        }
    }

    public void FileStarted(string path, long size)
    {
        lock (_gate)
        {
            _inFlight[path] = 0;
            _current = path;
        }
    }

    public void FileProgress(string path, long bytesDone)
    {
        lock (_gate)
        {
            _inFlight[path] = bytesDone;
            _current = path;
        }
    }

    public void FileFinished(string path)
    {
        lock (_gate) _inFlight.Remove(path);
    }

    public void Error(string path, string message)
    {
        lock (_gate) _errors.Add((path, message));
    }

    public void Message(string message)
    {
        lock (_gate) _message = message;
    }

    public ProgressSnapshot Snapshot()
    {
        lock (_gate)
        {
            long inFlight = _inFlight.Values.Sum();
            return new ProgressSnapshot(_items, _expectedItems, _bytes + inFlight, _expectedBytes,
                _new, _changed, _unchanged, _errors.Count, _current, _message);
        }
    }

    /// <summary>Errors reported since <paramref name="skip"/> (so the UI can append only new ones).</summary>
    public List<(string Path, string Message)> ErrorsSince(int skip)
    {
        lock (_gate) return _errors.Skip(skip).ToList();
    }
}
