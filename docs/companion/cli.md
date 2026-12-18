# Companion CLI reference

This document covers the current Companion CLI in more detail. Start at the [Companion README](../../src/companion/README.md) for installation and quick usage.

## Database location

| Platform | Default |
|---|---|
| Windows | `%LOCALAPPDATA%\ArtisanLogbook\Companion\history.duckdb` |
| macOS | `~/Library/Application Support/ArtisanLogbook/Companion/history.duckdb` |
| Linux | `${XDG_DATA_HOME:-~/.local/share}/ArtisanLogbook/Companion/history.duckdb` |

Linux ignores empty or relative `XDG_DATA_HOME`, as required by XDG conventions.
`--database` completely overrides the default. Import and serve create parent directories
and initializes the complete schema v2 directly. Old C03 development databases
are unsupported: run `artisanlogbook erase` (or use a new database path) and
reimport SavedVariables. No old database is migrated, and only `erase` deletes one. Status uses DuckDB's read-only access mode, does not
migrate schemas, and does not create a missing file or directory. Unrecognized
or unsupported schemas fail explicitly. Defaults never use the executable
directory; an unavailable user data directory requires an explicit override.

`application-state.sqlite3` lives in the same per-user data directory, including
when `ARTISAN_LOGBOOK_DATA_DIRECTORY` overrides it. `--database` selects only the
DuckDB history database and never relocates application state. Only `serve`
initializes this SQLite file; unrelated CLI commands do not create it.

## Initialization and shared settings

Run `artisanlogbook init` in an interactive terminal. The Spectre wizard explains
the Companion, detects plausible installations, and offers discovered roots,
the current root (preselected on repeat runs), manual entry, and cancellation.
Manual entry is available even when candidates are found, accepts relative paths,
and explains invalid selections before retrying. Select the **installation root**,
not a flavor or account. A root must contain a direct client directory with
`WTF/Account` or `Interface/AddOns`; a directory named "World of Warcraft" alone
is insufficient. No flavor selection is needed.

The wizard shows the proposed configuration and asks for confirmation (default
**No**) before saving. Canceling leaves settings unchanged. It neither opens nor
creates DuckDB, changes SavedVariables, nor imports anything. After saving,
run `artisanlogbook import`. Redirected/noninteractive `init` returns a clear
usage error rather than waiting for input.

`settings.json` lives beside the **default** `history.duckdb` in the per-user
directory listed above. `--database` does not relocate settings. Schema version 1
requires an integer `version` and an `installationRoots` array of normalized
absolute paths, with optional `monitoring` and `http` objects. It has no credentials, account IDs, character IDs, flavor
settings, or database overrides. For example on Linux:

```json
{
  "version": 1,
  "installationRoots": [
    "/games/World of Warcraft"
  ],
  "monitoring": {
    "enabled": false,
    "reconciliationIntervalSeconds": 3600
  },
  "http": {
    "preferredPort": 48721
  }
}
```

The model and discovery support multiple roots now. This wizard manages the
first root and preserves additional roots and monitoring/HTTP preferences. There is no `config set/get`
command. Settings use strict, human-readable JSON; missing required, duplicate, unknown,
malformed, relative, or unsupported-version fields are not silently defaulted.
Missing settings instruct the user to initialize; unreadable, malformed, or
unsupported settings require explicit backup/repair or a compatible Companion.
Neither `init` nor the reusable save service overwrites such a file. A settings
path that is itself a link or directory is rejected.

Saving writes and flushes a unique same-directory temporary file, then atomically
renames it over the old file. Cancellation or write/rename failure leaves the
previous complete configuration intact. A revision check rejects changes made
while the wizard was open; configuration is intended for a single writer, not
concurrent editing by multiple processes. Atomic visibility assumes filesystem
rename support; this is not a power-loss guarantee on every filesystem. Settings
paths are structurally validated on load; filesystem availability is checked
during initialization/discovery so an offline installation is reported rather
than erased.

The settings version remains **1**; there is no migration. Existing files with
only `version` and `installationRoots` load unchanged. Omitted monitoring settings
mean **enabled**, with a 3600-second (one-hour) periodic reconciliation interval; omitted HTTP
settings mean preferred port **48721**. An omitted property inside either object
also uses its built-in default. Explicit `null` objects are invalid. Intervals
must be integers from **1 through 86400 seconds**; ports must be integers from
**1 through 65535**. Unknown and duplicate properties are rejected at every level.
Saving includes the additive preferences; merely loading or serving never saves.
Existing files with an explicit `"enabled": false` remain disabled, including
after unrelated preference updates. Use `serve --monitoring false` to disable
monitoring for one invocation without saving a preference.

The Companion browser can also select detected installations using opaque
server-supplied candidates, without browsing the filesystem or entering an
arbitrary path. The CLI wizard remains available for installations outside the
standard detection hints and for headless use. A browser-saved installation
selection takes effect **after restarting** `serve`; its saved and active counts
are shown separately until then.

## Serve

On Windows, the [desktop shell](desktop.md) is another way to run the same
Companion host and browser dashboard without a console. Exit it from the tray
before using `serve` or standalone commands needing the same history database.
Only one serving host may own an application data directory at a time; `--database`
does not relocate the other shared state. Use `ARTISAN_LOGBOOK_DATA_DIRECTORY`
to isolate a separate host.

```text
al serve
al serve --database history.duckdb --port 48722
al serve --monitoring false --reconciliation-interval 120
al serve --monitoring true
al serve --verbose
al serve --sync false
al serve --sync-interval 120
```

`serve` alone constructs and owns the .NET Generic Host (`WebApplication`).
`init`, `import`, `status`, help, and version remain short-lived and do not build
or start a host. The existing `al` deployment alias invokes the same executable.
Framework-dependent installations now require the ASP.NET Core 10 runtime as
well as .NET 10; the SDK and self-contained Windows deployment supply it.

Configuration precedence is **invocation CLI overrides > persisted settings >
built-in defaults**. `--database` continues selecting the database independently
of settings. `--monitoring <BOOL>`, `--reconciliation-interval <SECONDS>`, and
`--port <PORT>` override only the current invocation and never persist, as do
`--sync <BOOL>` and `--sync-interval <SECONDS>` (60–86400) for
[automatic synchronization](#automatic-synchronization). For automatic
synchronization only, an existing OneDrive connection supplies the default
between persisted settings and the built-in "off". Invalid
CLI options return 1. Invalid, unreadable, or unsupported persisted settings
return 3 even if overrides would otherwise mask their invalid values. With no
settings file, serve uses defaults and no installation roots without creating
settings; `init` is not a prerequisite.

Internally, saved preferences and invocation overrides are retained separately
from the effective configuration. Runtime preference changes cannot
discard an explicit invocation override: controls must distinguish "preference
saved" from "effective monitoring changed". The
[monitoring API](api.md#monitoring) persists preferences and applies effective
changes immediately. Settings-file hot reload is not supported.

Startup validates configuration and opens one writable C03 History Store, shared
with C07. Offline installations, absent SavedVariables, and empty craft history
are supported. With effective monitoring disabled, startup does not import.
Enabled monitoring immediately discovers sources, watches for changes, and
periodically reconciles stable snapshots. Manual and automatic imports share
the same bounded import coordinator and writer. Monitoring reads but never
modifies SavedVariables; removed sources do not remove canonical history.
Filesystem watchers still respond promptly to changes; the default one-hour
periodic fallback only delays discovery when watcher events are missed or
watchers are unavailable. Explicit saved or CLI intervals are not rewritten.

### Operational logging

`serve` uses a synchronous Spectre.Console logging provider in the CLI project;
Runtime and monitoring services retain standard structured `ILogger<T>` templates.
The default **normal** presentation is an operational console, not a property dump:
muted timestamps, consistent outcome/activity icons, a human-readable event, and
an optional indented context line. For example:

```text
ARTISAN LOGBOOK  /  COMPANION
19:48:30  OK Monitoring active
             Every 3600s
19:48:30  OK Server ready
             http://127.0.0.1:48721
19:48:31  -> Sources discovered
             2 sources · Retail · Forever · Up to date · 550ms
20:48:31  -> Reconciliation complete
             2 sources · Up to date · 550ms
20:49:45  -> Import queued · Retail
20:49:46  OK Import completed · Retail
             +3 new observations · 2,739 existing
```

Capable interactive terminals use green success marks, cyan activity arrows,
amber warnings and red errors; timestamps and secondary text are muted.
Redirected output, CI, and non-ANSI terminals use plain text and ASCII indicators
(`OK`, `->`, `!`, `X`, `-`) without wrapping long URLs to terminal width. Logs
scroll normally, with no dashboard, animation, panels or screen clearing.
All external values are literal text, never trusted markup; terminal controls
are sanitized. Complete entries remain atomic under concurrent logging.

The CLI's stateless `CompanionLogPresenter` selects and formats known stable
event IDs using their original structured properties, never by parsing a message.
Routine startup metadata and initial watcher readiness are not repeated on the
normal console. The actual listening event reports readiness only after startup;
the completed discovery report supplies source counts and labels. These can arrive
in different orders; there is no buffered startup aggregator or inferred readiness.
An idle periodic reconciliation still emits a compact heartbeat. Outstanding
imports/retries and source-read problems are not reported as "Up to date."

Imports identify the discovered client (for example Retail or Forever), not a
reverse-engineered source hash or assumed GameContext. When a client has multiple
sources, labels add the installation name, then account only if needed to
disambiguate; indistinguishable names add a short identifier. Recognized routine events never
dump full source IDs or operation GUIDs. Log labels are populated during existing
discovery and passed as structured metadata; logging does not query the filesystem
or database, and API responses do not expose these internal labels.

Use **`serve --verbose`** for diagnostic presentation: original messages,
categories, event IDs, structured properties, scopes, and detailed exceptions.
The flag sets Debug as the default minimum through standard .NET logging options;
explicit category/provider level configuration still takes precedence.
`Logging__SpectreConsole__Verbose=true` enables the same presentation through
configuration without changing the configured minimum level. Debug requires
`Logging__LogLevel__Default=Debug` or a category-specific equivalent.
Normal mode still shows explicitly enabled Debug events, unexpected warnings,
errors and critical events through a generic fallback. Exception messages and
inner causes remain visible normally; stack traces are available in verbose mode.
Selection only affects this console provider: the original event, properties,
level and exception remain available to other registered logging providers.
Verbose collection values render as bounded lists rather than CLR type names.
The limits are 16 items per collection, three collection levels, 512 characters
per scalar and approximately 2 KiB per property, with `...` indicating truncation.
Collections shared by the message and property line are formatted once per entry.
Microsoft logging-template collection expansion uses the same bounds; custom
`ILogger` message formatters remain responsible for their own execution.
Empty strings/collections are omitted from optional property sections; nulls
remain explicit as `(null)`. Multiline values keep their continuation indentation.

Information events describe enabled/disabled monitoring, effective interval and
root count, watcher readiness/recovery, meaningful reconciliation summaries,
automatic import admission and import outcomes/counts, and shutdown. Summaries
include combined trigger reasons, discovered sources, submitted imports, duration,
diagnostic codes and pending sources. A healthy periodic pass still logs when
nothing changed. Repeated watcher/checkpoint outages warn once until recovery;
unexpected failures retain error details. The one-second checkpoint maintenance
evaluation does not emit Information heartbeats.
Checkpoint-only work rechecks current eligibility when it reaches the bounded
processing lane. Dirty metadata causes persistence, not full source discovery.
Sources waiting on an active import or with a stale retry deadline but no
outstanding work do not cause maintenance inspections. Due failed/inaccessible
sources still retry, and completion wakes monitoring when newer observed bytes
require reconciliation. Filesystem/API requests and periodic fallback discovery
still perform full reconciliation, including during an active import.
The API's pending-source count continues to mean outstanding source work (which
includes active imports); console telemetry distinguishes importing, waiting
for retry and awaiting reconciliation. Pending checkpoint acknowledgement is
reported separately, not counted as another pending source.

Debug events include settled file-change hints, reconciliation starts, unchanged
sources, superseded fingerprints, source inspection failure codes and exception
details. `source-changed-during-read` is an expected unstable write, distinct from
`source-read-failed` (inaccessible source) and `invalid-source-encoding`. Short-term
byte stability is not semantic completeness: parser/import validation and retries
remain authoritative for temporarily incomplete writes. The two reads, existing
250 ms quiet interval, metadata/byte comparisons, strict UTF-8, and C07's exact
imported-byte checkpoint identity are unchanged. No historical file copies are kept.

Watcher outages retain periodic fallback discovery. To investigate flapping, use
`serve --verbose` or enable Debug for `ArtisanLogbook.Runtime.SourceChangeFeed`
alongside diagnostic presentation. Debug records include subscription/disposal
attempts, native error origin, exception type/HResult, buffer/filter settings and
full exception details. A failure before readiness is distinguished from an
active watcher failure. An overflow, access failure or root disappearance must
be diagnosed from those records, not inferred from a normal-mode outage message.
Installation roots are still watched recursively so new flavors/accounts are
detected; managed SavedVariables filtering does not reduce native event traffic.
Share only a narrowly bounded outage/recovery excerpt, redacting local paths and
source/account identifiers as appropriate; SavedVariables content is not needed.

Standard .NET logging configuration controls filtering, including environment
variables such as `Logging__LogLevel__Default=Debug` or
`Logging__LogLevel__ArtisanLogbook.Runtime=Debug`. Microsoft and ASP.NET Core
warnings/errors remain visible. Console logging has one owner: the Spectre
registration replaces the framework console provider without clearing other
logging providers.

Set `Logging__SpectreConsole__IncludeScopes=true` to include logging scopes
(off by default, enabled by `--verbose`), or `Logging__SpectreConsole__ForcePlainText=true` to request
plain text even in an ANSI terminal. Provider-specific filters use the standard
`Logging__SpectreConsole__LogLevel__<category>` keys.
If console rendering or output fails, the provider reports the failure and the
sanitized plain entry to stderr instead of aborting monitoring or an import.

### HTTP and shutdown

Kestrel binds **IPv4 loopback only** (`127.0.0.1`) on the effective preferred port,
falling back to an OS-assigned loopback port only when that port is already in use.
The actual URL is printed at startup. The local `/api/v1/` HTTP API and its
OpenAPI document are described in [Local HTTP API](api.md). Bundled browser assets
at `/` belong to C12.

The process stays active without a browser. Ctrl+C, SIGTERM, or normal host
shutdown stops hosted work and disposes the writer, releasing database ownership.
New runtime import requests are rejected once stopping begins; already admitted
work may complete or roll back before the writer is disposed. Shutdown cancellation
is passed to workers, not used to prematurely close the database beneath them.
Transactional writes retain C03's serialization, commit, and cancellation rollback
behavior. Failed startup also disposes acquired resources. Forced termination
cannot guarantee graceful disposal; DuckDB's WAL/transaction guarantees still apply.

If a synchronization operation cannot stop before the deadline, shutdown reports
failure. While the process remains alive, the host and its data-directory lease
are retained until that operation and admitted work finish; a new host cannot
take ownership during that time. A failed deferred cleanup retains the lease
until process exit. Terminating the process does not guarantee graceful cleanup.

The desktop shell and `serve` use a local data-directory ownership file;
DuckDB's native process-level lock separately protects the database. Neither
lock requires deleting database/WAL files, IPC, or HTTP forwarding. A second
host, or a manual `import`/`status` in another process, fails clearly while the
relevant ownership is held. Different data directories and databases are
independent, although each host must use an available port.

## Installation and SavedVariables discovery

Automatic detection is a bounded set of hints, not a drive scan or a dependency
on Battle.net:

- Windows: Program Files, Program Files (x86), the system drive's `Games`, and
  the user's `Games`, each with a `World of Warcraft` child.
- macOS: `/Applications/World of Warcraft` and the user's `Applications`.
- Linux: the user's `Games/World of Warcraft`, the default Wine prefix, and a
  common Lutris `Games/world-of-warcraft/drive_c/Program Files (x86)` location.

Other launchers, custom prefixes, drives, and mount points may require manual
entry. The service validates layout, not directory names or launcher metadata.

For every configured root, discovery inspects only direct client directories
and the fixed account-level SavedVariables layout:

```text
<root>/<client>/WTF/Account/<account>/SavedVariables/ArtisanLogbook_Core.lua
```

All accounts and client directories are considered, including Retail, Classic
variants, Forever, and future names. Missing account/ledger directories are
normal; no files is an explicit unsuccessful import, not a successful empty
operation. Backups, temporary files, UI and Tracer SavedVariables, and
character-level or unrelated directory trees are not scanned. Paths are
normalized, sorted with the OS path comparer, and deduplicated. Directory links
(including root ancestors) and ledger links are skipped with diagnostics;
select a physical installation path. Hard-link aliases and case aliases on
case-insensitive Unix filesystems are not physically deduplicated; C07/C02
identity reconciliation still makes repeated observations idempotent.
Inaccessible/broken configured roots, account entries, and known client source
branches produce errors and do not hide other discoverable ledgers. Incidental
failures inspecting unrecognized installation children or `Interface/AddOns`
layout hints are warnings, as are skipped filesystem links. Discovery never
reads ledger contents or writes files.

## Import

The thin command opens/disposes C03 and invokes C07's
`CompanionImportService.ImportSavedVariablesFileAsync`. C04 gets the game project
and optional progression track from SavedVariables; there is no flavor argument.
C01/C02 validation/reconciliation and C03 transactional persistence remain the
only promotion path. Reimporting unchanged input is idempotent; compatible
unknown-to-known enrichment is retained. A rejected/conflicting batch commits
**no** craft or dimension changes. Failed source reads and database errors are
distinct from rejected source data. A first failed/rejected import may leave an
initialized but empty database.

With an explicit source file, behavior is unchanged: no configuration is needed,
loaded, searched, or modified. With no source argument, the command loads shared
settings, discovers all Core ledgers, and imports each through that
same C07 API into one database. Directory names **never** infer or override
C04's source-derived GameContext. Each file has its own transaction; rejected
or failed files do not roll back separately committed valid files. Processing
continues across independent files, with a compact per-source summary and final
committed-craft totals. Totals count observations handled across files,
not unique database cardinality (use `status` for that).

Partial success is explicit and returns nonzero. Any failed file or discovery
error returns 3; otherwise a rejected file returns 2. Discovery warnings
(including skipped links) and source coverage/evidence warnings do not fail
an otherwise successful import or mark it partial. Discovery diagnostics remain
visible in both output modes. No configured
root returns 1 and advises `artisanlogbook init`; malformed/unreadable/unsupported
settings or no discovered ledgers return 3 without opening DuckDB.

### Normal output

Installation imports show one table of new, existing, enriched, and outcome
counts per source, without repeated full paths or low-level report tables.
Labels use client-directory names only for presentation (`_retail_` becomes
`Retail`, `_forever_` becomes `Forever`). Shared labels include the account
directory and, when necessary, a deterministic installation number based on
sorted configured roots. These labels never classify the canonical GameContext.
Explicit-file imports show the filename and change summary without an
installation table. First imports emphasize newly preserved observations.

An unchanged successful installation reimport looks like this (illustrative,
not live source data; table borders omitted):

```text
Artisan Logbook - Import
Source     New   Existing   Enriched   Result
Forever      0         30          0   successful
Retail       0      2,702          0   successful

Import complete - no changes.
2,732 existing crafts / 0 new / 0 enriched
```

Relevant source warnings/information are grouped by stable code and severity.
Counts are **diagnostic occurrences**, not rejected crafts, unique affected
crafts, or recovered attempts. The same occurrence exposed through C07's source
and coverage views is counted once; separate equal occurrences remain separate.
Group lines identify affected source labels. Unknown codes retain their original
locations/messages in normal output, and errors/conflicts are never collapsed
into warning counts.

### Attribution and suppression

C04 associates diagnostics emitted while mapping a complete grouped observation
with its canonical `(Origin, Observation)` identity. It does not parse IDs from
messages or locations, and it does not treat a local craft ID as globally unique.
Schematic variation is directional: each occurrence belongs to the current
craft's differing schematic snapshot, not to every craft sharing that recipe.
C03 exposes per-observation committed reconciliation outcomes through C07;
no diagnostic history, database schema change, or source mutation is needed.

- Inserted crafts' diagnostics remain visible.
- Already-present crafts' warnings/information are suppressed.
- Enriched crafts' known diagnostics appear only when their relevant recipe,
  output, reagent/completeness, or schematic evidence changed. Unrelated
  enrichment does not repeat an unknown-recipe warning. New diagnostic codes
  conservatively remain visible on enrichment.
- Ledger-level lineage, legacy outcome, missing-rollup, and aggregate-only
  notices appear when observations or dimensions commit changes, not on an
  unchanged successful reimport with retained crafts.
- Unattributed diagnostics, missing associations, and ledgers with no retained
  observations remain visible conservatively: existing craft reconciliation
  cannot establish prior ingestion of those conditions. Legacy clone lineage
  uncertainty is unchanged; presentation cannot make independently diverged
  ledgers safe to combine.
- Rejected/failed imports and all errors, validation failures, conflicts,
  source-read failures, and persistence failures are never suppressed.

Enrichment comparisons match the underlying history contracts: output/reagent
rows use order-independent value equality with occurrence multiplicity preserved
(C01 also rejects duplicate canonical grains). Evidence uses C03's sequence
equality, preserving multiplicity and C01's ordered output callbacks. C02 sorts
and deduplicates evidence when merging two non-null collections, but can retain
duplicates when one side is null; reporting does not assume uniqueness.

Unknown recipes are valid incomplete evidence, **not rejected crafts**.
Aggregate-only history is **not recovered** and is never counted as canonical
crafts. Files that fail/reject are identified by full path with actionable
details and an explicit no-commit statement. Other valid files remain committed;
partial success and existing nonzero exit codes are preserved.

### Verbose output

`--verbose` works with installation and explicit-file imports:

```text
artisanlogbook import --verbose
artisanlogbook import snapshot.lua --verbose
```

It adds full source/database paths, the existing detailed C07 craft/dimension
counters, observed counts, all source/coverage diagnostics (including normally
suppressed ones), original locations and messages, validation and reconciliation
details, input/persistence failures, discovery diagnostics, per-file outcomes,
aggregate coverage detail, and installation totals. It is presentation-only:
parsing, identity, reconciliation, transaction boundaries, persistence, and exit
codes are identical to normal mode.

Diagnostic text, paths, and account labels may contain private source
information; do not upload raw terminal logs or SavedVariables.

## Portable history

Use the `history` subcommands to move canonical crafting history between
computers offline. `al` can be used if installed as an alias for `artisanlogbook`.

```sh
artisanlogbook history export crafts.alhistory
artisanlogbook history import crafts.alhistory
artisanlogbook history import crafts.alhistory --database another-history.duckdb
```

Stop `serve` (or any other Companion/DuckDB writer) on the selected database
before running either command. Both commands use the [shared history
database](#database-location) by default and accept `--database <PATH>`. Archive
paths are relative to the working directory unless absolute.

Export reads the existing database without creating or changing it. It writes
one committed snapshot across all game contexts as a ZIP of streaming NDJSON
datasets. Use a `.alhistory` filename
in an existing directory. An existing file is eligible for replacement only
if it is identifiable as a current v1 history ZIP; the new file is
written and flushed before same-directory atomic replacement on filesystems
that support it.

Import verifies a private temporary copy of the archive before opening the
selected history database, then merges it in one transaction. A database
override does not require a specific extension, but must not point at the archive, SavedVariables, or
reserved Companion settings and state files. The summary distinguishes
inserted, enriched, and already-present crafts. Dimension counts cover
explicit archive metadata, not placeholders created for craft references.
A rejected import commits no craft or dimension changes. Use the reported
craft ID and field (or dimension key) to investigate conflicts. For uncertain
legacy lineage, keep both sources and inspect them in
separate databases rather than assuming matching IDs identify the same craft.
Ctrl+C cancels the transfer before final rename or commit. Development-only v1
Brotli bundles are incompatible; re-export them from their source database.

`artisanlogbook import` still imports WoW SavedVariables; neither `history`
command reads them as history or writes them. There is no cloud transport, and
settings, pins, hidden items, saved investigations, and monitoring state are
not transferred. See the [format specification](history-exchange.md) for v1
limits, compatibility, and legacy identity caveats.

## Synchronization

`sync` incrementally synchronizes this installation's history with other
installations through a shared, **trusted** directory or the personal OneDrive
app folder of a signed-in Microsoft account. Each installation
publishes immutable batches of its own changes and imports the batches of
others. See [incremental synchronization](synchronization.md) for the protocol,
guarantees and security model.

Each storage provider is a subcommand with its own actions; `run`
synchronizes:

```sh
artisanlogbook sync onedrive run
artisanlogbook sync directory run /mnt/shared/artisan-sync
artisanlogbook sync directory run ../shared --database another-history.duckdb
artisanlogbook sync directory status /mnt/shared/artisan-sync
artisanlogbook sync status
```

| Command | Purpose |
| --- | --- |
| `sync onedrive run` | Synchronize with the connected OneDrive app folder |
| `sync onedrive login`, `status`, `diagnose`, `logout` | Manage and check the OneDrive connection ([below](#onedrive)) |
| `sync directory run <PATH>` | Synchronize with a shared directory |
| `sync onedrive enable`, `sync directory enable <PATH>`, `sync disable` | Configure [automatic synchronization](#automatic-synchronization) in `serve` |
| `sync directory status <PATH>` | Local synchronization state for that directory |
| `sync status` | Local synchronization state for every location |

`sync`, `sync onedrive` and `sync directory` alone print help and exit with
code 1; they never synchronize. Options belong to the action that uses them
and are rejected elsewhere with exit code 1.

The `run` action is explicit because Spectre.Console.Cli 0.49, which the CLI
uses, cannot bind options or arguments to the default command of a nested
provider: `sync onedrive --diagnostics` and `sync directory <PATH>` would be
rejected or ignored. An explicit action is unambiguous, so a directory named
like an action (`sync directory run status`) is still a path. Later Spectre
releases support default provider commands, so `run` can become implicit after
an upgrade without changing its meaning.

`run` options:

- `--database` selects the history database as for other commands.
- `--target-batch-mib <1-1024>` sets the target archive size of published
  batches (default 8); a single larger record is still published.
- `--reinitialize` is needed only to start a new namespace in a previously
  used location whose marker file is missing. Without it, a missing marker is
  treated as an unmounted or incomplete location and nothing is published.

The directory given to `sync directory run` must already exist. Use the same
directory on every computer, for example a mounted local or network folder.
Before the first run, personally confirm that the intended destination is
mounted and available: an empty mountpoint can exist even when the share is
absent. The manual run initializes an unbound directory without an extra
option, or joins an existing marker. Relative paths resolve against the working
directory. Stop `serve` (or any other DuckDB writer) first.

Deprecated: `sync --directory <PATH>` (also `--directory=<PATH>`) still runs
`sync directory run <PATH>` with the same options and the same location and
checkpoints, after printing a deprecation warning. Use the new form. The
unreleased `sync --onedrive` option has been removed; use `sync onedrive run`.

### OneDrive

`sync onedrive run` synchronizes through Microsoft Graph with the account
connected by `sync onedrive login`; the OneDrive desktop client is not needed. `login` uses
the official Artisan Logbook application registration, so no registration of
your own is needed; `--client-id <APPLICATION-ID>` optionally uses a custom
one instead (see [OneDrive synchronization](onedrive.md)). Without
`--client-id`, an existing connection keeps the application it was created
with.

```sh
artisanlogbook sync onedrive login
artisanlogbook sync onedrive login --browser
artisanlogbook sync onedrive login --full-drive
artisanlogbook sync onedrive login --client-id <APPLICATION-ID>
artisanlogbook sync onedrive status
artisanlogbook sync onedrive run
artisanlogbook sync onedrive run --diagnostics
artisanlogbook sync onedrive diagnose
artisanlogbook sync onedrive logout
```

- `login` signs in interactively with a device code (or, with `--browser`, the
  system browser with PKCE), resolves the app folder and stores the nonsecret
  connection. A first connection turns on
  [automatic synchronization](#automatic-synchronization), so `serve` synchronizes without another
  command. It does not synchronize now. Signing in again (for example after credentials expired)
  keeps any saved choice, and it never replaces a chosen directory. `login` takes the
  synchronization lock before signing in. While a cycle runs it is rejected with nothing changed;
  retry a moment later. Changing the application or account requires `logout` first. It fails when secure
  credential storage is unavailable rather than storing tokens in plain text.
- `login` requests only the app-folder permission (`Files.ReadWrite.AppFolder`)
  by default. `--full-drive` explicitly selects the FullDrive authorization
  mode, which requests `Files.ReadWrite` (access to the whole OneDrive) after
  printing a warning. Companion still works only inside its app folder. The
  mode is stored with the connection. Logging in again with the other mode
  changes it without changing the synchronization location or checkpoints.
  A permission failure never switches mode automatically; see
  [authorization modes](onedrive.md#authorization-modes).
- `run` acquires tokens silently for the stored mode. If
  interaction is needed (expired or revoked consent), it fails with exit code 3 and asks you to run
  `login` again; nothing is published or consumed.
- `status` prints the application, account, drive, app folder, authorization
  mode and location identity, then checks silent sign-in and app-folder access (exit code 3 on
  failure).
- `run --diagnostics` performs an ordinary synchronization and additionally prints the last 40 Microsoft
  Graph requests after the run, sanitized: method, path without query string,
  status, Graph error and inner error codes, a bounded redacted error message,
  `request-id`, `client-request-id`, date, authorization mode and, for
  upload-session requests, the request body (protocol file name and
  conflict behaviour only). Tokens, `Authorization` headers, query strings,
  preauthenticated upload and download URLs and history content are never
  printed. `--diagnostics` is valid only on `sync onedrive run`. Without it, a
  failure still reports the HTTP status, error codes and `request-id`.
- `diagnose` does not synchronize; it actively probes upload-session compatibility with the stored connection
  and mode (silent sign-in only). It creates a new
  `diagnostics-<timestamp>-<random>` folder in the app folder, compares
  `createUploadSession` request variants there (each created session is
  cancelled at once, so nothing is written), publishes one small probe object
  through the production path, publishes different bytes under the same name
  to confirm it is not replaced, reads it back, and deletes the folder by its ID unless
  `--keep` is given. It never touches the `sync` folder, local checkpoints or
  the history database, and never changes the authorization mode. The
  historical `legacy-file-size` request, which OneDrive Personal rejects, is
  kept as a labelled probe and reported as `[EXPECTED FAILURE]`. Exit code 0
  means the production request and path worked; see
  [live acceptance diagnostics](onedrive.md#live-acceptance-diagnostics).
- `logout` removes locally cached credentials and the connection, and stops automatic OneDrive
  synchronization (a directory destination is unaffected). Local and remote history, checkpoints
  and prepared publications are kept. If the settings file cannot be updated, nothing is signed
  out and it reports the error. It does not revoke
  the consent granted on Microsoft's side; see
  [revoking access](onedrive.md#revoking-access).

The summary reports:

- published batches and changes;
- imported batches, canonical changes and inserted, enriched and already-present
  crafts and dimensions;
- conflicting, rejected, gapped and incomplete batches;
- pending prepared batches and unpublished changes;
- the publication and per-stream consumption checkpoints.

Run the same `run` command again until it completes cleanly after other computers have
published. Ctrl+C stops at a safe point; rerunning resumes without losing
prepared work.

`sync status` reads only local synchronization state (it opens neither the
history database nor the remote location). It prints:

- the device ID and bound locations;
- publication streams and pending batches;
- consumption checkpoints;
- recorded issues.

Synchronization state lives under the data directory in `synchronization/`. Do
not copy it to another installation. `sync status` also shows whether
automatic synchronization is on and its destination.

### Automatic synchronization

`serve` synchronizes in the background with one destination. For OneDrive,
connecting is enough:

```sh
artisanlogbook sync onedrive login
artisanlogbook serve
```

These commands are optional controls:

```sh
artisanlogbook serve --sync false        # this run only; saved preferences are unchanged
artisanlogbook serve --sync true         # this run only; needs a configured destination
artisanlogbook sync onedrive enable [--interval <SECONDS>] [--target-batch-mib <MIB>]
artisanlogbook sync directory enable <PATH> [--interval <SECONDS>] [--target-batch-mib <MIB>]
artisanlogbook sync disable
```

- `--interval` is 60–86400 seconds (default 300). `--target-batch-mib` is
  1–1024 (default 8).
- Precedence: `serve` options > a saved `enable` or `disable` > an existing
  OneDrive connection > off. Without a connection or a saved destination,
  nothing is contacted. Installations that were connected before upgrading
  and have no saved choice synchronize without another command.
- `enable` and `disable` only save preferences in the settings file; they do
  not contact the destination. Enabling another provider replaces the previous
  destination. `sync onedrive enable` re-enables after `disable` and warns
  when not connected yet. `sync directory enable` saves a trusted path outside
  the data directory without contacting or creating it; the path may be
  temporarily unavailable, such as a disconnected network share. Automatic
  synchronization retries storage unavailability with bounded backoff and
  resumes when the share returns. It joins an existing marker, but never
  initializes an unbound directory without one. For first initialization,
  confirm the destination is mounted, stop `serve`, and run
  `sync directory run <PATH>`; then restart `serve`. If the marker appears
  through replication instead, automatic synchronization can join it on retry.
- `PATH` may be a local directory, Windows UNC path or mapped drive, or a
  mounted filesystem path. The operating system remains responsible for
  mounting the share and providing access; Companion does not collect storage
  credentials.
- See [shared-folder setup and acceptance](shared-folder.md) for NAS, SMB,
  mounted-filesystem and external synchronization client examples.
- `disable` keeps credentials, checkpoints and remote history, and stays in
  effect across restarts, upgrades and later `login`s until `enable`.
- `sync onedrive run` synchronizes once regardless of these preferences.
- Restart a running `serve` after `enable` or `disable`, or change its
  preferences through the [HTTP API](api.md#synchronization), which applies
  them immediately. `login` (including a first connection) and `logout` are
  picked up by a running `serve` within about 30 seconds without a restart.
  `--sync-interval` overrides the interval for one run.
- While `serve` owns the database, a manual `sync ... run` fails with the
  database lock message; rely on the automatic cycle instead.
- `sync onedrive login` and `logout` are rejected while a cycle is running;
  retry a moment later.

Scheduling, retry, failure states and recovery are described in
[automatic synchronization](synchronization.md#automatic-synchronization-c10).

## Status

Status reports existence, schema version, total canonical craft count, oldest
and newest timestamps (UTC, microsecond display precision), and counts grouped
by game context, including numeric Blizzard project ID and progression track.
It uses C03 aggregate SQL, not `ReadAll`, and excludes dimension-only contexts
without crafts. This is an operational inventory across contexts, not an
analytics dashboard; future analytical queries still select exactly one context.

```text
History status (read-only).
Schema version      2
Canonical crafts   15
GameContext    Project ID    Progression track    Crafts
Retail         1            (unspecified)        15
```

For a missing database, status returns success and advises importing a snapshot.
For locks, close other Companion/DuckDB processes using this database and retry.
Do not delete the database or its WAL. Commands do not coordinate with other
processes. `status` never starts a host, watcher, server, or background service.

## Erase

`artisanlogbook erase [--database <path>] [--yes]` permanently deletes the
history database, its DuckDB write-ahead log and its source-monitoring
checkpoints (`<database>.monitoring.json`), so the next `import` or monitored
`serve` rebuilds history from SavedVariables. It accepts any DuckDB file,
including one whose schema is unsupported, and refuses a path that is not a
DuckDB database. SavedVariables, `settings.json` and `application-state.sqlite3`
(pins, hidden entries and saved investigations) are kept.

Erase asks for confirmation (default **No**); canceling leaves everything
unchanged. Noninteractive use requires `--yes` and otherwise returns a usage
error. A missing database is reported as nothing to erase. Erase fails without
deleting anything while another Companion/DuckDB process, such as `serve`, holds
the database; stop that process and retry. There is no undo: back up the file
first if you may need it.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Successful init/import/history import/history export/status/erase/help/version, completed sync or sync status, clean serve shutdown; also canceled init/erase and missing-database status/erase |
| 1 | CLI parsing/settings-validation error, missing installation configuration, noninteractive init, or noninteractive erase without `--yes` |
| 2 | Import rejected: malformed/unsupported source, validation, or conflict; sync completed with outstanding conflicts, rejected, gapped or incomplete batches, or an unsupported shared directory |
| 3 | Failed operation: source read, permissions, database/lock/schema/configuration failure, no ledgers, incomplete discovery, or unavailable synchronization storage |

## Operational boundaries

Only `serve` starts the local application host and can monitor source files.
Synchronization runs through `sync ... run`, or inside `serve` once explicitly
enabled. No command recovers aggregate-only history that has already lost
per-craft detail. Only one process should write to a DuckDB file at a time.
Do not delete a database's write-ahead log to resolve a lock; use `erase` only
to discard history intentionally.

Source snapshots can contain private game account or character data. Back them up, and share only sanitized fixtures or redacted diagnostics.

## Implementation reference

For service ownership and runtime contracts, see [Companion Runtime](../../src/companion/src/Runtime/README.md). Development tests and CI instructions live in [CONTRIBUTING](../../CONTRIBUTING.md).
