using System.Diagnostics;
using System.Text;

namespace Parallel.Core.Files.Operations;

/// <summary>
/// Implements the FreeDesktop.org Trash specification for the home trash
/// ($XDG_DATA_HOME/Trash). Items on other file systems are handed to <c>gio trash</c>.
/// </summary>
public sealed class FreedesktopTrashService : ITrashService
{
    private readonly string _trashDir;
    private readonly Func<string, string, bool> _sameVolume;
    private readonly Func<DateTime> _now;

    public FreedesktopTrashService(string? trashDir = null, Func<string, string, bool>? sameVolume = null,
        Func<DateTime>? now = null)
    {
        _trashDir = trashDir ?? DefaultTrashDirectory();
        _sameVolume = sameVolume ?? IsSameMount;
        _now = now ?? (() => DateTime.Now);
    }

    public bool IsSupported => true;

    public string FilesDirectory => Path.Combine(_trashDir, "files");
    public string InfoDirectory => Path.Combine(_trashDir, "info");

    public static string DefaultTrashDirectory()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataHome, "Trash");
    }

    public Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var deleted = new List<string>();
            var failures = new List<OperationFailure>();
            int done = 0;

            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (!PathExistence.Exists(full))
                        throw new FileNotFoundException("Item no longer exists.", full);

                    if (_sameVolume(full, _trashDir))
                        TrashToHome(full);
                    else if (!TryGioTrash(full))
                        throw new IOException("Item is on another drive and 'gio trash' is not available.");

                    deleted.Add(path);
                }
                catch (Exception ex)
                {
                    failures.Add(new OperationFailure(path, ex.Message));
                }

                progress?.Report(++done);
            }

            return new DeletionResult(deleted, failures);
        }, cancellationToken);

    private void TrashToHome(string fullPath)
    {
        Directory.CreateDirectory(FilesDirectory);
        Directory.CreateDirectory(InfoDirectory);

        var name = Path.GetFileName(fullPath);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var info = BuildTrashInfo(fullPath, _now());

        // Reserve a unique name by creating the .trashinfo file atomically first (as the spec requires).
        string candidate = name;
        string infoPath;
        for (int i = 2; ; i++)
        {
            infoPath = Path.Combine(InfoDirectory, candidate + ".trashinfo");
            try
            {
                using var fs = new FileStream(infoPath, FileMode.CreateNew, FileAccess.Write);
                fs.Write(Encoding.UTF8.GetBytes(info));
                if (!PathExistence.Exists(Path.Combine(FilesDirectory, candidate))) break;
                fs.Close();
                File.Delete(infoPath);
            }
            catch (IOException) when (File.Exists(infoPath))
            {
            }
            candidate = $"{stem}.{i}{ext}";
        }

        var target = Path.Combine(FilesDirectory, candidate);
        try
        {
            if (Directory.Exists(fullPath)) Directory.Move(fullPath, target);
            else File.Move(fullPath, target);
        }
        catch
        {
            File.Delete(infoPath);
            throw;
        }
    }

    public static string BuildTrashInfo(string fullPath, DateTime deletionDate)
    {
        var encoded = string.Join('/', fullPath.Split('/').Select(Uri.EscapeDataString));
        return $"[Trash Info]\nPath={encoded}\nDeletionDate={deletionDate:yyyy-MM-ddTHH:mm:ss}\n";
    }

    private static bool TryGioTrash(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("gio") { UseShellExecute = false, RedirectStandardError = true };
            psi.ArgumentList.Add("trash");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(TimeSpan.FromMinutes(2));
            return p.HasExited && p.ExitCode == 0 && !PathExistence.Exists(path);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsSameMount(string a, string b) =>
        string.Equals(MountPointOf(a), MountPointOf(b), StringComparison.Ordinal);

    private static string? MountPointOf(string path)
    {
        string? best = null;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var root = drive.RootDirectory.FullName;
                var prefix = root.EndsWith('/') ? root : root + "/";
                if ((path == root || path.StartsWith(prefix, StringComparison.Ordinal)) &&
                    (best is null || root.Length > best.Length))
                    best = root;
            }
        }
        catch (IOException)
        {
        }
        return best;
    }
}
