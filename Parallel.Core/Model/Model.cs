// Copyright 2026 Entex Interactive

using System.Text.Json;
using System.Text.Json.Serialization;
using Parallel.Core.Chunking;

namespace Parallel.Core.Model
{
    [JsonConverter(typeof(JsonStringEnumConverter<NodeType>))]
    public enum NodeType
    {
        File,
        Directory,
        Symlink,
        Other,
    }

    [JsonConverter(typeof(JsonStringEnumConverter<BlobType>))]
    public enum BlobType
    {
        Data,
        Tree,
    }

    /// <summary>
    /// One entry in a directory listing.
    /// </summary>
    public sealed class Node
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("type")] public NodeType Type { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }

        /// <summary>Last write time, UTC ticks.</summary>
        [JsonPropertyName("mtime")] public long ModifiedTicks { get; set; }

        /// <summary>Unix status change time, UTC ticks (change detection only).</summary>
        [JsonPropertyName("ctime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ChangedTicks { get; set; }

        [JsonPropertyName("inode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ulong? Inode { get; set; }
        [JsonPropertyName("device"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ulong? Device { get; set; }

        /// <summary>Unix permission bits (including setuid/setgid/sticky).</summary>
        [JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Mode { get; set; }

        [JsonPropertyName("uid"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Uid { get; set; }
        [JsonPropertyName("gid"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Gid { get; set; }

        /// <summary>Windows file attributes (ReadOnly, Hidden, System, Archive).</summary>
        [JsonPropertyName("attributes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Attributes { get; set; }

        [JsonPropertyName("linkTarget"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LinkTarget { get; set; }

        /// <summary>For files: data blob IDs in order.</summary>
        [JsonPropertyName("content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Content { get; set; }

        /// <summary>For directories: the tree blob ID of the directory's listing.</summary>
        [JsonPropertyName("subtree"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Subtree { get; set; }

        /// <summary>Reserved for future metadata (NTFS ACLs, alternate data streams, xattrs).</summary>
        [JsonPropertyName("extended"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Extended { get; set; }

        public Node Clone()
        {
            Node copy = (Node)MemberwiseClone();
            copy.Content = Content?.ToList();
            copy.Extended = Extended == null ? null : new Dictionary<string, string>(Extended);
            return copy;
        }
    }

    /// <summary>
    /// A directory listing. Nodes are sorted by name (ordinal) so equal directories produce equal tree blobs.
    /// </summary>
    public sealed class Tree
    {
        [JsonPropertyName("nodes")] public List<Node> Nodes { get; set; } = new();

        public Node? Find(string name) => Nodes.FirstOrDefault(n => n.Name == name);
    }

    public sealed class SnapshotSummary
    {
        [JsonPropertyName("files")] public long Files { get; set; }
        [JsonPropertyName("directories")] public long Directories { get; set; }
        [JsonPropertyName("bytes")] public long Bytes { get; set; }
        [JsonPropertyName("filesNew")] public long FilesNew { get; set; }
        [JsonPropertyName("filesChanged")] public long FilesChanged { get; set; }
        [JsonPropertyName("filesUnchanged")] public long FilesUnchanged { get; set; }
        [JsonPropertyName("bytesAdded")] public long BytesAdded { get; set; }
        [JsonPropertyName("errors")] public long Errors { get; set; }
        [JsonPropertyName("seconds")] public double Seconds { get; set; }
    }

    /// <summary>Tags with a meaning to Parallel.</summary>
    public static class SnapshotTags
    {
        /// <summary>Made automatically after files changed.</summary>
        public const string Auto = "auto";

        /// <summary>A named snapshot the user made on purpose. Retention never removes it.</summary>
        public const string RestorePoint = "restore-point";

        /// <summary>Made automatically just before a rollback, so the rollback can be undone.</summary>
        public const string BeforeRollback = "before-rollback";
    }

    /// <summary>
    /// The state of the backed up paths at one point in time.
    /// </summary>
    public sealed class Snapshot
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("time")] public DateTimeOffset Time { get; set; }
        [JsonPropertyName("host")] public string Host { get; set; } = string.Empty;

        /// <summary>"windows", "linux" or "macos". See <see cref="Engine.SnapshotPaths.OsOf"/>.</summary>
        [JsonPropertyName("os"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Os { get; set; }

        [JsonPropertyName("user")] public string User { get; set; } = string.Empty;
        [JsonPropertyName("paths")] public List<string> Paths { get; set; } = new();
        [JsonPropertyName("tree")] public string Tree { get; set; } = string.Empty;
        [JsonPropertyName("parent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Parent { get; set; }
        [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();

        /// <summary>The name a user gave a restore point (see <see cref="SnapshotTags.RestorePoint"/>).</summary>
        [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; set; }

        [JsonIgnore] public bool IsRestorePoint => Tags.Contains(SnapshotTags.RestorePoint, StringComparer.OrdinalIgnoreCase);
        [JsonPropertyName("summary")] public SnapshotSummary Summary { get; set; } = new();
    }

    /// <summary>
    /// Plaintext vault configuration. Contains no secrets.
    /// </summary>
    public sealed class RepoConfig
    {
        public const int CurrentVersion = 2;

        [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("created")] public DateTimeOffset Created { get; set; }
        [JsonPropertyName("chunker")] public ChunkerParameters Chunker { get; set; } = ChunkerParameters.CreateDefault(0);
    }

    public sealed class BlobEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("type")] public BlobType Type { get; set; }
        [JsonPropertyName("offset")] public long Offset { get; set; }
        [JsonPropertyName("length")] public int Length { get; set; }
        [JsonPropertyName("rawLength")] public int RawLength { get; set; }
    }

    public sealed class PackEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("blobs")] public List<BlobEntry> Blobs { get; set; } = new();
    }

    /// <summary>
    /// Maps blobs to the packs that contain them.
    /// </summary>
    public sealed class IndexFile
    {
        [JsonPropertyName("packs")] public List<PackEntry> Packs { get; set; } = new();
    }

    /// <summary>
    /// Stored at the end of each pack so the index can be rebuilt from packs alone.
    /// </summary>
    public sealed class PackHeader
    {
        [JsonPropertyName("blobs")] public List<BlobEntry> Blobs { get; set; } = new();
    }

    public sealed class LockFile
    {
        [JsonPropertyName("host")] public string Host { get; set; } = string.Empty;
        [JsonPropertyName("user")] public string User { get; set; } = string.Empty;
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("time")] public DateTimeOffset Time { get; set; }
        [JsonPropertyName("exclusive")] public bool Exclusive { get; set; }
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
    [JsonSerializable(typeof(Tree))]
    [JsonSerializable(typeof(Snapshot))]
    [JsonSerializable(typeof(RepoConfig))]
    [JsonSerializable(typeof(IndexFile))]
    [JsonSerializable(typeof(PackHeader))]
    [JsonSerializable(typeof(LockFile))]
    [JsonSerializable(typeof(Crypto.KeyFile))]
    internal partial class RepoJson : JsonSerializerContext
    {
    }

    internal static class Json
    {
        public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, typeof(T), RepoJson.Default);

        public static T Deserialize<T>(ReadOnlySpan<byte> data)
        {
            return (T)(JsonSerializer.Deserialize(data, typeof(T), RepoJson.Default) ?? throw new JsonException($"Empty {typeof(T).Name}"));
        }
    }
}
