using ArtisanLogbook.CompanionApi.Contracts;
using ArtisanLogbook.CompanionApi.Endpoints;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Synchronization;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using ApiSignInState = ArtisanLogbook.CompanionApi.Contracts.OneDriveSignInState;

namespace ArtisanLogbook.Runtime;

/// <summary>
/// Maps runtime synchronization state to the public contract. Only enumerations, counts, timestamps and fixed messages
/// are exposed: never paths (the saved shared directory included), account, drive or item identifiers, usernames,
/// URLs, exception text or C08 internals.
/// </summary>
internal static class SynchronizationApiMapping
{
    public const string StatusLocation = "/api/v1/synchronization";

    public static SynchronizationStatus Map(SynchronizationStatusView view)
    {
        SynchronizationRuntimeSnapshot status = view.Runtime;
        SyncSummary? summary = status.LastAttemptSummary;
        return new()
        {
            State = status.State switch
            {
                SynchronizationState.Disabled => SynchronizationStatusState.Disabled,
                SynchronizationState.ConfigurationRequired => SynchronizationStatusState.ConfigurationRequired,
                SynchronizationState.Waiting => SynchronizationStatusState.Waiting,
                SynchronizationState.Running => SynchronizationStatusState.Running,
                SynchronizationState.Backoff => SynchronizationStatusState.Backoff,
                SynchronizationState.AuthenticationRequired => SynchronizationStatusState.AuthenticationRequired,
                SynchronizationState.CompletedWithIssues => SynchronizationStatusState.CompletedWithIssues,
                SynchronizationState.InterventionRequired => SynchronizationStatusState.InterventionRequired,
                SynchronizationState.Faulted => SynchronizationStatusState.Faulted,
                SynchronizationState.Stopping => SynchronizationStatusState.Stopping,
                _ => throw new InvalidOperationException("Unknown synchronization state.")
            },
            Problem = status.Problem == SynchronizationProblem.None
                ? null
                : Enum.Parse<SynchronizationStatusProblem>(status.Problem.ToString()),
            Enabled = status.Enabled,
            Provider = status.Provider switch
            {
                SynchronizationProvider.OneDrive => SynchronizationStatusProvider.OneDrive,
                SynchronizationProvider.Directory => SynchronizationStatusProvider.Directory,
                _ => null
            },
            Source = status.Source switch
            {
                SynchronizationPreferenceSource.Invocation => SynchronizationStatusSource.Invocation,
                SynchronizationPreferenceSource.Saved => SynchronizationStatusSource.Saved,
                SynchronizationPreferenceSource.OneDriveConnection => SynchronizationStatusSource.OneDriveConnection,
                _ => SynchronizationStatusSource.Default
            },
            IntervalSeconds = (int)status.Interval.TotalSeconds,
            TargetBatchMebibytes = status.TargetBatchMebibytes,
            Preferences = view.Preferences is { } saved
                ? new()
                {
                    Enabled = saved.Enabled,
                    Provider = saved.Provider switch
                    {
                        SynchronizationProvider.OneDrive => SynchronizationPreferencesProvider.OneDrive,
                        SynchronizationProvider.Directory => SynchronizationPreferencesProvider.Directory,
                        _ => null
                    },
                    IntervalSeconds = saved.IntervalSeconds,
                    TargetBatchMebibytes = saved.TargetBatchMebibytes
                }
                : null,
            DirectoryConfigured = !string.IsNullOrWhiteSpace(view.Preferences?.Directory),
            Overrides = new() { Enabled = status.EnabledOverridden, IntervalSeconds = status.IntervalOverridden },
            Revision = view.Revision,
            ConfigurationGeneration = status.ConfigurationGeneration,
            LastAttemptAt = status.LastAttemptAt,
            LastSuccessAt = status.LastSuccessAt,
            NextAttemptAt = status.NextAttemptAt,
            ConsecutiveFailures = status.ConsecutiveFailures,
            Attempts = status.Attempts,
            LastAttempt = status.LastOutcome is { } outcome
                ? new()
                {
                    Outcome = outcome switch
                    {
                        SynchronizationAttemptOutcome.Completed => SynchronizationLastAttemptOutcome.Completed,
                        SynchronizationAttemptOutcome.CompletedWithIssues => SynchronizationLastAttemptOutcome.CompletedWithIssues,
                        SynchronizationAttemptOutcome.Failed => SynchronizationLastAttemptOutcome.Failed,
                        _ => SynchronizationLastAttemptOutcome.Superseded
                    },
                    // Counts the attempt itself reported; unknown (null) when it ended before C08 produced a summary.
                    PublishedBatches = summary?.PublishedBatches,
                    PublishedChanges = summary?.PublishedChanges,
                    ImportedBatches = summary?.ImportedBatches,
                    ImportedChanges = summary?.ImportedCanonicalChanges,
                    BlockedStreams = summary?.Issues.Select(issue => issue.RemoteStream).Distinct().Count()
                }
                : null,
            Progress = status.Progress is { } progress
                ? new()
                {
                    PendingPublications = progress.PendingPublications,
                    UnpublishedChanges = progress.UnpublishedChanges,
                    ObservedAt = progress.ObservedAt
                }
                : null
        };
    }

    public static OneDriveConnectionStatus Map(OneDriveConnectionView view) => new()
    {
        Connection = view.Connection switch
        {
            OneDriveConnectionState.Connected => OneDriveConnectionStatusConnection.Connected,
            OneDriveConnectionState.NotConnected => OneDriveConnectionStatusConnection.NotConnected,
            _ => OneDriveConnectionStatusConnection.Unreadable
        },
        AccessMode = view.AccessMode switch
        {
            OneDriveAccessMode.AppFolder => OneDriveConnectionStatusAccessMode.AppFolder,
            OneDriveAccessMode.FullDrive => OneDriveConnectionStatusAccessMode.FullDrive,
            _ => null
        },
        SignIn = view.SignIn is { } signIn
            ? new()
            {
                State = signIn.State switch
                {
                    Runtime.OneDriveSignInState.Running => ApiSignInState.Running,
                    Runtime.OneDriveSignInState.Succeeded => ApiSignInState.Succeeded,
                    Runtime.OneDriveSignInState.Failed => ApiSignInState.Failed,
                    _ => ApiSignInState.Cancelled
                },
                StartedAt = signIn.StartedAt,
                FinishedAt = signIn.FinishedAt,
                Failure = signIn.FailureCode is { } code
                    ? new() { Code = code, Message = signIn.FailureMessage ?? "" }
                    : null
            }
            : null
    };

    public static Problem Problem(SynchronizationRequestException exception) => ApiMapping.Problem(exception.Failure switch
    {
        SynchronizationRequestFailure.Invalid => 400,
        SynchronizationRequestFailure.Conflict => 409,
        _ => 503
    }, exception.Code, exception.Message);
}

internal sealed class GetSynchronizationEndpoint(SynchronizationManagement management) : GetSynchronizationEndpointBase
{
    public override Task<Ok<SynchronizationStatus>> HandleAsync(CancellationToken cancellationToken) =>
        Task.FromResult(TypedResults.Ok(SynchronizationApiMapping.Map(management.Read())));
}

internal sealed class UpdateSynchronizationEndpoint(SynchronizationManagement management) : UpdateSynchronizationEndpointBase
{
    public override Task<Results<Ok<SynchronizationStatus>, BadRequestProblem, ConflictProblem, Status503Problem>> HandleAsync(
        Request request, CancellationToken cancellationToken)
    {
        Results<Ok<SynchronizationStatus>, BadRequestProblem, ConflictProblem, Status503Problem> result;
        SynchronizationProvider? provider = request.Provider switch
        {
            null => null,
            "OneDrive" => SynchronizationProvider.OneDrive,
            "Directory" => SynchronizationProvider.Directory,
            _ => (SynchronizationProvider)(-1)
        };
        if (provider is { } value && !Enum.IsDefined(value))
            result = new BadRequestProblem(ApiMapping.Problem(400, "invalid-synchronization-preferences",
                "provider must be OneDrive, Directory or null."));
        else
            try
            {
                result = TypedResults.Ok(SynchronizationApiMapping.Map(management.Update(request.Revision, request.Enabled,
                    provider, request.IntervalSeconds, request.TargetBatchMebibytes, cancellationToken)));
            }
            catch (SynchronizationRequestException exception)
            {
                Problem problem = SynchronizationApiMapping.Problem(exception);
                result = exception.Failure switch
                {
                    SynchronizationRequestFailure.Invalid => new BadRequestProblem(problem),
                    SynchronizationRequestFailure.Conflict => new ConflictProblem(problem),
                    _ => new Status503Problem(problem)
                };
            }
        return Task.FromResult(result);
    }
}

internal sealed class RunSynchronizationEndpoint(SynchronizationManagement management) : RunSynchronizationEndpointBase
{
    public override Task<Results<Accepted<SynchronizationStatus>, BadRequestProblem, ConflictProblem, Status503Problem>> HandleAsync(
        Request request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Results<Accepted<SynchronizationStatus>, BadRequestProblem, ConflictProblem, Status503Problem> result;
        try
        {
            result = TypedResults.Accepted(SynchronizationApiMapping.StatusLocation,
                SynchronizationApiMapping.Map(management.Run()));
        }
        catch (SynchronizationRequestException exception)
        {
            Problem problem = SynchronizationApiMapping.Problem(exception);
            result = exception.Failure == SynchronizationRequestFailure.Conflict
                ? new ConflictProblem(problem)
                : new Status503Problem(problem);
        }
        return Task.FromResult(result);
    }
}

internal sealed class GetOneDriveConnectionEndpoint(SynchronizationManagement management) : GetOneDriveConnectionEndpointBase
{
    public override Task<Ok<OneDriveConnectionStatus>> HandleAsync(CancellationToken cancellationToken) =>
        Task.FromResult(TypedResults.Ok(SynchronizationApiMapping.Map(management.ReadConnection())));
}

internal sealed class DisconnectOneDriveEndpoint(SynchronizationManagement management) : DisconnectOneDriveEndpointBase
{
    public override async Task<Results<Ok<OneDriveConnectionStatus>, ConflictProblem, Status503Problem>> HandleAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            return TypedResults.Ok(SynchronizationApiMapping.Map(
                await management.DisconnectAsync(cancellationToken).ConfigureAwait(false)));
        }
        catch (SynchronizationRequestException exception)
        {
            Problem problem = SynchronizationApiMapping.Problem(exception);
            return exception.Failure == SynchronizationRequestFailure.Conflict
                ? new ConflictProblem(problem)
                : new Status503Problem(problem);
        }
    }
}

internal sealed class StartOneDriveSignInEndpoint(OneDriveSignInTracker signIn, SynchronizationManagement management)
    : StartOneDriveSignInEndpointBase
{
    public override Task<Results<Accepted<OneDriveConnectionStatus>, BadRequestProblem, ConflictProblem, Status503Problem>> HandleAsync(
        Request request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Results<Accepted<OneDriveConnectionStatus>, BadRequestProblem, ConflictProblem, Status503Problem> result;
        try
        {
            signIn.Start();
            result = TypedResults.Accepted(OneDriveLocation, SynchronizationApiMapping.Map(management.ReadConnection()));
        }
        catch (SynchronizationRequestException exception)
        {
            Problem problem = SynchronizationApiMapping.Problem(exception);
            result = exception.Failure == SynchronizationRequestFailure.Conflict
                ? new ConflictProblem(problem)
                : new Status503Problem(problem);
        }
        return Task.FromResult(result);
    }

    public const string OneDriveLocation = "/api/v1/synchronization/onedrive";
}

internal sealed class CancelOneDriveSignInEndpoint(OneDriveSignInTracker signIn, SynchronizationManagement management)
    : CancelOneDriveSignInEndpointBase
{
    public override Task<Results<Accepted<OneDriveConnectionStatus>, ConflictProblem>> HandleAsync(CancellationToken cancellationToken) =>
        Task.FromResult<Results<Accepted<OneDriveConnectionStatus>, ConflictProblem>>(signIn.Cancel()
            ? TypedResults.Accepted(StartOneDriveSignInEndpoint.OneDriveLocation,
                SynchronizationApiMapping.Map(management.ReadConnection()))
            : new ConflictProblem(ApiMapping.Problem(409, "sign-in-not-running", "No OneDrive sign-in is in progress.")));
}
