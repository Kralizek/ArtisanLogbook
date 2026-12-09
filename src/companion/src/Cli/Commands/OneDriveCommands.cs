using System.ComponentModel;

using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;

using Spectre.Console;
using Spectre.Console.Cli;

namespace ArtisanLogbook.Cli.Commands;

/// <summary>Creates the C05 OneDrive services; tests replace the secure cache, identity endpoint and Graph transport.</summary>
public sealed class OneDriveEnvironment
{
    public Func<string, IOneDriveTokenCache> TokenCache { get; init; } = directory => new OneDriveTokenCache(directory);

    public OneDriveAuthenticationOptions AuthenticationOptions { get; init; } = new();

    public Func<HttpClient> HttpClient { get; init; } = OneDriveStorage.CreateHttpClient;

    public Func<OneDriveStorageOptions, OneDriveStorageOptions> ConfigureStorage { get; init; } = options => options;

    internal OneDriveConnectionStore Connections(ApplicationPaths paths) => new(paths.OneDriveDirectory);

    internal Task<OneDriveAuthentication> AuthenticateAsync(ApplicationPaths paths, string clientId, CancellationToken cancellationToken) =>
        OneDriveAuthentication.CreateAsync(clientId, TokenCache(paths.OneDriveDirectory), AuthenticationOptions, cancellationToken);

    internal OneDriveStorage Storage(HttpClient http, IOneDriveAccessTokenSource tokens, ApplicationPaths paths,
        OneDriveConnection? connection, Action<OneDriveRequestDiagnostics>? diagnostics = null, string? collection = null) =>
        new(http, tokens, ConfigureStorage(new OneDriveStorageOptions
        {
            ExpectedDriveId = connection?.DriveId,
            ExpectedAppFolderId = connection?.AppFolderId,
            Collection = collection ?? connection?.Collection ?? OneDriveConnection.DefaultCollection,
            StagingDirectory = Path.Combine(paths.OneDriveDirectory, "staging"),
            AccessMode = connection?.AccessMode,
            Diagnostics = diagnostics
        }));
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

/// <summary>OneDrive account commands accept only their own options, never the sync options of the parent branch.</summary>
public class OneDriveBranchSettings : SyncBranchSettings
{
    public override ValidationResult Validate() =>
        Directory is not null || Database is not null || TargetBatchMebibytes is not null || Reinitialize || OneDrive || Diagnostics
            ? ValidationResult.Error("sync onedrive commands manage the OneDrive connection and accept no synchronization options.")
            : ValidationResult.Success();
}

public sealed class OneDriveLoginSettings : OneDriveBranchSettings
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

public sealed class OneDriveLoginCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<OneDriveLoginSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveLoginSettings settings)
    {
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
        console.WriteLine("Synchronization is not enabled automatically. Run 'sync --onedrive' to synchronize.");
        return ExitCodes.Success;
    }
}

public sealed class OneDriveLogoutCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<OneDriveBranchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveBranchSettings settings)
    {
        OneDriveConnectionStore store = environment.Connections(paths);
        OneDriveConnection? connection = store.Load();
        if (connection is null)
        {
            console.WriteLine("This installation is not connected to OneDrive.");
            return ExitCodes.Success;
        }
        using HistoryTransferCancellation cancellation = new();
        OneDriveAuthentication authentication = await environment.AuthenticateAsync(paths, connection.ClientId, cancellation.Token)
            .ConfigureAwait(false);
        int removed = await authentication.SignOutAsync().ConfigureAwait(false);
        store.Delete();
        console.WriteLine($"Signed out; removed {removed} cached account(s) and the OneDrive connection.");
        console.WriteLine("Remote history in OneDrive and local synchronization checkpoints were kept.");
        return ExitCodes.Success;
    }
}

public sealed class OneDriveStatusCommand(ApplicationPaths paths, IAnsiConsole console, OneDriveEnvironment environment)
    : AsyncCommand<OneDriveBranchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, OneDriveBranchSettings settings)
    {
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

public sealed class OneDriveDiagnoseSettings : OneDriveBranchSettings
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
        bool productionPassed = Passed("production") && Passed("end-to-end");
        if (productionPassed)
            console.WriteLine("The production upload-session request and the create-if-absent publication path work.");
        else if (report.Steps.Any(step => step.Name is "production" or "end-to-end"))
            console.WriteLine("The production upload-session request or publication path FAILED; see the steps above.");
        if (report.Steps.Any(step => step.Name == "legacy-file-size" && step.Outcome == OneDriveDiagnosticsOutcome.Passed))
            console.WriteLine("Note: the service now accepts the historical fileSize request; this does not affect synchronization.");

        bool sessionsFailed = report.Steps.Where(step => step.Name is not ("app-folder" or "drive-id" or "create-folder"
                or "cleanup" or "legacy-file-size" or "end-to-end"))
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
