# RemoteStorage.OneDrive (C05)

Microsoft Graph v1.0 implementation of `ISyncStorage` for the personal
OneDrive app folder. It owns authentication and transport only; C08 owns the
protocol, batches, checkpoints and recovery.

- `OneDriveAuthentication`: MSAL public client (`consumers` authority,
  delegated `Files.ReadWrite.AppFolder`), device-code or system-browser (PKCE)
  sign-in, silent acquisition bound to one explicit account, and sign-out.
  Interaction is never started implicitly.
- `OneDriveTokenCache`: MSAL cache persisted through
  `Microsoft.Identity.Client.Extensions.Msal` (DPAPI, macOS Keychain or Linux
  libsecret). Unavailable secure storage raises
  `SecureStorageUnavailable`; there is no plaintext fallback.
- `OneDriveConnectionStore` / `OneDriveConnection`: nonsecret connection
  (client, account, drive and app-folder IDs) and the provider-qualified
  location identity used for C08 namespace binding.
- `OneDriveStorage`: typed `HttpClient` (no Graph SDK) with paged listings,
  streamed downloads without forwarding the bearer token to redirect targets,
  `conflictBehavior=fail` upload sessions with sequential aligned fragments,
  bounded `Retry-After`-aware retries and ambiguous-commit discovery. Failures
  surface as `StorageUnavailableException` wrapping a categorized
  `OneDriveException`.

Reusable by a future background worker: construct the authentication once,
call `ForAccount` with the stored account ID and pass the token source to
`OneDriveStorage`. Silent failures report `AuthenticationRequired` instead of
prompting.

See [OneDrive synchronization](../../../../docs/companion/onedrive.md) for
setup, Graph operations, limits, security and the live acceptance procedure.
