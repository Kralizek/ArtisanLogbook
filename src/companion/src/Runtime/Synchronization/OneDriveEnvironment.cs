using ArtisanLogbook.RemoteStorage.OneDrive;

namespace ArtisanLogbook.Runtime;

/// <summary>Creates the C05 OneDrive services; tests replace the secure cache, identity endpoint and Graph transport.</summary>
public sealed class OneDriveEnvironment
{
    public Func<string, IOneDriveTokenCache> TokenCache { get; init; } = directory => new OneDriveTokenCache(directory);

    public OneDriveAuthenticationOptions AuthenticationOptions { get; init; } = new();

    public Func<HttpClient> HttpClient { get; init; } = OneDriveStorage.CreateHttpClient;

    public Func<OneDriveStorageOptions, OneDriveStorageOptions> ConfigureStorage { get; init; } = options => options;

    /// <summary>The application registration a first sign-in without an explicit client ID uses.</summary>
    public string DefaultClientId { get; init; } = OneDriveConnection.DefaultClientId;

    /// <summary>The interactive system-browser (PKCE) sign-in; tests replace it because it needs a desktop browser.</summary>
    public Func<OneDriveAuthentication, OneDriveAccessMode, CancellationToken, Task<OneDriveAccount>> BrowserSignIn { get; init; } =
        (authentication, mode, cancellationToken) => authentication.SignInWithBrowserAsync(mode, cancellationToken);

    public OneDriveConnectionStore Connections(ApplicationPaths paths) => new(paths.OneDriveDirectory);

    public Task<OneDriveAuthentication> AuthenticateAsync(ApplicationPaths paths, string clientId, CancellationToken cancellationToken) =>
        OneDriveAuthentication.CreateAsync(clientId, TokenCache(paths.OneDriveDirectory), AuthenticationOptions, cancellationToken);

    public OneDriveStorage Storage(HttpClient http, IOneDriveAccessTokenSource tokens, ApplicationPaths paths,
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
