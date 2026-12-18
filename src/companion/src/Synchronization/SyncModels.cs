namespace ArtisanLogbook.Synchronization;

public sealed record SynchronizationOptions
{
    /// <summary>Default serialized size a batch aims to stay below; one oversized canonical record is still published.</summary>
    public const long DefaultTargetBatchBytes = 8L * 1024 * 1024;

    public long TargetBatchBytes { get; init; } = DefaultTargetBatchBytes;

    /// <summary>Journal entries read per C03 page; at most <see cref="HistoryStore.HistoryStore.MaximumChangePageSize"/>.</summary>
    public int MaxChangesPerBatch { get; init; } = HistoryStore.HistoryStore.MaximumChangePageSize;

    /// <summary>
    /// Allows creating a namespace marker at a location this installation used before. Without it, a previously used
    /// location without its marker is reported unavailable, so an unmounted share is not silently re-initialized.
    /// </summary>
    public bool ReinitializeStorage { get; init; }

    /// <summary>Allows creating the first marker at a location not previously bound by this installation.</summary>
    public bool InitializeStorage { get; init; } = true;
}

public enum SyncOutcome
{
    /// <summary>All eligible remote batches were imported and all local changes up to the window were published.</summary>
    Completed,

    /// <summary>The cycle finished, but some remote streams are blocked by gaps, rejections or conflicts.</summary>
    CompletedWithIssues,

    /// <summary>Storage was unavailable; recorded progress is durable and the operation can be retried.</summary>
    StorageUnavailable
}

/// <summary>Provider-neutral classification of why a cycle ended with <see cref="SyncOutcome.StorageUnavailable"/>.</summary>
public enum SyncFailureKind
{
    /// <summary>Unclassified unavailability; retrying later is safe.</summary>
    Unavailable,
    Network,
    Throttled,
    Server,
    AuthenticationRequired,
    PermissionDenied,
    QuotaExceeded,
    RootUnavailable,

    /// <summary>Stored or staged content is inconsistent; it is never repaired automatically.</summary>
    Integrity,

    /// <summary>The location's configuration or credentials changed during the cycle.</summary>
    ConfigurationChanged,

    /// <summary>The location permanently refused a request it understood; retrying the same request cannot succeed.</summary>
    Rejected,

    /// <summary>
    /// A previously used location has no namespace marker. Only an explicit reinitialization recovers it; it may also
    /// be an unmounted share or an incomplete cloud download.
    /// </summary>
    NamespaceUnavailable,

    /// <summary>An unbound location has no marker and requires deliberate first initialization.</summary>
    InitializationRequired
}

/// <summary>Structured cause of a storage failure; <see cref="RetryAfter"/> is the minimum delay the location required.</summary>
public sealed record SyncFailure(SyncFailureKind Kind, TimeSpan? RetryAfter = null);

/// <summary>Diagnostics for one remote stream that cannot currently advance. Never contains history payloads.</summary>
public sealed record SyncIssue(Guid RemoteStream, long Sequence, string Kind, string Message, int Attempts);

public static class SyncIssueKinds
{
    public const string Gap = "gap";
    public const string Invalid = "invalid";
    public const string Conflict = "conflict";
    public const string Incomplete = "incomplete";
}

public sealed record SyncCursorSummary(Guid RemoteStream, Guid RemoteDevice, long LastSequence, long LastThroughRevision);

public sealed record SyncSummary
{
    public required SyncOutcome Outcome { get; init; }
    public required Guid DeviceId { get; init; }
    public required Guid NamespaceId { get; init; }
    public required Guid DatabaseId { get; init; }
    public required Guid StreamId { get; init; }
    public int PublishedBatches { get; init; }
    public long PublishedChanges { get; init; }
    public int OversizedBatches { get; init; }
    public int ImportedBatches { get; init; }
    public long ImportedCanonicalChanges { get; init; }
    public long InsertedCrafts { get; init; }
    public long EnrichedCrafts { get; init; }
    public long AlreadyPresentCrafts { get; init; }
    public long InsertedDimensions { get; init; }
    public long EnrichedDimensions { get; init; }
    public int RejectedBatches { get; init; }
    public int ConflictBatches { get; init; }
    public int Gaps { get; init; }
    public int IncompleteRemoteBatches { get; init; }
    public int PendingPublications { get; init; }
    public long PublishedRevision { get; init; }
    public long LocalRevision { get; init; }
    public long UnpublishedChanges => Math.Max(0, LocalRevision - PublishedRevision);
    public IReadOnlyList<SyncCursorSummary> Cursors { get; init; } = [];
    public IReadOnlyList<SyncIssue> Issues { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Error { get; init; }

    /// <summary>Structured cause when <see cref="Outcome"/> is <see cref="SyncOutcome.StorageUnavailable"/>.</summary>
    public SyncFailure? Failure { get; init; }
}

public sealed record SyncStorageBinding(string Location, Guid Namespace);

public sealed record SyncPublicationStatus(
    Guid Namespace, Guid Database, Guid Stream, bool Active, long PublishedRevision, long PublishedBatches,
    bool HasPendingPublication, string? LastError);

public sealed record SyncConsumptionStatus(
    Guid Namespace, Guid Database, Guid RemoteStream, Guid RemoteDevice, Guid RemoteDatabase,
    long LastSequence, long LastThroughRevision);

public sealed record SyncIssueStatus(Guid Namespace, Guid Database, SyncIssue Issue);

public sealed record SyncStatus(
    Guid? DeviceId, IReadOnlyList<SyncStorageBinding> Locations, IReadOnlyList<SyncPublicationStatus> Publications,
    IReadOnlyList<SyncConsumptionStatus> Consumption, IReadOnlyList<SyncIssueStatus> Issues);

/// <summary>Another synchronization is already using this local synchronization state.</summary>
public sealed class SynchronizationBusyException : IOException
{
    public SynchronizationBusyException(Exception? innerException = null)
        : base("Another synchronization is already running for this Companion installation.", innerException)
    {
    }
}
