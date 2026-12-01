using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parallel.Core.Files.Operations;

/// <summary>Sends items to the Windows Recycle Bin using SHFileOperation with FOF_ALLOWUNDO.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTrashService : ITrashService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    // Ask the user before permanently deleting items that can't go to the Recycle Bin (e.g. network drives).
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    private const int BatchSize = 200;

    public bool IsSupported => true;

    public Task<DeletionResult> MoveToTrashAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var deleted = new List<string>();
            var failures = new List<OperationFailure>();
            int done = 0;

            foreach (var batch in paths.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var op = new SHFILEOPSTRUCT
                {
                    wFunc = FO_DELETE,
                    pFrom = string.Join('\0', batch.Select(Path.GetFullPath)) + '\0',
                    fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT | FOF_WANTNUKEWARNING),
                };
                int rc = SHFileOperation(ref op);

                // SHFileOperation can't tell which items failed, so check what is still there.
                foreach (var path in batch)
                {
                    if (PathExistence.Exists(path))
                        failures.Add(new OperationFailure(path,
                            op.fAnyOperationsAborted != 0 ? "Cancelled." : $"Could not move to Recycle Bin (code 0x{rc:X})."));
                    else
                        deleted.Add(path);
                }

                done += batch.Length;
                progress?.Report(done);
            }

            return new DeletionResult(deleted, failures);
        }, cancellationToken);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
