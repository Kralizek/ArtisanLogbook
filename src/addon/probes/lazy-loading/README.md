# Disposable lazy-loading probe

For [issue #106](https://github.com/Kralizek/ArtisanLogbook/issues/106).
Read the [investigation](../../../../docs/addon/lazy-loading.md) for the
production boundary and unresolved gates. This probe never loads production
Core/UI, never calls crafting APIs, and never reads/writes their SavedVariables.
It post-hooks submissions and calls selected read-only metadata getters.
It does not install a ledger or implement/replay a production handoff.

## Install safely

Use a disposable WoW account/profile or a separate test installation and test
characters. Do not rename, replace or delete production SavedVariables.
Disable production Core/UI/Tracer for the feasibility run; keep ordinary
Blizzard UI addons enabled. Use an isolated addon set initially.

With WoW fully closed, copy **both** directories alongside other AddOns:

```powershell
# Run from the isolated branch checkout; use your TEST installation path.
$source = '.\src\addon\probes\lazy-loading'
$target = 'D:\WoW-Test\_retail_\Interface\AddOns'
Copy-Item "$source\ArtisanLogbook_LazyProbe" $target -Recurse
Copy-Item "$source\ArtisanLogbook_LazyProbePayload" $target -Recurse
```

For Forever use the TEST installation's `_forever_\Interface\AddOns`.
Do not use `Deploy-WowAddon.ps1`: normal packages intentionally exclude probes.
Restart the client, enable **both** probe addons on every test character.
The payload must be enabled but unloaded, not disabled. It has no dependency
on the observer (and the observer has no dependency on it).
TOCs cover source-inspected interfaces `120105`, `120107`, `16001`; record
`/dump GetBuildInfo()` and `/dump WOW_PROJECT_ID`. If another interface is
installed, stop and report it rather than treating this as a certified build.
Enable `/console scriptErrors 1` and keep any errors.

## Commands and export

| Command | Effect |
| --- | --- |
| `/al_probe mode off` | Observe only; no automatic activation or submission getter snapshots. Default. |
| `/al_probe mode interface` | Activate at profession show/legacy craft show/crafter order interaction; collect submission snapshots. |
| `/al_probe mode submission` | Ignore interface activation; activate inside the first native post-hook. This intentionally tests the dangerous fallback. |
| `/al_probe load` | Manual synchronous payload load, no production addon load. |
| `/al_probe seed preserve-106` | Load payload and set a disposable sentinel for persistence checks. |
| `/al_probe mark <label>` | Scenario boundary; does not load payload. |
| `/al_probe status` | Record/print mode, loaded/readiness state, record/dropped count and payload-global presence. |
| `/al_probe tail` | Print the last 20 event categories/sequence numbers. |
| `/al_probe sample <label>` | Record current addon memory (KiB) and total Lua memory; does not load Core/UI. |
| `/al_probe clear` | Clear observations only. Export first. Does not unload payload or erase its sentinel. |

Modes persist across reload. **Use a fresh login or `/reload` before each
activation scenario**; changing mode cannot unload an addon.
`ready` means this small payload initialized, not that production capture is
ready. Check `EVENT_REGISTRATION`/`HOOK_REGISTRATION` independently: unsupported
events/functions are recorded as failures and other observations continue.

After logout or `/reload` finishes, copy these account-wide files from the
TEST client's `WTF\Account\<account>\SavedVariables`:

- `ArtisanLogbook_LazyProbe.lua`: `ArtisanLogbookLazyProbeDB`, ordered
  records with run/sequence/elapsed time, combat/loaded state and arguments.
- `ArtisanLogbook_LazyProbePayload.lua`: `ArtisanLogbookLazyProbePayloadDB`,
  sentinel and load count.

Copy logs after each scenario into separately named evidence folders outside
the live SavedVariables folder. Keep every record, not only chat screenshots.
On reload the observer resumes a new numbered run. `dropped > 0` or snapshot
markers `<truncated>`, `<depth-limit>`, `<secret>`, `<inaccessible>` or
`_probeTruncated` invalidate claims requiring that missing evidence.
The 4,000-record limit warns in chat; export and clear before long runs.
`CRAFTING_DETAILS_UPDATE` is coalesced per listener (early and late): the first
delivery of a burst keeps its normal record and sequence; repeats are counted
and summarized in one `COALESCED` record (`firstSequence`, `suppressed`,
first/last elapsed time and loaded state) written before the next distinct
record. Ordering relative to activation, begins, submissions and casts is
preserved; individual repeat payloads are not.
Logs can contain cast/item GUIDs and error text: inspect/sanitize before
posting publicly; do not publish unrelated account identifiers or real ledgers.

## Reproducible live scenarios

Run Retail and Forever separately and report build, project, enabled addon
versions, mode, recipe, quantity, entry interface and manual outcome for each.
Use cheap recipes/items, and do not acquire new recipes just for this test.

### A. Enabled but never loaded: persistence gate

1. Set `mode off`, then `seed preserve-106`. Logout cleanly to save.
2. While the client is closed, copy the payload file as a baseline and record
   SHA-256, length, last-write time, sentinel and `loads`.
   Example: `Get-FileHash <TEST payload file> -Algorithm SHA256`.
3. Log in with both probes enabled. Run `status`; confirm `loaded=false`,
   `ready=false` and payload-global presence false in the STATUS record.
   Do **not** use `load`, `seed`, `/dump` expressions that load addons, or any
   mode other than off.
4. `/reload`; confirm the same unloaded state. Logout, compare the payload
   file with baseline. Repeat with character switching (both probes enabled
   on both characters), then full client exit/restart.
5. Report exact hash/length/content differences or disappearance, not just
   whether the sentinel is visible after loading. A rewrite with identical
   content is different from an untouched file; retain both observations.
6. Finally load the payload; confirm the sentinel is read on its own
   `ADDON_LOADED` and loads increments exactly once. Logout and export.

Never predeclare the payload global in the observer, since that would
contaminate the never-loaded experiment.

### B. Late load and repetition

1. Mode off, fresh session; `mark after-login`, `load`, `load`.
2. Expect one PAYLOAD_CHUNK, PAYLOAD_SAVED_VARIABLES, PAYLOAD_IDENTITY and
   PAYLOAD_READY before successful ACTIVATION_RETURN; second call should be
   ACTIVATION_REPEATED, not another initialization.
3. Inspect identity availability booleans/region/realm ID. Craft one ordinary
   supported item after manual activation; compare early/late event streams.
4. Reload and repeat; then switch character. Each loaded session should
   increment payload loads once, never reuse an in-memory initialization.

### C. Profession activation and first-craft ordering

For each supported profession/interface, use `mode interface`, reload, mark
`before-open`, open it, mark `before-first-craft`, submit one craft immediately,
then a batch and an interrupted/replaced request. Include closing/reopening.
Retail: ordinary craft, selected quality/optional reagents/concentration where
already supported, existing salvage/prospecting/milling/recycling paths,
enchant/vellum, personal recraft and crafter order ordinary/recraft paths.
Those latter paths retain their existing conservative policy, not new coverage.
Customer-order browsing alone is not a player craft. Forever: only ordinary
personal deterministic fixed-input recipes (including single/batch/interruption).

Export early/late TRADE_SKILL_SHOW, list/data-source/interaction signals,
submissions, snapshots, craft begins, player casts and results.
Do not assume the newly registered payload sees the show event that activated
it. Note any frame visibility/replacement differences manually.

### D. Alternative interfaces and dangerous post-hook activation

First repeat C with the installed TSM version (queue single/batch, any already
supported salvage tool), then other crafting replacements actually used.
Test fresh sessions, not just switching UI after payload activation.
Repeat in `mode submission` to force activation from the post-hook rather than
profession show, even when TSM opens the native data source.

Also test valid macros/direct native submissions through already-supported
paths, spellbook/item-driven entry where applicable. Use the client's valid
recipe/reagent arguments; do not blindly execute guessed crafting macros.
Record whether an interface was already open, hidden or never opened, and
whether native calls were cached by the third-party tool.

Compare:

1. EARLY_EVENT begin/cast/result relative to EARLY_SUBMISSION and
   ACTIVATION_START/RETURN.
2. Whether LATE_SUBMISSION sees the **triggering** invocation, rather than
   only the second craft.
3. EARLY_SNAPSHOT versus LATE_SNAPSHOT metadata/requirements/quote availability.
   Salvage quotes require readable selections, a target GUID and a concentration
   flag. Unreadable or oversized query inputs are reported as unavailable, not
   passed to the native getter as sanitized log values.
4. Events received before PAYLOAD_READY versus the late listener stream.

If required events precede activation, or getters have changed/disappeared,
report the loss. A later result cannot establish full first-craft fidelity.
Even favorable probe ordering does not certify the production adapter: a
subsequent implementation must compare actual eager/lazy craft projections.

### E. Combat/restrictions and failure cases

Mode off, fresh session. In a safe combat situation, mark context and `load`
(no craft is required). Repeat out of combat, while dead, in an instance and
any relevant restricted state available on that client. Record restriction
events, errors and readiness. Do not attempt to bypass blocked operations.
In a separate run disable the payload in the AddOns list, reload, then `load`;
retain returned failure and actionable chat diagnostic. With WoW closed,
temporarily remove only the TEST payload directory to check missing-addon
failure; restore it afterward. Never change production directories.

## Reproducible performance comparison

No timings or memory savings have been measured. The probe is instrumented
research code, **not** the proposed lightweight production loader.

Once feasibility passes, compare the eager master build with the reviewed
production lazy build in the same disposable installation, using identical
client/build, hardware, addon set, characters and copied/sanitized representative
large ledger. Keep source data outside the live TEST folder and restore a
fresh copy before each run; record file bytes, schema, craft/dimension/aggregate
counts and retention settings. Do not compact/change the ledger. A synthetic
ledger must be explicitly labelled synthetic, not representative user history.

Use at least five paired fresh-login runs, alternating eager/lazy; report
individual samples, median and range. Separate cold client starts and warm
reloads. Disable Tracer and the event-heavy probe for primary measurements;
repeat an instrumented run separately to establish timing/order and overhead.

| Metric | Measurement |
| --- | --- |
| Login | External recording from entering world/loading screen to usable world; label method. Probe LOGIN_INTERVAL starts at observer chunk, not login start, and excludes earlier eager Core work, so it is **not** a comparative login-time metric. |
| Idle no-craft | After 60 seconds idle, refresh addon memory and record per-addon/total KiB and unloaded states. Do not open profession/logbook. |
| Core activation latency | In the later production loader, bracket demand-load plus readiness/initial maintenance with elapsed clock; report first-load separately from repeated no-op. Probe ACTIVATION_RETURN times only its tiny disposable payload. |
| Peak activation memory | Obtain native profiler/process-memory high-water evidence over activation, report scope/sampling interval. Post-return Lua delta or sparse addon samples are **not** peak memory; if no high-water measurement is available, report peak unmeasured. |
| Post-activation/settled | Refresh addon memory immediately after readiness and after 60 seconds. Use the same GC policy in both builds; report forced-GC results separately. Include ledger, loader and UI attribution, not just Core. |
| Logbook activation latency | Bracket `/al` activation through first usable rendered window, including Core when cold; separately measure UI-only after crafting loaded Core. Use external frames/native profiling for rendering, not just LoadAddOn duration. |

`sample <label>` permits secondary instrumented snapshots without loading any
production component. Never present its read-only snapshots, synthetic Lua
tests, issue #103's historical ~50 MB figure or estimates as measured savings.

## Offline tests and removal

From the repository root:

```sh
lua5.1 src/addon/tests/lazy_loading_probe_test.lua src/addon/probes/lazy-loading
```

These tests use synthetic event/hook delivery, including deliberately lost
first begins/hooks, activation failures and repetition. They validate the
probe instrumentation only, not native behavior or SavedVariables preservation.

After exporting, close WoW and remove only the two TEST probe addon directories
and their named probe SavedVariables/backup files. Restore your normal addon
selection. Production files and settings are never part of probe cleanup.
