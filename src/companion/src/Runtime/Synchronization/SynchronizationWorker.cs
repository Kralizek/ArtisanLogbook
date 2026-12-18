using ArtisanLogbook.Synchronization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Runtime;

/// <summary>Result of an explicit request to synchronize now.</summary>
internal enum SynchronizationRunOutcome { Accepted, Disabled, ConfigurationRequired, Faulted, Stopping }

/// <summary>
/// C10 hosted scheduler for automatic synchronization. It owns timing, admission, retry and status only; each cycle is
/// one C08 <see cref="SynchronizationService.SynchronizeAsync"/> call against the host-owned C03 store, holding an
/// admission lease for the whole attempt. C08 keeps checkpoints, prepared publications and conflict handling.
/// Each cycle takes the C08 state lock before it reads the connection or authenticates, so a sign-in or sign-out
/// (which holds the same lock) can never interleave with it. An unexpected failure outside a cycle stops the worker
/// permanently and visibly (<see cref="SynchronizationState.Faulted"/>); it is never restarted in a loop.
/// <para>
/// The configuration is dynamic: saved preferences applied through <see cref="Apply"/> and OneDrive connection changes
/// (reported by <see cref="ConnectionChanged"/> or noticed by a local poll) are resolved with the startup invocation
/// overrides. Disabling or changing the destination cancels an active cycle, whose completion is then recorded as
/// superseded and never overwrites newer state; interval and batch changes let it finish. All state transitions and
/// status publications are serialized by one gate, so the published status always matches the latest configuration.
/// </para>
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
    private const int MaximumRememberedDeadlines = 16;

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private SynchronizationSettings? _saved = configuration.PersistedPreferences?.Synchronization;
    private readonly Dictionary<string, DateTimeOffset> _deadlines = new(StringComparer.Ordinal);
    private string? _connection;
    private long _connectionVersion;
    private EffectiveSynchronizationSettings _settings = configuration.Synchronization;
    private long _generation;
    private SynchronizationSchedule? _schedule;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenRegistration _started;
    private CancellationTokenRegistration _stoppingRegistration;
    private Task _loop = Task.CompletedTask;
    private bool _subscribed;
    private bool _faulted;
    private Cycle? _cycle;
    private SynchronizationState _outcome = SynchronizationState.Waiting;
    private SynchronizationProblem _problem;
    private string? _heldStamp;
    private SynchronizationProblem _reported;
    private int _reportedIssues;

    /// <summary>True once the host is stopping; configuration changes are no longer accepted.</summary>
    public bool Stopping => _stopping.IsCancellationRequested;

    internal Task Completion
    {
        get { lock (_gate) return _loop; }
    }

    public bool DirectoryActive
    {
        get
        {
            lock (_gate)
                return _settings.Enabled && _settings.Provider == SynchronizationProvider.Directory;
        }
    }

    public bool RequiresDirectoryReplacementConfirmation(string directory)
    {
        lock (_gate)
            return _settings.Enabled && _settings.Provider == SynchronizationProvider.Directory &&
                !InstallationDiscovery.PathComparer.Equals(_settings.Directory, directory);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        string? connection = destinations.ConnectionIdentity();
        lock (_gate)
        {
            if (connection is not null == configuration.OneDriveConnected)
                _connection = connection;
            else
                // The connection changed after the configuration was resolved; nothing runs yet, so nothing is superseded.
                Reconfigure(_saved, connection);
            Publish();
        }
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

    /// <summary>
    /// Applies newly saved preferences. Callers persist them first, under the settings mutation gate, so a failed save
    /// never changes the running configuration.
    /// </summary>
    public void Apply(SynchronizationSettings? saved)
    {
        Change change;
        lock (_gate)
            change = Reconfigure(saved, _connection);
        Finish(change);
    }

    /// <summary>Applies only a natively selected path, leaving externally saved preferences pending.</summary>
    public void ApplyDirectory(string directory)
    {
        Change change;
        lock (_gate)
            change = Reconfigure((_saved ?? new()) with { Directory = directory }, _connection);
        Finish(change);
    }

    /// <summary>
    /// Reports that the OneDrive connection was saved or removed, so the effective default and the destination identity
    /// are re-resolved. It reads the connection under the gate so concurrent reports apply in order.
    /// </summary>
    public void ConnectionChanged()
    {
        Change change;
        lock (_gate)
        {
            _connectionVersion++;
            change = Reconfigure(_saved, destinations.ConnectionIdentity());
            // A new connection may resolve an authentication or configuration hold; the loop compares the stamp now.
            _wake.TrySetResult();
        }
        Finish(change);
    }

    /// <summary>Completes a reconfiguration outside the gate: cancellation callbacks may run continuations inline.</summary>
    private void Finish(Change change)
    {
        change.Superseded?.Cancel();
        if (change.Logged is not null)
            LogPreference(change.Logged);
    }

    /// <summary>Requests a cycle as soon as spacing, backoff, provider deadlines and holds allow; requests coalesce.</summary>
    public SynchronizationRunOutcome RequestRun()
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return SynchronizationRunOutcome.Stopping;
            if (_faulted)
                return SynchronizationRunOutcome.Faulted;
            if (!_settings.Enabled)
                return SynchronizationRunOutcome.Disabled;
            if (_settings.Provider is null)
                return SynchronizationRunOutcome.ConfigurationRequired;
            EnsureSchedule().RequestNow(clock.Now);
            _wake.TrySetResult();
            Publish();
        }
        logger.LogDebug("A synchronization cycle was requested.");
        return SynchronizationRunOutcome.Accepted;
    }

    private void Begin()
    {
        EffectiveSynchronizationSettings settings;
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return;
            settings = _settings;
            if (Active(settings))
                EnsureSchedule();
            changes.Changed += OnHistoryChanged;
            _subscribed = true;
            Publish();
            _loop = Task.Run(() => RunAsync(_stopping.Token));
        }
        LogPreference(settings);
    }

    private void LogPreference(EffectiveSynchronizationSettings settings)
    {
        if (!settings.Enabled)
            logger.LogInformation(CompanionEvents.SynchronizationPreference, "Automatic synchronization: {SynchronizationEnabled}", "off");
        else if (settings.Provider is null)
            logger.LogWarning(CompanionEvents.SynchronizationProblem,
                "Automatic synchronization is enabled without a destination. Connect OneDrive (through the Companion or " +
                "'artisanlogbook sync onedrive login'; picked up without a restart), or run 'artisanlogbook sync directory " +
                "enable <PATH>' and restart serve.");
        else
            logger.LogInformation(CompanionEvents.SynchronizationPreference,
                "Automatic synchronization: {SynchronizationEnabled} ({SynchronizationProvider}, every {SynchronizationIntervalSeconds} seconds)",
                "on", ProviderName(settings.Provider), settings.IntervalSeconds);
    }

    private static bool Active(EffectiveSynchronizationSettings settings) => settings.Enabled && settings.Provider is not null;

    /// <summary>
    /// The private scheduling identity of a destination: the directory, or the hashed OneDrive location binding. Failures,
    /// holds, provider deadlines and progress belong to it. It is kept in memory only and never logged or exposed.
    /// </summary>
    private static string? Destination(EffectiveSynchronizationSettings settings, string? connection) => settings.Provider switch
    {
        SynchronizationProvider.Directory => $"directory:{settings.Directory}",
        SynchronizationProvider.OneDrive => $"onedrive:{connection ?? "none"}",
        _ => null
    };

    /// <summary>
    /// Remembers a provider deadline for a destination, so switching away and back, disabling and re-enabling, or a
    /// superseded attempt cannot bypass it. Expired entries are dropped and the map is bounded.
    /// </summary>
    private void RememberDeadline(string destination, DateTimeOffset until, DateTimeOffset now)
    {
        foreach (string expired in _deadlines.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
            _deadlines.Remove(expired);
        if (until <= now)
            return;
        if (_deadlines.TryGetValue(destination, out DateTimeOffset existing) && existing >= until)
            return;
        _deadlines[destination] = until;
        if (_deadlines.Count > MaximumRememberedDeadlines)
            _deadlines.Remove(_deadlines.MinBy(entry => entry.Value).Key);
    }

    private DateTimeOffset? DeadlineFor(string? destination, DateTimeOffset now) =>
        destination is not null && _deadlines.TryGetValue(destination, out DateTimeOffset until) && until > now ? until : null;

    private SynchronizationSchedule EnsureSchedule()
    {
        if (_schedule is null)
        {
            _schedule = new(policy, TimeSpan.FromSeconds(_settings.IntervalSeconds));
            _schedule.Start(clock.Now);
        }
        return _schedule;
    }

    /// <summary>
    /// Resolves and applies a new configuration under the gate. Returns the new effective settings when whether or where
    /// synchronization runs changed (for logging), and the superseded cycle that the caller cancels after the gate.
    /// </summary>
    private Change Reconfigure(SynchronizationSettings? saved, string? connection)
    {
        EffectiveSynchronizationSettings previous = _settings;
        string? previousConnection = _connection;
        EffectiveSynchronizationSettings next = EffectiveSynchronizationSettings.Resolve(saved, connection is not null,
            configuration.InvocationOverrides.Synchronization, configuration.InvocationOverrides.SynchronizationIntervalSeconds);
        string? previousDestination = Destination(previous, previousConnection);
        string? nextDestination = Destination(next, connection);
        bool same = Equals(saved, _saved) && string.Equals(connection, previousConnection, StringComparison.Ordinal);
        _saved = saved;
        _connection = connection;
        if (same && next == previous)
            return default;
        _settings = next;
        _generation++;

        bool destinationChanged = !string.Equals(previousDestination, nextDestination, StringComparison.Ordinal);
        Cycle? superseded = null;
        if (_cycle is { } cycle && (!Active(next) || destinationChanged))
        {
            cycle.Supersede();
            superseded = cycle;
            logger.LogDebug("The synchronization configuration changed during a cycle; cancelling it.");
        }
        DateTimeOffset now = clock.Now;
        if (_schedule is { } schedule)
        {
            if (destinationChanged)
            {
                if (schedule.RequiredUntil is { } until && previousDestination is not null)
                    RememberDeadline(previousDestination, until, now);
                schedule.Reset(now, DeadlineFor(nextDestination, now));
                _outcome = SynchronizationState.Waiting;
                _problem = SynchronizationProblem.None;
                _heldStamp = null;
            }
            if (next.IntervalSeconds != previous.IntervalSeconds)
                schedule.ChangeInterval(TimeSpan.FromSeconds(next.IntervalSeconds));
        }
        if (Active(next) && _subscribed && !_faulted)
            EnsureSchedule();
        Publish(current => destinationChanged ? current with { Progress = null } : current);
        _wake.TrySetResult();
        return new(previous.Enabled != next.Enabled || destinationChanged ? next : null, superseded);
    }

    private readonly record struct Change(EffectiveSynchronizationSettings? Logged, Cycle? Superseded);

    /// <summary>Publishes the runtime status consistently with the current configuration; callers hold the gate.</summary>
    private void Publish(Func<SynchronizationRuntimeSnapshot, SynchronizationRuntimeSnapshot>? change = null)
    {
        EffectiveSynchronizationSettings settings = _settings;
        bool active = Active(settings);
        bool stopping = _stopping.IsCancellationRequested;
        SynchronizationState state = _faulted ? SynchronizationState.Faulted
            : stopping && (active || _cycle is not null) ? SynchronizationState.Stopping
            : _cycle is not null ? SynchronizationState.Running
            : !settings.Enabled ? SynchronizationState.Disabled
            : settings.Provider is null ? SynchronizationState.ConfigurationRequired
            : _outcome;
        SynchronizationProblem problem = _faulted ? SynchronizationProblem.Unexpected
            : !settings.Enabled ? SynchronizationProblem.None
            : settings.Provider is null ? SynchronizationProblem.ConfigurationRequired
            : _problem;
        DateTimeOffset? next = active && !_faulted && !stopping && _cycle is null && _subscribed && _schedule is not null
            ? _schedule.NextAttempt : null;
        status.Update(current => (change?.Invoke(current) ?? current) with
        {
            State = state,
            Problem = problem,
            Enabled = settings.Enabled,
            Provider = settings.Provider,
            Source = settings.Source,
            Interval = TimeSpan.FromSeconds(settings.IntervalSeconds),
            TargetBatchMebibytes = settings.TargetBatchMebibytes,
            EnabledOverridden = configuration.InvocationOverrides.Synchronization.HasValue,
            IntervalOverridden = configuration.InvocationOverrides.SynchronizationIntervalSeconds.HasValue,
            ConfigurationGeneration = _generation,
            NextAttemptAt = next,
            ConsecutiveFailures = _schedule?.ConsecutiveFailures ?? 0
        });
    }

    private void BeginStopping()
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return;
            if (_subscribed)
                changes.Changed -= OnHistoryChanged;
            _subscribed = false;
            _stopping.Cancel();
            Publish();
        }
    }

    private void OnHistoryChanged()
    {
        lock (_gate)
        {
            if (!_subscribed || _faulted || !Active(_settings))
                return;
            EnsureSchedule().Request(clock.Now);
            _wake.TrySetResult();
            Publish();
        }
        logger.LogDebug("Local history changed; a synchronization cycle is pending.");
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                DateTimeOffset? next;
                Task wake;
                bool held;
                lock (_gate)
                {
                    if (_wake.Task.IsCompleted)
                        _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    wake = _wake.Task;
                    next = Active(_settings) ? EnsureSchedule().NextAttempt : null;
                    held = next is not null && _schedule!.Held;
                }
                DateTimeOffset now = clock.Now;
                if (next is { } due && now >= due)
                {
                    await CycleAsync(token).ConfigureAwait(false);
                    continue;
                }
                // Inactive or not yet due: wake for the next attempt, a request, a configuration change, or the poll
                // that notices connection changes made outside this host (for example by the CLI).
                DateTimeOffset until = now + policy.ConfigurationPoll;
                if (next is { } deadline && deadline < until)
                    until = deadline;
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
                RefreshConnection();
                if (held)
                    ReleaseIfReconfigured();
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

    /// <summary>Notices a OneDrive connection saved or removed outside this host; a newer explicit report always wins.</summary>
    private void RefreshConnection()
    {
        long version;
        lock (_gate)
            version = _connectionVersion;
        string? connection = destinations.ConnectionIdentity();
        Change change = default;
        lock (_gate)
            if (version == _connectionVersion && !string.Equals(connection, _connection, StringComparison.Ordinal))
                change = Reconfigure(_saved, connection);
        Finish(change);
    }

    private void ReleaseIfReconfigured()
    {
        EffectiveSynchronizationSettings settings;
        string? held;
        lock (_gate)
        {
            if (_schedule is not { Held: true })
                return;
            settings = _settings;
            held = _heldStamp;
        }
        string stamp = destinations.Stamp(settings);
        lock (_gate)
        {
            if (_schedule is not { Held: true } || settings != _settings || held != _heldStamp
                || string.Equals(stamp, held, StringComparison.Ordinal))
                return;
            _schedule.Release(clock.Now);
            Publish();
        }
        logger.LogDebug("The synchronization destination configuration changed; retrying.");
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
            if (_subscribed)
                changes.Changed -= OnHistoryChanged;
            _subscribed = false;
            _faulted = !token.IsCancellationRequested;
            _cycle = null;
            Publish();
        }
        logger.LogError(CompanionEvents.SynchronizationProblem,
            "Automatic synchronization stopped unexpectedly ({ExceptionType}) and will not run again until serve is " +
            "restarted. Local imports and queries continue; restart serve, and report the problem if it recurs.",
            exception.GetType().Name);
    }

    private async Task CycleAsync(CancellationToken token)
    {
        EffectiveSynchronizationSettings settings;
        Cycle cycle;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            settings = _settings;
            // Eligibility is rechecked at admission: a reconfiguration after the loop read the deadline (a restored
            // provider deadline, for example) must not let this cycle start early.
            if (!Active(settings) || clock.Now < EnsureSchedule().NextAttempt)
                return;
            _schedule!.Begin();
            cycle = _cycle = new(CancellationTokenSource.CreateLinkedTokenSource(token), Destination(settings, _connection));
            DateTimeOffset started = clock.Now;
            Publish(current => current with { LastAttemptAt = started });
        }
        try
        {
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
                    {
                        // A connection saved or removed outside this host since the last poll is applied first, under
                        // the lock, so the attempt never runs against a destination the worker does not know.
                        string? connection = destinations.ConnectionIdentity();
                        Change change = default;
                        lock (_gate)
                            if (!string.Equals(connection, _connection, StringComparison.Ordinal))
                            {
                                _connectionVersion++;
                                change = Reconfigure(_saved, connection);
                            }
                        Finish(change);
                        try
                        {
                            attempt = cycle.Superseded
                                ? new(SynchronizationProblem.None, null, null)
                                : await AttemptAsync(settings, held, cycle.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && cycle.Superseded)
                        {
                            attempt = new(SynchronizationProblem.None, null, null);
                        }
                    }
            }
            Complete(cycle, attempt, stamp);
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_cycle, cycle))
                {
                    _cycle = null;
                    Publish();
                }
            cycle.Dispose();
        }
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
                    TargetBatchBytes = settings.TargetBatchMebibytes * 1024L * 1024L,
                    InitializeStorage = settings.Provider != SynchronizationProvider.Directory
                }).SynchronizeAsync(held, token).ConfigureAwait(false);
            return summary.Outcome == SyncOutcome.StorageUnavailable
                ? new(ProblemOf(summary.Failure?.Kind), summary.Failure?.RetryAfter, summary.Error, summary,
                    Permanent: settings.Provider == SynchronizationProvider.OneDrive
                        && summary.Failure?.Kind is SyncFailureKind.RootUnavailable or SyncFailureKind.NamespaceUnavailable)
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

    private void Complete(Cycle cycle, Attempt attempt, string stamp)
    {
        DateTimeOffset now = clock.Now;
        TimeSpan? delay = null;
        DateTimeOffset next;
        lock (_gate)
        {
            _cycle = null;
            SynchronizationSchedule schedule = _schedule!;
            // A provider deadline belongs to the destination the attempt used, whatever the configuration is now.
            DateTimeOffset? required = now + attempt.RetryAfter;
            if (required is { } until && cycle.Destination is { } destination)
                RememberDeadline(destination, until, now);
            if (cycle.Superseded)
            {
                // The configuration this cycle ran for no longer applies: newer state is never overwritten, but its
                // provider deadline still governs the same destination if it is current again.
                schedule.Superseded(now);
                if (required is { } deadline
                    && string.Equals(cycle.Destination, Destination(_settings, _connection), StringComparison.Ordinal))
                    schedule.Require(deadline);
                Publish(current => current with
                {
                    LastOutcome = SynchronizationAttemptOutcome.Superseded,
                    LastAttemptSummary = null,
                    Attempts = current.Attempts + 1
                });
                logger.LogDebug("A synchronization cycle was superseded by a configuration change.");
                return;
            }
            if (attempt.Problem == SynchronizationProblem.None)
            {
                schedule.Succeeded(now);
                _outcome = attempt.Summary!.Outcome == SyncOutcome.CompletedWithIssues
                    ? SynchronizationState.CompletedWithIssues
                    : SynchronizationState.Waiting;
            }
            else if (IsTransient(attempt))
            {
                delay = schedule.Retry(now, attempt.RetryAfter);
                _outcome = SynchronizationState.Backoff;
            }
            else
            {
                schedule.Hold(now);
                _heldStamp = stamp;
                _outcome = attempt.Problem switch
                {
                    SynchronizationProblem.AuthenticationRequired => SynchronizationState.AuthenticationRequired,
                    SynchronizationProblem.ConfigurationRequired => SynchronizationState.ConfigurationRequired,
                    _ => SynchronizationState.InterventionRequired
                };
            }
            _problem = attempt.Problem;
            next = schedule.NextAttempt;
            bool succeeded = attempt.Problem == SynchronizationProblem.None;
            SyncSummary? summary = attempt.Summary;
            // Operator messages are written before the outcome becomes observable, so a reader that sees the outcome
            // also sees its report.
            Report(attempt, delay, next);
            Publish(current => current with
            {
                LastSuccessAt = succeeded ? now : current.LastSuccessAt,
                LastSummary = summary ?? current.LastSummary,
                LastAttemptSummary = summary,
                LastOutcome = !succeeded ? SynchronizationAttemptOutcome.Failed
                    : summary!.Outcome == SyncOutcome.CompletedWithIssues ? SynchronizationAttemptOutcome.CompletedWithIssues
                    : SynchronizationAttemptOutcome.Completed,
                Progress = succeeded ? new(summary!.PendingPublications, summary.UnpublishedChanges, now) : current.Progress,
                Attempts = current.Attempts + 1
            });
        }
    }

    private static bool IsTransient(Attempt attempt) => !attempt.Permanent && attempt.Problem is SynchronizationProblem.Network
        or SynchronizationProblem.Throttled or SynchronizationProblem.Server or SynchronizationProblem.Unavailable
        or SynchronizationProblem.ConfigurationChanged or SynchronizationProblem.Busy or SynchronizationProblem.Unexpected
        or SynchronizationProblem.RootUnavailable or SynchronizationProblem.NamespaceUnavailable;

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
        SyncFailureKind.InitializationRequired => SynchronizationProblem.InitializationRequired,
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
        SynchronizationProblem.RootUnavailable when attempt.Permanent =>
            "the OneDrive location is unavailable or no longer matches the connected account. Check the connection " +
            "and sign out and sign in again if the location has changed; the next attempt is in an hour.",
        SynchronizationProblem.RootUnavailable =>
            "the synchronization location is missing or unavailable. Check that it is mounted; automatic synchronization " +
            "will retry using bounded backoff.",
        SynchronizationProblem.NamespaceUnavailable when attempt.Permanent =>
            "the previously used OneDrive location has no namespace marker. Check the connection and location before " +
            "reinitializing; the next attempt is in an hour.",
        SynchronizationProblem.NamespaceUnavailable =>
            "the previously used location has no namespace marker; it may be unmounted or still syncing. Automatic " +
            "synchronization will retry using bounded backoff and never reinitialize it; see docs/companion/synchronization.md.",
        SynchronizationProblem.InitializationRequired =>
            "the shared directory has no namespace marker. Confirm the intended destination is mounted, stop serve, " +
            "then run 'artisanlogbook sync directory run <PATH>' to initialize it.",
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
        SynchronizationProblem.InitializationRequired => "initialization-required",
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

    /// <summary>
    /// One running cycle. It is marked superseded under the worker gate, which makes its completion deterministic, and
    /// cancelled afterwards outside the gate so storage access stops cooperatively.
    /// </summary>
    private sealed class Cycle(CancellationTokenSource cancellation, string? destination) : IDisposable
    {
        private readonly object _gate = new();
        private bool _disposed;
        private volatile bool _superseded;

        public CancellationToken Token { get; } = cancellation.Token;

        /// <summary>The private identity of the destination this cycle was admitted for.</summary>
        public string? Destination { get; } = destination;
        public bool Superseded => _superseded;

        public void Supersede() => _superseded = true;

        public void Cancel()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                cancellation.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                cancellation.Dispose();
            }
        }
    }

    private sealed record Attempt(
        SynchronizationProblem Problem, TimeSpan? RetryAfter, string? Detail, SyncSummary? Summary = null, bool Permanent = false);
}
