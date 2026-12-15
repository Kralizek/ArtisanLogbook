# Artisan Logbook Companion

The **Companion** preserves Artisan Logbook crafting history outside World of Warcraft. Its Windows desktop app and cross-platform CLI share the same local runtime and DuckDB history. It imports explicit `ArtisanLogbook_Core.lua` SavedVariables snapshots, or snapshots discovered under a configured WoW installation.

The Companion reads source files without modifying them. Importing a snapshot again is intended to be idempotent. Historical information already pruned from the addon cannot be reconstructed.

## Available commands

| Command | What it does |
| --- | --- |
| `artisanlogbook init` | Configure a WoW installation root interactively |
| `artisanlogbook import [source-file] [--verbose]` | Import one explicit snapshot, or discover snapshots using configured roots |
| `artisanlogbook history export <file>` | Stream the existing history database to a portable `.alhistory` ZIP archive |
| `artisanlogbook history import <file>` | Verify a portable history archive and merge it in one transaction |
| `artisanlogbook sync directory run <path>` | Incrementally synchronize history with other installations through a trusted shared directory |
| `artisanlogbook sync onedrive login`, then `sync onedrive run` | Incrementally synchronize history through the personal OneDrive app folder |
| `artisanlogbook sync status` | Show local synchronization identity, checkpoints and outstanding issues |
| `artisanlogbook status` | Show database status and craft counts without modifying the database |
| `artisanlogbook serve` | Run the local Companion host until Ctrl+C or termination |
| `artisanlogbook erase [--yes]` | Permanently delete the history database (after confirmation) so SavedVariables can be reimported |
| `artisanlogbook --help` | Show available help |

`import`, `history export`, `history import`, `sync … run`, `status`, `serve`, and `erase`
accept `--database <path>` to override the default database location.

See [portable history](../../docs/companion/cli.md#portable-history) for
offline transfer. History archives do not include Companion settings or saved
investigations. Development-only Brotli bundles are incompatible with ZIP v1.

Normal imports show concise change summaries and relevant new diagnostics;
unchanged successful reimports suppress known historical warnings. Use
`--verbose` for full paths, detailed counts, and all current diagnostics.
Failures and discovery diagnostics remain visible in both modes.

## Get started

Building from source requires the **.NET 10 SDK** and **Node.js 26.13.1 LTS**
with npm 11. Node is build/development tooling only, not a runtime dependency.

From `src/companion`:

```sh
dotnet restore ArtisanLogbook.Companion.slnx
dotnet build ArtisanLogbook.Companion.slnx -c Release
dotnet run --project src/Cli/Cli.csproj -c Release -- --help
```

On Windows, a local development deployment script is available from the repository root:

```powershell
.\scripts\Deploy-Companion.ps1
```

The Windows host needs the .NET 10 SDK and Node.js 26.13.1 or later 26.x with
npm 11. Stop Aspire before deploying from a shared devcontainer checkout; see
the [shared-checkout workflow](../../docs/companion/web.md#daily-development-vs-code-dev-containers).

This installs **Artisan Logbook Companion** in the Start Menu and a local `al`
alias. Launch the desktop app for background operation and open the dashboard or
Settings from its tray icon. For exact-commit build deployment without a local
SDK or Node, see the [Windows deployment guide](../../docs/companion/desktop.md#deployment-and-validation).
This is not a published end-user installer. For headless operation, run:

```text
al init
al import
al status
al serve
```

Alternatively, import one SavedVariables file explicitly:

```text
artisanlogbook import "/path/to/ArtisanLogbook_Core.lua"
```

Both forms support complete diagnostic reporting:

```text
artisanlogbook import --verbose
artisanlogbook import snapshot.lua --verbose
artisanlogbook import --help
```

## Scope and limitations

The Companion provides initialization, importing, read-only status, and a
long-running local host. The desktop app or `serve` owns the database until shutdown; other processes
cannot import or inspect it while that writer is active. Stop the host before
using manual database commands. Monitoring defaults to enabled. Disable it with
`serve --monitoring false` for one invocation, or persist preferences through the
[monitoring API](../../docs/companion/api.md#monitoring). Enabled monitoring
discovers configured accounts and client flavors, watches for changes, and
periodically reconciles stable SavedVariables snapshots through the same importer.
Older settings with omitted monitoring preferences use the new default without
being rewritten. An explicit saved `"enabled": false` remains disabled.

The host binds loopback only and serves the [local HTTP API](../../docs/companion/api.md)
(`/api/v1`, OpenAPI at `/openapi/v1.yaml`); the URL is printed at startup. It has
browser overview and recent-crafts pages at `/` and `/history`. It
[synchronizes automatically](../../docs/companion/synchronization.md#automatic-synchronization-c10)
with one destination: after `sync onedrive login`, or once enabled with
`sync onedrive enable` or `sync directory enable <PATH>`. Standalone `sync ... run`
still needs exclusive database ownership, so exit the desktop app or stop `serve` first. Synchronization
status, preferences, run-now and OneDrive sign-in are available through the
[HTTP API](../../docs/companion/api.md#synchronization) (C11) and browser Settings
(C12). The Windows tray (C13) also shows status and can request synchronization.
macOS desktop integration and restoration into WoW (C09) remain outstanding.
There is no OS service. Aggregate-only history cannot be recovered as individual crafts.

Imports may include locally sensitive character/account information. Avoid sharing raw SavedVariables or diagnostic logs.

## More information

- [Local HTTP API](../../docs/companion/api.md): endpoints, port selection, curl examples, and local security model.
- [Windows desktop shell](../../docs/companion/desktop.md): tray behavior, diagnostics, deployment and acceptance.
- [Command and configuration reference](../../docs/companion/cli.md): database paths, settings, discovery behavior, import reporting and suppression, verbose output, status details, and exit codes.
- [Contributing](../../CONTRIBUTING.md): build, tests, and local deployment.
- [Runtime contracts](src/Runtime/README.md): implementation-facing application services.
- [Browser application](../../docs/companion/web.md): embedded production packaging,
  Aspire development, generated API clients, fixtures and smoke verification.
- [Main project](../../README.md).
