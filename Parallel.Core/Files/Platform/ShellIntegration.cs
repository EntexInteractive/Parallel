using System.Diagnostics;

namespace Parallel.Core.Files.Platform;

/// <summary>Opens files with their default application and reveals items in the OS file manager.</summary>
public static class ShellIntegration
{
    public static void Open(string path)
    {
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else
            Run(OperatingSystem.IsMacOS() ? "open" : "xdg-open", path);
    }

    public static void Reveal(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo("explorer.exe");
            psi.ArgumentList.Add($"/select,{path}");
            Process.Start(psi);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Run("open", "-R", path);
        }
        else
        {
            Run("xdg-open", Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
        }
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }
}
