using ArtisanLogbook.Synchronization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Runtime;

/// <summary>
/// C10 hosted scheduler for automatic synchronization. It owns timing, admission, retry and status only; each cycle is
/// one C08 <see cref="SynchronizationService.SynchronizeAsync"/> call against the host-owned C03 store, holding an
/// admission lease for the whole attempt. C08 keeps checkpoints, prepared publications and conflict handling.
/// Each cycle takes the C08 state lock before it reads the connection or authenticates, so a sign-in or sign-out
/// (which holds the same lock) can never interleave with it. An unexpected failure outside a cycle stops the worker
/// permanently and visibly (<see cref="SynchronizationState.Faulted"/>); it is never restarted in a loop.
/// </summary>
internal sealed class SynchronizationWorker(
    CompanionRuntimeConfiguration configuration,
    ApplicationPaths paths,
    IServiceProvider services,
    CompanionWorkAdmission admission,
    HistoryChangeSignal changes,
    SynchronizationDestinations destinations,
    SynchronizationRuntimeStatus status,
    SynchronizationClock clock,
    SynchronizationSchedulePolicy policy,
    IHostApplicationLifetime lifetime,
    ILogger<SynchronizationWorker> logger) : IHostedService, IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly EffectiveSynchronizationSettings _settings = configuration.Synchronization;
    private SynchronizationSchedule? _schedule;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenRegistration _started;
    private CancellationTokenRegistration _stoppingRegistration;
    private Task _loop = Task.CompletedTask;
    private bool _accepting;
    private string? _heldStamp;
    private SynchronizationProblem _reported;
    private int _reportedIssues;

    private bool Enabled => _settings.Enabled;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        status.Update(_ => new SynchronizationRuntimeSnapshot
        {
            State = !Enabled ? SynchronizationState.Disabled
                : _settings.Provider is null ? SynchronizationState.ConfigurationRequired
                : SynchronizationState.Waiting,
            Enabled = Enabled,
            Provider = _settings.Provider,
            Source = _settings.Source,
            Interval = TimeSpan.FromSeconds(_settings.IntervalSeconds),
            Problem = Enabled && _settings.Provider is null ? SynchronizationProblem.ConfigurationRequired : SynchronizationProblem.None
        });
        _started = lifetime.ApplicationStarted.Register(Begin);
        _stoppingRegistration = lifetime.ApplicationStopping.Register(BeginStopping);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginStopping();
        try
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Automatic synchronization did not stop within the shutdown timeout.");
            throw;
        }
    }

    private void Begin()
    {
        if (!Enabled)
        {
            logger.LogInformation(CompanionEvents.SynchronizationPreference, "Automatic synchronization: off");
            return;
        }
        EffectiveSynchronizationSettings settings = _settings;
        if (settings.Provider is null)
        {
            // Startup-only configuration: a destination chosen later needs a restart, so nothing is scheduled.
            logger.LogWarning(CompanionEvents.SynchronizationProblem,
                "Automatic synchronization is enabled without a destination. Run 'artisanlogbook sync onedrive login' " +
                "or 'artisanlogbook sync directory enable <PATH>', then restart serve.");
            return;
        }
        logger.LogInformation(CompanionEvents.SynchronizationPreference,
            "Automatic synchronization: on ({SynchronizationProvider}, every {SynchronizationIntervalSeconds} seconds)",
            ProviderName(settings.Provider), settings.IntervalSeconds);
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return;
            _schedule = new(policy, TimeSpan.FromSeconds(settings.IntervalSeconds));
            _schedule.Start(clock.Now);
            _accepting = true;
            changes.Changed += OnHistoryChanged;
            _loop = Task.Run(() => RunAsync(settings, _stopping.Token));
        }
    }

    private void BeginStopping()
    {
        bool wasEnabled;
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return;
            wasEnabled = _accepting;
            _accepting = false;
            changes.Changed -= OnHistoryChanged;
            _stopping.Cancel();
        }
        if (wasEnabled)
            status.Update(current => current with { State = SynchronizationState.Stopping, NextAttemptAt = null });
    }

    private void OnHistoryChanged()
    {
        lock (_gate)
        {
            if (!_accepting || _schedule is null)
                return;
            _schedule.Request(clock.Now);
            _wake.TrySetResult();
        }
        logger.LogDebug("Local history changed; a synchronization cycle is pending.");
    }

    private async Task RunAsync(EffectiveSynchronizationSettings settings, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                DateTimeOffset next;
                Task wake;
                bool held;
                lock (_gate)
                {
                    if (_wake.Task.IsCompleted)
                        _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    wake = _wake.Task;
                    next = _schedule!.NextAttempt;
                    held = _schedule.Held;
                }
                DateTimeOffset now = clock.Now;
                if (now < next)
                {
                    status.Update(current => current with { NextAttemptAt = next });
                    DateTimeOffset until = held && now + policy.ConfigurationPoll < next ? now + policy.ConfigurationPoll : next;
                    using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        Task delay = clock.WaitUntilAsync(until, wait.Token);
                        await Task.WhenAny(delay, wake).ConfigureAwait(false);
                        await wait.CancelAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        // A failed wait faults the worker rather than spinning the loop.
                        if (delay.IsFaulted)
                            await delay.ConfigureAwait(false);
                    }
                    if (held && !string.Equals(destinations.Stamp(settings), _heldStamp, StringComparison.Ordinal))
                    {
                        lock (_gate)
                            _schedule.Release(clock.Now);
                        logger.LogDebug("The synchronization destination configuration changed; retrying.");
                    }
                    continue;
                }
                await CycleAsync(settings, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Fault(exception, token);
        }
    }

    /// <summary>
    /// The scheduler itself failed. Stop accepting triggers, release the history-change subscription and report a
    /// terminal state with no next attempt; local imports and queries continue. Only the exception type is logged,
    /// because messages may carry paths or request details.
    /// </summary>
    private void Fault(Exception exception, CancellationToken token)
    {
        lock (_gate)
        {
            _accepting = false;
            changes.Changed -= OnHistoryChanged;
        }
        logger.LogError(CompanionEvents.SynchronizationProblem,
            "Automatic synchronization stopped unexpectedly ({ExceptionType}) and will not run again until serve is " +
            "restarted. Local imports and queries continue; restart serve, and report the problem if it recurs.",
            exception.GetType().Name);
        status.Update(current => current with
        {
            State = token.IsCancellationRequested ? SynchronizationState.Stopping : SynchronizationState.Faulted,
            Problem = SynchronizationProblem.Unexpected,
            NextAttemptAt = null
        });
    }

    private async Task CycleAsync(EffectiveSynchronizationSettings settings, CancellationToken token)
    {
        lock (_gate)
            _schedule!.Begin();
        DateTimeOffset started = clock.Now;
        status.Update(current => current with
        {
            State = SynchronizationState.Running,
            LastAttemptAt = started,
            NextAttemptAt = null
        });
        token.ThrowIfCancellationRequested();
        IDisposable lease;
        try
        {
            lease = admission.Admit();
        }
        catch (InvalidOperationException exception)
        {
            throw new OperationCanceledException("The Companion is no longer accepting work.", exception, token);
        }

        Attempt attempt;
        string stamp;
        using (lease)
        {
            SynchronizationStateLock? held = null;
            try
            {
                // The connection is read, authenticated and used under the lock that sign-in and sign-out also hold.
                held = SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
            }
            catch (SynchronizationBusyException)
            {
            }
            stamp = destinations.Stamp(settings);
            if (held is null)
                attempt = new(SynchronizationProblem.Busy, null,
                    "Another synchronization or connection change holds the synchronization lock.");
            else
                using (held)
                    attempt = await AttemptAsync(settings, held, token).ConfigureAwait(false);
        }
        Complete(attempt, stamp);
    }

    private async Task<Attempt> AttemptAsync(EffectiveSynchronizationSettings settings, SynchronizationStateLock held,
        CancellationToken token)
    {
        try
        {
            using SynchronizationDestination destination = await destinations
                .OpenAsync(settings, configuration.DatabasePath, token).ConfigureAwait(false);
            SyncSummary summary = await new SynchronizationService(services.GetRequiredService<Store>(), destination.Storage,
                destination.Location, paths.SynchronizationDirectory, new SynchronizationOptions
                {
                    TargetBatchBytes = settings.TargetBatchMebibytes * 1024L * 1024L
                }).SynchronizeAsync(held, token).ConfigureAwait(false);
            return summary.Outcome == SyncOutcome.StorageUnavailable
                ? new(ProblemOf(summary.Failure?.Kind), summary.Failure?.RetryAfter, summary.Error, summary)
                : new(SynchronizationProblem.None, null, null, summary);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (SynchronizationDestinationException exception)
        {
            return new(exception.Problem, null, exception.Message);
        }
        catch (InvalidDataException exception)
        {
            return new(SynchronizationProblem.RemoteRejected, null, exception.Message);
        }
        catch (Exception exception)
        {
            logger.LogDebug("Synchronization cycle failed with {ExceptionType}.", exception.GetType().FullName);
            return new(SynchronizationProblem.Unexpected, null, exception.GetType().Name,
                Permanent: exception is InvalidOperationException);
        }
    }

    private void Complete(Attempt attempt, string stamp)
    {
        DateTimeOffset now = clock.Now;
        SynchronizationState state;
        TimeSpan? delay = null;
        DateTimeOffset next;
        int failures;
        lock (_gate)
        {
            SynchronizationSchedule schedule = _schedule!;
            if (attempt.Problem == SynchronizationProblem.None)
            {
                schedule.Succeeded(now);
                state = attempt.Summary!.Outcome == SyncOutcome.CompletedWithIssues
                    ? SynchronizationState.CompletedWithIssues
                    : SynchronizationState.Waiting;
            }
            else if (IsTransient(attempt))
            {
                delay = schedule.Retry(now, attempt.RetryAfter);
                state = SynchronizationState.Backoff;
            }
            else
            {
                schedule.Hold(now);
                _heldStamp = stamp;
                state = attempt.Problem switch
                {
                    SynchronizationProblem.AuthenticationRequired => SynchronizationState.AuthenticationRequired,
                    SynchronizationProblem.ConfigurationRequired => SynchronizationState.ConfigurationRequired,
                    _ => SynchronizationState.InterventionRequired
                };
            }
            next = schedule.NextAttempt;
            failures = schedule.ConsecutiveFailures;
        }

        status.Update(current => current with
        {
            State = _stopping.IsCancellationRequested ? SynchronizationState.Stopping : state,
            LastSuccessAt = attempt.Problem == SynchronizationProblem.None ? now : current.LastSuccessAt,
            NextAttemptAt = _stopping.IsCancellationRequested ? null : next,
            LastSummary = attempt.Summary ?? current.LastSummary,
            Problem = attempt.Problem,
            ConsecutiveFailures = failures,
            Attempts = current.Attempts + 1
        });
        Report(attempt, delay, next);
    }

    private static bool IsTransient(Attempt attempt) => !attempt.Permanent && attempt.Problem is SynchronizationProblem.Network
        or SynchronizationProblem.Throttled or SynchronizationProblem.Server or SynchronizationProblem.Unavailable
        or SynchronizationProblem.ConfigurationChanged or SynchronizationProblem.Busy or SynchronizationProblem.Unexpected;

    private static SynchronizationProblem ProblemOf(SyncFailureKind? kind) => kind switch
    {
        SyncFailureKind.Network => SynchronizationProblem.Network,
        SyncFailureKind.Throttled => SynchronizationProblem.Throttled,
        SyncFailureKind.Server => SynchronizationProblem.Server,
        SyncFailureKind.AuthenticationRequired => SynchronizationProblem.AuthenticationRequired,
        SyncFailureKind.PermissionDenied => SynchronizationProblem.PermissionDenied,
        SyncFailureKind.QuotaExceeded => SynchronizationProblem.QuotaExceeded,
        SyncFailureKind.RootUnavailable => SynchronizationProblem.RootUnavailable,
        SyncFailureKind.Integrity => SynchronizationProblem.Integrity,
        SyncFailureKind.ConfigurationChanged => SynchronizationProblem.ConfigurationChanged,
        SyncFailureKind.NamespaceUnavailable => SynchronizationProblem.NamespaceUnavailable,
        SyncFailureKind.Rejected => SynchronizationProblem.RequestRejected,
        _ => SynchronizationProblem.Unavailable
    };

    private void Report(Attempt attempt, TimeSpan? delay, DateTimeOffset next)
    {
        SynchronizationProblem previous = _reported;
        _reported = attempt.Problem;
        if (attempt.Problem == SynchronizationProblem.None)
        {
            SyncSummary summary = attempt.Summary!;
            if (previous != SynchronizationProblem.None)
                logger.LogInformation(CompanionEvents.SynchronizationResumed, "Automatic synchronization resumed.");
            if (summary.PublishedChanges > 0 || summary.ImportedCanonicalChanges > 0)
                logger.LogInformation(CompanionEvents.SynchronizationCompleted,
                    "Synchronized: published {PublishedChanges} changes in {PublishedBatches} batches; imported " +
                    "{ImportedChanges} canonical changes from {ImportedBatches} batches.",
                    summary.PublishedChanges, summary.PublishedBatches, summary.ImportedCanonicalChanges, summary.ImportedBatches);
            else
                logger.LogDebug(CompanionEvents.SynchronizationCompleted, "Synchronization completed; nothing to exchange.");
            int issues = summary.Issues.Count;
            if (issues != _reportedIssues && issues > 0)
                logger.LogWarning(CompanionEvents.SynchronizationProblem,
                    "Synchronization completed with {IssueCount} blocked remote stream(s); see 'artisanlogbook sync status'.", issues);
            _reportedIssues = issues;
            return;
        }

        if (attempt.Detail is not null)
            logger.LogDebug("Synchronization problem {SynchronizationProblem}: {Detail}", attempt.Problem, attempt.Detail);
        if (attempt.Problem == previous || attempt.Problem == SynchronizationProblem.ConfigurationChanged)
        {
            logger.LogDebug("Synchronization still unavailable ({SynchronizationProblem}); next attempt at {NextAttempt:u}.",
                attempt.Problem, next);
            return;
        }
        if (delay is { } retry)
        {
            logger.LogWarning(CompanionEvents.SynchronizationProblem,
                "Synchronization unavailable ({SynchronizationProblem}); retrying in {RetrySeconds} seconds. Local imports continue.",
                Code(attempt.Problem), (int)Math.Ceiling(retry.TotalSeconds));
            return;
        }
        logger.LogWarning(CompanionEvents.SynchronizationProblem, "Synchronization paused ({SynchronizationProblem}): {Action}",
            Code(attempt.Problem), Action(attempt));
    }

    private static string Action(Attempt attempt) => attempt.Problem switch
    {
        SynchronizationProblem.ConfigurationRequired => attempt.Detail!,
        SynchronizationProblem.AuthenticationRequired =>
            "OneDrive sign-in is required. Run 'artisanlogbook sync onedrive login'; synchronization resumes automatically afterwards.",
        SynchronizationProblem.PermissionDenied =>
            "the synchronization location refused access. Check its permissions; the next attempt is in an hour.",
        SynchronizationProblem.QuotaExceeded =>
            "the synchronization location is full. Free space; the next attempt is in an hour.",
        SynchronizationProblem.RootUnavailable =>
            "the synchronization location is missing or differs from the connected one. Check that it is available; " +
            "the next attempt is in an hour, or restart serve.",
        SynchronizationProblem.NamespaceUnavailable =>
            "the previously used location has no namespace marker; it may be unmounted or still syncing. It is never " +
            "reinitialized automatically; see docs/companion/synchronization.md.",
        SynchronizationProblem.Integrity =>
            "stored synchronization content failed integrity verification. See 'artisanlogbook sync status'.",
        SynchronizationProblem.RemoteRejected => "the location is not a supported synchronization location.",
        SynchronizationProblem.RequestRejected =>
            "the storage service permanently rejected a synchronization request; repeating it will not help. Run " +
            "'artisanlogbook sync onedrive diagnose' and report the result. The next attempt is in an hour, or after " +
            "signing in again.",
        _ => "an unexpected error occurred; run serve with --verbose for details. The next attempt is in an hour."
    };

    private static string Code(SynchronizationProblem problem) => problem switch
    {
        SynchronizationProblem.ConfigurationRequired => "configuration-required",
        SynchronizationProblem.AuthenticationRequired => "authentication-required",
        SynchronizationProblem.PermissionDenied => "permission-denied",
        SynchronizationProblem.QuotaExceeded => "quota-exceeded",
        SynchronizationProblem.RootUnavailable => "root-unavailable",
        SynchronizationProblem.NamespaceUnavailable => "namespace-unavailable",
        SynchronizationProblem.RemoteRejected => "remote-rejected",
        SynchronizationProblem.RequestRejected => "request-rejected",
        SynchronizationProblem.ConfigurationChanged => "configuration-changed",
        _ => problem.ToString().ToLowerInvariant()
    };

    private static string ProviderName(SynchronizationProvider? provider) => provider switch
    {
        SynchronizationProvider.OneDrive => "OneDrive",
        SynchronizationProvider.Directory => "shared directory",
        _ => "no destination"
    };

    public void Dispose()
    {
        BeginStopping();
        _started.Dispose();
        _stoppingRegistration.Dispose();
        if (_loop.IsCompleted)
            _stopping.Dispose();
    }

    private sealed record Attempt(
        SynchronizationProblem Problem, TimeSpan? RetryAfter, string? Detail, SyncSummary? Summary = null, bool Permanent = false);
}
