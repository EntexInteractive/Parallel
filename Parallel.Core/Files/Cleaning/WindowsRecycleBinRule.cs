using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Parallel.Core.Files.Operations;

namespace Parallel.Core.Files.Cleaning;

[SupportedOSPlatform("windows")]
internal sealed class WindowsRecycleBinRule : CleanerRule
{
    private const string PseudoPath = "Recycle Bin";

    public override Task<IReadOnlyList<CleanItem>> FindAsync(CancellationToken cancellationToken = default)
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        IReadOnlyList<CleanItem> items = SHQueryRecycleBin(null, ref info) == 0 && info.i64NumItems > 0
            ? [new CleanItem($"{PseudoPath} ({info.i64NumItems:N0} items)", info.i64Size)]
            : [];
        return Task.FromResult(items);
    }

    public override Task<DeletionResult> CleanAsync(IReadOnlyList<CleanItem> items, DeletionService deletion,
        DeleteMode mode, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (items.Count == 0) return Task.FromResult(DeletionResult.Empty);
        return Task.Run(() =>
        {
            const uint flags = 0x1 | 0x2 | 0x4; // NOCONFIRMATION | NOPROGRESSUI | NOSOUND
            int hr = SHEmptyRecycleBin(IntPtr.Zero, null, flags);
            progress?.Report(items.Count);
            // S_OK, or E_UNEXPECTED when it was already empty.
            return hr == 0 || hr == unchecked((int)0x8000FFFF)
                ? new DeletionResult(items.Select(i => i.Path).ToList(), [])
                : new DeletionResult([], [new OperationFailure(PseudoPath, $"Failed to empty (0x{hr:X8}).")]);
        }, cancellationToken);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
