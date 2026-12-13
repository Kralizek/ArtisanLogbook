using System.ComponentModel;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Synchronization;

using Spectre.Console;
using Spectre.Console.Cli;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Cli.Commands;

/// <summary>Options shared by every provider's 'run' action; provider-specific options live on the provider's settings.</summary>
public abstract class SyncRunSettings : DatabaseSettings
{
    public const int MaximumTargetBatchMebibytes = 1024;

    [CommandOption("--target-batch-mib <MIB>")]
    [Description("Target archive size per published batch in MiB (default 8). A single larger record is still published.")]
    public int? TargetBatchMebibytes { get; init; }

    [CommandOption("--reinitialize")]
    [Description("Create a new namespace marker in a previously used location whose marker is missing.")]
    public bool Reinitialize { get; init; }

    public override ValidationResult Validate() =>
        TargetBatchMebibytes is < 1 or > MaximumTargetBatchMebibytes
            ? ValidationResult.Error($"--target-batch-mib must be between 1 and {MaximumTargetBatchMebibytes}.")
            : base.Validate();
}

public sealed class OneDriveRunSettings : SyncRunSettings
{
    [CommandOption("--diagnostics")]
    [Description("Also print sanitized Microsoft Graph request diagnostics for this synchronization (no tokens, upload " +
        "URLs or content). To probe the service without synchronizing, use 'sync onedrive diagnose'.")]
    public bool Diagnostics { get; init; }
}

public sealed class DirectoryRunSettings : SyncRunSettings
{
    [CommandArgument(0, "<PATH>")]
    [Description("Trusted shared synchronization directory (relative to the working directory). It must already exist.")]
    public string Path { get; init; } = "";

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Path) ? ValidationResult.Error("The shared synchronization directory PATH must not be empty.") : base.Validate();
}

public sealed class DirectoryStatusSettings : CommandSettings
{
    [CommandArgument(0, "<PATH>")]
    [Description("Shared synchronization directory whose local state to show (relative to the working directory).")]
    public string Path { get; init; } = "";

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Path) ? ValidationResult.Error("The shared synchronization directory PATH must not be empty.") : base.Validate();
}

public sealed class OneDriveSyncCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment oneDrive)
    : AsyncCommand<OneDriveRunSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveRunSettings settings)
    {
        string database = SyncRun.Database(paths, settings);
        OneDriveDiagnosticsTrace? trace = settings.Diagnostics ? new() : null;
        OneDriveAccessMode mode = OneDriveAccessMode.AppFolder;
        return await SyncRun.RunAsync(console, async token =>
        {
            using Store store = new(database);
            // The connection is read and authenticated under the lock that sign-in and sign-out hold, and the cycle
            // runs under the same acquisition, so it never uses a connection that is being replaced.
            using SynchronizationStateLock held = SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
            OneDriveConnection connection = oneDrive.Connections(paths).Load()
                ?? throw new IOException("This installation is not connected to OneDrive. Run 'sync onedrive login' first.");
            mode = connection.AccessMode;
            // Silent acquisition only: synchronization never starts an interactive sign-in.
            OneDriveAuthentication authentication = await oneDrive
                .AuthenticateAsync(paths, connection.ClientId, token).ConfigureAwait(false);
            using HttpClient http = oneDrive.HttpClient();
            OneDriveStorage storage = oneDrive.Storage(http, authentication.ForAccount(connection.AccountId, connection.AccessMode),
                paths, connection, trace is null ? null : trace.Add);
            return await new SynchronizationService(store, storage, connection.LocationIdentity, paths.SynchronizationDirectory,
                SyncRun.Options(settings)).SynchronizeAsync(held, token).ConfigureAwait(false);
        }, () => trace?.Print(console, mode)).ConfigureAwait(false);
    }
}

public sealed class DirectorySyncCommand(ApplicationPaths paths, IAnsiConsole console) : AsyncCommand<DirectoryRunSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DirectoryRunSettings settings)
    {
        string database = SyncRun.Database(paths, settings);
        string state = paths.SynchronizationDirectory;
        string directory = SynchronizationLocations.ValidateDirectory(paths, database, paths.ResolveSource(settings.Path));
        return await SyncRun.RunAsync(console, async token =>
        {
            using Store store = new(database);
            return await new SynchronizationService(store, new LocalDirectoryStorage(directory), directory, state,
                SyncRun.Options(settings)).SynchronizeAsync(token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}

/// <summary>Provider-independent parts of one synchronization cycle: database guards, outcome reporting and exit codes.</summary>
internal static class SyncRun
{
    public static string Database(ApplicationPaths paths, SyncRunSettings settings) =>
        SynchronizationLocations.ValidateDatabase(paths, paths.ResolveDatabase(settings.Database));

    public static SynchronizationOptions Options(SyncRunSettings settings) => new()
    {
        TargetBatchBytes = (settings.TargetBatchMebibytes ?? 8) * 1024L * 1024L,
        ReinitializeStorage = settings.Reinitialize
    };

    /// <param name="finished">Runs after the attempt and before the summary, whether or not it succeeded.</param>
    public static async Task<int> RunAsync(IAnsiConsole console, Func<CancellationToken, Task<SyncSummary>> synchronize,
        Action? finished = null)
    {
        using HistoryTransferCancellation cancellation = new();
        SyncSummary summary;
        try
        {
            summary = await synchronize(cancellation.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            console.WriteLine($"Synchronization rejected: {exception.Message}");
            console.WriteLine("The remote location is not a supported synchronization location. No history was changed.");
            return ExitCodes.Rejected;
        }
        finally
        {
            finished?.Invoke();
        }

        Print(console, summary);
        return summary.Outcome switch
        {
            SyncOutcome.Completed => ExitCodes.Success,
            SyncOutcome.CompletedWithIssues => ExitCodes.Rejected,
            _ => ExitCodes.Failed
        };
    }

    private static void Print(IAnsiConsole console, SyncSummary summary)
    {
        console.WriteLine(summary.Outcome switch
        {
            SyncOutcome.Completed => "Synchronization completed.",
            SyncOutcome.CompletedWithIssues => "Synchronization completed with issues; affected streams were not advanced.",
            _ => $"Synchronization incomplete: {summary.Error} Progress so far is saved; retry later."
        });
        if (summary.NamespaceId != Guid.Empty)
        {
            console.WriteLine($"Namespace: {summary.NamespaceId}; device: {summary.DeviceId}; database: {summary.DatabaseId}; stream: {summary.StreamId}.");
        }
        console.WriteLine($"Published: {summary.PublishedBatches} batches, {summary.PublishedChanges} changes" +
            (summary.OversizedBatches > 0 ? $" ({summary.OversizedBatches} above the target size)." : "."));
        console.WriteLine($"Imported: {summary.ImportedBatches} batches, {summary.ImportedCanonicalChanges} canonical changes; " +
            $"crafts inserted {summary.InsertedCrafts}, enriched {summary.EnrichedCrafts}, already present {summary.AlreadyPresentCrafts}; " +
            $"dimensions inserted {summary.InsertedDimensions}, enriched {summary.EnrichedDimensions}.");
        console.WriteLine($"Not imported: {summary.ConflictBatches} conflicting, {summary.RejectedBatches} rejected, " +
            $"{summary.Gaps} gaps, {summary.IncompleteRemoteBatches} incomplete.");
        console.WriteLine($"Pending: {summary.PendingPublications} prepared batches, {summary.UnpublishedChanges} unpublished changes " +
            $"(published through revision {summary.PublishedRevision} of {summary.LocalRevision}).");
        foreach (SyncCursorSummary cursor in summary.Cursors)
            console.WriteLine($"Consumed stream {cursor.RemoteStream} (device {cursor.RemoteDevice}) through batch " +
                $"{cursor.LastSequence}, revision {cursor.LastThroughRevision}.");
        foreach (SyncIssue issue in summary.Issues)
            console.WriteLine($"Issue ({issue.Kind}, attempt {issue.Attempts}) stream {issue.RemoteStream}: {issue.Message}");
        foreach (string warning in summary.Warnings)
            console.WriteLine($"Warning: {warning}");
    }

    public static void PrintStatus(IAnsiConsole console, SyncStatus status)
    {
        console.WriteLine($"Device: {status.DeviceId}.");
        foreach (SyncStorageBinding location in status.Locations)
            console.WriteLine($"Location {location.Location}: namespace {location.Namespace}.");
        foreach (SyncPublicationStatus stream in status.Publications)
            console.WriteLine($"{(stream.Active ? "Publishing" : "Retired")} stream {stream.Stream} (namespace {stream.Namespace}, " +
                $"database {stream.Database}): {stream.PublishedBatches} batches through revision {stream.PublishedRevision}" +
                (stream.HasPendingPublication ? "; one prepared batch pending" : "") +
                (stream.LastError is null ? "." : $"; last error: {stream.LastError}"));
        foreach (SyncConsumptionStatus cursor in status.Consumption)
            console.WriteLine($"Consumed stream {cursor.RemoteStream} (device {cursor.RemoteDevice}) into database {cursor.Database} " +
                $"through batch {cursor.LastSequence}, revision {cursor.LastThroughRevision}.");
        foreach (SyncIssueStatus issue in status.Issues)
            console.WriteLine($"Issue ({issue.Issue.Kind}, attempt {issue.Issue.Attempts}) database {issue.Database}, " +
                $"stream {issue.Issue.RemoteStream}: {issue.Issue.Message}");
    }

    /// <summary>Prints what the next 'serve' (without --sync) does, from saved preferences and the OneDrive connection.</summary>
    public static void PrintAutomatic(IAnsiConsole console, ApplicationPaths paths, CompanionSettingsStore store)
    {
        SettingsLoadResult loaded = store.Load();
        if (!loaded.CanSave)
        {
            console.WriteLine($"Automatic synchronization: unknown. {loaded.Diagnostic}");
            return;
        }
        bool connected = CompanionRuntimeConfiguration.HasOneDriveConnection(paths);
        EffectiveSynchronizationSettings automatic = EffectiveSynchronizationSettings.Resolve(loaded.Settings?.Synchronization, connected);
        string destination = automatic.Provider switch
        {
            SynchronizationProvider.OneDrive => "OneDrive",
            SynchronizationProvider.Directory => $"directory {automatic.Directory}",
            _ => "no destination"
        };
        string source = automatic.Source switch
        {
            SynchronizationPreferenceSource.Saved => "saved preference",
            SynchronizationPreferenceSource.OneDriveConnection => "OneDrive is connected and no preference was saved",
            _ => "default"
        };
        if (automatic.Enabled)
            console.WriteLine($"Automatic synchronization: on ({destination}, every {automatic.IntervalSeconds} seconds, target " +
                $"batch {automatic.TargetBatchMebibytes} MiB; {source}). 'serve' applies preference changes when it starts.");
        else if (automatic.Provider is null || automatic.Source == SynchronizationPreferenceSource.Default)
            console.WriteLine("Automatic synchronization: off. Run 'sync onedrive login' to connect OneDrive, or " +
                "'sync directory enable <PATH>' for a shared directory.");
        else
            console.WriteLine($"Automatic synchronization: off ({source}; destination: {destination}). Turn it on with " +
                (automatic.Provider == SynchronizationProvider.Directory ? "'sync directory enable <PATH>'." : "'sync onedrive enable'."));
        if (automatic.Enabled && automatic.Provider == SynchronizationProvider.OneDrive && !connected)
            console.WriteLine("OneDrive is not connected: serve reports that configuration is required. Run 'sync onedrive login'.");
    }
}

public sealed class SyncStatusCommand(ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console)
    : Command<EmptyCommandSettings>
{
    public override int Execute(CommandContext context, EmptyCommandSettings settings)
    {
        SyncRun.PrintAutomatic(console, paths, settingsStore);
        SyncStatus status = SynchronizationService.ReadStatus(paths.SynchronizationDirectory);
        if (status.DeviceId is null)
            console.WriteLine("This installation has not synchronized yet.");
        else
            SyncRun.PrintStatus(console, status);
        return ExitCodes.Success;
    }
}

/// <summary>Shows the local state recorded for one shared directory; the directory itself is not read.</summary>
public sealed class DirectoryStatusCommand(ApplicationPaths paths, IAnsiConsole console) : Command<DirectoryStatusSettings>
{
    public override int Execute(CommandContext context, DirectoryStatusSettings settings)
    {
        string directory = paths.ResolveSource(settings.Path);
        SyncStatus status = SynchronizationService.ReadStatus(paths.SynchronizationDirectory);
        SyncStorageBinding[] bindings = [.. status.Locations
            .Where(location => InstallationDiscovery.PathComparer.Equals(location.Location, directory))];
        if (status.DeviceId is null || bindings.Length == 0)
        {
            console.WriteLine($"This installation has not synchronized with {directory} yet.");
            return ExitCodes.Success;
        }
        HashSet<Guid> namespaces = [.. bindings.Select(binding => binding.Namespace)];
        SyncRun.PrintStatus(console, new SyncStatus(status.DeviceId, bindings,
            [.. status.Publications.Where(stream => namespaces.Contains(stream.Namespace))],
            [.. status.Consumption.Where(cursor => namespaces.Contains(cursor.Namespace))],
            [.. status.Issues.Where(issue => namespaces.Contains(issue.Namespace))]));
        return ExitCodes.Success;
    }
}

/// <summary>Automatic-synchronization preferences shared by every provider's 'enable' action.</summary>
public abstract class SyncEnableSettings : CommandSettings
{
    [CommandOption("--interval <SECONDS>")]
    [Description("Seconds between automatic cycles in 'serve' (60-86400; default 300, or the previously configured value).")]
    public int? IntervalSeconds { get; init; }

    [CommandOption("--target-batch-mib <MIB>")]
    [Description("Target archive size per published batch in MiB (1-1024; default 8, or the previously configured value).")]
    public int? TargetBatchMebibytes { get; init; }

    public override ValidationResult Validate()
    {
        if (IntervalSeconds is < SynchronizationSettings.MinimumIntervalSeconds or > SynchronizationSettings.MaximumIntervalSeconds)
            return ValidationResult.Error($"--interval must be between {SynchronizationSettings.MinimumIntervalSeconds} and " +
                $"{SynchronizationSettings.MaximumIntervalSeconds}.");
        if (TargetBatchMebibytes is < 1 or > SynchronizationSettings.MaximumTargetBatchMebibytes)
            return ValidationResult.Error($"--target-batch-mib must be between 1 and {SynchronizationSettings.MaximumTargetBatchMebibytes}.");
        return base.Validate();
    }
}

public sealed class OneDriveEnableSettings : SyncEnableSettings;

public sealed class DirectoryEnableSettings : SyncEnableSettings
{
    [CommandArgument(0, "<PATH>")]
    [Description("Existing trusted shared synchronization directory (relative to the working directory).")]
    public string Path { get; init; } = "";

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Path) ? ValidationResult.Error("The shared synchronization directory PATH must not be empty.") : base.Validate();
}

/// <summary>Saves automatic-synchronization preferences with the settings store's revision check.</summary>
internal static class AutomaticSync
{
    public static int Enable(IAnsiConsole console, CompanionSettingsStore store, SyncEnableSettings options,
        SynchronizationProvider provider, string? directory, string destination)
    {
        SettingsLoadResult loaded = store.Load();
        if (!loaded.CanSave)
            throw new CompanionSettingsException(loaded.Diagnostic!);
        CompanionSettings current = loaded.Settings ?? CompanionSettings.ForRoots();
        SynchronizationSettings previous = current.Synchronization ?? new();
        SynchronizationSettings next = previous with
        {
            Enabled = true,
            Provider = provider,
            Directory = directory,
            IntervalSeconds = options.IntervalSeconds ?? previous.IntervalSeconds,
            TargetBatchMebibytes = options.TargetBatchMebibytes ?? previous.TargetBatchMebibytes
        };
        store.Save(current with { Synchronization = next }, expected: loaded);
        console.WriteLine($"Automatic synchronization enabled: {destination}, every {next.IntervalSeconds} seconds, target batch " +
            $"{next.TargetBatchMebibytes} MiB.");
        console.WriteLine("Restart a running 'artisanlogbook serve' to apply it. Manual 'sync ... run' needs serve to be stopped.");
        return ExitCodes.Success;
    }
}

public sealed class OneDriveEnableCommand(
    ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console, OneDriveEnvironment oneDrive)
    : Command<OneDriveEnableSettings>
{
    public override int Execute(CommandContext context, OneDriveEnableSettings settings)
    {
        int result = AutomaticSync.Enable(console, settingsStore, settings, SynchronizationProvider.OneDrive, null, "OneDrive");
        if (oneDrive.Connections(paths).Load() is null)
            console.WriteLine("This installation is not connected to OneDrive yet. Run 'sync onedrive login'; until then " +
                "serve reports that configuration is required.");
        return result;
    }
}

public sealed class DirectoryEnableCommand(ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console)
    : Command<DirectoryEnableSettings>
{
    public override int Execute(CommandContext context, DirectoryEnableSettings settings)
    {
        string directory = System.IO.Path.TrimEndingDirectorySeparator(paths.ResolveSource(settings.Path));
        if (!Directory.Exists(directory))
            throw new IOException($"The shared synchronization directory {directory} does not exist. Create it first.");
        SynchronizationLocations.ValidateDirectory(paths, SynchronizationLocations.ValidateDatabase(paths, paths.ResolveDatabase(null)),
            directory);
        return AutomaticSync.Enable(console, settingsStore, settings, SynchronizationProvider.Directory, directory,
            $"directory {directory}");
    }
}

/// <summary>
/// Saves an explicit "disabled" choice, which a OneDrive connection or a later sign-in never overrides. Nothing is
/// disconnected: credentials, checkpoints, prepared publications and remote history are kept.
/// </summary>
public sealed class SyncDisableCommand(ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console)
    : Command<EmptyCommandSettings>
{
    public override int Execute(CommandContext context, EmptyCommandSettings settings)
    {
        SettingsLoadResult loaded = settingsStore.Load();
        if (!loaded.CanSave)
            throw new CompanionSettingsException(loaded.Diagnostic!);
        SynchronizationSettings? saved = loaded.Settings?.Synchronization;
        if (saved?.Enabled == false)
        {
            console.WriteLine("Automatic synchronization is already disabled.");
            return ExitCodes.Success;
        }
        bool wasEnabled = EffectiveSynchronizationSettings
            .Resolve(saved, CompanionRuntimeConfiguration.HasOneDriveConnection(paths)).Enabled;
        CompanionSettings current = loaded.Settings ?? CompanionSettings.ForRoots();
        settingsStore.Save(current with { Synchronization = (saved ?? new()) with { Enabled = false } }, expected: loaded);
        console.WriteLine((wasEnabled ? "Automatic synchronization disabled." : "Automatic synchronization stays disabled, " +
            "now as a saved choice that signing in to OneDrive does not change.") + " Restart a running 'artisanlogbook serve' " +
            "to apply it; credentials, checkpoints and remote history were kept. Re-enable it with 'sync onedrive enable' " +
            "or 'sync directory enable <PATH>'.");
        return ExitCodes.Success;
    }
}
