import { act, renderHook, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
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

  it("saves the complete preference object with the revision last read", async () => {
    let read = 0;
    let activeStatus = syncStatus();
    const updatedStatus = syncStatus({
      revision: "revision-2",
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

    let succeeded = false;
    await act(async () => {
      succeeded = await result.current.savePreferences({
        enabled: null,
        provider: null,
        intervalSeconds: 900,
        targetBatchMebibytes: 16,
      });
    });

    expect(succeeded).toBe(true);
    expect(api.PUT).toHaveBeenCalledWith("/api/v1/synchronization", {
      body: {
        revision: "revision-1",
        enabled: null,
        provider: null,
        intervalSeconds: 900,
        targetBatchMebibytes: 16,
      },
    });
    expect(result.current.status?.revision).toBe("revision-2");
  });
});
