# Shared-folder synchronization

The **Shared folder** choice uses the existing filesystem synchronization
transport. It can point to a local directory, a directory mounted or exposed
by the operating system, or a local folder maintained by separate
synchronization software. It is not a new cloud provider: Companion does not
mount network storage, manage its credentials, or confirm that another
application replicated the published files.

The directly integrated **OneDrive** choice remains separate. Choosing Shared
folder for a OneDrive client folder uses that client's local filesystem; it
does not use the Microsoft Graph provider.

## Configure a folder

On Windows desktop, first make the folder available to the same Windows user
running Companion. Open the tray menu, choose **Choose shared folder...**, and
select the folder. When synchronization is disabled or OneDrive is active,
this saves the path without activating it. Open **Settings → Synchronization**,
choose **Shared folder**, and save. If Shared folder is already active,
replacing it requires explicit confirmation and immediately redirects future
cycles; an in-progress cycle may be superseded. The settings page never
receives or displays the selected path. Selection does not apply other
CLI preferences saved while the host was running; those remain pending until
restart or an explicit settings update.

The settings page offers **Set Disabled explicitly**, so a later OneDrive
connection cannot silently enable synchronization, and **Use connection-derived
default** to restore the default. Save the preference after either action.
The draft previews the connection-derived choice; **Effective now** separately
shows the running scheduler, including any launch override.

Before the first use of an empty directory, confirm that the intended
destination really is mounted and available, stop the desktop Companion or
`serve`, then initialize it deliberately:

```sh
artisanlogbook sync directory run /mnt/nas/artisan-logbook
```

An unmounted share can leave an empty local mountpoint, so automatic cycles
never create the first marker at an unbound folder. They can join an existing
marker once it appears. Companion cannot verify that a mount is the intended
filesystem, so ensure it is available even when a marker already exists. For
headless installations, configure automatic synchronization with the CLI:

```sh
artisanlogbook sync directory enable /mnt/nas/artisan-logbook
artisanlogbook serve
```

`sync directory enable` saves a trusted path without contacting or creating it,
so a disconnected mount can be configured ahead of time. `serve` retries
temporary storage failures with bounded backoff and continues local history
operations. A manual `sync directory run <PATH>` requires an available folder
and a stopped `serve` process. The CLI and tray both reject a destination that
overlaps local synchronization state or the history database.

Only one destination is active at a time. Changing between OneDrive and a
shared folder does not move or delete the local DuckDB history. Each destination
has its own namespace binding and synchronization checkpoints; a new destination
does not inherit another destination's cursor. Returning to a previously used
destination resumes its local checkpoints. Do not put DuckDB, SQLite or
SavedVariables files in the shared folder.

## Network and externally synchronized folders

Companion accesses the selected location through ordinary operating-system file
APIs. Configure mounting, authentication and permissions in the operating
system. Never put storage credentials in CLI arguments, Companion settings or
the shared folder.

| Location | Example path | Setup notes |
| --- | --- | --- |
| SMB share on Windows | `\\nas\artisan-logbook\shared` | Use a share visible to the Companion user's Windows session and grant that user read/write access. |
| Mapped Windows drive | `Z:\ArtisanLogbook\Shared` | Drive mappings are session-specific; ensure the Companion process uses the same user/session. A UNC path can avoid mapping-scope surprises. |
| SMB mount on Linux | `/mnt/nas/artisan-logbook` | Mount with the OS before starting Companion and grant the Companion user access. |
| NFS mount | `/srv/nfs/artisan-logbook` | Configure the mount and ownership with the OS; Companion is not an NFS client. |
| NAS | The NAS's SMB/NFS mount path | Treat the NAS as the filesystem host, not as a separate Companion provider. |
| Dropbox, Icedrive or a OneDrive sync-client folder | The provider client's local folder | Install and configure that product independently on every computer. The directly integrated OneDrive choice is separate. |
| Syncthing folder | The local folder configured in Syncthing | Share the same folder contents between computers and configure each Companion to use its local copy. |

For a network share, ensure the mount is ready before an automatic cycle. A
mapped drive or mount that disappears is not treated as an empty collection.
Companion will not recreate a missing namespace marker for a previously bound
destination.

For an external synchronization application:

1. Create a dedicated, empty folder and configure the external client to
   replicate it between the computers. Verify that the client itself is
   connected and has write access.
2. Confirm the intended destination is available and initialize **one**
   Companion installation first using the manual command above. Wait until the
   namespace marker has replicated before connecting another installation.
   Do not initialize the same empty remote folder concurrently from multiple
   computers; external sync clients need not provide atomic create-if-absent
   behavior.
3. Configure the other Companion installation to use its local copy of that
   folder. Let each Companion run its own synchronization cycles; do not copy
   database or SavedVariables files between them.
4. Check the external client's own status independently. A completed Companion
   cycle confirms publication to its configured folder only, not replication
   to another device or cloud service.

The protocol uses immutable batches. Delayed descriptors or payloads, and
out-of-order arrivals, do not advance a consumer past a missing or incomplete
earlier batch. Payload length and SHA-256 are checked before ingestion.
Conflict-copy names from external clients are ignored; a modified canonical
object fails integrity verification and does not advance a checkpoint. These
guards do not prove that a particular sync application or remote filesystem
preserves the required atomic publication semantics.

## Verification and acceptance

The automated checks below use temporary local directories and injected faults.
They establish the tested protocol and local adapter behavior only; they are
not acceptance evidence for a specific NAS, network filesystem, mapped-drive
configuration or external synchronization product.

| Scenario | Automated evidence | Real-world acceptance |
| --- | --- | --- |
| Two independent installations sharing a local directory | `TwoInstallationsSynchronizeThroughASharedDirectory`; `TwoHostedInstallationsConvergeWhileImportingLocally` ([CLI tests](../../src/companion/tests/Cli/SyncCommandTests.cs), [hosted tests](../../src/companion/tests/Cli/AutomaticSynchronizationTests.cs)) | Local temporary-directory coverage only |
| Concurrent publishers and non-overwriting publication | `ConcurrentPublishersNeverOverwriteEachOther`; `LocalDirectoryConcurrentPublicationCreatesOnlyOneImmutableObject` ([synchronization tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | Local Linux and Windows CI; macOS native execution and remote implementations not tested |
| Interrupted writes/publication and exact retry | `InterruptedUploadNeverBecomesVisible`; `InterruptedPublicationRecoversTheExactPreparedBatch` ([synchronization tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | Remote filesystem behavior untested |
| Delayed, missing, out-of-order or corrupt batches | `MissingRemoteBatchIsDetectedAndNotSkipped`; `DescriptorWithoutPayloadWaitsWithoutAdvancing`; `CorruptedArchiveIsRejectedWithoutTouchingHistoryAndRetriedAfterRepair` ([synchronization tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | External-client replication ordering untested |
| Conflict copies and duplicate observations | `LocalDirectoryListingIgnoresExternalConflictCopies`; `ThreeIndependentDevicesConvergeAndThenReplayIsANoOp` ([synchronization tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | External-client conflict-copy behavior untested |
| Disconnected root, missing marker, local imports and recovery | `UnavailableDirectoryAndMissingNamespaceAreRetriedWithoutReinitializing`; `OfflineDeviceKeepsRecordingAndPublishesWhenStorageReturns` ([automatic synchronization tests](../../src/companion/tests/Cli/AutomaticSynchronizationTests.cs), [protocol tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | Real share disconnect/remount untested |
| Storage operation ignoring cancellation | `OwnedHostRetainsServicesAndLeaseAfterStalledSynchronizationShutdown` uses a gated fake HTTP transport through the shared CLI/desktop ownership runner; it checks local work, timeout, host and synchronization locks, deferred disposal and restart ([automatic synchronization tests](../../src/companion/tests/Cli/AutomaticSynchronizationTests.cs)) | Does not simulate an OS filesystem syscall or prove that a real network call can be interrupted; disconnected-share behavior remains untested |
| Active folder replacement during publication | `ReplacingActiveDirectoryDuringPublicationRequiresConfirmation` gates a local publication after its temporary file is opened, checks rejection and confirmed cancellation ([API tests](../../src/companion/tests/Cli/SynchronizationApiTests.cs)) | Native picker and remote filesystem publication behavior untested |
| Folder selection with externally saved CLI preferences | `SelectingFolderDoesNotApplyPendingCliEnableWhileDisabled`; `SelectingFolderDuringOneDrivePublicationDoesNotRedirectOrCancelIt` verify that selecting a path does not activate pending CLI preferences ([API tests](../../src/companion/tests/Cli/SynchronizationApiTests.cs)) | Native picker interaction untested |
| Destination switching, namespace isolation and repeated no-op cycles | `ProviderDeadlinesFollowTheirDestinationAcrossSwitchesAndDisabling`; `SigningInOrOutNeverChangesAChosenDirectory`; `TheExistingDirectoryProviderStillSynchronizesAlongsideOneDrive`; `ThreeIndependentDevicesConvergeAndThenReplayIsANoOp` ([API tests](../../src/companion/tests/Cli/SynchronizationApiTests.cs), [worker tests](../../src/companion/tests/Cli/AutomaticSynchronizationTests.cs), [provider tests](../../src/companion/tests/Synchronization/OneDrive/OneDriveSynchronizationTests.cs), [protocol tests](../../src/companion/tests/Synchronization/SynchronizationTests.cs)) | Live OneDrive-account switching is not part of this shared-folder acceptance |
| Real SMB share, mapped Windows drive, mounted SMB/NFS, NAS, Dropbox, Icedrive, OneDrive sync client or Syncthing | Not simulated by local tests | **Not run; pending dedicated-environment acceptance** |

### Real-filesystem acceptance checklist

Perform these checks only with dedicated test accounts, fresh Companion data
directories and a disposable shared folder. Never use an owner's live history,
credentials or application settings.

- Prioritize a Windows local shared directory, a real SMB share, and an
  Icedrive-synchronized directory, then record each other target separately.
- Use two independent Companion installations, each with a separate local
  database and data directory. Confirm both can publish and consume each
  other's test observations.
- For SMB, verify both installations can read, create and publish on the real
  share. Repeat with a mapped Windows drive under the exact user/session that
  runs Companion. For NFS or another mount, repeat after OS mount and permission
  setup.
- For each NAS or external sync product, record its product/version and
  configuration. Verify its own client status; do not infer remote replication
  from Companion's success state.
- On Windows, exercise cloud-client placeholder files and directories in both
  online-only and hydrated states. Record virtualization/reparse-point behavior:
  reparse points are not necessarily symbolic links, and a client may use them
  for placeholders. This is a compatibility check, not a confirmed product
  failure; see [Microsoft's placeholder documentation](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/placeholders)
  and [cloud files guidance](https://learn.microsoft.com/en-us/windows/win32/cfapi/build-a-cloud-file-sync-engine).
- Temporarily disconnect or revoke access to the disposable destination.
  Confirm synchronization reports unavailable/permission-denied as appropriate,
  local imports and history queries remain available, and no new namespace is
  created in an empty replacement folder. Restore access and confirm automatic
  recovery with the same destination binding and checkpoints.
- Exercise simultaneous publishers and interruption at temporary-file,
  payload and descriptor boundaries. Confirm no canonical object is overwritten
  and a retry publishes the same prepared batch.
- With external replication paused or selectively delayed, make a descriptor
  visible before its payload and make a later batch visible before an earlier
  one. Confirm ingestion waits and cursors do not advance until the missing,
  complete batches arrive. Repeat with a duplicate/conflict copy and a modified
  canonical payload.
- Switch between OneDrive and Shared folder in the isolated installations.
  Confirm local DuckDB history remains intact and each destination resumes only
  its own namespace/checkpoints. Repeat synchronization without new
  observations and confirm it is a no-op.
- Stop Companion while the test share is unavailable. Confirm the host respects
  its bounded shutdown deadline and other local operations are not waiting on
  the synchronization cycle. Record any operation that blocks in the OS
  filesystem layer; the host deadline does not prove a specific network
  filesystem call can be interrupted.

Record each filesystem/product outcome separately. Until a real check is
completed, mark that target **Not run**; local-directory tests alone do not
establish SMB, NFS, NAS or external-client compatibility.
