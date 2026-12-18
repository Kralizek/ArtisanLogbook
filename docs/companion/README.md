# Companion documentation

The [Artisan Logbook Companion](../../src/companion/README.md) is a .NET CLI that
imports addon SavedVariables into a local DuckDB history database and owns the
long-running local application through `serve` or the Windows tray app.

## Getting started

- [Companion overview and quick start](../../src/companion/README.md) — capabilities, building and primary commands.
- [Local HTTP API](api.md) — endpoints, port selection, curl examples and the local security model.
- [Canonical history GraphQL API](graphql.md) — schema, queries, identity, pagination and resource limits.
- [Browser application foundation](web.md) — embedded SPA, Aspire, typed clients, fixture data and single-executable verification.
- [Windows desktop shell](desktop.md) — tray, startup, diagnostics, deployment and owner acceptance.
- [CLI and configuration reference](cli.md) — initialization, database paths, importing, status, discovery and exit codes.
- [History exchange format](history-exchange.md) — offline transfer, wire contract and compatibility limits.
- [Incremental synchronization](synchronization.md) — C08 shared-directory protocol, identities, checkpoints, recovery and security.
- [Shared-folder setup and acceptance](shared-folder.md) — desktop and CLI setup, OS-managed mounts, external sync clients and verified/unverified targets.
- [OneDrive synchronization](onedrive.md) — C05 Microsoft Graph provider: app registration, sign-in, token storage, limits and live acceptance.

## Technical reference

- [Component and capability catalog](components.md) — frozen C01–C15 and CAP-01–CAP-27 responsibilities; implementation terminology and boundaries.
- [Durable history changes](history-changes.md) — C03 revisions, migration baseline, incremental pages and snapshot consistency for C08.

Implementation-facing contracts remain close to the source:

- [Runtime services](../../src/companion/src/Runtime/README.md)
- [Rx monitoring architecture](rx-monitoring-architecture.md) — event flow, state ownership, durability and lifecycle.
- [C06 architecture comparison](c06-monitoring-comparison.md) — three experimental implementations and the recommendation.
- [Core](../../src/companion/src/Core/README.md)
- [SavedVariables](../../src/companion/src/SavedVariables/README.md)
- [Import service](../../src/companion/src/ImportService/README.md)
- [History store](../../src/companion/src/HistoryStore/README.md)
- [Remote storage](../../src/companion/src/RemoteStorage/README.md), [OneDrive storage](../../src/companion/src/RemoteStorage.OneDrive/README.md) and [synchronization](../../src/companion/src/Synchronization/README.md)

For build and test commands, see [CONTRIBUTING](../../CONTRIBUTING.md).
