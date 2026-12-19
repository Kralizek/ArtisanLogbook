using System.Security.Cryptography;
using System.Text;

using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;

namespace ArtisanLogbook.Runtime;

/// <summary>Path rules shared by manual and automatic synchronization so history and local state never overlap a destination.</summary>
public static class SynchronizationLocations
{
    public static string ValidateDatabase(ApplicationPaths paths, string database)
    {
        StringComparer comparer = InstallationDiscovery.PathComparer;
        if (IsWithin(database, paths.SynchronizationDirectory, comparer) || IsWithin(database, paths.OneDriveDirectory, comparer)
            || comparer.Equals(paths.SettingsFile, database) || comparer.Equals(paths.ApplicationStateDatabase, database))
            throw new IOException("Select a dedicated history database outside the synchronization directory and application state.");
        return database;
    }

    public static string ValidateDirectory(ApplicationPaths paths, string database, string directory)
    {
        StringComparer comparer = InstallationDiscovery.PathComparer;
        string state = paths.SynchronizationDirectory;
        if (IsWithin(database, directory, comparer))
            throw new IOException("Select a dedicated history database outside the synchronization directory and application state.");
        if (IsWithin(directory, state, comparer) || IsWithin(state, directory, comparer)
            || IsWithin(directory, paths.OneDriveDirectory, comparer))
            throw new IOException("The shared synchronization directory must be separate from local synchronization state.");
        return directory;
    }

    public static bool IsWithin(string path, string directory, StringComparer comparer)
    {
        // Equivalent spellings (alternate separators, '.'/'..' segments, trailing separators) must not evade the check.
        path = Path.GetFullPath(path);
        directory = Path.GetFullPath(directory);
        string relative = Path.GetRelativePath(directory, path);
        return comparer.Equals(relative, ".")
            || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)
                && comparer.Equals(Path.Combine(directory, relative), path));
    }
}

/// <summary>Why the configured destination cannot be opened for a cycle; never carries credentials or paths.</summary>
internal sealed class SynchronizationDestinationException(SynchronizationProblem problem, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public SynchronizationProblem Problem { get; } = problem;
}

/// <summary>Storage opened for exactly one cycle; it owns the provider's transport resources.</summary>
internal sealed class SynchronizationDestination(ISyncStorage storage, string location, IDisposable? resources = null) : IDisposable
{
    public ISyncStorage Storage { get; } = storage;
    public string Location { get; } = location;

    public void Dispose() => resources?.Dispose();
}

internal delegate ISyncStorage DirectoryStorageFactory(string directory);

/// <summary>
/// C10 composition of the configured C05 provider for automatic synchronization. Every cycle reloads the persisted
/// connection and authenticates silently, so credential or connection changes are picked up without a restart.
/// Callers hold the C08 synchronization state lock, which sign-in and sign-out also hold, while opening and using it.
/// </summary>
internal sealed class SynchronizationDestinations(
    ApplicationPaths paths, OneDriveEnvironment oneDrive, DirectoryStorageFactory directoryStorage)
{
    /// <summary>
    /// A fingerprint of the destination configuration outside Companion settings (the OneDrive connection). A change
    /// aborts a running cycle's storage access and lifts an intervention hold.
    /// </summary>
    public string Stamp(EffectiveSynchronizationSettings settings)
    {
        if (settings.Provider != SynchronizationProvider.OneDrive)
            return "directory";
        try
        {
            // The write time distinguishes a fresh sign-in that saved an identical connection.
            string file = oneDrive.Connections(paths).FilePath;
            byte[] bytes = File.ReadAllBytes(file);
            return $"{Convert.ToHexString(SHA256.HashData(bytes))}:{File.GetLastWriteTimeUtc(file).Ticks}";
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return "none";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }

    /// <summary>
    /// A private identity of the connected OneDrive location (application, account, drive and app folder), or null when
    /// none is connected or it is unreadable. Reauthenticating the same location keeps it; connecting a different one
    /// changes it. It is a hash and stays in memory: it is never persisted, logged or exposed.
    /// </summary>
    public string? ConnectionIdentity()
    {
        try
        {
            return oneDrive.Connections(paths).Load() is { } connection
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.LocationIdentity)))
                : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<SynchronizationDestination> OpenAsync(EffectiveSynchronizationSettings settings, string database,
        CancellationToken cancellationToken)
    {
        try
        {
            SynchronizationLocations.ValidateDatabase(paths, database);
        }
        catch (IOException exception)
        {
            throw new SynchronizationDestinationException(SynchronizationProblem.ConfigurationRequired, exception.Message);
        }
        return settings.Provider switch
        {
            SynchronizationProvider.Directory => OpenDirectory(settings.Directory!, database),
            SynchronizationProvider.OneDrive => await OpenOneDriveAsync(settings, cancellationToken).ConfigureAwait(false),
            _ => throw new SynchronizationDestinationException(SynchronizationProblem.ConfigurationRequired,
                "No automatic synchronization destination is configured.")
        };
    }

    private SynchronizationDestination OpenDirectory(string directory, string database)
    {
        try
        {
            SynchronizationLocations.ValidateDirectory(paths, database, directory);
        }
        catch (IOException exception)
        {
            throw new SynchronizationDestinationException(SynchronizationProblem.ConfigurationRequired, exception.Message);
        }
        return new(directoryStorage(directory), directory);
    }

    private async Task<SynchronizationDestination> OpenOneDriveAsync(EffectiveSynchronizationSettings settings, CancellationToken cancellationToken)
    {
        string stamp = Stamp(settings);
        OneDriveConnection? connection;
        try
        {
            connection = oneDrive.Connections(paths).Load();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new SynchronizationDestinationException(SynchronizationProblem.ConfigurationRequired,
                "The OneDrive connection could not be read. Run 'artisanlogbook sync onedrive login'.", exception);
        }
        if (connection is null)
            throw new SynchronizationDestinationException(SynchronizationProblem.ConfigurationRequired,
                "This installation is not connected to OneDrive. Run 'artisanlogbook sync onedrive login'.");

        OneDriveAuthentication authentication;
        try
        {
            authentication = await oneDrive.AuthenticateAsync(paths, connection.ClientId, cancellationToken).ConfigureAwait(false);
        }
        catch (OneDriveException exception)
        {
            StorageFailureKind kind = OneDriveStorage.KindOf(exception.Failure);
            throw new SynchronizationDestinationException(
                kind == StorageFailureKind.Network ? SynchronizationProblem.Network : SynchronizationProblem.AuthenticationRequired,
                exception.Message, exception);
        }

        HttpClient http = oneDrive.HttpClient();
        try
        {
            // Silent acquisition only: a background cycle never starts an interactive or device-code sign-in.
            OneDriveStorage storage = oneDrive.Storage(http, authentication.ForAccount(connection.AccountId, connection.AccessMode),
                paths, connection);
            return new(new GuardedStorage(storage, () => string.Equals(Stamp(settings), stamp, StringComparison.Ordinal)),
                connection.LocationIdentity, http);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>Stops storage access as soon as the persisted connection changes, so stale credentials are never used.</summary>
    private sealed class GuardedStorage(ISyncStorage inner, Func<bool> unchanged) : ISyncStorage
    {
        public Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken)
        {
            Check();
            return inner.ListAsync(folder, cancellationToken);
        }

        public Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken)
        {
            Check();
            return inner.OpenReadAsync(key, cancellationToken);
        }

        public Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken)
        {
            Check();
            return inner.PublishIfAbsentAsync(key, content, cancellationToken);
        }

        private void Check()
        {
            if (!unchanged())
                throw new StorageUnavailableException(
                    "The OneDrive connection changed during synchronization; the next cycle uses the new connection.")
                { Kind = StorageFailureKind.ConfigurationChanged };
        }
    }
}
