using System.Data.Common;
using System.Reflection;

using ArtisanLogbook.Cli.Commands;
using ArtisanLogbook.Runtime;

using Microsoft.Extensions.DependencyInjection;

using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Extensions.DependencyInjection;

namespace ArtisanLogbook.Cli;

public static class CompanionCommandApp
{
    public static CommandApp Create(
        IAnsiConsole console, ApplicationPaths paths,
        IInitializationPrompts? prompts = null, IEnumerable<string>? installationHints = null,
        OneDriveEnvironment? oneDrive = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(console);
        services.AddSingleton(paths);
        services.AddSingleton<CompanionSettingsStore>();
        services.AddSingleton<InstallationDiscovery>();
        services.AddSingleton<IInitializationPrompts>(prompts ?? new SpectreInitializationPrompts(console));
        services.AddSingleton(oneDrive ?? new OneDriveEnvironment());
        services.AddSingleton(new InstallationHints((installationHints ?? InstallationDiscovery.CurrentHints()).ToArray()));
        CommandApp app = new(new DependencyInjectionRegistrar(services));
        app.Configure(config =>
        {
            config.Settings.Console = console;
            config.SetApplicationName("artisanlogbook");
            config.UseStrictParsing();
            config.SetApplicationVersion(typeof(CompanionCommandApp).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);
            config.ValidateExamples();
            config.AddCommand<InitCommand>("init")
                .WithDescription("Interactively configure World of Warcraft installation roots (no import).")
                .WithExample(["init"]);
            config.AddCommand<ImportCommand>("import")
                .WithDescription("Import snapshots with concise change summaries; use --verbose for complete diagnostics.")
                .WithExample(["import"])
                .WithExample(["import", "ArtisanLogbook_Core.lua"])
                .WithExample(["import", "--verbose"])
                .WithExample(["import", "ArtisanLogbook_Core.lua", "--verbose"])
                .WithExample(["import", "ArtisanLogbook_Core.lua", "--database", "history.duckdb"]);
            config.AddBranch("history", history =>
            {
                history.SetDescription("Transfer canonical crafting history offline.");
                history.AddCommand<HistoryExportCommand>("export")
                    .WithDescription("Stream a read-only history snapshot to a portable ZIP archive.")
                    .WithExample(["history", "export", "crafts.alhistory"]);
                history.AddCommand<HistoryImportCommand>("import")
                    .WithDescription("Verify a portable history archive and merge it into the local database.")
                    .WithExample(["history", "import", "crafts.alhistory"]);
            });
            config.AddBranch<SyncBranchSettings>("sync", sync =>
            {
                sync.SetDescription("Synchronize history through a trusted shared directory or OneDrive: import other " +
                    "installations' batches, then publish local changes (one manual cycle).");
                sync.SetDefaultCommand<SyncCommand>();
                sync.AddCommand<SyncStatusCommand>("status")
                    .WithDescription("Show local synchronization identity, checkpoints and issues without syncing.")
                    .WithExample(["sync", "status"]);
                sync.AddBranch<OneDriveBranchSettings>("onedrive", onedrive =>
                {
                    onedrive.SetDescription("Manage the personal OneDrive connection (Microsoft Graph app folder) used by " +
                        "'sync --onedrive'.");
                    onedrive.AddCommand<OneDriveLoginCommand>("login")
                        .WithDescription("Sign in with a personal Microsoft account (device code, or --browser) and bind its app folder.")
                        .WithExample(["sync", "onedrive", "login"])
                        .WithExample(["sync", "onedrive", "login", "--browser"])
                        .WithExample(["sync", "onedrive", "login", "--full-drive"]);
                    onedrive.AddCommand<OneDriveLogoutCommand>("logout")
                        .WithDescription("Remove cached credentials and the connection; remote history is kept.")
                        .WithExample(["sync", "onedrive", "logout"]);
                    onedrive.AddCommand<OneDriveStatusCommand>("status")
                        .WithDescription("Show the OneDrive connection and check silent sign-in and app folder access.")
                        .WithExample(["sync", "onedrive", "status"]);
                    onedrive.AddCommand<OneDriveDiagnoseCommand>("diagnose")
                        .WithDescription("Probe upload-session compatibility in an isolated diagnostics folder of the app " +
                            "folder; never touches synchronized history or checkpoints.")
                        .WithExample(["sync", "onedrive", "diagnose"])
                        .WithExample(["sync", "onedrive", "diagnose", "--keep"]);
                });
            });
            config.AddCommand<StatusCommand>("status")
                .WithDescription("Show read-only history counts across all game contexts.")
                .WithExample(["status"])
                .WithExample(["status", "--database", "history.duckdb"]);
            config.AddCommand<EraseCommand>("erase")
                .WithDescription("Permanently delete the history database so SavedVariables can be reimported.")
                .WithExample(["erase"])
                .WithExample(["erase", "--yes"])
                .WithExample(["erase", "--database", "history.duckdb", "--yes"]);
            config.AddCommand<ServeCommand>("serve")
                .WithDescription("Run the Companion host and local HTTP API until stopped (no automatic imports yet).")
                .WithExample(["serve"])
                .WithExample(["serve", "--database", "history.duckdb"])
                .WithExample(["serve", "--port", "48721"]);
            config.SetExceptionHandler((exception, _) =>
            {
                console.MarkupLine($"[red]Error:[/] {Markup.Escape(exception.Message)}");
                if (exception is DbException)
                    console.WriteLine("If the database is locked, close other Companion/DuckDB processes using it and retry. " +
                        "Do not delete the database or its WAL file.");
                return exception is CommandRuntimeException ? ExitCodes.Usage : ExitCodes.Failed;
            });
        });
        return app;
    }
}
