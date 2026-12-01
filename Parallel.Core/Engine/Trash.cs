// Copyright 2026 Entex Interactive

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Removes files without destroying them: the Recycle Bin on Windows, otherwise a dated folder in Parallel's trash
    /// that keeps each item's original path so it can be found again.
    /// </summary>
    public static class Trash
    {
        public static string DefaultDirectory => Path.Combine(Config.AppConfig.Directory, "trash");

        /// <param name="session">The trash folder for this run, created on first use (shared by the items of one rollback).</param>
        public static void Move(string path, bool isDirectory, ref string? session, string? trashDirectory = null)
        {
            if (OperatingSystem.IsWindows() && trashDirectory == null)
            {
                if (isDirectory)
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                return;
            }

            session ??= Path.Combine(trashDirectory ?? DefaultDirectory, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            string dest = Path.Combine([session, .. PathMap.ToComponents(path).Select(PathMap.Sanitize)]);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (isDirectory) Directory.Move(path, dest);
            else File.Move(path, dest);
        }
    }
}
