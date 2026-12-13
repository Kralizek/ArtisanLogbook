using ArtisanLogbook.Synchronization;

namespace ArtisanLogbook.Runtime;

/// <summary>Operational state of automatic synchronization in a serving host.</summary>
public enum SynchronizationState
{
    /// <summary>Automatic synchronization is not enabled; no remote activity happens.</summary>
    Disabled,

    /// <summary>Enabled, but the destination is not usable as configured (for example no OneDrive connection).</summary>
    ConfigurationRequired,

    /// <summary>Idle until the next eligible cycle.</summary>
    Waiting,

    Running,

    /// <summary>A transient failure occurred; the next cycle waits for the backoff deadline.</summary>
    Backoff,

    /// <summary>Credentials are missing, expired or revoked; 'sync onedrive login' is required.</summary>
    AuthenticationRequired,

    /// <summary>The last cycle finished, but some remote streams are blocked by gaps, rejections or conflicts.</summary>
    CompletedWithIssues,

    /// <summary>The last cycle failed in a way retrying cannot fix (permissions, quota, missing namespace, integrity).</summary>
    InterventionRequired,

    /// <summary>
    /// The scheduler stopped after an unexpected internal failure; no further attempt happens until serve restarts.
    /// Local imports and queries are unaffected.
    /// </summary>
    Faulted,

    Stopping
}

/// <summary>Structured cause of the current synchronization problem; never derived from message text.</summary>
public enum SynchronizationProblem
{
    None,
    ConfigurationRequired,
    AuthenticationRequired,
    Network,
    Throttled,
    Server,
    Unavailable,
    PermissionDenied,
    QuotaExceeded,
    RootUnavailable,
    NamespaceUnavailable,
    Integrity,
    ConfigurationChanged,

    /// <summary>Another process (for example a manual 'sync ... run') holds the installation's synchronization lock.</summary>
    Busy,

    /// <summary>The remote location is not a supported synchronization location.</summary>
    RemoteRejected,

    /// <summary>The storage service permanently refused a request it understood (for example HTTP 400).</summary>
    RequestRejected,

    Unexpected
}

/// <summary>
/// Internal runtime view for later C11/C12 integration. Durable progress stays in C08 checkpoints; the summary is
/// only the outcome of the latest attempt. Contains no credentials, URLs, account identifiers or local paths.
/// </summary>
public sealed record SynchronizationRuntimeSnapshot
{
    public SynchronizationState State { get; init; } = SynchronizationState.Disabled;
    public bool Enabled { get; init; }
    public SynchronizationProvider? Provider { get; init; }
    public SynchronizationPreferenceSource Source { get; init; } = SynchronizationPreferenceSource.Default;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(SynchronizationSettings.DefaultIntervalSeconds);
    public DateTimeOffset? LastAttemptAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public SyncSummary? LastSummary { get; init; }
    public SynchronizationProblem Problem { get; init; }
    public int ConsecutiveFailures { get; init; }

    /// <summary>Number of finished attempts (successful or not) since the host started.</summary>
    public long Attempts { get; init; }

    public int? PendingPublications => LastSummary?.PendingPublications;
    public long? UnpublishedChanges => LastSummary?.UnpublishedChanges;
}

/// <summary>Thread-safe holder of the latest <see cref="SynchronizationRuntimeSnapshot"/>.</summary>
public sealed class SynchronizationRuntimeStatus
{
    private readonly object _gate = new();
    private SynchronizationRuntimeSnapshot _current = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SynchronizationRuntimeSnapshot Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    internal void Update(Func<SynchronizationRuntimeSnapshot, SynchronizationRuntimeSnapshot> change)
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            _current = change(_current);
            changed = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Completes when a snapshot satisfies <paramref name="condition"/>; a deterministic signal for callers and tests.</summary>
    public async Task<SynchronizationRuntimeSnapshot> WaitForAsync(
        Func<SynchronizationRuntimeSnapshot, bool> condition, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (condition(_current))
                    return _current;
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
