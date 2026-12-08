# Acceptance bench (disposable)

`!ArtisanLogbookBench` measures the production lazy-loading build against an
eager build during the [production acceptance protocol](../../../../docs/addon/lazy-loading-acceptance.md).
It is not packaged, never loads Artisan Logbook addons and only observes them.
Remove it after testing.

It records into `ArtisanLogbookBenchDB` (its own SavedVariables):

- `login` rows: `ADDON_LOADED` of the bench to `PLAYER_LOGIN`
  (`addon-load-phase`), and `/albench reload` to `PLAYER_ENTERING_WORLD`
  (`reload-to-world`), using `GetTimePreciseSec`.
- `sample` rows: whole Lua heap and per-addon memory for the Loader, Core, UI
  and Tracer, with loaded state. They are taken on the next frame
  (`:immediate`), after the settle time (`:settled`) and after one full
  collection (`:settled+gc`), after login and after every Core or UI load.
- `timing` rows: duration of every `ArtisanLogbookLoader.ActivateCore` and
  `OpenLogbook` call (wrapped at `PLAYER_LOGIN`, so profession, `/al`, minimap,
  inspector and fallback activations are all included) and of `/albench open`
  (`slash-al`), with loaded-state transitions, trigger, degradation and the
  Loader's `LoadAddOn`-only `loadMilliseconds`.
- `/albench crafts`: public `ArtisanLogbookAPI.GetCrafts` projections,
  diagnostics and Loader status for eager-versus-lazy comparison.

Each row is also stored as one `ALBENCH,`-prefixed CSV string with the header
`kind,label,build,session,event,ms,luaKiB,loaderKiB,coreKiB,uiKiB,tracerKiB,coreLoaded,uiLoaded,trigger,degraded,loaderLoadMs,peakLuaKiB`.

| Command | Effect |
| --- | --- |
| `/albench label <name>` | Label subsequent rows |
| `/albench reload [label]` | Reload, timing it and labelling the next session |
| `/albench sample [label]`, `/albench gc [label]` | Manual sample, without or with a full collection |
| `/albench open` | Time `/al` (works in eager and lazy builds) |
| `/albench crafts <label> [count]` | Store the latest crafts (default 10) |
| `/albench peak on\|off` | Stop collection during the outermost timed call and report the heap after it (`peakLuaKiB`) |
| `/albench settle <seconds>` | Settle time before `:settled` samples (default 20) |
| `/albench clear` | Discard previous rows and runs |

Unavailable APIs (precise clock, memory usage or `collectgarbage` control)
leave fields empty; report such metrics as unmeasured rather than estimating
them. Memory samples are deferred so they do not add to measured durations.

Install it with an `## Interface:` line copied from the deployed Core TOC, as
the protocol describes. Run its simulated test with
`lua5.1 tests/acceptance_bench_test.lua probes/acceptance-bench` from
`src/addon`.
