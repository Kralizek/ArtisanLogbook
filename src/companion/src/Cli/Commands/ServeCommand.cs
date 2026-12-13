using System.ComponentModel;

using ArtisanLogbook.Cli.Logging;
using ArtisanLogbook.Runtime;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Spectre.Console;
using Spectre.Console.Cli;

namespace ArtisanLogbook.Cli.Commands;

public sealed class ServeSettings : DatabaseSettings
{
    [CommandOption("--monitoring <BOOL>")]
    [Description("Override the SavedVariables monitoring preference for this invocation (default true).")]
    public bool? Monitoring { get; init; }

    [CommandOption("--reconciliation-interval <SECONDS>")]
    [Description("Override the periodic reconciliation interval (1-86400 seconds; default 3600).")]
    public int? ReconciliationIntervalSeconds { get; init; }

    [CommandOption("--port <PORT>")]
    [Description("Preferred loopback API port (1-65535; default 48721); an OS-assigned port is used if it is taken.")]
    public int? Port { get; init; }

    [CommandOption("--sync <BOOL>")]
    [Description("Override automatic synchronization for this invocation only; nothing is saved. Without it, the saved " +
        "preference applies, else a OneDrive connection turns it on, else it is off. Enabling needs a destination: " +
        "'sync onedrive login' or 'sync directory enable <PATH>'.")]
    public bool? Synchronization { get; init; }

    [CommandOption("--sync-interval <SECONDS>")]
    [Description("Override the automatic synchronization interval for this invocation (60-86400 seconds; default 300).")]
    public int? SynchronizationIntervalSeconds { get; init; }

    [CommandOption("--require-port")]
    [Description("Fail instead of choosing another port when the preferred port is occupied (for local orchestration).")]
    public bool RequirePort { get; init; }

    [CommandOption("--verbose")]
    [Description("Show diagnostic log details and enable Debug by default (standard logging filters still apply).")]
    public bool Verbose { get; init; }

    public override ValidationResult Validate()
    {
        if (ReconciliationIntervalSeconds is < 1 or > 86400)
            return ValidationResult.Error("--reconciliation-interval must be between 1 and 86400.");
        if (Port is < 1 or > 65535)
            return ValidationResult.Error("--port must be between 1 and 65535.");
        if (SynchronizationIntervalSeconds is < SynchronizationSettings.MinimumIntervalSeconds or > SynchronizationSettings.MaximumIntervalSeconds)
            return ValidationResult.Error($"--sync-interval must be between {SynchronizationSettings.MinimumIntervalSeconds} " +
                $"and {SynchronizationSettings.MaximumIntervalSeconds}.");
        return base.Validate();
    }
}

public sealed class ServeCommand(
    ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console, OneDriveEnvironment oneDrive)
    : AsyncCommand<ServeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ServeSettings settings)
    {
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(
            paths, settingsStore, settings.Database, settings.Monitoring, settings.ReconciliationIntervalSeconds, settings.Port,
            settings.Synchronization, settings.SynchronizationIntervalSeconds);
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(ServeCommand).Assembly.GetName().Name
        });
        builder.ConfigureCompanionHost(configuration, settings.RequirePort);
        builder.Configuration.AddEnvironmentVariables();
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (settings.Verbose) builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddSpectreConsole(console, options =>
        {
            if (settings.Verbose)
            {
                options.Verbose = true;
                options.IncludeScopes = true;
            }
        });
        builder.Services.AddSingleton(oneDrive);
        builder.Services.AddArtisanLogbookCompanion(paths, configuration);
        await using WebApplication app = builder.Build();
        console.WriteLine("ARTISAN LOGBOOK  /  COMPANION");
        await app.RunCompanionAsync();
        return ExitCodes.Success;
    }
}
