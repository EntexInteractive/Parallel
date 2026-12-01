using System.Text.Json;
using System.Text.Json.Serialization;
using Parallel.Core.Config;
using Parallel.Core.Files.Cleaning;
using Parallel.Core.Files.Operations;

namespace Parallel.Gui.Settings;

public sealed class AppSettings
{
    public DeleteMode DefaultDeleteMode { get; set; } = DeleteMode.Trash;

    /// <summary>"Default" (follow OS), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "Default";

    public long DuplicateMinSizeBytes { get; set; } = 100 * 1024;
    public bool ShowHiddenFiles { get; set; }

    /// <summary>Colour browser entries by whether they are backed up.</summary>
    public bool ShowBackupStatus { get; set; } = true;

    /// <summary>Checked state of cleaner rules by rule id (missing = rule default).</summary>
    public Dictionary<string, bool> CleanerRuleStates { get; set; } = [];

    /// <summary>Folders the user added to the cleaner.</summary>
    public List<CleanerLocation> CustomCleanerLocations { get; set; } = [];

    /// <summary>User edits to built-in cleaner presets, keyed by rule id.</summary>
    public Dictionary<string, CleanerLocation> CleanerPresetEdits { get; set; } = [];

    /// <summary>Ids of built-in cleaner rules the user removed (restorable).</summary>
    public List<string> HiddenCleanerRules { get; set; } = [];

    public List<string> RecentScanPaths { get; set; } = [];
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SettingsStore(string filePath)
    {
        FilePath = filePath;
        Current = Load(filePath);
    }

    public string FilePath { get; }
    public AppSettings Current { get; }

    /// <summary>Desktop preferences live next to the shared Configuration.json, but in their own file.</summary>
    public static string DefaultFilePath => Path.Combine(AppConfig.Directory, "gui-settings.json");

    /// <summary>Where the standalone FileManager app kept its settings; imported once on first run.</summary>
    private static string LegacyFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileManager", "settings.json");

    public static SettingsStore CreateDefault()
    {
        if (!File.Exists(DefaultFilePath) && File.Exists(LegacyFilePath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DefaultFilePath)!);
                File.Copy(LegacyFilePath, DefaultFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Start with defaults instead.
            }
        }

        return new SettingsStore(DefaultFilePath);
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; failing to save must not crash the app.
        }
    }

    private static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new AppSettings();
    }
}
