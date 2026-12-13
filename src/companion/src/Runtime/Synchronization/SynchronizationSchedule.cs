namespace ArtisanLogbook.Runtime;

/// <summary>
/// Time source of the synchronization scheduler. Waits use absolute deadlines, so a test clock that advances before a
/// wait is registered can never strand it.
/// </summary>
internal abstract class SynchronizationClock
{
    public abstract DateTimeOffset Now { get; }

    public abstract Task WaitUntilAsync(DateTimeOffset deadline, CancellationToken cancellationToken);
}

internal sealed class SystemSynchronizationClock(TimeProvider time) : SynchronizationClock
{
    public override DateTimeOffset Now => time.GetUtcNow();

    public override async Task WaitUntilAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        for (TimeSpan remaining = deadline - Now; remaining > TimeSpan.Zero; remaining = deadline - Now)
            await Task.Delay(remaining, time, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Scheduling and retry constants; product defaults, not protocol requirements.</summary>
internal sealed record SynchronizationSchedulePolicy
{
    /// <summary>Delay of the first cycle after the host started, so startup work and first imports settle first.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Quiet period after a local-change trigger, coalescing bursts of imports into one cycle.</summary>
    public TimeSpan TriggerDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Minimum time between the end of one cycle and the start of the next.</summary>
    public TimeSpan MinimumSpacing { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BackoffCap { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Minimum delay before retrying after a failure that needs intervention (the interval if longer).</summary>
    public TimeSpan InterventionRetry { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How often an intervention hold checks locally whether the destination configuration changed.</summary>
    public TimeSpan ConfigurationPoll { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Pure scheduling state: one periodic deadline, one coalesced pending trigger, one coalesced explicit request and one
/// not-before deadline that triggers and requests can never bypass. Not thread-safe; the worker serializes access.
/// </summary>
internal sealed class SynchronizationSchedule(SynchronizationSchedulePolicy policy, TimeSpan interval)
{
    private TimeSpan _interval = interval;
    private DateTimeOffset _periodicDue;
    private DateTimeOffset _notBefore;
    private DateTimeOffset _spacedUntil;
    private DateTimeOffset? _requested;
    private DateTimeOffset? _requestedNow;
    private DateTimeOffset? _lastSuccess;

    public int ConsecutiveFailures { get; private set; }

    /// <summary>True while waiting out a failure that requires intervention.</summary>
    public bool Held { get; private set; }

    public bool Pending => _requested is not null || _requestedNow is not null;

    /// <summary>The deadline a provider required (Retry-After) for the current backoff, when it stated one.</summary>
    public DateTimeOffset? RequiredUntil { get; private set; }

    public DateTimeOffset NextAttempt
    {
        get
        {
            DateTimeOffset due = _requested is { } requested && requested + policy.TriggerDelay < _periodicDue
                ? requested + policy.TriggerDelay
                : _periodicDue;
            if (_requestedNow is { } now && now < due)
                due = now;
            return due < _notBefore ? _notBefore : due;
        }
    }

    public void Start(DateTimeOffset now)
    {
        _periodicDue = now + policy.InitialDelay;
        _notBefore = now;
    }

    /// <summary>Records a local change; repeated requests coalesce into the earliest pending one.</summary>
    public void Request(DateTimeOffset now) => _requested ??= now;

    /// <summary>
    /// Records an explicit request to synchronize without the trigger delay; repeated requests coalesce. Spacing,
    /// backoff, provider deadlines and holds still apply through the not-before deadline.
    /// </summary>
    public void RequestNow(DateTimeOffset now) => _requestedNow ??= now;

    /// <summary>A cycle starts and serves every request made so far; later requests stay pending.</summary>
    public void Begin()
    {
        _requested = null;
        _requestedNow = null;
    }

    public void Succeeded(DateTimeOffset now)
    {
        ConsecutiveFailures = 0;
        Held = false;
        RequiredUntil = null;
        _lastSuccess = now;
        _periodicDue = now + _interval;
        _notBefore = _spacedUntil = now + policy.MinimumSpacing;
    }

    /// <summary>Exponential backoff that never shortens a delay the destination required.</summary>
    public TimeSpan Retry(DateTimeOffset now, TimeSpan? requiredDelay)
    {
        ConsecutiveFailures++;
        Held = false;
        double factor = Math.Pow(2, Math.Min(ConsecutiveFailures - 1, 20));
        TimeSpan delay = TimeSpan.FromTicks((long)Math.Min(policy.BackoffCap.Ticks, policy.BackoffBase.Ticks * factor));
        if (requiredDelay is { } required && required > delay)
            delay = required;
        if (delay < policy.MinimumSpacing)
            delay = policy.MinimumSpacing;
        RequiredUntil = requiredDelay is { } stated ? now + stated : null;
        _spacedUntil = now + policy.MinimumSpacing;
        _notBefore = now + delay;
        _periodicDue = _notBefore;
        return delay;
    }

    /// <summary>Waits out a failure retrying cannot fix, at most once per intervention period.</summary>
    public void Hold(DateTimeOffset now)
    {
        ConsecutiveFailures++;
        Held = true;
        RequiredUntil = null;
        _spacedUntil = now + policy.MinimumSpacing;
        _notBefore = now + (_interval > policy.InterventionRetry ? _interval : policy.InterventionRetry);
        _periodicDue = _notBefore;
    }

    /// <summary>The destination configuration changed during a hold; the next cycle starts after the trigger delay.</summary>
    public void Release(DateTimeOffset now)
    {
        Held = false;
        _notBefore = now;
        _periodicDue = now + policy.TriggerDelay;
    }

    /// <summary>
    /// A cycle was cancelled because the configuration changed. Its outcome says nothing about the new configuration, so
    /// failures, holds and backoff are left as they are; only minimum spacing applies from its end.
    /// </summary>
    public void Superseded(DateTimeOffset now)
    {
        _spacedUntil = now + policy.MinimumSpacing;
        if (_notBefore < _spacedUntil)
            _notBefore = _spacedUntil;
        if (_periodicDue < _notBefore)
            _periodicDue = _notBefore;
    }

    /// <summary>
    /// Applies a provider deadline that an attempt for this destination reported after it was superseded, so a newer
    /// configuration for the same destination can never start before it.
    /// </summary>
    public void Require(DateTimeOffset until)
    {
        if (RequiredUntil is not { } required || until > required)
            RequiredUntil = until;
        if (_notBefore < until)
            _notBefore = until;
        if (_periodicDue < _notBefore)
            _periodicDue = _notBefore;
    }

    /// <summary>
    /// The destination changed: failures, backoff and holds of the previous destination no longer apply. Minimum
    /// spacing still does, and so does a provider deadline the caller keeps because the destination is the same one.
    /// </summary>
    public void Reset(DateTimeOffset now, DateTimeOffset? keepUntil)
    {
        ConsecutiveFailures = 0;
        Held = false;
        RequiredUntil = keepUntil > now ? keepUntil : null;
        _lastSuccess = null;
        _notBefore = _spacedUntil > now ? _spacedUntil : now;
        if (RequiredUntil is { } required && required > _notBefore)
            _notBefore = required;
        _periodicDue = now + policy.TriggerDelay;
    }

    /// <summary>A new interval re-anchors the periodic deadline on the last success; backoff and holds are unaffected.</summary>
    public void ChangeInterval(TimeSpan value)
    {
        _interval = value;
        if (!Held && ConsecutiveFailures == 0 && _lastSuccess is { } success)
            _periodicDue = success + value;
    }
}
