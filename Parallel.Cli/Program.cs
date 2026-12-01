// Copyright 2026 Entex Interactive

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Parallel.Cli.Commands;
using Parallel.Core.Config;
using Parallel.Cli.Infrastructure;
using Parallel.Core.Repository;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Parallel.Cli
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            Directory.CreateDirectory(AppConfig.LogDirectory);
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(Path.Combine(AppConfig.LogDirectory, "parallel-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
                .CreateLogger();

            try
            {
                ServiceCollection services = new();
                services.AddSingleton(_ => AppConfig.Load());
                services.AddSingleton<SourcesLogic>();
                services.AddSingleton<ExcludesLogic>();

                CommandApp app = new(new TypeRegistrar(services));
                app.Configure(Configure);

                Log.Information("parallel {Args}", string.Join(' ', args.Where(a => !a.Contains("pass", StringComparison.OrdinalIgnoreCase))));
                using CancellationTokenSource cts = new();
                Console.CancelKeyPress += (_, e) =>
                {
                    if (cts.IsCancellationRequested) return;
                    e.Cancel = true;
                    AnsiConsole.MarkupLine("[yellow]Stopping... (the vault stays consistent; press Ctrl+C again to force)[/]");
                    cts.Cancel();
                };

                return await app.RunAsync(args, cts.Token);
            }
            finally
            {
                await Log.CloseAndFlushAsync();
            }
        }

        private static void Configure(IConfigurator config)
        {
            config.SetApplicationName("parallel");
            config.SetApplicationVersion(Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "dev");
            config.CancellationExitCode(130);
            config.SetExceptionHandler((ex, _) => HandleException(ex));

            config.AddBranch("vaults", v =>
            {
                v.SetDescription("Manage vaults (where backups are stored).");
                v.AddCommand<VaultAddCommand>("add").WithExample("vaults", "add", "nas", "--type", "local", "--path", @"\\nas\backup\parallel");
                v.AddCommand<VaultListCommand>("list");
                v.AddCommand<VaultRemoveCommand>("remove");
                v.AddCommand<VaultEnableCommand>("enable");
                v.AddCommand<VaultPasswdCommand>("passwd");
                v.AddCommand<RecoveryCommand>("recovery");
            });

            config.AddBranch("backup", b =>
            {
                b.SetDescription("Choose which files and folders get backed up. Run the backup with 'parallel sync'.");
                b.SetDefaultCommand<SourcesListCommand>();
                b.AddExample("backup", "add", @"C:\Users\me\Documents");
                b.AddExample("backup", "remove", @"C:\Users\me\Documents");
                b.AddCommand<SourcesAddCommand>("add");
                b.AddCommand<SourcesRemoveCommand>("remove");
                b.AddCommand<SourcesListCommand>("list");
            });

            config.AddCommand<BackupCommand>("sync")
                .WithExample("sync")
                .WithExample("sync", "--path", @"C:\Users\me\Documents");

            config.AddBranch("ignore", b =>
            {
                b.SetDescription("Exclude files and folders from backups.");
                b.AddCommand<IgnoreAddCommand>("add");
                b.AddCommand<IgnoreRemoveCommand>("remove");
                b.AddCommand<IgnoreListCommand>("list");
            });


            config.AddBranch("snapshots", b =>
            {
                b.SetDescription("List, inspect and forget snapshots.");
                b.AddCommand<SnapshotListCommand>("list");
                b.AddCommand<SnapshotShowCommand>("show");
                b.AddCommand<ForgetCommand>("forget").WithExample("snapshots", "forget", "--keep-daily", "7", "--keep-monthly", "12", "--prune");
            });

            config.AddCommand<RestoreCommand>("restore")
                .WithExample("restore", "--path", @"C:\Users\me\Documents\report.docx", "--at", "2026-03-01 18:00")
                .WithExample("restore", "--path", @"C:\Users\me\Documents\report.docx", "--version", "3")
                .WithExample("restore", "--target", @"D:\Recovered");
            config.AddCommand<HistoryCommand>("history").WithExample("history", @"C:\Users\me\Documents\report.docx");
            config.AddBranch("point", b =>
            {
                b.SetDescription("Restore points: named snapshots of everything, kept until you delete them.");
                b.SetDefaultCommand<PointListCommand>();
                b.AddCommand<PointCreateCommand>("create").WithExample("point", "create", "Before Windows update");
                b.AddCommand<PointListCommand>("list");
                b.AddCommand<PointDeleteCommand>("delete");
            });
            config.AddCommand<RollbackCommand>("rollback")
                .WithExample("rollback", "--path", @"C:\Users\me\Documents", "--dry-run")
                .WithExample("rollback", "--at", "2026-03-01 18:00");
            config.AddCommand<OffloadCommand>("offload").WithAlias("free-up").WithExample("offload", @"C:\Users\me\Videos\2019");
            config.AddCommand<DownloadCommand>("download").WithExample("download", @"C:\Users\me\Videos\2019");
            config.AddCommand<PruneCommand>("prune");
            config.AddCommand<StatsCommand>("stats").WithAlias("disk");
            config.AddCommand<CheckCommand>("check").WithExample("check", "--read-data", "--subset", "10");
            config.AddCommand<UnlockCommand>("unlock");
            config.AddCommand<DuplicatesCommand>("duplicates");
        }

        private static int HandleException(Exception ex)
        {
            Exception inner = ex is CommandRuntimeException { InnerException: not null } ? ex.InnerException! : ex;
            switch (inner)
            {
                case CliException or VaultConfigException or WrongPassphraseException or VaultNotFoundException or VaultLockedException or CommandParseException or CommandAppException:
                    Log.Warning("{Message}", inner.Message);
                    AnsiConsole.MarkupLine($"[red]{Markup.Escape(inner.Message)}[/]");
                    return 2;

                case OperationCanceledException:
                    AnsiConsole.MarkupLine("[yellow]Cancelled.[/]");
                    return 130;

                case CorruptDataException:
                    Log.Error(inner, "Vault data problem");
                    AnsiConsole.MarkupLine($"[red]Vault data problem: {Markup.Escape(inner.Message)}[/]");
                    AnsiConsole.MarkupLine("Run [bold]parallel check --read-data[/] for a full report.");
                    return 4;

                default:
                    Log.Error(inner, "Unhandled error");
                    AnsiConsole.MarkupLine($"[red]Error: {Markup.Escape(inner.Message)}[/]");
                    AnsiConsole.MarkupLine($"[grey]Details were written to {Markup.Escape(AppConfig.LogDirectory)}[/]");
                    return 1;
            }
        }
    }
}
