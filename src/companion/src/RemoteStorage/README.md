# RemoteStorage (C05)

Provider-neutral transport for synchronization payloads. `ISyncStorage` exposes
only listing, reading and non-overwriting publication of validated relative
`StorageKey`s. It does not interpret batches, validate history or reconcile.

`LocalDirectoryStorage` is the local-directory provider. It requires an existing, trusted
root. It publishes each object as a flushed temporary file in the target folder
followed by a non-replacing rename. It does not list or follow links, and it
reports transport failures as `StorageUnavailableException`. Its atomicity
assumptions apply to local filesystems only.

The Microsoft Graph provider for personal OneDrive lives in
[RemoteStorage.OneDrive](../RemoteStorage.OneDrive/README.md).

See [incremental synchronization](../../../../docs/companion/synchronization.md)
for the protocol and security model.
