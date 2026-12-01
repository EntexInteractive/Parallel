using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Core.Files.Operations;
using Parallel.Core.Files.Platform;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public sealed record PlaceItem(string Name, string Path, StreamGeometry Icon, string? Detail = null, double? UsedPercent = null)
{
    public bool IsDrive => UsedPercent is not null;
    public double BarWidth => (UsedPercent ?? 0) * 1.2;
}

/// <summary>Items copied or cut in the browser, shared by all tabs and panes.</summary>
public sealed record BrowserClipboard(IReadOnlyList<string> Paths, bool IsCut);

public partial class BrowserViewModel : PageViewModel
{
    public BrowserViewModel(FileOperations operations, DeletionService deletion, IDialogService dialogs,
        NavigationService navigation, SettingsStore settings, BackupStatusService backupStatus,
        VaultStore store, VaultSession session, ContinuousVersionService versions)
    {
        BackupStatus = backupStatus;
        Store = store;
        Session = session;
        Versions = versions;
        Operations = operations;
        Deletion = deletion;
        Dialogs = dialogs;
        Navigation = navigation;
        Settings = settings;

        Places = BuildPlaces();
        Favorites = Places.Where(p => !p.IsDrive).ToList();
        Drives = Places.Where(p => p.IsDrive).ToList();
        var start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LeftPane = new BrowserPaneViewModel(this, start);
        RightPane = new BrowserPaneViewModel(this, start);
        ActivePane = LeftPane;
    }

    public override string Title => "Browser";
    public override StreamGeometry Icon => Icons.Folder;

    internal FileOperations Operations { get; }
    internal DeletionService Deletion { get; }
    internal IDialogService Dialogs { get; }
    internal NavigationService Navigation { get; }
    internal SettingsStore Settings { get; }
    internal BackupStatusService BackupStatus { get; }
    internal VaultStore Store { get; }
    internal VaultSession Session { get; }
    internal ContinuousVersionService Versions { get; }

    public IReadOnlyList<PlaceItem> Places { get; }
    public IReadOnlyList<PlaceItem> Favorites { get; }
    public IReadOnlyList<PlaceItem> Drives { get; }
    public BrowserPaneViewModel LeftPane { get; }
    public BrowserPaneViewModel RightPane { get; }

    [ObservableProperty] public partial BrowserPaneViewModel ActivePane { get; set; }
    [ObservableProperty] public partial bool IsSplit { get; set; }
    [ObservableProperty] public partial BrowserClipboard? Clipboard { get; set; }

    /// <summary>The pane that isn't active (target for "copy to other pane").</summary>
    public BrowserPaneViewModel? OtherPane => IsSplit ? ReferenceEquals(ActivePane, LeftPane) ? RightPane : LeftPane : null;

    partial void OnActivePaneChanged(BrowserPaneViewModel value) => OnPropertyChanged(nameof(OtherPane));
    partial void OnIsSplitChanged(bool value)
    {
        if (!value) ActivePane = LeftPane;
        OnPropertyChanged(nameof(OtherPane));
    }

    public override void OnNavigatedTo(object? parameter)
    {
        if (parameter is string path) ActivePane.OpenTab(path);
    }

    [RelayCommand]
    private void OpenPlace(PlaceItem? place)
    {
        if (place is not null) ActivePane.SelectedTab?.Navigate(place.Path);
    }

    [RelayCommand]
    private void ToggleSplit() => IsSplit = !IsSplit;

    private static IReadOnlyList<PlaceItem> BuildPlaces()
    {
        var places = new List<PlaceItem>();
        void Add(string name, Environment.SpecialFolder folder, StreamGeometry icon)
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path) &&
                !places.Any(p => string.Equals(p.Path, path, PathNames.Comparison)))
                places.Add(new PlaceItem(name, path, icon));
        }

        Add("Home", Environment.SpecialFolder.UserProfile, Icons.Home);
        Add("Desktop", Environment.SpecialFolder.Desktop, Icons.Folder);
        Add("Documents", Environment.SpecialFolder.MyDocuments, Icons.Folder);

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads)) places.Add(new PlaceItem("Downloads", downloads, Icons.Folder));

        Add("Pictures", Environment.SpecialFolder.MyPictures, Icons.Folder);
        Add("Music", Environment.SpecialFolder.MyMusic, Icons.Folder);
        Add("Videos", Environment.SpecialFolder.MyVideos, Icons.Folder);

        foreach (var drive in DriveList.Get())
            places.Add(new PlaceItem(drive.Label, drive.RootPath, Icons.Drive, drive.Description, drive.UsedPercent));
        return places;
    }
}

public partial class BrowserPaneViewModel : ObservableObject
{
    public BrowserPaneViewModel(BrowserViewModel owner, string startPath)
    {
        Owner = owner;
        OpenTab(startPath);
    }

    public BrowserViewModel Owner { get; }
    public ObservableCollection<BrowserTabViewModel> Tabs { get; } = [];

    [ObservableProperty] public partial BrowserTabViewModel? SelectedTab { get; set; }

    public void Activate() => Owner.ActivePane = this;

    public void OpenTab(string path)
    {
        var tab = new BrowserTabViewModel(this);
        Tabs.Add(tab);
        SelectedTab = tab;
        tab.Navigate(path);
    }

    [RelayCommand]
    private void NewTab() => OpenTab(SelectedTab?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    [RelayCommand]
    private void CloseTab(BrowserTabViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || Tabs.Count <= 1) return;
        int index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        tab.Dispose();
        if (ReferenceEquals(SelectedTab, tab) || SelectedTab is null)
            SelectedTab = Tabs[Math.Clamp(index, 0, Tabs.Count - 1)];
    }
}
