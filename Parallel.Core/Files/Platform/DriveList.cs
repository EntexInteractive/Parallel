using Parallel.Core.Files.Formatting;

namespace Parallel.Core.Files.Platform;

public sealed record DriveEntry(string RootPath, string Label, long TotalBytes, long FreeBytes)
{
    public string Description => TotalBytes > 0
        ? $"{Label} — {ByteSize.Format(FreeBytes)} free of {ByteSize.Format(TotalBytes)}"
        : Label;

    public double UsedPercent => TotalBytes > 0 ? 100.0 * (TotalBytes - FreeBytes) / TotalBytes : 0;
}

public static class DriveList
{
    private static readonly string[] IgnoredUnixPrefixes = ["/proc", "/sys", "/dev", "/run", "/snap", "/boot/efi", "/System/Volumes"];

    /// <summary>Ready, user-relevant drives / mount points.</summary>
    public static IReadOnlyList<DriveEntry> Get()
    {
        var result = new List<DriveEntry>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (IOException) { return result; }

        foreach (var d in drives)
        {
            try
            {
                if (!d.IsReady) continue;
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network)) continue;
                var root = d.RootDirectory.FullName;
                if (!OperatingSystem.IsWindows() &&
                    root != "/" && IgnoredUnixPrefixes.Any(p => root.StartsWith(p, StringComparison.Ordinal)))
                    continue;
                if (d.TotalSize <= 0) continue;

                var label = OperatingSystem.IsWindows()
                    ? string.IsNullOrEmpty(d.VolumeLabel) ? root : $"{d.VolumeLabel} ({root.TrimEnd('\\')})"
                    : root;
                result.Add(new DriveEntry(root, label, d.TotalSize, d.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }
}
