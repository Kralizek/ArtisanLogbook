using Microsoft.Identity.Client;

namespace ArtisanLogbook.RemoteStorage.OneDrive;

/// <summary>Supplies Graph access tokens for one bound account without user interaction.</summary>
public interface IOneDriveAccessTokenSource
{
    /// <summary>
    /// Returns an access token silently, renewing it with the cached refresh token when needed. Throws
    /// <see cref="OneDriveException"/> (for example <see cref="OneDriveFailure.AuthenticationRequired"/>); it never
    /// starts an interactive sign-in.
    /// </summary>
    Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken);
}

/// <summary>A signed-in Microsoft account. <see cref="AccountId"/> is the stable MSAL home account identifier.</summary>
public sealed record OneDriveAccount(string AccountId, string? Username);

public sealed record OneDriveAuthenticationOptions
{
    /// <summary>Personal Microsoft accounts only.</summary>
    public const string ConsumersAuthority = "https://login.microsoftonline.com/consumers";

    /// <summary>Loopback redirect URI for system-browser sign-in; register it as a "Mobile and desktop" redirect.</summary>
    public const string LoopbackRedirectUri = "http://localhost";

    public string Authority { get; init; } = ConsumersAuthority;

    /// <summary>Test seam for the identity endpoint; production uses MSAL's default HTTP stack.</summary>
    public IMsalHttpClientFactory? HttpClientFactory { get; init; }
}

/// <summary>
/// MSAL public-client authentication for Microsoft Graph with the delegated <c>Files.ReadWrite.AppFolder</c>
/// permission. Interactive sign-in (device code or system browser with PKCE) only happens when explicitly requested;
/// synchronization acquires tokens silently for a bound account and never selects a cached account implicitly.
/// </summary>
public sealed class OneDriveAuthentication
{
    /// <summary>The only Graph permission requested. MSAL adds the OpenID scopes and offline_access itself.</summary>
    public static readonly IReadOnlyList<string> Scopes = ["Files.ReadWrite.AppFolder"];

    private readonly IPublicClientApplication _application;

    private OneDriveAuthentication(string clientId, IPublicClientApplication application)
    {
        ClientId = clientId;
        _application = application;
    }

    public string ClientId { get; }

    /// <summary>Creates the public client and attaches the token cache. Fails if the cache cannot be secured.</summary>
    public static async Task<OneDriveAuthentication> CreateAsync(string clientId, IOneDriveTokenCache cache,
        OneDriveAuthenticationOptions? options, CancellationToken cancellationToken)
    {
        if (!OneDriveConnection.IsValidClientId(clientId))
            throw new ArgumentException("The application (client) ID must be a GUID.", nameof(clientId));
        ArgumentNullException.ThrowIfNull(cache);
        options ??= new();
        PublicClientApplicationBuilder builder = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(options.Authority)
            .WithRedirectUri(OneDriveAuthenticationOptions.LoopbackRedirectUri)
            .WithClientName("ArtisanLogbook.Companion");
        if (options.HttpClientFactory is not null)
            builder = builder.WithHttpClientFactory(options.HttpClientFactory).WithInstanceDiscovery(false);
        IPublicClientApplication application = builder.Build();
        await cache.RegisterAsync(application.UserTokenCache, cancellationToken).ConfigureAwait(false);
        return new(clientId, application);
    }

    /// <summary>Signs in with the device-code flow; <paramref name="prompt"/> shows the verification instructions.</summary>
    public async Task<OneDriveAccount> SignInWithDeviceCodeAsync(Func<string, CancellationToken, Task> prompt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        AuthenticationResult result = await Interactive(() => _application
            .AcquireTokenWithDeviceCode(Scopes, code => prompt(code.Message, cancellationToken))
            .ExecuteAsync(cancellationToken)).ConfigureAwait(false);
        return Account(result.Account);
    }

    /// <summary>Signs in through the system browser using the authorization-code flow with PKCE.</summary>
    public async Task<OneDriveAccount> SignInWithBrowserAsync(CancellationToken cancellationToken)
    {
        AuthenticationResult result = await Interactive(() => _application
            .AcquireTokenInteractive(Scopes)
            .WithUseEmbeddedWebView(false)
            .WithPrompt(Prompt.SelectAccount)
            .ExecuteAsync(cancellationToken)).ConfigureAwait(false);
        return Account(result.Account);
    }

    /// <summary>Accounts present in the token cache for this application.</summary>
    public async Task<IReadOnlyList<OneDriveAccount>> GetCachedAccountsAsync() =>
        [.. (await _application.GetAccountsAsync().ConfigureAwait(false)).Select(Account)];

    /// <summary>A silent token source for exactly one account; a missing account is reported, never substituted.</summary>
    public IOneDriveAccessTokenSource ForAccount(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        return new BoundTokenSource(_application, accountId);
    }

    /// <summary>Removes one account's cached tokens.</summary>
    public async Task<bool> RemoveAccountAsync(string accountId)
    {
        IAccount? account = await _application.GetAccountAsync(accountId).ConfigureAwait(false);
        if (account is null)
            return false;
        await _application.RemoveAsync(account).ConfigureAwait(false);
        return true;
    }

    /// <summary>Removes every cached account of this application; returns how many were removed.</summary>
    public async Task<int> SignOutAsync()
    {
        int removed = 0;
        foreach (IAccount account in await _application.GetAccountsAsync().ConfigureAwait(false))
        {
            await _application.RemoveAsync(account).ConfigureAwait(false);
            removed++;
        }
        return removed;
    }

    private static OneDriveAccount Account(IAccount account) =>
        new(account.HomeAccountId?.Identifier
            ?? throw new OneDriveException(OneDriveFailure.AuthenticationFailed, "The sign-in returned no account identifier."),
            account.Username);

    private static async Task<AuthenticationResult> Interactive(Func<Task<AuthenticationResult>> acquire)
    {
        try
        {
            return await acquire().ConfigureAwait(false);
        }
        catch (MsalException exception) when (exception is not MsalUiRequiredException
            && exception.ErrorCode is MsalError.AuthenticationCanceledError or "authorization_declined" or "access_denied")
        {
            throw new OneDriveException(OneDriveFailure.AuthenticationFailed, "Sign-in was cancelled or declined.", exception)
            { ErrorCode = exception.ErrorCode };
        }
        catch (MsalException exception)
        {
            throw Classify(exception);
        }
    }

    internal static OneDriveException Classify(MsalException exception) => exception switch
    {
        MsalUiRequiredException ui => OneDriveException.SignInRequired(
            ui.Classification is UiRequiredExceptionClassification.None ? ui.ErrorCode : ui.Classification.ToString(), ui, ui.ErrorCode),
        MsalServiceException { StatusCode: 429 or >= 500 } service => new(OneDriveFailure.Network,
            $"The Microsoft identity service is temporarily unavailable ({service.StatusCode}).", service)
        { ErrorCode = service.ErrorCode },
        MsalClientException { ErrorCode: MsalError.RequestTimeout or "network_not_available" } client => new(OneDriveFailure.Network,
            "The Microsoft identity service could not be reached.", client)
        { ErrorCode = client.ErrorCode },
        _ => new(OneDriveFailure.AuthenticationFailed, $"OneDrive authentication failed ({exception.ErrorCode}).", exception)
        { ErrorCode = exception.ErrorCode }
    };

    private sealed class BoundTokenSource(IPublicClientApplication application, string accountId) : IOneDriveAccessTokenSource
    {
        public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
        {
            IAccount? account;
            try
            {
                account = await application.GetAccountAsync(accountId).ConfigureAwait(false);
            }
            catch (MsalException exception)
            {
                throw Classify(exception);
            }
            if (account is null)
                throw OneDriveException.SignInRequired("the connected account has no cached credentials");
            try
            {
                AuthenticationResult result = await application.AcquireTokenSilent(Scopes, account)
                    .WithForceRefresh(forceRefresh)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false);
                return result.AccessToken;
            }
            catch (MsalException exception)
            {
                throw Classify(exception);
            }
            catch (HttpRequestException exception)
            {
                throw new OneDriveException(OneDriveFailure.Network, "The Microsoft identity service could not be reached.", exception);
            }
        }
    }
}
