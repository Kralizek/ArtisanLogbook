using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Synchronization;

namespace ArtisanLogbook.Runtime;

/// <summary>How a sign-in ended once the account was authenticated.</summary>
public enum OneDriveSignInResult
{
    /// <summary>The connection was saved (first connection, refreshed credentials or a changed authorization mode).</summary>
    Connected,

    /// <summary>A different Microsoft account signed in; its credential was discarded and nothing changed.</summary>
    DifferentAccount
}

public sealed record OneDriveSignInOutcome(
    OneDriveSignInResult Result, OneDriveAccount Account, OneDriveConnection? Connection, OneDriveAppFolder? Folder);

/// <summary>
/// Application-level OneDrive connection operations shared by the CLI and the running Companion API, so sign-in,
/// account binding, app-folder discovery and sign-out exist once. Callers hold the installation's synchronization lock
/// (<see cref="SynchronizationStateLock"/>) for the whole operation; the parameter documents that requirement.
/// </summary>
public sealed class OneDriveConnectionOperations(ApplicationPaths paths, OneDriveEnvironment environment)
{
    /// <summary>
    /// The application to sign in with: the requested one, the connected one, or the official registration. Returns null
    /// when another application is requested for an existing connection; it never switches silently.
    /// </summary>
    public static string? ResolveClientId(string? requested, OneDriveConnection? existing)
    {
        string clientId = Guid.Parse(requested ?? existing?.ClientId ?? OneDriveConnection.DefaultClientId).ToString("D");
        return existing is not null && !string.Equals(existing.ClientId, clientId, StringComparison.OrdinalIgnoreCase)
            ? null
            : clientId;
    }

    /// <summary>
    /// Disconnecting releases an explicitly enabled OneDrive preference to "no explicit choice", so a later fresh sign-in
    /// enables it again like a first connection; an explicit "disabled" or a directory destination is kept.
    /// </summary>
    public static SynchronizationSettings? ReleasedPreference(SynchronizationSettings? saved) =>
        saved is { Provider: SynchronizationProvider.OneDrive, Enabled: true } ? saved with { Enabled = null } : saved;

    /// <summary>
    /// Authenticates interactively through <paramref name="interact"/>, binds the account and resolves the app folder,
    /// then saves the connection. A different account than the connected one is discarded; a first connection whose app
    /// folder cannot be reached removes its credential again and rethrows.
    /// </summary>
    public async Task<OneDriveSignInOutcome> SignInAsync(
        SynchronizationStateLock held, OneDriveConnection? existing, string clientId, OneDriveAccessMode mode,
        Func<OneDriveAuthentication, OneDriveAccessMode, CancellationToken, Task<OneDriveAccount>> interact,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);
        OneDriveAuthentication authentication = await environment.AuthenticateAsync(paths, clientId, cancellationToken)
            .ConfigureAwait(false);
        OneDriveAccount account = await interact(authentication, mode, cancellationToken).ConfigureAwait(false);

        if (existing is not null && existing.AccountId != account.AccountId)
        {
            await authentication.RemoveAccountAsync(account.AccountId).ConfigureAwait(false);
            return new(OneDriveSignInResult.DifferentAccount, account, null, null);
        }

        OneDriveAppFolder folder;
        try
        {
            using HttpClient http = environment.HttpClient();
            folder = await environment.Storage(http, authentication.ForAccount(account.AccountId, mode), paths, existing)
                .ResolveAppFolderAsync(cancellationToken).ConfigureAwait(false);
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
        environment.Connections(paths).Save(connection);
        return new(OneDriveSignInResult.Connected, account, connection, folder);
    }

    /// <summary>
    /// Removes the cached credentials and the connection. History, checkpoints, prepared publications and remote batches
    /// are never touched. Returns the number of cached accounts removed.
    /// </summary>
    public async Task<int> SignOutAsync(
        SynchronizationStateLock held, OneDriveConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);
        OneDriveAuthentication authentication = await environment
            .AuthenticateAsync(paths, connection.ClientId, cancellationToken).ConfigureAwait(false);
        int removed = await authentication.SignOutAsync().ConfigureAwait(false);
        environment.Connections(paths).Delete();
        return removed;
    }
}
