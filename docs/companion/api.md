# Companion local HTTP API

`artisanlogbook serve` hosts a versioned, loopback-only HTTP API (`/api/v1`) for
operational visibility, source discovery, monitoring, and asynchronous imports. It is
implemented with ASP.NET Core Minimal APIs and **MinimalOpenAPI**: the contract in
`src/companion/src/Runtime/Api/Contracts/openapi.yaml` generates the endpoint
base classes, and the same document is published by the running host.

The same host exposes canonical crafting history through the separate read-only
[GraphQL API](graphql.md); it does not replace these operational endpoints.

## Starting the API and port selection

```bash
artisanlogbook serve            # preferred port from settings (default 48721)
artisanlogbook serve --port 5050
```

On startup the Companion tries `127.0.0.1:<preferred port>`. If another process
owns that port, it asks the operating system for a free loopback port instead.
Any other startup failure is not masked. The port setting is only a preference:
fallback never rewrites persisted settings. The actual URL is printed and logged:

```text
Artisan Logbook API: http://127.0.0.1:48721/api/v1 (OpenAPI: http://127.0.0.1:48721/openapi/v1.yaml)
```

The server binds IPv4 loopback only and never a wildcard or LAN address.

## Endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/health` | 200 when canonical history is available and running; 503 while starting, stopping or history is unavailable |
| GET | `/api/v1/status` | Version, lifecycle state, canonical-history availability and counts, independent application-state capability, safe failure info |
| GET | `/api/v1/games/{context}` | Resolve one canonical context ID or supported-game alias to derived identity/display metadata; does not require history or SQLite |
| GET | `/api/v1/sources` | Discovered SavedVariables sources with stable ids (`src_…`) and discovery diagnostics |
| GET | `/api/v1/installations` | Server-discovered installation candidates, configured selection and startup-only active count; no filesystem paths |
| PUT | `/api/v1/installations` | Revision-checked selection of opaque server-known candidate tokens; restart required for new roots to take effect |
| GET | `/api/v1/monitoring` | Saved/effective preferences, override indicators, monitoring state and diagnostics |
| PUT | `/api/v1/monitoring` | Persist monitoring preferences and apply their effective values |
| POST | `/api/v1/monitoring/reconcile` | Request reconciliation while enabled; returns 202 with status `Location` |
| GET | `/api/v1/imports?limit=N` | Recent import operations (1–100, default 20), newest first |
| GET | `/api/v1/imports/{id}` | One operation, or 404 |
| POST | `/api/v1/imports` | Start an import; returns 202 with `Location` |
| GET | `/api/v1/synchronization` | Saved/effective automatic synchronization preferences, overrides, state, schedule, last attempt and progress |
| PUT | `/api/v1/synchronization` | Revision-checked synchronization preferences, applied to the running host without a restart |
| POST | `/api/v1/synchronization/run` | Request a synchronization cycle through the scheduler; returns 202 with status `Location` |
| GET, DELETE | `/api/v1/synchronization/onedrive` | Safe OneDrive connection and sign-in state, or disconnect OneDrive |
| POST, DELETE | `/api/v1/synchronization/onedrive/sign-in` | Start (202) or cancel the background system-browser sign-in |
| GET | `/api/v1/games/{context}/entity-preferences` | List recipe and item preferences for one exact context |
| PUT | `/api/v1/games/{context}/entity-preferences/{Recipe\|Item}/{id}/pin` | Set one entity's pinned state |
| PUT | `/api/v1/games/{context}/entity-preferences/{Recipe\|Item}/{id}/hidden` | Set one entity's hidden state |
| GET | `/api/v1/saved-investigations` | List the global saved-investigation catalogue metadata |
| GET, POST | `/api/v1/games/{context}/saved-investigations` | List metadata or create an investigation in one exact context |
| GET, DELETE | `/api/v1/saved-investigations/{id}` | Retrieve or revision-check and delete a saved investigation |
| PUT | `/api/v1/saved-investigations/{id}` | Atomically update name and versioned JSON definition using the expected revision |
| GET | `/openapi/v1.yaml` | OpenAPI 3.0 document |

Enum values are serialized as written in the OpenAPI document (for example `Running`,
`Completed`). Errors use `application/problem+json` with a stable `code` extension
(for example `invalid-request`, `invalid-source-id`, `invalid-limit`, `unknown-source`,
`unknown-operation`, `no-sources`, `source-busy`, `import-capacity-exceeded`,
`checkpoint-capacity-exceeded`,
`application-stopping`, `host-not-allowed`, `origin-not-allowed`,
`client-header-required`, `unsupported-content-type`, `request-too-large`,
`application-state-unavailable`, `internal-error`).

Source ids identify a discovered `SavedVariables` file; they are not GameContext
identities and no project or progression track is inferred from the installation
directory. Responses never include filesystem paths, account names, raw
SavedVariables, or stack traces.

`{context}` is a complete GameContext locator under `/api/v1/games/`, not just
a project ID. The current friendly aliases are `retail` and `forever` for their
base contexts; `/api/v1/games/1/...` and `/api/v1/games/retail/...` resolve to
the same identity. All other contexts use their canonical identifier as the
route alias, including progression tracks such as `18-Hardcore` and unknown
positive project IDs such as `98765`. Canonical IDs remain valid even when a
friendly alias exists. Unsupported project IDs and progression tracks remain
representable, but receiving metadata does not imply capture or analytical
capability support.

The canonical identifier is authoritative public identity; `routeAlias` is
for readable browser navigation. Invalid locators return an explicit 400
problem response; the API never falls back to another or remembered context.
Aliases are derived without consulting history or SQLite and are stable across
imports and restarts. `/api/v1/games/{context}` returns `canonicalId`,
`routeAlias`, `displayName`, `project` and the optional exact
`progressionTrack`. The same metadata is nested under
`/api/v1/status`'s `history.gameContexts[].context`. The GraphQL opaque `id`
remains a separate history identity.

Canonical IDs retain the `{project}-{progressionTrack}` form for ordinary
ASCII track names. Within a track suffix, ASCII letters, digits, `.`, `_` and
`-` remain literal; each other UTF-16 code unit is encoded as `~` plus four
uppercase hexadecimal digits. Thus spaces, Unicode, reserved characters,
literal `~` sequences and even individual surrogate code units round-trip
without case folding or ambiguous percent decoding. The decoder accepts only
the unique canonical spelling. For example, `18-Hardcore` remains unchanged,
while a slash in a track is represented as `~002F`.

## Examples

```bash
BASE=http://127.0.0.1:48721

curl -s $BASE/api/v1/health
curl -s $BASE/api/v1/status
curl -s $BASE/api/v1/sources

# Import every discovered source (or pass {"sourceId":"src_…"} for one)
curl -si -X POST $BASE/api/v1/imports \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{}'

# Poll the operation named in the Location header until status is Completed/Failed/Cancelled
curl -s $BASE/api/v1/imports/<id>
```

An import is accepted immediately (202) and runs on a bounded background worker,
independent of the request. Operations move through `Queued`, `Running`, then
`Completed`, `Failed` or `Cancelled`; `outcome` (`Successful`, `Partial`, `Failed`)
and per-source counts and diagnostics mirror the C07 import result. The `origin`
field is `Manual` for explicit HTTP imports and `Automatic` for imports admitted by
monitoring. Re-importing an unchanged source is idempotent (observations are
reported as already present).
Each source's nullable `counts.distinctRecipeCount` counts distinct (GameContext,
recipe ID) pairs among **accepted source craft observations**, including replays
and enrichment, not only newly inserted crafts. Unknown recipe IDs and historical
aggregate-only coverage are excluded. It is null for rejected/failed imports or
while pending, and zero for a successful import with no known recipes. Nullable
`gameContexts` lists canonical context IDs from accepted source crafts, including
crafts with unknown recipe IDs; it is null until a successful import and may be
empty for an accepted source with no crafts. Source paths and client directory
labels never establish context identity.

## Monitoring

Monitoring is **enabled by default**. An explicit saved or invocation-level
disable remains authoritative; omitted preferences in older version-1 settings
use the one-hour (3600-second) periodic fallback default without rewriting the file.
The GET response reports `preferences`,
`effective`, and `overrides` separately. Invocation options retain precedence:
for example, `serve --monitoring false` allows saving an enabled preference but
does not enable the current host. Interval overrides are reported independently.

```bash
curl -s $BASE/api/v1/monitoring

curl -si -X PUT $BASE/api/v1/monitoring \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{"enabled":true,"reconciliationIntervalSeconds":3600}'

curl -si -X POST $BASE/api/v1/monitoring/reconcile \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{}'
```

PUT requires both properties, with an interval of 1–86400 seconds. It saves
through the existing settings store before changing the effective configuration.
Invalid requests return 400; invalid/unsupported/concurrently changed settings
return 409 `settings-conflict`; persistence failure returns 503
`settings-save-failed`. A failed save does not change the running configuration.
Only monitoring preferences are applied at runtime. Other externally changed
settings are preserved in the saved file, but installation roots and HTTP binding
remain invocation-scoped until restart; there is no partial settings-file hot reload.

Enabling starts discovery immediately. Source-specific filesystem bursts are
coalesced for 250 ms, and the configured periodic interval recovers missed
notifications and unavailable installations. Stable content is identified by its
bytes, not just timestamps. Automatic and manual imports share C11's bounded
single-worker queue, C10 admission, and C07 transactional ingestion.
Watchers continue to respond promptly; the one-hour default is not an hourly
debounce. If watchers fail or miss events, new content may be found as late as
the next full periodic check. Explicit saved/CLI intervals keep their values.

## Installation setup

The browser's Companion management page discovers/selects candidate WoW
installation roots without exposing private paths or accepting client-supplied
paths. `GET /api/v1/installations` inspects bounded standard installation hints
and includes previously saved roots (even when temporarily offline). The
response contains `revision`, `candidates` (`token`, safe generic `label`,
`configured`), `configuredRoots`, `activeRoots` and `restartRequired`.
Tokens represent only currently server-known roots; they are not source IDs or
GameContexts. Use the complete desired selection, not an incremental toggle:

```bash
curl -si -X PUT $BASE/api/v1/installations \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{"revision":"<GET revision>","candidateTokens":["<GET token>"]}'
```

The revision guards concurrent settings changes. Unknown/duplicate tokens or
arbitrary paths return 400; stale settings, invalid settings or a vanished new
candidate return 409; a persistence failure returns 503. Monitoring and HTTP
preferences are preserved. **Restart `serve` after changing installations**:
source discovery, monitoring, and manual imports continue to use startup roots
until then. Empty selections are allowed. The CLI `init` wizard supports manual
paths outside the bounded hints; it uses the same validated settings file.
Local Host, Origin and client-header security also applies to these endpoints.

POST accepts an **invalidation**, not a new import operation. Repeated requests
may become one pass. Its `Location` is `/api/v1/monitoring`; inspect `/api/v1/imports`
for accepted imports. Disabled monitoring returns 409 `monitoring-disabled`;
explicit manual imports remain available. Disabling disposes producers and
cancels inspection, but does not revoke already accepted imports.

States are `Disabled`, `Starting`, `Reconciling`, `Active`, `Degraded`, `Stopping`,
and `Stopped`. The last reconciliation time/counts are null before a completed
pass. `pendingSources` describes unresolved observed content or inspection
failures, not a second import queue. `checkpointSavePending` distinguishes a
successful import whose monitoring metadata has not yet been acknowledged.
Diagnostics are bounded to 50 entries with `diagnosticsTruncated`; they never
contain source paths or account names.

Successful file-import fingerprints are persisted only after C07 reports success.
Checkpoint save failure retains receipts and retries without another import.
Watchers and transient failures retry on a two-second cadence; persistence
maintenance checks run every second, including when monitoring is disabled.
Monitoring metadata is bounded to 4096 sources, with constant state per source.
Durably acknowledged, absent, inactive sources can be pruned without removing
canonical history. Reappearance after pruning may cause an idempotent reimport.

The database-scoped `<database>.monitoring.json` sidecar is an ingestion
optimization, not authoritative history. Keep it with the matching database.
After manually replacing/restoring a database, remove its sidecar while the host
is stopped to force reconciliation rather than reuse checkpoints from a different
history. Invalid sidecars fail startup explicitly; back them up before repair.
Atomic replacement follows the settings persistence convention, not a portable
cross-file or power-loss transaction. Failed final persistence fails graceful
shutdown; a later restart conservatively repeats any unacknowledged ingestion.

See [event flow and component ownership](rx-monitoring-architecture.md) for the
implementation invariants, and [monitoring.http](../../src/companion/src/Runtime/monitoring.http)
for executable request examples.

## Synchronization

These endpoints manage C10 automatic synchronization in the running host. They
do not implement synchronization: requests go to the single C10 scheduler, which
runs C08 cycles with the host's one history writer, so there is never a second
concurrent cycle or `HistoryStore`. Reads answer from in-memory runtime state,
the settings file and the local OneDrive connection record; they never
authenticate, contact OneDrive or wait for a cycle. Responses contain no
credentials, tokens, authentication URLs, account names, account/drive/item
identifiers, shared-directory paths, raw provider errors or internal objects.
See [synchronization.http](../../src/companion/src/Runtime/synchronization.http)
for executable examples.

```bash
curl -s $BASE/api/v1/synchronization

curl -si -X PUT $BASE/api/v1/synchronization \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{"revision":"<GET revision>","enabled":true,"provider":"OneDrive","intervalSeconds":300,"targetBatchMebibytes":32}'

curl -si -X POST $BASE/api/v1/synchronization/run \
  -H 'X-Artisan-Logbook-Client: curl' -H 'Content-Type: application/json' -d '{}'
```

### Status

`GET /api/v1/synchronization` (also the body of PUT and run responses):

| Field | Meaning |
|---|---|
| `state` | Current state, see below |
| `problem` | Structured cause (`ConfigurationRequired`, `AuthenticationRequired`, `Network`, `Throttled`, `Server`, `Unavailable`, `PermissionDenied`, `QuotaExceeded`, `RootUnavailable`, `NamespaceUnavailable`, `InitializationRequired`, `Integrity`, `ConfigurationChanged`, `Busy`, `RemoteRejected`, `RequestRejected`, `Unexpected`); null when none |
| `enabled`, `provider`, `source` | Effective configuration and where it came from: `Invocation` (`serve` options), `Saved`, `OneDriveConnection` (no explicit choice and a connection exists) or `Default` |
| `intervalSeconds`, `targetBatchMebibytes` | Effective interval and batch target |
| `preferences` | Persisted preferences (`enabled` null means no explicit choice), read from the same settings snapshot as `revision`; null when none were saved or settings cannot be read. They can differ from the effective values (see below) |
| `directoryConfigured` | True when the readable settings snapshot contains a shared-directory path; false if none is present or settings cannot be read. Does not expose the path or test accessibility |
| `overrides` | `enabled`/`intervalSeconds` are true when a `serve` option overrides the saved value |
| `revision` | Opaque settings revision required by PUT; null when settings cannot be read |
| `configurationGeneration` | Increases whenever the running configuration changes |
| `lastAttemptAt`, `lastSuccessAt`, `nextAttemptAt` | Schedule; while `Running`, `lastAttemptAt` is the current cycle's start and `lastAttempt` still describes the previous finished cycle. Otherwise it is the most recent attempt start. `nextAttemptAt` is the earliest start allowed by spacing, backoff, Retry-After and holds, and null while disabled, unconfigured, running, faulted or stopping |
| `consecutiveFailures`, `attempts` | Failures since the last success; attempts finished since the host started |
| `lastAttempt` | The most recent finished attempt only: `outcome` (`Completed`, `CompletedWithIssues`, `Failed`, `Superseded`) and that attempt's counts (`publishedBatches`, `publishedChanges`, `importedBatches`, `importedChanges`, `blockedStreams`). Counts are null when the attempt ended before synchronization reported them |
| `progress` | Local backlog (`pendingPublications`, `unpublishedChanges`, `observedAt`) observed by the last completed cycle against the current destination; null until one completes. Later imports are not included |

Unknown values are null, never zero. `lastAttempt` describes the most recent
finished attempt, not necessarily the cycle named by `lastAttemptAt` while
running, and never represents durable progress: a superseded or failed attempt
leaves `progress` unchanged.

| State | Meaning | Next step for a client |
|---|---|---|
| `Disabled` | Effectively off: an explicit or invocation disable, or no saved choice and no OneDrive connection | Enable, or connect OneDrive |
| `ConfigurationRequired` | Enabled without a usable destination (for example OneDrive enabled but not connected); held until the configuration changes | Connect OneDrive or choose a destination |
| `Waiting` | Idle until `nextAttemptAt` | — |
| `Running` | A cycle is in progress | Poll |
| `Backoff` | A transient failure (`Network`, `Throttled`, `Server`, `Unavailable`, `Busy`, or an unavailable shared-directory root/namespace); retries automatically at `nextAttemptAt`, never earlier than a provider Retry-After | Wait |
| `AuthenticationRequired` | Credentials expired or were revoked; held, no background sign-in | Sign in |
| `InterventionRequired` | A failure needing attention (permission, quota, integrity, OneDrive identity mismatch, first-time directory initialization…); retried at most hourly, sooner after a configuration or connection change | Fix the cause |
| `CompletedWithIssues` | The cycle completed but some remote streams are blocked; `lastAttempt.blockedStreams` counts them | Inspect with `sync status` |
| `Faulted` | The scheduler stopped unexpectedly; local imports and queries continue | Restart `serve` |
| `Stopping` | The host is shutting down | — |

### Preferences

`PUT /api/v1/synchronization` requires all of `revision`, `enabled`
(true, false or null), `provider` (`OneDrive`, `Directory` or null),
`intervalSeconds` (60–86400) and `targetBatchMebibytes` (1–1024). It saves the
complete synchronization preferences through the revision-checked settings
store, preserving all other settings, and only then applies them to the running
worker. Errors: 400 `invalid-synchronization-preferences` (also `enabled: true`
without a provider); 409 `settings-conflict` (stale revision or invalid
settings file) or `directory-not-configured`; 503 `settings-save-failed` or
`application-stopping`. A failed request never changes the running configuration.

- `enabled: null` is no explicit choice: a OneDrive connection enables
  synchronization. `enabled: false` is an explicit disable a connection never
  overrides.
- `Directory` can only be selected when a shared directory is already saved;
  the path is kept but never accepted or returned over HTTP. Configure it with
  the Windows desktop tray's native picker or run
  `artisanlogbook sync directory enable <PATH>` on that computer. Choosing
  `OneDrive` or no provider keeps the saved path, so the directory can be
  selected again later without the CLI. The native picker applies only the path
  to the running scheduler; unrelated CLI preferences remain pending.
- `serve --sync`/`--sync-interval` remain authoritative for the running host;
  the saved value is reported in `preferences` and `overrides`.
- Preferences changed with the CLI while `serve` runs are persisted but not
  hot-reloaded: `preferences` and `revision` show them immediately, while the
  effective fields keep the running configuration until a restart or the next
  successful PUT. A PUT always presents the revision whose `preferences` the
  client displayed, so an external change can never be overwritten unknowingly:
  a client still holding the earlier revision receives `settings-conflict` and
  must read again.

Changes during a cycle are deterministic. Disabling or changing the
destination cancels the active cycle; it is reported as `Superseded` and never
overwrites the newer state, failures or progress. Changing only the interval or
batch target lets the cycle finish; the new interval applies from the last
success and the batch target from the next cycle. A new destination starts with
a fresh schedule (no inherited failures, backoff or holds, but still minimum
spacing) and reports no `progress` until it completes a cycle. A destination is
the shared directory or the connected OneDrive location (application, account,
drive and app folder): signing in again to the same location keeps its state,
while disconnecting and connecting a different account starts fresh. Provider
Retry-After deadlines are remembered per destination for as long as they apply,
including those received by a superseded attempt, so switching destinations,
disabling and re-enabling, or signing in again never bypasses one. Local history,
synchronization identities, checkpoints and prepared publications are always
kept, so re-enabling resumes where synchronization stopped.

### Synchronize now

`POST /api/v1/synchronization/run` with `{}` asks the scheduler for a cycle and
returns 202 with `Location: /api/v1/synchronization`. Requests coalesce and skip
the local-change trigger delay, but minimum cycle spacing (30 seconds), backoff,
provider Retry-After deadlines and intervention holds still apply: compare
`nextAttemptAt`. A request during a running cycle is served by the next cycle.
Errors: 409 `synchronization-disabled`, `configuration-required` or
`synchronization-faulted`; 503 `application-stopping`.

### OneDrive connection

`GET /api/v1/synchronization/onedrive` returns `connection` (`Connected`,
`NotConnected`, `Unreadable`), `accessMode` (`AppFolder`, `FullDrive`) and
`signIn`, the latest sign-in started through this host: `state` (`Running`,
`Succeeded`, `Failed`, `Cancelled`), `startedAt`, `finishedAt` and `failure`
(`code` and a safe message).

`POST /api/v1/synchronization/onedrive/sign-in` with `{}` returns 202 and
starts a bounded (five-minute) background sign-in in the system browser of the
computer running the Companion, using the authorization-code flow with PKCE. The
request does not wait for the user; poll the `Location`
(`/api/v1/synchronization/onedrive`). The sign-in holds the cross-process
synchronization lock, so no cycle or CLI connection command runs concurrently,
but status, local imports and queries remain available. It uses the app-folder
permission, or the permission of an existing connection, and never escalates;
an existing connection accepts only the same Microsoft account and application
registration. A successful first connection enables synchronization in the
running host unless it was explicitly disabled. 409 codes: `sign-in-running`,
`synchronization-busy`, `onedrive-connection-unreadable`; 503
`application-stopping`.

`DELETE /api/v1/synchronization/onedrive/sign-in` cancels it (202, or 409
`sign-in-not-running`). Failure codes: `different-account`,
`sign-in-timed-out`, `sign-in-declined`, `app-folder-permission-denied`,
`app-folder-unavailable`, `network`, `secure-storage-unavailable`,
`authentication-failed`, `unexpected`. Shutting down cancels a running sign-in.

`DELETE /api/v1/synchronization/onedrive` disconnects like
`sync onedrive logout`: it releases an explicitly enabled OneDrive preference to
"no explicit choice" (so a later sign-in enables it again), then removes cached
credentials and the connection record. Local and remote history, checkpoints and
prepared publications are kept. It succeeds when already disconnected. 409
`sign-in-running`, `synchronization-busy` or `onedrive-connection-unreadable`;
503 `settings-save-failed` (nothing changed), `disconnect-failed` or
`application-stopping`.

Advanced options stay in the CLI: device-code sign-in, `--full-drive` and
`--client-id`. Directory paths are configured locally by the tray or CLI.

## Local access and security

The API is a privileged local interface and defends against browser-driven access:

- Only `Host` values `127.0.0.1`, `localhost` and `[::1]` are accepted (DNS-rebinding defense).
- Requests with a cross-site `Sec-Fetch-Site` or a foreign `Origin` are rejected with 403. CORS is not enabled, so browsers cannot read responses cross-origin.
- `POST` and `PUT` require the `X-Artisan-Logbook-Client` header (any non-empty value), which cross-site forms cannot send and which forces a CORS preflight that is denied, plus `Content-Type: application/json` and a `Content-Length`. The REST body limit is 4 KiB; `/graphql` has a 16 KiB limit. Only the protected bodyless `DELETE` operations are additionally enabled; other mutation methods return 405.
- Saved-investigation `POST` and `PUT` bodies may be up to 300 KiB at the HTTP boundary; individual JSON definitions are additionally limited to 256 KiB and depth 32. Protected `DELETE` requires the client header and must be bodyless.
- Clients cannot supply paths; unknown or malformed source ids are rejected.
- Responses carry `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`.

Terminal tools and local scripts send the client header on `POST` and `PUT`.

## Application state

Mutable application data is a separate capability from canonical history
queries. It is persisted by `application-state.sqlite3` in the per-user
application data directory, independently of the selected DuckDB history path.
Recipe and item preferences are qualified by the complete structured
`GameContext` and entity ID. Their REST response `context` is the canonical
string ID. Context is supplied by the route, not repeated in mutation bodies.
Pin and hide are independent desired-state values; repeating a
mutation is harmless, and changing one never overwrites the other. Preferences
do not alter capture, canonical history, or analytical totals.

Entity mutation routes use the recipe/item `blizzardId` and the `game`
metadata returned by GraphQL. `game.canonicalId` is the canonical context
identity and `game.routeAlias` is the preferred REST/browser route segment.
Clients do not decode opaque GraphQL entity IDs, construct context strings, or
slugify project/track names. The entity kind remains explicit in the route,
and the complete game context keeps overlapping numeric IDs isolated.

For example, `PUT /api/v1/games/retail/entity-preferences/Recipe/441/pin`
accepts `{"pinned":true}`. The equivalent route using canonical identity is
`/api/v1/games/1/entity-preferences/Recipe/441/pin`.

The last-selected context, theme, sidebar presentation, and other browser
preferences belong in browser-local storage, not this API. Active context,
filters, and unsaved investigation state belong to each URL/browser tab. C12
context-qualified routes take precedence over a browser's remembered startup
context; tabs remain independent.

Saved investigations persist a named, versioned JSON object—not query results.
The relational envelope owns the authoritative context, name, stable ID,
timestamps, and optimistic-concurrency revision; the JSON document owns the
analytical definition and cannot contain its own top-level `context`. Listing
returns metadata only; fetch the selected definition by ID. The Companion
preserves nested and unknown definition fields, but only checks that the
document is an object, has no duplicate property names, stays within 256 KiB
and depth 32, and has a positive definition version. It does not claim that a
definition is a valid or executable C12 investigation. Relative and fixed date
periods remain unchanged JSON; storage does not resolve them.

Create with `POST /api/v1/games/{context}/saved-investigations`, for example
`/api/v1/games/retail/saved-investigations`, then retain the returned `id` and
`revision`. The context is derived from the route and immutable after creation.
The request contains only editable investigation data:

```json
{
  "name": "90-day review",
  "definitionVersion": 1,
  "definition": { "period": { "kind": "relative", "days": 90 } }
}
```

The global `GET /api/v1/saved-investigations` remains a management catalogue;
it does not create unscoped investigations. A complete update sends
the name and definition together with the revision last read:

```bash
curl -s -X PUT "$BASE/api/v1/saved-investigations/<id>" \
  -H 'X-Artisan-Logbook-Client: curl' \
  -H 'Content-Type: application/json' \
  -d '{"name":"90-day review","definitionVersion":1,"definition":{"period":{"kind":"relative","days":90}},"revision":1}'
```

Name and definition update atomically with a single revision increment. A stale revision returns 409
`investigation-revision-conflict`; a missing ID returns 404
`unknown-investigation`. Deletion uses `?revision=N` and no request body.
Application-state persistence failures return a redacted 503
`application-state-unavailable`, not a database path or raw exception.

The runtime uses `Microsoft.Data.Sqlite` and Dapper. The native SQLite library
is part of the self-contained distribution, so users need no database service
or SQLite installation. SQLite's `user_version` tracks physical schema
compatibility independently from the JSON definition version and investigation
revision. First schema creation and its application/version markers commit in
one SQLite transaction. A genuinely empty file left by interrupted first
initialization can be initialized on restart; any non-empty unknown, corrupt,
or unsupported database is preserved and reported, never automatically replaced.

If SQLite application-state initialization fails, the Companion remains running
when canonical history is healthy. `/api/v1/status` reports the degraded
application-state capability, while affected operations return explicit 503
`application-state-unavailable`; they never return fake empty collections.
Resolve or restore the database and restart the Companion to reinitialize it.
This status is initialization/lifecycle availability; a later SQLite operation
failure is reported by the affected request and does not permanently change the
capability status or trigger background health checks.
This does not affect history collection, imports, analytical queries, or
embedded assets. See [Runtime ownership and
lifecycle](../../src/companion/src/Runtime/README.md#host-composition-and-ownership)
for the C10/C11 boundary and DuckDB independence.

The OpenAPI contract uses standard reusable path-parameter and
`components.responses` references without YAML anchors. It defines
`GameContext` as the canonical string schema and `GameContextLocator` as the
accepted route locator. MinimalOpenAPI 1.1.0 did not map `$ref`s to primitive
string schemas to C# `string` handler/DTO members, so for generated C# contracts
the affected fields inline the same string type and canonical-ID description.
MinimalOpenAPI 1.2 maps such `$ref`s to `string`; the inlined fields are kept so
the authored contract is unchanged. The component remains available to OpenAPI
consumers, and the generated TypeScript client still sees these values as strings.
Error responses use the endpoint-specific `*Problem` result wrappers that
MinimalOpenAPI 1.2 generates for both inline and referenced `application/problem+json`
responses, so handlers return the declared status and the redacted problem body
(including its `code`) through typed results. The `Problem` schema is the
contract's own type, so it is serialized as authored and is not changed by ASP.NET
Core's problem details service. The generated C# contracts and TypeScript client are validated
from the shared authored contract; generated code is not hand-edited.

## Operational behavior

- Operation state is process-local and bounded (the most recent 100 operations are retained, with 8 waiting slots and one active worker). Operation ids do not survive restarts. A full queue returns 429; a source that already has an active operation returns 409.
- The single `HistoryStore` writer is shared with the rest of the host; imports go through the C10 admission mechanism, so C01/C02 reconciliation and transactions are unchanged.
- Failures in an import become a `Failed` operation and never stop the server.
- On shutdown the host stops accepting imports (`application-stopping`), lets the running import finish, cancels queued ones, then releases the database. If the host shutdown deadline expires, the running import is cancelled and rolled back.
- `serve` stays operational without any HTTP client.
