using System.ComponentModel;

using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Synchronization;

using Spectre.Console;
using Spectre.Console.Cli;

namespace ArtisanLogbook.Cli.Commands;

/// <summary>
/// The connection boundary: every command that reads the OneDrive connection to authenticate, or changes credentials,
/// the account, the authorization mode or the connection itself, first takes the installation's synchronization lock
/// and holds it to the end. Synchronization cycles (manual, or automatic in 'serve') read the connection under the
/// same lock, so they never start with a connection that is being replaced, and no change works from a stale
/// snapshot. The lock is a file lock separate from the history database: imports and queries continue meanwhile.
/// </summary>
internal static class OneDriveConnectionChange
{
    public static SynchronizationStateLock? TryAcquire(ApplicationPaths paths, IAnsiConsole console, string action)
    {
        try
        {
            return SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
        }
        catch (SynchronizationBusyException)
        {
            console.WriteLine("A synchronization cycle is running for this installation (manual, or automatic in " +
                $"'artisanlogbook serve'), or another OneDrive command is in progress, so {action}. Retry in a moment: " +
                "a running serve releases the lock between cycles.");
            return null;
        }
    }
}

/// <summary>Keeps the most recent sanitized request diagnostics for printing; a failure detail replaces its header entry.</summary>
internal sealed class OneDriveDiagnosticsTrace(int capacity = 40)
{
    private readonly List<OneDriveRequestDiagnostics> _entries = [];

    public int Total { get; private set; }

    public void Add(OneDriveRequestDiagnostics entry)
    {
        lock (_entries)
        {
            if (entry.Operation is not null && _entries.Count > 0 && _entries[^1] is { Operation: null } last
                && last.Method == entry.Method && last.Endpoint == entry.Endpoint && last.Status == entry.Status)
                _entries[^1] = entry;
            else
            {
                Total++;
                _entries.Add(entry);
                if (_entries.Count > capacity)
                    _entries.RemoveAt(0);
            }
        }
    }

    public void Print(IAnsiConsole console, OneDriveAccessMode mode)
    {
        OneDriveRequestDiagnostics[] entries;
        lock (_entries)
            entries = [.. _entries];
        console.WriteLine($"OneDrive request diagnostics ({mode} authorization; last {entries.Length} of {Total} requests; " +
            "sanitized: no tokens, query strings, upload URLs or content):");
        foreach (OneDriveRequestDiagnostics entry in entries)
            console.WriteLine($"  {(entry.IsFailure ? "FAILED " : "")}{entry}");
    }
}

public sealed class OneDriveLoginSettings : CommandSettings
{
    [CommandOption("--client-id <ID>")]
    [Description("Override the application (client) ID with your own Microsoft Entra app registration (a GUID; public, " +
        "not a secret). Defaults to the connected application, or the official Artisan Logbook registration.")]
    public string? ClientId { get; init; }

    [CommandOption("--browser")]
    [Description("Sign in through the system browser (authorization code with PKCE) instead of a device code.")]
    public bool Browser { get; init; }

    [CommandOption("--full-drive")]
    [Description("Request Files.ReadWrite (access to ALL your OneDrive files) instead of the default app-folder-only " +
        "Files.ReadWrite.AppFolder. Use only if app-folder access is refused; Companion still uses only its app folder.")]
    public bool FullDrive { get; init; }

    public OneDriveAccessMode AccessMode => FullDrive ? OneDriveAccessMode.FullDrive : OneDriveAccessMode.AppFolder;

    public override ValidationResult Validate()
    {
        if (ClientId is not null && !OneDriveConnection.IsValidClientId(ClientId))
            return ValidationResult.Error("--client-id must be an application (client) ID GUID.");
        return base.Validate();
    }
}

/// <summary>
/// Connects OneDrive, or signs in again to refresh credentials or change the authorization mode. Connecting supplies
/// the automatic synchronization default; it never writes Companion settings, so an explicit saved choice (disabled,
/// or another destination) is preserved. See <see cref="EffectiveSynchronizationSettings"/>.
/// </summary>
public sealed class OneDriveLoginCommand(
    ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<OneDriveLoginSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveLoginSettings settings)
    {
        // Taken before anything is read or any sign-in starts, and held until the connection is saved.
        using SynchronizationStateLock? exclusive = OneDriveConnectionChange.TryAcquire(paths, console,
            "no sign-in was started and nothing was changed");
        if (exclusive is null)
            return ExitCodes.Failed;
        OneDriveConnectionStore store = environment.Connections(paths);
        OneDriveConnection? existing = store.Load();
        // An existing connection keeps its application unless another is named explicitly; it never switches silently.
        string clientId = Guid.Parse(settings.ClientId ?? existing?.ClientId ?? OneDriveConnection.DefaultClientId).ToString("D");
        if (existing is not null && !string.Equals(existing.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
        {
            console.WriteLine($"This installation is connected through application {existing.ClientId}. " +
                "Run 'sync onedrive logout' before connecting with a different application.");
            return ExitCodes.Rejected;
        }

        OneDriveAccessMode mode = settings.AccessMode;
        if (mode == OneDriveAccessMode.FullDrive)
        {
            console.WriteLine("WARNING: --full-drive requests the delegated Files.ReadWrite permission. Microsoft will grant " +
                "Artisan Logbook Companion read and write access to ALL files in your OneDrive, not only its own app folder.");
            console.WriteLine("Companion continues to read and write only inside its verified app folder, but the token it " +
                "stores could access your other files. Use this only if app-folder access is refused (see " +
                "docs/companion/onedrive.md); revoke the consent at https://account.live.com/consent/Manage when no longer needed.");
        }
        if (existing is not null && existing.AccessMode != mode)
            console.WriteLine($"Changing the authorization mode from {existing.AccessMode} to {mode}. The same account, drive " +
                "and app folder are required; the synchronization location and its checkpoints are kept.");
        console.WriteLine($"Requesting delegated permission: {string.Join(", ", OneDriveAuthentication.ScopesFor(mode))}.");

        using HistoryTransferCancellation cancellation = new();
        OneDriveAuthentication authentication = await environment.AuthenticateAsync(paths, clientId, cancellation.Token)
            .ConfigureAwait(false);
        OneDriveAccount account = settings.Browser
            ? await authentication.SignInWithBrowserAsync(mode, cancellation.Token).ConfigureAwait(false)
            : await authentication.SignInWithDeviceCodeAsync(mode, (message, _) =>
            {
                console.WriteLine(message);
                return Task.CompletedTask;
            }, cancellation.Token).ConfigureAwait(false);

        if (existing is not null && existing.AccountId != account.AccountId)
        {
            await authentication.RemoveAccountAsync(account.AccountId).ConfigureAwait(false);
            console.WriteLine($"This installation is connected to a different Microsoft account ({existing.Username}). " +
                "The new sign-in was discarded. Run 'sync onedrive logout' first to change accounts deliberately.");
            return ExitCodes.Rejected;
        }

        OneDriveAppFolder folder;
        try
        {
            using HttpClient http = environment.HttpClient();
            folder = await environment.Storage(http, authentication.ForAccount(account.AccountId, mode), paths, existing)
                .ResolveAppFolderAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch when (existing is null)
        {
            // A first sign-in that cannot reach its app folder must not leave an unused credential behind.
            await authentication.RemoveAccountAsync(account.AccountId).ConfigureAwait(false);
            throw;
        }

        OneDriveConnection connection = new()
        {
            ClientId = clientId,
            AccountId = account.AccountId,
            Username = account.Username,
            DriveId = folder.DriveId,
            AppFolderId = folder.AppFolderId,
            Collection = existing?.Collection ?? OneDriveConnection.DefaultCollection,
            AccessMode = mode
        };
        store.Save(connection);
        console.WriteLine($"Signed in as {account.Username ?? account.AccountId} ({mode} mode); app folder {folder.AppFolderId} on drive {folder.DriveId}.");
        DescribeAutomatic(firstConnection: existing is null);
        return ExitCodes.Success;
    }

    private void DescribeAutomatic(bool firstConnection)
    {
        SettingsLoadResult loaded = settingsStore.Load();
        if (!loaded.CanSave)
        {
            console.WriteLine($"Automatic synchronization could not be determined: {loaded.Diagnostic} Fix the settings file; " +
                "'serve' does not start until it is valid.");
            return;
        }
        EffectiveSynchronizationSettings automatic = EffectiveSynchronizationSettings.Resolve(loaded.Settings?.Synchronization, true);
        if (automatic.Enabled && automatic.Provider == SynchronizationProvider.OneDrive)
        {
            console.WriteLine($"Automatic synchronization: on (OneDrive, every {automatic.IntervalSeconds} seconds" +
                (automatic.Source == SynchronizationPreferenceSource.Saved ? ", saved preference)." : ")."));
            console.WriteLine("'artisanlogbook serve' synchronizes automatically; nothing was synchronized now. Turn it off " +
                "with 'sync disable', or run 'serve --sync false' for one run.");
            console.WriteLine("A serve that is already synchronizing with OneDrive uses this connection from its next " +
                "cycle; one started before OneDrive was connected must be restarted.");
        }
        else if (automatic.Provider == SynchronizationProvider.Directory)
            console.WriteLine($"Automatic synchronization {(automatic.Enabled ? "keeps using" : "remains off; its destination is")} " +
                $"the shared directory {automatic.Directory}. Run 'sync onedrive enable' to switch to OneDrive, or " +
                "'sync onedrive run' to synchronize with OneDrive once.");
        else
            console.WriteLine("Automatic synchronization remains off because it was explicitly disabled" +
                (firstConnection ? "" : "; signing in again does not change that") + ". Run 'sync onedrive enable' to " +
                "turn it on, or 'sync onedrive run' to synchronize once.");
    }
}

/// <summary>
/// Disconnects OneDrive. Automatic OneDrive synchronization stops with it: an explicitly enabled OneDrive preference is
/// reset to "no explicit choice" first, so a later fresh sign-in enables it again like a first connection, while an
/// explicit "disabled" or a directory destination is kept. History, checkpoints, prepared publications and remote
/// batches are never touched.
/// </summary>
public sealed class OneDriveLogoutCommand(
    ApplicationPaths paths, CompanionSettingsStore settingsStore, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<EmptyCommandSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, EmptyCommandSettings settings)
    {
        using SynchronizationStateLock? exclusive = OneDriveConnectionChange.TryAcquire(paths, console,
            "the OneDrive connection was not changed");
        if (exclusive is null)
            return ExitCodes.Failed;
        OneDriveConnectionStore store = environment.Connections(paths);
        OneDriveConnection? connection = store.Load();
        if (connection is null)
        {
            console.WriteLine("This installation is not connected to OneDrive.");
            return ExitCodes.Success;
        }
        // Settings first: if they cannot be saved nothing is changed, so the result is never "disconnected but enabled".
        if (!ReleaseAutomaticPreference())
            return ExitCodes.Failed;
        using HistoryTransferCancellation cancellation = new();
        OneDriveAuthentication authentication = await environment.AuthenticateAsync(paths, connection.ClientId, cancellation.Token)
            .ConfigureAwait(false);
        int removed = await authentication.SignOutAsync().ConfigureAwait(false);
        store.Delete();
        console.WriteLine($"Signed out; removed {removed} cached account(s) and the OneDrive connection.");
        console.WriteLine("Remote history in OneDrive, local history, synchronization checkpoints and prepared publications were kept.");
        return ExitCodes.Success;
    }

    private bool ReleaseAutomaticPreference()
    {
        SettingsLoadResult loaded = settingsStore.Load();
        if (!loaded.CanSave)
        {
            console.WriteLine($"Warning: the settings file could not be read ({loaded.Diagnostic}); automatic " +
                "synchronization preferences were left unchanged. Without a connection, serve cannot synchronize with OneDrive.");
            return true;
        }
        SynchronizationSettings? saved = loaded.Settings?.Synchronization;
        if (saved is { Provider: SynchronizationProvider.OneDrive, Enabled: true })
        {
            try
            {
                settingsStore.Save(loaded.Settings! with { Synchronization = saved with { Enabled = null } }, expected: loaded);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or CompanionSettingsException)
            {
                console.WriteLine($"Not signed out: automatic OneDrive synchronization could not be turned off " +
                    $"({exception.Message}). The connection and credentials were not changed; fix the problem and retry.");
                return false;
            }
        }
        if (saved is { Provider: SynchronizationProvider.Directory })
            console.WriteLine($"Automatic synchronization with the shared directory {saved.Directory} is unchanged.");
        else
            console.WriteLine("Automatic OneDrive synchronization is off; a running serve stops synchronizing from its next " +
                "cycle and reports that configuration is required. Signing in again turns it back on" +
                (saved?.Enabled == false ? " only after 'sync onedrive enable', because it was explicitly disabled." : "."));
        return true;
    }
}

public sealed class OneDriveStatusCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<EmptyCommandSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, EmptyCommandSettings settings)
    {
        // The silent check may refresh cached credentials, so it runs inside the connection boundary.
        using SynchronizationStateLock? exclusive = OneDriveConnectionChange.TryAcquire(paths, console,
            "the connection was not checked");
        if (exclusive is null)
            return ExitCodes.Failed;
        OneDriveConnection? connection = environment.Connections(paths).Load();
        if (connection is null)
        {
            console.WriteLine("This installation is not connected to OneDrive. Run 'sync onedrive login'.");
            return ExitCodes.Success;
        }
        console.WriteLine($"Application: {connection.ClientId}.");
        console.WriteLine($"Account: {connection.Username ?? "(unknown)"} ({connection.AccountId}).");
        console.WriteLine($"Drive: {connection.DriveId}; app folder: {connection.AppFolderId}; collection: {connection.Collection}.");
        console.WriteLine($"Authorization mode: {connection.AccessMode} " +
            $"({string.Join(", ", OneDriveAuthentication.ScopesFor(connection.AccessMode))}).");
        console.WriteLine($"Location: {connection.LocationIdentity}.");

        using HistoryTransferCancellation cancellation = new();
        try
        {
            OneDriveAuthentication authentication = await environment
                .AuthenticateAsync(paths, connection.ClientId, cancellation.Token).ConfigureAwait(false);
            using HttpClient http = environment.HttpClient();
            await environment.Storage(http, authentication.ForAccount(connection.AccountId, connection.AccessMode), paths, connection)
                .ResolveAppFolderAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OneDriveException exception)
        {
            console.WriteLine($"Connection check failed ({exception.Failure}): {exception.Message}");
            return ExitCodes.Failed;
        }
        console.WriteLine("Connection check succeeded: signed in silently and reached the app folder.");
        return ExitCodes.Success;
    }
}

public sealed class OneDriveDiagnoseSettings : CommandSettings
{
    [CommandOption("--keep")]
    [Description("Keep the isolated diagnostics folder (and its probe object) in the app folder instead of deleting it.")]
    public bool Keep { get; init; }
}

/// <summary>
/// Compares upload-session request variants in a new isolated folder of the app folder. It uses the existing connection
/// and its authorization mode as they are, never signs in interactively, and never touches the synchronization
/// collection, local checkpoints or history.
/// </summary>
public sealed class OneDriveDiagnoseCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<OneDriveDiagnoseSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveDiagnoseSettings settings)
    {
        using SynchronizationStateLock? exclusive = OneDriveConnectionChange.TryAcquire(paths, console,
            "diagnostics did not start");
        if (exclusive is null)
            return ExitCodes.Failed;
        OneDriveConnection? connection = environment.Connections(paths).Load();
        if (connection is null)
        {
            console.WriteLine("This installation is not connected to OneDrive. Run 'sync onedrive login'.");
            return ExitCodes.Rejected;
        }
        string folder = OneDriveStorage.NewDiagnosticsCollection(DateTimeOffset.UtcNow);
        console.WriteLine($"Authorization mode: {connection.AccessMode} " +
            $"({string.Join(", ", OneDriveAuthentication.ScopesFor(connection.AccessMode))}).");
        console.WriteLine($"Probing upload sessions in the isolated app-folder folder '{folder}'. The synchronization " +
            $"folder '{connection.Collection}', local checkpoints and history are not touched.");

        using HistoryTransferCancellation cancellation = new();
        OneDriveUploadDiagnosticsReport report;
        try
        {
            OneDriveAuthentication authentication = await environment
                .AuthenticateAsync(paths, connection.ClientId, cancellation.Token).ConfigureAwait(false);
            using HttpClient http = environment.HttpClient();
            report = await environment.Storage(http, authentication.ForAccount(connection.AccountId, connection.AccessMode),
                    paths, connection, collection: folder)
                .RunUploadDiagnosticsAsync(settings.Keep, cancellation.Token).ConfigureAwait(false);
        }
        catch (OneDriveException exception)
        {
            console.WriteLine($"Diagnostics could not start ({exception.Failure}): {exception.Message}");
            return ExitCodes.Failed;
        }

        foreach (OneDriveDiagnosticsStep step in report.Steps)
        {
            string outcome = step.Outcome == OneDriveDiagnosticsOutcome.ExpectedFailure
                ? "EXPECTED FAILURE" : step.Outcome.ToString().ToUpperInvariant();
            console.WriteLine($"[{outcome}] {step.Name}: {step.Description}.");
            console.WriteLine($"    {step.Detail}");
            if (step.Request is not null)
                console.WriteLine($"    {step.Request}");
        }
        if (settings.Keep)
            console.WriteLine($"The folder '{report.Folder}' was kept in the app folder; delete it when no longer needed.");
        else if (!report.FolderRemoved && report.Steps.Any(step => step.Name == "create-folder" && step.Outcome == OneDriveDiagnosticsOutcome.Passed))
            console.WriteLine($"The folder '{report.Folder}' could not be deleted; remove it from the app folder manually.");

        bool Passed(string name) => report.Steps.Any(step => step.Name == name && step.Outcome == OneDriveDiagnosticsOutcome.Passed);
        bool productionPassed = Passed("production") && Passed("end-to-end") && Passed("nested-end-to-end");
        if (productionPassed)
            console.WriteLine("The production upload-session request and the create-if-absent publication path work.");
        else if (report.Steps.Any(step => step.Name is "production" or "end-to-end" or "nested-end-to-end"))
            console.WriteLine("The production upload-session request or publication path FAILED; see the steps above.");
        if (report.Steps.Any(step => step.Name == "legacy-file-size" && step.Outcome == OneDriveDiagnosticsOutcome.Passed))
            console.WriteLine("Note: the service now accepts the historical fileSize request; this does not affect synchronization.");

        bool sessionsFailed = report.Steps.Where(step => step.Name is not ("app-folder" or "drive-id" or "create-folder"
                or "cleanup" or "legacy-file-size" or "end-to-end" or "nested-end-to-end"))
            .All(step => step.Outcome != OneDriveDiagnosticsOutcome.Passed);
        if (sessionsFailed && connection.AccessMode == OneDriveAccessMode.AppFolder)
            console.WriteLine("No upload session could be created with AppFolder authorization. To compare deliberately with " +
                "FullDrive (Files.ReadWrite, access to ALL your files), see 'Live acceptance diagnostics' in docs/companion/onedrive.md; " +
                "the mode is never changed automatically.");
        console.WriteLine("Share this output when reporting the problem: it contains no tokens, upload URLs or history content.");
        // Comparison and historical variants may legitimately fail; the production request and path decide the result.
        return productionPassed ? ExitCodes.Success : ExitCodes.Failed;
    }
}
