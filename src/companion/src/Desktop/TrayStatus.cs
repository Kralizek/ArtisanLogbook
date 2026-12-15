using ArtisanLogbook.Runtime;

namespace ArtisanLogbook.Desktop;

internal sealed record TrayStatus(string Runtime, string Collection, string Synchronization, DateTimeOffset? LastSuccess,
    bool CanSynchronize)
{
    public static TrayStatus From(CompanionLifecycleState state, bool degraded, MonitoringPhase monitoring, bool hasRoots,
        SynchronizationRuntimeSnapshot sync) => new(
        state switch
        {
            CompanionLifecycleState.Running => degraded ? "Running with limited functionality" : "Running",
            CompanionLifecycleState.Failed => "Runtime failed",
            CompanionLifecycleState.Stopping => "Stopping",
            CompanionLifecycleState.Stopped => "Stopped",
            _ => "Starting"
        },
        monitoring switch
        {
            MonitoringPhase.Active or MonitoringPhase.Starting or MonitoringPhase.Reconciling or MonitoringPhase.Degraded
                when !hasRoots => "No game installation configured",
            MonitoringPhase.Active => "Watching for local history",
            MonitoringPhase.Reconciling => "Collecting local history",
            MonitoringPhase.Disabled => "Local monitoring off",
            MonitoringPhase.Degraded => "Local monitoring degraded",
            MonitoringPhase.Stopping or MonitoringPhase.Stopped => "Local monitoring stopped",
            _ => "Local monitoring starting"
        },
        sync.State switch
        {
            SynchronizationState.Disabled => "Synchronization off",
            SynchronizationState.ConfigurationRequired => "Synchronization needs setup",
            SynchronizationState.Running => "Synchronizing",
            SynchronizationState.Backoff => "Synchronization will retry",
            SynchronizationState.AuthenticationRequired => "OneDrive sign-in required",
            SynchronizationState.CompletedWithIssues or SynchronizationState.InterventionRequired => "Synchronization needs attention",
            SynchronizationState.Faulted => "Synchronization stopped unexpectedly",
            SynchronizationState.Stopping => "Synchronization stopping",
            _ => "Synchronization waiting"
        },
        sync.LastSuccessAt,
        state == CompanionLifecycleState.Running && sync.State is SynchronizationState.Waiting or SynchronizationState.Running
            or SynchronizationState.Backoff or SynchronizationState.CompletedWithIssues or SynchronizationState.InterventionRequired);
}
