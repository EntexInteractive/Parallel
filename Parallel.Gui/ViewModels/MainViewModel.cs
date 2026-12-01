using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parallel.Gui.Services;

namespace Parallel.Gui.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    public MainViewModel(BackupViewModel backup, SnapshotsViewModel snapshots, VaultsViewModel vaults, MaintenanceViewModel maintenance,
        BrowserViewModel browser, DiskUsageViewModel diskUsage, CleanerViewModel cleaner,
        DuplicatesViewModel duplicates, SettingsViewModel settings, NavigationService navigation)
    {
        // The file browser is the centre of the app: status, versions, restore and rollback all start there.
        BackupPages = [browser, backup, snapshots, vaults, maintenance];
        Pages = [diskUsage, cleaner, duplicates];
        FooterPages = [settings];
        CurrentPage = browser;

        navigation.NavigationRequested += (type, parameter) =>
        {
            var page = AllPages.First(p => p.GetType() == type);
            CurrentPage = page;
            page.OnNavigatedTo(parameter);
        };
    }

    /// <summary>Opens a page by title, e.g. from the command line: --page "disk usage" --path D:\Data</summary>
    public void OpenPage(string title, string? parameter)
    {
        var page = AllPages
            .FirstOrDefault(p => string.Equals(p.Title, title, StringComparison.OrdinalIgnoreCase));
        if (page is null) return;
        CurrentPage = page;
        if (parameter is not null) page.OnNavigatedTo(parameter);
    }

    public IReadOnlyList<PageViewModel> BackupPages { get; }
    public IReadOnlyList<PageViewModel> Pages { get; }
    public IReadOnlyList<PageViewModel> FooterPages { get; }

    [ObservableProperty] public partial PageViewModel CurrentPage { get; set; }

    /// <summary>Used by the "No vault yet" card on every vault page.</summary>
    [RelayCommand]
    private void ShowVaults() => CurrentPage = AllPages.OfType<VaultsViewModel>().First();

    private IEnumerable<PageViewModel> AllPages => BackupPages.Concat(Pages).Concat(FooterPages);

    /// <summary>Selection of the backup list (null while another page is active).</summary>
    public PageViewModel? SelectedBackupPage
    {
        get => BackupPages.Contains(CurrentPage) ? CurrentPage : null;
        set
        {
            if (value is not null) CurrentPage = value;
        }
    }

    /// <summary>Selection of the tools list (null while another page is active).</summary>
    public PageViewModel? SelectedMainPage
    {
        get => Pages.Contains(CurrentPage) ? CurrentPage : null;
        set
        {
            if (value is not null) CurrentPage = value;
        }
    }

    public PageViewModel? SelectedFooterPage
    {
        get => FooterPages.Contains(CurrentPage) ? CurrentPage : null;
        set
        {
            if (value is not null) CurrentPage = value;
        }
    }

    partial void OnCurrentPageChanged(PageViewModel value)
    {
        value.OnActivated();
        OnPropertyChanged(nameof(SelectedBackupPage));
        OnPropertyChanged(nameof(SelectedMainPage));
        OnPropertyChanged(nameof(SelectedFooterPage));
    }
}
