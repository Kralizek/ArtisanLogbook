using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Synchronization;

using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Runtime;

/// <summary>How a rejected synchronization management request maps to an HTTP problem.</summary>
public enum SynchronizationRequestFailure
{
    /// <summary>The request itself is invalid (400).</summary>
    Invalid,

    /// <summary>The request conflicts with the current state (409).</summary>
    Conflict,

    /// <summary>The Companion cannot perform it now (503).</summary>
    Unavailable
}

/// <summary>
/// A rejected management request with a stable public <see cref="Code"/> and a fixed, safe message: never exception
/// text, paths, account or remote identifiers.
/// </summary>
public sealed class SynchronizationRequestException(SynchronizationRequestFailure failure, string code, string message)
    : Exception(message)
{
    public SynchronizationRequestFailure Failure { get; } = failure;
    public string Code { get; } = code;
}

/// <summary>
/// The runtime status together with the persisted preferences and the settings revision that preference updates must
/// present, both read from one settings snapshot. The effective runtime settings in <see cref="Runtime"/> are
/// independent: preference changes made outside the host (by the CLI) are persisted but not applied until a restart or
/// the next update.
/// </summary>
public sealed record SynchronizationStatusView(
    SynchronizationRuntimeSnapshot Runtime, SynchronizationSettings? Preferences, string? Revision);

public enum OneDriveConnectionState { Connected, NotConnected, Unreadable }

/// <summary>Safe connection view: no account, drive or folder identifiers, usernames or paths.</summary>
public sealed record OneDriveConnectionView(
    OneDriveConnectionState Connection, OneDriveAccessMode? AccessMode, OneDriveSignInSnapshot? SignIn);

/// <summary>
/// C11 management of the C10 synchronization worker: it persists preferences with the existing revision-checked settings
/// store under the in-process settings mutation gate and applies them to the running worker only after a successful
/// save, so a failed save never changes the running configuration. It never starts cycles itself or opens history.
/// </summary>
internal sealed class SynchronizationManagement(
    CompanionSettingsStore settings,
    CompanionSettingsMutationGate mutations,
    SynchronizationWorker worker,
    SynchronizationRuntimeStatus status,
    ApplicationPaths paths,
    OneDriveEnvironment environment,
    OneDriveSignInTracker signIn,
    ILogger<SynchronizationManagement> logger)
{
    /// <summary>Reads local state only: no authentication, network or synchronization lock.</summary>
    public SynchronizationStatusView Read()
    {
        SettingsLoadResult loaded;
        // Holders of the settings gate only touch local files, so this stays responsive; it keeps reads from holding the
        // file open while an in-process save replaces it, which Windows refuses.
        lock (mutations.Gate)
            loaded = settings.Load();
        // Unreadable settings expose neither preferences nor a revision, so nothing stale can be resubmitted.
        return loaded.CanSave
            ? new(status.Current, loaded.Settings?.Synchronization, Revision(loaded))
            : new(status.Current, null, null);
    }

    public SynchronizationStatusView Update(string revision, bool? enabled, SynchronizationProvider? provider,
        int intervalSeconds, int targetBatchMebibytes, CancellationToken cancellationToken)
    {
        if (enabled == true && provider is null)
            throw Invalid("Choose a provider to enable automatic synchronization, or send enabled null to follow the " +
                "OneDrive connection.");
        if (intervalSeconds is < SynchronizationSettings.MinimumIntervalSeconds or > SynchronizationSettings.MaximumIntervalSeconds)
            throw Invalid($"intervalSeconds must be between {SynchronizationSettings.MinimumIntervalSeconds} and " +
                $"{SynchronizationSettings.MaximumIntervalSeconds}.");
        if (targetBatchMebibytes is < 1 or > SynchronizationSettings.MaximumTargetBatchMebibytes)
            throw Invalid($"targetBatchMebibytes must be between 1 and {SynchronizationSettings.MaximumTargetBatchMebibytes}.");

        lock (mutations.Gate)
        {
            SettingsLoadResult loaded = settings.Load();
            if (!loaded.CanSave || revision != Revision(loaded))
                throw SettingsConflict();
            SynchronizationSettings? saved = loaded.Settings?.Synchronization;
            // A directory destination is a trusted CLI operation: the API only keeps, and may select, the path already saved.
            string? directory = saved?.Directory;
            if (provider == SynchronizationProvider.Directory && directory is null)
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "directory-not-configured",
                    "No shared folder is configured. Choose one from the desktop tray or run 'artisanlogbook sync directory enable <PATH>'.");
            SynchronizationSettings next = new()
            {
                Enabled = enabled,
                Provider = provider,
                Directory = directory,
                IntervalSeconds = intervalSeconds,
                TargetBatchMebibytes = targetBatchMebibytes
            };
            CompanionSettings current = loaded.Settings ?? CompanionSettings.ForRoots();
            CompanionSettings replacement;
            try
            {
                replacement = CompanionSettingsStore.Validate(current with { Synchronization = next });
            }
            catch (ArgumentException)
            {
                throw Invalid("The synchronization preferences are not valid.");
            }
            if (worker.Stopping)
                throw Stopping();
            Save(replacement, loaded, cancellationToken, "Synchronization preferences could not be persisted; the running " +
                "configuration was not changed.");
            worker.Apply(replacement.Synchronization);
            logger.LogInformation(CompanionEvents.SynchronizationPreference,
                "Synchronization preferences were changed through the Companion API.");
        }
        return Read();
    }

    /// <summary>Reports whether the native picker should confirm replacing the currently active directory.</summary>
    public bool RequiresSharedDirectoryReplacementConfirmation(string selectedDirectory)
    {
        string directory = NormalizeSelectedDirectory(selectedDirectory);
        lock (mutations.Gate)
        {
            SettingsLoadResult loaded = settings.Load();
            if (!loaded.CanSave)
                throw SettingsConflict();
            return worker.RequiresDirectoryReplacementConfirmation(directory);
        }
    }

    /// <summary>Persists a directory explicitly selected through the host's native folder picker.</summary>
    public bool ConfigureSharedDirectory(string selectedDirectory, bool confirmedActiveReplacement,
        CancellationToken cancellationToken)
    {
        string directory = NormalizeSelectedDirectory(selectedDirectory);

        lock (mutations.Gate)
        {
            SettingsLoadResult loaded = settings.Load();
            if (!loaded.CanSave)
                throw SettingsConflict();
            if (worker.Stopping)
                throw Stopping();
            bool replacingActiveDirectory = worker.RequiresDirectoryReplacementConfirmation(directory);
            if (replacingActiveDirectory && !confirmedActiveReplacement)
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict,
                    "active-directory-replacement-confirmation-required",
                    "Shared-folder synchronization became active while the folder picker was open. No destination was changed; choose the folder again and confirm replacing the active destination.");

            CompanionSettings current = loaded.Settings ?? CompanionSettings.ForRoots();
            SynchronizationSettings next = (current.Synchronization ?? new()) with { Directory = directory };
            CompanionSettings replacement;
            try
            {
                replacement = CompanionSettingsStore.Validate(current with { Synchronization = next });
            }
            catch (ArgumentException)
            {
                throw Invalid("The shared-folder configuration is not valid.");
            }
            Save(replacement, loaded, cancellationToken,
                "The shared-folder preference could not be persisted; the running configuration was not changed.");
            worker.Apply(replacement.Synchronization);
            logger.LogInformation(CompanionEvents.SynchronizationPreference,
                "A shared folder was configured through the Companion desktop.");
            return worker.DirectoryActive;
        }
    }

    private string NormalizeSelectedDirectory(string selectedDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(selectedDirectory) || !Path.IsPathFullyQualified(selectedDirectory))
                throw new ArgumentException("A fully qualified directory is required.", nameof(selectedDirectory));
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedDirectory));
            SynchronizationLocations.ValidateDirectory(paths,
                SynchronizationLocations.ValidateDatabase(paths, paths.ResolveDatabase(null)), directory);
            return directory;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            throw Invalid("Choose a fully qualified shared folder outside the Companion data and synchronization directories.");
        }
    }

    public SynchronizationStatusView Run()
    {
        SubmitRun();
        return Read();
    }

    public void SubmitRun()
    {
        SynchronizationRequestException? rejection = worker.RequestRun() switch
        {
            SynchronizationRunOutcome.Accepted => null,
            SynchronizationRunOutcome.Disabled => new SynchronizationRequestException(SynchronizationRequestFailure.Conflict,
                "synchronization-disabled", "Automatic synchronization is disabled. Enable it to synchronize."),
            SynchronizationRunOutcome.ConfigurationRequired => new SynchronizationRequestException(
                SynchronizationRequestFailure.Conflict, "configuration-required",
                "Automatic synchronization has no usable destination. Connect OneDrive or configure a destination."),
            SynchronizationRunOutcome.Faulted => new SynchronizationRequestException(SynchronizationRequestFailure.Conflict,
                "synchronization-faulted", "Automatic synchronization stopped unexpectedly. Restart the Companion."),
            _ => Stopping()
        };
        if (rejection is not null) throw rejection;
    }

    public OneDriveConnectionView ReadConnection()
    {
        OneDriveConnection? connection;
        try
        {
            connection = environment.Connections(paths).Load();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(OneDriveConnectionState.Unreadable, null, signIn.Current);
        }
        return connection is null
            ? new(OneDriveConnectionState.NotConnected, null, signIn.Current)
            : new(OneDriveConnectionState.Connected, connection.AccessMode, signIn.Current);
    }

    /// <summary>
    /// Disconnects OneDrive like 'sync onedrive logout': under the synchronization lock, an explicitly enabled OneDrive
    /// preference is released first (a failed save changes nothing), then credentials and the connection are removed.
    /// History, checkpoints, prepared publications and remote batches are kept.
    /// </summary>
    public async Task<OneDriveConnectionView> DisconnectAsync(CancellationToken cancellationToken)
    {
        if (worker.Stopping)
            throw Stopping();
        if (signIn.Current is { State: OneDriveSignInState.Running })
            throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "sign-in-running",
                "A OneDrive sign-in is in progress. Cancel it first.");
        using (SynchronizationStateLock held = AcquireLock())
        {
            OneDriveConnection? connection;
            try
            {
                connection = environment.Connections(paths).Load();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "onedrive-connection-unreadable",
                    "The OneDrive connection cannot be read. Use 'artisanlogbook sync onedrive status' on this computer.");
            }
            if (connection is not null)
            {
                lock (mutations.Gate)
                {
                    SettingsLoadResult loaded = settings.Load();
                    // Unreadable settings are left alone like the CLI does; without a connection serve cannot use OneDrive.
                    if (loaded.CanSave && loaded.Settings is { } current)
                    {
                        SynchronizationSettings? released = OneDriveConnectionOperations.ReleasedPreference(current.Synchronization);
                        if (released != current.Synchronization)
                        {
                            Save(current with { Synchronization = released }, loaded, cancellationToken,
                                "Automatic OneDrive synchronization could not be turned off, so OneDrive was not disconnected.");
                            worker.Apply(released);
                        }
                    }
                }
                try
                {
                    await new OneDriveConnectionOperations(paths, environment).SignOutAsync(held, connection, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is OneDriveException or IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(CompanionEvents.SynchronizationProblem,
                        "OneDrive could not be disconnected ({ExceptionType}).", exception.GetType().Name);
                    throw new SynchronizationRequestException(SynchronizationRequestFailure.Unavailable, "disconnect-failed",
                        "The OneDrive credentials could not be removed. Retry, or run 'artisanlogbook sync onedrive logout'.");
                }
                logger.LogInformation(CompanionEvents.SynchronizationPreference, "OneDrive was disconnected through the Companion API.");
            }
        }
        worker.ConnectionChanged();
        return ReadConnection();
    }

    private SynchronizationStateLock AcquireLock()
    {
        try
        {
            return SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
        }
        catch (SynchronizationBusyException)
        {
            throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "synchronization-busy",
                "A synchronization cycle or another OneDrive operation is in progress. Retry in a moment.");
        }
    }

    private void Save(CompanionSettings replacement, SettingsLoadResult loaded, CancellationToken cancellationToken, string failure)
    {
        try
        {
            settings.Save(replacement, cancellationToken, loaded);
        }
        catch (CompanionSettingsException)
        {
            throw SettingsConflict();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Synchronization preferences could not be persisted ({ExceptionType}).", exception.GetType().Name);
            throw new SynchronizationRequestException(SynchronizationRequestFailure.Unavailable, "settings-save-failed", failure);
        }
    }

    private static string Revision(SettingsLoadResult loaded) => loaded.Revision ?? "missing";

    private static SynchronizationRequestException Invalid(string message) =>
        new(SynchronizationRequestFailure.Invalid, "invalid-synchronization-preferences", message);

    private static SynchronizationRequestException SettingsConflict() =>
        new(SynchronizationRequestFailure.Conflict, "settings-conflict",
            "Settings changed or cannot be updated. Refresh and retry, or back up and repair the settings file.");

    private static SynchronizationRequestException Stopping() =>
        new(SynchronizationRequestFailure.Unavailable, "application-stopping",
            "The Companion is stopping and is not accepting synchronization changes.");
}
