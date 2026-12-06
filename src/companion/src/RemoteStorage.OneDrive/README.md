# RemoteStorage.OneDrive (C05)

Microsoft Graph v1.0 implementation of `ISyncStorage` for the personal
OneDrive app folder. It owns authentication and transport only; C08 owns the
protocol, batches, checkpoints and recovery.

- `OneDriveAuthentication`: MSAL public client (`consumers` authority),
  delegated `Files.ReadWrite.AppFolder` by default (`OneDriveAccessMode.AppFolder`)
  or `Files.ReadWrite` only on explicit opt-in (`OneDriveAccessMode.FullDrive`),
  device-code or system-browser (PKCE) sign-in, silent acquisition bound to one explicit account, and sign-out.
  Interaction is never started implicitly.
- `OneDriveTokenCache`: MSAL cache persisted through
  `Microsoft.Identity.Client.Extensions.Msal` (DPAPI, macOS Keychain or Linux
  libsecret). Unavailable secure storage raises
  `SecureStorageUnavailable`; there is no plaintext fallback.
- `OneDriveConnection.DefaultClientId`: public client ID of the official
  Artisan Logbook registration, used unless a custom `--client-id` or an
  existing connection's application applies.
- `OneDriveConnectionStore` / `OneDriveConnection`: nonsecret connection
  (client, account, drive and app-folder IDs and the authorization mode) and
  the provider-qualified location identity used for C08 namespace binding.
  The mode is not part of that identity.
- `OneDriveStorage`: typed `HttpClient` (no Graph SDK) addressing every request
  relative to the pinned drive and app-folder item IDs and, once known, the
  pinned `sync` collection item ID (re-verified by ID before every write), with paged listings,
  streamed downloads without forwarding the bearer token to redirect targets,
  `conflictBehavior=fail` upload sessions with sequential aligned fragments,
  validated upload progress, bounded `Retry-After`-aware retries and
  ambiguous-commit discovery. A missing child is absence only after the pinned
  root and collection are confirmed; a missing or replaced root or collection is `RootUnavailable`. Failures
  surface as `StorageUnavailableException` wrapping a categorized
  `OneDriveException`.

Reusable by a future background worker: construct the authentication once,
call `ForAccount` with the stored account ID and authorization mode and pass the token source to
`OneDriveStorage`. Silent failures report `AuthenticationRequired` instead of
prompting.

See [OneDrive synchronization](../../../../docs/companion/onedrive.md) for
setup, Graph operations, limits, security and the live acceptance procedure.
