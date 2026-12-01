using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Files.Scanning;

namespace Parallel.Gui.ViewModels;

/// <summary>One visible row of the flattened size tree.</summary>
public sealed partial class SizeTreeRow : ObservableObject
{
    public SizeTreeRow(FsNode node, int depth, Action<SizeTreeRow> toggle)
    {
        Node = node;
        Depth = depth;
        ToggleCommand = new RelayCommand(() => toggle(this));
    }

    public FsNode Node { get; }
    public int Depth { get; }
    public IRelayCommand ToggleCommand { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpanderIcon))]
    public partial bool IsExpanded { get; set; }

    public string Name => Depth == 0 ? Node.FullPath : Node.Name;
    public bool HasChildren => Node.IsDirectory && Node.Children.Count > 0;
    public StreamGeometry Icon => Node.IsDirectory ? Icons.Folder : Icons.File;
    public StreamGeometry ExpanderIcon => IsExpanded ? Icons.ChevronDown : Icons.ChevronRight;
    public string SizeText => ByteSize.Format(Node.Size);
    public double Percent => Node.Parent is { Size: > 0 } p ? 100.0 * Node.Size / p.Size : 100;
    public string PercentText => $"{Percent:0.0}%";
    public double BarWidth => Math.Clamp(Percent, 0, 100) * 0.56;
    public string ItemsText => Node.IsDirectory ? Node.FileCount.ToString("N0") : string.Empty;
    public string ModifiedText => Node.LastWriteUtc == default ? string.Empty : Node.LastWriteUtc.ToLocalTime().ToString("g");
    public Thickness Indent => new(Depth * 16, 0, 0, 0);
    public double IconOpacity => Node.AccessDenied ? 0.4 : 1;

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed record ExtensionRow(string Extension, IBrush Swatch, long Bytes, long Count, double Percent)
{
    public string Label => string.IsNullOrEmpty(Extension) ? "(no extension)" : Extension;
    public string SizeText => ByteSize.Format(Bytes);
    public string CountText => Count.ToString("N0");
    public string PercentText => $"{Percent:0.0}%";
    public double BarWidth => Math.Clamp(Percent, 0, 100) * 0.56;
}

public static class ExtensionPalette
{
    private static readonly Color[] Palette =
    [
        Color.Parse("#4E79A7"), Color.Parse("#F28E2B"), Color.Parse("#E15759"), Color.Parse("#76B7B2"),
        Color.Parse("#59A14F"), Color.Parse("#EDC948"), Color.Parse("#B07AA1"), Color.Parse("#FF9DA7"),
        Color.Parse("#9C755F"), Color.Parse("#86BCB6"), Color.Parse("#D37295"), Color.Parse("#8CD17D"),
    ];

    public static readonly Color Other = Color.FromRgb(0x8A, 0x8F, 0x98);

    /// <summary>Distinct colors for the largest extensions; everything else is grey.</summary>
    public static Dictionary<string, Color> Build(IReadOnlyList<ExtensionStat> stats)
    {
        var map = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (var (stat, i) in stats.Where(s => s.Extension.Length > 0).Take(Palette.Length).Select((s, i) => (s, i)))
            map[stat.Extension] = Palette[i];
        return map;
    }
}
