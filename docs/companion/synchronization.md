# Incremental synchronization

C08 synchronizes independently evolving Companion histories through shared
storage. Each installation publishes **immutable, append-only batches** of its
own C03 changes and imports other installations' batches through the existing
C15 verification and C07/C02 reconciliation path. The shared location is a
transport and replica. It is not a second history model: there is no shared
"current history" file, no last-writer-wins rule and no new archive format.

C05 storage providers are a local or mounted directory and the
[personal OneDrive app folder](onedrive.md), accessed through Microsoft Graph.
Synchronization runs when invoked with
[`artisanlogbook sync`](cli.md#synchronization), or
[automatically inside `serve`](#automatic-synchronization-c10) once it has
been explicitly enabled. It is disabled by default.

```text
PC A: C03 journal -> C08 publisher --\                /--> C08 consumer -> C07/C02 -> PC B C03
                                       > C05 storage <
PC B: C03 journal -> C08 publisher --/                \--> C08 consumer -> C07/C02 -> PC A C03
```

## Identities

| Identity | Owner and lifetime |
| --- | --- |
| Device | Random GUID created on the first synchronization and stored in local synchronization state. It identifies the publishing installation. |
| Database | Random GUID stored in the C03 `HistoryDatabase` table. It is created with the database, or added when a writer first opens an older database. A copied or restored file keeps it; a new or erased database gets a new one. |
| Namespace | Random GUID in the shared location's marker file. It is created by the first installation that synchronizes with an empty location. Each installation binds the location's full path to the namespace it saw. |
| Stream | Random GUID for one publication sequence of one (device, namespace, database) incarnation. Revisions are ordered only within one stream. |
| Batch | (stream, sequence), where sequence is a 1-based contiguous number within the stream. |

Revisions from different databases are never compared. Consumption cursors are
kept per (namespace, local database, remote stream). Two devices holding copies
of the same DuckDB file publish separate streams, because each device creates
its own stream.

The database ID is the only C03 change. It is an additive singleton table,
created in the writer's bootstrap, and leaves the schema version unchanged.
Read-only opens of a database that has never had a writer report that it has no
identity yet. `HistoryStore.GetDatabaseId()` exposes the identity.

### Replaced, restored and cloned state

- **New or erased database.** It has a new database ID, so it gets a new
  publication stream and fresh consumption cursors from sequence 1. Earlier
  checkpoints belong to the old ID and cannot skip the new database's history.
  Remote batches, including those of this installation's earlier streams, are
  imported into it again.
- **Restored or rolled-back database (same ID).** Revision numbers and journal
  entries cannot detect this: a restored copy that records the same crafts
  again reaches the same revisions with identical journal entries, possibly
  with different facts. Instead, C08 records a C03 [revision
  mark](history-changes.md#revision-marks), a random token stored in the
  database for its current revision, in the same local transaction as every
  outbox entry and every consumption-cursor advance. The latest mark is this
  database's **anchor**. It is taken after the history it covers: after an
  import commits, and at or after the end of a prepared range. So every
  publication and consumption checkpoint refers to history at or before the
  anchor. Before each cycle uses its checkpoints, the database must still
  contain the anchor. A file only contains it if it descends from the state
  in which the mark was written, and so holds the same revisions through it.
  Otherwise the stream is retired, the database's consumption cursors, issues
  and anchor are reset, remote batches are replayed into it, and its history is
  published again in a new stream from revision zero. A warning reports this.
  The check can retire a stream unnecessarily, for example after restoring a
  backup taken just before an anchor was written. That only republishes
  history; it never skips any.
- **Cloned installation (database and synchronization state copied).** Both
  copies share a device ID and streams. Before excluding its own stream from
  discovery, a copy checks for remote descriptors beyond its publication
  checkpoint. An exact match for its pending descriptor is normal crash
  recovery; any further sequence or a mismatch indicates divergence. This
  detects advancement even if the copy has no local changes. A collision
  during publication also triggers a fork and never overwrites remote bytes.
  The copy takes a new device ID and atomically retires all its old publication
  streams and pending entries, across namespaces and databases. It starts
  each replacement stream from revision zero when next synchronizing that
  database and namespace. Consumption cursors remain valid, and batches in
  the old streams are consumed normally.

## Protocol v1 and storage layout

```text
<root>/artisan-logbook-sync.json                     namespace marker
<root>/streams/<stream-guid-N>/000000000001.alhistory  C15 v1 payload
<root>/streams/<stream-guid-N>/000000000001.json       batch descriptor (commit marker)
<root>/streams/<stream-guid-N>/000000000002.alhistory
...
```

Each publisher writes only inside its own stream folder. There is no shared
counter, and no wall-clock time is used for ordering or correctness.

The **marker** is UTF-8 JSON:

```json
{ "format": "ArtisanLogbookSync", "version": 1, "kind": "namespace", "namespace": "<guid>" }
```

The **descriptor** of each batch is written after its payload:

```json
{
  "format": "ArtisanLogbookSync", "version": 1, "kind": "batch",
  "namespace": "<guid>", "device": "<guid>", "database": "<guid>", "stream": "<guid>",
  "sequence": 3, "fromRevision": 120, "throughRevision": 180,
  "payload": { "format": "alhistory-v1", "length": 48213, "sha256": "<64 lowercase hex>" }
}
```

- The batch covers the publisher's revisions in `(fromRevision, throughRevision]`.
  Sequence 1 starts at revision 0, and each batch starts where its predecessor
  ended.
- Metadata is limited to 16 KiB and decoded strictly. Readers reject unknown
  versions, kinds or members, missing members, malformed GUIDs, ranges and
  digests, a namespace or location mismatch, and a change of publisher within a
  stream. They do not guess compatibility.
- The payload is an unmodified [C15 v1 archive](history-exchange.md) of the
  current canonical crafts and dimensions named by the batch's journal entries.
  Synchronization metadata is never added to canonical records.
- A batch and its files are immutable once published.

## Publication

1. **Fix the window.** Capture the current revision as the upper bound. Changes
   committed during the cycle get later revisions and are published by the next
   cycle.
2. **Flush.** Complete any pending publication from an earlier, interrupted
   cycle (see below).
3. **Read a page.** Read `ReadChangesSince(published, pageSize, throughRevision:
   upper)` and serialize its `History` with the C15 codec to a private outbox
   file.
4. **Size the batch.** If the archive exceeds the target size (default 8 MiB)
   and the page has more than one journal entry, halve the page and retry.
   Canonical records are never split. A single entry that is still larger is
   published alone as an oversized batch and counted in the summary; it is
   never skipped. Small batches let the page size grow again, up to the C03
   page maximum.
5. **Record the outbox entry.** Durably record the batch identity, revision
   range, payload length, SHA-256 and exact descriptor bytes before any remote
   write, together with a new anchor (a C03 mark of the current revision).
6. **Publish.** Publish the payload with publish-if-absent, then the descriptor
   with publish-if-absent. If an object already exists, verify it against the
   recorded length and digest, or compare its bytes exactly; it is never
   replaced.
7. **Advance.** In one local transaction, advance the checkpoint to
   `throughRevision`, move to the next sequence and remove the outbox entry.

**Guarantee:** the publication checkpoint never advances before both the
payload and the descriptor are published and verified. An unpublished range
stays eligible for retry. Retrying always publishes the prepared bytes, never a
fresh serialization of a range that may have been enriched since, so a sequence
can never be published with two different contents.

Changes learned from remote imports are journaled when they change local
canonical state, and they are published like any other change. This lets
A → B → C deliver A's facts to C even if C never reads A's stream. Each learner
republishes such facts once. Echo loops cannot occur because:

- replaying an already-present observation creates no revision;
- repeated compatible imports are no-ops;
- published revisions are never published again.

## Consumption

For each remote stream other than the local active stream, in a
deterministically sorted order (listing order has no meaning):

1. List descriptors with a sequence greater than the cursor. The next one must
   be exactly `cursor + 1`. A missing sequence is reported as a **gap**, and
   later batches of that stream wait. Gaps are never skipped.
2. Decode and validate the descriptor against its location, the namespace, the
   cursor's revision and the stream's publisher. Check the listed payload
   length.
3. Stream the payload once into `VerifiedHistoryBundle.Stage`, which builds a
   private verified copy, while checking the declared length and SHA-256.
4. Import with `CompanionImportService.ImportStagedHistory` in a single C03
   transaction.
5. Only after the import commits, advance the cursor to (sequence,
   throughRevision).

**Guarantee:** a batch is never marked consumed before its canonical import
commits.

The following problems stop that stream at the affected batch, record a
persistent issue and are retried on every later cycle:

- invalid metadata;
- a corrupt or mismatching payload;
- a validation failure;
- a C02 **conflict** between contradictory known facts. A late conflict rolls
  back the whole batch.

Unrelated local history and other streams are unaffected. A descriptor without
its payload is reported as incomplete; the stream waits rather than skipping
it. Conflicts are never resolved automatically. Diagnostics name the stream,
sequence, publishing device, craft identity or dimension key, and reason. They
never include evidence payloads.

### Filesystem replication delays

A mounted share or an external file-synchronization client may expose objects
late or in a different order. The descriptor remains the commit marker: a
visible descriptor without a complete, matching payload is not imported, and a
missing earlier sequence blocks later batches until another periodic cycle
discovers it. A modified canonical object fails its declared length or
SHA-256 check before ingestion. Files renamed by an external client as conflict
copies do not match protocol object names and are ignored; they are never
treated as alternate valid batches.

See the [shared-folder setup and acceptance guide](shared-folder.md) for
configuration examples and the current network-filesystem acceptance status.

For a directory replicated asynchronously between computers, initialize it on
one installation first and allow its namespace marker to replicate before
connecting another installation. Do not initialize the same empty collection
concurrently on multiple computers: an external synchronization product may
not provide the atomic create-if-absent semantics required by the protocol.
Companion does not use a distributed lock. Local fault tests do not establish
compatibility with a particular NAS, SMB/NFS implementation or external
synchronization product; those require the real acceptance checks.

## Cycle and concurrency

One cycle runs these steps in order:

1. Take the local lock.
2. Open the state and resolve the device, database and revision.
3. Resolve the namespace.
4. Resolve the publication stream.
5. **Consume** remote batches, checking the local stream for unexpected
   advancement before excluding it.
6. **Publish** local changes, including enrichment imported in step 5.

Consuming first means that one cycle publishes what it just learned. A single
cycle does not wait for global quiescence. Once writes stop and storage is
available, repeated cycles converge.

An exclusive lock file in the local state directory prevents overlapping
cycles for the same installation. A second concurrent invocation fails
immediately. No distributed lock is needed, because publishers never write the
same keys unless their state was cloned (see above).

Results:

- **Completed**: everything was consumed and published.
- **CompletedWithIssues**: a conflict, invalid batch, gap or incomplete batch is
  outstanding.
- **StorageUnavailable**: transport or outbox integrity failed. Progress
  already checkpointed is kept, and the outcome is never reported as success.

Cancellation is honoured between and inside steps without losing pending work.

## Durable local state

Synchronization state lives in `<data directory>/synchronization/`:

- `synchronization.sqlite3`: SQLite with WAL, `synchronous=FULL` and atomic
  transactions;
- `synchronization.lock`;
- `outbox/`.

It holds:

- the device ID and location → namespace bindings;
- publication streams: namespace, database, published revision, next sequence,
  active or retired;
- the anchor (latest C03 revision mark) per (namespace, local database);
- at most one pending publication per stream, with its exact descriptor bytes
  and outbox payload file;
- consumption cursors per (namespace, local database, remote stream), including
  the remote device and database;
- recoverable issues per remote stream, with an attempt count and a bounded
  message.

It is separate from C10's `application-state.sqlite3`, which only the serving
host owns. Synchronization is a CLI operation with its own lock and lifecycle.
`--database` does not relocate this state, because checkpoints are keyed by
database ID. Never copy this directory between installations; if you do, fork
handling applies.

## Crash and failure recovery

| Interruption | Recovery |
| --- | --- |
| Before the outbox entry is recorded | Nothing durable; the range is prepared again. |
| Outbox recorded, nothing remote | The prepared file's length and SHA-256 are checked before it is published unchanged. A corrupt file blocks publication and the pending entry remains available for retry after repair. |
| Payload published, descriptor missing | Consumers report "incomplete" and wait; the publisher verifies the existing payload and then writes the descriptor. |
| Both published, checkpoint not advanced | The publisher verifies both objects byte-for-byte or by digest and advances. No second publication occurs. |
| Outbox file lost, nothing remote | Another device may already have consumed the batch before storage rolled back. The stream is retired and the history is republished from revision zero under a new stream ID, without reusing the sequence or changing the device ID. |
| Outbox file lost, matching descriptor exists | The publisher verifies the remote payload length and digest before advancing. If the payload is missing or invalid, synchronization stops without advancing; restore the outbox or repair the trusted storage before retrying. |
| Import committed, cursor not advanced | The batch is replayed. Reconciliation is idempotent (already present), then the cursor advances together with a new anchor. A mark written without its cursor is harmless: the previous anchor is still present. |
| Local database restored or rolled back | The anchor is missing, so the stream is retired, cursors are reset, remote batches are replayed and the history is republished from revision zero. |
| Restore while an unpublished batch is pending | Retiring the stream atomically removes its pending entry; the outbox file is deleted and is never published. Pending recovery is limited to the currently active stream. |
| Interrupted copy or cancellation | A temporary file is never visible as a batch; pending and checkpoint state are unchanged. |
| Storage unavailable (offline) | Local recording continues; outstanding changes are published on a later cycle. |

## Local-directory provider (C05)

The engine depends only on `ISyncStorage`:

- `ListAsync(folder)`: entries with name, length and folder flag;
- `OpenReadAsync(key)`: null if absent;
- `PublishIfAbsentAsync(key, content)`: returns Created or AlreadyExists.

Keys are relative segments matching `[A-Za-z0-9][A-Za-z0-9._-]{0,127}`, with no
trailing dot and at most 8 segments. Traversal, rooted paths, separators,
drive prefixes and hidden names are rejected before any filesystem access.

`LocalDirectoryStorage`:

- requires an existing root directory;
- writes each object to a uniquely named temporary file in the target folder
  (never listed as a batch), flushes it to disk, then publishes it with an
  operating-system atomic no-replace operation;
- removes the temporary file after failure or cancellation;
- does not list or follow symbolic links or other reparse points, and rejects
  opening one;
- maps missing roots, permission failures and I/O errors to "storage
  unavailable" without exposing payload contents.

**Atomicity requirement:** publication must create a complete object without
replacing an existing one. The adapter uses platform no-replace primitives,
with an exclusive-link fallback on Unix where the atomic rename primitive is
unavailable; it rejects a filesystem that supports neither rather than risk
overwriting an object. C08 verifies length and digest before ingestion, so
partial or altered canonical objects cannot advance a cursor. Local automated
tests do not establish the same semantics on SMB/NFS implementations, NAS
devices, mapped drives or cloud-backed folders. These targets require the
real-filesystem acceptance checks in the [shared-folder guide](shared-folder.md).
The Microsoft Graph provider below does not use a synchronized folder.

## Security

Batches contain character identities, source lineage and evidence. Incoming
markers, descriptors and payloads are treated as untrusted:

- metadata is bounded and strictly decoded;
- payloads are verified by C15 before any canonical change;
- storage keys cannot escape the root.

C15 and the descriptor digest provide **integrity only**. Version 1 has **no
sender authentication and no encryption**. Anyone who can write to the
directory can publish batches that will be imported, subject to C02 conflict
rules. Anyone who can read it can read the synchronized history. Use only a
**trusted directory** that you control. For OneDrive, the private application
folder and Microsoft's authenticated access control are the transport trust
boundary: anyone with access to the folder, including the user through the
OneDrive website, can read, add, remove or replace files there. The protocol
does not provide end-to-end encryption and defines no custom cryptography. Logs and summaries
contain identifiers, counts and conflict fields, never evidence payloads.

## Performance observations

These measurements come from the acceptance test with 3,000 crafts over two
game contexts and 3,332 journal entries, in a development container:

- With a 128 KiB target, publication produced 7 batches (136 KiB) in under 1 s.
- B imported them in about 70 s. The local C03 write of the same crafts took
  about 49 s, so import time is dominated by existing per-observation C02/C03
  reconciliation, not by C08.
- Replaying B's republished batches on A (all already present) took about 14 s.

Memory is bounded by one page and one staged archive. Discovery lists the stream
folders and then each stream's folder, so listing cost grows with the number of
historical batches. There is no compaction yet.

## Automatic synchronization (C10)

`artisanlogbook serve` can run the same C08 cycle in the background, against
one configured destination. The C10 hosted worker owns only scheduling,
configuration, lifecycle, admission and operational status. Each cycle is one
`SynchronizationService.SynchronizeAsync()` call. Publication, consumption,
checkpoints, the prepared outbox and conflict handling are unchanged C08
behavior. The worker never reinitializes a namespace, rotates identities
outside the existing recovery rules, discards prepared publications or repairs
remote history. For directory destinations, it also never creates the first
marker at an unbound location: an apparently empty directory may be an
unmounted share's underlying mountpoint. It can join an existing marker.
Before first initialization, confirm the intended destination is mounted and
available, stop `serve`, run `sync directory run <PATH>`, and restart `serve`.
If an existing marker arrives through replication instead, a later retry joins it.

### Configuration

Connecting OneDrive is the normal way to turn it on:

```sh
artisanlogbook sync onedrive login    # connect; automatic synchronization is now on
artisanlogbook serve                  # synchronizes while it runs
```

The other commands are optional controls:

```sh
artisanlogbook sync onedrive enable                    # OneDrive: re-enable, or switch from a directory
artisanlogbook sync directory enable <PATH>            # a trusted shared directory
artisanlogbook sync onedrive enable --interval 900 --target-batch-mib 16
artisanlogbook sync disable                            # keeps credentials, checkpoints and remote history
artisanlogbook sync status                             # shows "Automatic synchronization: on/off"
artisanlogbook serve --sync false                      # this run only: do not synchronize
artisanlogbook serve --sync-interval 120               # this run only: another interval
```

| Preference | Default | Range |
| --- | --- | --- |
| Enabled | off, or on when OneDrive is connected and nothing was saved | |
| Destination | none | `onedrive`, or `directory` with an absolute path |
| Interval | 300 seconds | 60–86400 seconds |
| Target batch size | 8 MiB (the C08 default) | 1–1024 MiB |

The Companion web application's Settings page has a separate Synchronization
card. It edits the full preference set with the latest settings revision and
offers Disabled, OneDrive and Shared folder choices while keeping an unset
preference distinct from an explicit disable in stored settings. A folder is
selected through the Windows tray's native picker or configured through the
CLI on headless installations; directory paths are never entered or displayed
in the browser. Status reads do not authenticate or contact the destination.
OneDrive sign-in is an explicit browser action on the Companion host, and
disconnect requires confirmation.

On the Windows desktop, **Choose shared folder** uses the native folder picker.
Choosing a folder initially, while synchronization is disabled, or while
OneDrive is active only configures the shared-folder destination; it does not
activate that destination. Replacing a different destination while shared-folder
synchronization is enabled requires confirmation in the native desktop dialog.
After confirmation, the new folder becomes active immediately; an in-progress
cycle may be superseded, while existing checkpoints are retained. The browser
and HTTP API never receive the selected path. Folder selection applies only
the path to the running scheduler: other preferences previously saved by the
CLI remain saved but do not take effect until restart or a deliberate web
preference update.

- Preferences are stored in the `synchronization` section of the existing
  [settings file](cli.md#settings), with the same validation, revision check
  and atomic replacement. Credentials are never stored there: OneDrive uses its
  existing connection file and platform credential store.
- Only one destination is active. Enabling another provider replaces the
  previous destination and keeps the interval and batch size.
- Precedence, resolved when `serve` starts and again whenever the
  preferences or the OneDrive connection change while it runs:

  | Source | Example | Effect |
  | --- | --- | --- |
  | Invocation | `serve --sync false`, `--sync true`, `--sync-interval` | This run only; never saved |
  | Explicit saved choice | `sync onedrive enable`, `sync directory enable`, `sync disable` | Kept across restarts, upgrades and every `login` |
  | OneDrive connection | `sync onedrive login` with nothing saved | On, with OneDrive |
  | Default | nothing connected or saved | Off; no remote requests |

  The saved `enabled` value is optional. "Not saved" (absent or `null`) is
  different from an explicit `false`, so a default value read from an older
  file is never treated as a decision. A connection never overrides a saved
  destination or a saved `false`. `--sync true` with no usable destination
  starts `serve` in `ConfigurationRequired` and never picks a connection
  arbitrarily. `sync status` prints the effective value and its source.
- `login` writes no settings. A first connection turns synchronization on
  through the precedence above. Reauthentication and mode changes keep the
  saved choice, and `login` never replaces a chosen directory. `logout` turns
  OneDrive synchronization off: it resets a saved "on" for OneDrive to "not
  saved", leaves a saved `false` or a directory alone, and keeps checkpoints,
  prepared publications and all history. The per-command table, and recovery
  from failures between the connection and settings stores, are in
  [OneDrive](onedrive.md#connection-and-automatic-synchronization).
- A running `serve` applies preferences saved through its
  [HTTP API](api.md#synchronization) immediately, without a restart. It reads
  the settings file only at startup, so restart it after `sync disable`,
  `sync onedrive enable`, `sync directory enable` or another preference change
  made with the CLI. Connection changes made with the CLI are picked up within
  about 30 seconds without a restart: a first OneDrive `login` (which turns
  synchronization on when nothing explicit was saved), re-signing in to the
  same connection, an authorization-mode change, and `logout`, which leads to
  `ConfigurationRequired` until the host restarts or its preferences are saved
  again.
- Settings files written before C10 load without a saved choice and are not
  rewritten. They synchronize only if OneDrive is already connected, so an
  upgraded connected installation needs no extra command. The
  `synchronization` section is only written once it has been configured.
  Older Companion versions reject a settings file that contains it, so remove
  the section before downgrading (and keep the OneDrive connection only if
  you want the older version to synchronize manually).
- 300 seconds keeps remote discovery reasonably current without listing the
  destination more than 12 times an hour. Each cycle lists every stream, so
  shorter intervals cost more requests.

### Scheduling

| Trigger | When |
| --- | --- |
| Startup | 10 seconds after the host has started and history is available |
| Periodic | One interval after the previous attempt, even if nothing changed locally |
| Local import | 10 seconds after a C07 SavedVariables import that changed canonical history, but never earlier than 30 seconds after the previous cycle |

- At most one cycle runs at a time. Triggers that arrive during a cycle or a
  wait are coalesced into a single pending cycle; there is no queue.
- An import trigger can bring the next cycle forward but never postpones it,
  so frequent imports cannot starve periodic remote discovery.
- Batches imported from other installations go through C08's own import path
  and do not raise the local-import trigger, so there is no feedback loop.
  Facts they add are republished once by the next periodic cycle, as in manual
  synchronization.
- A cycle publishes local changes up to the revision watermark it observed.
  Later changes are handled by the next cycle.

### Failures and retry

Failures are classified from the structured `SyncSummary.Failure` (a
`SyncFailureKind` and an optional required delay) that C05 providers report
through `StorageUnavailableException`. Human-readable messages are not parsed.

| Condition | Status | Behavior |
| --- | --- | --- |
| Disabled | `Disabled` | No remote activity |
| No destination, no OneDrive connection, unreadable connection | `ConfigurationRequired` | Waits; checks the configuration every 30 seconds |
| Silent token acquisition fails (expired, revoked, interaction required) | `AuthenticationRequired` | No browser, device code, account switch or escalation. Resumes after `artisanlogbook sync onedrive login` |
| Network, server errors, temporarily unavailable location, missing shared-directory root or namespace, busy state lock | `Backoff` | Exponential backoff from 30 seconds to 30 minutes |
| Throttling, or a retryable server error that carries `Retry-After` | `Backoff` | The same backoff, but never shorter than the provider's required delay, even beyond the 30-minute cap |
| Permission denied, quota exceeded, OneDrive root or namespace missing or replaced | `InterventionRequired` | Retries once an hour, or sooner after a configuration change; a changed OneDrive identity requires sign-out and sign-in |
| Request rejected as invalid (for example a non-retryable `400`) | `InterventionRequired` (`request-rejected`) | Not repeated by import triggers; retries once an hour, or sooner after a connection change. Run `sync onedrive diagnose` and report it |
| Unexpected failure of the worker itself (outside a cycle) | `Faulted` | Synchronization stops until `serve` restarts; see below |
| No marker at an unbound directory | `InterventionRequired` (`InitializationRequired`) | Never initialized automatically; confirm the destination is mounted, stop `serve` and run `sync directory run <PATH>`, or wait for the existing marker to appear |
| Namespace marker missing at a known location | `Backoff` for shared directory; `InterventionRequired` for OneDrive | Never reinitialized automatically; run `sync ... run --reinitialize` manually only after checking the location (see the [CLI](cli.md#synchronization)) |
| Conflicts, rejected or incomplete batches | `CompletedWithIssues` | C08 semantics: the stream is blocked, the rest continues |
| Shutdown | `Stopping` | Remote requests are cancelled; durable progress is kept |

- Import triggers never bypass a backoff deadline or an intervention hold.
- A completed cycle resets the backoff.
- The required delay is part of the provider-independent failure
  (`StorageUnavailableException.RetryAfter`, then `SyncSummary.Failure`), so
  C08 and C10 never depend on Microsoft Graph. OneDrive keeps it even when its
  own final retry attempt fails with `Server` (for example `502` or `504`).
- `SyncFailureKind.Rejected` means the destination refused the request itself.
  Sending it again cannot succeed, unlike `Unavailable` (for example a
  malformed response), `Network`, `Server` or an expired upload session, which
  keep bounded backoff. The manual CLI reports all of these as "incomplete"
  with exit code 1.

#### Unexpected worker termination

A cycle's own failures are always classified as above. If the worker loop
itself fails (for example its clock or trigger handling), the worker:

1. stops accepting triggers and releases its history-change subscription;
2. logs `Automatic synchronization stopped unexpectedly (<exception type>)`
   at error level, without the exception message, paths, credentials or
   request details;
3. reports `Faulted` with problem `unexpected`, no running cycle and no next
   attempt.

It is not restarted automatically, to avoid a restart loop. Monitoring,
imports, analytics and the web UI continue. Restart `serve` to resume
synchronization, and report the problem if it recurs. Stopping the host
afterwards is safe and idempotent.
- Prepared publications survive failures and are retried unchanged.
- Local monitoring, imports and analytics continue throughout. A failure never
  stops the host.

### Coordination

- The worker resolves the host-owned C03 `HistoryStore` singleton. There is no
  second writable connection and no new ownership mechanism.
- Each cycle holds a `CompanionWorkAdmission` lease for its whole duration, so
  shutdown waits for it. It takes the existing C08 interprocess state lock
  **before** it reads the connection or creates the credential cache, and
  passes the held lock to `SynchronizeAsync`, which would otherwise acquire
  it again (the lock is not reentrant).
- C03 serializes writes per operation. C08 writes in short transactions and
  never holds one across a network request, so C07 imports and REST/GraphQL
  queries interleave with a running cycle. No application-wide database gate
  is held during uploads or retry waits.
- Manual `sync ... run` still opens the database exclusively. While `serve`
  owns it, a manual run fails with the existing lock diagnostic.

### Credential lifecycle while serving

- The C08 state lock is also the connection and credential boundary. `login`,
  `logout`, `onedrive status`, `onedrive diagnose`, standalone `run` and every
  hosted cycle hold it while they read the connection, authenticate, change
  the credential cache, account or mode, or save or remove the connection. All
  of these are therefore serialized: a cycle never starts remote work with a
  superseded connection, and a `logout` cannot be undone by a `login` that
  read the connection earlier.
- `login` takes the lock before any sign-in. While a cycle is running, it is
  rejected before authentication starts, so no consent is requested, including
  for `--full-drive`, and no credential changes. Between cycles it is allowed.
  Changing accounts still requires `logout` first.
- The connection is also reloaded and stamped for each cycle. If it changes
  anyway (for example by editing the file), the storage aborts before its
  next request.
- The lock does not involve DuckDB, so ingestion and queries continue during
  an interactive sign-in.
- After an authentication or configuration problem, a new connection resumes
  synchronization within about 30 seconds without restarting `serve`.

### Runtime reconfiguration

The worker's configuration is not fixed at startup. A C11 preference update,
or a connection change (C11 sign-in or disconnect, or a CLI change detected by
the 30-second local poll), re-resolves the effective settings under the
worker's lock and increments a configuration generation:

- A destination is the shared directory or the connected OneDrive location.
  The worker identifies OneDrive by a hash of the connection's location binding
  (client ID, account, drive and app folder, not the access mode), kept only in
  memory and never logged or exposed. Signing in again to the same location
  keeps the destination; connecting a different account changes it.
- Disabling, or changing the destination, cancels a running cycle. Its
  completion is recorded only as a `Superseded` last attempt plus minimum
  spacing; it never overwrites the newer state, failure count, backoff or
  progress.
- A new destination starts with a fresh schedule: no inherited failures,
  backoff, intervention hold or progress, but minimum spacing still applies.
- Provider Retry-After deadlines are remembered per destination while they
  apply (a small bounded set). One received by a superseded attempt is kept
  for its destination too. Switching destinations, disabling and re-enabling,
  or signing in again therefore never bypasses a deadline.
- Eligibility is checked again under the worker's lock when a cycle is
  admitted, so a reconfiguration just before admission cannot start it early.
  A cycle also re-reads the OneDrive connection after taking the C08 lock and
  applies a change made outside the host (for example by the CLI between
  polls) before using it, superseding itself if the destination changed.
- An interval change re-anchors the periodic deadline on the last success
  unless the worker is backing off or held. A batch-target change applies from
  the next cycle. Neither cancels a running cycle.
- An explicit "synchronize now" request is coalesced like an import trigger
  but without the 10-second delay. It never bypasses minimum spacing, backoff,
  provider deadlines or holds, and never starts a second concurrent cycle.
- History, identities, checkpoints and prepared publications are never reset
  by a reconfiguration, so re-enabling resumes from durable C08 state.

C11 persists preferences with the revision-checked settings store under the
in-process settings mutation gate and applies them only after the save
succeeded, so a failed save never changes the running configuration.

### Status and logging

The runtime keeps an internal `SynchronizationRuntimeStatus` with:

- the state, provider, effective enabled state, interval and batch target;
- the saved preferences, invocation-override indicators and configuration
  generation;
- the times of the last attempt, the last success and the next eligible attempt;
- the outcome and summary of the last finished attempt, kept separate from the
  backlog (pending publications, unpublished changes) observed by the last
  completed cycle against the current destination;
- a structured problem code.

C11 exposes a safe projection of it at
[`GET /api/v1/synchronization`](api.md#synchronization), which reads memory and
local files only. It does not duplicate C08 checkpoints.

At normal verbosity, `serve` logs:

- the effective preference at startup;
- cycles that exchanged data;
- problems, once per change of state;
- resumption after a problem.

No-op cycles and repeated failures of the same kind are logged only with
`--verbose`. Logs never contain tokens, authorization headers, upload URLs,
craft payloads, account identifiers or local paths.

### Shutdown and restart

The worker starts after the host has started. On shutdown it stops accepting
triggers, cancels waits and remote requests cooperatively, and releases its
admission lease. It completes before Runtime disposes the `HistoryStore`, and
it never disposes the store itself. If a storage call does not respond before
the shutdown deadline, the host reports failure and retains its services and
data-directory lease while the process remains alive, until the operation
exits and cleanup completes. It does not claim that cancellation can interrupt
an OS filesystem call. After an interruption the next cycle
resumes from C08's checkpoints and prepared outbox; no new durable state
exists.

## Limitations

- One automatic destination per installation. Preferences changed through the
  HTTP API apply immediately; CLI preference changes become effective after a
  restart or a successful HTTP preference update.
- The HTTP API cannot configure a shared directory path; choose one through the
  desktop tray or use the CLI. API preference changes keep a saved path while
  another provider is selected.
- Synchronization status and controls are available through the CLI, the
  [HTTP API](api.md#synchronization), and the Companion web Settings page.
  The [Windows tray](desktop.md) also shows synchronization status and submits
  run-now requests. macOS integration and C09 restoration remain future work.
- Manual `sync ... run` needs exclusive DuckDB access, so exit the tray or stop `serve` first, or
  rely on automatic synchronization.
- A restore of the database without the matching synchronization state
  republishes that database's full history in a new stream (see above).
- Remote-learned facts are republished once per learner, which increases
  storage use proportionally to the number of devices.
- There is no journal pruning or batch garbage collection. Each listing reads
  all files of each stream.
- Conflicts block their stream until the underlying history is corrected
  outside synchronization.
- Settings, pins, investigations, monitoring state and SavedVariables are not
  synchronized.

## Microsoft Graph provider (OneDrive)

`OneDriveStorage` implements the same `ISyncStorage` contract over Microsoft
Graph v1.0, without the OneDrive desktop client. The engine, protocol and
reconciliation are unchanged. In summary:

- delegated MSAL sign-in (personal accounts) with a platform-protected token
  cache, outside C08;
- the root is the `sync` folder inside the application's OneDrive app folder,
  addressed through the pinned drive, app-folder and collection item IDs, with
  the C08 layout unchanged;
- `PublishIfAbsentAsync` uses upload sessions with
  `@microsoft.graph.conflictBehavior=fail`; a conflict is mapped to
  AlreadyExists only after the object is confirmed to exist, and an upload
  session commits the item only when its last byte is accepted;
- listings follow every `@odata.nextLink`; a missing folder inside the
  verified root is empty, while a missing, replaced or unavailable root, authentication, throttling and transport failures raise
  `StorageUnavailableException`;
- the location identity binds client ID, account, drive and app folder, but
  not the authorization mode (AppFolder by default, or explicit FullDrive).

See [OneDrive synchronization](onedrive.md) for setup, Graph operations,
limits, failure handling, authorization modes, the open app-folder permission
issue and the live
acceptance procedure.
