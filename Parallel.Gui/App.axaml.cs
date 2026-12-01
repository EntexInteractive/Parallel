using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Parallel.Core.Files.Duplicates;
using Parallel.Core.Files.Operations;
using Parallel.Core.Files.Scanning;
using Parallel.Gui.Settings;
using Parallel.Gui.Services;
using Parallel.Gui.ViewModels;
using Parallel.Gui.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Parallel.Gui;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Services = ConfigureServices();
        var settings = Services.GetRequiredService<SettingsStore>();
        ApplyTheme(settings.Current.Theme);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var main = Services.GetRequiredService<MainViewModel>();
            desktop.MainWindow = new MainWindow { DataContext = main };
            if (ArgValue(desktop.Args, "--page") is { } page)
                main.OpenPage(page, ArgValue(desktop.Args, "--path"));
            desktop.ShutdownRequested += (_, _) => settings.Save();

            // Save versions shortly after files change, while the app runs.
            var versions = Services.GetRequiredService<ContinuousVersionService>();
            versions.Start();
            desktop.Exit += (_, _) => Task.Run(() => versions.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(10));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static string? ArgValue(string[]? args, string name)
    {
        if (args is null) return null;
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static void ApplyTheme(string theme)
    {
        if (Current is null) return;
        Current.RequestedThemeVariant = theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // Core
        services.AddSingleton(_ => SettingsStore.CreateDefault());
        services.AddSingleton(_ => TrashServiceFactory.Create());
        services.AddSingleton<DeletionService>();
        services.AddSingleton<FileOperations>();
        services.AddSingleton<DirectoryScanner>();
        services.AddSingleton<DuplicateFinder>();

        // UI services
        services.AddSingleton<NavigationService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<VaultStore>();
        services.AddSingleton<VaultSession>();
        services.AddSingleton<BackupStatusService>();
        services.AddSingleton<ContinuousVersionService>();

        // Pages
        services.AddSingleton<BackupViewModel>();
        services.AddSingleton<SnapshotsViewModel>();
        services.AddSingleton<VaultsViewModel>();
        services.AddSingleton<MaintenanceViewModel>();
        services.AddSingleton<BrowserViewModel>();
        services.AddSingleton<DiskUsageViewModel>();
        services.AddSingleton<CleanerViewModel>();
        services.AddSingleton<DuplicatesViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }
}
