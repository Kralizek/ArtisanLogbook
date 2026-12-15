import { MantineProvider } from "@mantine/core";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type {
  OneDriveConnectionStatus,
  SynchronizationController,
  SynchronizationStatus,
} from "../api/synchronization";
import { SynchronizationSettings } from "./SynchronizationSettings";

function syncStatus(
  overrides: Partial<SynchronizationStatus> = {},
): SynchronizationStatus {
  return {
    state: "Waiting",
    problem: null,
    enabled: false,
    provider: null,
    source: "Default",
    intervalSeconds: 300,
    targetBatchMebibytes: 8,
    preferences: null,
    overrides: { enabled: false, intervalSeconds: false },
    revision: "revision-1",
    configurationGeneration: 0,
    lastAttemptAt: null,
    lastSuccessAt: null,
    nextAttemptAt: null,
    consecutiveFailures: 0,
    attempts: 0,
    lastAttempt: null,
    progress: null,
    ...overrides,
  };
}

function connection(
  overrides: Partial<OneDriveConnectionStatus> = {},
): OneDriveConnectionStatus {
  return {
    connection: "NotConnected",
    accessMode: null,
    signIn: null,
    ...overrides,
  };
}

function controller(
  options: {
    status?: SynchronizationStatus;
    connection?: OneDriveConnectionStatus;
    savePreferences?: SynchronizationController["savePreferences"];
    requestCycle?: SynchronizationController["requestCycle"];
    startSignIn?: SynchronizationController["startSignIn"];
  } = {},
): SynchronizationController {
  return {
    status: options.status ?? syncStatus(),
    connection: options.connection ?? connection(),
    statusError: undefined,
    connectionError: undefined,
    operationError: undefined,
    pendingAction: undefined,
    refresh: vi.fn(),
    savePreferences: options.savePreferences ?? vi.fn(async () => false),
    requestCycle: options.requestCycle ?? vi.fn(async () => false),
    startSignIn: options.startSignIn ?? vi.fn(async () => false),
    cancelSignIn: vi.fn(async () => false),
    disconnect: vi.fn(async () => false),
  };
}

function renderSettings(synchronization: SynchronizationController) {
  return render(
    <MantineProvider env="test">
      <SynchronizationSettings synchronization={synchronization} />
    </MantineProvider>,
  );
}

beforeEach(() => {
  Element.prototype.scrollIntoView = vi.fn();
});

describe("SynchronizationSettings", () => {
  it("keeps an unknown backlog distinct from zero and never treats HTTP acceptance as completion", async () => {
    const user = userEvent.setup();
    const requestCycle = vi.fn(async () => true);
    renderSettings(
      controller({
        status: syncStatus({
          state: "Backoff",
          problem: "Network",
          lastAttemptAt: "2026-10-02T10:00:00Z",
          lastAttempt: {
            outcome: "Failed",
            publishedBatches: null,
            publishedChanges: null,
            importedBatches: null,
            importedChanges: null,
            blockedStreams: null,
          },
        }),
        requestCycle,
      }),
    );

    expect(screen.getByText("Not yet observed")).toBeInTheDocument();
    expect(
      screen.getByText("No successful cycle recorded"),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/published batches Not reported/),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Synchronize now" }));
    expect(requestCycle).toHaveBeenCalledOnce();
    expect(
      await screen.findByText(/does not mean synchronization has completed/),
    ).toBeInTheDocument();
  });

  it("preserves nullable defaults and saves a complete explicit preference draft", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () => true);
    renderSettings(
      controller({
        status: syncStatus({
          enabled: true,
          provider: "OneDrive",
          source: "OneDriveConnection",
          preferences: null,
        }),
        savePreferences,
      }),
    );

    const save = screen.getByRole("button", {
      name: "Save synchronization preferences",
    });
    expect(save).toBeDisabled();
    expect(
      screen.getByText(
        /Use destination default.*different from an explicit off setting/,
      ),
    ).toBeInTheDocument();

    await user.click(
      screen.getByRole("combobox", {
        name: "Automatic synchronization preference",
      }),
    );
    await user.click(await screen.findByRole("option", { name: "On" }));
    await user.click(
      screen.getByRole("combobox", { name: "Synchronization destination" }),
    );
    await user.click(await screen.findByRole("option", { name: "OneDrive" }));
    await user.click(save);

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith({
        enabled: true,
        provider: "OneDrive",
        intervalSeconds: 300,
        targetBatchMebibytes: 8,
      }),
    );
    expect(await screen.findByText(/Preferences saved/)).toBeInTheDocument();
  });

  it("preserves a dirty field and adopts untouched fields from an external revision", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () => true);
    const initial = controller({
      status: syncStatus({
        preferences: {
          enabled: false,
          provider: null,
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
      }),
      savePreferences,
    });
    const { rerender } = renderSettings(initial);

    await user.click(
      screen.getByRole("combobox", { name: "Synchronization interval" }),
    );
    await user.click(
      await screen.findByRole("option", { name: "Every 15 minutes" }),
    );
    rerender(
      <MantineProvider env="test">
        <SynchronizationSettings
          synchronization={{
            ...initial,
            status: syncStatus({
              revision: "revision-2",
              source: "Saved",
              enabled: true,
              provider: "OneDrive",
              intervalSeconds: 3600,
              preferences: {
                enabled: true,
                provider: "OneDrive",
                intervalSeconds: 3600,
                targetBatchMebibytes: 16,
              },
            }),
          }}
        />
      </MantineProvider>,
    );

    expect(
      await screen.findByText(/Your draft is preserved/),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Keep my changes" }));
    await user.click(
      screen.getByRole("button", { name: "Save synchronization preferences" }),
    );
    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith({
        enabled: true,
        provider: "OneDrive",
        intervalSeconds: 900,
        targetBatchMebibytes: 16,
      }),
    );
  });
});
