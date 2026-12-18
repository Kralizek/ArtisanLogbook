import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { OperationalError } from "./status";
import type {
  OneDriveConnectionStatus,
  SynchronizationStatus,
} from "./synchronization";
import { useSynchronization } from "./synchronization";

const api = vi.hoisted(() => ({
  GET: vi.fn(),
  PUT: vi.fn(),
  POST: vi.fn(),
  DELETE: vi.fn(),
}));

vi.mock("./clients", () => ({ operationsClient: api }));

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

function response<T>(data: T) {
  return { data, response: new Response(null, { status: 200 }) } as never;
}

describe("useSynchronization", () => {
  beforeEach(() => {
    api.GET.mockReset();
    api.PUT.mockReset();
    api.POST.mockReset();
    api.DELETE.mockReset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it("reads scheduler and connection status without initiating authentication", async () => {
    api.GET.mockResolvedValueOnce(response(syncStatus())).mockResolvedValueOnce(
      response(connection()),
    );

    const { result } = renderHook(() => useSynchronization());

    await waitFor(() => {
      expect(result.current.status?.revision).toBe("revision-1");
      expect(result.current.connection?.connection).toBe("NotConnected");
    });
    expect(api.GET).toHaveBeenCalledTimes(2);
    expect(api.POST).not.toHaveBeenCalled();
    expect(api.DELETE).not.toHaveBeenCalled();
  });

  it("does not apply an older status response after an explicit refresh", async () => {
    let resolveOldStatus: ((value: unknown) => void) | undefined;
    let resolveOldConnection: ((value: unknown) => void) | undefined;
    api.GET.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveOldStatus = resolve;
        }),
    )
      .mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            resolveOldConnection = resolve;
          }),
      )
      .mockResolvedValueOnce(response(syncStatus({ revision: "revision-2" })))
      .mockResolvedValueOnce(response(connection({ connection: "Connected" })));

    const { result } = renderHook(() => useSynchronization());
    await waitFor(() => expect(api.GET).toHaveBeenCalledTimes(2));
    act(() => result.current.refresh());

    await waitFor(() => {
      expect(result.current.status?.revision).toBe("revision-2");
      expect(result.current.connection?.connection).toBe("Connected");
    });
    await act(async () => {
      resolveOldStatus?.(response(syncStatus({ revision: "revision-1" })));
      resolveOldConnection?.(response(connection()));
    });
    expect(result.current.status?.revision).toBe("revision-2");
    expect(result.current.connection?.connection).toBe("Connected");
  });

  it("saves complete preferences with the revision that belongs to the draft", async () => {
    let read = 0;
    let activeStatus = syncStatus();
    const updatedStatus = syncStatus({
      revision: "revision-3",
      preferences: {
        enabled: null,
        provider: null,
        intervalSeconds: 900,
        targetBatchMebibytes: 16,
      },
    });
    api.GET.mockImplementation(() => {
      read++;
      return Promise.resolve(response(read % 2 ? activeStatus : connection()));
    });
    api.PUT.mockImplementation(() => {
      activeStatus = updatedStatus;
      return Promise.resolve(response(updatedStatus));
    });

    const { result } = renderHook(() => useSynchronization());
    await waitFor(() =>
      expect(result.current.status?.revision).toBe("revision-1"),
    );
    activeStatus = syncStatus({ revision: "revision-2" });
    act(() => result.current.refresh());
    await waitFor(() =>
      expect(result.current.status?.revision).toBe("revision-2"),
    );

    let saved: SynchronizationStatus | undefined;
    await act(async () => {
      saved = await result.current.savePreferences(
        {
          enabled: null,
          provider: null,
          intervalSeconds: 900,
          targetBatchMebibytes: 16,
        },
        "revision-1",
      );
    });

    expect(saved?.revision).toBe("revision-3");
    expect(api.PUT).toHaveBeenCalledWith("/api/v1/synchronization", {
      body: {
        revision: "revision-1",
        enabled: null,
        provider: null,
        intervalSeconds: 900,
        targetBatchMebibytes: 16,
      },
    });
    expect(result.current.status?.revision).toBe("revision-3");
  });

  it("surfaces an HTTP 409 settings conflict without retrying", async () => {
    api.GET.mockImplementation((path: string) =>
      Promise.resolve(
        response(
          path === "/api/v1/synchronization" ? syncStatus() : connection(),
        ),
      ),
    );
    api.PUT.mockResolvedValue({
      error: {
        type: "about:blank",
        title: "Settings conflict",
        status: 409,
        code: "settings-conflict",
      },
      response: new Response(null, { status: 409 }),
    });

    const { result } = renderHook(() => useSynchronization());
    await waitFor(() =>
      expect(result.current.status?.revision).toBe("revision-1"),
    );

    let saved: SynchronizationStatus | undefined;
    await act(async () => {
      saved = await result.current.savePreferences(
        {
          enabled: true,
          provider: "OneDrive",
          intervalSeconds: 900,
          targetBatchMebibytes: 8,
        },
        "revision-0",
      );
    });

    expect(saved).toBeUndefined();
    expect(api.PUT).toHaveBeenCalledTimes(1);
    expect(api.PUT.mock.calls[0][1].body.revision).toBe("revision-0");
    expect(result.current.operationError).toBeInstanceOf(OperationalError);
    expect((result.current.operationError as OperationalError).status).toBe(
      409,
    );
    expect(
      (result.current.operationError as OperationalError).problem.code,
    ).toBe("settings-conflict");
    expect(api.PUT).toHaveBeenCalledTimes(1);
  });

  it("does not let an in-flight status read overwrite a successful mutation", async () => {
    const state = syncStatus();
    api.GET.mockImplementation((path: string) =>
      Promise.resolve(
        response(path === "/api/v1/synchronization" ? state : connection()),
      ),
    );
    const { result } = renderHook(() => useSynchronization());
    await waitFor(() =>
      expect(result.current.status?.revision).toBe("revision-1"),
    );

    let resolveOldStatus: ((value: unknown) => void) | undefined;
    let resolveOldConnection: ((value: unknown) => void) | undefined;
    api.GET.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveOldStatus = resolve;
        }),
    )
      .mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            resolveOldConnection = resolve;
          }),
      )
      .mockResolvedValueOnce(
        response(syncStatus({ revision: "revision-2", enabled: true })),
      )
      .mockResolvedValueOnce(response(connection()));
    act(() => result.current.refresh());
    await waitFor(() => expect(api.GET).toHaveBeenCalledTimes(4));

    const updated = syncStatus({ revision: "revision-2", enabled: true });
    api.PUT.mockResolvedValue(response(updated));
    await act(async () => {
      await result.current.savePreferences(
        {
          enabled: true,
          provider: "OneDrive",
          intervalSeconds: 300,
          targetBatchMebibytes: 8,
        },
        "revision-1",
      );
    });
    await waitFor(() => expect(api.GET).toHaveBeenCalledTimes(6));

    await act(async () => {
      resolveOldStatus?.(response(syncStatus({ revision: "revision-1" })));
      resolveOldConnection?.(response(connection()));
    });
    expect(result.current.status?.revision).toBe("revision-2");
    expect(result.current.status?.enabled).toBe(true);
  });

  it("pauses polling while hidden, refreshes when visible, and stops on unmount", async () => {
    vi.useFakeTimers();
    let hidden = false;
    const signals: AbortSignal[] = [];
    vi.spyOn(document, "visibilityState", "get").mockImplementation(() =>
      hidden ? "hidden" : "visible",
    );
    api.GET.mockImplementation(
      (path: string, options: { signal: AbortSignal }) => {
        signals.push(options.signal);
        return Promise.resolve(
          response(
            path === "/api/v1/synchronization" ? syncStatus() : connection(),
          ),
        );
      },
    );

    const { unmount } = renderHook(() => useSynchronization());
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(api.GET).toHaveBeenCalledTimes(2);

    hidden = true;
    act(() => document.dispatchEvent(new Event("visibilitychange")));
    await act(async () => {
      await vi.advanceTimersByTimeAsync(30_000);
    });
    expect(api.GET).toHaveBeenCalledTimes(2);

    hidden = false;
    act(() => document.dispatchEvent(new Event("visibilitychange")));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(api.GET).toHaveBeenCalledTimes(4);

    unmount();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(30_000);
    });
    expect(api.GET).toHaveBeenCalledTimes(4);
    expect(signals.every((signal) => signal.aborted)).toBe(true);
    vi.useRealTimers();
  });
});
