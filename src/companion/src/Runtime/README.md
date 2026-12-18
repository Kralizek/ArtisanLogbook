# Companion application runtime services (C06/C10)

This library composes C03/C07 and the ASP.NET Core shared framework for C10.
Settings, paths, and discovery remain independent of host execution and Spectre.
The CLI's `serve` command and [Windows desktop shell](../../../../docs/companion/desktop.md)
build the same host. Other CLI commands remain standalone.

- `ApplicationPaths`: one shared per-user data directory, default history path,
  settings path, application-state path, and working-directory-relative explicit
  path resolution.
- `CompanionSettings`: schema version 1, multiple absolute installation roots,
  optional monitoring preferences (enabled, 3600-second periodic fallback), and HTTP preferences
  (port 48721). Older version-1 files load without migration or writes.
- `CompanionSettingsStore.Load()`: structured `Loaded`, `Missing`, `Invalid`,
  `Unsupported`, or `Unreadable` result, diagnostic, and opaque revision.
  Loading never creates files. Root availability is checked by discovery, not
  by deserialization.
- `Save(settings, cancellationToken, expected)`: strict validation, refusal to
  overwrite invalid/unreadable/unsupported files, revision comparison, flushed
  same-directory temporary file and atomic replacement. Pass the wizard's load
  result as `expected` to reject concurrent changes. No migration or repair is
  implicit. Application-level writers must be serialized; external changes
  between the final check and rename cannot be compare-and-swapped portably.
- `InstallationDiscovery.DefaultHints`/`CurrentHints` and `Detect(hints)`:
  bounded OS hints with layout validation, not recursive launcher/drive scans.
- `ValidateRoot(root)`: a root with a direct client containing `WTF/Account` or
  `Interface/AddOns`. A new installation can have no saved ledgers.
- `DiscoverSavedVariables(roots)`: normalized sorted Core ledger paths and
  structured path/code/severity/message diagnostics. Missing optional layout
  branches are normal. Configured-root enumeration and known source-branch
  failures are errors; incidental client-candidate/addon-layout inspection
  failures and skipped links are warnings. All remain explicit. Consumers
  should use `HasErrors`, not diagnostic count, to determine incomplete discovery.
- `DiscoverFlavors(roots)`: reports only client directories containing the
  ArtisanLogbook Core addon's own TOC file; ordinary client folders and
  unrelated addons do not count as an ArtisanLogbook installation.

All discovery results are read-only inspections. They do not parse sources,
establish game identity, import, or prove WoW has finished saving. Only C04
determines GameContext from ledger evidence, and only C07 imports files using
its existing stable-byte-read checks and per-file transaction.

Directory/ledger links are not followed, including installation-root ancestors.
Normalized aliases are deduplicated using the OS comparer; hard-link identity,
case-insensitive Unix volume detection, and adversarial concurrent filesystem
replacement are not supported. Discovery itself does not watch or import.
C06 uses root-level watchers as hints, then repeats the same bounded layout
inspection; it never replaces discovery with a recursive ledger scan.

## Host composition and ownership

Both entry points resolve `CompanionRuntimeConfiguration`, construct a
`WebApplication.CreateEmptyBuilder`, calls `ConfigureCompanionHost(configuration)`
and `AddArtisanLogbookCompanion(paths, configuration)`, builds the application,
and awaits `RunCompanionAsync()`. Empty-builder configuration deliberately avoids
an unrelated appsettings/environment configuration pipeline. Explicit precedence
is CLI overrides, persisted Companion settings, then defaults. Invalid persisted
settings fail before overrides are applied; missing settings use defaults without
being saved. All settings writers continue using the single settings store.

`CompanionRuntimeConfiguration` is an invocation snapshot, not a settings document:
`PersistedPreferences` retains the loaded user preference snapshot (null if no
settings file), `InvocationOverrides` retains each explicitly supplied CLI value
(null means not supplied), and `EffectiveSettings` is the validated resolved
result. Defaults for omitted JSON properties are applied by the existing settings
model. A saved false and a CLI false remain distinguishable, even when they
produce the same effective value. `WithPersistedPreferences` is pure resolution
of a new saved snapshot with the original invocation overrides; it neither saves
nor changes the running host. There is no hot reload in C10.

Monitoring controls save user preferences through
`CompanionSettingsStore`, then explicitly resolve the effective snapshot with
the retained overrides. Precedence remains **invocation overrides > persisted
user preferences > defaults**. Public controls must deliberately report both
saved preference and effective value, and whether an invocation override is
active. For example, with `--monitoring false`, saving enabled should report
"preference saved; monitoring remains disabled by invocation override", never
claim that effective monitoring was enabled. The opposite override is symmetric.
`SourceMonitor` owns the current resolved monitoring configuration; the original
invocation configuration remains the startup snapshot. No general-purpose
mutable configuration framework is introduced.

The browser installation selector exposes only opaque tokens for the current
bounded discovery hints and already configured roots. It saves the selected
roots through the revision-checked settings store; it cannot browse or submit
arbitrary paths. Saved installation roots remain startup-only: `SourceMonitor`,
`SourceCatalog`, and import admission use the original invocation roots until
the host restarts. Monitoring preference writes and installation-selection
writes serialize through one settings mutation gate.

Registration provides paths, invocation configuration, settings access,
installation discovery, one singleton C03 writer, singleton C07 importer, and
`CompanionApplicationStatus`. Duplicate history ownership registration is rejected.
`CompanionRuntimeLifecycle` uses standard `IHostedLifecycleService` and
`IHostApplicationLifetime`: startup opens and verifies C03 before successful host
startup; StartedAsync reports Running and startup configuration immediately before
the host's ApplicationStarted notification; ApplicationStopping reports Stopping.
StoppedAsync awaits C03's asynchronous disposal after all workers' StopAsync calls.
Runtime's own `Dispose` only closes application admission and removes its
ApplicationStopping registration; it does not own a second database-disposal
path or an async-disposal implementation.
DI owns the store and provides fallback disposal after failed startup or host
disposal without normal stopping.

The same `serve` host owns a separate `ApplicationStateStore` backed by
`application-state.sqlite3` in `ApplicationPaths.DataDirectory`. It uses
`Microsoft.Data.Sqlite` with Dapper and initializes schema version 1 during host
startup; unknown application IDs, schema versions, corrupt files and persistence
failures are reported without replacing the file. Canonical history remains the
fatal startup dependency; unavailable application-state storage degrades that
capability while the host continues with healthy history. The SQLite schema is
versioned with `PRAGMA user_version`; schema creation and its identity/version
markers commit atomically. A truly empty database left by interrupted first
initialization is recoverable on restart, while non-empty unknown, corrupt, and
unsupported files are never discarded. No speculative migration framework or
automatic repair is present. The provider bundles the native SQLite dependency
for supported self-contained distributions, with normal .NET single-file native
library extraction enabled. Users need no SQLite installation or service.

SQLite is C10 mutable application state; DuckDB remains C03's sole authoritative
craft-history store. The SQLite path always follows the shared per-user data
directory (including `ARTISAN_LOGBOOK_DATA_DIRECTORY`) and is not changed by
`--database`. History imports, replacement, and rebuild do not access or clear
application-state records. The databases have no cross-database foreign keys,
transactions, or reconciliation. Settings and monitoring checkpoints remain in
their existing stores. The application-state store is registered by the host,
not by unrelated short-lived CLI commands, and its lifetime follows the host.

The initial relational data is deliberately narrow: recipe/item preferences
are keyed by complete game context and entity identity, with independent
idempotent pin and hide mutations. Saved investigations use a stable ID,
immutable context, version, timestamps and optimistic revision metadata around
a bounded JSON document. The document is authoritative for the analytical
definition; relational context and management fields are not duplicated
editable document data, and a top-level document `context` is rejected. Lists
return metadata only; the selected definition is retrieved separately. JSON is
structurally checked (object root, bounded size and depth, no duplicate
properties) but is not claimed to be an executable C12 investigation. Complete
updates change name and definition atomically with one revision increment.
Stale saves conflict rather than overwriting another tab's changes. Browser
presentation preferences, including the remembered context, remain local to
the browser and are not backend persistence. See the [versioned REST
contract](../../../../docs/companion/api.md#application-state).

The same host also serves the embedded browser application. Runtime references
the dedicated `WebAssets` assembly, not frontend source files or Aspire.
`LocalApiSecurityMiddleware` runs before exception handling, embedded static
files, routing and API endpoints. Only GET/HEAD known browser destinations
are rewritten to the embedded document: `/`, `/history`, `/companion`,
context-qualified activity, library, crafts, recipe/item details and the
recipes/items/characters/professions catalogues, plus valid saved-investigation
links. Unknown server routes and missing assets retain problem responses.
All responses keep the existing `no-store`
and `nosniff` policy. Browser clients consume the public REST/GraphQL contracts,
never Runtime services or repositories.
See [web architecture and development](../../../../docs/companion/web.md).

C03 tracks admitted reads/writes so disposal cannot race a live connection.
At `StoppedAsync`, Runtime waits for the synchronization worker before starting
C03 disposal and draining residual application
leases. Database disposal uses C03's grace period (five seconds by default);
lease drain uses the host shutdown token and remaining deadline instead of a
second database-layer timeout. Even if lease drain is cancelled, Runtime awaits
the bounded database-disposal attempt; cancellation never authorizes closing
active native resources. A database timeout reports `database-shutdown-timeout`,
cancelled lease drain reports `shutdown-drain-cancelled`, and other cleanup
errors report `database-shutdown-failed`. Errors are logged and rethrown without
a successful stopped/ownership-released message. `DatabaseClosed` is reported
only after disposal and lease draining succeed. Existing application status
preserves the first critical failure; no parallel historical-timeout state is kept.
Worker `StopAsync` remains governed by the hosting lifecycle; the database grace
does not forcibly terminate a stuck worker. If the shutdown deadline expires
while synchronization is still running, the shared CLI/desktop host runner
reports failure and retains the host and data-directory lease until the worker,
sign-in and admitted work have exited. It then disposes the host and releases
the lease. If deferred cleanup fails, the lease remains held for the life of
the process. Process termination ends the operation rather than guaranteeing a
graceful cleanup. See the [HistoryStore lifecycle and
provider guarantees](../HistoryStore/README.md#read-cancellation-and-bounded-shutdown).
No database, source, or craft semantics have changed.

DuckDB locking, not a second lock/ownership persistence system, rejects other
processes. Short-lived CLI commands retain their own existing open/dispose
behavior and actionable contention errors; they do not forward requests.

Application-state initialization failure is a degraded C10 capability, not a
Companion lifecycle failure. `/api/v1/status` exposes its availability and a
redacted failure code independently from DuckDB; history health remains healthy
when the history store is available. State endpoints fail explicitly with 503
instead of substituting empty results. The application-state store owns no
persistent SQLite connection: each operation disposes its short-lived
connection, and host shutdown stops the HTTP server before its final lifecycle
callback. Resolving the database issue requires restarting the Companion; no
automatic replacement, background retry, or repair path is attempted.
The status capability reflects successful initialization and lifecycle
availability; a later persistence error is returned by the affected request
without permanently changing that capability. There is no background health
probe or automatic recovery subsystem.

C11 derives public context metadata from the canonical `GameContext` through
one codec and stateless route resolver. Friendly aliases are defined only for
base Retail and Forever contexts; other contexts use the canonical string ID as
their route alias. Neither representation replaces structured context identity
or depends on history observations or SQLite. Context-scoped endpoints use
`/api/v1/games/{context}`, resolve that explicit route locator at the API
boundary, then pass the structured identity directly to C03 or the
application-state store; no ambient active context is maintained.

`CompanionApplicationStatus.Read()` returns the entry application's informational
version, startup UTC time, lifecycle state, effective configuration, database
availability/schema version, canonical count, and current critical failure.
Both `CompanionStatus` and its provider are assembly-internal. They are operational
models for Runtime composition, **not approved HTTP response contracts**. Future
C06/C11 services implemented in this project can consume them; separate component
assemblies must not expose them by widening visibility without a deliberate
boundary decision. C11 must map selected fields to public, versioned DTOs.
Never automatically serialize the internal status or configuration: database
paths, installation roots, configuration internals, and sensitive operational
information are not public API data. Public DTOs are generated from the C11 OpenAPI contract in `Api/`
(see `docs/companion/api.md`) and mapped from these internal types.
Counts are queried via C03 `ReadStatus()` on every read; no duplicate history
state is maintained. C06 reports its own actual reconciliation/checkpoint state
through explicitly mapped monitoring DTOs. Startup/status failures are
explicit and structured `ILogger` records use failure codes and exception types,
not raw sources, account IDs, or installation paths. Detailed command failures
remain available to diagnose configuration/schema/ownership problems.
Startup emits the application-started event separately from concise effective
settings lines for SavedVariables monitoring, its configured
reconciliation interval, and the HTTP preferred port; once started it logs the
actual listening URL (`HTTP API listening on ...`). Disabled monitoring is
reported as `SavedVariables monitoring: off`; enabled is reported as `on`.
Startup also logs each configured WoW game directory
and the direct client flavors where
`Interface/AddOns/ArtisanLogbook_Core/ArtisanLogbook_Core.toc` exists, or
`(none detected)`. Other client directories and unrelated addons are not
listed. This bounded check does not require SavedVariables to exist. Game
directory paths are shown explicitly for startup diagnostics; history database
paths remain unlogged. Flavor directory names are presentation labels only and
never establish a saved craft's GameContext.

`CompanionEvents` and `MonitoringEvents` expose stable log identities for console
and other log consumers, not HTTP contracts. The CLI's normal presenter condenses
startup metadata into monitoring status, actual server readiness, and completed
source discovery. `serve --verbose` retains the full diagnostic startup records.
Discovered sources carry internal log labels, disambiguated only when needed;
the same metadata enriches admission, completion and reconciliation records
without changing ingestion decisions or exposing labels through API DTOs.

## Extension points

The same WebApplication owns embedded Kestrel on IPv4 loopback, with free-port
fallback and versioned `/api/v1/` endpoints generated by **MinimalOpenAPI**.
C12 may add bundled static assets at `/`. No feature requires another host or executable.

C06 is registered after the runtime lifecycle and before C11's import worker.
It waits for ApplicationStarted before source work, and uses the same
settings/discovery services. Automatic and HTTP manual imports both use
`ImportOperations`; its single worker calls `CompanionRuntimeImports`, which holds a
`CompanionWorkAdmission.Admit()` lease around the existing C07 operation. Before
startup and once stopping begins, admission rejects explicitly with a logged
error and an exception. A future worker coordinating longer-lived work may hold
a lease itself and call shared C07 directly for **already admitted** work. Hold
the lease through commit/rollback and release it in `using`/`finally`; do not
re-admit existing work during shutdown. Manual CLI imports still use C07 directly
and are unaffected.

The [.NET 10 Generic Host lifecycle implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/Host.cs)
stops in reverse registration order within each phase: all `StoppingAsync` hooks,
`ApplicationStopping`, all `StopAsync` calls, then all `StoppedAsync` hooks.
Shutdown errors are aggregated rather than skipping later phases. Runtime closes
admission in its StoppingAsync hook and in ApplicationStopping (which may be
signaled first by external termination). In StoppedAsync it requests C03 shutdown
and awaits database disposal and the host-deadline-bounded lease drain.
Workers must stop admitting new work when
shutdown begins and drain in StopAsync; they must not defer database work to
StoppedAsync. The guarantee does not depend on sequential StopAsync execution.

Pass request/worker cancellation tokens into C07. The host's shutdown token can
cancel worker work, but stopping does not immediately cancel every admitted
request or dispose its connection. Once workers have stopped, C03 shutdown
rejects new database operations and cancels outstanding reads/cooperative batch
writes. A residual application lease does not authorize starting new database
work after this point. Lease drain responds to host cancellation, while C03's
disposal wait remains independently bounded and does not abandon resource ownership.
RunCompanionAsync closes admission in finally and gives outstanding leases one
exceptional-cleanup budget from `HostOptions.ShutdownTimeout` (30 seconds by
default), before DI disposal after startup/shutdown failure. This host-boundary
drain also covers failures in hosted services that start after Runtime; there
is no additional local startup-cleanup state machine. A primary host error plus
a final-drain error is propagated as an aggregate preserving both.
Calling Runtime's StartAsync directly is not a resource-owning scope: callers
must dispose the host after startup failure or cancellation. Workers must observe
cancellation and release leases; an uncooperative worker's own StopAsync can
still delay reaching the database-shutdown phase, and forced termination
still relies on DuckDB transactional safety.
Always run/stop the host before disposal; DI disposal alone is not worker
shutdown. C06 adds no ingestion queue or per-flavor worker. The C10 synchronization worker
follows these rules (see below).

### Automatic synchronization worker

`SynchronizationWorker` is registered after the other workers, followed only
by `OneDriveSignInTracker`, so a sign-in is cancelled first and the worker
stops before the rest. It is the C10
host for C08: scheduling, configuration, admission and status only.
Publication, consumption, checkpoints and conflicts stay in
`SynchronizationService`, and transports stay in C05. Destinations are built
by `SynchronizationDestinations`, which the CLI's manual `sync` commands also
use for path and OneDrive validation. Runtime has no dependency on Spectre.Console.
Automatic directory cycles join existing markers but require a deliberate manual
first initialization of an unbound, unmarked destination; an empty mountpoint
alone does not establish that the intended share is available.

- It waits for ApplicationStarted. Each cycle takes a
  `CompanionWorkAdmission.Admit()` lease, resolves the singleton
  `HistoryStore` (never a second writer, and it never disposes it), takes the
  C08 interprocess state lock **before** it reads the connection or creates the
  credential cache, and passes the held lock to `SynchronizeAsync` (the lock is
  not reentrant). CLI sign-in, sign-out, status and standalone runs take the
  same lock, so connection and credential changes never interleave with a
  cycle. The lease and lock are released in `finally`.
- No application-wide database gate is held. C08 uses C03's short
  serialized operations and holds no transaction across remote requests, so
  C06/C07 imports and analytical queries interleave with a cycle.
- `CompanionRuntimeImports` raises `HistoryChangeSignal` after a C07 import
  that changed history, once its lease has been released. Imports made by C08
  do not raise it, which prevents feedback loops.
- `SynchronizationSchedule` coalesces triggers into one pending cycle, keeps the
  periodic deadline, and applies backoff and holds that triggers cannot
  bypass. Waits use the injectable `SynchronizationClock`.
- `SynchronizationRuntimeStatus` is internal state. C11's
  `SynchronizationEndpoints` maps it to explicit contract DTOs; it is never
  serialized directly.
- Configuration is dynamic. `Apply` (preferences saved by C11) and
  `ConnectionChanged` (C11 sign-in/disconnect, or the 30-second connection
  poll) re-resolve the effective settings under the worker lock and increment
  a configuration generation. Disabling or changing destination cancels the
  running cycle; its completion is recorded only as a `Superseded` attempt,
  never over newer state. A OneDrive destination is identified by a private,
  in-memory hash of the connection's location binding
  (`SynchronizationDestinations.ConnectionIdentity`), so another account is a
  new destination while reauthentication is not. Provider Retry-After deadlines
  are kept per destination in a bounded map, including those of superseded
  attempts, and admission rechecks eligibility under the worker lock.
  `RequestRun` is a coalesced explicit trigger that respects spacing, backoff,
  provider deadlines and holds.
- `SynchronizationManagement` is the C11 application layer: it persists
  preferences through `CompanionSettingsStore` under
  `CompanionSettingsMutationGate` and applies them to the worker only after a
  successful save. Status reads return the persisted preferences and their
  revision from one settings snapshot, loaded under the same gate so a read
  never holds the file while an in-process save replaces it, independently of
  the effective settings, because CLI preference changes are not hot-reloaded.
  `OneDriveConnectionOperations` holds the sign-in, account
  binding, app-folder check and disconnect logic shared with the CLI.
  `OneDriveSignInTracker` runs one bounded, cancellable background browser
  sign-in holding the C08 lock, and is cancelled on shutdown before the
  worker stops. Status reads never authenticate or contact the network.
- An exception that escapes the scheduler loop (outside a classified cycle)
  is terminal. The worker closes trigger admission, unsubscribes from
  `HistoryChangeSignal`, logs only the exception type, and reports `Faulted` /
  `Unexpected` with no next attempt. It is never restarted automatically. The
  host keeps importing and serving.
- `EffectiveSynchronizationSettings.Resolve` applies **invocation overrides >
  explicit saved preference (`Enabled` is `bool?`) > an existing OneDrive
  connection > disabled**, and records the winning `Source`. The connection
  default is derived, never written, so older settings files are not
  rewritten.
- StopAsync stops triggers, cancels waits and remote requests through the
  shutdown token, and awaits the loop within the host shutdown budget, before
  Runtime's StoppedAsync disposes C03.

Settings-file changes made by the CLI are read at startup; see
[automatic synchronization](../../../../docs/companion/synchronization.md#automatic-synchronization-c10).

### Host and DI disposal ownership

`HistoryStore` alone owns its native connections. Runtime coordinates shutdown
and reports successful database release; the DI container also owns the singleton
store and the hosted runtime lifecycle. Normal `StoppedAsync` and DI may both
dispose the store, but C03 starts physical cleanup exactly once; every disposal
awaits that same private task with a bounded wait. No other Runtime disposal path
attempts database cleanup.
If the host is disposed without normal stopping, C03 still cancels/drains its
tracked operations before releasing connections; this does not replace worker
`StopAsync` responsibilities or report the host as successfully Stopped.

The [.NET 10 DI scope implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.DependencyInjection/src/ServiceLookup/ServiceProviderEngineScope.cs)
prefers `IAsyncDisposable` during async disposal, but `IDisposable` during
synchronous provider disposal when a service implements both. It walks captured
services in reverse creation order, not hosted-service registration order, and
stops that walk if a disposal throws. A later provider-disposal call does not
restart an aborted walk. Depending on creation order, DI may reach the store
before Runtime. Safe eventual connection cleanup therefore cannot depend on
DI calling Runtime again: C03's private cleanup continues independently after
timeout. A later store disposal can confirm completion or expose its cleanup
failure; it does not restart cleanup. Do not infer resource release from the
provider being marked disposed. There is no passive completion API, historical
timeout reconstruction, or Runtime retry protocol.

The [.NET 10 host](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/Host.cs)
implements async disposal and asynchronously disposes its service provider;
its synchronous `Dispose` blocks on that path. `serve` already uses
`await using WebApplication` and awaits the running host. Keep this pattern:
adding async interfaces to services alone does not make arbitrary synchronous
container callers asynchronous. Regression tests exercise the real WebApplication
disposal path, including DI's async-interface preference.

Cancellation means work was signaled, timeout means one bounded wait expired,
and completion means all tracked operations and owned connections were released.
After timeout, operations retain their connections until they unwind; eventual
success permits subsequent disposal. Callers must report the original timeout;
successful later disposal is not evidence that the earlier shutdown succeeded.
Actual cleanup failures propagate on subsequent store disposal. Native interruption cannot forcibly
terminate a non-cooperative callback or native operation.

## Monitoring ownership

- `SourceChangeFeed` owns cold watcher subscriptions, per-source debounce groups,
  periodic ticks and recoverable watcher errors. Disposal tears down the whole
  activation; inactive source groups expire.
- `SourceReconciler` is an independently callable discovery, inspection and C11
  admission operation. It neither owns Rx nor writes canonical history.
- `MonitoringCheckpoints` owns immutable per-source transitions and explicit
  durable acknowledgement. C11 delivers terminal receipts directly, before
  operation-history eviction; notifications are merely wake-up hints.
- `SourceMonitor` applies preferences and composes producer sessions with
  `Switch`, then serializes work through bounded latest-pending concat. It never
  replaces an active reconciliation until that operation has unwound.

Checkpoint maintenance also runs when monitoring is disabled. Shutdown first
disposes source producers (including on ApplicationStopping), then drains
reconciliation and C11 imports. C06's StoppedAsync flushes only monitoring
metadata after **all** workers' StopAsync calls; it performs no canonical write.
Save failure remains unacknowledged and fails graceful shutdown explicitly.

The one-second maintenance predicate distinguishes dirty metadata from actionable
source work. Both use the existing bounded lane, but checkpoint-only hints perform
full reconciliation only for outstanding, non-pending sources whose retry deadline
is due (or absent). A pending receipt belongs to C11; elapsed deferral and dirty
state alone cannot justify reinspection. Execution rechecks eligibility so stale
coalesced hints become persistence-only work. Completion retains observed-byte
changes and wakes the same lane; periodic/filesystem/API reconciliation remains
unchanged. Persistence failures retain revision acknowledgement and their own
diagnostics, without manufacturing a source-reconciliation failure.

`PendingSources` retains its existing outstanding-work meaning, including active
imports. Additional log-only counts distinguish pending receipts, backoff and
ready work; inspection failures may overlap those counts. Dirty checkpoint
acknowledgement is separate. Neither public DTOs nor checkpoint transitions change.
Watcher Debug diagnostics distinguish subscription and active-watcher failure,
native errors and per-activation subscription/disposal attempts. Recursive root
placement, buffer defaults and the Catch/Repeat retry lifetime remain unchanged;
normal outage/recovery records alone cannot establish an overflow or other cause.

See [the architecture assessment](../../../../docs/companion/rx-monitoring-architecture.md)
for state ownership, synchronization invariants, exact-byte snapshot identity
and acknowledgement semantics. The [HTTP guide](../../../../docs/companion/api.md#monitoring)
documents control behavior and sidecar recovery.

See the [Companion guide](../../README.md) for command flow, configuration
locations, diagnostics, and operational limitations.
