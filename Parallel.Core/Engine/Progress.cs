// Copyright 2026 Entex Interactive

namespace Parallel.Core.Engine
{
    public enum ItemStatus
    {
        New,
        Changed,
        Unchanged,
        Restored,
        Skipped,
        Error,

        /// <summary>Removed by a rollback (moved to the trash).</summary>
        Removed,
    }

    /// <summary>
    /// Receives progress from the engines. Calls may arrive concurrently from several threads.
    /// </summary>
    public interface IEngineProgress
    {
        void Item(string path, ItemStatus status, long bytes) { }

        /// <summary>How much work to expect. A backup first reports the previous snapshot's totals, then the totals from a scan of the sources. May be called more than once.</summary>
        void Expect(long items, long bytes) { }

        /// <summary>A file's content starts being read (backup) or written (restore).</summary>
        void FileStarted(string path, long size) { }

        /// <summary>Total bytes of <paramref name="path"/> processed so far.</summary>
        void FileProgress(string path, long bytesDone) { }

        void FileFinished(string path) { }

        void Error(string path, string message) { }

        void Message(string message) { }
    }

    public sealed class NullProgress : IEngineProgress
    {
        public static readonly NullProgress Instance = new();
    }

    public readonly record struct EngineError(string Path, string Message);
}
