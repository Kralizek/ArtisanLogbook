using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Synchronization;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Runtime;

public enum OneDriveSignInState { Running, Succeeded, Failed, Cancelled }

/// <summary>The latest sign-in started through the Companion; failures carry a stable code and a fixed message.</summary>
public sealed record OneDriveSignInSnapshot(
    OneDriveSignInState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt = null,
    string? FailureCode = null, string? FailureMessage = null);

public sealed record OneDriveSignInOptions
{
    /// <summary>How long the user has to complete the browser sign-in before it is abandoned.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Runs at most one interactive OneDrive sign-in started through the API, in the background: the HTTP request returns
/// immediately and no history writer is involved. The sign-in holds the installation's synchronization lock (like
/// 'sync onedrive login') from start to finish, so no cycle or other connection change interleaves; it is bounded by
/// <see cref="OneDriveSignInOptions.Timeout"/>, cancellable, and cancelled when the host stops. The authorization mode of
/// an existing connection is kept and new connections use AppFolder; permissions are never escalated automatically.
/// </summary>
internal sealed class OneDriveSignInTracker(
    ApplicationPaths paths,
    OneDriveEnvironment environment,
    SynchronizationWorker worker,
    TimeProvider time,
    OneDriveSignInOptions options,
    ILogger<OneDriveSignInTracker> logger) : IHostedService, IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private OneDriveSignInSnapshot? _current;
    private Running? _running;
    private Task _completion = Task.CompletedTask;
    private bool _disposed;

    public OneDriveSignInSnapshot? Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    internal Task Completion
    {
        get { lock (_gate) return _completion; }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task running;
        lock (_gate)
            running = _running?.Task ?? Task.CompletedTask;
        // Cancelled outside the gate: cancellation callbacks may continue the sign-in inline.
        _stopping.Cancel();
        await running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public OneDriveSignInSnapshot Start()
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested || worker.Stopping)
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Unavailable, "application-stopping",
                    "The Companion is stopping and is not accepting sign-in requests.");
            if (_running is not null)
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "sign-in-running",
                    "A OneDrive sign-in is already in progress.");
            SynchronizationStateLock held;
            try
            {
                held = SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
            }
            catch (SynchronizationBusyException)
            {
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "synchronization-busy",
                    "A synchronization cycle or another OneDrive operation is in progress. Retry in a moment.");
            }
            OneDriveConnection? existing;
            try
            {
                existing = environment.Connections(paths).Load();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                held.Dispose();
                throw new SynchronizationRequestException(SynchronizationRequestFailure.Conflict, "onedrive-connection-unreadable",
                    "The OneDrive connection cannot be read. Use 'artisanlogbook sync onedrive status' on this computer.");
            }
            // An existing connection keeps its application and authorization mode; only the CLI changes either.
            string clientId = OneDriveConnectionOperations.ResolveClientId(
                existing is null ? environment.DefaultClientId : null, existing)!;
            OneDriveAccessMode mode = existing?.AccessMode ?? OneDriveAccessMode.AppFolder;
            CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            CancellationTokenSource timeout = new(options.Timeout, time);
            Running running = new(cancel, timeout, time.GetUtcNow());
            _current = new(OneDriveSignInState.Running, running.StartedAt);
            _running = running;
            running.Task = Task.Run(() => RunAsync(running, held, existing, clientId, mode));
            _completion = running.Task;
            logger.LogInformation(CompanionEvents.SynchronizationPreference,
                "A OneDrive sign-in was started through the Companion API ({AccessMode} authorization).", mode);
            return _current;
        }
    }

    /// <summary>Cancels the running sign-in; returns false when none is running.</summary>
    public bool Cancel()
    {
        Running? running;
        lock (_gate)
        {
            running = _running;
            if (running is null)
                return false;
            running.UserCancelled = true;
        }
        try
        {
            running.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It finished meanwhile.
        }
        return true;
    }

    private async Task RunAsync(Running running, SynchronizationStateLock held, OneDriveConnection? existing,
        string clientId, OneDriveAccessMode mode)
    {
        OneDriveSignInSnapshot result;
        bool connected = false;
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            running.Cancellation.Token, running.Timeout.Token))
        {
            try
            {
                using (held)
                {
                    OneDriveSignInOutcome outcome = await new OneDriveConnectionOperations(paths, environment).SignInAsync(
                        held, existing, clientId, mode, environment.BrowserSignIn, linked.Token).ConfigureAwait(false);
                    connected = outcome.Result == OneDriveSignInResult.Connected;
                    result = connected
                        ? Finished(running, OneDriveSignInState.Succeeded)
                        : Finished(running, OneDriveSignInState.Failed, "different-account",
                            "A different Microsoft account signed in; it was discarded. Disconnect OneDrive first to change accounts.");
                }
            }
            catch (Exception exception) when (linked.IsCancellationRequested)
            {
                logger.LogDebug("The OneDrive sign-in ended after cancellation ({ExceptionType}).", exception.GetType().Name);
                result = running.Timeout.IsCancellationRequested && !running.UserCancelled && !_stopping.IsCancellationRequested
                    ? Finished(running, OneDriveSignInState.Failed, "sign-in-timed-out",
                        "The sign-in was not completed in time. Start it again.")
                    : Finished(running, OneDriveSignInState.Cancelled);
            }
            catch (OneDriveException exception)
            {
                logger.LogWarning(CompanionEvents.SynchronizationProblem, "The OneDrive sign-in failed ({OneDriveFailure}).",
                    exception.Failure);
                (string code, string message) = Classify(exception);
                result = Finished(running, OneDriveSignInState.Failed, code, message);
            }
            catch (Exception exception)
            {
                logger.LogWarning(CompanionEvents.SynchronizationProblem, "The OneDrive sign-in failed ({ExceptionType}).",
                    exception.GetType().Name);
                result = Finished(running, OneDriveSignInState.Failed, "unexpected",
                    "The sign-in failed unexpectedly. Retry, or use 'artisanlogbook sync onedrive login'.");
            }
        }
        // The lock is released before the worker re-resolves its configuration, so an activated cycle can start.
        if (connected)
            worker.ConnectionChanged();
        lock (_gate)
        {
            _current = result;
            _running = null;
        }
        running.Dispose();
    }

    private OneDriveSignInSnapshot Finished(Running running, OneDriveSignInState state, string? code = null, string? message = null) =>
        new(state, running.StartedAt, time.GetUtcNow(), code, message);

    private static (string Code, string Message) Classify(OneDriveException exception) => exception switch
    {
        { Failure: OneDriveFailure.AuthenticationFailed, ErrorCode: "authentication_canceled" or "authorization_declined" or "access_denied" } =>
            ("sign-in-declined", "The sign-in was cancelled or permission was declined."),
        { Failure: OneDriveFailure.PermissionDenied } =>
            ("app-folder-permission-denied", "OneDrive refused access to the Companion app folder. See the OneDrive " +
                "documentation; 'artisanlogbook sync onedrive login --full-drive' is available as a last resort."),
        { Failure: OneDriveFailure.RootUnavailable } =>
            ("app-folder-unavailable", "The Companion app folder in OneDrive is not available. Retry later."),
        { Failure: OneDriveFailure.Network } =>
            ("network", "OneDrive could not be reached. Check the network connection and retry."),
        { Failure: OneDriveFailure.SecureStorageUnavailable } =>
            ("secure-storage-unavailable", "Credentials cannot be stored securely on this computer."),
        _ => ("authentication-failed", "OneDrive sign-in failed. Retry, or use 'artisanlogbook sync onedrive login'.")
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _stopping.Cancel();
        lock (_gate)
            if (_running is null)
                _stopping.Dispose();
    }

    private sealed class Running(CancellationTokenSource cancellation, CancellationTokenSource timeout, DateTimeOffset startedAt)
        : IDisposable
    {
        public DateTimeOffset StartedAt { get; } = startedAt;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public CancellationTokenSource Timeout { get; } = timeout;
        public Task Task { get; set; } = Task.CompletedTask;
        public volatile bool UserCancelled;

        public void Dispose()
        {
            Cancellation.Dispose();
            Timeout.Dispose();
        }
    }
}
