// Copyright 2026 Entex Interactive

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Parallel.Core.Engine;

namespace Parallel.Core.Config
{
    [JsonConverter(typeof(JsonStringEnumConverter<VaultType>))]
    public enum VaultType
    {
        Local,
        S3,
        Sftp,
    }

    /// <summary>
    /// How long old versions are kept. The defaults work like Windows File History: every version for a day, then one per hour for a week,
    /// one per day for a month, one per week for a year and one per month after that. -1 means no limit. Restore points are always kept.
    /// </summary>
    public sealed class RetentionConfig
    {
        public int Last { get; set; } = 1;
        public int Hourly { get; set; } = 168;
        public int Daily { get; set; } = 30;
        public int Weekly { get; set; } = 52;
        public int Monthly { get; set; } = RetentionPolicy.Unlimited;
        public int Yearly { get; set; }
        public int WithinDays { get; set; } = 1;

        /// <summary>True for the defaults of configuration version 2 (7 daily, 5 weekly, 12 monthly, 3 yearly).</summary>
        [JsonIgnore] public bool IsOldDefault => Last == 0 && Hourly == 0 && Daily == 7 && Weekly == 5 && Monthly == 12 && Yearly == 3 && WithinDays == 0;

        public RetentionPolicy ToPolicy() => new()
        {
            Last = Last, Hourly = Hourly, Daily = Daily, Weekly = Weekly, Monthly = Monthly, Yearly = Yearly,
            Within = WithinDays > 0 ? TimeSpan.FromDays(WithinDays) : null,
        };
    }

    /// <summary>
    /// One vault as configured on this machine. Secrets are stored protected (DPAPI on Windows, owner-only file elsewhere) and never uploaded.
    /// </summary>
    public sealed class VaultConfig
    {
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public VaultType Type { get; set; }

        /// <summary>Local: vault folder. SFTP: absolute folder on the server. S3: key prefix inside the bucket.</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>S3: endpoint URL. SFTP: host[:port].</summary>
        public string? Address { get; set; }

        public string? Bucket { get; set; }
        public string? Region { get; set; }
        public bool ForcePathStyle { get; set; } = true;

        /// <summary>S3 access key or SFTP user.</summary>
        public string? Username { get; set; }

        /// <summary>S3 secret key or SFTP password / key passphrase (protected).</summary>
        public string? Secret { get; set; }

        public string? PrivateKeyFile { get; set; }

        /// <summary>SFTP host key fingerprint (SHA-256), pinned on first connection.</summary>
        public string? HostKey { get; set; }

        /// <summary>Vault passphrase (protected). Optional: without it you are asked each time.</summary>
        public string? Passphrase { get; set; }

        /// <summary>ID of the vault, recorded when it was added, to detect pointing at a different vault.</summary>
        public string? VaultId { get; set; }

        public List<string> Sources { get; set; } = new();
        public List<string> Excludes { get; set; } = new();
        public RetentionConfig Retention { get; set; } = new();

        /// <summary>Save a new version shortly after files change (while the desktop app runs).</summary>
        public bool ContinuousVersions { get; set; } = true;

        public bool UseVss { get; set; } = true;
        public bool OneFileSystem { get; set; }

        public string Describe() => Type switch
        {
            VaultType.Local => Path,
            VaultType.S3 => $"s3://{Bucket}/{Path} ({Address})",
            VaultType.Sftp => $"sftp://{Username}@{Address}{Path}",
            _ => Type.ToString(),
        };
    }

    public sealed class AppConfig
    {
        /// <summary>3: File History retention defaults, no scheduler. Version 2 is migrated on load.</summary>
        public const int CurrentVersion = 3;

        public int Version { get; set; } = CurrentVersion;
        public List<VaultConfig> Vaults { get; set; } = new();

        /// <summary>
        /// Ignore rules for this machine (same syntax as a vault's excludes). They apply to every vault's backups,
        /// and the desktop app's duplicate finder and cleaner skip them too.
        /// </summary>
        public List<string> Ignore { get; set; } = new();

        /// <summary>The global ignore rules followed by the vault's own excludes.</summary>
        public IReadOnlyList<string> ExcludesFor(VaultConfig vault) => [.. Ignore, .. vault.Excludes];

        [JsonIgnore]
        public static string Directory
        {
            get
            {
                string? overridden = Environment.GetEnvironmentVariable("PARALLEL_CONFIG_DIR");
                if (!string.IsNullOrEmpty(overridden)) return overridden;
                if (OperatingSystem.IsWindows()) return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Parallel");
                if (OperatingSystem.IsMacOS()) return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Parallel");
                string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                return System.IO.Path.Combine(string.IsNullOrEmpty(xdg) ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config") : xdg, "parallel");
            }
        }

        [JsonIgnore] public static string FilePath => System.IO.Path.Combine(Directory, "Configuration.json");
        [JsonIgnore] public static string CacheDirectory => System.IO.Path.Combine(Directory, "cache");
        [JsonIgnore] public static string LogDirectory => System.IO.Path.Combine(Directory, "logs");

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static AppConfig Load()
        {
            if (!File.Exists(FilePath)) return new AppConfig();

            string json = File.ReadAllText(FilePath);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                if (!doc.RootElement.TryGetProperty(nameof(Version), out JsonElement v) || v.GetInt32() is not (2 or CurrentVersion))
                {
                    // Configuration from the old engine: keep it aside, start fresh.
                    string legacy = System.IO.Path.Combine(Directory, "Configuration.legacy.json");
                    File.Move(FilePath, legacy, overwrite: true);
                    return new AppConfig();
                }
            }

            AppConfig config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            Migrate(config);
            return config;
        }

        /// <summary>Brings a version 2 configuration up to date. Settings the user changed are kept; old defaults get the new ones.</summary>
        internal static void Migrate(AppConfig config)
        {
            if (config.Version >= CurrentVersion) return;
            foreach (VaultConfig vault in config.Vaults)
            {
                if (vault.Retention.IsOldDefault) vault.Retention = new RetentionConfig();
            }

            config.Version = CurrentVersion;
        }

        public void Save()
        {
            System.IO.Directory.CreateDirectory(Directory);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, FilePath, overwrite: true);
        }

        public VaultConfig? Find(string nameOrIndex)
        {
            return Vaults.FirstOrDefault(v => v.Name.Equals(nameOrIndex, StringComparison.OrdinalIgnoreCase))
                   ?? (int.TryParse(nameOrIndex, out int i) && i >= 1 && i <= Vaults.Count ? Vaults[i - 1] : null);
        }
    }

    /// <summary>
    /// Protects secrets at rest in the local configuration file.
    /// </summary>
    public static class Secrets
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Parallel.Vault.Secret.v2");

        public static string? Protect(string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            if (OperatingSystem.IsWindows()) return "dpapi:" + Convert.ToBase64String(ProtectWindows(Encoding.UTF8.GetBytes(value)));
            return "plain:" + value; // The configuration file itself is readable by its owner only.
        }

        public static string? Unprotect(string? stored)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This secret was protected on Windows; enter it again on this system.");
                try
                {
                    return Encoding.UTF8.GetString(UnprotectWindows(Convert.FromBase64String(stored[6..])));
                }
                catch (CryptographicException)
                {
                    throw new CryptographicException("A stored secret cannot be decrypted. It was saved by another Windows user (for example when the service runs as a different account). Enter it again with 'parallel vaults add' as this user.");
                }
            }

            if (stored.StartsWith("plain:", StringComparison.Ordinal)) return stored[6..];
            return stored;
        }

        [SupportedOSPlatform("windows")]
        private static byte[] ProtectWindows(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

        [SupportedOSPlatform("windows")]
        private static byte[] UnprotectWindows(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
    }
}
