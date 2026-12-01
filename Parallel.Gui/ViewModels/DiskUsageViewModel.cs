using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Formatting;
using Parallel.Core.Files.Operations;
using Parallel.Core.Files.Platform;
using Parallel.Core.Files.Scanning;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public partial class DiskUsageViewModel : PageViewModel
{
    private readonly DirectoryScanner _scanner;
    private readonly DeletionService _deletion;
    private readonly IDialogService _dialogs;
    private readonly NavigationService _navigation;
    private readonly SettingsStore _settings;
    private bool _syncingSelection;

    public DiskUsageViewModel(DirectoryScanner scanner, DeletionService deletion, IDialogService dialogs,
        NavigationService navigation, SettingsStore settings)
    {
        _scanner = scanner;
        _deletion = deletion;
        _dialogs = dialogs;
        _navigation = navigation;
        _settings = settings;
        Drives = DriveList.Get();
        TargetPath = settings.Current.RecentScanPaths.FirstOrDefault()
                     ?? Drives.FirstOrDefault()?.RootPath
                     ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public override string Title => "Disk usage";
    public override StreamGeometry Icon => Icons.ChartPie;

    public IReadOnlyList<DriveEntry> Drives { get; }
    public RangeObservableCollection<SizeTreeRow> Rows { get; } = [];
    public ObservableCollection<ExtensionRow> Extensions { get; } = [];

    [ObservableProperty] public partial string TargetPath { get; set; }
    [ObservableProperty] public partial DriveEntry? SelectedDrive { get; set; }
    [ObservableProperty] public partial bool IsScanning { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResults))]
    public partial FsNode? Root { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanZoomOut), nameof(ZoomText))]
    public partial FsNode? TreemapRoot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HoverText))]
    public partial FsNode? SelectedNode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HoverText))]
    public partial FsNode? HoveredNode { get; set; }

    [ObservableProperty] public partial SizeTreeRow? SelectedRow { get; set; }
    [ObservableProperty] public partial IReadOnlyDictionary<string, Color>? ExtensionColors { get; set; }
    [ObservableProperty] public partial int TreemapVersion { get; set; }

    public bool HasResults => Root is not null;
    public bool ShowEmptyState => Root is null && !IsScanning;

    // Summary tiles
    [ObservableProperty] public partial string ScanTimeText { get; set; } = string.Empty;
    public string TotalSizeText => Root is null ? "—" : ByteSize.Format(Root.Size);
    public string FileCountText => Root?.FileCount.ToString("N0") ?? "—";
    public string FolderCountText => Root?.DirectoryCount.ToString("N0") ?? "—";
    public string TopTypeText => Extensions.FirstOrDefault()?.Label ?? "—";
    public string TopTypeDetail => Extensions.FirstOrDefault() is { } e ? $"{e.SizeText} · {e.PercentText} of total" : string.Empty;

    private void RaiseStats()
    {
        foreach (var name in new[] { nameof(TotalSizeText), nameof(FileCountText), nameof(FolderCountText),
                     nameof(TopTypeText), nameof(TopTypeDetail), nameof(ShowEmptyState) })
            OnPropertyChanged(name);
    }

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyState));
    public bool CanZoomOut => TreemapRoot is not null && !ReferenceEquals(TreemapRoot, Root);
    public string ZoomText => TreemapRoot is null ? string.Empty : TreemapRoot.FullPath;

    public string HoverText => (HoveredNode ?? SelectedNode) is { } n
        ? $"{n.FullPath}    {ByteSize.Format(n.Size)}" + (n.IsDirectory ? $"    {n.FileCount:N0} files" : string.Empty)
        : string.Empty;

    partial void OnSelectedDriveChanged(DriveEntry? value)
    {
        if (value is not null) TargetPath = value.RootPath;
    }

    public override void OnNavigatedTo(object? parameter)
    {
        if (parameter is not string path) return;
        TargetPath = path;
        if (!IsScanning) ScanCommand.Execute(null);
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var path = await _dialogs.PickFolderAsync("Choose a folder to analyze");
        if (path is null) return;
        TargetPath = path;
        if (!IsScanning) await ScanCommand.ExecuteAsync(null);
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAsync(CancellationToken ct)
    {
        var path = TargetPath?.Trim();
        if (string.IsNullOrEmpty(path)) return;

        IsScanning = true;
        ClearResults();
        var stopwatch = Stopwatch.StartNew();
        var progress = new Progress<ScanProgress>(p =>
        {
            if (IsScanning)
                StatusText = $"Scanning… {p.Files:N0} files · {ByteSize.Format(p.Bytes)} · {p.CurrentPath}";
        });

        try
        {
            var root = await _scanner.ScanAsync(path, progress, ct);
            var stats = await Task.Run(() => ExtensionStats.Compute(root), ct);
            SetResults(root, stats);
            RememberPath(root.FullPath);
            ScanTimeText = $"Scanned in {stopwatch.Elapsed.TotalSeconds:0.0} s";
            StatusText = $"{root.FullPath} · {ScanTimeText.ToLowerInvariant()}";
            RaiseStats();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void ClearResults()
    {
        Rows.ResetWith([]);
        Extensions.Clear();
        SelectedNode = null;
        HoveredNode = null;
        TreemapRoot = null;
        Root = null;
        RaiseStats();
    }

    private void SetResults(FsNode root, IReadOnlyList<ExtensionStat> stats)
    {
        Root = root;
        TreemapRoot = root;
        UpdateExtensions(stats);

        var rootRow = new SizeTreeRow(root, 0, Toggle);
        Rows.ResetWith([rootRow]);
        Expand(rootRow);
        SelectedRow = rootRow;
    }

    private void UpdateExtensions(IReadOnlyList<ExtensionStat> stats)
    {
        var colors = ExtensionPalette.Build(stats);
        ExtensionColors = colors;
        Extensions.Clear();
        long total = Math.Max(1, Root?.Size ?? 1);
        foreach (var s in stats.Take(200))
        {
            var color = colors.TryGetValue(s.Extension, out var c) ? c : ExtensionPalette.Other;
            Extensions.Add(new ExtensionRow(s.Extension, new SolidColorBrush(color), s.Bytes, s.Count, 100.0 * s.Bytes / total));
        }
    }

    private void RememberPath(string path)
    {
        var recent = _settings.Current.RecentScanPaths;
        recent.RemoveAll(p => string.Equals(p, path, PathNames.Comparison));
        recent.Insert(0, path);
        if (recent.Count > 10) recent.RemoveRange(10, recent.Count - 10);
        _settings.Save();
    }

    // ----- Tree -----

    private void Toggle(SizeTreeRow row)
    {
        if (row.IsExpanded) Collapse(row);
        else Expand(row);
    }

    public void Expand(SizeTreeRow row)
    {
        if (row.IsExpanded || !row.HasChildren) return;
        int index = Rows.IndexOf(row);
        if (index < 0) return;
        row.IsExpanded = true;
        var children = row.Node.Children.Select(c => new SizeTreeRow(c, row.Depth + 1, Toggle)).ToList();
        Rows.InsertRange(index + 1, children);
    }

    public void Collapse(SizeTreeRow row)
    {
        if (!row.IsExpanded) return;
        int index = Rows.IndexOf(row);
        if (index < 0) return;
        int end = index + 1;
        while (end < Rows.Count && Rows[end].Depth > row.Depth) end++;

        bool selectionRemoved = SelectedRow is not null && Rows.IndexOf(SelectedRow) is var s && s > index && s < end;
        row.IsExpanded = false;
        Rows.RemoveRange(index + 1, end - index - 1);
        if (selectionRemoved) SelectedRow = row;
    }

    partial void OnSelectedRowChanged(SizeTreeRow? value)
    {
        if (_syncingSelection || value is null) return;
        _syncingSelection = true;
        SelectedNode = value.Node;
        _syncingSelection = false;
    }

    partial void OnSelectedNodeChanged(FsNode? value)
    {
        if (_syncingSelection || value is null) return;
        _syncingSelection = true;
        SelectedRow = RevealRow(value);
        _syncingSelection = false;
    }

    /// <summary>Expands the tree down to <paramref name="node"/> and returns its row.</summary>
    private SizeTreeRow? RevealRow(FsNode node)
    {
        if (Root is null) return null;
        var chain = new List<FsNode>();
        for (var n = node; n is not null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        if (!ReferenceEquals(chain[0], Root)) return null;

        int searchFrom = 0;
        SizeTreeRow? row = null;
        foreach (var step in chain)
        {
            row = null;
            for (int i = searchFrom; i < Rows.Count; i++)
            {
                if (!ReferenceEquals(Rows[i].Node, step)) continue;
                row = Rows[i];
                searchFrom = i + 1;
                break;
            }

            if (row is null) return null;
            if (!ReferenceEquals(step, node)) Expand(row);
        }

        return row;
    }

    // ----- Treemap navigation -----

    [RelayCommand]
    private void ZoomInto(FsNode? node)
    {
        node ??= SelectedNode;
        var dir = node is { IsDirectory: true } ? node : node?.Parent;
        if (dir is not null && dir.Size > 0) TreemapRoot = dir;
    }

    [RelayCommand]
    private void ZoomOut()
    {
        if (CanZoomOut && TreemapRoot?.Parent is { } parent) TreemapRoot = parent;
    }

    [RelayCommand]
    private void ZoomReset() => TreemapRoot = Root;

    // ----- Actions on the selection -----

    [RelayCommand]
    private void OpenInBrowser()
    {
        if (SelectedNode is not { } node) return;
        var dir = node.IsDirectory ? node.FullPath : node.Parent?.FullPath;
        if (dir is not null) _navigation.NavigateTo<BrowserViewModel>(dir);
    }

    [RelayCommand]
    private void OpenItem()
    {
        if (SelectedNode is { } node) TryShell(() => ShellIntegration.Open(node.FullPath));
    }

    [RelayCommand]
    private void Reveal()
    {
        if (SelectedNode is { } node) TryShell(() => ShellIntegration.Reveal(node.FullPath));
    }

    [RelayCommand]
    private void FindDuplicates()
    {
        if (SelectedNode is { IsDirectory: true } node) _navigation.NavigateTo<DuplicatesViewModel>(node.FullPath);
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedNode is not { } node || ReferenceEquals(node, Root) || node.Parent is null) return;

        var what = node.IsDirectory ? $"the folder \"{node.Name}\" and everything in it" : $"\"{node.Name}\"";
        var mode = await _dialogs.ConfirmDeleteAsync("Delete",
            $"Delete {what} ({ByteSize.Format(node.Size)})?", _settings.Current.DefaultDeleteMode);
        if (mode is null) return;

        var path = node.FullPath;
        var result = await _deletion.DeleteAsync([path], mode.Value);
        if (result.Failures.Count > 0)
        {
            await _dialogs.ShowMessageAsync("Delete failed", string.Join("\n", result.Failures.Select(f => $"{f.Path}: {f.Error}")));
            return;
        }

        var parent = node.Parent;
        if (RevealRow(node) is { } row)
        {
            Collapse(row);
            Rows.Remove(row);
        }

        node.RemoveFromTree();
        foreach (var r in Rows) r.Refresh();
        if (TreemapRoot is not null && (ReferenceEquals(TreemapRoot, node) || node.IsAncestorOf(TreemapRoot)))
            TreemapRoot = parent;
        TreemapVersion++;
        SelectedNode = parent;
        if (Root is not null) UpdateExtensions(await Task.Run(() => ExtensionStats.Compute(Root)));
        RaiseStats();

        StatusText = mode == DeleteMode.Trash
            ? $"Moved {path} to the {DialogService.TrashName}."
            : $"Deleted {path}.";
    }

    private void TryShell(Action action)
    {
        try { action(); }
        catch (Exception ex) { StatusText = ex.Message; }
    }
}
