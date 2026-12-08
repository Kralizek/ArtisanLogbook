# Lazy-loading production acceptance protocol (issue #106)

Step-by-step live acceptance of the production lazy-loading build on Retail
and Forever. It is written for a Windows host agent assisting a human tester.
The tester performs in-game actions; the agent deploys, snapshots files,
extracts evidence and computes results. Do not repeat the feasibility probe
matrix in [lazy loading](lazy-loading.md#pre-implementation-findings).

Record every result as **pass**, **fail** or **not run (reason)**. Never infer
a pass from automated tests, from the other client, or from a step that was
not performed. Raw evidence can contain character, realm and order
identifiers: keep it local and post only sanitized summaries on #106.

## 0. Conventions

### Session variables

Run in PowerShell 7 from the Windows checkout. Repeat sections 1–11 for
`_retail_` and then `_forever_`, changing `$Client` and `$Flavor`.

```powershell
$Repo     = 'C:\Users\Renato\Development\My\ArtisanLogbook'   # adjust
$Wow      = 'C:\Program Files (x86)\World of Warcraft'         # WoW installation root, adjust
$Client   = '_retail_'                                         # or '_forever_'
$Flavor   = 'Retail'                                           # or 'Forever'
$Account  = (Get-ChildItem "$Wow\$Client\WTF\Account" -Directory |
             Where-Object Name -ne 'SavedVariables' | Select-Object -First 1).Name  # verify!
$AddOns   = "$Wow\$Client\Interface\AddOns"
$SV       = "$Wow\$Client\WTF\Account\$Account\SavedVariables"
$Evidence = "$env:USERPROFILE\ArtisanLogbook-106-acceptance\$Flavor"
$Backup   = "$Evidence\backup"
New-Item -ItemType Directory -Force $Evidence | Out-Null

function Save-Fingerprint([string]$Name) {
  Get-ChildItem -LiteralPath $SV -File |
    Where-Object Name -Match '^(ArtisanLogbook|!ArtisanLogbookBench)' |
    ForEach-Object { [pscustomobject]@{ File = $_.Name; Length = $_.Length
      LastWriteUtc = $_.LastWriteTimeUtc.ToString('o'); Sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash } } |
    Export-Csv -NoTypeInformation "$Evidence\fingerprint-$Name.csv"
}
function Compare-Fingerprint([string]$Before, [string]$After, [string[]]$Files) {
  $a = Import-Csv "$Evidence\fingerprint-$Before.csv"; $b = Import-Csv "$Evidence\fingerprint-$After.csv"
  foreach ($f in $Files) {
    $x = $a | Where-Object File -eq $f; $y = $b | Where-Object File -eq $f
    [pscustomobject]@{ File = $f; Unchanged = ($x.Sha256 -eq $y.Sha256 -and $x.Length -eq $y.Length -and
      $x.LastWriteUtc -eq $y.LastWriteUtc) }
  }
}
function Save-Bench([string]$Name) {
  $header = 'kind,label,build,session,event,ms,luaKiB,loaderKiB,coreKiB,uiKiB,tracerKiB,coreLoaded,uiLoaded,trigger,degraded,loaderLoadMs,peakLuaKiB'
  $rows = Select-String -LiteralPath "$SV\!ArtisanLogbookBench.lua" -Pattern '"ALBENCH,([^"]*)"' |
    ForEach-Object { $_.Matches[0].Groups[1].Value }
  @($header) + $rows | Set-Content "$Evidence\bench-$Name.csv"
  Copy-Item -LiteralPath "$SV\!ArtisanLogbookBench.lua" "$Evidence\bench-$Name.lua"
}
function Get-BenchSummary([string]$Name, [string]$Metric, [string]$Kind) {
  Import-Csv "$Evidence\bench-$Name.csv" | Where-Object { $_.kind -eq $Kind -and $_.$Metric -ne '' } |
    Group-Object label, event | ForEach-Object {
      $v = @($_.Group | ForEach-Object { [double]$_.$Metric } | Sort-Object); $n = $v.Count
      $median = if ($n % 2) { $v[[math]::Floor($n / 2)] } else { ($v[$n / 2 - 1] + $v[$n / 2]) / 2 }
      [pscustomobject]@{ Group = $_.Name; Metric = $Metric; N = $n; Median = $median
        Min = $v[0]; Max = $v[-1]; Values = $v -join ' ' } }
}
```

`Save-Fingerprint` and file copies require WoW to be **fully exited**:
SavedVariables are written only on `/reload`, logout and exit.

### In-game commands

| Purpose | Command |
| --- | --- |
| Loaded state | `/run local L=C_AddOns and C_AddOns.IsAddOnLoaded or IsAddOnLoaded print("Loader",L("ArtisanLogbook_Loader"),"Core",L("ArtisanLogbook_Core"),"UI",L("ArtisanLogbook"))` |
| Loader status (never activates) | `/dump ArtisanLogbookLoader.Status()` |
| Core lifecycle | `/dump ArtisanLogbookAPI.GetDiagnostics().lifecycle` |
| Correlation health | `/dump ArtisanLogbookAPI.GetDiagnostics().correlation` |
| Show Lua errors | `/console scriptErrors 1` |

### Acceptance bench

[`!ArtisanLogbookBench`](../../src/addon/probes/acceptance-bench/README.md) is a
disposable, unpackaged recorder. It never loads Artisan Logbook addons. It
records, into its own SavedVariables, the addon load phase, `/reload` duration,
addon memory after login and after activation, and the duration of every
`ArtisanLogbookLoader.ActivateCore`/`OpenLogbook` call. It prints each
measurement in chat. Commands: `/albench reload <label>`,
`/albench open` (times `/al`), `/albench crafts <label> [count]`,
`/albench sample <label>`, `/albench peak on|off`.

Install it once per client with WoW closed, after an Artisan Logbook build is
deployed. It is not removed by deployments:

```powershell
Copy-Item -LiteralPath "$Repo\src\addon\probes\acceptance-bench\!ArtisanLogbookBench" $AddOns -Recurse -Force
$toc = "$AddOns\!ArtisanLogbookBench\!ArtisanLogbookBench.toc"
$interface = (Select-String -LiteralPath "$AddOns\ArtisanLogbook_Core\ArtisanLogbook_Core.toc" '^## Interface:').Line
(Get-Content -LiteralPath $toc) -replace '^## Interface:.*', $interface | Set-Content -LiteralPath $toc
```

### Comparable conditions

For every eager and lazy pair on a client: same character, same standing
position in the same city, same enabled third-party addons, Tracer **disabled**
for measurements (sections 2 and 5), the same `ArtisanLogbook_Core.lua` ledger
copy, and the bench's fixed 20 s settle followed by one full collection
(`settled+gc` rows). Wait at least 25 s after each login before acting.

## 1. Setup and backup

| | |
| --- | --- |
| Start | WoW fully exited. Host checkout clean. |
| Commands | `git -C $Repo switch feature/addon-lazy-loading; git -C $Repo pull --ff-only; git -C $Repo rev-parse HEAD`<br>`Copy-Item -LiteralPath $SV "$Backup\SavedVariables-original" -Recurse`<br>`Get-ChildItem -LiteralPath $AddOns -Directory -Filter 'ArtisanLogbook*' \| Copy-Item -Destination "$Backup\AddOns-original" -Recurse -Container`<br>`Get-Item -LiteralPath "$SV\ArtisanLogbook_Core.lua" \| Select-Object Length; (Get-Content -LiteralPath "$SV\ArtisanLogbook_Core.lua").Count` |
| Expected | HEAD equals the head of PR #107. Backups exist. |
| Evidence | HEAD SHA, ledger bytes and lines, existing installed version (`## Version` in the installed Core TOC). |
| Pass | Backup copy has the same SHA-256 as the source. Use a ledger comparable to #103 (about 17.5 MB on Retail) where available; report the actual size. |

Do not continue without a verified backup. Do not run devcontainer builds of
this checkout while the host deploys or builds.

## 2. Eager baseline

The eager reference is `master`, which has no Loader.

| | |
| --- | --- |
| Start | WoW exited. |
| Commands | `.\scripts\Deploy-WowAddon.ps1 -Branch master -Flavor $Flavor`<br>`Remove-Item -LiteralPath "$AddOns\ArtisanLogbook_Loader" -Recurse -ErrorAction SilentlyContinue`<br>Install the bench. `Copy-Item -LiteralPath "$Backup\SavedVariables-original\ArtisanLogbook_Core.lua" $SV -Force` |
| Player | Launch, log in. Disable Tracer. Drag the minimap button to a distinctive position. `/albench label eager`. Run `/albench reload eager-login` five times, waiting 25 s each time. Then, five times: `/albench reload eager-ui`, wait 25 s, `/albench open`, close the window.<br>Then craft the reference crafts used by sections 6 and 7: open the native profession, craft **one** cheap deterministic recipe, then a batch of **3**; `/albench crafts eager-native 4`. Repeat with TSM's crafting window and another (or the same) recipe: `/albench crafts eager-tsm 4`. Note recipe names, quantities and reagent choices. Exit WoW. |
| Evidence | `Save-Bench eager`; `Copy-Item -LiteralPath "$SV\ArtisanLogbook_Core.lua" "$Evidence\ledger-eager.lua"`; minimap screenshot. |
| Pass | Every row was recorded; no Lua errors. This is a reference, not an acceptance result. |

Then restore the identical ledger for the lazy build, keeping the eager UI
settings (minimap position):
`Copy-Item -LiteralPath "$Backup\SavedVariables-original\ArtisanLogbook_Core.lua" $SV -Force`.

## 3. Upgrade and non-crafting session (scenario A)

| | |
| --- | --- |
| Start | WoW exited, eager build installed from section 2. |
| Commands | `.\scripts\Deploy-WowAddon.ps1 -PullRequest 107 -Flavor $Flavor`<br>`Get-ChildItem -LiteralPath $AddOns -Directory -Filter 'ArtisanLogbook*' \| Select Name`<br>`Select-String -LiteralPath "$AddOns\ArtisanLogbook_Core\ArtisanLogbook_Core.toc","$AddOns\ArtisanLogbook\ArtisanLogbook.toc" '^## (LoadOnDemand\|Version)'`<br>`Save-Fingerprint A-before` |
| Player | Launch. In the AddOns list confirm **Artisan Logbook Loader** is enabled without changing it. Log in. Do **not** open a profession, the logbook, `/al` or `/al_debug`. Run the loaded-state command and `/dump ArtisanLogbookLoader.Status()`. Hover the minimap button (do not click). Play briefly (move, Auction House if convenient). `/albench reload lazy-idle`, wait 25 s, then log out to character select and exit. |
| Expected | Folders Loader, Core, UI, Tracer present; Core and UI TOCs `LoadOnDemand: 1`, same version. Loader loaded; Core and UI not loaded. `Status()` shows `core = "not-loaded"`, `activated = false`. Minimap button visible at the eager position with its tooltip. No Artisan Logbook chat output. |
| Evidence | `Save-Fingerprint A-after`; `Compare-Fingerprint A-before A-after ArtisanLogbook_Core.lua,ArtisanLogbook.lua`; `Save-Bench A`; screenshots of AddOns list, status and minimap. |
| Pass | Loader enabled without manual action; Core and UI never loaded (bench `coreLoaded` and `uiLoaded` false in every row); `ArtisanLogbook_Core.lua` and `ArtisanLogbook.lua` **byte-identical** with unchanged write time; minimap position preserved. Any Core load, chat output or SavedVariables change fails. |

## 4. Direct logbook activation (scenario B)

| | |
| --- | --- |
| Start | Lazy build; fresh session (`/reload` without any profession or logbook use). |
| Player | `/albench open`. Check the window shows existing history and saved preferences (filters, sorting, window position). Close and reopen it via `/al`, the minimap button and `/artisanlogbook` several times. `/dump ArtisanLogbookLoader.Status()`.<br>Then `/reload`; in the fresh session run `/al_debug` only and the loaded-state command. |
| Expected | `/al` loads Core then UI; Status `trigger = "logbook"`, `degraded = false`, `logbook = "ready"`. Reopen toggles without reinitialisation or duplicate messages. `/al_debug` opens the inspector; Core loaded, **UI not loaded**. |
| Evidence | Bench `slash-al`, `ActivateCore:logbook` rows; screenshots. |
| Pass | History equals the eager view (same totals for a recipe or period); no Lua error; one activation per session; inspector works without the UI. |

## 5. Memory and latency (lazy)

| | |
| --- | --- |
| Start | Lazy build, Tracer disabled, conditions as in section 2. |
| Player | `/albench label lazy`.<br>a) Five times: `/albench reload lazy-login`, wait 25 s.<br>b) Five times: `/albench reload lazy-act`, wait 25 s, open the native profession window, wait 25 s (Core samples), `/albench open`, close.<br>c) Five times: `/albench reload lazy-ui`, wait 25 s, `/albench open` (Core and UI from cold).<br>d) `/albench peak on`; three times: `/albench reload lazy-peak`, wait 25 s, open the profession; `/albench peak off`. Exit. |
| Evidence | `Save-Bench lazy`, then for each of `eager` and `lazy`: `Get-BenchSummary <name> ms login`, `Get-BenchSummary <name> ms timing`, and `Get-BenchSummary <name> <metric> sample` for `loaderKiB`, `coreKiB`, `uiKiB` and `luaKiB`; `Get-BenchSummary lazy peakLuaKiB timing`. |
| Pass | Results are complete and plausible: non-crafting `settled+gc` Core and UI are 0 KiB/not loaded; activation `trigger = profession-window`, `degraded` false. The trade-off is acceptable to the maintainer (see below). |

Report, per client, individual values, median and range for:

| Metric | Eager rows | Lazy rows |
| --- | --- | --- |
| Addon load phase / `/reload` to world | `login` `addon-load-phase`, `reload-to-world` | same |
| Memory after login (Loader, Core, UI) | `login:settled+gc` | `login:settled+gc` (Loader only) |
| Core activation latency (whole `ActivateCore`, and Loader `LoadAddOn` part) | n/a (at login) | `timing ActivateCore` `ms`, `loaderLoadMs` |
| Core memory after activation | n/a | `ActivateCore:profession-window:immediate`, `:settled`, `:settled+gc` |
| UI activation latency | `slash-al` (window only) | `OpenLogbook` after Core (UI only); `slash-al` in `lazy-ui` (Core + UI) |
| Total addon memory after Core and UI | `login:settled+gc` | `OpenLogbook:settled+gc` |
| Peak Lua heap during activation | unmeasured | `peakLuaKiB` (if `collectgarbage("stop")` is permitted; otherwise unmeasured) |

`peakLuaKiB` is the whole Lua heap after the call with collection stopped, an
upper bound on activation peak. Do not compare it with the feasibility
payload's 1–7 ms activation. Material lower non-crafting memory, activation
under roughly a second, and no significant post-activation Core memory regression
against eager are the expected outcome; report the numbers rather than this
expectation.

## 6. Native crafting (scenario C)

| | |
| --- | --- |
| Start | Lazy build; Tracer **enabled** (AddOns list); fresh session; the same recipes and reagent choices as section 2. |
| Player | `/albench label lazy`, `/reload`. Open the profession from the spellbook/action bar. Loaded-state command, `/dump ArtisanLogbookLoader.Status()`. Craft **one**, then a batch of **3**, as in section 2. `/dump ArtisanLogbookAPI.GetDiagnostics().correlation`. `/albench crafts lazy-native 4`. Close and reopen the profession, switch professions, craft one more, `/albench crafts lazy-native-repeat 1`. |
| Expected | Status `trigger = "profession-window"`, `degraded = false`, `logbook = "not-loaded"` throughout. One chat notification `Artisan Logbook: Crafted [item]xN from <recipe>` per craft result; the UI stays unloaded. |
| Evidence | Chat screenshot; exit, then `Save-Bench C` and compare the `eager-native` and `lazy-native` blocks in `bench-C.lua` against `bench-eager.lua`. Export Tracer from its window for the session. |
| Pass | Four crafts stored, no duplicates (distinct `id`, matching counts), one notification each. For each corresponding craft, all fields are equal except `id`, `sessionId`, `timestamp`, `lastObservedAt`, `gameOperationId`, `request.id`, `request.timestamp`, output timestamps and random outcomes (quality, multicraft, resourcefulness, ingenuity, concentration value). Specifically equal: recipe, `request` present with `requestedCount`, `allocations`/`fixedReagents`, `reagents`, `reagentRequirements`, `quoteObserved`, `inputComplete`, `grossRequirementsComplete`, `requestCorrelationReason`, `attemptKind`, `outcomeSource`, configuration observation. All correlation flags false. On Forever, judge against the eager Forever reference under its narrower policy. Any missing first-craft request or input fails. |

## 7. TSM crafting (scenario D)

| | |
| --- | --- |
| Start | Lazy build; fresh session; TSM enabled; native profession **not** opened this session. |
| Player | Open TSM's crafting window directly. Loaded-state and `Status()`. Craft one, then 3 as in section 2. `/albench crafts lazy-tsm 4`. |
| Expected | Core activates on opening TSM (`trigger = "profession-window"`) before the first craft; not degraded. |
| Pass | Same field comparison as section 6 against `eager-tsm`. A `submission` trigger or `degraded = true` fails and must be reported on #106 with the path used. |

## 8. Additional Retail crafting paths (scenario F)

Retail only, where recipes and materials exist. Each in a fresh session, as
the first crafting action, entering through its normal window. Use one
operation per session.

| Operation | Entry |
| --- | --- |
| Salvage (e.g. milling/prospecting) | Native profession window salvage recipe |
| Crafting order | Crafting Orders NPC, claim and fulfil |
| Enchant onto vellum (`CraftEnchant`) | Native window, enchant, target vellum |
| Personal recraft | Native window recraft tab |
| Order recraft | Order requiring recraft |

| | |
| --- | --- |
| Expected | `trigger = "profession-window"`, `degraded = false`. Capture follows the existing policies: no lazy-specific record is added, removed or changed. Enchant, salvage and recraft are non-personal operations; crafting orders carry order context. |
| Evidence | `/albench crafts lazy-<operation> 3`, `GetDiagnostics().correlation`, Tracer export. Where materials allow, perform the same operation on the eager build for comparison (`eager-<operation>`). |
| Pass | Not degraded; equal to the eager reference when available; otherwise report as "activation verified, capture compared with policy only". Missing materials are **not run**, not passes. |

## 9. Persistence, upgrade and Companion (scenario E)

| | |
| --- | --- |
| Start | After sections 6–8. WoW exited. |
| Commands | `Copy-Item -LiteralPath "$SV\ArtisanLogbook_Core.lua" "$Evidence\ledger-lazy.lua"`<br>`$env:ARTISAN_LOGBOOK_DATA_DIRECTORY = "$Evidence\companion-state"`<br>`$cli = "$Repo\src\companion\src\Cli\Cli.csproj"; $db = "$Evidence\companion\history.duckdb"`<br>`dotnet run --project $cli -c Release -p:CompanionWebDevelopment=true -- import "$Backup\SavedVariables-original\ArtisanLogbook_Core.lua" --database $db`<br>`dotnet run --project $cli -c Release -p:CompanionWebDevelopment=true -- import "$Evidence\ledger-lazy.lua" --database $db`<br>`dotnet run --project $cli -c Release -p:CompanionWebDevelopment=true -- status --database $db` |
| Player | Relaunch, `/al`: the new crafts and the older history are listed; preferences and minimap position are intact. |
| Expected | Both imports exit 0. The second reports the new crafts as new and the previous history as existing, with no rejection or conflict. |
| Pass | Exit codes 0; new crafts present; no lost history; settings preserved. Never point Companion at the live SavedVariables or the default database for this step. |

## 10. Restricted state and dependency failures

Short checks; each in a fresh session.

| Check | Pass |
| --- | --- |
| Open a profession (or `/al`) in combat, while flying, dead/ghost, in an instance | Activates or reports one actionable message; no Lua error; later crafts recorded |
| Disable Core in the AddOns list, `/reload`, open a profession | One message that crafts are not recorded; nothing claims readiness |
| Disable the UI only, craft | `/al` reports the UI is unavailable; crafts and notifications still recorded |
| Exit, rename the Core folder, launch, open a profession | One "missing/reinstall" message. Restore the folder afterwards |

Re-enable everything after these checks.

## 11. Finish

1. Exit WoW. Decide with the tester whether to keep the ledger (it contains
   real test crafts) or restore `"$Backup\SavedVariables-original"`.
2. Remove the bench: `Remove-Item -LiteralPath "$AddOns\!ArtisanLogbookBench" -Recurse` and
   `Remove-Item -LiteralPath "$SV\!ArtisanLogbookBench.lua*"`.
3. Post on #106, per client: build, ledger size, TSM version, a pass/fail/not-run
   table for sections 3–10, the section 5 measurement table, and any degraded
   activation or unexpected entry point. Attach no raw SavedVariables or traces.
