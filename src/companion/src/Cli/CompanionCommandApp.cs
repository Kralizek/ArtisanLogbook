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
    public static ICommandApp Create(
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
            // Spectre.Console.Cli 0.49 cannot bind options or arguments for a nested branch's default command, so each
            // provider exposes an explicit 'run' action instead of synchronizing when invoked bare.
            config.AddBranch("sync", sync =>
            {
                sync.SetDescription("Synchronize history with other installations through a storage provider. Each " +
                    "provider's 'run' action performs one manual cycle: import other installations' batches, then publish " +
                    "local changes. Connecting OneDrive with 'sync onedrive login' makes 'serve' synchronize " +
                    "automatically unless 'sync disable' was saved; 'enable' actions choose or re-enable a destination.");
                sync.AddExample("sync", "onedrive", "login");
                sync.AddExample("sync", "onedrive", "run");
                sync.AddExample("sync", "disable");
                sync.AddExample("sync", "onedrive", "enable");
                sync.AddExample("sync", "directory", "run", "shared");
                sync.AddExample("sync", "status");
                sync.AddCommand<SyncStatusCommand>("status")
                    .WithDescription("Show automatic synchronization preferences and local synchronization identity, " +
                        "checkpoints and issues for all providers, without contacting remote storage.")
                    .WithExample(["sync", "status"]);
                sync.AddCommand<SyncDisableCommand>("disable")
                    .WithDescription("Save a choice to stop automatic synchronization in 'serve' (takes effect when serve " +
                        "restarts); signing in again does not undo it. Credentials, checkpoints and the destination are kept.")
                    .WithExample(["sync", "disable"]);
                sync.AddBranch("onedrive", onedrive =>
                {
                    onedrive.SetDescription("Synchronize through the app folder of a personal OneDrive (Microsoft Graph). " +
                        "Sign in once with 'login'; 'serve' then synchronizes automatically, and 'run' synchronizes once.");
                    onedrive.AddExample("sync", "onedrive", "login");
                    onedrive.AddExample("sync", "onedrive", "run");
                    onedrive.AddExample("sync", "onedrive", "run", "--diagnostics");
                    onedrive.AddExample("sync", "onedrive", "status");
                    onedrive.AddExample("sync", "onedrive", "diagnose");
                    onedrive.AddExample("sync", "onedrive", "enable");
                    onedrive.AddCommand<OneDriveSyncCommand>("run")
                        .WithDescription("Run one synchronization cycle through the connected OneDrive. --diagnostics adds " +
                            "sanitized request diagnostics to this cycle; use 'diagnose' to probe without synchronizing.")
                        .WithExample(["sync", "onedrive", "run"])
                        .WithExample(["sync", "onedrive", "run", "--diagnostics"])
                        .WithExample(["sync", "onedrive", "run", "--database", "history.duckdb", "--target-batch-mib", "16"]);
                    onedrive.AddCommand<OneDriveLoginCommand>("login")
                        .WithDescription("Sign in with a personal Microsoft account (device code, or --browser) and bind its " +
                            "app folder; 'serve' then synchronizes automatically unless another destination or 'sync disable' " +
                            "was saved. Signing in again refreshes credentials and keeps those choices. Uses the official " +
                            "Artisan Logbook application unless --client-id overrides it.")
                        .WithExample(["sync", "onedrive", "login"])
                        .WithExample(["sync", "onedrive", "login", "--browser"])
                        .WithExample(["sync", "onedrive", "login", "--full-drive"]);
                    onedrive.AddCommand<OneDriveStatusCommand>("status")
                        .WithDescription("Show the OneDrive connection and authorization mode, and check silent sign-in " +
                            "and app folder access.")
                        .WithExample(["sync", "onedrive", "status"]);
                    onedrive.AddCommand<OneDriveDiagnoseCommand>("diagnose")
                        .WithDescription("Actively probe upload-session compatibility in an isolated diagnostics folder of " +
                            "the app folder. Does not synchronize and never touches synchronized history or checkpoints " +
                            "(unlike 'run --diagnostics', which reports on a real synchronization).")
                        .WithExample(["sync", "onedrive", "diagnose"])
                        .WithExample(["sync", "onedrive", "diagnose", "--keep"]);
                    onedrive.AddCommand<OneDriveEnableCommand>("enable")
                        .WithDescription("Optional: choose OneDrive for automatic synchronization in 'serve' (silently, " +
                            "without interactive sign-in), re-enable it after 'sync disable', or set its interval and batch " +
                            "size. Takes effect when serve restarts.")
                        .WithExample(["sync", "onedrive", "enable"])
                        .WithExample(["sync", "onedrive", "enable", "--interval", "600"]);
                    onedrive.AddCommand<OneDriveLogoutCommand>("logout")
                        .WithDescription("Remove cached credentials and the connection and stop automatic OneDrive " +
                            "synchronization; history, checkpoints and remote batches are kept.")
                        .WithExample(["sync", "onedrive", "logout"]);
                });
                sync.AddBranch("directory", directory =>
                {
                    directory.SetDescription("Synchronize through a trusted shared directory, such as a folder replicated " +
                        "by a file-sync client or a network share. Every action takes the directory PATH.");
                    directory.AddCommand<DirectorySyncCommand>("run")
                        .WithDescription("Run one synchronization cycle through the existing shared directory PATH.")
                        .WithExample(["sync", "directory", "run", "shared"])
                        .WithExample(["sync", "directory", "run", "shared", "--database", "history.duckdb", "--target-batch-mib", "16"]);
                    directory.AddCommand<DirectoryStatusCommand>("status")
                        .WithDescription("Show local synchronization state recorded for the shared directory PATH, without " +
                            "reading the directory.")
                        .WithExample(["sync", "directory", "status", "shared"]);
                    directory.AddCommand<DirectoryEnableCommand>("enable")
                        .WithDescription("Make 'serve' synchronize automatically through the existing shared directory PATH " +
                            "(takes effect when serve restarts).")
                        .WithExample(["sync", "directory", "enable", "shared"])
                        .WithExample(["sync", "directory", "enable", "shared", "--interval", "600"]);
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
                .WithDescription("Run the Companion host until stopped: monitor and import SavedVariables, serve the " +
                    "local HTTP API and web interface, and synchronize automatically when enabled.")
                .WithExample(["serve"])
                .WithExample(["serve", "--sync", "false"])
                .WithExample(["serve", "--database", "history.duckdb"])
                .WithExample(["serve", "--port", "48721"]);
            config.SetExceptionHandler((exception, _) =>
            {
                console.MarkupLine($"[red]Error:[/] {Markup.Escape(exception.Message)}");
                if (exception is DbException)
                    console.WriteLine("If the database is locked, stop 'artisanlogbook serve' or close other Companion/DuckDB " +
                        "processes using it and retry. " +
                        "Do not delete the database or its WAL file.");
                if (exception is not CommandRuntimeException)
                    return ExitCodes.Failed;
                console.WriteLine("Add --help to a command for its usage, for example 'artisanlogbook sync --help'.");
                return ExitCodes.Usage;
            });
        });
        return new LegacySyntaxCommandApp(app, console);
    }

    /// <summary>
    /// Rewrites the deprecated 'sync --directory &lt;PATH&gt;' form to 'sync directory run &lt;PATH&gt;'. Spectre would only
    /// bind those options from the 'sync' branch settings, which every provider command would then inherit.
    /// </summary>
    internal static IReadOnlyList<string> TranslateLegacySyntax(IReadOnlyList<string> args, out bool deprecated)
    {
        deprecated = false;
        if (args.Count < 2 || args[0] != "sync" || !args[1].StartsWith('-'))
            return args;
        for (int index = 1; index < args.Count; index++)
        {
            string token = args[index];
            string? path;
            int consumed;
            if (token == "--directory")
            {
                path = index + 1 < args.Count && !args[index + 1].StartsWith('-') ? args[index + 1] : null;
                consumed = path is null ? 1 : 2;
            }
            else if (token.StartsWith("--directory=", StringComparison.Ordinal) || token.StartsWith("--directory:", StringComparison.Ordinal))
            {
                path = token["--directory=".Length..];
                consumed = 1;
            }
            else
                continue;

            deprecated = true;
            // An explicit argument position keeps directories named like commands ('status', 'onedrive') unambiguous.
            return [.. (string[])["sync", "directory", "run"], .. path is null ? [] : new[] { path },
                .. args.Skip(1).Take(index - 1), .. args.Skip(index + consumed)];
        }
        return args;
    }

    private sealed class LegacySyntaxCommandApp(CommandApp app, IAnsiConsole console) : ICommandApp
    {
        public void Configure(Action<IConfigurator> configuration) => app.Configure(configuration);

        public int Run(IEnumerable<string> args) => app.Run(Translate(args));

        public Task<int> RunAsync(IEnumerable<string> args) => app.RunAsync(Translate(args));

        private IReadOnlyList<string> Translate(IEnumerable<string> args)
        {
            IReadOnlyList<string> translated = TranslateLegacySyntax([.. args], out bool deprecated);
            if (deprecated)
                console.WriteLine("Warning: 'sync --directory <PATH>' is deprecated. Use 'sync directory run <PATH>' instead.");
            return translated;
        }
    }
}
