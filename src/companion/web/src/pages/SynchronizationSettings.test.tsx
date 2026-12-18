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
    directoryConfigured: false,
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
    clearOperationError: vi.fn(),
    refresh: vi.fn(),
    savePreferences: options.savePreferences ?? vi.fn(async () => undefined),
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
  it("explains how to initialize a confirmed shared destination", () => {
    renderSettings(
      controller({
        status: syncStatus({
          state: "InterventionRequired",
          problem: "InitializationRequired",
        }),
      }),
    );
    expect(
      screen.getByText(/Confirm the shared destination is mounted/),
    ).toHaveTextContent("sync directory run <PATH>");
  });

  it("explains the OneDrive root identity failure without changing directory guidance", () => {
    const { rerender } = renderSettings(
      controller({
        status: syncStatus({
          state: "Backoff",
          problem: "RootUnavailable",
          enabled: true,
          provider: "OneDrive",
        }),
      }),
    );

    expect(
      screen.getByText(
        /connected OneDrive app folder or sync folder is unavailable or has changed identity/,
      ),
    ).toHaveTextContent(
      /disconnect and reconnect only if you intend to change/,
    );

    rerender(
      <MantineProvider env="test">
        <SynchronizationSettings
          synchronization={controller({
            status: syncStatus({
              state: "Backoff",
              problem: "RootUnavailable",
              enabled: true,
              provider: "Directory",
            }),
          })}
        />
      </MantineProvider>,
    );

    expect(
      screen.getByText("Shared directory is unavailable"),
    ).toBeInTheDocument();
  });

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

  it("separates a running cycle start from the previous completed outcome", () => {
    renderSettings(
      controller({
        status: syncStatus({
          state: "Running",
          lastAttemptAt: "2026-11-15T12:00:00Z",
          lastAttempt: {
            outcome: "Failed",
            publishedBatches: 1,
            publishedChanges: 4,
            importedBatches: 0,
            importedChanges: 0,
            blockedStreams: 1,
          },
        }),
      }),
    );

    expect(
      screen.getByText(/Current cycle started:/).parentElement,
    ).not.toHaveTextContent("Failed");
    expect(
      screen.getByText(/Last completed attempt:/).parentElement,
    ).toHaveTextContent("Last completed attempt: Failed");
    expect(
      screen.getByText(/Last completed attempt counts: published batches 1/),
    ).toBeInTheDocument();
  });

  it("preserves nullable defaults and saves a complete explicit preference draft", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({ revision: "revision-2" }),
    );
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
        /No explicit destination choice is saved; the effective choice/,
      ),
    ).toBeInTheDocument();

    await user.click(
      screen.getByRole("combobox", {
        name: "Synchronization choice",
      }),
    );
    await user.click(await screen.findByRole("option", { name: "Disabled" }));
    await user.click(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    );
    await user.click(await screen.findByRole("option", { name: "OneDrive" }));
    await user.click(save);

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: true,
          provider: "OneDrive",
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      ),
    );
    expect(await screen.findByText(/Preferences saved/)).toBeInTheDocument();
  });

  it("can explicitly disable an already-off default and save that decision", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({
        revision: "revision-2",
        preferences: {
          enabled: false,
          provider: null,
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
      }),
    );
    renderSettings(
      controller({
        status: syncStatus({ enabled: false, preferences: null }),
        savePreferences,
      }),
    );

    expect(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    ).toHaveValue("Disabled");
    await user.click(
      screen.getByRole("button", { name: "Set Disabled explicitly" }),
    );
    await user.click(
      screen.getByRole("button", { name: "Save synchronization preferences" }),
    );

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: false,
          provider: null,
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      ),
    );
  });

  it("restores the connection-derived default by clearing enabled and provider", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({ revision: "revision-2" }),
    );
    renderSettings(
      controller({
        status: syncStatus({
          enabled: false,
          provider: "OneDrive",
          source: "Saved",
          preferences: {
            enabled: false,
            provider: null,
            intervalSeconds: 300,
            targetBatchMebibytes: 8,
          },
        }),
        savePreferences,
      }),
    );

    await user.click(
      screen.getByRole("button", { name: "Use connection-derived default" }),
    );
    await user.click(
      screen.getByRole("button", { name: "Save synchronization preferences" }),
    );

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: null,
          provider: null,
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      ),
    );
  });

  it.each([
    { state: "Connected" as const, expected: "OneDrive" },
    { state: "NotConnected" as const, expected: "Disabled" },
  ])(
    "previews the $state connection default instead of the active folder",
    async ({ state, expected }) => {
      const user = userEvent.setup();
      renderSettings(
        controller({
          status: syncStatus({
            enabled: true,
            provider: "Directory",
            directoryConfigured: true,
            overrides: { enabled: true, intervalSeconds: false },
            preferences: {
              enabled: true,
              provider: "Directory",
              intervalSeconds: 300,
              targetBatchMebibytes: 8,
            },
          }),
          connection: connection({ connection: state }),
        }),
      );

      await user.click(
        screen.getByRole("button", { name: "Use connection-derived default" }),
      );
      expect(
        screen.getByRole("combobox", { name: "Synchronization choice" }),
      ).toHaveValue(expected);
      expect(
        screen.getByText("Effective now:").parentElement,
      ).toHaveTextContent("Effective now: On · destination shared folder");
      expect(screen.getByText("Launch option override")).toBeInTheDocument();
    },
  );

  it("does not invent a default when the connection status is unavailable", async () => {
    const user = userEvent.setup();
    renderSettings(
      controller({
        status: syncStatus({
          enabled: true,
          provider: "Directory",
          directoryConfigured: true,
          preferences: {
            enabled: true,
            provider: "Directory",
            intervalSeconds: 300,
            targetBatchMebibytes: 8,
          },
        }),
        connection: connection({ connection: "Unreadable" }),
      }),
    );
    await user.click(
      screen.getByRole("button", { name: "Use connection-derived default" }),
    );
    expect(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    ).toHaveValue("");
    expect(
      screen.getByPlaceholderText("OneDrive connection status unavailable"),
    ).toBeInTheDocument();
  });

  it("preserves null destination choices when saving an unrelated interval edit", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({ revision: "revision-2" }),
    );
    renderSettings(
      controller({
        status: syncStatus({ enabled: false, preferences: null }),
        savePreferences,
      }),
    );

    await user.click(
      screen.getByRole("combobox", { name: "Synchronization interval" }),
    );
    await user.click(
      await screen.findByRole("option", { name: "Every 15 minutes" }),
    );
    await user.click(
      screen.getByRole("button", { name: "Save synchronization preferences" }),
    );

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: null,
          provider: null,
          intervalSeconds: 900,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      ),
    );
  });

  it("keeps a default-restoration draft across external changes and saves null against the latest revision", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({
        enabled: true,
        provider: "OneDrive",
        source: "OneDriveConnection",
        revision: "revision-3",
      }),
    );
    const initial = controller({
      status: syncStatus({
        enabled: false,
        preferences: {
          enabled: false,
          provider: null,
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
      }),
      connection: connection({ connection: "Connected" }),
      savePreferences,
    });
    const { rerender } = renderSettings(initial);

    await user.click(
      screen.getByRole("button", { name: "Use connection-derived default" }),
    );
    rerender(
      <MantineProvider env="test">
        <SynchronizationSettings
          synchronization={{
            ...initial,
            status: syncStatus({
              enabled: true,
              provider: "OneDrive",
              source: "OneDriveConnection",
              preferences: {
                enabled: true,
                provider: "OneDrive",
                intervalSeconds: 900,
                targetBatchMebibytes: 8,
              },
              revision: "revision-2",
            }),
          }}
        />
      </MantineProvider>,
    );

    expect(
      await screen.findByText(/Your draft is preserved/),
    ).toBeInTheDocument();
    expect(screen.getByText("Effective now:").parentElement).toHaveTextContent(
      "Effective now: On · destination OneDrive",
    );
    expect(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    ).toHaveValue("OneDrive");
    const save = screen.getByRole("button", {
      name: "Save synchronization preferences",
    });
    expect(save).toBeDisabled();

    await user.click(screen.getByRole("button", { name: "Keep my changes" }));
    await user.click(save);
    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: null,
          provider: null,
          intervalSeconds: 900,
          targetBatchMebibytes: 8,
        },
        "revision-2",
      ),
    );
  });

  it("offers shared-folder selection only after host configuration and distinguishes external replication", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({
        enabled: true,
        provider: "Directory",
        source: "Saved",
        directoryConfigured: true,
        preferences: {
          enabled: true,
          provider: "Directory",
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        revision: "revision-2",
      }),
    );
    const initial = controller({
      status: syncStatus({ directoryConfigured: false }),
      savePreferences,
    });
    const { rerender } = renderSettings(initial);
    expect(
      screen.getByText(/cannot confirm replication by an external/),
    ).toBeInTheDocument();

    await user.click(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    );
    expect(
      screen.getByRole("option", { name: "Shared folder" }),
    ).toHaveAttribute("aria-disabled", "true");
    await user.keyboard("{Escape}");

    rerender(
      <MantineProvider env="test">
        <SynchronizationSettings
          synchronization={{
            ...initial,
            status: syncStatus({
              directoryConfigured: true,
              preferences: {
                enabled: false,
                provider: null,
                intervalSeconds: 300,
                targetBatchMebibytes: 8,
              },
            }),
          }}
        />
      </MantineProvider>,
    );
    await user.click(
      screen.getByRole("combobox", { name: "Synchronization choice" }),
    );
    await user.click(
      await screen.findByRole("option", { name: "Shared folder" }),
    );
    await user.click(
      screen.getByRole("button", { name: "Save synchronization preferences" }),
    );

    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: true,
          provider: "Directory",
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      ),
    );
  });

  it("preserves a dirty field and adopts untouched fields from an external revision", async () => {
    const user = userEvent.setup();
    const savePreferences = vi.fn(async () =>
      syncStatus({ revision: "revision-3" }),
    );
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
    const save = screen.getByRole("button", {
      name: "Save synchronization preferences",
    });
    expect(save).toBeDisabled();
    expect(
      screen.getByRole("combobox", { name: "Synchronization interval" }),
    ).toHaveValue("Every 15 minutes");
    expect(savePreferences).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Keep my changes" }));
    await user.click(save);
    await waitFor(() =>
      expect(savePreferences).toHaveBeenCalledWith(
        {
          enabled: true,
          provider: "OneDrive",
          intervalSeconds: 900,
          targetBatchMebibytes: 16,
        },
        "revision-2",
      ),
    );
  });
});
