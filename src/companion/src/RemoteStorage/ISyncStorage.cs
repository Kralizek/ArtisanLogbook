namespace ArtisanLogbook.RemoteStorage;

/// <summary>
/// The transport capabilities synchronization needs from a storage provider: list a folder, read an object and
/// publish an immutable object exactly once. Providers move opaque bytes; they neither interpret nor validate history.
/// </summary>
public interface ISyncStorage
{
    /// <summary>Lists the valid entries of a folder in no particular order; a missing folder is empty.</summary>
    Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken);

    /// <summary>Opens a completed object for reading, or returns <see langword="null"/> when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes the complete content as a new immutable object. An existing object is never replaced; callers must
    /// verify its content themselves when <see cref="PublishOutcome.AlreadyExists"/> is returned. A failure or
    /// cancellation never leaves a partially written object visible under <paramref name="key"/>.
    /// </summary>
    Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken);
}

public enum PublishOutcome
{
    Created,
    AlreadyExists
}

/// <summary>A listed folder entry. Length is the object size, or null for a folder.</summary>
public sealed record StorageEntry(string Name, bool IsFolder, long? Length);

/// <summary>
/// Provider-neutral classification of a storage failure, so callers can choose between retrying and asking for
/// intervention without parsing messages.
/// </summary>
public enum StorageFailureKind
{
    /// <summary>Unavailable for an unclassified, possibly transient reason; retrying later is safe.</summary>
    Unavailable,

    /// <summary>The location could not be reached or a transfer was interrupted.</summary>
    Network,

    /// <summary>The service asked the client to slow down; see <see cref="StorageUnavailableException.RetryAfter"/>.</summary>
    Throttled,

    /// <summary>The service failed after the provider's bounded retries.</summary>
    Server,

    /// <summary>Credentials are missing, expired or revoked; an explicit sign-in is required.</summary>
    AuthenticationRequired,

    /// <summary>The location refused access with the granted permissions.</summary>
    PermissionDenied,

    /// <summary>The location has no space left.</summary>
    QuotaExceeded,

    /// <summary>The configured root of the location is missing or differs from the bound one.</summary>
    RootUnavailable,

    /// <summary>Stored or staged content is inconsistent with what was recorded; it is not repaired automatically.</summary>
    Integrity,

    /// <summary>The location's configuration or credentials changed during the operation; retry with the new one.</summary>
    ConfigurationChanged,

    /// <summary>
    /// The destination permanently refused the operation (for example HTTP 400 or unsupported atomic publication).
    /// Repeating the same operation cannot succeed; it needs a fix or user intervention.
    /// </summary>
    Rejected
}

/// <summary>The storage location is unavailable, inaccessible or failed transiently. Retrying later is safe.</summary>
public sealed class StorageUnavailableException : IOException
{
    public StorageUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public StorageFailureKind Kind { get; init; } = StorageFailureKind.Unavailable;

    /// <summary>The shortest delay the location requires before another attempt, when it stated one.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
