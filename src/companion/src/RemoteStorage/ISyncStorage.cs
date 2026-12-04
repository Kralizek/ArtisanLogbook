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

/// <summary>The storage location is unavailable, inaccessible or failed transiently. Retrying later is safe.</summary>
public sealed class StorageUnavailableException : IOException
{
    public StorageUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
