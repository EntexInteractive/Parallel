// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Parallel.Core.Engine;
using Spectre.Console;

namespace Parallel.Cli.Infrastructure
{
    /// <summary>
    /// Shows engine progress in the same style as Vertex's transfers: a byte-counted bar whose description carries the bytes, the
    /// file count and the average speed, with percentage, time left and a spinner. Large files get a bar of their own while they
    /// are read or written. The overall bar stays on screen when done. Also prints warnings and (with --verbose) every item.
    /// </summary>
    public sealed class ConsoleProgress : IEngineProgress
    {
        private const int NameWidth = 48;

        /// <summary>Only files bigger than this get their own bar; smaller ones just count towards the overall bar.</summary>
        private const long FileBarThreshold = 20L * 1024 * 1024;

        /// <summary>How often the byte counts and speeds in the descriptions are refreshed.</summary>
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

        private readonly bool _verbose;
        private readonly object _gate = new();
        private long _items;
        private long _bytes;
        private long _expectedBytes;
        private long _expectedItems;
        private ProgressContext? _context;
        private ProgressTask? _overall;
        private readonly Dictionary<string, (ProgressTask Task, string Name, Stopwatch Timer)> _active = new();
        private readonly Dictionary<string, long> _inFlight = new(); // Bytes done so far of every file being read or written.
        private long _inFlightBytes;
        private long _readBytes; // Bytes actually read or written, for the speed (unchanged files count towards progress, not speed).
        private readonly Stopwatch _timer = new();

        public ConsoleProgress(bool verbose)
        {
            _verbose = verbose;
        }

        public long Items
        {
            get
            {
                lock (_gate) return _items;
            }
        }

        /// <summary>Runs <paramref name="work"/> while showing live progress.</summary>
        public async Task<T> RunAsync<T>(string title, Func<Task<T>> work)
        {
            if (Console.IsOutputRedirected) return await work();
            if (string.IsNullOrWhiteSpace(title)) title = "Working";

            return await AnsiConsole.Progress()
                .AutoClear(false)
                .HideCompleted(false)
                .Columns(new TaskDescriptionColumn { Alignment = Justify.Left }, new ProgressBarColumn(), new PercentageColumn(), new RemainingTimeColumn(), new SpinnerColumn())
                .StartAsync(async ctx =>
                {
                    lock (_gate)
                    {
                        _context = ctx;
                        _overall = ctx.AddTask(Markup.Escape(title), maxValue: 1);
                        _overall.IsIndeterminate = true;
                        _timer.Restart();
                    }

                    Task<T> running = Task.Run(work);
                    try
                    {
                        while (!running.IsCompleted)
                        {
                            Refresh(title, finished: false);
                            await Task.WhenAny(running, Task.Delay(RefreshInterval));
                        }

                        T result = await running;
                        Refresh(title, finished: true);
                        return result;
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            foreach ((ProgressTask task, _, _) in _active.Values) ctx.RemoveTask(task);
                            _active.Clear();
                            _overall?.StopTask();
                            _context = null;
                            _overall = null;
                        }
                    }
                });
        }

        private void Refresh(string title, bool finished)
        {
            lock (_gate)
            {
                if (_overall == null) return;

                // Finished items plus the part already done of files in progress, so a big file moves the bar while it is read.
                long items = _items, bytes = _bytes + _inFlightBytes;
                string files = finished || _expectedItems == 0 ? $"{items:N0} file(s)" : $"{items:N0} of ~{_expectedItems:N0} file(s)";
                string size = finished || _expectedBytes == 0 ? Bytes(bytes) : $"{Bytes(bytes)} of {Bytes(_expectedBytes)}";
                _overall.Description = $"{Markup.Escape(title)} [grey]{size}, {files}{Speed(_readBytes, _timer.Elapsed)}[/]";

                if (finished)
                {
                    _overall.IsIndeterminate = false;
                    _overall.MaxValue = Math.Max(bytes, 1);
                    _overall.Value = _overall.MaxValue;
                }
                else if (_expectedBytes > 0)
                {
                    _overall.IsIndeterminate = false;
                    _overall.MaxValue = Math.Max(_expectedBytes, 1);
                    _overall.Value = Math.Min(bytes, _overall.MaxValue - 1); // An estimate: never show 100% before the end.
                }

                foreach ((ProgressTask task, string name, Stopwatch timer) in _active.Values)
                {
                    long done = (long)task.Value;
                    task.Description = $"  {Markup.Escape(name)} [grey]{Bytes(done)} of {Bytes((long)task.MaxValue)}{Speed(done, timer.Elapsed)}[/]";
                }
            }
        }

        /// <summary>The average speed since the start, which reads steadier than an instant one.</summary>
        private static string Speed(long done, TimeSpan elapsed) => elapsed.TotalSeconds >= 0.5 ? $", {Bytes((long)(done / elapsed.TotalSeconds))}/s" : "";

        /// <summary>A byte count for people: "512 B", "3.4 MB", "1.20 GB".</summary>
        private static string Bytes(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):N1} MB",
            < 1024L * 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):N2} GB",
            _ => $"{bytes / (1024.0 * 1024 * 1024 * 1024):N2} TB",
        };

        public void Expect(long items, long bytes)
        {
            lock (_gate)
            {
                _expectedItems = items;
                _expectedBytes = bytes;
            }
        }

        private static string ShortName(string path)
        {
            string name = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(name)) name = path;
            if (string.IsNullOrWhiteSpace(name)) name = "(file)";
            return name.Length > NameWidth ? name[..(NameWidth - 1)] + "…" : name;
        }

        public void FileStarted(string path, long size)
        {
            lock (_gate)
            {
                _inFlight[path] = 0;
                if (size <= FileBarThreshold || _context == null) return;
                // Spectre refuses blank task names, so a bar always gets the file's name.
                string name = ShortName(path);
                ProgressTask task = _context.AddTask("  " + Markup.Escape(name), autoStart: true, maxValue: size);
                _active[path] = (task, name, Stopwatch.StartNew());
            }
        }

        public void FileProgress(string path, long bytesDone)
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(path, out long previous))
                {
                    _inFlightBytes += bytesDone - previous;
                    _readBytes += Math.Max(0, bytesDone - previous);
                    _inFlight[path] = bytesDone;
                }

                if (_active.TryGetValue(path, out var bar)) bar.Task.Value = Math.Min(bytesDone, bar.Task.MaxValue);
            }
        }

        public void FileFinished(string path)
        {
            lock (_gate)
            {
                // The file's bytes now arrive through Item() instead.
                if (_inFlight.Remove(path, out long done)) _inFlightBytes -= done;
                if (!_active.Remove(path, out var bar)) return;
                _context?.RemoveTask(bar.Task); // The bar disappears as soon as the file is done.
            }
        }

        public void Item(string path, ItemStatus status, long bytes)
        {
            lock (_gate)
            {
                _items++;
                _bytes += bytes;
            }

            if (_verbose && status != ItemStatus.Unchanged)
            {
                lock (_gate) AnsiConsole.MarkupLine($"[grey]{status,-9}[/] {Markup.Escape(path)}");
            }
        }

        public void Error(string path, string message)
        {
            lock (_gate) AnsiConsole.MarkupLine($"[yellow]warning[/] {Markup.Escape(path)}: {Markup.Escape(message)}");
        }

        public void Message(string message)
        {
            lock (_gate) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(message)}[/]");
        }
    }

    public static class Format
    {
        public static string Bytes(double bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
            int unit = 0;
            double size = Math.Abs(bytes);
            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }

            return $"{(bytes < 0 ? "-" : "")}{size:0.##} {units[unit]}";
        }

        public static string Duration(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.TotalSeconds:0.0}s";
    }
}
