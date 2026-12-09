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
            OneDriveConnection connection = oneDrive.Connections(paths).Load()
                ?? throw new IOException("This installation is not connected to OneDrive. Run 'sync onedrive login' first.");
            mode = connection.AccessMode;
            // Silent acquisition only: synchronization never starts an interactive sign-in.
            OneDriveAuthentication authentication = await oneDrive
                .AuthenticateAsync(paths, connection.ClientId, token).ConfigureAwait(false);
            using HttpClient http = oneDrive.HttpClient();
            OneDriveStorage storage = oneDrive.Storage(http, authentication.ForAccount(connection.AccountId, connection.AccessMode),
                paths, connection, trace is null ? null : trace.Add);
            using Store store = new(database);
            return await new SynchronizationService(store, storage, connection.LocationIdentity, paths.SynchronizationDirectory,
                SyncRun.Options(settings)).SynchronizeAsync(token).ConfigureAwait(false);
        }, () => trace?.Print(console, mode)).ConfigureAwait(false);
    }
}

public sealed class DirectorySyncCommand(ApplicationPaths paths, IAnsiConsole console) : AsyncCommand<DirectoryRunSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DirectoryRunSettings settings)
    {
        string database = SyncRun.Database(paths, settings);
        string state = paths.SynchronizationDirectory;
        StringComparer comparer = InstallationDiscovery.PathComparer;
        string directory = paths.ResolveSource(settings.Path);
        if (SyncRun.IsWithin(database, directory, comparer))
            throw new IOException("Select a dedicated history database outside the synchronization directory and application state.");
        if (SyncRun.IsWithin(directory, state, comparer) || SyncRun.IsWithin(state, directory, comparer)
            || SyncRun.IsWithin(directory, paths.OneDriveDirectory, comparer))
            throw new IOException("The shared synchronization directory must be separate from local synchronization state.");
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
    public static string Database(ApplicationPaths paths, SyncRunSettings settings)
    {
        string database = paths.ResolveDatabase(settings.Database);
        StringComparer comparer = InstallationDiscovery.PathComparer;
        if (IsWithin(database, paths.SynchronizationDirectory, comparer) || IsWithin(database, paths.OneDriveDirectory, comparer)
            || comparer.Equals(paths.SettingsFile, database) || comparer.Equals(paths.ApplicationStateDatabase, database))
            throw new IOException("Select a dedicated history database outside the synchronization directory and application state.");
        return database;
    }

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

    public static bool IsWithin(string path, string directory, StringComparer comparer)
    {
        string relative = System.IO.Path.GetRelativePath(directory, path);
        return comparer.Equals(relative, ".")
            || (!relative.StartsWith("..", StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(relative)
                && comparer.Equals(System.IO.Path.Combine(directory, relative), path));
    }
}

public sealed class SyncStatusCommand(ApplicationPaths paths, IAnsiConsole console) : Command<EmptyCommandSettings>
{
    public override int Execute(CommandContext context, EmptyCommandSettings settings)
    {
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
