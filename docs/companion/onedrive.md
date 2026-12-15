# Personal OneDrive synchronization (C05)

The OneDrive provider lets two or more Companion installations that use the
same **personal Microsoft account** synchronize through Microsoft Graph v1.0.
It needs neither the OneDrive desktop client nor a locally synchronized
OneDrive folder. It is one more C05 `ISyncStorage` provider: the
[C08 protocol](synchronization.md), batches, checkpoints, recovery and
reconciliation are unchanged.

```text
Local DuckDB -> C03 journal -> C08 SynchronizationService -> ISyncStorage
                                                             |-- LocalDirectoryStorage
                                                             '-- OneDriveStorage -> Microsoft Graph -> app folder
```

> **Status.** The provider and its CLI are covered by automated tests against
> an emulated Graph service and the real MSAL client. **No live personal
> OneDrive acceptance has been performed.** See the
> [known app-folder problem](#known-app-folder-problem-on-personal-accounts)
> and [live acceptance](#live-acceptance).

## Authorization modes

The provider supports two explicit authorization modes. Each requests exactly
one delegated Microsoft Graph file permission. MSAL also adds the standard
OpenID Connect scopes it needs to identify the account and renew tokens
(`openid`, `profile` and `offline_access`).

| Mode | How to select | Delegated permission | What Microsoft grants |
| --- | --- | --- | --- |
| **AppFolder** (default) | `sync onedrive login` | `Files.ReadWrite.AppFolder` | Only the application's own folder, `Apps/<application name>` |
| **FullDrive** (opt-in) | `sync onedrive login --full-drive` | `Files.ReadWrite` | Read and write access to **all files in the user's OneDrive** |

- **AppFolder is the default and the preferred least-privilege mode.**
- **FullDrive is a fallback** for the known app-folder problem described
  below. Before authentication, `login --full-drive` prints a warning
  explaining the broader access, and the consent screen asks the user to
  grant access to all their files.
- **In both modes the provider works only inside the verified app folder.**
  Every Graph request after app-folder discovery is addressed relative to the
  pinned drive and app-folder item IDs (see
  [Microsoft Graph operations](#microsoft-graph-operations)). The broader
  token is never used outside the app folder. However, a token issued in
  FullDrive mode *could* access the whole drive, and that is what the user
  consents to.
- `Files.ReadWrite.All` and other broader permissions are never requested.
  The two file permissions are never requested together.
- **There is no automatic escalation.** An AppFolder failure, including a
  `403`, never switches to FullDrive. Changing mode always requires an
  explicit `login` with the other mode, which shows a new consent prompt when
  needed.
- The mode is non-secret connection configuration stored in
  `connection.json`. Silent token acquisition (`sync onedrive run`,
  `onedrive status`) requests the persisted mode's permission. A connection
  saved before modes existed loads as AppFolder.
- **The mode is a capability of the connection, not the identity of the
  synchronized collection.** Re-authorizing the same application, account,
  drive and app folder with another mode keeps the C08
  [location identity](#local-files-and-identity-binding), namespace binding
  and checkpoints. A different account, application, drive or app folder is
  still rejected or isolated as before.

### Known app-folder problem on personal accounts

Microsoft's documentation and public reports conflict on whether
`Files.ReadWrite.AppFolder` is enough for personal accounts:

- The [app folder guide](https://learn.microsoft.com/graph/onedrive-sharepoint-appfolder)
  says `Files.ReadWrite.AppFolder` lets an application read and write items in
  its app folder through `special/approot`, including by item ID and by path
  relative to it.
- The permission table of
  [create upload session](https://learn.microsoft.com/graph/api/driveitem-createuploadsession?view=graph-rest-1.0)
  lists `Files.ReadWrite` as the least-privileged delegated permission for
  personal accounts and does not mention the app-folder permission.
- Open reports describe failures in practice:
  - [OneDrive/onedrive-api-docs#1667](https://github.com/OneDrive/onedrive-api-docs/issues/1667):
    `403` on `createUploadSession` under `approot`.
  - [OneDrive/onedrive-api-docs#1929](https://github.com/OneDrive/onedrive-api-docs/issues/1929):
    newly consented app and user pairs get `403 accessDenied` with inner error
    `serviceReadOnly` (sometimes preceded by `serviceNotAvailable`, "User is
    pending provisioning") on every drive endpoint. Pairs consented earlier
    keep working.
  - [OneDrive/onedrive-api-docs#1930](https://github.com/OneDrive/onedrive-api-docs/issues/1930):
    the same `403`s with `Files.ReadWrite.AppFolder`, which disappear when only
    the scope changes to `Files.ReadWrite`.

Live acceptance has since shown that, with the official registration and a
newly consented personal account, `Files.ReadWrite.AppFolder` is enough for
sign-in, app-folder discovery, folder creation by ID and `createUploadSession`
on the production ID-based endpoint. Fragment upload with immutable
create-if-absent publication and readback, and complete synchronization runs,
have since been verified too (see the [live results](#live-results)).
Two-device synchronization and the remaining
[Stage A](#stage-a--restricted-permission) checks still need live
verification (#104).

### Troubleshooting permission errors

A `403` is reported as `PermissionDenied`, with the Graph error code and inner
error codes. `login` then removes the new credential and writes no connection.
Not every `403` is the app-folder problem. Before switching mode:

1. Check that the user accepted the consent screen and, with a custom
   `--client-id`, that its registration has the delegated permission for the
   mode used. The official registration has both.
2. Check the account at <https://account.live.com/consent/Manage>.
3. Note the failing operation, HTTP status and inner error code.

Only `403 accessDenied`/`serviceReadOnly` (or `serviceNotAvailable`) on
app-folder operations for a new consent matches the reports above. Using
FullDrive is a deliberate owner or user decision. Run
`login --full-drive` explicitly; Companion never makes that choice itself.

## Application registration

Companion ships the public application (client) ID of the official Artisan
Logbook Companion registration, **`3747fa47-7ce5-44a3-9a7d-2f3bc9774b1a`**
(`OneDriveConnection.DefaultClientId`). **Ordinary users do not register an
application**; `sync onedrive login` uses it. The official registration is
configured exactly as the steps below describe: personal Microsoft accounts
only, mobile and desktop platform with `http://localhost`, public client flows
enabled, both delegated file permissions and no client secret.

`--client-id <ID>` remains an optional override for forks, development and
testing with a custom registration. The application used is chosen in this
order:

1. an explicit `--client-id`;
2. otherwise, the application of the existing connection, so re-running
   `login` (for example to change authorization mode) never switches an
   existing connection to another application silently;
3. otherwise, the official registration.

Naming a different application than the connected one is refused until
`logout`. The client ID is part of the location identity, so a connection
keeps the client ID it was created with. A client ID is public configuration,
not a secret. No client secret or certificate is ever used.

### Creating a custom registration (optional)

Only needed for a custom `--client-id`. Create a public-client registration in
the [Microsoft Entra admin center](https://entra.microsoft.com). A Microsoft
Entra tenant is required to own app registrations, even for personal-account
applications.

1. **App registrations → New registration**
   - *Name*: for example `Artisan Logbook Companion`. OneDrive names the app
     folder after this display name when it is first created.
   - *Supported account types*: **Personal Microsoft accounts only**. The
     provider uses the `consumers` authority. Work and school accounts are not
     supported.
   - *Redirect URI*: leave it empty here and add it in the next step.
2. **Authentication**
   - Add a platform: **Mobile and desktop applications**, custom redirect URI
     **`http://localhost`**. Used by `--browser` sign-in (system browser,
     authorization code with PKCE). MSAL listens on a random loopback port,
     which Entra accepts for `http://localhost`.
   - *Advanced settings → Allow public client flows*: **Yes**. Device-code
     sign-in requires this.
   - Add no web or single-page-application platform.
3. **Certificates & secrets**: add nothing. The application is a public
   client.
4. **API permissions → Add a permission → Microsoft Graph → Delegated
   permissions**
   - **`Files.ReadWrite.AppFolder`**: required for the default AppFolder mode.
   - **`Files.ReadWrite`**: optional. Add it only if FullDrive mode is to be
     offered, for example after Stage A fails as described above.
   - Do not add `Files.ReadWrite.All`. The default `User.Read` permission is
     not used and can be removed.
   - Personal accounts consent for themselves at sign-in. No admin consent is
     needed. With the v2.0 endpoint, the consent prompt shows only the
     permission the selected mode requests (dynamic consent), so listing
     `Files.ReadWrite` does not widen AppFolder sign-ins. The consent screen
     may label the application as unverified unless publisher verification is
     configured.
5. Copy the **Application (client) ID** (a GUID) from **Overview** and pass it
   to each installation's first `login` with `--client-id`.

Do not use another product's registration.

## Using it

Setting up synchronization takes two commands:

```sh
artisanlogbook sync onedrive login    # connect OneDrive; turns on automatic synchronization
artisanlogbook serve                  # synchronizes automatically while it runs
```

All commands:

```sh
artisanlogbook sync onedrive login                    # AppFolder mode, device code (terminal/headless)
artisanlogbook sync onedrive login --browser          # AppFolder mode, system browser with PKCE
artisanlogbook sync onedrive login --full-drive       # explicit FullDrive mode (Files.ReadWrite)
artisanlogbook sync onedrive login --client-id <ID>   # custom registration instead of the official one
artisanlogbook sync onedrive status                   # connection, mode, silent sign-in and app-folder check
artisanlogbook sync onedrive run                      # one manual synchronization cycle
artisanlogbook sync onedrive run --database other.duckdb
artisanlogbook sync onedrive run --diagnostics        # synchronize and print sanitized Graph requests
artisanlogbook sync onedrive diagnose                 # isolated probes only; does not synchronize
artisanlogbook sync status                            # local checkpoints only, no network
artisanlogbook sync onedrive logout                   # disconnect; stop automatic OneDrive synchronization
artisanlogbook serve --sync false                     # optional: one serve run without synchronization
artisanlogbook sync disable                           # optional: keep the connection, stop automatic synchronization
artisanlogbook sync onedrive enable                   # optional: re-enable, or switch from a directory to OneDrive
artisanlogbook sync onedrive enable --interval 300    # optional: set the interval (and --target-batch-mib)
```

- Sign-in is always explicit, and `login` itself never synchronizes or starts
  a host. Connecting OneDrive is the opt-in to
  [automatic synchronization](synchronization.md#automatic-synchronization-c10):
  afterwards `serve` synchronizes unless you saved a different choice (see
  [Connection and automatic synchronization](#connection-and-automatic-synchronization)).
- `login` prints the permission it requests. `--full-drive` first prints a
  warning about the broader access. Both modes support `--browser`.
- `sync onedrive run` and `onedrive status` only ever acquire tokens silently,
  for the persisted mode. If interaction is required (expired session, revoked
  consent, password change, or a mode whose permission was never granted),
  they fail and ask you to run `login` again. They never open a browser or
  show a device code.
- `onedrive status` shows the authorization mode and its permission.
- OneDrive and directories are separate providers (`sync onedrive run`,
  `sync directory run <PATH>`); see the [command overview](cli.md#synchronization).
- Changing accounts is deliberate. Signing in with a different account or
  application while connected is rejected, and the new credential is
  discarded. Run `logout` first. Changing only the mode is allowed: `login`
  reports the change and keeps the location identity and checkpoints.
- `logout` removes all locally cached accounts for the application and the
  local connection file, and stops automatic OneDrive synchronization. It does
  not revoke the consent granted to the application on Microsoft's side (see
  [Revoking access](#revoking-access)). It never deletes local history, remote
  batches, checkpoints or prepared publications.
- As for directory synchronization, stop `serve` before running `sync onedrive run`,
  or enable automatic synchronization instead.

### Connection and automatic synchronization

`serve` resolves automatic synchronization at startup, and again when its
preferences are changed through the [HTTP API](api.md#synchronization) or the
connection changes, in this order:

1. `serve --sync true|false` and `--sync-interval`, for that run only. They are
   never saved.
2. An explicit saved choice: `sync onedrive enable`,
   `sync directory enable <PATH>` or `sync disable`.
3. A OneDrive connection, when no destination and no choice was saved: on,
   with OneDrive.
4. Otherwise off. An installation without a connection or a chosen
   destination makes no remote requests.

`sync status` shows the effective result and where it came from.

| Situation | `login` | `logout` |
| --- | --- | --- |
| First connection, nothing saved | On, with OneDrive. Nothing is written to the settings file. | Off. |
| Reauthentication or mode change (`login`, `login --full-drive`) | Keeps the saved choice; on stays on, off stays off. | — |
| `sync disable` was saved | Stays off; `login` says so. Run `sync onedrive enable` to resume. | Stays off; a later `login` also keeps it off. |
| `sync onedrive enable` was saved | Stays on. | Resets the choice to "not saved", so the connection is gone and synchronization is off. A later fresh `login` turns it on again, like a first connection. |
| A shared directory was chosen | Not replaced; `login` says so. Run `sync onedrive enable` to switch. | The directory keeps synchronizing. |

Interval and target batch size are kept across `login`, `logout`,
`sync disable` and `enable`.

- **Upgrades:** an installation connected before this behaviour existed, with
  no saved synchronization choice, synchronizes after the upgrade without
  another command. Nothing is migrated or rewritten; the connection supplies
  the default.
- **Why `login` writes no settings:** the connection and the settings file are
  separate stores without a shared transaction. Deriving the default from the
  connection means a successful `login` cannot leave a half-applied
  preference, and the reported state is always the effective one.
- **Why `logout` writes the settings first:** `logout` resets an explicit
  "on" for OneDrive to "not saved" *before* removing credentials. If that
  save fails, `logout` stops with "Not signed out", leaves the connection
  and credentials untouched, and can simply be retried. If removing the
  credentials then fails, the remaining connection still implies "on", so
  the state stays consistent; run `logout` again. An unreadable settings file
  is reported and left unchanged, and the logout continues, because without a
  connection `serve` cannot use OneDrive anyway.
- **Restarts:** the settings file is read when `serve` starts. Restart a
  running `serve` after `sync disable`, `sync onedrive enable` or
  `sync directory enable`, or make the change through its HTTP API instead.
  Connection changes are picked up by a running `serve` without a restart,
  within about 30 seconds: a first `login` (on when nothing explicit was
  saved), reauthentication (including a mode change) and `logout`, after which
  it reports `configuration-required`.

### Connecting from the running Companion (C11)

The Companion's [HTTP API](api.md#onedrive-connection) offers the same
connection operations to the web interface, through the same shared
application code and synchronization lock as the CLI:

- `POST /api/v1/synchronization/onedrive/sign-in` starts a sign-in in the
  system browser (authorization code with PKCE) on the computer running
  `serve`, in the background, bounded to five minutes and cancellable. Poll
  `GET /api/v1/synchronization/onedrive` for the result. The sign-in uses
  AppFolder mode, or the mode of the existing connection, and never
  escalates. An existing connection accepts only the same account and
  application; another account is discarded and reported as
  `different-account`.
- A successful first connection turns on synchronization in the running host
  immediately, under the same rules as `login`.
- `DELETE /api/v1/synchronization/onedrive` behaves like `logout`, and the
  running host stops OneDrive synchronization immediately.
- While a sign-in runs it holds the synchronization lock: cycles and CLI
  connection commands wait or are rejected, but imports, queries and status
  remain available. Stopping `serve` cancels it and saves nothing.
- Responses never contain account names or identifiers, tokens or
  authentication URLs.

Device-code sign-in, `--full-drive`, `--client-id`, `status` and `diagnose`
remain CLI-only.

### Connection and credential boundary

The C08 synchronization lock (`synchronization.lock` in the synchronization
directory) also guards the OneDrive connection. Every operation that reads the
connection, acquires or refreshes tokens, changes the credential cache,
account or authorization mode, or saves or removes the connection holds it:
`login`, `logout`, `onedrive status`, `onedrive diagnose`, `onedrive run`, and
each automatic cycle in `serve`.

- `login` takes the lock **before** any sign-in. If it is held, `login` stops
  with "no sign-in was started and nothing was changed". A rejected
  `--full-drive` login never requests the broader consent.
- Login, logout and synchronization are therefore serialized. A `logout`
  cannot be undone by a concurrent `login`, and a cycle cannot start remote
  work with a connection that was replaced after it read it.
- The lock is held for one cycle at a time. A running `serve` releases it
  between cycles, so `login` can recover expired credentials while it runs;
  when rejected, retry in a moment.
- The lock is a separate file, not the history database. Local imports and
  analytical queries continue during an interactive sign-in. A `serve` cycle
  that finds the lock held during a sign-in backs off briefly.

### Automatic synchronization while serving

Once enabled, `serve` runs a cycle shortly after startup, every
interval, and after local imports that changed history. The rules are in
[automatic synchronization](synchronization.md#automatic-synchronization-c10).
For OneDrive specifically:

- Tokens are acquired silently only, for the persisted account, application
  and authorization mode. The background worker never opens a browser, shows a
  device code, switches accounts or escalates to FullDrive.
- When silent acquisition fails, `serve` logs
  `Synchronization paused (authentication-required)` and keeps importing and
  serving. To recover, run `artisanlogbook sync onedrive login` (with the same
  `--client-id`, and `--full-drive` if that mode was in use) in another
  terminal. The running host picks up the new connection within about 30
  seconds; no restart is needed.
- `login` and `logout` are rejected while a cycle is running, with a message
  asking you to retry in a moment. Between cycles they are accepted, and the
  next cycle uses the new connection. After `logout` the state becomes
  `configuration-required`.
- Any `Retry-After` on a retryable response (`429`, `500`, `502`, `503`,
  `504`) is honoured, including on the final attempt, even beyond the 30-minute
  backoff cap. Otherwise `Network` and `Server` failures back off from 30
  seconds to 30 minutes.
- `PermissionDenied`, `QuotaExceeded`, `RootUnavailable` and
  `RequestRejected` pause synchronization. It is retried hourly, or sooner
  after the connection changes. Local imports do not repeat a rejected
  request.

Exit codes and the synchronization summary are the same as for
[`sync directory run`](cli.md#synchronization).

### Revoking access

- **Local credentials:** `sync onedrive logout` deletes the cached tokens and
  the connection on this installation. Deleting the local token cache alone
  does **not** revoke the consent or invalidate refresh tokens already issued.
- **Server-side consent:** sign in at
  <https://account.live.com/consent/Manage> with the Microsoft account, select
  the application and remove its permissions. Run `logout` on every
  installation afterwards.
- **Remote data:** delete `Apps/<application name>` in OneDrive on the web if
  the synchronized history should also be removed.

## Local files and identity binding

The provider's local, non-history files live in `<data directory>/onedrive/`,
which is created with user-only permissions:

| File | Content |
| --- | --- |
| `connection.json` | Non-secret binding: client ID, account ID, display username, drive ID, app-folder ID, collection and authorization mode (`accessMode`). |
| `msal-token-cache.bin` | Windows: DPAPI-encrypted MSAL cache. macOS and Linux: a placeholder; the data is in the Keychain or keyring. |
| `staging/` | Short-lived private copies of non-seekable uploads (deleted on close). |

Tokens never appear in settings, the history database, synchronization state,
`connection.json`, logs or the repository.

C08 binds its namespace and checkpoints to a **location identity** string:

```text
onedrive:v1;client=<client id>;account=<home account id>;drive=<drive id>;root=<app folder id>;collection=sync
```

- *account* is the stable MSAL home-account identifier (object ID and tenant),
  not the email address or display name. Renaming the account does not change
  the identity.
- Different applications, accounts, drives, app folders or collections
  produce different identities, so they never share checkpoints.
- The authorization mode is deliberately not part of the identity.
- If the app folder resolved at run time has a different drive or item ID
  from the connected one (for example, the folder was deleted and recreated),
  synchronization fails with `RootUnavailable` rather than following it.
  Signing out and in again binds the new folder deliberately.

## Remote layout

Everything lives below one collection folder in the app folder, preserving the
C08 layout exactly:

```text
Apps/<application name>/            (Graph: /drives/<drive id>/items/<app folder id>)
  sync/
    artisan-logbook-sync.json
    streams/
      <stream-guid>/
        000000000001.alhistory
        000000000001.json
```

Only C08's immutable marker, payload and descriptor objects are written. The
local DuckDB file, SQLite synchronization state, token cache and settings are
never uploaded.

Absence and unavailability are distinct:

- A missing object or folder **inside an intact root** is absence: an empty
  listing, `null` from `OpenReadAsync`, or a missing namespace marker for C08.
- A missing, replaced, deleted or inaccessible app folder is
  `RootUnavailable` (or `PermissionDenied`), never an empty result. Before a
  `404` is reported as absence, the provider confirms that the pinned app
  folder still exists with the same ID (and, once seen, that the `sync`
  collection does too).
- If the `sync` collection never existed (a fresh app folder), it is absent
  and C08 initializes it. Once the provider has observed the collection, its
  disappearance or replacement in the same run is `RootUnavailable`, and it is
  never recreated implicitly. In a later run, a deleted collection looks like
  a missing namespace marker: a previously bound installation refuses to
  publish until `sync onedrive run --reinitialize`, exactly as for an unmounted
  directory.
- Authentication errors and transient failures are errors, never an empty
  listing.

## Microsoft Graph operations

The provider is a focused, typed `HttpClient` client rather than the Graph
SDK. It needs exact control over:

- `conflictBehavior`;
- upload-session fragments and resumption;
- unauthenticated preauthenticated URLs;
- streaming;
- a single retry policy, with no nested SDK retries.

The client never follows redirects automatically.

### Root addressing

The `special/approot` alias is used **once per provider instance**, only to
discover the app folder. The result must have the folder facet, the `approot`
special-folder name, and the drive and item IDs recorded in `connection.json`.
Every later request is addressed relative to those pinned IDs:

```text
/drives/<drive id>/items/<app folder id>                    the pinned app folder
/drives/<drive id>/items/<app folder id>:/sync/<key>:<rest> objects inside it
```

The server resolves the path inside the pinned folder. If the folder is
deleted or replaced, requests fail instead of silently targeting the
replacement, which a later lookup of the mutable `approot` alias would do.
Microsoft documents addressing app-folder items by ID and by path relative to
an item under `Files.ReadWrite.AppFolder`. Whether that holds for personal
accounts is checked by [Stage A](#stage-a--restricted-permission). There is
no fallback to alias-based addressing.

The `sync` collection's item ID is pinned the first time it is seen (or when
it is created, including after losing a concurrent first-time creation race).
Its parent must be the pinned app folder. From then on every object is
addressed **relative to the pinned collection ID**, never by the collection's
name, so a replacement folder named `sync` with identical child paths is never
read or written, even though name-based requests against it would succeed.
Before every publication the provider re-reads the pinned collection by ID and
requires it to be an undeleted folder named `sync` whose parent is still the
pinned app folder; a collection that was moved away, deleted or renamed is
`RootUnavailable` and nothing is written. A `404` for a child is confirmed
against the app folder and the collection name: a missing or different
collection is `RootUnavailable`, never an absent object.

| Purpose | Request |
| --- | --- |
| Discover app folder (created on first use) | `GET /me/drive/special/approot?$select=id,name,parentReference,specialFolder,folder` |
| Verify the pinned app folder | `GET /drives/<d>/items/<root>?$select=id,folder,deleted` |
| Find the collection by name (anchoring and identity checks only) | `GET /drives/<d>/items/<root>:/sync:?$select=id,name,size,file,folder,parentReference` |
| Create the collection (never once pinned) | `POST /drives/<d>/items/<root>/children` with `conflictBehavior: fail` |
| Verify the pinned collection before writing | `GET /drives/<d>/items/<coll>?$select=id,name,folder,deleted,parentReference` |
| Create a child folder | `POST /drives/<d>/items/<coll>/children` or `POST /drives/<d>/items/<coll>:/<path>:/children`, with `conflictBehavior: fail` |
| List | `GET /drives/<d>/items/<coll>[:/<path>:]/children?$select=id,name,size,file,folder&$top=200`, following every `@odata.nextLink` |
| Read | `GET /drives/<d>/items/<coll>:/<key>:/content` → `302` to a preauthenticated download URL, fetched **without** the bearer token |
| Publish | `POST /drives/<d>/items/<coll>:/<key>:/createUploadSession` with `item: { @microsoft.graph.conflictBehavior: fail, name }` (no `fileSize`; see [live results](#live-results)), then `PUT` fragments to the preauthenticated `uploadUrl` **without** the bearer token |
| Inspect or cancel a session | `GET` or `DELETE` on the `uploadUrl` |
| Check an object after a conflict | List its parent folder and match the child name and file/folder facet |

`<coll>` is the pinned collection item ID. Before the collection exists (a
fresh app folder, first run only), the same requests address
`/drives/<d>/items/<root>:/sync/<path>:`. Every Graph address is built from
validated `StorageKey` segments below the pinned app folder or pinned
collection. Nothing outside the collection is addressed in either
authorization mode. `@odata.nextLink`, download `Location` and
`uploadUrl` values must be absolute HTTPS URLs. Next links must stay on the
configured Graph host. The bearer token is attached only to requests to that
host.

Folder creation tolerates races between devices. A `409` from creating a
folder is followed by reading the item: an existing folder is accepted, and a
file of that name is rejected as invalid data.

## Immutable publication

`PublishIfAbsentAsync` never checks for an object and then writes it. The
service enforces create-if-absent:

1. The upload session is created with `conflictBehavior: fail`. If the name
   already exists, Graph returns `409`. The provider then reads the item: a
   **file** at the exact key is `AlreadyExists`, and C08 verifies its
   digest. Any other `409` is an error.
2. Fragments are uploaded sequentially. The item is created only when the last
   byte is accepted, so an incomplete, failed or cancelled session never
   exposes a partial object.
3. If another publisher completed the same name while this session was open,
   the final fragment returns `409`. This is checked the same way and becomes
   `AlreadyExists`. The loser's bytes are never committed.
4. A `200` or `201` commit response must name the requested key with the
   uploaded size. Otherwise it is a protocol error.
5. If the commit response is lost (network failure, timeout or expired
   session), the provider queries the session or the item. If the object
   exists, it reports `AlreadyExists` and C08 verifies it. Nothing is
   uploaded again over a committed object.
6. If nothing was committed after a failure or cancellation, the session is
   deleted on a best-effort basis. Abandoned sessions expire on the server.

C08's descriptor-last ordering is unchanged: the descriptor is published only
after its payload exists.

## Uploads and service limits

- Fragments are multiples of **320 KiB** and below the **60 MiB** per-request
  limit (default 10 MiB). They are sent strictly in order, as Graph requires.
- `nextExpectedRanges` drives resumption. A `416`, or a transient fragment
  failure, triggers a session-status query, and the upload resumes at the
  first missing byte. The same prepared bytes are resent; nothing is
  regenerated.
- Server-reported progress is validated strictly. Each range must be
  `start-` or `start-end` with non-negative integers, `start <= end`, and
  within the declared payload length. A malformed or out-of-range value is a
  `Protocol` error. A `202` without ranges triggers a session-status query.
- Progress is not assumed. A `202` whose first missing byte has not passed
  the highest offset already confirmed counts as no progress. A
  server-reported missing range behind the current position is retransmitted
  legitimately. Responses without progress are bounded (`MaxAttempts` per
  session; the counter never resets on a repeated offset). Then the session is
  discarded and restarted from the prepared bytes, within the session-restart
  bound below. There is no unbounded loop.
- An expired or invalid session (`404` or `410` on the upload URL) restarts
  from the exact C08-prepared bytes, up to two times per object. No
  publication checkpoint is kept outside C08's existing outbox.
- The upload-session request carries no `fileSize`: live OneDrive Personal
  rejects it with `400 invalidRequest`. The size is declared by each
  fragment's `Content-Range` total instead, and a full drive is reported while
  fragments are uploaded or at commit: `507 Insufficient Storage`, or
  `quotaLimitReached` as the outer or inner code (including on a `403`), is
  reported as `QuotaExceeded`, never as a lost session. The open session is
  cancelled and nothing is committed.
- Seekable sources (C08's staged files) are read in bounded buffers.
  Non-seekable sources are copied first to a private staging file deleted on
  close. Memory use is one fragment buffer, independent of archive size.
- There is no new aggregate size limit. OneDrive's own single-file limit
  (currently 250 GB) is far above C08 batch targets.
- Downloads stream from the preauthenticated URL. The response is disposed
  with the returned stream and is never buffered whole.

## Errors, retry and cancellation

Failures surface to C08 as `StorageUnavailableException`. Its inner
`OneDriveException` carries a classification:

| Classification | Cause | Retried |
| --- | --- | --- |
| `AuthenticationRequired` | No cached account, interaction required, revoked consent, `401` after one forced token refresh | No. Run `login`. |
| `PermissionDenied` | `403` (see [troubleshooting](#troubleshooting-permission-errors)) | No, and never escalated to FullDrive |
| `RootUnavailable` | Pinned app folder missing, deleted, replaced or different from the connected one; pinned collection removed, moved, renamed or replaced | No |
| `QuotaExceeded` | `507`, `quotaLimitReached` | No |
| `Throttled` | `429`, `503` | Yes |
| `Server` | Other `5xx` | Yes |
| `Network` | Transport failures, timeouts | Yes |
| `RequestRejected` | `400`, `405`, `406`, `411`, `413`, `414`, `415`, `422`: Graph refused the request itself | No. Automatic synchronization pauses (`request-rejected`); run `sync onedrive diagnose` |
| `UploadSessionInvalid` | Sessions repeatedly lost or stalled without progress | No (C08 retries the pending batch on the next run) |
| `SecureStorageUnavailable` | No verified platform credential store | No |
| `Protocol` | Unexpected, malformed or unsafe responses | No (automatic synchronization backs off as for a transient failure) |

Each classification maps to a provider-independent `StorageFailureKind`, then
a C08 `SyncFailureKind`, then a C10 state, using the classification only and
never the message:

| OneDrive | Storage / C08 | Automatic synchronization |
| --- | --- | --- |
| `Throttled` | `Throttled` | Backoff, at least `Retry-After` |
| `Server`, `UploadSessionInvalid` | `Server` | Backoff, at least `Retry-After` if present |
| `Network` | `Network` | Backoff |
| `Protocol`, `SecureStorageUnavailable` | `Unavailable` | Backoff |
| `RequestRejected` | `Rejected` | Intervention required |
| `AuthenticationRequired` | `AuthenticationRequired` | Authentication required |
| `PermissionDenied`, `QuotaExceeded`, `RootUnavailable` | same name | Intervention required |

A `400` repeated on every attempt does not fix itself, as #105 and #111
showed, so `RequestRejected` waits for intervention. A malformed or unexpected
*response* (`Protocol`) can come from a transient service fault, so it keeps
bounded backoff. An expired upload session and transport failures keep their
retry behaviour. The manual CLI reports all of them as "incomplete" with exit
code 1, as before.

- One retry policy applies, with no SDK retries: up to 5 attempts per request,
  with exponential backoff and jitter.
- `Retry-After` is honoured in both delta-seconds and HTTP-date form. The
  same rule applies to Graph metadata requests, upload fragments and
  upload-session status queries. A requested wait within the budget
  (`MaxRetryDelay`, 60 seconds) is waited in full. A longer one fails
  immediately as `Throttled`, without waiting, without shortening the
  server's delay, and without resending. C08 retries the pending batch on a
  later run.
- When the last attempt of a retryable response fails (`429`, `500`, `502`,
  `503`, `504`), its `Retry-After` stays on the failure. Automatic
  synchronization does not try again sooner.
- A missing object is `null` from `OpenReadAsync` and only that. `401`, `403`,
  throttling and transport failures are errors.
- Cancellation stops at the next await, cancels the open upload session if
  nothing was committed, and leaves C08's pending batch for the next run.
- Local recording and analytics never depend on OneDrive. While it is
  unreachable, `sync` reports "incomplete" and the changes stay pending.
- `StorageUnavailableException` also carries a provider-independent
  `StorageFailureKind` and the required delay, which C08 reports as
  `SyncSummary.Failure`. Automatic synchronization uses them to choose between
  backoff and pausing; it never parses messages.

## Token storage

MSAL's cache is persisted only through `Microsoft.Identity.Client.Extensions.Msal`.
The store is verified with `VerifyPersistence` before use:

| Platform | Store | Unattended use |
| --- | --- | --- |
| Windows | DPAPI (current user) encrypted file | Yes, for the same user |
| macOS | Login Keychain | Yes, while the login keychain is unlocked |
| Linux | Secret Service keyring through libsecret (GNOME Keyring, KWallet) | Only in a session with an unlocked keyring. Headless servers, SSH sessions, containers and WSL often have none. |

If the platform store is unavailable, sign-in fails with
`SecureStorageUnavailable` and **nothing is stored**. There is no plaintext
fallback and no non-persistent mode. On such systems, OneDrive synchronization
is not available.

## Security and privacy

- Transport uses HTTPS with Microsoft's delegated authorization. The private
  app folder and Microsoft account access control are the initial trust
  boundary.
- Remote content is untrusted. Keys, descriptors and payloads go through the
  existing C08 bounds, C15 verification and C02 reconciliation.
- **C15 digests detect corruption but do not authenticate publishers.** Anyone
  with write access to the app folder (the account owner, any app holding a
  token for it, or Microsoft) can add or replace objects. Imported batches
  are then subject only to C02 conflict rules.
- **There is no application-level end-to-end encryption.** Synchronized
  history, including character identities, is readable by anyone who can read
  the folder.
- A user can delete or replace files through OneDrive. Missing batches appear
  as gaps or incomplete batches; corrupted ones are rejected without
  advancing checkpoints; a deleted collection requires explicit
  reinitialization.
- Never logged: tokens, `Authorization` headers, query strings,
  preauthenticated upload or download URLs, response bodies and history
  payloads. Error messages include the status code, bounded Graph error codes
  and the Microsoft `request-id`. The opt-in
  [diagnostics](#live-acceptance-diagnostics) additionally show Graph paths
  (which contain item IDs), a bounded error message with URLs and token-like
  values redacted, `client-request-id`, and the upload-session request body,
  which holds only the protocol file name and the conflict behaviour. The device code is shown only in the interactive login prompt.
- Every Graph request carries a random `client-request-id` (one per logical
  request, reused for its retries) and asks Graph to echo it, so a failure
  can be correlated by Microsoft support. Preauthenticated upload and
  download URLs receive neither it nor the bearer token.
- Signed or encrypted payloads would require a new protocol version and an
  explicit future decision.

## Live acceptance

These steps prove that Microsoft Graph honours the permission, addressing,
conflict and upload-session semantics for personal accounts. The owner
performs them with a real account. **Live acceptance is only partially
verified. Do not mark it as passed without recorded evidence.** See the
[live results](#live-results) and #104.

Use:

- an explicitly authorized personal test account;
- the PR build, deployed to an **isolated installation** (a separate OS user,
  or a separate `XDG_DATA_HOME`/`HOME` with its own data directory and
  `--database`);
- neither the owner's real installation, history nor WoW SavedVariables.

Neither machine needs the OneDrive desktop client. Record the date, platform,
build commit and each result. For every failure, record:

- the Graph operation (from the [operations table](#microsoft-graph-operations));
- the HTTP status;
- the sanitized Graph error and inner error codes printed by Companion.

Never record tokens, device codes or preauthenticated URLs.

### Stage A — Restricted permission

1. **Registration:** use the built-in official registration (no
   `--client-id`). It also lists `Files.ReadWrite`, but dynamic consent means
   an AppFolder sign-in requests and is granted only
   `Files.ReadWrite.AppFolder`; confirm that on the consent screen.
2. **Deploy** the PR build to the isolated installation.
3. **Authenticate** in AppFolder mode: `sync onedrive login`,
   completing the device code with the test account. Expected: output says
   "Requesting delegated permission: Files.ReadWrite.AppFolder"; the consent
   screen lists only access to the application's own folder; login succeeds.
   Repeat with `--browser` on a desktop.
4. **App-folder access:** run `sync onedrive status`. Expected: "Authorization
   mode: AppFolder", "Connection check succeeded"; `Apps/<name>` exists in
   OneDrive on the web.
5. **Create, list and retrieve:** record crafts (or `import` a fixture) and run
   `sync onedrive run`. Expected: `sync/artisan-logbook-sync.json`,
   `streams/<guid>/000000000001.alhistory` and `.json` appear. Download the
   payload through the web UI and check its size against the descriptor. Run
   `sync onedrive run` again: 0 published, 0 imported.
6. **Immutable publication and upload sessions:** run the opt-in provider
   tests against the signed-in isolated installation from `src/companion`:

   ```sh
   ARTISANLOGBOOK_ONEDRIVE_LIVE_DIR=<data directory>/onedrive \
     dotnet test tests/Synchronization -p:CompanionWebDevelopment=false \
     --filter "TestCategory=LiveOneDrive"
   ```

   They write into a new `live-acceptance-<timestamp>` folder beside `sync`
   (delete it afterwards). They check that a second publisher gets
   AlreadyExists without replacing content, that six simultaneous publishers
   create exactly one object with no renamed copies, a 25 MiB multi-fragment
   round trip, and a 205-entry paged listing. Without the variable they are
   skipped. They use the connection's persisted mode.

**Testing only sign-in or app-folder discovery is not enough.** Stage A
passes only if upload-session creation (`createUploadSession`), fragment
upload and the non-overwriting checks in steps 5 and 6 succeed. A `403` at
any step, especially `accessDenied`/`serviceReadOnly`, matches the
[known problem](#known-app-folder-problem-on-personal-accounts). Record it as
described above and stop. Do not continue with Stage B without the owner's
authorization.

### Stage B — Explicit broader permission

Perform this stage **only if the owner authorizes it**, normally after Stage A
fails with the known problem.

1. **Understand the permission:** `Files.ReadWrite` lets the application read
   and write **every file in the user's OneDrive**. Companion still confines
   itself to the verified app folder, but the consent and the issued tokens
   are broader.
2. **Configure:** nothing to change; the official registration already lists
   the delegated `Files.ReadWrite` permission. (A custom registration needs it
   added.)
3. **Authenticate** in FullDrive mode on the same isolated installation:
   `sync onedrive login --full-drive`. Expected: the warning
   is printed before the device code; "Changing the authorization mode from
   AppFolder to FullDrive" if Stage A left a connection; the consent screen
   asks for access to all files; `status` shows
   `Authorization mode: FullDrive (Files.ReadWrite)`.
4. **Repeat the failed operation** from Stage A, then the rest of Stage A
   steps 4–6.
5. **Containment:** in OneDrive on the web, confirm that nothing was created
   or modified outside `Apps/<name>`. The app folder is the same one (same
   item ID as `status` showed in Stage A, if Stage A got that far).
6. **Continuity:** if Stage A had established a connection, `status` reports
   the same `Location:` as before, and the next `sync onedrive run` neither
   republishes earlier batches nor reinitializes the namespace.

### Two-device and recovery checks

Run these in whichever mode passed. Each machine uses an isolated
installation.

1. **Multi-chunk upload:** publish a batch larger than 10 MiB, for example
   with `--target-batch-mib 64` and a large history. Expected: success, and
   the remote size equals the descriptor's.
2. **Silent restart:** close the terminal or reboot, then run
   `sync onedrive status` and `sync onedrive run`. Expected: no prompt.
3. **Two installations:** on machine B, log in (`sync onedrive login`, same
   official application) with the same account and mode, then run `sync onedrive run`. Expected: B imports A's
   crafts.
4. **Concurrent creation:** run `sync onedrive run` concurrently on two fresh
   installations against an empty app folder. Expected: one marker survives,
   both summaries report the same namespace, and no object is replaced.
   Through the web UI, copy a scratch file into a stream folder under an
   existing batch name (OneDrive renames it), and confirm the original is
   unchanged.
5. **Incremental convergence:** record new crafts on A and B, then run
   `sync onedrive run` on A, B, A and B. Expected: each run transfers only the
   new batches, and `status` craft counts match.
6. **No-op repeat:** run `sync onedrive run` twice more on each machine.
   Expected: 0 published, 0 imported, and unchanged history revisions and
   remote object counts.
7. **Disconnect and reconnect:** disable networking and run `sync onedrive run`
   (expected: "incomplete", local recording continues). Re-enable it and run
   again (expected: pending changes publish).
8. **Root replacement:** on a scratch installation, delete `Apps/<name>` in
   the web UI, then run `sync onedrive run`. Expected: `RootUnavailable`, no
   new folder is created, and no checkpoint advances. Signing out and in again
   binds the new folder deliberately.
9. **Sign out and revoke:** run `sync onedrive logout` (the next `status`
   says not connected; the remote `sync` folder remains). Then remove the
   application at <https://account.live.com/consent/Manage>, sign in again
   and confirm that consent is requested anew.

### Background synchronization (C10)

Steps 1–9 use your **existing** connected installation. They only read and
append history through the normal workflow, and they never touch the
credential, connection or remote-root failure paths. Before starting, copy the
data directory as a backup. Destructive checks (credential loss, logout, a
missing or replaced remote root, `--full-drive`) belong on an **isolated**
installation with its own `ARTISAN_LOGBOOK_DATA_DIRECTORY` and a separate test
account or collection (steps 10–12). Run `serve` with `--verbose` when
diagnosing.

1. **Upgrade without configuration:** install the new build over an
   installation that was connected with `sync onedrive login` before this
   change and has no saved synchronization choice. Run `sync status`.
   Expected: "Automatic synchronization: on (OneDrive, every 300 seconds, ...;
   OneDrive is connected and no preference was saved)". No `enable` was needed.
2. **Automatic first cycle:** start `serve`. Expected: the startup log says
   "Automatic synchronization: on (OneDrive, every 300 seconds)". A cycle
   runs about 10 seconds later, and "Synchronized: ..." is logged if anything
   was exchanged.
3. **Import trigger:** record new crafts in game, or let SavedVariables be
   written by `/reload`, while serving. Expected: after the import, a
   "Synchronized: published ..." line about 10–30 seconds later.
4. **No-op cycles:** leave `serve` running for two or more intervals without
   new crafts. Expected: no warnings and no further "Synchronized" lines
   (with `--verbose`: "nothing to exchange").
5. **Availability:** browse the web UI and run analytical queries while a
   cycle runs, and trigger an import during a cycle. Expected: responsive
   results; the import completes.
6. **Graceful shutdown:** press Ctrl+C, preferably during a cycle. Expected:
   prompt shutdown. Then run `sync status`. Expected: checkpoints at least as
   advanced as before; any prepared batch is still listed.
7. **Resume:** start `serve` again. Expected: its first cycle continues from
   the stored checkpoints (a pending batch is published once, under the same
   file name), with no reinitialization and nothing duplicated.
8. **Explicit disable:** stop `serve`, run `sync disable`, run `sync status`
   (expected: "off (saved preference ...)"), then start `serve`. Expected:
   "Automatic synchronization: off"; no Graph requests over several
   intervals. Optionally run `login` again. Expected: "remains off because it
   was explicitly disabled".
9. **Re-enable:** stop `serve`, run `sync onedrive enable`, and start `serve`.
   Expected: no sign-in prompt, and the first cycle continues from the
   existing checkpoints (no full republication).

On the isolated installation only:

10. **Fresh setup:** `sync onedrive login`, then `serve`. Expected: it
    synchronizes with no other command. `serve --sync false` makes no Graph
    requests and does not change `sync status`.
11. **Credential lifecycle while serving:** run `sync onedrive logout` while
    `serve` runs. Expected: either rejected because a cycle is running
    ("nothing was changed"; retry), or accepted. If accepted, `serve` reports
    `configuration-required` on its next cycle. Run `sync onedrive login`.
    Expected: synchronization resumes within about 30 seconds, with no
    restart and no browser opened by `serve`. Remote batches and
    `sync status` checkpoints are unchanged by the logout.
12. **Offline and recovery:** disable networking while serving. Expected:
    one "Synchronization unavailable (network); retrying in 30 seconds"
    warning, and imports continue. Re-enable networking. Expected:
    "Automatic synchronization resumed."

13. **Companion API (C11):** with `serve` running and OneDrive disconnected,
    `POST /api/v1/synchronization/onedrive/sign-in` (see
    [synchronization.http](../../src/companion/src/Runtime/synchronization.http)).
    Expected: the system browser opens on the same computer and asks only for
    the app-folder permission; `GET /api/v1/synchronization/onedrive` reports
    `Running`, then `Succeeded` and `Connected`. `GET /api/v1/synchronization`
    reports `enabled: true` with source `OneDriveConnection` and a cycle runs
    without restarting. Start another sign-in and close the browser, or cancel
    it with `DELETE .../sign-in`. Expected: `Cancelled` or `sign-in-declined`,
    and the connection is unchanged. `POST /api/v1/synchronization/run`
    returns 202 and a cycle starts within about 30 seconds of the previous
    one. `PUT` with `enabled: false` stops it without a restart, and
    `DELETE /api/v1/synchronization/onedrive` disconnects while keeping
    `sync status` checkpoints and remote batches.

The real two-device acceptance is tracked in #104.

### Live results

The owner ran Stage A with the official registration, a personal Microsoft
account and `sync onedrive login --browser` at build `4e37b8f`.

**Verified:**

- Browser sign-in requested only `Files.ReadWrite.AppFolder` and succeeded
  ("Signed in successfully (AppFolder mode)"). Restricted consent and app
  folder discovery through `special/approot` work with the official
  registration.
- The first synchronization (then `sync --onedrive`, now `sync onedrive run`) failed with: "Microsoft Graph could not create an
  upload session (HTTP 400, invalidRequest)". Nothing was published or
  imported; 7008 changes remained pending at published revision 0.
- The failure happens during namespace initialization, before any history
  batch is prepared. C08 resolves the namespace first: it reads the marker
  (absent), then publishes `artisan-logbook-sync.json` through
  `PublishIfAbsentAsync`. The provider confirms the app folder, creates and
  pins the `sync` collection by ID, and then calls
  `POST /drives/{drive-id}/items/{sync-id}:/artisan-logbook-sync.json:/createUploadSession`
  with `{"item":{"@microsoft.graph.conflictBehavior":"fail","name":"artisan-logbook-sync.json","fileSize":N}}`.
  That first upload-session request returned `400`. The storage failure leaves
  the namespace unbound, so no checkpoint changed and no batch was prepared.
- Folder creation by parent ID (`POST …/items/{app-folder-id}/children`)
  succeeded in the same run. Plain item-ID addressing, with `!` in personal
  IDs sent percent-encoded as `%21`, therefore works under AppFolder.

**Confirmed cause (`sync onedrive diagnose`, official registration,
AppFolder authorization, personal account):**

| Step | Result |
| --- | --- |
| App-folder discovery (`special/approot`) | `200` |
| Drive identity verification | `200` |
| Diagnostics folder creation by pinned parent ID | Succeeded |
| Production request with `conflictBehavior`, `name` and `fileSize` | `400 invalidRequest` |
| Same endpoint and body without `fileSize` | `200` |
| Only `conflictBehavior: fail` | `200` |
| Empty JSON body | `200` |
| No request body | `200` |
| Alternative addressing (`/me/drive/items/{id}`, `approot` path) with the original body containing `fileSize` | `400` |
| Diagnostics folder cleanup | `204` |

The controlled comparison shows that the `fileSize` property alone causes the
rejection. Restricted `Files.ReadWrite.AppFolder` authorization and the
production ID-based endpoint support upload-session creation; addressing,
ID escaping and permission scope are ruled out. The production request now
omits `fileSize`:

```json
{ "item": { "@microsoft.graph.conflictBehavior": "fail", "name": "<file name>" } }
```

Addressing, AppFolder authorization, `conflictBehavior=fail`, `Content-Range`
construction and length validation, session recovery and immutable
publication are unchanged. Quota exhaustion is now detected during the upload
(see [uploads and service limits](#uploads-and-service-limits)).

**Verified later** (owner-reported, AppFolder mode with the official
registration; the full record is in #104):

- The corrected `diagnose`: the production upload session returns `200`, the
  `legacy-file-size` probe reproduces the expected `400`, and `end-to-end`
  passes (`Created`, then `AlreadyExists`, with byte-identical readback).
  `nested-end-to-end` passes after #112.
- A complete first `sync onedrive run` (15 batches, 7008 changes), a no-op
  repeat, and incremental publication after a restart that resumed the
  prepared batch.
- Silent sign-in after a restart.
- Hosted synchronization (#114) on the existing connection:
  - activation without `login` or `enable`;
  - publication triggered by an import;
  - periodic no-op cycles;
  - idle graceful shutdown and restart continuity;
  - `sync disable` and re-enable without reauthentication.

**Original hypotheses (resolved):**

1. *Confirmed.* OneDrive Personal rejects the documented optional `fileSize` (or `name`)
   item property. The API reference documents both for personal accounts.
2. *Ruled out.* The parent-ID-plus-relative-path form differs from the `special/approot`
   path form, or from `/me/drive/items/{id}`, for this operation and
   authorization. Upload-session creation under `approot` is the form
   [the app folder guide](https://learn.microsoft.com/graph/onedrive-sharepoint-appfolder)
   shows.
3. *Ruled out.* The ID-plus-path form mishandles the percent-encoded `!` (`%21`) in the
   parent ID, or the `parentReference.driveId` form (casing or a dropped
   leading zero, as reported in
   [abraunegg/onedrive#3072](https://github.com/abraunegg/onedrive/issues/3072)).
4. *Ruled out.* `createUploadSession` is not supported under `Files.ReadWrite.AppFolder` on
   personal accounts. The permission table lists only `Files.ReadWrite`. The
   status is `400`, not the `403` of the earlier AppFolder reports, so this is
   not assumed.

Two unanswered Microsoft Q&A threads report the same `400 invalidRequest`
from `createUploadSession` on personal accounts with the same ID-relative
form:
[one with `Files.ReadWrite`](https://learn.microsoft.com/answers/questions/6067311),
both with and without `fileSize`, and
[one with `Files.ReadWrite.AppFolder`](https://learn.microsoft.com/answers/questions/6085118).
Neither identifies a cause; the live comparison above does, at least for
this account.

**Stage A is partially verified, not fully accepted.** Still outstanding
(#104):

- an independent second installation converging, including enrichment from
  both devices;
- concurrent publishers, 25 MiB multi-fragment upload and readback, and
  paginated listing at scale;
- network interruption during an active upload, and concurrent namespace
  initialization;
- root replacement, logout and consent revocation, on disposable test state;
- device-code sign-in;
- for hosted synchronization: shutdown during an active real upload, and
  dashboard responsiveness during a cycle.

### Live acceptance diagnostics

`sync onedrive diagnose` compares upload-session requests against the live
service without touching synchronization:

- It uses the stored connection and mode with silent sign-in. It never signs
  in interactively and never changes the mode.
- It reads `/me/drive` (read-only) to compare the drive ID form with the app
  folder's `parentReference.driveId`. A refusal under AppFolder is reported
  as skipped.
- It creates a new, uniquely named `diagnostics-<timestamp>-<random>` folder
  in the app folder (by parent ID, `conflictBehavior=fail`). It refuses to run
  in any other collection or in a folder that already exists.
- It sends one `createUploadSession` per variant for `probe.txt` in that
  folder, and cancels each created session immediately, so nothing is written.
  Only `production` matches what synchronization sends; `legacy-file-size` is
  the historical request kept as a labelled compatibility probe, and its
  `400` is printed as `[EXPECTED FAILURE]` without affecting the exit code:

  | Variant | Request |
  | --- | --- |
  | `production` | Exactly the production URL form and body (`conflictBehavior`, `name`) |
  | `legacy-file-size` | Historical compatibility probe: production plus `fileSize` (not used by synchronization) |
  | `conflict-only` | Only `conflictBehavior=fail` in `item` |
  | `empty-body` | `{}` (the documented default conflict behaviour is `fail`) |
  | `no-body` | No request body |
  | `unescaped-ids` | Drive and parent IDs not percent-encoded (skipped when identical) |
  | `me-drive-items` | `/me/drive/items/{parent-id}:/probe.txt:/createUploadSession` (comparison only) |
  | `approot-path` | `/me/drive/special/approot:/{folder}/probe.txt:/createUploadSession` (comparison only) |

  The comparison variants use the production body.

- `end-to-end` runs the production `PublishIfAbsentAsync` path for
  `probe.json`: it expects `Created`, then publishes different bytes under the
  same name and expects `AlreadyExists`, then reads the object back and
  requires the first publication's bytes exactly. This verifies fragment
  upload, create-if-absent without replacement and byte-identical readback.
- `nested-end-to-end` publishes under `streams/diagnostic-stream`, then uses a
  fresh provider to publish another object into the existing nested folders and
  verifies that a conflicting publication cannot replace it.
- It deletes the diagnostics folder by its ID (to the OneDrive recycle bin)
  unless `--keep` is given.

Every step prints its outcome and the sanitized exchange: status, error codes,
message, `request-id` and `client-request-id`. The comparison variants only
locate a cause. A failure of `production` or `end-to-end` is a real failure
of the synchronization path, as is a failure of `nested-end-to-end`; an expected failure of `legacy-file-size` is
not. The production addressing (ID-pinned collection, no mutable
alias) and create-if-absent semantics are changed only after a variant is
confirmed live, and never to an overwrite-capable `PUT`. Exit code 0 means
the production request and both end-to-end publication paths worked.

Procedure for the owner, on the isolated installation that reproduced the
failure:

```sh
artisanlogbook sync onedrive status
artisanlogbook sync onedrive diagnose
artisanlogbook sync onedrive run --diagnostics
```

Share the full output; it contains no secrets. If every production-body
variant fails under
AppFolder, a controlled comparison with FullDrive is the owner's explicit
decision, with the same requests:

```sh
artisanlogbook sync onedrive login --browser --full-drive
artisanlogbook sync onedrive diagnose
artisanlogbook sync onedrive login --browser
```

The last command returns to AppFolder. Revoke the broader consent at
<https://account.live.com/consent/Manage> afterwards.

**Result:** the first run isolated `fileSize` as the cause. The corrected
build passes `production`, `end-to-end` and `nested-end-to-end` live (see
[live results](#live-results)).

## Remaining work

- **C10 automatic synchronization:** delivered (#113, #114). The owner's
  hosted acceptance on the existing connection passed (see
  [live results](#live-results)).
- **C11 synchronization API:** implemented; live browser sign-in through the
  API, step 13 above, is pending.
- **C12:** synchronization status, settings and sign-in web UI.
- The [Windows tray](desktop.md) shows synchronization status and opens browser
  Settings for OneDrive. macOS desktop integration (**C13**) and restoration
  (**C09**) remain future work.
- Finish the outstanding [live acceptance](#live-acceptance) checks listed
  under [live results](#live-results), tracked in #104, including the
  two-device convergence.
