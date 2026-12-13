using ArtisanLogbook.ImportService;

namespace ArtisanLogbook.Runtime;

/// <summary>
/// Runtime request admission around C07. Manual CLI imports continue calling C07 directly. Committed canonical
/// changes are announced through <see cref="HistoryChangeSignal"/> after the lease is released.
/// </summary>
public class CompanionRuntimeImports(
    CompanionWorkAdmission admission, CompanionImportService importer, HistoryChangeSignal? changes = null)
{
    public virtual async Task<CompanionImportResult> ImportSavedVariablesAsync(
        string content, string sourceName = "<memory>", CancellationToken cancellationToken = default)
    {
        CompanionImportResult result;
        using (admission.Admit())
            result = await importer.ImportSavedVariablesAsync(content, sourceName, cancellationToken);
        return Announce(result);
    }

    public virtual async Task<CompanionImportResult> ImportSavedVariablesFileAsync(
        string path, CancellationToken cancellationToken = default)
    {
        CompanionImportResult result;
        using (admission.Admit())
            result = await importer.ImportSavedVariablesFileAsync(path, cancellationToken);
        return Announce(result);
    }

    private CompanionImportResult Announce(CompanionImportResult result)
    {
        if (result.Outcome == CompanionImportOutcome.Successful
            && (result.InsertedCrafts > 0 || result.EnrichedCrafts > 0 || result.DimensionsInserted > 0 || result.DimensionsEnriched > 0))
            changes?.Notify();
        return result;
    }
}
