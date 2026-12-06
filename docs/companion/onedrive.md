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
> [permission blocker](#permission-blocker) and the
> [live acceptance checklist](#live-acceptance-checklist).

## Permissions

The provider requests exactly one delegated Microsoft Graph permission:
**`Files.ReadWrite.AppFolder`**. MSAL also adds the standard OpenID Connect
scopes it needs to identify the account and renew tokens (`openid`, `profile`
and `offline_access`). The provider never requests `Files.ReadWrite`,
`Files.ReadWrite.All` or any other broader permission, and has no option to do
so.

With `Files.ReadWrite.AppFolder` the application can access only its own app
folder, which OneDrive shows as `Apps/<application name>`. It cannot see the
rest of the user's drive.

### Permission blocker

Microsoft's documentation is not consistent about whether this permission is
enough:

- The [app folder guide](https://learn.microsoft.com/graph/onedrive-sharepoint-appfolder)
  states that `Files.ReadWrite.AppFolder` lets an application read and write
  items in its app folder, including through `special/approot`.
- The permission tables of
  [create upload session](https://learn.microsoft.com/graph/api/driveitem-createuploadsession)
  and other driveItem operations list only `Files.ReadWrite` and broader as the
  least-privileged delegated permissions for personal accounts.
- Open reports describe failures on personal accounts in practice:
  - [OneDrive/onedrive-api-docs#1667](https://github.com/OneDrive/onedrive-api-docs/issues/1667)
    (open since 2023): 403 on `createUploadSession` under `approot`.
  - [OneDrive/onedrive-api-docs#1929](https://github.com/OneDrive/onedrive-api-docs/issues/1929)
    (open, August 2026): newly consented app and user pairs get
    `403 accessDenied` with inner error `serviceReadOnly`, sometimes preceded
    by `serviceNotAvailable` "User is pending provisioning", on every drive
    endpoint. Pairs consented months earlier keep working.
  - [OneDrive/onedrive-api-docs#1930](https://github.com/OneDrive/onedrive-api-docs/issues/1930)
    (open, August 2026): the same 403s with `Files.ReadWrite.AppFolder`. They
    disappear when only the scope is changed to the full-drive
    `Files.ReadWrite`.

**This is an unresolved owner decision.** Until a live test with a newly
consented registration succeeds, it is unknown whether the app-folder
permission currently works for new users at all. The implementation stays
app-folder-only and fails explicitly:

- `sync onedrive login` reports `PermissionDenied`, including the Graph error
  codes.
- It removes the new credential.
- It writes no connection.

It never falls back to broader access. If the live checklist shows the
permission is refused, the alternatives are:

1. Wait for Microsoft to fix app-folder provisioning, and keep retesting.
2. Deliberately adopt the full-drive `Files.ReadWrite` permission while still
   writing only beneath `special/approot`. This changes the consent screen
   and the privacy posture, so it needs explicit owner approval and a
   documentation update.

## Application registration

The repository does not ship a client ID. The owner, or anyone running their
own build, creates one public-client registration and uses it on every
installation. A client ID is public configuration, not a secret, and no
client secret or certificate is ever used.

In the [Microsoft Entra admin center](https://entra.microsoft.com), using a
directory you control (a Microsoft Entra tenant is required to own app
registrations):

1. **App registrations → New registration**
   - *Name*: for example `Artisan Logbook Companion`. OneDrive names the app
     folder after this display name when it is first created.
   - *Supported account types*: **Personal Microsoft accounts only**. The
     provider uses the `consumers` authority. Work and school accounts are not
     supported.
   - *Redirect URI*: leave it empty here and add it in the next step.
2. **Authentication**
   - Add a platform: **Mobile and desktop applications**, custom redirect URI
     **`http://localhost`**. This is needed only for `--browser` sign-in.
     MSAL listens on a random loopback port, which Entra accepts for
     `http://localhost`.
   - *Advanced settings → Allow public client flows*: **Yes**. Device-code
     sign-in requires this.
3. **API permissions**
   - Add **Microsoft Graph → Delegated permissions → `Files.ReadWrite.AppFolder`**.
   - The default `User.Read` permission is not used and can be removed.
   - Personal accounts consent for themselves at first sign-in. No admin
     consent is needed. The consent screen may label the application as
     unverified unless publisher verification is configured.
4. Copy the **Application (client) ID** (a GUID) from **Overview**. Pass it to
   every installation with `sync onedrive login --client-id <ID>`.

Do not add client secrets, certificates or web redirect URIs. Do not use
another product's registration.

## Using it

```sh
artisanlogbook sync onedrive login --client-id <ID>            # device code (terminal/headless)
artisanlogbook sync onedrive login --client-id <ID> --browser  # system browser, authorization code + PKCE
artisanlogbook sync onedrive status                            # connection, silent sign-in and app-folder check
artisanlogbook sync --onedrive                                 # one manual synchronization cycle
artisanlogbook sync --onedrive --database other.duckdb
artisanlogbook sync status                                     # local checkpoints only, no network
artisanlogbook sync onedrive logout                            # remove credentials; keep remote history
```

- Sign-in is always explicit. `login` does not synchronize, and nothing
  enables synchronization automatically.
- `sync --onedrive` and `onedrive status` only ever acquire tokens silently.
  If interaction is required (expired session, revoked consent, password
  change), they fail and ask you to run `login` again. They never open a
  browser or show a device code.
- `--onedrive` and `--directory` are mutually exclusive. `sync --directory`
  works exactly as before.
- Changing accounts is deliberate. Signing in with a different account or
  application while connected is rejected, and the new credential is
  discarded. Run `logout` first.
- `logout` removes all cached accounts for the application and the local
  connection file. It does not delete remote batches or local checkpoints.
- As for directory synchronization, stop `serve` before running `sync`.

Exit codes and the synchronization summary are the same as for
[`sync --directory`](cli.md#synchronization).

## Local files and identity binding

The provider's local, non-history files live in `<data directory>/onedrive/`,
which is created with user-only permissions:

| File | Content |
| --- | --- |
| `connection.json` | Non-secret binding: client ID, account ID, display username, drive ID, app-folder ID, collection. |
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
- If the app folder resolved at run time has a different drive or item ID
  from the connected one (for example, the folder was deleted and recreated),
  synchronization fails with `RootUnavailable` rather than following it.
  Signing out and in again binds the new folder deliberately.

## Remote layout

Everything lives below one collection folder in the app folder, preserving the
C08 layout exactly:

```text
Apps/<application name>/            (Graph: /me/drive/special/approot)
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

If the `sync` folder is deleted remotely, listing it returns "not found",
which C08 treats as a missing namespace marker. A previously bound
installation then refuses to publish until `sync --onedrive --reinitialize`,
exactly as for an unmounted directory. Authentication errors, an inaccessible
app folder and transient failures are errors, never an empty listing.

## Microsoft Graph operations

The provider is a focused, typed `HttpClient` client rather than the Graph
SDK. It needs exact control over:

- `conflictBehavior`;
- upload-session fragments and resumption;
- unauthenticated preauthenticated URLs;
- streaming;
- a single retry policy, with no nested SDK retries.

The client never follows redirects automatically.

| Purpose | Request |
| --- | --- |
| Resolve app folder (created on first use) | `GET /me/drive/special/approot?$select=id,name,parentReference,specialFolder,folder` |
| Create the collection | `POST /me/drive/special/approot/children` with `conflictBehavior: fail` |
| Create a child folder | `POST /me/drive/special/approot:/sync/<path>:/children` with `conflictBehavior: fail` |
| List | `GET …:/sync/<path>:/children?$select=id,name,size,file,folder&$top=200`, following every `@odata.nextLink` |
| Read | `GET …:/sync/<key>:/content` → `302` to a preauthenticated download URL, fetched **without** the bearer token |
| Publish | `POST …:/sync/<key>:/createUploadSession` with `item: { @microsoft.graph.conflictBehavior: fail, name, fileSize }`, then `PUT` fragments to the preauthenticated `uploadUrl` **without** the bearer token |
| Inspect or cancel a session | `GET` or `DELETE` on the `uploadUrl` |
| Check an object | `GET …:/sync/<key>?$select=id,name,size,file,folder` |

Every Graph address is built from validated `StorageKey` segments under
`special/approot:/sync/`. Nothing outside the collection is ever addressed.
`@odata.nextLink`, download `Location` and `uploadUrl` values must be absolute
HTTPS URLs. Next links must stay on the configured Graph host. The bearer
token is attached only to requests to that host.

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
  first missing byte.
- An expired or invalid session (`404` or `410` on the upload URL) restarts
  from the exact C08-prepared bytes, up to two times per object. No
  publication checkpoint is kept outside C08's existing outbox.
- `fileSize` lets OneDrive Personal check the quota before any bytes are sent.
  `507 Insufficient Storage` and `quotaLimitReached` are reported as
  `QuotaExceeded`.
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
| `PermissionDenied` | `403` | No |
| `RootUnavailable` | App folder missing, or different from the connected one | No |
| `QuotaExceeded` | `507`, `quotaLimitReached` | No |
| `Throttled` | `429`, `503` | Yes |
| `Server` | Other `5xx` | Yes |
| `Network` | Transport failures, timeouts | Yes |
| `UploadSessionInvalid` | Sessions repeatedly lost | No (C08 retries the pending batch on the next run) |
| `SecureStorageUnavailable` | No verified platform credential store | No |
| `Protocol` | Unexpected or unsafe responses | No |

- One retry policy applies, with no SDK retries: up to 5 attempts per request,
  with exponential backoff and jitter.
- `Retry-After` is honoured in both delta-seconds and HTTP-date form. A
  requested wait longer than 60 seconds fails immediately as `Throttled`
  rather than blocking the run.
- A missing object is `null` from `OpenReadAsync` and only that. `401`, `403`,
  throttling and transport failures are errors.
- Cancellation stops at the next await, cancels the open upload session if
  nothing was committed, and leaves C08's pending batch for the next run.
- Local recording and analytics never depend on OneDrive. While it is
  unreachable, `sync` reports "incomplete" and the changes stay pending.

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
- Never logged: tokens, `Authorization` headers, preauthenticated upload or
  download URLs, request and response bodies, and evidence payloads. Error
  messages include only status codes and bounded Graph error codes. The device
  code is shown only in the interactive login prompt.
- Signed or encrypted payloads would require a new protocol version and an
  explicit future decision.

## Live acceptance checklist

These steps prove that Microsoft Graph honours the permission, conflict and
upload-session semantics for personal accounts.

Use:

- an explicitly authorized test account;
- isolated data directories, for example `--database` plus a separate user or
  `XDG_DATA_HOME`;
- neither the owner's real history nor WoW SavedVariables.

Neither machine needs the OneDrive desktop client. Record the date, the
platform and each result.

1. **Register** the application as described above and note the client ID.
2. **Authenticate:** on machine A, run
   `sync onedrive login --client-id <ID>` and complete the device code with
   the personal test account. Repeat with `--browser` on a desktop. Expected:
   the consent screen lists only app-folder access; login succeeds.
3. **App folder only:** run `sync onedrive status`. Expected: "Connection
   check succeeded"; `Apps/<name>` exists in OneDrive on the web; no broader
   permission was requested. A `403` with `accessDenied` or `serviceReadOnly`
   reproduces the [permission blocker](#permission-blocker). Stop and
   escalate.
4. **Publish and retrieve:** record crafts on A (or `import` a fixture) and run
   `sync --onedrive`. Expected: `sync/artisan-logbook-sync.json`,
   `streams/<guid>/000000000001.alhistory` and `.json` appear. Download the
   payload through the web UI and check its size against the descriptor.
5. **Non-overwriting and simultaneous creation:** copy a scratch file into a
   stream folder under an existing batch name through the web UI (OneDrive
   renames it), and confirm the original is unchanged. Then run
   `sync --onedrive` concurrently on two fresh installations against an
   empty app folder. Expected: one marker survives, both summaries report the
   same namespace, and no object is replaced.
   For a provider-level check, run the opt-in Graph tests against the
   signed-in isolated installation from `src/companion`:

   ```sh
   ARTISANLOGBOOK_ONEDRIVE_LIVE_DIR=<data directory>/onedrive \
     dotnet test tests/Synchronization -p:CompanionWebDevelopment=false \
     --filter "TestCategory=LiveOneDrive"
   ```

   They write into a new `live-acceptance-<timestamp>` folder beside `sync`
   (delete it afterwards) and check that a second publisher gets
   AlreadyExists without replacing content, that six simultaneous publishers
   create exactly one object with no renamed copies, a 25 MiB multi-fragment
   round trip, and a 205-entry paged listing. Without the variable they are
   skipped.
6. **Multi-chunk upload:** publish a batch larger than 10 MiB, for example
   with `--target-batch-mib 64` and a large history. Expected: success, and
   the remote size equals the descriptor's.
7. **Silent restart:** close the terminal or reboot, then run
   `sync onedrive status` and `sync --onedrive`. Expected: no prompt.
8. **Two installations:** on machine B, log in with the same client ID and
   account, then run `sync --onedrive`. Expected: B imports A's crafts.
9. **Incremental convergence:** record new crafts on A and B, then run
   `sync --onedrive` on A, B, A and B. Expected: each run transfers only the
   new batches, and `status` craft counts match.
10. **No-op repeat:** run `sync --onedrive` twice more on each machine.
    Expected: 0 published, 0 imported, and unchanged history revisions and
    remote object counts.
11. **Disconnect and reconnect:** disable networking and run `sync --onedrive`
    (expected: "incomplete", local recording continues). Re-enable it and run
    again (expected: pending changes publish).
12. **Sign out:** run `sync onedrive logout`. Expected: the cached account is
    removed (the next `status` says not connected), and the remote `sync`
    folder and history remain.

**Result: not yet performed.** No live test has been run by the implementing
agent, which had neither an authorized account nor a registration.

## Remaining work

- **C10 automatic synchronization:**
  - Host `SynchronizationService` with `OneDriveStorage` in the runtime
    behind admission.
  - Use only silent token acquisition, surface `AuthenticationRequired` as an
    actionable state, and back off on `Throttled` and `Network`.
  - Coordinate exclusive DuckDB access with `serve`.
- **C11 and C12:** status and sign-in UI.
- Resolve the [permission blocker](#permission-blocker) with a live test.
