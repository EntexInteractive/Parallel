namespace Parallel.Core.Files.Formatting;

public static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        if (bytes < 0) return "-" + Format(-bytes);
        if (bytes < 1024) return $"{bytes} B";

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value switch
        {
            >= 100 => $"{value:0} {Units[unit]}",
            >= 10 => $"{value:0.0} {Units[unit]}",
            _ => $"{value:0.00} {Units[unit]}",
        };
    }
}
