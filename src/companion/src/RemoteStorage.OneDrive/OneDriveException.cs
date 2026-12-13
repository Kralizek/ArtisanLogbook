namespace ArtisanLogbook.RemoteStorage.OneDrive;

public enum OneDriveFailure
{
    /// <summary>No usable session: sign-in expired, consent was revoked or no matching account is cached.</summary>
    AuthenticationRequired,

    /// <summary>The token request failed for a reason other than required interaction.</summary>
    AuthenticationFailed,

    /// <summary>Secure, platform-backed credential storage is unavailable; nothing was persisted.</summary>
    SecureStorageUnavailable,

    /// <summary>Microsoft Graph refused the operation for the signed-in account and granted permissions.</summary>
    PermissionDenied,

    /// <summary>The OneDrive app folder could not be resolved or differs from the connected one.</summary>
    RootUnavailable,

    /// <summary>The service asked the client to slow down for longer than the provider waits.</summary>
    Throttled,

    /// <summary>The request did not reach the service or its response was lost.</summary>
    Network,

    /// <summary>The service failed (5xx) after bounded retries.</summary>
    Server,

    /// <summary>The OneDrive storage quota is exhausted.</summary>
    QuotaExceeded,

    /// <summary>An upload session expired or became invalid and could not be restarted within the retry budget.</summary>
    UploadSessionInvalid,

    /// <summary>The service returned a response the provider does not understand.</summary>
    Protocol,

    /// <summary>
    /// The service refused a request it understood (for example HTTP 400). Repeating the same request cannot succeed,
    /// so it needs a fix or user intervention rather than a retry.
    /// </summary>
    RequestRejected
}

/// <summary>
/// A classified OneDrive or Microsoft Graph failure. Messages contain no tokens, preauthenticated URLs or payloads.
/// <see cref="OneDriveStorage"/> reports these to synchronization as the inner exception of a
/// <see cref="StorageUnavailableException"/>.
/// </summary>
public sealed class OneDriveException(OneDriveFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public OneDriveFailure Failure { get; } = failure;

    /// <summary>The Graph or identity error code when one was returned, for diagnostics.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The delay Microsoft Graph required before another request (Retry-After), when it stated one.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The sanitized failed request, when the failure came from a Microsoft Graph response.</summary>
    public OneDriveRequestDiagnostics? Diagnostics { get; init; }

    internal static OneDriveException SignInRequired(string reason, Exception? inner = null, string? errorCode = null) =>
        new(OneDriveFailure.AuthenticationRequired,
            $"OneDrive sign-in is required ({reason}). Run 'artisanlogbook sync onedrive login' to sign in again.", inner)
        { ErrorCode = errorCode };
}
