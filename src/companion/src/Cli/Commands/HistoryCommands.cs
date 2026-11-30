using System.ComponentModel;

using ArtisanLogbook.History;
using ArtisanLogbook.HistoryExchange;
using ArtisanLogbook.HistoryStore;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.Runtime;

using Spectre.Console;
using Spectre.Console.Cli;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Cli.Commands;

public class HistoryFileSettings : DatabaseSettings
{
    [CommandArgument(0, "<FILE>")]
    [Description("Path to a portable .alhistory archive (relative to the working directory).")]
    public string File { get; init; } = null!;

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(File) ? ValidationResult.Error("Specify a history archive file.") : base.Validate();
}

public sealed class HistoryExportSettings : HistoryFileSettings
{
    public override ValidationResult Validate() =>
        !string.Equals(Path.GetExtension(File), ".alhistory", StringComparison.OrdinalIgnoreCase)
            ? ValidationResult.Error("The export destination must end in .alhistory.")
            : base.Validate();
}

public sealed class HistoryExportCommand(ApplicationPaths paths, IAnsiConsole console) : Command<HistoryExportSettings>
{
    public override int Execute(CommandContext context, HistoryExportSettings settings)
    {
        string destination = paths.ResolveSource(settings.File);
        string database = paths.ResolveDatabase(settings.Database);
        if (string.Equals(destination, database, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The export destination must not be the history database.");

        using HistoryTransferCancellation cancellation = new();
        using Store store = new(database, readOnly: true);
        long count = 0;
        HistoryBundleFile.WriteAtomically(destination, stream =>
            count = store.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(stream, rows, token), cancellation.Token),
            cancellation.Token);
        console.WriteLine($"Exported {count} canonical crafts to {destination}.");
        return ExitCodes.Success;
    }
}

public sealed class HistoryImportCommand(ApplicationPaths paths, IAnsiConsole console) : Command<HistoryFileSettings>
{
    public override int Execute(CommandContext context, HistoryFileSettings settings)
    {
        string source = paths.ResolveSource(settings.File);
        string database = paths.ResolveDatabase(settings.Database);
        StringComparer pathComparer = InstallationDiscovery.PathComparer;
        if (pathComparer.Equals(source, database) ||
            pathComparer.Equals(paths.SettingsFile, database) ||
            pathComparer.Equals(paths.ApplicationStateDatabase, database) ||
            pathComparer.Equals(ApplicationPaths.MonitoringCheckpointFile(paths.ResolveDatabase(null)), database) ||
            Path.GetFileName(database) is string name &&
                (pathComparer.Equals(name, "ArtisanLogbook_Core.lua") || pathComparer.Equals(name, "ArtisanLogbook_Core.lua.bak")))
            throw new IOException("Select a dedicated history database, not the bundle, SavedVariables, or application settings/state.");

        using HistoryTransferCancellation cancellation = new();
        VerifiedHistoryBundle verified;
        try
        {
            using FileStream input = File.OpenRead(source);
            verified = VerifiedHistoryBundle.Stage(input, cancellation.Token);
        }
        catch (InvalidDataException exception)
        {
            return Reject(exception.Message);
        }

        using VerifiedHistoryBundle staged = verified;
        cancellation.Token.ThrowIfCancellationRequested();
        using Store store = new(database);
        StagedHistoryWriteResult result = new CompanionImportService(store).ImportStagedHistory(
            staged.ReadDimensions(cancellation.Token), staged.ReadCrafts(cancellation.Token), cancellation.Token);
        if (!result.IsSuccessful)
        {
            foreach (HistoryValidationError error in result.ValidationErrors)
                console.WriteLine($"{CraftLabel(error.Identity)} {error.Field}: {error.Message}");
            foreach (HistoryConflict conflict in result.CraftConflicts)
                console.WriteLine($"{CraftLabel(conflict.Identity)} {conflict.Field}: {conflict.Description}");
            foreach (DimensionConflict conflict in result.DimensionConflicts)
                console.WriteLine($"{conflict.Dimension} {conflict.Key}: {conflict.Message}");
            return Reject("Review the identified fields and the source histories. For diverged legacy ledgers, keep both copies " +
                "and consider importing into a separate database.");
        }

        console.WriteLine($"History imported into {database}.");
        console.WriteLine($"Inserted crafts: {result.InsertedCrafts}; already present: {result.AlreadyPresentCrafts}; enriched: {result.EnrichedCrafts}.");
        console.WriteLine($"Inserted dimensions: {result.InsertedDimensions}; enriched: {result.EnrichedDimensions}.");
        if (result.AlreadyPresentCrafts > 0 || result.EnrichedCrafts > 0)
            console.WriteLine("Overlaps use existing canonical identities. Legacy copies that independently reused the same identity " +
                "with compatible facts cannot be distinguished reliably (#51).");
        return ExitCodes.Success;
    }

    private int Reject(string message)
    {
        console.WriteLine($"History import rejected: {message}");
        console.WriteLine("No craft or dimension changes were committed.");
        return ExitCodes.Rejected;
    }

    private static string CraftLabel(CraftIdentity? identity) => identity is null ? "History" : $"Craft {identity.ShortId}";
}

internal sealed class HistoryTransferCancellation : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private readonly Lock _gate = new();
    private bool _disposed;

    public HistoryTransferCancellation() => Console.CancelKeyPress += Cancel;

    public CancellationToken Token => _source.Token;

    private void Cancel(object? sender, ConsoleCancelEventArgs args)
    {
        lock (_gate)
        {
            if (_disposed) return;
            args.Cancel = true;
            _source.Cancel();
        }
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= Cancel;
        lock (_gate)
        {
            _disposed = true;
            _source.Dispose();
        }
    }
}
