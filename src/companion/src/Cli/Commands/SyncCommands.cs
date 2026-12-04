using System.ComponentModel;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Synchronization;

using Spectre.Console;
using Spectre.Console.Cli;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Cli.Commands;

/// <summary>Spectre binds a branch's options before selecting its default command, so sync options live here.</summary>
public class SyncBranchSettings : DatabaseSettings
{
    public const int MaximumTargetBatchMebibytes = 1024;

    [CommandOption("--directory <PATH>")]
    [Description("Trusted shared synchronization directory (relative to the working directory). It must already exist.")]
    public string? Directory { get; init; }

    [CommandOption("--target-batch-mib <MIB>")]
    [Description("Target archive size per published batch in MiB (default 8). A single larger record is still published.")]
    public int? TargetBatchMebibytes { get; init; }

    [CommandOption("--reinitialize")]
    [Description("Create a new namespace marker in a previously used directory whose marker is missing.")]
    public bool Reinitialize { get; init; }

}

public sealed class SyncSettings : SyncBranchSettings
{
    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(Directory))
            return ValidationResult.Error("Specify the shared synchronization directory with --directory <PATH>.");
        if (TargetBatchMebibytes is < 1 or > MaximumTargetBatchMebibytes)
            return ValidationResult.Error($"--target-batch-mib must be between 1 and {MaximumTargetBatchMebibytes}.");
        return base.Validate();
    }
}

public sealed class SyncCommand(ApplicationPaths paths, IAnsiConsole console) : AsyncCommand<SyncSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SyncSettings settings)
    {
        string directory = paths.ResolveSource(settings.Directory!);
        string database = paths.ResolveDatabase(settings.Database);
        string state = paths.SynchronizationDirectory;
        StringComparer comparer = InstallationDiscovery.PathComparer;
        if (IsWithin(database, directory, comparer) || IsWithin(database, state, comparer)
            || comparer.Equals(paths.SettingsFile, database) || comparer.Equals(paths.ApplicationStateDatabase, database))
            throw new IOException("Select a dedicated history database outside the synchronization directory and application state.");
        if (IsWithin(directory, state, comparer) || IsWithin(state, directory, comparer))
            throw new IOException("The shared synchronization directory must be separate from local synchronization state.");

        using HistoryTransferCancellation cancellation = new();
        using Store store = new(database);
        SynchronizationService service = new(store, new LocalDirectoryStorage(directory), directory, state,
            new SynchronizationOptions
            {
                TargetBatchBytes = (settings.TargetBatchMebibytes ?? 8) * 1024L * 1024L,
                ReinitializeStorage = settings.Reinitialize
            });
        SyncSummary summary;
        try
        {
            summary = await service.SynchronizeAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            console.WriteLine($"Synchronization rejected: {exception.Message}");
            console.WriteLine("The shared directory is not a supported synchronization location. No history was changed.");
            return ExitCodes.Rejected;
        }

        Print(summary);
        return summary.Outcome switch
        {
            SyncOutcome.Completed => ExitCodes.Success,
            SyncOutcome.CompletedWithIssues => ExitCodes.Rejected,
            _ => ExitCodes.Failed
        };
    }

    private void Print(SyncSummary summary)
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

    private static bool IsWithin(string path, string directory, StringComparer comparer)
    {
        string relative = Path.GetRelativePath(directory, path);
        return comparer.Equals(relative, ".")
            || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)
                && comparer.Equals(Path.Combine(directory, relative), path));
    }
}

public sealed class SyncStatusSettings : SyncBranchSettings
{
    public override ValidationResult Validate() =>
        Directory is not null || Database is not null || TargetBatchMebibytes is not null || Reinitialize
            ? ValidationResult.Error("sync status reads local synchronization state only and accepts no options.")
            : ValidationResult.Success();
}

public sealed class SyncStatusCommand(ApplicationPaths paths, IAnsiConsole console) : Command<SyncStatusSettings>
{
    public override int Execute(CommandContext context, SyncStatusSettings settings)
    {
        SyncStatus status = SynchronizationService.ReadStatus(paths.SynchronizationDirectory);
        if (status.DeviceId is null)
        {
            console.WriteLine("This installation has not synchronized yet.");
            return ExitCodes.Success;
        }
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
        return ExitCodes.Success;
    }
}
