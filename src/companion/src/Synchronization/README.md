# Synchronization (C08)

`SynchronizationService` runs one manual synchronization cycle:

1. Consume remote batches through `VerifiedHistoryBundle.Stage` and
   `CompanionImportService.ImportStagedHistory`.
2. Publish local C03 changes from `ReadChangesSince` as C15 archives through an
   `ISyncStorage`.

`SyncStateStore` owns the durable device identity, namespace bindings,
publication streams, outbox, consumption cursors and issues in
`synchronization.sqlite3`. This file is separate from C10 application state.
`SyncStateLock` prevents overlapping cycles of one installation.

Invariants:

- A publication checkpoint advances only after its prepared, immutable batch is
  published and verified.
- A consumption cursor advances only after its import commits.
- A stream gap is never skipped.

See [incremental synchronization](../../../../docs/companion/synchronization.md).
