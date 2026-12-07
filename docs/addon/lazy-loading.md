# Lazy-loading feasibility (issue #106)

This is an investigation, not a released lifecycle change. Production Core,
UI, Tracer, SavedVariables ownership and schema remain unchanged. The
[disposable live probe](../../src/addon/probes/lazy-loading/README.md) must
establish the runtime gates before production implementation.

## Proposed boundary

The always-loaded `ArtisanLogbook_Loader` would own `/al`,
`/artisanlogbook`, `/al_debug`, activation diagnostics and minimal crafting
entry detection. Core would retain its name, account-wide `ArtisanLogbookDB`
and `ArtisanLogbookDebugSettings`, storage, adapters, management and API.
The production UI would retain its name, Core dependency and
`ArtisanLogbookUISettings`. Core and UI would be LoadOnDemand and remain
resident after activation. No journal, new history store, schema migration,
identity allocation change or Companion change is involved.

## Current implementation findings

| Area | Evidence and consequence |
| --- | --- |
| TOCs | Neither Core nor UI is on demand. UI requires Core; Tracer optionally depends on Core. Do not add Core/UI as loader dependencies, which could defeat deferred loading. Tracer dependency behavior needs a live check, not an assumption about optional dependencies. |
| Core bootstrap | `Core/Bootstrap.lua` constructs the ledger and adapter on its own `ADDON_LOADED`; it creates one fresh session and performs knowledge bootstrap, automatic unknown-recipe repair, candidate discovery and item enrichment. Identity resolution retries at `PLAYER_LOGIN`/`PLAYER_ENTERING_WORLD`. Late loading cannot wait for an already-fired login event; resolve immediately and retain retry only for unavailable identity. |
| Adapter initialization | Adapter registration currently happens before session creation and maintenance finish. Activation needs a readiness outcome, not just a successful `LoadAddOn` return. Initialization must remain single-shot. |
| Profession enrichment | `enrichProfession` handles `TRADE_SKILL_SHOW`/`TRADE_SKILL_LIST_UPDATE` with data-source readiness guards. A newly registered frame cannot be assumed to receive the activation event; explicit initial enrichment/handoff may be needed. |
| First submission | Modern adapter post-hooks five native submissions. `CraftRecipe` snapshots selections, schematic requirements, operation quote and configuration, then installs attempt-start observation state. Salvage snapshots the selected item identity/quantity and quote. Missing earlier begins/cast starts is not repaired by seeing the later result. |
| Forever | Ordinary personal deterministic fixed-input `CraftRecipe` only. Its zero-operation-ID results need matched submitted requests and player-cast tokens. Results without the first start/success/request cannot retain current attribution. `DoTradeSkill`/`CRAFT_SHOW` remain investigation candidates, not new production coverage. |
| Notifications | `ArtisanLogbook/Bootstrap.lua` subscribes to committed crafts and uses UI name/highlight helpers and the once-per-session unknown/quarantine popup. Extract only these minimal dependencies to an always-available notification owner; never load the window to notify, and never register the subscriber twice. |
| API/management | Globals are published by Core Lua files, not a separate always-loaded service. Before activation they would be absent. Existing `GetVersion`, capability/diagnostic reads and callbacks must remain unchanged once ready; document demand-loading for external consumers rather than providing misleading ready-looking stubs. `/al_debug` currently belongs to Core. |
| Tracer | Raw tracing is independent, but observer attachment currently occurs only at `PLAYER_LOGIN`. With deferred Core it needs attachment on Core readiness and duplicate protection; deliberate tracing must not silently miss decisions after activation. Disabled-by-default Tracer must not force Core to load. |
| Packaging/install | Packaging, release stamping/archives and Windows deployment enumerate three addons. A production loader requires narrow fourth-addon updates and upgrade/enabled-state testing, including Core-only/UI-only selections. No production packaging change is made by the probe. |

Maintenance and pruning currently paid at startup would move to Core activation.
No-craft sessions would defer that maintenance; unknown-recipe recovery would
not happen merely because the user reloaded without activating Core.

### Entry-point inventory

Follow native submissions rather than only Blizzard frame visibility:

| Native path | Existing capture boundary | Alternative entry investigation |
| --- | --- | --- |
| `C_TradeSkillUI.CraftRecipe` | Personal requests, explicit allocations, recipe level/concentration and order context under current policies | Blizzard create/create-all, TSM queue, other crafting replacements, macros/direct calls, profession/NPC/runeforging interfaces where already supported |
| `C_TradeSkillUI.CraftSalvage` | Existing schema-5 salvage attempt policy (including evidenced prospecting/recycling) | Salvage/milling/prospecting/recycling tools, item-location selection and third-party batch operations |
| `C_TradeSkillUI.CraftEnchant` | Existing nonpersonal/invalidation policy; do not expand attribution | Enchant target/vellum interfaces and alternate crafting tools |
| `C_TradeSkillUI.RecraftRecipe` | Existing recraft/invalidation policy | Personal recraft/item-driven UI entry |
| `C_TradeSkillUI.RecraftRecipeForOrder` | Existing recraft/order/invalidation policy | Crafter order UI, not just personal profession window |

The order UI also submits ordinary order crafts through `CraftRecipe` with an
order ID. Customer order browsing/submission is not a confirmed player craft.
Spellbook actions, item-use/macro paths and third-party tools may bypass the
normal window or cache native function references: record the actual supported
submission and its preceding signals. This inventory is not a claim that every
alternative was tested, or that spell/loot events establish a craft.

Current authoritative TSM source was not available through the attempted
public repository lookup. Historical mirrors/backports do not establish
current Retail/Forever behavior. Record installed TSM version and actual
runtime paths; do not certify TSM compatibility from those mirrors.

## Source evidence, not live certification

Baseline: master `f9ac943f5053dbe76c604a4b70f7fdb504dff7b1`.
The pinned API assistant remains
`f9269081530ff0e3f42b972e17c99659107fe495`; no pin update:

- Retail catalog: `d07eb00237d8891f153215db98a5df880a26cfe5`,
  12.1.5.70688.
- Forever catalog: `ca8368f2f2380cbe696854f7f2646387c278a61b`,
  1.60.1.70532.

The catalogs declare `TRADE_SKILL_SHOW`, `TRADE_SKILL_CRAFT_BEGIN` and
`TRADE_SKILL_ITEM_CRAFTED_RESULT` as synchronous. That is a reason to test
pre-hook delivery, not proof of native emission order relative to submissions.
`C_AddOns.LoadAddOn` returns nullable loaded/error values; declarations do not
prove enabled-never-loaded SavedVariables preservation, combat permission,
late initialization success or hook-list mutation semantics.

Additional public Blizzard UI mirror inspection, resolved on 2026-12-06:

- [Retail 440c243e, 12.1.7.71319](https://github.com/Gethe/wow-ui-source/tree/440c243e015489ff216f2f57a92530ee10643c2d):
  [profession bootstrap](https://github.com/Gethe/wow-ui-source/blob/440c243e015489ff216f2f57a92530ee10643c2d/Interface/AddOns/Blizzard_Professions/Blizzard_Professions_Bootstrap.lua),
  [transaction submissions](https://github.com/Gethe/wow-ui-source/blob/440c243e015489ff216f2f57a92530ee10643c2d/Interface/AddOns/Blizzard_ProfessionsTemplates/Blizzard_ProfessionsTransaction.lua#L352),
  [crafter orders](https://github.com/Gethe/wow-ui-source/blob/440c243e015489ff216f2f57a92530ee10643c2d/Interface/AddOns/Blizzard_Professions/Blizzard_ProfessionsCrafterOrderView.lua#L1038).
  Native UI demand-loads through `ProfessionsFrame_LoadUI`, dispatches the five
  native paths above, and uses `CraftRecipe`/`RecraftRecipeForOrder` for orders.
- [Forever e52e9b10, 1.60.1.71309](https://github.com/Gethe/wow-ui-source/tree/e52e9b10ac9a55e7e3a7956f407da0872bf8a922):
  [profession TOC](https://github.com/Gethe/wow-ui-source/blob/e52e9b10ac9a55e7e3a7956f407da0872bf8a922/Interface/AddOns/Blizzard_Professions/Blizzard_Professions.toc)
  includes shared files plus Camelot overrides;
  [Camelot frame](https://github.com/Gethe/wow-ui-source/blob/e52e9b10ac9a55e7e3a7956f407da0872bf8a922/Interface/AddOns/Blizzard_Professions/Camelot/Blizzard_ProfessionsFrame.lua#L91)
  explicitly describes profession recasting re-entering through `TRADE_SKILL_SHOW`.
  Shared files alone are insufficient to certify Forever.
- [Native AddOnUtil](https://github.com/Gethe/wow-ui-source/blob/440c243e015489ff216f2f57a92530ee10643c2d/Interface/AddOns/Blizzard_SharedXMLBase/AddOnUtil.lua)
  deliberately enables addons/dependencies in its opt-in loading helper;
  [LoadAddOnWithErrorHandling](https://github.com/Gethe/wow-ui-source/blob/440c243e015489ff216f2f57a92530ee10643c2d/Interface/AddOns/Blizzard_SharedXML/AddOnUtil.lua)
  instead calls the native loader directly and reports failure. The probe
  also leaves enable state untouched, so disabled/missing cases remain observable.

## Gates and next implementation decision

1. Confirm enabled-never-loaded payload SavedVariables preservation, including
   reload, logout, character switch and full restart, independently per client.
2. Establish interface activation before every already-supported first craft.
3. For a path needing submission fallback, compare early versus late hooks,
   begins, casts, results and getter snapshots. If required evidence preceded
   activation, a post-hook forwarding call alone is **not sufficient**. Evaluate
   a minimal pre-activation evidence handoff only against the observed sequence;
   reject the design for any supported path whose original fidelity is lost.
4. Confirm late readiness, repeated activation and restricted-state failure
   diagnostics. Then implement/test production lifecycle and notifications.
5. Validate actual first-craft projections against the eager implementation,
   upgrade/dependency behavior, independent Tracer and representative-ledger
   performance before accepting #106.

## Forever live results

Probe 0.1.0 on Forever `1.60.1.71309` (project 18), 2026-12-06/07. Production
Core/UI were disabled; Tracer was loaded only in A/B. Raw exports stay with the
tester; sanitized reports are on issue #106. This is evidence for that build
only and does not certify Retail.

| Gate | Result |
| --- | --- |
| A. Enabled-never-loaded SavedVariables | **Pass.** Payload file byte-identical (hash, length, write time) across login, `/reload`, logout, character switch and full exit; also while the payload was disabled or missing. Next load read the sentinel. |
| B. Late load and repetition | **Pass.** One initialization per loaded session; repeated calls were no-ops; identity available after login. |
| C. Profession-show activation | **Pass for the Blizzard window.** Activation on `TRADE_SKILL_SHOW` completed (≈1–6 ms for the tiny payload) before the first `TRADE_SKILL_CRAFT_BEGIN`, submission and player cast, for action-bar and `/cast` opening, batch, interruption, reopen and recast. Afterwards early and late streams matched. The newly loaded addon did **not** receive the `TRADE_SKILL_SHOW` that activated it. |
| D. Alternative paths and post-hook activation | TSM 4.15.12's crafting window also emits `TRADE_SKILL_SHOW`, so show activation preceded its first craft. Activating inside the `CraftRecipe` post-hook **lost** the first craft's begin and triggering submission for both Blizzard and TSM: `TRADE_SKILL_CRAFT_BEGIN` fires inside `CraftRecipe`, before post-hooks, and also for attempts whose cast then fails. A closed-window `CraftRecipe` produced no craft. |
| E. Restrictions and failures | Loading succeeded in combat (`ADDON_RESTRICTION_STATE_CHANGED` 0→1, nothing blocked) and in flight. Disabled and missing payloads returned `DISABLED`/`MISSING` with the chat diagnostic. `CRAFT_SHOW/UPDATE/CLOSE` are unknown events on this client. Dead/ghost and instances were not tested. |

## Retail live results

Probe 0.1.1 on Retail `12.1.7.71319` (interface 120107, project 1),
2026-12-07, with TSM 4.15.12 enabled. Production Core, UI and Tracer were
disabled. The test character had Alchemy and Herbalism.

| Gate | Result |
| --- | --- |
| A. Enabled-never-loaded SavedVariables | **Pass.** The payload file stayed byte-identical (hash, length and write time; no `.bak` created) across `/reload`, logout, a second character and a full exit. The next load read the sentinel. |
| B. Late load and repetition | **Pass.** One initialization per session, repeats were no-ops, and identity, including the realm, was available. A craft after manual activation was recorded identically early and late. |
| C. Profession-show activation | **Pass.** `TRADE_SKILL_SHOW` activation (≈1–7 ms) completed before the first `TRADE_SKILL_CRAFT_BEGIN`, submission and cast for: an ordinary single craft, a batch, an interrupted batch, a reopen, a profession switch, an explicit quality-reagent choice, `CraftSalvage` and a fulfilled crafting order. The Crafting Orders NPC emitted `PLAYER_INTERACTION_MANAGER_FRAME_SHOW` `Gossip` (3), then `TRADE_SKILL_SHOW` (activation), then `Professions` (59). `ProfessionsCraftingOrder` (58) was not observed. The order submission carried its order and customer reagents, and `GetCraftingOperationInfoForOrder` answered after activation. `/cast` of the profession spell did not open the window. |
| D. Alternative paths and post-hook activation | As on Forever, TSM's window emits `TRADE_SKILL_SHOW`, so show activation preceded TSM's first single and batch crafts. Post-hook activation lost the first craft's begin, submission and snapshot for both Blizzard and TSM; only its cast and result reached the late listener. A closed-window `CraftRecipe` produced no begin or cast, and no query error. |
| E. Restrictions and failures | Not run on Retail. The Forever result covers combat, flight and disabled/missing payloads on that client only. |

Not covered on Retail: enchanting onto vellum (`CraftEnchant`), recrafting
(`RecraftRecipe`, `RecraftRecipeForOrder`), other crafting addons, restricted
states, and memory. The source of the first `TRADE_SKILL_SHOW` in the TSM
interface run is the tester's statement; the records don't identify the
requesting UI. The crafting-order window emits about 40
`CRAFTING_DETAILS_UPDATE` per second. That overflowed the probe's
4,000-record log in one attempt, which was then repeated successfully.

## Consequences for the production design

- On both clients, activate Core on `TRADE_SKILL_SHOW`. On Retail this also
  covers crafting orders and TSM in the observed runs. A submission post-hook
  may still activate Core, but only with degraded, partial capture of the
  triggering craft: its begin, submission and snapshot are lost, while its
  cast and result still arrive. It must be reported as a degraded activation,
  never as full capture.
- Core activation must perform the profession enrichment it would otherwise
  have done on `TRADE_SKILL_SHOW`, since it cannot observe that event.
- Enchant and recraft submissions are expected to be preceded by the same
  window, but have no live evidence. Retail restricted-state activation is
  also unverified. Both remain release acceptance checks with production Core.

The probe originally passed a nil `craftingReagents` to
`GetCraftingOperationInfo` for closed-window calls (D2 `QUERY_ERROR`); it now
skips that quote as the production adapter does.

Probe tests demonstrate instrumentation under deliberately adverse
synthetic ordering; they do not validate Blizzard behavior or production capture.
