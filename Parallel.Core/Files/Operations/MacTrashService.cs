using System.Diagnostics;
using System.Text;

namespace Parallel.Core.Files.Operations;

/// <summary>
/// Moves items to the macOS Trash through Finder (so "Put Back" works). If Finder automation is not
/// permitted, items are moved into ~/.Trash directly.
/// </summary>
internal sealed class MacTrashService : ITrashService
{
    private const int BatchSize = 100;

    public bool IsSupported => true;

    public Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var deleted = new List<string>();
            var failures = new List<OperationFailure>();
            int done = 0;

            foreach (var batch in paths.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryFinderDelete(batch);

                foreach (var path in batch)
                {
                    if (!PathExistence.Exists(path))
                    {
                        deleted.Add(path);
                        continue;
                    }

                    try
                    {
                        MoveToUserTrash(path);
                        deleted.Add(path);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(new OperationFailure(path, ex.Message));
                    }
                }

                done += batch.Length;
                progress?.Report(done);
            }

            return new DeletionResult(deleted, failures);
        }, cancellationToken);

    private static void TryFinderDelete(IEnumerable<string> paths)
    {
        var sb = new StringBuilder("tell application \"Finder\" to delete {");
        sb.AppendJoin(", ", paths.Select(p => $"POSIX file \"{Escape(Path.GetFullPath(p))}\""));
        sb.Append('}');

        try
        {
            var psi = new ProcessStartInfo("osascript")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(sb.ToString());
            using var p = Process.Start(psi);
            p?.WaitForExit(TimeSpan.FromMinutes(2));
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void MoveToUserTrash(string path)
    {
        var trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
        Directory.CreateDirectory(trash);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var target = PathNames.GetUniquePath(Path.Combine(trash, Path.GetFileName(full)));
        if (Directory.Exists(full)) Directory.Move(full, target);
        else File.Move(full, target);
    }
}
