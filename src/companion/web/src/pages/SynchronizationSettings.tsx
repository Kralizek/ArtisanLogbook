import { useState } from "react";
import {
  Accordion,
  Alert,
  Badge,
  Button,
  Card,
  Divider,
  Group,
  Loader,
  Modal,
  NumberInput,
  Select,
  SimpleGrid,
  Stack,
  Text,
  Title,
} from "@mantine/core";
import type {
  OneDriveConnectionStatus,
  SynchronizationController,
  SynchronizationPreferences,
  SynchronizationStatus,
} from "../api/synchronization";
import { OperationalError } from "../api/status";
import {
  synchronizationStateColor,
  synchronizationStateLabel,
} from "./synchronizationPresentation";

type Draft = {
  enabled: boolean | null;
  provider: SynchronizationPreferences["provider"];
  intervalSeconds: number | string;
  targetBatchMebibytes: number | string;
};

const intervalPresets = [
  { value: "300", label: "Every 5 minutes" },
  { value: "900", label: "Every 15 minutes" },
  { value: "3600", label: "Every hour" },
  { value: "21600", label: "Every 6 hours" },
];

function draftFrom(status: SynchronizationStatus): Draft {
  return {
    enabled: status.preferences?.enabled ?? null,
    provider: status.preferences?.provider ?? null,
    intervalSeconds:
      status.preferences?.intervalSeconds ?? status.intervalSeconds,
    targetBatchMebibytes:
      status.preferences?.targetBatchMebibytes ?? status.targetBatchMebibytes,
  };
}

function sameDraft(left: Draft, right: Draft): boolean {
  return (
    left.enabled === right.enabled &&
    left.provider === right.provider &&
    left.intervalSeconds === right.intervalSeconds &&
    left.targetBatchMebibytes === right.targetBatchMebibytes
  );
}

function dateTime(value: string | null): string {
  if (!value) return "Not recorded";
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "Unavailable" : date.toLocaleString();
}

function problemGuidance(status: SynchronizationStatus): string {
  switch (status.state) {
    case "Disabled":
      return "Automatic synchronization is off. Choose OneDrive or a configured shared folder to enable it.";
    case "ConfigurationRequired":
      return "Synchronization is enabled but has no usable destination. Connect OneDrive or choose a configured shared folder.";
    case "Waiting":
      return "The scheduler is waiting for its next allowed cycle.";
    case "Running":
      return "A synchronization cycle is in progress. History collection and analysis remain available.";
    case "Backoff":
      return "A temporary issue is delaying the next cycle. Backoff and any provider retry deadline are respected.";
    case "AuthenticationRequired":
      return "The OneDrive session needs attention. Sign in again to continue; no background sign-in is started.";
    case "CompletedWithIssues":
      return "The cycle finished, but one or more remote streams need attention. This is not a fully successful sync.";
    case "InterventionRequired":
      return "The scheduler needs a configuration or storage issue fixed before it can continue.";
    case "Faulted":
      return "The scheduler stopped unexpectedly. Local history and analysis are still available; restart the Companion after checking diagnostics.";
    case "Stopping":
      return "The Companion is shutting down.";
  }
}

function problemLabel(status: SynchronizationStatus): string | undefined {
  if (!status.problem) return undefined;
  const labels: Record<
    NonNullable<SynchronizationStatus["problem"]>,
    string
  > = {
    ConfigurationRequired: "Destination is not configured",
    AuthenticationRequired: "OneDrive sign-in is required",
    Network: "Network unavailable",
    Throttled: "Destination requested a delay",
    Server: "Destination service error",
    Unavailable: "Destination unavailable",
    PermissionDenied: "Storage permission needs attention",
    QuotaExceeded: "Storage quota exceeded",
    RootUnavailable:
      status.provider === "OneDrive"
        ? "The connected OneDrive app folder or sync folder is unavailable or has changed identity. Restore the expected folder, or disconnect and reconnect only if you intend to change the synchronization location."
        : "Shared directory is unavailable",
    NamespaceUnavailable: "Synchronization namespace is unavailable",
    InitializationRequired:
      "Confirm the shared destination is mounted, stop the Companion, then run artisanlogbook sync directory run <PATH> to initialize it.",
    Integrity: "Synchronization data needs attention",
    ConfigurationChanged: "Configuration changed during a cycle",
    Busy: "Another synchronization operation is active",
    RemoteRejected: "A remote stream was rejected",
    RequestRejected: "The synchronization request was rejected",
    Unexpected: "Unexpected synchronization issue",
  };
  return labels[status.problem];
}

function choiceFor(
  draft: Draft,
  connection: OneDriveConnectionStatus | undefined,
  connectionError: Error | undefined,
): "disabled" | "onedrive" | "shared-folder" | null {
  if (draft.enabled === false) return "disabled";
  const connected =
    connectionError || !connection || connection.connection === "Unreadable"
      ? null
      : connection.connection === "Connected";
  if (draft.provider === "Directory")
    return draft.enabled === true ? "shared-folder" : "disabled";
  if (draft.enabled === null && connected === null) return null;
  if (draft.provider === null && connected === null) return null;
  const provider = draft.provider ?? (connected ? "OneDrive" : null);
  if (draft.enabled === null && !(connected && provider === "OneDrive"))
    return "disabled";
  return provider === "OneDrive" ? "onedrive" : "disabled";
}

function count(value: number | null): string {
  return value === null ? "Not reported" : String(value);
}

function actionError(error: Error): string {
  if (error instanceof OperationalError) {
    if (error.problem.code === "settings-conflict")
      return "Preferences changed elsewhere. Your draft was kept and was not retried. Refresh the latest settings, then explicitly keep your changes or use the current settings.";
    if (error.problem.code === "directory-not-configured")
      return "Choose a shared folder from the desktop tray or configure it with the Companion CLI before selecting it here.";
    if (error.problem.code === "sign-in-running")
      return "A OneDrive sign-in is already in progress.";
    if (error.problem.code === "synchronization-busy")
      return "Another synchronization operation is active. Wait for it to finish and try again.";
    return `The request was not completed (HTTP ${error.status}). No success is implied.`;
  }
  return "The request could not be completed. No success is implied; check the Companion and try again.";
}

export function SynchronizationSettings({
  synchronization,
}: {
  synchronization: SynchronizationController;
}) {
  const {
    status,
    connection,
    statusError,
    connectionError,
    operationError,
    pendingAction,
    clearOperationError,
  } = synchronization;
  const [edit, setEdit] = useState<{
    draft: Draft;
    baseDraft: Draft;
    revision: string | null;
    conflict: boolean;
    choiceTouched: boolean;
  }>();
  const [disconnectOpen, setDisconnectOpen] = useState(false);
  const [notice, setNotice] = useState("");
  const [customInterval, setCustomInterval] = useState(false);
  const draft = edit?.draft;
  const baseDraft = edit?.baseDraft;
  const isDirty = Boolean(draft && baseDraft && !sameDraft(draft, baseDraft));
  const serverConflict =
    operationError instanceof OperationalError &&
    operationError.problem.code === "settings-conflict";
  const conflict = Boolean(edit?.conflict || (serverConflict && isDirty));
  const canReconcile = Boolean(
    status &&
    status.revision !== null &&
    edit &&
    edit.revision !== status.revision &&
    statusError === undefined,
  );

  if (status && pendingAction !== "save-preferences") {
    const latest = draftFrom(status);
    if (!edit) {
      setEdit({
        draft: latest,
        baseDraft: latest,
        revision: status.revision,
        conflict: false,
        choiceTouched: false,
      });
    } else if (status.revision !== edit.revision) {
      if (sameDraft(edit.draft, edit.baseDraft)) {
        setEdit({
          draft: latest,
          baseDraft: latest,
          revision: status.revision,
          conflict: false,
          choiceTouched: false,
        });
      } else if (!edit.conflict) {
        setEdit({ ...edit, conflict: true });
      }
    }
  }

  const intervalIsPreset = intervalPresets.some(
    (preset) => preset.value === String(draft?.intervalSeconds),
  );
  const selectedInterval =
    customInterval || !intervalIsPreset
      ? "custom"
      : String(draft?.intervalSeconds);
  const intervalValid =
    draft &&
    Number.isInteger(Number(draft.intervalSeconds)) &&
    Number(draft.intervalSeconds) >= 60 &&
    Number(draft.intervalSeconds) <= 86400;
  const batchValid =
    draft &&
    Number.isInteger(Number(draft.targetBatchMebibytes)) &&
    Number(draft.targetBatchMebibytes) >= 1 &&
    Number(draft.targetBatchMebibytes) <= 1024;
  const preferencesValid =
    draft &&
    !(draft.enabled === true && draft.provider === null) &&
    intervalValid &&
    batchValid;
  const busy = pendingAction !== undefined;
  const signInRunning = connection?.signIn?.state === "Running";
  const connectionUnreadable =
    connectionError !== undefined || connection?.connection === "Unreadable";
  const synchronizationBusy = status?.state === "Running" || signInRunning;
  const canRequestCycle =
    status &&
    !statusError &&
    ![
      "Disabled",
      "ConfigurationRequired",
      "AuthenticationRequired",
      "InterventionRequired",
      "Faulted",
      "Stopping",
    ].includes(status.state);

  async function savePreferences() {
    if (
      !draft ||
      !edit ||
      !status ||
      edit.revision === null ||
      conflict ||
      !preferencesValid
    )
      return;
    const preferences: SynchronizationPreferences = {
      enabled: draft.enabled,
      provider: draft.provider,
      intervalSeconds: Number(draft.intervalSeconds),
      targetBatchMebibytes: Number(draft.targetBatchMebibytes),
    };
    const updatedStatus = await synchronization.savePreferences(
      preferences,
      edit.revision,
    );
    if (updatedStatus) {
      const savedDraft: Draft = { ...preferences };
      setEdit({
        draft: savedDraft,
        baseDraft: savedDraft,
        revision: updatedStatus.revision,
        conflict: false,
        choiceTouched: false,
      });
      setNotice(
        "Preferences saved. The displayed effective settings show what the running scheduler is using.",
      );
    }
  }

  function applyCurrentSettings() {
    if (!status || !canReconcile) return;
    clearOperationError();
    const current = draftFrom(status);
    setEdit({
      draft: current,
      baseDraft: current,
      revision: status.revision,
      conflict: false,
      choiceTouched: false,
    });
    setCustomInterval(false);
  }

  function keepMyChanges() {
    if (!status || !draft || !edit || !canReconcile || status.revision === null)
      return;
    clearOperationError();
    const latest = draftFrom(status);
    const merged = { ...latest };
    if (baseDraft) {
      if (edit.choiceTouched || draft.enabled !== baseDraft.enabled)
        merged.enabled = draft.enabled;
      if (edit.choiceTouched || draft.provider !== baseDraft.provider)
        merged.provider = draft.provider;
      if (draft.intervalSeconds !== baseDraft.intervalSeconds)
        merged.intervalSeconds = draft.intervalSeconds;
      if (draft.targetBatchMebibytes !== baseDraft.targetBatchMebibytes)
        merged.targetBatchMebibytes = draft.targetBatchMebibytes;
    }
    setEdit({
      draft: merged,
      baseDraft: latest,
      revision: status.revision,
      conflict: false,
      choiceTouched: edit.choiceTouched,
    });
  }

  function updateDraft(update: (current: Draft) => Draft) {
    setEdit((current) =>
      current ? { ...current, draft: update(current.draft) } : current,
    );
  }

  function updateChoiceDraft(update: (current: Draft) => Draft) {
    setEdit((current) =>
      current
        ? { ...current, draft: update(current.draft), choiceTouched: true }
        : current,
    );
  }

  async function requestCycle() {
    setNotice("");
    if (await synchronization.requestCycle())
      setNotice(
        "A cycle was requested. The scheduler still observes minimum spacing, backoff, provider retry deadlines and intervention holds; this request does not mean synchronization has completed.",
      );
  }

  async function startSignIn() {
    setNotice("");
    if (await synchronization.startSignIn())
      setNotice(
        "OneDrive sign-in was started in the system browser on the Companion host. Synchronization does not begin until sign-in finishes.",
      );
  }

  async function cancelSignIn() {
    setNotice("");
    if (await synchronization.cancelSignIn())
      setNotice(
        "Sign-in cancellation was requested. The host will report when cancellation finishes.",
      );
  }

  async function disconnect() {
    setNotice("");
    if (await synchronization.disconnect()) {
      setDisconnectOpen(false);
      setNotice(
        "OneDrive was disconnected. Local history, remote history, synchronization checkpoints and prepared publications were kept. Microsoft consent was not revoked.",
      );
    }
  }

  return (
    <Card withBorder padding="lg">
      <Group justify="space-between" align="flex-start">
        <div>
          <Title order={2}>Synchronization</Title>
          <Text size="sm" c="dimmed">
            Automatic synchronization uses the Companion scheduler. It is
            separate from local history collection.
          </Text>
        </div>
        <Badge
          color={synchronizationStateColor(status, statusError)}
          aria-label={`Synchronization status: ${synchronizationStateLabel(status, statusError)}`}
        >
          {synchronizationStateLabel(status, statusError)}
        </Badge>
      </Group>

      {statusError && (
        <Alert
          mt="md"
          color="yellow"
          title="Synchronization status unavailable"
        >
          The Companion could not read the latest scheduler status. Previously
          received values may be stale; local history collection and analysis
          remain available.
          <Button
            mt="xs"
            size="xs"
            variant="light"
            onClick={synchronization.refresh}
          >
            Refresh synchronization status
          </Button>
        </Alert>
      )}
      {!status && !statusError && (
        <Loader mt="md" size="sm" aria-label="Loading synchronization status" />
      )}
      {operationError && (
        <Alert
          mt="md"
          color="red"
          title="Synchronization request did not complete"
        >
          {actionError(operationError)}
        </Alert>
      )}
      {notice && (
        <Alert mt="md" color="blue" title="Synchronization update">
          {notice}
        </Alert>
      )}

      {status && (
        <>
          <Text mt="md">{problemGuidance(status)}</Text>
          {problemLabel(status) && (
            <Badge mt="xs" color="yellow" variant="light">
              {problemLabel(status)}
            </Badge>
          )}

          <SimpleGrid cols={{ base: 1, sm: 2 }} mt="md">
            <Text size="sm">
              <strong>Last successful cycle:</strong>{" "}
              {status.lastSuccessAt
                ? dateTime(status.lastSuccessAt)
                : "No successful cycle recorded"}
            </Text>
            <Text size="sm">
              <strong>Next allowed attempt:</strong>{" "}
              {status.nextAttemptAt
                ? dateTime(status.nextAttemptAt)
                : "Not scheduled in the current state"}
            </Text>
            <Text size="sm">
              <strong>
                {status.state === "Running"
                  ? "Current cycle started:"
                  : "Last attempt started:"}
              </strong>{" "}
              {status.lastAttemptAt
                ? dateTime(status.lastAttemptAt)
                : "Not recorded"}
            </Text>
            <Text size="sm">
              <strong>Last observed backlog:</strong>{" "}
              {status.progress
                ? `${status.progress.pendingPublications} pending publications · ${count(status.progress.unpublishedChanges)} unpublished changes (observed ${dateTime(status.progress.observedAt)})`
                : "Not yet observed"}
            </Text>
          </SimpleGrid>

          <Text mt="xs" size="sm" c="dimmed">
            <strong>Last completed attempt:</strong>{" "}
            {status.lastAttempt?.outcome ?? "No completed attempt recorded"}
          </Text>
          {status.lastAttempt && (
            <Text mt="xs" size="sm" c="dimmed">
              Last completed attempt counts: published batches{" "}
              {count(status.lastAttempt.publishedBatches)}, published changes{" "}
              {count(status.lastAttempt.publishedChanges)}, imported batches{" "}
              {count(status.lastAttempt.importedBatches)}, imported changes{" "}
              {count(status.lastAttempt.importedChanges)}, blocked streams{" "}
              {count(status.lastAttempt.blockedStreams)}. These describe that
              attempt only, not current backlog.
            </Text>
          )}
          {status.lastAttempt?.outcome === "CompletedWithIssues" && (
            <Alert
              mt="sm"
              color="yellow"
              title="Most recent completed cycle had issues"
            >
              Some remote streams remain blocked. Review the Companion CLI
              synchronization status before treating the histories as fully
              synchronized.
            </Alert>
          )}

          <Group mt="md" align="center">
            <Button
              loading={pendingAction === "run"}
              disabled={
                !canRequestCycle ||
                busy ||
                status.state === "Running" ||
                status.state === "Stopping"
              }
              onClick={() => void requestCycle()}
            >
              Synchronize now
            </Button>
            <Text size="xs" c="dimmed">
              Requests go through the scheduler. Spacing, backoff, provider
              retry deadlines and intervention holds still apply.
            </Text>
          </Group>
        </>
      )}

      <Divider my="lg" />

      <Group justify="space-between" align="flex-start">
        <div>
          <Text fw={600}>OneDrive connection</Text>
          <Text size="sm" c="dimmed">
            Sign-in is explicit and opens a browser on the computer running the
            Companion. Status checks never authenticate.
          </Text>
        </div>
        <Badge
          color={
            connectionError
              ? "red"
              : connection?.connection === "Connected"
                ? "green"
                : connection?.connection === "Unreadable"
                  ? "red"
                  : "gray"
          }
        >
          {connectionError
            ? "Status unavailable"
            : (connection?.connection ?? "Checking")}
        </Badge>
      </Group>
      {connectionError && (
        <Alert mt="sm" color="yellow" title="Connection status unavailable">
          The Companion could not read the OneDrive connection. No sign-in was
          started. Retry the status check or resolve the connection with the
          Companion CLI.
        </Alert>
      )}
      {connectionUnreadable && (
        <Alert
          mt="sm"
          color="yellow"
          title="OneDrive connection cannot be read"
        >
          The Companion cannot safely change this connection. Resolve it with
          the Companion CLI before signing in or disconnecting.
        </Alert>
      )}
      {connection?.connection === "Connected" && !connectionError && (
        <Text mt="xs" size="sm">
          Access mode:{" "}
          {connection.accessMode === "AppFolder"
            ? "App folder"
            : connection.accessMode === "FullDrive"
              ? "Full drive (previously granted)"
              : "Not reported"}
          . The web interface cannot broaden this permission.
        </Text>
      )}
      {connection?.connection === "Connected" && !connectionError && (
        <Text mt="xs" size="sm" c="dimmed">
          Reauthentication is limited to the currently connected Microsoft
          account. Disconnect first if you intend to connect a different
          account.
        </Text>
      )}
      {connection?.signIn && (
        <Text mt="xs" size="sm">
          Latest sign-in: {connection.signIn.state.toLowerCase()}
          {connection.signIn.finishedAt
            ? ` · ${dateTime(connection.signIn.finishedAt)}`
            : ""}
        </Text>
      )}
      {connection?.signIn?.state === "Failed" && connection.signIn.failure && (
        <Alert mt="sm" color="red" title="OneDrive sign-in failed">
          {connection.signIn.failure.message}
        </Alert>
      )}
      {connection?.signIn?.state === "Cancelled" && (
        <Alert mt="sm" color="yellow" title="OneDrive sign-in cancelled">
          No connection was saved by the cancelled sign-in.
        </Alert>
      )}
      <Group mt="sm">
        {signInRunning ? (
          <Button
            variant="default"
            loading={pendingAction === "cancel-sign-in"}
            disabled={busy || connectionError !== undefined}
            onClick={() => void cancelSignIn()}
          >
            Cancel sign-in
          </Button>
        ) : (
          <Button
            variant={
              connection?.connection === "Connected" ? "default" : "filled"
            }
            loading={pendingAction === "sign-in"}
            disabled={
              busy ||
              statusError !== undefined ||
              connectionUnreadable ||
              connection?.connection === undefined ||
              synchronizationBusy
            }
            onClick={() => void startSignIn()}
          >
            {connection?.connection === "Connected"
              ? "Sign in again"
              : "Connect OneDrive"}
          </Button>
        )}
        {connection?.connection === "Connected" && (
          <Button
            variant="default"
            color="red"
            disabled={
              busy ||
              statusError !== undefined ||
              connectionUnreadable ||
              synchronizationBusy
            }
            onClick={() => setDisconnectOpen(true)}
          >
            Disconnect OneDrive
          </Button>
        )}
      </Group>
      {synchronizationBusy && (
        <Text mt="xs" size="xs" c="dimmed">
          Connection changes are unavailable while a sync or sign-in operation
          is in progress.
        </Text>
      )}
      {connection?.signIn?.state === "Running" && (
        <Alert mt="sm" color="blue" title="Waiting for browser sign-in">
          Finish or cancel the sign-in in the browser opened on the Companion
          host. This page does not receive tokens or account details.
        </Alert>
      )}

      <Divider my="lg" />

      <Group justify="space-between">
        <div>
          <Text fw={600}>Automatic synchronization preferences</Text>
          <Text size="sm" c="dimmed">
            Saved preferences and effective scheduler settings can differ when
            launch options override a value.
          </Text>
        </div>
        {status?.source && (
          <Badge variant="light">Effective source: {status.source}</Badge>
        )}
      </Group>
      {status && (
        <Text mt="xs" size="sm">
          <strong>Effective now:</strong> {status.enabled ? "On" : "Off"} ·
          destination{" "}
          {status.provider === "OneDrive"
            ? "OneDrive"
            : status.provider === "Directory"
              ? "shared folder"
              : "none"}
        </Text>
      )}

      {status?.overrides.enabled || status?.overrides.intervalSeconds ? (
        <Alert mt="sm" color="yellow" title="Launch option override">
          A launch option overrides one or more saved preferences. Changes saved
          here update the preference but do not change the overridden value in
          this running process; restart with the desired options.
        </Alert>
      ) : (
        <Text mt="xs" size="sm" c="dimmed">
          External CLI preference changes appear here but affect the running
          scheduler after restart. Saving the current preferences from this page
          applies them immediately unless a launch option overrides them.
        </Text>
      )}
      <Alert mt="sm" color="blue" title="Shared-folder setup">
        Choose a folder with the desktop tray's Choose shared folder action, or
        configure it with the Companion CLI on headless installations. Windows
        UNC paths, mapped drives and mounted filesystems use the operating
        system's access and mount configuration. Folders managed by Dropbox,
        Icedrive, Syncthing or a OneDrive sync client require that software to
        be configured separately; this is distinct from the directly integrated
        OneDrive choice. A completed Companion cycle confirms publication to the
        selected folder only; it cannot confirm replication by an external
        synchronization client.
      </Alert>
      {conflict && (
        <Alert
          mt="sm"
          color="yellow"
          title="Preferences changed outside this page"
        >
          Your draft is preserved. Use current settings, or keep your changed
          fields while adopting the latest revision, then save again.
          <Group mt="sm">
            <Button
              variant="default"
              disabled={!canReconcile}
              onClick={applyCurrentSettings}
            >
              Use current settings
            </Button>
            <Button
              variant="light"
              disabled={!canReconcile}
              onClick={() => void keepMyChanges()}
            >
              Keep my changes
            </Button>
          </Group>
        </Alert>
      )}
      {status && draft && (
        <Stack mt="md" gap="sm">
          <Select
            label="Synchronization choice"
            value={choiceFor(draft, connection, connectionError)}
            placeholder="OneDrive connection status unavailable"
            data={[
              { value: "disabled", label: "Disabled" },
              { value: "onedrive", label: "OneDrive" },
              {
                value: "shared-folder",
                label: "Shared folder",
                disabled: !status.directoryConfigured,
              },
            ]}
            onChange={(value) =>
              value &&
              updateChoiceDraft((current) => ({
                ...current,
                enabled: value !== "disabled",
                provider:
                  value === "onedrive"
                    ? "OneDrive"
                    : value === "shared-folder"
                      ? "Directory"
                      : current.provider,
              }))
            }
            disabled={
              busy ||
              conflict ||
              statusError !== undefined ||
              status.revision === null
            }
          />
          <Group gap="xs">
            <Button
              variant="light"
              size="xs"
              disabled={
                busy ||
                conflict ||
                statusError !== undefined ||
                status.revision === null ||
                draft.enabled === false
              }
              onClick={() =>
                updateChoiceDraft((current) => ({
                  ...current,
                  enabled: false,
                }))
              }
            >
              Set Disabled explicitly
            </Button>
            <Button
              variant="light"
              size="xs"
              disabled={
                busy ||
                conflict ||
                statusError !== undefined ||
                status.revision === null ||
                (draft.enabled === null && draft.provider === null)
              }
              onClick={() =>
                updateChoiceDraft((current) => ({
                  ...current,
                  enabled: null,
                  provider: null,
                }))
              }
            >
              Use connection-derived default
            </Button>
          </Group>
          <Text size="xs" c="dimmed">
            No local folder path or storage credentials are exposed to this
            page. The three choices are effective destinations; these actions
            let you explicitly turn off an already-off default or restore
            connection-derived behavior without changing the other preferences.
          </Text>
          <Select
            label="Synchronization interval"
            value={selectedInterval}
            data={[
              ...intervalPresets,
              { value: "custom", label: "Custom interval" },
            ]}
            onChange={(value) => {
              if (!value) return;
              if (value === "custom") setCustomInterval(true);
              else {
                setCustomInterval(false);
                updateDraft((current) => ({
                  ...current,
                  intervalSeconds: Number(value),
                }));
              }
            }}
            disabled={
              busy ||
              conflict ||
              statusError !== undefined ||
              status.revision === null
            }
          />
          {selectedInterval === "custom" && (
            <NumberInput
              label="Custom interval (seconds)"
              min={60}
              max={86400}
              step={60}
              allowDecimal={false}
              allowNegative={false}
              value={draft.intervalSeconds}
              onChange={(value) =>
                updateDraft((current) => ({
                  ...current,
                  intervalSeconds: value,
                }))
              }
              disabled={
                busy ||
                conflict ||
                statusError !== undefined ||
                status.revision === null
              }
            />
          )}
          {draft.enabled === null && draft.provider === null && (
            <Text size="xs" c="dimmed">
              No explicit destination choice is saved; the effective choice
              follows the OneDrive connection (on when connected, off
              otherwise). Use “Set Disabled explicitly” to keep synchronization
              off even if OneDrive is connected.
            </Text>
          )}

          <Accordion variant="separated">
            <Accordion.Item value="advanced">
              <Accordion.Control>Advanced settings</Accordion.Control>
              <Accordion.Panel>
                <NumberInput
                  label="Target batch size (MiB)"
                  description="Affects the size of future synchronization batches; the current effective target is shown below."
                  min={1}
                  max={1024}
                  allowDecimal={false}
                  allowNegative={false}
                  value={draft.targetBatchMebibytes}
                  onChange={(value) =>
                    updateDraft((current) => ({
                      ...current,
                      targetBatchMebibytes: value,
                    }))
                  }
                  disabled={
                    busy ||
                    conflict ||
                    statusError !== undefined ||
                    status.revision === null
                  }
                />
                <Text mt="xs" size="sm" c="dimmed">
                  Effective now: {status.targetBatchMebibytes} MiB
                  {status.overrides.intervalSeconds
                    ? ` · interval ${status.intervalSeconds} seconds (launch override)`
                    : ` · interval ${status.intervalSeconds} seconds`}
                </Text>
              </Accordion.Panel>
            </Accordion.Item>
          </Accordion>

          {!intervalValid && (
            <Text size="sm" c="red">
              Interval must be a whole number from 60 to 86,400 seconds.
            </Text>
          )}
          {!batchValid && (
            <Text size="sm" c="red">
              Batch size must be a whole number from 1 to 1,024 MiB.
            </Text>
          )}
          <Group>
            <Button
              loading={pendingAction === "save-preferences"}
              disabled={
                busy ||
                statusError !== undefined ||
                !isDirty ||
                conflict ||
                !preferencesValid ||
                edit?.revision === null
              }
              onClick={() => {
                setNotice("");
                void savePreferences();
              }}
            >
              Save synchronization preferences
            </Button>
            {isDirty && (
              <Button
                variant="default"
                disabled={busy || (conflict && !canReconcile)}
                onClick={() => {
                  if (conflict) {
                    applyCurrentSettings();
                  } else {
                    setEdit((current) =>
                      current
                        ? {
                            ...current,
                            draft: current.baseDraft,
                            conflict: false,
                            choiceTouched: false,
                          }
                        : current,
                    );
                  }
                  setNotice("");
                  setCustomInterval(false);
                }}
              >
                Discard draft
              </Button>
            )}
          </Group>
        </Stack>
      )}

      <Modal
        opened={disconnectOpen}
        onClose={() => setDisconnectOpen(false)}
        title="Disconnect OneDrive?"
        centered
      >
        <Stack>
          <Text>
            This removes the Companion’s cached OneDrive credentials and
            connection record. It does not revoke Microsoft consent.
          </Text>
          <Text>
            Local history, remote history, synchronization checkpoints and
            prepared publications are kept.
          </Text>
          <Group justify="flex-end">
            <Button
              variant="default"
              disabled={busy}
              onClick={() => setDisconnectOpen(false)}
            >
              Keep connected
            </Button>
            <Button
              color="red"
              loading={pendingAction === "disconnect"}
              disabled={
                busy ||
                statusError !== undefined ||
                connectionUnreadable ||
                synchronizationBusy
              }
              onClick={() => void disconnect()}
            >
              Confirm disconnect
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Card>
  );
}
