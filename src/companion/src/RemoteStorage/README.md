# RemoteStorage (C05)

Provider-neutral transport for synchronization payloads. `ISyncStorage` exposes
only listing, reading and non-overwriting publication of validated relative
`StorageKey`s. It does not interpret batches, validate history or reconcile.

`LocalDirectoryStorage` is the filesystem provider for local folders, mounted
shares and directories managed by other synchronization software. It requires
an existing, accessible root and does not follow a linked root or linked
entries. It publishes each object as a flushed temporary file in the target
folder followed by an atomic no-replace operation. Temporary and non-protocol
names, including typical external conflict-copy names, are not treated as
published objects. C08 verifies the declared length and SHA-256 before
ingestion, so partial or altered canonical files cannot advance a cursor.

The adapter uses the operating system's atomic no-replace publication
primitive (with an exclusive-link fallback on Unix when no-replace rename is
unavailable). A filesystem that supports neither is rejected rather than
receiving a potentially overwriting publication. The behavior is verified
automatically on the test host, but that is not proof of equivalent semantics
on every SMB/NFS mount, NAS, mapped drive or cloud-backed virtual directory. Do
not treat successful local-directory tests as acceptance of a particular
remote filesystem or external synchronization product; see the
[cross-provider acceptance procedure](../../../../docs/companion/shared-folder.md).

The Microsoft Graph provider for personal OneDrive lives in
[RemoteStorage.OneDrive](../RemoteStorage.OneDrive/README.md).

See [incremental synchronization](../../../../docs/companion/synchronization.md)
for the protocol and security model.
