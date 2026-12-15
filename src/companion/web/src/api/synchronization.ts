import { useEffect, useRef, useState } from "react";
import { operationsClient } from "./clients";
import { OperationalError } from "./status";
import type { components } from "./generated";

export type SynchronizationStatus =
  components["schemas"]["SynchronizationStatus"];
export type OneDriveConnectionStatus =
  components["schemas"]["OneDriveConnectionStatus"];
export type SynchronizationPreferences =
  components["schemas"]["SynchronizationPreferences"];

type PendingAction =
  "save-preferences" | "run" | "sign-in" | "cancel-sign-in" | "disconnect";

type ApiResult<T> = {
  data?: T;
  error?: components["schemas"]["Problem"];
  response: Response;
};

export type SynchronizationController = {
  status?: SynchronizationStatus;
  connection?: OneDriveConnectionStatus;
  statusError?: Error;
  connectionError?: Error;
  operationError?: Error;
  pendingAction?: PendingAction;
  clearOperationError: () => void;
  refresh: () => void;
  savePreferences: (
    preferences: SynchronizationPreferences,
    revision: string,
  ) => Promise<SynchronizationStatus | undefined>;
  requestCycle: () => Promise<boolean>;
  startSignIn: () => Promise<boolean>;
  cancelSignIn: () => Promise<boolean>;
  disconnect: () => Promise<boolean>;
};

function requireData<T>(result: ApiResult<T>, message: string): T {
  if (result.error)
    throw new OperationalError(result.response.status, result.error);
  if (!result.response.ok)
    throw new Error(
      `The Companion request failed (HTTP ${result.response.status}).`,
    );
  if (!result.data) throw new Error(message);
  return result.data;
}

function requestError(failure: unknown, fallback: string): Error {
  return failure instanceof Error ? failure : new Error(fallback);
}

export function useSynchronization(): SynchronizationController {
  const [status, setStatus] = useState<SynchronizationStatus>();
  const [connection, setConnection] = useState<OneDriveConnectionStatus>();
  const [statusError, setStatusError] = useState<Error>();
  const [connectionError, setConnectionError] = useState<Error>();
  const [operationError, setOperationError] = useState<Error>();
  const [pendingAction, setPendingAction] = useState<PendingAction>();
  const [revision, setRevision] = useState(0);
  const statusRef = useRef<SynchronizationStatus | undefined>(undefined);
  const connectionRef = useRef<OneDriveConnectionStatus | undefined>(undefined);
  const mutationGeneration = useRef(0);
  const mutationPending = useRef(false);

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let pending = false;
    let refreshWhenVisible = false;
    const pageHidden = () => document.visibilityState === "hidden";

    async function poll() {
      if (pending || controller.signal.aborted || pageHidden()) return;
      pending = true;
      const generation = mutationGeneration.current;
      let scheduleNext = true;
      try {
        const [statusResult, connectionResult] = await Promise.allSettled([
          operationsClient.GET("/api/v1/synchronization", {
            signal: controller.signal,
          }),
          operationsClient.GET("/api/v1/synchronization/onedrive", {
            signal: controller.signal,
          }),
        ]);
        if (controller.signal.aborted) return;
        if (generation !== mutationGeneration.current) {
          scheduleNext = false;
          return;
        }

        if (statusResult.status === "fulfilled") {
          try {
            const value = requireData(
              statusResult.value,
              "Synchronization status was not returned.",
            );
            statusRef.current = value;
            setStatus(value);
            setStatusError(undefined);
          } catch (failure) {
            setStatusError(
              requestError(failure, "Synchronization status is unavailable."),
            );
          }
        } else {
          setStatusError(
            requestError(
              statusResult.reason,
              "Synchronization status is unavailable.",
            ),
          );
        }

        if (connectionResult.status === "fulfilled") {
          try {
            const value = requireData(
              connectionResult.value,
              "OneDrive connection status was not returned.",
            );
            connectionRef.current = value;
            setConnection(value);
            setConnectionError(undefined);
          } catch (failure) {
            setConnectionError(
              requestError(
                failure,
                "OneDrive connection status is unavailable.",
              ),
            );
          }
        } else {
          setConnectionError(
            requestError(
              connectionResult.reason,
              "OneDrive connection status is unavailable.",
            ),
          );
        }
      } finally {
        pending = false;
        if (!controller.signal.aborted && !pageHidden() && scheduleNext) {
          const running =
            statusRef.current?.state === "Running" ||
            connectionRef.current?.signIn?.state === "Running";
          const delay = refreshWhenVisible ? 0 : running ? 5_000 : 15_000;
          refreshWhenVisible = false;
          timer = setTimeout(() => void poll(), delay);
        }
      }
    }

    function visibilityChanged() {
      clearTimeout(timer);
      if (pageHidden()) return;
      if (pending) refreshWhenVisible = true;
      else void poll();
    }

    document.addEventListener("visibilitychange", visibilityChanged);
    void poll();
    return () => {
      controller.abort();
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", visibilityChanged);
    };
  }, [revision]);

  async function perform<T>(
    action: PendingAction,
    request: () => Promise<ApiResult<T>>,
    update: (value: T) => void,
    message: string,
  ): Promise<T | undefined> {
    if (mutationPending.current) return undefined;
    mutationPending.current = true;
    mutationGeneration.current += 1;
    setPendingAction(action);
    setOperationError(undefined);
    try {
      const value = requireData(await request(), message);
      update(value);
      return value;
    } catch (failure) {
      const error = requestError(
        failure,
        "The synchronization request failed.",
      );
      setOperationError(error);
      return undefined;
    } finally {
      mutationPending.current = false;
      setPendingAction(undefined);
      setRevision((value) => value + 1);
    }
  }

  return {
    status,
    connection,
    statusError,
    connectionError,
    operationError,
    pendingAction,
    clearOperationError: () => setOperationError(undefined),
    refresh: () => setRevision((value) => value + 1),
    savePreferences: (preferences, draftRevision) => {
      if (!draftRevision) {
        setOperationError(
          new Error(
            "Synchronization preferences cannot be saved without the draft settings revision.",
          ),
        );
        return Promise.resolve(undefined);
      }
      return perform(
        "save-preferences",
        () =>
          operationsClient.PUT("/api/v1/synchronization", {
            body: {
              revision: draftRevision,
              enabled: preferences.enabled,
              provider: preferences.provider,
              intervalSeconds: preferences.intervalSeconds,
              targetBatchMebibytes: preferences.targetBatchMebibytes,
            },
          }),
        (value) => {
          statusRef.current = value;
          setStatus(value);
          setStatusError(undefined);
        },
        "Updated synchronization preferences were not returned.",
      );
    },
    requestCycle: async () =>
      (await perform(
        "run",
        () =>
          operationsClient.POST("/api/v1/synchronization/run", {
            body: {},
          }),
        (value) => {
          statusRef.current = value;
          setStatus(value);
          setStatusError(undefined);
        },
        "The synchronization request was not accepted.",
      )) !== undefined,
    startSignIn: async () =>
      (await perform(
        "sign-in",
        () =>
          operationsClient.POST("/api/v1/synchronization/onedrive/sign-in", {
            body: {},
          }),
        (value) => {
          connectionRef.current = value;
          setConnection(value);
          setConnectionError(undefined);
        },
        "The sign-in request was not accepted.",
      )) !== undefined,
    cancelSignIn: async () =>
      (await perform(
        "cancel-sign-in",
        () =>
          operationsClient.DELETE("/api/v1/synchronization/onedrive/sign-in"),
        (value) => {
          connectionRef.current = value;
          setConnection(value);
          setConnectionError(undefined);
        },
        "The sign-in cancellation was not accepted.",
      )) !== undefined,
    disconnect: async () =>
      (await perform(
        "disconnect",
        () => operationsClient.DELETE("/api/v1/synchronization/onedrive"),
        (value) => {
          connectionRef.current = value;
          setConnection(value);
          setConnectionError(undefined);
        },
        "The disconnect request did not complete.",
      )) !== undefined,
  };
}
