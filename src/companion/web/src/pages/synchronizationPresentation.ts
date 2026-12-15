import type { SynchronizationStatus } from "../api/synchronization";

const stateLabels: Record<SynchronizationStatus["state"], string> = {
  Disabled: "Off",
  ConfigurationRequired: "Setup needed",
  Waiting: "Waiting",
  Running: "Synchronizing",
  Backoff: "Retry scheduled",
  AuthenticationRequired: "Sign-in required",
  CompletedWithIssues: "Completed with issues",
  InterventionRequired: "Action required",
  Faulted: "Scheduler unavailable",
  Stopping: "Stopping",
};

export function synchronizationStateLabel(
  status?: SynchronizationStatus,
  error?: Error,
): string {
  if (error) return "Status unavailable";
  return status ? stateLabels[status.state] : "Checking sync status";
}

export function synchronizationStateColor(
  status?: SynchronizationStatus,
  error?: Error,
): string {
  if (error) return "red";
  if (!status) return "gray";
  switch (status.state) {
    case "Running":
      return "blue";
    case "Waiting":
    case "Disabled":
      return "gray";
    case "CompletedWithIssues":
    case "Backoff":
    case "ConfigurationRequired":
    case "AuthenticationRequired":
    case "InterventionRequired":
      return "yellow";
    case "Faulted":
      return "red";
    case "Stopping":
      return "gray";
  }
}
