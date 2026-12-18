# C13: Windows desktop shell

The Windows deployment installs **Artisan Logbook Companion** in the Start Menu.
It runs in your Windows session without a console. Closing its browser tab does
not stop local collection or synchronization. Double-click the notification-area
journal icon to reopen the dashboard; right-click it for Settings, Choose shared
folder, Synchronize now, Start with Windows, Diagnostics, Restart Companion and
Exit. Windows can hide new icons in the notification-area overflow.

## Architecture and ownership

`ArtisanLogbook.Desktop.exe` is a Windows-only .NET WinForms `WinExe` with a
`NotifyIcon` and an original journal glyph. It has no application window,
embedded browser, native settings editor, or child `serve` process. Both it and
the cross-platform `artisanlogbook` console executable use C10's shared host
builder, configuration and lifecycle. C11 still owns the loopback API, C12
owns the dashboard and settings, C13 owns native integration, and C14 owns the
CLI. The shell opens the system browser at the address Kestrel actually bound;
it never connects to a listener merely because it owns port 48721.

C10's local data-directory lease excludes another desktop launch or `serve`
even if `serve --database` points to a different history file. An OS-held file
handle owns the lease, not existence of the lock file; leave the file alone.
DuckDB still guards the history itself against independent writers. A duplicate
reports that the Companion is running and exits; it does not guess the other
host's browser URL. Set `ARTISAN_LOGBOOK_DATA_DIRECTORY` to an absolute, isolated
directory for development. It scopes the lease, settings, state, history, tokens
and logs as one unit. No data migration or second settings store is needed.

Synchronize now uses the same scheduler admission as C12. Acceptance means
queued/coalesced, not completed, and never bypasses backoff or a provider
deadline. Collection and synchronization status are shown separately. The last
successful attempt is informational, not a claim that history is fully synced.
Settings, provider choice and OneDrive authentication remain in the browser.
The native **Choose shared folder** action selects a path locally; it does not
send the path through the browser or HTTP API. If Shared folder is already
active, replacing it requires confirmation and immediately redirects future
cycles; an in-flight cycle may be superseded. Otherwise selection configures
the path without activating it. Other CLI preferences saved while the host is
running remain pending until restart or an explicit settings update.
See the [shared-folder guide](shared-folder.md)
for setup and first-use initialization.

Restart and Exit ask C10 to stop and dispose the host. Restart is in-process and
only starts another host after a successful stop, rereading existing settings.
If synchronization does not stop by the deadline, shutdown fails and the
running process retains its host and data-directory lease until the operation
exits and deferred disposal completes. Failed startup/shutdown is shown in the
tray and is not reported as a successful restart. During sign-out/shutdown, the shell requests
graceful exit and temporarily vetoes the Windows end-session query while
processing it; Windows may ask the user to retry sign-out. Forced shutdown
cannot guarantee cleanup. There is no remote shutdown API.

A separate executable duplicates the bundled runtime and assets on disk, but
only the chosen entry point runs. This preserves redirected output, Ctrl+C,
exit codes, standalone commands and NuGet tool packaging without special
console detachment logic. A launcher that spawned `serve` would require
cross-process endpoint discovery and lifetime control. An embedded browser
adds a web runtime without adding functionality; a Windows service would run
outside the interactive user session and complicate browser authentication and
data discovery. Neither is used. **macOS menu bar support remains C13 work**;
it can reuse C10 without changing synchronization or history.

## Windows options and diagnostics

**Start with Windows** writes a quoted executable path to one per-user
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value
(`ArtisanLogbookCompanion`). It is opt-in and unavailable in isolated runs.
The tray reads the actual registration; Windows policy or Startup Apps can
still prevent it from launching. For a manually moved install, uncheck the
registration for the old path, then check it again from the new location.
An upgrade at the same path does not change it.

**Diagnostics** opens `%LOCALAPPDATA%\ArtisanLogbook\Companion\logs` (or `logs`
under the data override). `desktop.log` and `desktop.previous.log` keep at most
512 KiB each under normal operation. Logs record timestamp, category, level,
event identity and exception type. Selected events also include allowlisted
values such as sync on/off, interval, problem code, retry seconds, aggregate
counts and the bound loopback port. Logs omit other message arguments, scopes,
raw exception details, paths, URLs and provider identifiers. Launch the desktop exe
with `--verbose` for additional event records. Logging failures appear in
tray status without stopping the host. CLI logging is unchanged.

## Deployment and validation

For pre-merge acceptance, check out the C13 PR head on Windows and run
this from that worktree root in Windows PowerShell:

```powershell
.\scripts\Deploy-Companion.ps1
```

Both local and remote deployment install two x64 self-contained executables with
embedded browser assets. The script validates both before replacement and
creates `al.cmd` and the Start Menu shortcut locally. Default binaries are
under `%LOCALAPPDATA%\Programs\ArtisanLogbook\Companion`. Exit a running
installed Companion and retry an upgrade; deployment never kills it. A staged
executable lock is retried briefly; if it persists, the prior installation is
restored. Settings,
data, and the startup registration are not touched. `-NoStartMenuShortcut` and
`-NoPathUpdate` are available for isolated installs. A local deployment without
`-PullRequest` or `-Branch` needs .NET and Node for building; the installed
executables do not.

Once the workflow on `master` publishes both executables, pass
`-PullRequest <number>` or `-Branch <name>` with `gh` authenticated to deploy the
selected **exact head commit** without building locally. Until then, a remote
build is rejected as missing `ArtisanLogbook.Desktop.exe` without changing the
installation.

Linux development still uses the normal [devcontainer and Aspire workflow](web.md).
With the SDK and production frontend prerequisites, `dotnet build
src/Desktop/Desktop.csproj -c Release -p:CompanionWebDevelopment=false` from
`src/companion` can cross-compile the desktop shell. The WinForms project and
its Windows tests are intentionally outside the headless solution:

```powershell
# Windows, from src\companion
dotnet test tests\Desktop\Tests.Desktop.csproj -c Release -p:CompanionWebDevelopment=false
```

Windows CI builds and starts the published desktop host against synthetic
empty data outside the repository, without showing the tray or using the
registry. This verifies publication and shutdown, not interactive WinForms or
OneDrive behavior. The Windows deployment workflow remains separate from the
full Windows/Linux CI matrix. Public release/installer infrastructure is not
changed by this work.

## Owner Windows acceptance

1. Deploy the checked-out PR head locally using the command above. Launch
   **Artisan Logbook Companion** from Start.
   Confirm there is no console. Find the tray icon; double-click for the
   dashboard and use **Settings** for `/companion`.
2. Verify existing history, investigations and the existing OneDrive connection.
   Close the browser. Confirm scheduled collection/synchronization continues;
   reopen the dashboard and request **Synchronize now**. Confirm that acceptance
   is separate from the attempt's outcome.
3. Change synchronization preferences in Settings and watch the tray update.
   Restore the initial preference. Do not disconnect a working OneDrive account.
4. Launch a second desktop process and run `al serve`; each should report the
   active host. Toggle **Start with Windows** on and off, verifying the checkmark
   and Windows Startup Apps. Save other work, enable startup, and sign out
   with the tray running. If Windows prompts because the tray is stopping,
   wait for it to exit and retry sign-out instead of forcing it. Sign in and
   confirm the tray starts automatically. Disable startup and repeat sign-out
   and sign-in to confirm it does not launch. Restore your initial startup choice.
5. Use **Restart Companion** (including after a legitimate installation-root
   change) and reopen the dashboard. Use **Exit**, wait for the icon to disappear,
   and run `al status` and then `al serve`. Ctrl+C the CLI, relaunch the desktop
   and confirm the same history and settings. Try deploying while the desktop is
   running: it should decline without replacement. Exit and deploy again;
   history, connection and startup choice should survive.

For destructive/failure scenarios use a fresh, isolated directory. Run this
from Windows PowerShell; only processes launched from that terminal inherit the
override:

```powershell
$desktop = Join-Path $env:LOCALAPPDATA 'Programs\ArtisanLogbook\Companion\ArtisanLogbook.Desktop.exe'
$previous = $env:ARTISAN_LOGBOOK_DATA_DIRECTORY
$isolated = Join-Path ([IO.Path]::GetTempPath()) "ArtisanLogbook-C13-$([guid]::NewGuid())"
try {
    $env:ARTISAN_LOGBOOK_DATA_DIRECTORY = $isolated
    New-Item -ItemType Directory -Path $isolated | Out-Null
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $occupiedPort = $listener.LocalEndpoint.Port
        @{ version = 1; installationRoots = @(); http = @{ preferredPort = $occupiedPort } } |
            ConvertTo-Json | Set-Content (Join-Path $isolated 'settings.json')
        Write-Host "Both tray links should open a port other than $occupiedPort. Then Exit from the tray."
        Start-Process $desktop -Wait
    } finally { $listener.Stop() }
    Set-Content (Join-Path $isolated 'settings.json') 'not valid json'
    Start-Process $desktop -Wait # Verify startup fails visibly; use Diagnostics and Exit.
} finally {
    $env:ARTISAN_LOGBOOK_DATA_DIRECTORY = $previous
}
```

For active-work shutdown, use a synthetic SavedVariables fixture under an
isolated test WoW root or a disposable local-directory sync destination. Trigger
work and choose Restart or Exit while active. Verify a later launch can reopen
the database, resume normally and does not lose committed history. Do not copy
live credentials or connect the isolated fixture to OneDrive.
