// Copyright 2026 Entex Interactive

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Parallel.Core.Model;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Reads and applies file metadata in a platform-specific way. Never follows symbolic links.
    /// </summary>
    internal static partial class FileMeta
    {
        private const FileAttributes StoredAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
        private const FileAttributes CloudPlaceholder = (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */ | FileAttributes.Offline;

        public const string LinkIsDirectoryKey = "parallel.linkIsDir";
        public const string PlaceholderKey = "parallel.placeholder";

        private static bool _statxUnavailable;
        private static bool _lstatUnavailable;

        /// <summary>
        /// Reads metadata for <paramref name="path"/> into a new node named <paramref name="name"/>.
        /// </summary>
        /// <exception cref="FileNotFoundException">The path does not exist.</exception>
        public static Node Stat(string path, string name)
        {
            Node node = new() { Name = name };
            if (OperatingSystem.IsLinux() && !_statxUnavailable && TryStatx(path, node)) return node;
            if (OperatingSystem.IsMacOS() && !_lstatUnavailable && TryMacLstat(path, node)) return node;
            ManagedStat(path, node);
            return node;
        }

        private static void ManagedStat(string path, Node node)
        {
            FileAttributes attributes = File.GetAttributes(path); // Does not follow links; throws if missing.
            bool isDir = attributes.HasFlag(FileAttributes.Directory);
            FileSystemInfo info = isDir ? new DirectoryInfo(path) : new FileInfo(path);

            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget != null)
            {
                node.Type = NodeType.Symlink;
                node.LinkTarget = info.LinkTarget;
                if (isDir) node.Extended = new() { [LinkIsDirectoryKey] = "1" };
            }
            else if (isDir)
            {
                node.Type = NodeType.Directory;
            }
            else if ((attributes & CloudPlaceholder) != 0)
            {
                // Cloud-only placeholder (OneDrive etc.): reading it would trigger a download.
                node.Type = NodeType.Other;
                node.Size = ((FileInfo)info).Length;
                node.Extended = new() { [PlaceholderKey] = "1" };
            }
            else
            {
                node.Type = NodeType.File;
                node.Size = ((FileInfo)info).Length;
            }

            node.ModifiedTicks = info.LastWriteTimeUtc.Ticks;
            if (OperatingSystem.IsWindows())
            {
                node.Attributes = (int)(attributes & StoredAttributes);
            }
            else if (node.Type is NodeType.File or NodeType.Directory)
            {
                node.Mode = (uint)File.GetUnixFileMode(path);
            }
        }

        #region Linux statx

        private const int AtFdCwd = -100;
        private const int AtSymlinkNoFollow = 0x100;
        private const uint StatxBasicStats = 0x7ff;

        [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Statx(int dirfd, string path, int flags, uint mask, Span<byte> buffer);

        private static bool TryStatx(string path, Node node)
        {
            Span<byte> buf = stackalloc byte[256];
            int result;
            try
            {
                result = Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, buf);
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                _statxUnavailable = true;
                return false;
            }

            if (result != 0) ThrowErrno(path, Marshal.GetLastPInvokeError());

            uint mode = BinaryPrimitives.ReadUInt16LittleEndian(buf[28..]);
            node.Type = TypeFromMode(mode);
            node.Mode = mode & 0xFFF;
            node.Uid = BinaryPrimitives.ReadUInt32LittleEndian(buf[20..]);
            node.Gid = BinaryPrimitives.ReadUInt32LittleEndian(buf[24..]);
            node.Inode = BinaryPrimitives.ReadUInt64LittleEndian(buf[32..]);
            node.Size = node.Type == NodeType.File ? (long)BinaryPrimitives.ReadUInt64LittleEndian(buf[40..]) : 0;
            node.ChangedTicks = Ticks(BinaryPrimitives.ReadInt64LittleEndian(buf[96..]), BinaryPrimitives.ReadUInt32LittleEndian(buf[104..]));
            node.ModifiedTicks = Ticks(BinaryPrimitives.ReadInt64LittleEndian(buf[112..]), BinaryPrimitives.ReadUInt32LittleEndian(buf[120..]));
            node.Device = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(buf[136..]) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(buf[140..]);
            if (node.Type == NodeType.Symlink) node.LinkTarget = new FileInfo(path).LinkTarget;
            return true;
        }

        #endregion

        #region macOS lstat

        [LibraryImport("libc", EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int LstatArm(string path, Span<byte> buffer);

        [LibraryImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int LstatX64(string path, Span<byte> buffer);

        private static bool TryMacLstat(string path, Node node)
        {
            // struct stat (64-bit inode layout): dev i32 @0, mode u16 @4, nlink u16 @6, ino u64 @8, uid @16, gid @20, rdev @24,
            // atime @32, mtime @48, ctime @64, birthtime @80 (timespec: i64 sec, i64 nsec), size i64 @96.
            Span<byte> buf = stackalloc byte[256];
            int result;
            try
            {
                result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? LstatX64(path, buf) : LstatArm(path, buf);
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                _lstatUnavailable = true;
                return false;
            }

            if (result != 0) ThrowErrno(path, Marshal.GetLastPInvokeError());

            uint mode = BinaryPrimitives.ReadUInt16LittleEndian(buf[4..]);
            node.Type = TypeFromMode(mode);
            node.Mode = mode & 0xFFF;
            node.Device = (uint)BinaryPrimitives.ReadInt32LittleEndian(buf);
            node.Inode = BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]);
            node.Uid = BinaryPrimitives.ReadUInt32LittleEndian(buf[16..]);
            node.Gid = BinaryPrimitives.ReadUInt32LittleEndian(buf[20..]);
            node.ModifiedTicks = Ticks(BinaryPrimitives.ReadInt64LittleEndian(buf[48..]), (uint)BinaryPrimitives.ReadInt64LittleEndian(buf[56..]));
            node.ChangedTicks = Ticks(BinaryPrimitives.ReadInt64LittleEndian(buf[64..]), (uint)BinaryPrimitives.ReadInt64LittleEndian(buf[72..]));
            node.Size = node.Type == NodeType.File ? BinaryPrimitives.ReadInt64LittleEndian(buf[96..]) : 0;
            if (node.Type == NodeType.Symlink) node.LinkTarget = new FileInfo(path).LinkTarget;
            return true;
        }

        #endregion

        private static NodeType TypeFromMode(uint mode) => (mode & 0xF000) switch
        {
            0x8000 => NodeType.File,
            0x4000 => NodeType.Directory,
            0xA000 => NodeType.Symlink,
            _ => NodeType.Other, // fifo, socket, device: never read
        };

        private static long Ticks(long seconds, uint nanoseconds) => DateTime.UnixEpoch.Ticks + seconds * TimeSpan.TicksPerSecond + nanoseconds / 100;

        private static void ThrowErrno(string path, int errno)
        {
            if (errno == 2 /* ENOENT */ || errno == 20 /* ENOTDIR */) throw new FileNotFoundException($"Not found: {path}", path);
            if (errno == 13 /* EACCES */ || errno == 1 /* EPERM */) throw new UnauthorizedAccessException($"Access denied: {path}");
            throw new IOException($"stat failed for {path} (errno {errno})");
        }

        #region Restore

        [LibraryImport("libc", EntryPoint = "lchown", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Lchown(string path, uint owner, uint group);

        [LibraryImport("libc", EntryPoint = "geteuid")]
        private static partial uint Geteuid();

        private static readonly Lazy<bool> IsRoot = new(() =>
        {
            if (OperatingSystem.IsWindows()) return false;
            try { return Geteuid() == 0; } catch { return false; }
        });

        /// <summary>
        /// Applies stored metadata to a restored path. Order matters: owner, mode, times, then Windows attributes (ReadOnly last).
        /// </summary>
        /// <param name="restoreOwner">Set the stored uid/gid (only when running as root). Numeric IDs only mean the same user on the machine that made the snapshot.</param>
        public static void Apply(string path, Node node, bool restoreOwner = true)
        {
            if (!OperatingSystem.IsWindows())
            {
                if (restoreOwner && IsRoot.Value && node.Uid != null && node.Gid != null && Lchown(path, node.Uid.Value, node.Gid.Value) != 0)
                    Log.Warning("Could not restore owner of {Path} (errno {Errno})", path, Marshal.GetLastPInvokeError());

                if (node.Mode != null && node.Type is NodeType.File or NodeType.Directory)
                    File.SetUnixFileMode(path, (UnixFileMode)(node.Mode.Value & 0xFFF));
            }

            if (node.Type == NodeType.Symlink) return;

            DateTime modified = new(node.ModifiedTicks, DateTimeKind.Utc);
            if (OperatingSystem.IsWindows())
            {
                FileAttributes current = File.GetAttributes(path);
                if (current.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, current & ~FileAttributes.ReadOnly);
            }

            if (node.Type == NodeType.Directory) Directory.SetLastWriteTimeUtc(path, modified);
            else File.SetLastWriteTimeUtc(path, modified);

            if (OperatingSystem.IsWindows() && node.Attributes != null)
            {
                FileAttributes keep = File.GetAttributes(path) & ~StoredAttributes;
                FileAttributes wanted = (FileAttributes)node.Attributes.Value & StoredAttributes;
                File.SetAttributes(path, keep | wanted | (node.Type == NodeType.Directory ? FileAttributes.Directory : 0));
            }
        }

        #endregion
    }
}
