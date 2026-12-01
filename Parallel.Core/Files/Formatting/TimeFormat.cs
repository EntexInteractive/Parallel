namespace Parallel.Core.Files.Formatting;

public static class TimeFormat
{
    /// <summary>A short duration such as "4.2s", "3m 10s" or "2h 5m" (same style as the CLI).</summary>
    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.TotalSeconds:0.0}s";
}
