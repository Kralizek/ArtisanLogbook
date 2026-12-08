# Production UI

`/al` and `/artisanlogbook` open Artisan Logbook. The draggable minimap book
toggles the same window. The commands, minimap book (angle in
`ArtisanLogbookLoaderSettings`) and craft notifications belong to the
always-loaded `ArtisanLogbook_Loader`, which loads Core and then this
load-on-demand UI when the logbook is first opened; see [lazy loading](lazy-loading.md).
Recipe pins and ignored-reagent preferences belong to `ArtisanLogbookUISettings`,
never Core. Core owns the separate
capture and public API; the optional, default-disabled Tracer addon provides
`/al_trace`. Its raw export is not a portable craft export.

`ArtisanLogbook` requires `ArtisanLogbook_Core` and reads facts through
`ArtisanLogbookAPI` v1. Retention uses `ArtisanLogbookManagement`. The production
UI neither accesses Core's private namespace nor reads/writes its SavedVariables.
Core and the UI work with Tracer absent or disabled; Tracer can run independently
and owns only its diagnostic SavedVariables. Confirmed destructive ledger
maintenance is provided by Core's management API, never by Tracer. Storage,
retention, and the durable outcomes introduced by #21 are unchanged. Additive API changes
include recipe profession sorting/name search and reagent character/day filters
with selection-wide totals. Recipe summaries also accept day-aligned time bounds.
These remain read-only API v1 catalogue queries; capture and storage are unchanged.

## Pages and navigation

### Forever support and presentation evidence

The existing production UI now initializes on Forever with Core API v1 and the
management API, without Tracer or the standalone diagnostics inspector.
Initial live acceptance on 1.60.1.70862 confirmed `/al`, the existing Blizzard-themed
window, four crafts/four outputs/three recipes, the Defense two-craft batch,
character/profession labels, activity graph and Recipes/Reagents aggregates.
The fixes below are ready for another live pass, **not a release or full visual
compatibility certification**.
The accepted design is the existing Retail parchment, dark sidebar, tabs, item
cells and navigation; no separate Forever pages or third-party dependencies are added.
Forever is currently release-eligible (`release: true` in [`.flavors.yml`](../../.flavors.yml));
see [deployment](deployment.md#supported-flavors) for current publishing policy.
Eligibility does not establish full runtime or visual certification.

Target evidence: Forever **1.60.1.70862**, interface **16001**, project **18**;
Gethe/wow-ui-source commit `9dc84f0d3bbae1768ac3405b3716000bd93eda06`.
Retail source was resolved to `297d7aaaa736f346b3e036f38ee088eaf7f8c07f`
(**12.1.5.70783**, configured interface **120105**).
Source presence is distinct from runtime/visual verification. The Forever
`Blizzard_SharedXML.toc`, `Blizzard_UIPanelTemplates.toc` and
`Blizzard_Fonts_Shared.toc` route shared and family files, including the Mainline
button/dropdown/frame templates and shared tab templates, with Camelot overrides.
`BasicFrameTemplateWithInset` is declared in Mainline `UIPanelTemplates.xml`;
`TabSystemButtonArtTemplate` in shared `TabSystemTemplates.xml`. These declarations
do not by themselves prove the installed client's loading or appearance.

The compatibility helpers retain native templates when usable. Missing basic
window chrome falls back to the established dark surface, title and accessible
close button; missing tab mixins use native panel buttons with selected highlights.
Missing backdrop mixins use the existing parchment/dark surfaces.
Missing scroll chrome uses a native ScrollFrame with bounded mouse-wheel scrolling
and up/down controls. Other required template failures, missing dropdown primitives,
tooltip/root/popup systems, or drawing primitives produce a chat/slash-command error
with instructions to enable Blizzard UI addons, disable UI replacements and reload.
Font construction retries with `GameFontNormal`. Item icons/links retain the
existing guarded modern/legacy getters and question-mark/name fallbacks.
Windows retain drag, clamping, viewport-based scale, Escape and close/reopen behavior.
Mocked checks validate control logic, **not pixel layout, fonts, assets or live taint**.

`UI.Supports` derives presentation decisions from the public capability projection,
including a detached copy of Core's explicit measurement support. It does not
inspect native result zeros, flavor-specific payloads or correlation evidence.
`UI.FixedInputs` identifies schematic requirements, rather than measured consumption.
Core still owns every correlation and confirmation decision. In particular, a
confirmed craft whose material-return evidence is unverified remains a normal craft.

| Screen | Public reads / management | Forever presentation |
|---|---|---|
| Overview | GetCraftSeries, GetRecipeOutcomes, GetCrafts, GetCharacters, GetProfessions | Confirmed crafts, total output, recipes crafted, activity chart and most-crafted recipes; unsupported outcome cards omitted and remaining cards reflowed |
| Logbook | GetCrafts, GetCharacters, GetProfessions | Recipe/output, quantity, timestamp, character and profession; shared filters, scrolling and paging |
| Recipes | GetRecipeSummaries, GetRecipeOutcomes, GetCrafts | Recorded recipes remain discoverable with sort/search/period filters; no proc-rate columns |
| Reagents | GetReagentSummaries | Expected schematic quantities and craft history; no zero savings/return graphs |
| Character / Profession | GetCraftSeries, GetCrafts, GetCharacters, GetProfessions | Persisted identities, activity and recipes; no equipment/stats prerequisite |
| Recipe detail | GetRecipeOutcomes, GetCrafts, GetFacets, GetRecipeReagentStatistics, GetRecipeReagentRequirements and supported outcome queries | Output/activity/history and fixed reagents; unsupported quality/statistics sections omitted |
| Reagent detail | GetReagentSummaries, GetCrafts, GetCraft | Expected requirements attributed to confirmed crafts, browsing/history/navigation; no inferred net consumption |
| Craft detail / tooltips | GetCraft and supported recipe queries | Result and ingredients; unsupported result cards and configuration tab omitted |
| Settings | Status, SetRetentionDays, supported Core analysis/discovery/repair and confirmed purge | Existing supported management; no new diagnostics/settings subsystem |

All screens share Components' native buttons, dropdowns, text/item cells and scroll
helpers. Recipe/reagent/population views use the shared tabbed content. Craft detail
and the main window share window chrome; tooltips use GameTooltip. Required fixed
reagents may be absent for unsupported recipes or unavailable metadata; an empty
selection is not evidence that a recipe has no inputs.

Unavailable is not zero: unsupported measurements are omitted; unobserved values
are unavailable/dashes with explanations; incomplete observations are identified
as partial; rates without a valid denominator are unavailable. An observed zero
remains a zero where its observation coverage establishes it. Retail retains its
existing supported quality, proc, concentration, configuration and return views.
Fixed reagent quantities mean **expected recipe requirements attributed to confirmed
crafts**, derived from schematics. They are **not independently measured bag
consumption and not Resourcefulness savings or return evidence**.
The nearby player-facing note is: "Quantities are calculated from recipe requirements,
not measured inventory changes." Technical provenance belongs in reagent tooltips,
not below an unrelated craft activity graph. The Forever Reagents catalogue shows
distinct included reagents and per-item quantities, not a sum of unrelated units.

### Contextual controls and item names

Character and Profession controls use the unfiltered recorded dimensions for the
page's stable identity scope (all data for catalogues, the opened recipe/character/
profession for contextual pages). Current period, search and other selected controls
do not narrow this visibility scope. Zero/singleton facets disappear; multiple
values restore the controls on refresh. An active selection remains visible with
an All option even if its value no longer belongs to the scope. Craft-type visibility
uses recorded context populations and supported choices, not a Forever flavor check.
Period, meaningful sorts, search and classification controls reflow into the vacated
slots, including custom-date controls.
Context summaries are shared across pages with the same stable dimension scope.
Global character/profession choices use Core's durable identity indexes. Scoped
choices and context counts require durable series queries on a cold scope; the
retained-detail-only `GetFacets` API cannot replace them after pruning. Only the
small resulting choices/counts are cached, not complete series projections.
Period/search/preferences/navigation reuse that cache. Commits, repair, purge,
changed history status and profession/world metadata events invalidate it.
The large-history regression covers 25,000 occupied days and 400 revisits with
zero additional historical projections; cold queries are still proportional to history.

Item cells, output titles and item tooltips prefer Core's provided name. Missing
names resolve through compatible modern/legacy WoW item APIs. Icon metadata can be
available while the separate name cache is cold, so icons never establish that a
name is unavailable permanently. Missing names use a temporary numeric fallback,
request item data with at most three attempts per item/session, and refresh after
`GET_ITEM_INFO_RECEIVED` or `ITEM_DATA_LOAD_RESULT`. Exceptions/failed responses
allow an on-demand retry after five seconds; pending requests expire after thirty
seconds. A later display lookup or navigation can retry, without timers or polling
for item data. Exhausted requests retain a numeric fallback until cache/event
success or reload; late successful events are accepted even after exhaustion.
Event registration is guarded independently: both events are declared at the
pinned Forever/Retail sources, but a client rejecting an optional event retains
the other event and cached/on-demand name resolution with a clear notification.
Display resolution is session-only and does not rewrite ledger facts or
invent an output name from its recipe. Existing links and artwork are retained.

### Forever live acceptance

With WoW closed, back up the existing SavedVariables containing the four accepted
crafts. Install this branch's Forever Core + UI archives (or the bundle) into
`_forever_/Interface/AddOns`; do not install Retail archives there. On Windows use
`Deploy-WowAddon.ps1 -Flavor Forever -Addon Core` and then `-Addon UI` (or `-Addon Both`).
Tracer may remain disabled; the diagnostics inspector is not required.

1. Enable Core and production UI; open `/al` and `/artisanlogbook`. Check no Lua
   errors, readable parchment/labels, sidebar, close controls and selected tabs.
2. Select All time. Confirm **4 crafts across 3 recipes**: Minor Mana Potion
   (2331, output 2455) once, Elixir of Minor Defense (7183, output 5997) twice,
   Elixir of Minor Strength (2329, output 2454) once.
3. In Logbook, inspect both separate Defense batch entries, output quantities,
   timestamps and result/ingredient views. Neither entry should appear failed
   merely because material returns were not verified.
4. Browse Recipes; confirm known output names rather than permanent IDs. Test the
   compact Pin/Unpin and Hide/Show buttons without opening the row. Verify the sidebar,
   detail buttons, independent pin/hide state and restoration of hidden recipes.
   Inspect Defense's header: Alchemy appears once. Overview has no orphan reagent note.
5. Browse Reagents: Peacebloom 3, Earthroot 1, Empty Vial 4, Silverleaf 3, Mageroyal 1
   expected units, with five distinct reagents and no "Expected requirements: 12" KPI.
   Ignore Empty Vial, confirm four included reagents, then Show ignored and Restore.
   Craft ingredients must still contain the vial; recipe reagent views use the same
   classification. Check the concise note and detailed tooltip on Reagents.
6. Check singleton Character/Profession/Craft type controls are absent and remaining
   controls have no vacant slots. With a second character/profession, confirm automatic
   restoration; narrowing Period/Search must not hide available dimensions.
7. Open Character and Profession, Overview and Craft History tabs. Confirm activity
   and recipe totals remain meaningful with equipment, stats and buffs absent.
8. Check Resourcefulness, Multicraft, Ingenuity, concentration, quality and
   operation/configuration measurements are hidden rather than displayed as 0%.
   Check no empty chart legends, blank sections or large abandoned card spaces.
9. Check tooltips, unknown/cold-cache item names/icons, empty filters, long names,
   scrolling, paging with a larger history, drag/clamping and smaller viewport/UI scale.
10. Close/reopen with the close button, Escape and minimap book. Reload; history
   and saved UI preferences must remain available. Do not purge or repair to test browsing.
11. Repeat Core-only, Core + UI, and Core + UI + Tracer (optional) installations.
    Record actual build, resolution/scale, screenshots and first Lua error if any.

Focused **Retail smoke test**: enable same-version Core + UI without Tracer; open both
slash commands, Overview/Logbook/Recipes/Reagents and entity/details/Settings; confirm
observed quality, Resourcefulness, Multicraft, Ingenuity, concentration, returns,
configuration/equipment/buffs and salvage outputs still appear on their existing
screens. Exercise contextual filters with zero/one/multiple dimensions, paging, tabs,
async item names, list/detail Pin/Hide and Ignore/Restore/Show ignored, scrolling, close/reopen
and reload. Check measured zeros and incomplete evidence against known Retail fixtures.

Automated acceptance uses a sanitized schema-5 fixture through real Core/public reads.
It is not a substitute for the above installed-client checks. Live Forever/Retail and
UIForever visual comparisons have not been run in this development environment;
the initial Forever live results above were supplied by the player.
Do not upload personal SavedVariables or repository code to a hosted simulator.

Owned multi-output salvage appears as one history/detail craft. Result detail,
history tooltips and quality populations include every observed output. Repeated
indistinguishable output observations are labeled quantity-uncertain, not silently
summed; unavailable totals remain a dash. Ingredients and configuration belong to
the parent attempt. Delayed outputs refresh its existing ID instead of adding a
second logical craft. Legacy unproven rows remain legacy observations.

### Schema-5 Live Validation

1. Back up SavedVariables with WoW closed; install Core and UI from the same
  bundle. Tracer is not required for these production UI checks. Keep the PR
  unmerged during controlled testing.
2. Prospect recipe 1231127 once, then five times. Compare operation IDs and result
  observations with six history attempts, all observed items/quantities, six
  five-ore input contributions and unchanged request-scope configuration.
3. Repeat with Crushing, Milling, and Recycling, then same/different recipe
  batches. Check delayed sibling output updates the original craft and does not
  consume the new batch or replace its setup. Verify one ID per actual operation
  in each family; the original four-operation Prospecting reproduction is covered
  by the sanitized ledger regression fixture.
4. Cancel/intercept an unfinished batch and close/reopen professions. Unseen
  uncertain IDs must stay unowned; known siblings retain their original parent.
5. Compare totals, per-measurement coverage, ingredients and outputs before/after
  reload. In-flight cross-reload callbacks may remain unverified; no timestamp
  or output-name guess should hide that uncertainty.
6. Confirm ordinary crafting, enchanting, Patron/public/personal orders,
  recrafts and first-craft rewards retain their existing capture behavior.
7. Check multi-output detail at short/tall window sizes, item metadata arriving
  late, and any observed identical same-item callbacks. Uncertain quantity must
  remain labeled, with original observations inspectable through Core API.

Each page owns its active **Craft type** and **Period** filters. Craft type defaults
to All crafts; Period retains that page's existing default. Personal crafting,
Crafting orders and Patron orders use the same shared choices and query semantics,
but changing one page never changes another. Selections survive navigation and
closing/reopening the window during the session; `/reload` initializes pages from
defaults again. Optional global defaults may initialize new pages but never
replace active page selections. Craft type applies to that page's craft activity,
outcomes, rankings, ingredients and tooltip populations. Craft
tooltips and Craft Detail distinguish ordinary personal crafting from personal
orders; recrafting is independent. Craft Detail's Result/Ingredients/Configuration tabs
inspect outcomes, inputs, observed stats, equipment, supported buffs and finishing selections
with explicit missing information. This does not add a configuration comparison UI.
Known configurations are never hidden or downgraded to satisfy a storage quota.
Missing configuration labels describe capture gaps or historically unavailable
data; aggregate-backed configurations remain available after detail pruning.
Craft Detail reads scope and coverage from the separate observation evidence,
not from configuration identity. Identical conditions can share a key across craft
types while keeping their context and capture limitations distinct.
Equivalent conditions can also retain different keys after persistence; their
historical populations remain separate rather than being silently merged.
See [the in-game checklist](crafting-observations.md#in-game-verification).

If Core refuses the ledger, a shared "Craft history unavailable" page replaces
normal page contents and displays the actual initialization error. The sidebar
states that capture is disabled, rather than claiming that history is empty or
crafts are still being recorded. Preserve SavedVariables when investigating this
state; purging is not a recovery procedure.
Navigation during an outage retains the requested page. Periodic status polling
updates changing errors, closes stale detail views on failure, and restores the
requested page if Core becomes available again.

The persistent dark sidebar contains Overview, Logbook, Recipes, Reagents, pinned recipes,
characters, and professions. Settings stays at the bottom, outside the scrolling
navigation population. Selected entries have a restrained gold highlight; long
names are shortened with full labels on hover. The main surface uses Blizzard
parchment, dark text, light ledger separators, native controls, and item/profession
icons. Character names retain class coloring where available.

The parchment has an opaque base beneath Blizzard achievement parchment artwork,
so transparent texture padding cannot expose the dark window under long tables.
The grain is blended at 16% opacity rather than stretched at full opacity.
Parchment text has no drop shadow; character text uses darker shades of its class
hue for contrast, while sidebar/dropdown/chat colors stay native. Section headings
on dark panels have an explicit light gold color. Dropdown widths include their
native end caps, text is left-aligned, and captions hide with their controls.
Compact navigation uses the native quest-title
highlight, and local views use `TabSystemButtonArtTemplate` with its selected-state
mixin and top-tab orientation. Activity charts include numeric gridlines and
date labels; most-crafted summaries use the recipe's artwork.

Recipe Detail belongs to the Recipes section: the primary Recipes entry stays
selected whether opened from the catalogue or a pin. A matching pin retains its
existing current-entry highlight without replacing the primary selection.

| Destination | Presentation and behavior |
| --- | --- |
| Overview | Period, character, and profession filters; craft activity bars; crafts, output, concentration, Multicraft, recorded Resourcefulness proc rate over all selected crafts, known returned material units, and most-crafted recipe. No factual craft list. |
| Logbook | Period/character/profession filters plus a multi-checkbox craft-visibility menu above a newest-first ledger. Show crafts from unknown recipes is disabled by default and applies to craft-history lists; enabling it includes unattributed crafts. Show hidden recipes includes hidden recipes in Logbook only. Recipe, Result, Character, Profession, Qty, Highlights. Exact timestamps remain in row tooltips. |
| Recipes | Contextual filters, search/clear controls and most-crafted default sorting. Rich recipe rows include compact independent Pin/Unpin and Hide/Show actions and always include hidden recipes within the selected filters. |
| Reagents | Parchment catalogue with item/quality cells, professions, recipe counts, per-item inputs and Ignore/Restore actions; Show ignored reveals excluded rows. Supported Retail Returned/Saved share columns retain same-craft matched ratios or a dash; Forever shows expected requirements instead. Item IDs live in native item tooltips, not row subtitles. |
| Character | Neutral helmet and class-colored identity, up to two icon-only profession links, summary, Overview and Craft History tabs. No profession labels or empty-slot placeholders; names are in tooltips. |
| Profession | Profession identity, summary, Overview and Craft History tabs. Full-width most-crafted table rather than a long page containing history underneath. |
| Recipe Detail | Identity, pin control, filters, summary, then attached Overview, Statistics, Craft History and Reagents tabs. |
| Reagent | First-class identity page with filters, summary, Overview, Used in Recipes and Craft History tabs. Ignore classification is synchronized with catalogue and Recipe reagent checkboxes. |
| Settings | Craft-history count, addon version, and Keep craft history (days). Saving applies pruning at the next startup. Read-only unknown-recipe analysis is separate from explicit recipe-output discovery; discovery stores verified relationships and refreshes the analysis without repairing crafts. Unique matches require confirmation before repair. Purge Logbook DB is separately confirmed and does not clear Tracer data. |

All entity pages follow Header, Filters, Summary, Tabs. Headers and filters stay
fixed; lists scroll inside bounded regions. Recipe Statistics has a bounded local
overflow region at short heights, not a whole-page scrollbar. Tabs share a native
border/backdrop with the content they control.

Summary metrics share one compact row, normally 80 UI units high, with light
separators and extra width for the most-crafted recipe. Reagents uses a shorter
60-unit row with bounded metric widths. Recovered space goes to charts and lists.
Most crafted remains clickable without a stretched glowing highlight. When its
latest crafted item is available, hover shows that item's native game tooltip.

Recipe Statistics includes total crafts/output/concentration, output per craft,
concentration per craft, net concentration, Multicraft proc rate/bonus/output share,
overall and Useful Resourcefulness rates over the same selected craft population,
returned material units, per-item matched savings and its sample count, and
Ingenuity rate/refund. Useful counts distinct durable return-set crafts containing
at least one non-ignored material. Both rates use the total craft count; the useful
numerator cannot exceed the overall proc numerator.
The three mechanics have peer headings. Summary tiles remain visible above every
tab; Ingenuity includes its proc percentage. Missing denominators leave a dash,
with a specific missing-result explanation when a rate cannot be calculated.

Recipe Overview defaults to the same 30-day period as Overview/Character/Profession.
Preset and custom graph bounds match the selected interval even when empty; All
time remains an explicit option. The Multicraft summary shows both proc percentage
and additional output as a percentage of total output, when measured.

For recipes with multiple quality levels, Overview includes an output-by-quality
table grouped by captured quality and output item ID. A worker processes at most
100 crafts per frame and restarts on filter/recipe changes. Unknown quality stays
separate. The table never fabricates a historical distribution: detailed craft
pruning can leave the durable total output intact while losing quality evidence.
The UI states how many crafts have a usable quantity/quality and the exact split
is also accessible from the Total output tooltip. Capture/storage are unchanged.

The shared craft table omits columns made redundant by its context. Recipe history
omits Recipe and Profession; Character history omits Character; Profession history
omits Profession. Result combines item and native quality artwork. Concentration,
Multicraft, Resourcefulness and Ingenuity all belong in icon-only Highlights,
even with only one proc; amounts remain in icon tooltips. When is a narrow two-line
local date/time outside Logbook; exact timestamps are always in craft-row tooltips.
Result/reagent item cells show `GameTooltip:SetItemByID` with a safe name fallback
when native item tooltip support is unavailable. Item hover preserves row clicks.

Most-crafted and catalogue recipe tables use the same rich component: Recipe,
Latest result, Crafts, Items, Multicraft, Resourcefulness, Ingenuity. Resourcefulness
is the count of saved result records with a known positive Resourcefulness return,
divided by all recorded crafts in the selection. Missing/unclear outcomes mean no
recorded proc for this display only; Core facts remain unchanged. This recorded
rate is not a claim about the true probability. A true zero is shown when no
positive proc was recorded; an empty selection is a dash. Small table samples show
a compact craft count, and tooltips give the numerator and total-craft denominator.
Overview, Character, and Profession summaries show the rate and the
positive-result numerator in the subtitle when space permits. Narrow Character
cards use a compact `procs / crafts` form and a shortened `Proc rate` heading
(`Proc` at very narrow widths); the tooltip names Resourcefulness and gives the
full counts. Useful Resourcefulness counts distinct durable return-set crafts
containing at least one non-ignored item and divides by the same total craft
population. Changing Ignore preferences affects only that useful numerator, not
overall Resourcefulness or Core facts. A return set contributes only when its
item identities can be classified against Ignore preferences; unclear membership
is not guessed. The result is
the latest available craft result for that selection, not an inferred quality
distribution. Rows and the Overview most-crafted tile open Recipe Detail.
Measured-zero Multicraft and Ingenuity cells are empty rather than `0.0%`.
Their exact zero/sample evidence is still in row tooltips; missing results are
not turned into measured zero.

Characters' two slots use `GetProfessions(characterKey)` across all available
history, independent of the period and profession activity filters. Only primary
professions occupy these slots, in the API's stable skill-line ID order. If
history spans profession changes, the first two appear; this is not an assertion
about currently learned professions. Slots do not show period-based craft counts.
All recorded professions remain available through filters and the account
sidebar. No remote-character portrait, race, level, or faction is invented.
When multiple professions have activity in the selected character population,
Crafts and Output replace their single numbers with per-profession lines, for
example `Alchemy: 55` and `Tailoring: 47`. Output uses the same selected population
and keeps absent quantities as dashes, with incomplete quantities explained in
tooltips. Single-profession selections return to one number. There is no separate
Crafts by profession line. Historical selections with more than three active
professions expand the summary just enough to fit the lines, keeping tabs bounded.
This is independent of the two primary-profession header icons. The Recipe output
quality table remains available without the redundant By quality below label.

Page filters and scroll positions are independent for the session. Character,
profession, and recipe destinations remember their own state when switching
identities; recipe-local views, reagent tables, and factual-history position
are included. Ordinary navigation does not discard loaded history. New data marks
cached pages stale and reloads lists in bounded batches while retaining position.
Profession metadata events refresh safely on the next frame. Page selections are
session state, not reload-persistent preferences.
When a committed craft has no established recipe identity, its chat notification
shows the recipe as Unknown. The first such craft in a UI session, or the first
craft recorded under ownership quarantine, also opens a dialog explaining it.
After a recipe identity failure, the dialog says attribution will be retried
after a reload. After quarantine, it says the character's crafts are recorded
without verified details until a reload. **Reload now** reloads the UI, and
**Later** dismisses it. Without the popup API, a one-time reminder is added to
the chat line instead.

## Global Reagents catalogue

Reagents is a top-level sibling directly after Recipes, separate from Recipe
Detail's contextual Reagents view. Both use the standard parchment table. Clicking
a reagent opens the standalone Reagent page; Recipes and craft inspection can
navigate there too, and its recipe/craft lists link back into those workflows.
The first cell contains only item name and quality artwork. Item IDs are available
in native item tooltips; identical names and distinct quality IDs never merge.
Numeric columns are bounded, with useful profession/recipe associations beside
them. Missing artwork uses the question-mark fallback; quality is not invented.

Reagent icons and quality atlases use a UI-session-only cache keyed by item ID.
Resolved fields are reused across rerenders, filters, sorting, paging and
navigation. Missing fields stay unresolved without polling or retrying on every
render. A successful `GET_ITEM_INFO_RECEIVED` retries only the matching cached
item's missing fields; `TRADE_SKILL_LIST_UPDATE` retries unresolved quality
atlases when profession data updates. API errors retain safe fallbacks. Events
repaint matching reagent cells, including mounted cells on a hidden page.
Resolved names repaint mounted item cells/tables and matching reagent headings,
without invalidating the production window or restarting its data queries.
Applied reagent name searches alone debounce metadata bursts for 200 milliseconds
before rebuilding matches, preserving their selection/filter/scroll state.
Hidden searches refresh on reopening. The cache is never
persisted or stored in Core, and contains no craft totals or trivial preferences.

Filters include Period (All time by default), contextual Character/Profession,
Show ignored, and literal case-insensitive name search. Search has
explicit search/clear buttons and Enter support, plus a short debounce. The typed
term does not change a paging query until applied. Name is the default reagent
sort; Most required, Most returned and Recipe count sort the full selection before
40-row lazy paging. Recipe catalogue defaults to Most crafted. Filters, rows and
scroll offsets survive navigation. No user-facing Prev/Next controls remain.

Header totals cover the complete filtered selection, not just loaded rows. The
Reagent page shows identity/professions, gross recorded allocated input and
known returned quantities, durable craft and recipe counts, matched saved share
with its matched craft count, recent crafters, recipe uses and craft history.
Input quantity is observed allocation, not recipe requirement or net consumed.
Headline totals and saved share come from `GetReagentSummaries`; the usage worker reads
retained craft details only for chart/history drill-down, at most 100 crafts per frame.
Changing the selection
replaces pending calculations. Histories and recipe uses render 40 rows at a time.
Metadata events repaint item artwork; newly resolved names refresh applied display-name
search without changing factual quantities.

The two-color chart compares **recorded input quantities and returns on retained
craft details**, shown as Input and Returned, with at most 60 buckets and quantity/date
tooltips. These chart points and craft-by-craft recipe uses are retained-detail
views, not lifetime totals. The Saved column uses only Core's per-item matched
returned and input quantities from the same crafts; unavailable matched samples
stay unavailable. Independent gross return and input totals are never divided together.
Duplicate input slots of one item are consolidated by Core before matched savings
are measured. Missing quantities never become zero. Pruned detail leaves durable
catalogue totals and matched savings intact without reconstructing craft histories.
Reagent Detail states how many available craft rows supply chart quantities and
return results; that retained-detail coverage is separate from its saved-share
sample, which uses the selected durable item-level comparisons.

Input sums gross observed allocations. Its coverage flag means every craft in the
selected population has a complete input snapshot; otherwise the input total may
be higher. Core's `allocationUnknownCount` counts crafts in the associated recipe
population that lack complete input snapshots, while `returnUnknownCount` counts
associated crafts without an authoritative return outcome. Neither counter proves
that this particular reagent was missing on each craft. The row tooltip therefore
uses one muted coverage note and does not show these broad counts as item-specific.
Returned sums known positive returns from supported cohorts; zero appears only
when return coverage is complete. Saved share uses Core's same-item input and
authoritative return quantities from matched crafts; independent gross totals are
never divided together. A valid matched saved share remains available when broader
coverage is incomplete. The Reagents row tooltip focuses on Input, Returned and
Saved share, with a concise explanation of incomplete or insufficient data. It
omits professions, recipe counts, Ignore state and generic quality caveats already
available elsewhere. The item title is bounded, notes are kept short, and the
shared tooltip is screen-clamped. There is no cross-material savings percentage.
Recipe/profession associations describe recorded uses, not all game recipes
capable of using the item.

Ignore reagent / Restore reagent is editable on the standalone Reagent page,
Reagents catalogue and Recipe Reagents tab. All three use the existing item-wide
`ArtisanLogbookUISettings.trivialReagents` preference through the UI management
boundary. Ignored rows are excluded by default; Show ignored reveals and visually
marks them so they can be restored. Included/ignored counts explain the selection.
This changes reagent-focused lists, aggregate units and useful-savings rankings,
not recorded quantities, craft counts or factual Resourcefulness evidence.
Craft inspection always retains complete ingredients, even for ignored items.
Existing Retail useful-proc semantics and the legacy preference key remain compatible.
Filtering happens before pagination via generic included/excluded item IDs passed
to Core; Core's factual queries do not know about UI classification.

This page contains no TSM, inventory, valuation, or Warband Bank integration.

## Pinned recipes

Up to five new recipes can be pinned from the Recipes list or Recipe Detail.
Legacy stores with more than five pins remain fully visible and individually
unpinnable; adding is blocked until fewer than five remain. A toggle changes only
its selected entry and never rebuilds or truncates unrelated legacy preferences.
Compact list icons have state-specific tooltips and do not propagate row clicks.
Pins are sorted
alphabetically by name, with recipe ID as a deterministic tie-breaker; there is
no manual ordering. A sixth pin is rejected without replacing an existing pin.
Pins use `ArtisanLogbookUISettings.pinnedRecipes`, keyed by recipe ID, with a small
copy of known display metadata. They survive reload, pruning, and Core history
clear. Sidebar navigation is independent of catalogue filters and still works
when factual detail has expired. Newly committed metadata can refresh a pin.

## Hidden recipes

Hide from lists is a UI-only preference stored as positive recipe IDs in
`ArtisanLogbookUISettings.hiddenRecipes`. Unlike pins, hidden recipes have no
five-entry limit. The Recipes catalogue always lists hidden recipes under the
current period/search/character/profession filters, so its Show action can
restore them. Recipe Detail uses matching Hide recipe / Show recipe and Pin recipe /
Unpin recipe buttons, with equal widths and an 8-unit gap. Its visibility button
stays synchronized with the catalogue icon; hiding and pinning are independent.

Hidden recipes are omitted from most-crafted tables and the most-crafted tile,
and from Logbook, Character, Profession, Recipe and Reagent craft histories.
Reagent recipe-use lists also omit them. The active page refreshes immediately;
cached entity pages are invalidated, including per-identity history state.
Pins still work, hidden recipes remain inspectable via their catalogue/detail
pages, and hiding does not delete or rewrite crafts or change aggregate totals,
charts, reagent quantities, capture, migrations or Core API results. If every
recipe is hidden, the summary says No visible recipes rather than claiming no
crafts occurred.
Empty most-crafted tables say `No recipes in this period (N hidden)` when recipes
in the current population are hidden. N counts recipes, not crafts or all saved
hidden preferences. Periods with no matching activity omit the hidden suffix.

Filtering occurs in UI after bounded Core pages are fetched. An entirely hidden
page schedules continuation on the next frame, one page per worker update, so
later visible crafts remain reachable and no unbounded synchronous scan is
introduced. List scroll restoration and the existing in-place enrichment remain
intact. Core never reads the hidden preference and has no new hide API/filter.

## Craft Detail modal

Only individual crafts open modally. A full-screen dimmed shade blocks underlying
interaction; the originating page stays mounted with its selected filters, local
view, loaded rows, and scroll offsets. Close or the native X returns to that
exact page without rebuilding its list. A single Escape registration closes the
modal first; a second Escape closes the journal. Closing the main window also
cleans up the shade and modal.

A consistent dark inset surface is used by all three Craft Detail tabs; other
TabbedContent views retain their existing parchment treatment.

A compact identity header keeps the crafted item, profession, class-colored
character, timestamp, and known craft type visible. Below it, **Result**,
**Ingredients**, and **Configuration** are peer tabs. Each owns a fixed viewport;
long ingredient/configuration lists scroll inside that tab. Opening another craft
resets all three views and their scroll positions, while switching tabs hides the
other views rather than leaving content behind the selected panel.

**Result** leads with output quantity, then quality when the recipe supports it,
concentration spent, Multicraft, Ingenuity, and Resourcefulness. Known zeroes use
natural wording (for example "No bonus items" and "Not triggered"); unavailable
values use a dash with a contextual tooltip. Known partial Resourcefulness
returns remain visible without claiming that unobserved returns were zero.

**Ingredients** shows `Material | Required | Returned | Net used`. Input and
return facts remain independent: a known return can be shown when its required
quantity is unknown, while net usage is calculated only when complete input and
authoritative complete return measurements are available. A dash is unknown;
zero is shown only when zero is supported by the recorded evidence. Positive
returns are lightly highlighted. Partial input/return coverage gets one muted
explanation inside this tab, not above the tabs. Quality-family rows retain the
plain reagent name and recipe total when the used quality is unknown. Item rows
use native item names, icons, and tooltips; clicking a concrete material closes
the modal and opens its Reagent page. Logbook Highlights use the same returned
material wording.

**Configuration** groups crafting stats, profession equipment, and buffs/finishing
reagents. Effective skill and difficulty are totaled only when both additive
components are available; reported percentages are rounded for display only.
Equipment uses friendly tool/accessory labels and resolved item names/icons;
instance GUIDs remain in Core, not the normal UI. Supported-phial coverage says
that only the checked phials were checked, never that no other crafting buffs
exist. Historical or otherwise unavailable configuration gets one concise empty
state rather than a grid of missing values. Request-time and craft-start scope
remain separate observations, with a small note that neither certifies the
completion-time setup; details are available by tooltip.

Net material quantities and visible labels are presentation only. They do not
modify Core measurements, infer missing values, or add gold/economic valuation.

### In-game verification

- Open Result, Ingredients, and Configuration in sequence, repeat the sequence,
  and confirm only the selected tab's content is visible.
- Keep the modal open while opening a second craft, then reopen the first. Check
  that the header, outcome, material rows, configuration, and each scroll offset
  match the currently selected craft.
- Inspect a historical craft with returned materials but no required amounts;
  confirm returns remain visible, required/net remain unknown, and the partial
  explanation appears only in Ingredients.
- Inspect a craft with complete inputs and complete returns (including a known
  zero return); confirm net used and zero values are shown accurately.
- Inspect a batch-unobserved/changed configuration and a request-only snapshot;
  confirm the scope note is concise and no value is presented as completion-time
  verification.
- Repeat at UI scales 0.64, 0.8, and 1.0 on 1280x720 and a smaller viewport.
  Check tab borders, scrollbars, long names, item tooltips, and frame clipping.

## Recipe and craft hover previews

The two images on issue #35 inform the grouped native `GameTooltip` layout:
gold titles and section headings, TSM-like light-blue labels, aligned label/value
rows, white ordinary values and contextual text, green observed positive outcomes,
and amber partial coverage. Gray is reserved for muted negatives and unavailable
data. Character names use their recorded class colors when class data is known.
Observed negatives say `No proc`; missing craft measurements say `Not recorded`.
Unavailable aggregate measurements say `Not available`, never a guessed zero.

Recipe rows, pinned recipe navigation, most-crafted tiles, recipe titles and
the non-item area of output-quality rows share the recipe preview. Period,
character and profession scope is applied to public API queries. A compact
period/character line describes the selection; profession is omitted from scope
when the recipe subtitle already identifies it, unless the selection differs.
Single-day ranges collapse to one date; cross-year ranges keep both years.
Character counts use durable daily history; missing identities are marked as
known-only counts. Last-crafted timestamps are explicitly retained-detail
timestamps, with a UTC last-craft-day fallback after details are pruned.
Multicraft and Ingenuity frequencies use their observed populations.
Resourcefulness uses only the authoritative cohort, with numerator/denominator
beside its rate (for example `31.8% (7/22)`). At most one short amber note gives
coverage and additional unverified positives (for example
`22/98 authoritative; +21 unverified procs`). Without an authoritative population,
known positives are evidence only, never a rate.
Extra output is an absolute measured bonus, not an unsupported base-output
percentage. Existing informational/statistics controls remain unchanged.

Craft rows, non-item Highlights and craft titles share a compact factual preview.
It shows the local timestamp, character/profession, output, quality, concentration
and procs. The output-name row is omitted only when its known name equals the
recipe title; produced quantity is always shown, and different or unknown output
identities remain explicit. Multicraft bonuses and applied Ingenuity refund
amounts remain visible. At most two returned materials are listed, with a remaining-item count
and an incomplete-return note where appropriate. No full ingredient table is
duplicated. Each public craft is one recorded result: different output records
from prospecting/crushing remain separate, never a fabricated combined output.

Concrete output/reagent/returned-item cells and output icons retain Blizzard's
native item tooltip, with a name fallback if item display fails. Item children
take precedence over parent summaries and continue propagating row clicks.
Owner-aware deferred leave handling restores a still-hovered parent; row reuse,
scrolling, hiding and refreshing clear owned stale content. Names are bounded
using the shared UTF-8-aware elision helper, and titles/subtitles allow native
wrapping. The presenter keeps normal WoW `ANCHOR_RIGHT` placement and explicitly
enables screen clamping, without custom positioning or scale overrides. Tooltip
content contains no nested interactive item targets.

In-game validation remains required: move repeatedly between row text, output
cells and Highlights, then between sibling items and outside the window. Verify
no flicker/stale tooltip on filtering, scrolling, modal close and window hide;
verify item quality/effects and click navigation. Inspect long names at the
smallest journal/UI scale, missing dimensions, legacy partial data, and multiple
output result rows. The four 2026-10-13 in-game screenshots guided the compact
scope, Resourcefulness note and duplicate-output refinements; validate the new
layout at each screen edge and at small UI scales. Mocks verify native anchor
and clamping calls, not actual geometry. They cannot validate font metrics, hit-testing,
asynchronous item loading, screen clamping, strata or taint.

## Measurements and bounds

- Every period control shares Today, 7/30/60/90/365 days and Custom dates. Recipe,
  Recipes and reagent pages also offer All time where their query supports it.
  Custom bounds are UTC `YYYY-MM-DD`; through is inclusive. Invalid input keeps
  the last valid query. Craft timestamps use the game's local display.
- `UI.Number` formats quantities with k/M/B and at most one decimal; percentages
  use one decimal. Summary and table amounts use ordinary numbers with exact
  quantities and missing-data caveats in tooltips. A dash denotes unavailable,
  never measured zero. Internal IDs are not abbreviated.
- FilterBar caps dropdowns at 176 UI units and wraps controls into aligned rows.
  Search, dropdown and custom-date controls share baseline/spacing conventions.
  Recipes sizes its four selectors and search together to fit on one line even
  at the minimum journal width. Search/Clear use matching native button frames.
- Multicraft shows absolute bonus output and its percentage of **total produced
  output**, never craft count. The percentage is omitted unless both quantities
  are observed for every selected craft and the denominator is positive.
- Ingenuity uses applied proc/refund semantics from #21, not raw refund values
  on false-proc records. Partial outcomes do not become measured zero.
- Resourcefulness presentation uses Core's positive-result count over total
  recorded crafts. Missing or unclear outcomes do not enter the UI numerator; this
  display convention does not change Core's authoritative/complete/raw populations
  or stored facts. Core's authoritative cohort remains the correct choice for an
  unbiased probability analysis; the gameplay-facing rate is a recorded-proc
  frequency. Useful Resourcefulness is counted from distinct durable return sets
  and uses the same craft denominator. Current capture suspension is shown only
  when Management.Status reports it; it adds no recovery control.
- Per-item saved shares use Core's same-craft matched returned and required
  quantities. A missing matched denominator is Unavailable, not zero. Required is
  gross input, not net consumption; craft detail displays item facts and input
  evidence without an aggregate material percentage.
- Unknown/partial Resourcefulness results retain #21's semantics. Useful
  Resourcefulness counts durable positive return sets with classifiable
  non-ignored items over the selected craft population; incomplete membership is
  not guessed and can make this count conservative after detail pruning. Missing
  result facts never become negative observations. Trivial preferences only
  change UI interpretation and never rewrite facts or aggregates.
- Charts render at most 60 date groups with daily/multi-day buckets. Daily-only
  data for Today renders a concise dated total, never invented hourly activity or
  a full-width bar. Bar widths are capped; reagent pairs stay close within a day
  with wider gaps between days. Chart scales and labels use shared formatting.
  Population charts use bounded daily series; recipes use the bounded outcome API.
- Return-quantity workers process one outcome query or one 100-item page per
  render frame. Non-trivial classification processes 100 sets/crafts per frame;
  recipe outcome/result enrichment advances one recipe per frame. All large
  history/catalogue/returned-item/recipe-use lists render 40 rows per load. No
  heavyweight UI framework or external service is introduced.

## Visual references and deviations

The primary visual
reference is the [latest four-view Recipe Detail mockup](https://github.com/Kralizek/ArtisanLogbook/issues/22#issuecomment-6012538079).
The [earlier six-screen mockup](https://github.com/Kralizek/ArtisanLogbook/issues/22#issuecomment-6012436186)
supplies context for the other pages and Craft Detail.

The [Reagents mockup](https://github.com/Kralizek/ArtisanLogbook/issues/22#issuecomment-6017262856)
informed earlier versions. The [third-round review](https://github.com/Kralizek/ArtisanLogbook/pull/23#issuecomment-6024413086)
and consolidated design-system review supersede its master/detail split, page
scrolling and inconsistent table/filter conventions. The 2026-10-09 follow-up
restores convenient inline Ignore checkboxes while retaining the standalone page.

[JourneyTracker](https://github.com/skittlenicks/JourneyTracker/blob/main/JourneyTracker/JourneyTrackerUI.lua)
informs the native composition: opaque parchment base plus achievement artwork,
shadow-free ink and quest-title selection highlights. Its layout/code is not
vendored. Tab compatibility was checked against Blizzard's current shared
`TabSystemTemplates.xml` / `TabSystemTemplates.lua`; mocks alone cannot establish
that an assumed legacy template exists in the client.

The implementation follows the sidebar/parchment proportions, ledger density,
local recipe views, and native item artwork, but deliberately differs where the
illustrations exceed recorded facts:

- No invented quality distributions, donut charts, quality filter, acquisition
  source, current character level/race/faction, or profession skill progress.
  Those distributions and fields are not exposed by the durable public APIs.
- No "different crafters" tile. Its space is used for production/refund and
  returned-material information. Mockup percentages based on output for reagent
  returns are not reproduced.
- Pins remain alphabetical despite the illustrated manual-looking order. Pinning
  is on Recipe Detail rather than a separate catalogue-row control.
- Native controls and textures replace the generated ornate border work. Dense
  outcome indicators are always icons with full tooltips, even for a single proc.
- Headers, filters and summaries stay fixed. Tables and the statistics overflow
  region scroll locally; the whole content pane does not. The journal scales down
  to fit smaller UI parents. There is no free-form resizer.
- All large lists use lazy internal scrolling. One captured output identity is
  shown per craft fact; additional resulting items are not synthesized.

## In-game acceptance checklist

The third screenshot round is the baseline for this redesign, not visual proof of
the redesigned screens. Automated tests cover state, bounded rendering and frame
geometry at short/tall sizes. A fresh live capture is required for every destination.

The full matrix below is **not yet performed**. Lua mocks cover state and data semantics,
not Blizzard asset rendering, font metrics, hit-testing, strata, or taint. There
is no WoW client in the development container. Capture actual screenshots of all
pages and the modal while performing this checklist.

- [ ] Open with `/al`, `/artisanlogbook`, and minimap; drag the minimap icon,
  reload, and confirm its location. With Tracer explicitly enabled, disable the
  UI addon and check that `/al_trace` remains available.
- [ ] Check 1280x720, 1920x1080, and 2560x1440 at 0.64, 0.8, and 1.0 UI scales.
  Inspect parchment, text contrast, dropdown labels, graph bars, native borders,
  and access to all controls without overlaps/clipped labels.
- [ ] Confirm parchment covers the entire viewport and all scrolled rows; inspect
  attached-tab selected states, shared table contrast, numeric scales and dates.
- [ ] Drag/raise the journal beside Blizzard profession windows and other addons.
  Verify the modal is above its shade, the shade blocks the page, tooltips and
  dropdowns remain usable, and closing leaves no invisible input blocker.
- [ ] Test many characters/professions and very long names. Scroll the sidebar to
  its last entry; Settings must remain accessible. Inspect selected/hover states,
  full-name tooltips, class colors, and missing metadata fallbacks.
- [ ] Test an empty account, an empty filtered population, no pins, and five pins.
  Pin/unpin from the Recipes list and Recipe Detail, reject a sixth, change catalogue filters, navigate
  directly from a pin, reload, and verify alphabetical order and persistence.
- [ ] Hide/unhide recipes from catalogue and Detail. Recipes must keep listing
  them; list/detail actions synchronize without opening the row. Verify every ranked/history list, hide all,
  hidden-only pages before a visible craft, switching cached identities, pins,
  reload, and more than five hidden recipes. Totals and saved Core facts stay fixed.
- [ ] Overview must have no craft list. Verify all filters, graph and totals,
  including complete, zero, unknown, and partial Multicraft/Resourcefulness data.
- [ ] Logbook must have no graph. Inspect Result item/quality and Highlights for
  concentration, Multicraft, Ingenuity and returned reagents, including narrow
  layouts. Load more than 40 rows; verify full tooltips and the end/empty states.
  Verify the 60-day range, no When column, exact timestamp tooltip, and native
  item tooltip over the Result cell without blocking the craft-row click.
- [ ] Verify catalogue default most-crafted sort, profession sort and name sort
  across multiple pages. Search for a recipe beyond the first 40 rows; change
  search while paging and return from Recipe Detail to the preserved selection.
  Recipes must remain selected throughout Recipe Detail, including pin navigation,
  pin/unpin changes, local recipe views, and Craft Detail modal return.
- [ ] Open the top-level Reagents destination directly after Recipes. Test no
  reagents, one reagent, identical names with different item/quality IDs, missing
  metadata, long names, multiple professions and more than 40 rows. Check identity,
  quality artwork, tooltips and row navigation at every UI scale.
- [ ] With uncached item metadata, verify fallback artwork initially, then live
  icon/quality enrichment after item info or profession metadata arrives. Filters,
  scroll and row quantities must not reset; repeat while Reagents is hidden and
  then return. Reload starts a fresh display cache without changing saved settings.
- [ ] Exercise every Reagents filter/sort across multiple pages, including search
  while scrolling. Navigate away/back and verify filters, rows and offset persist.
  Confirm allocations/returns display unknown and partial evidence honestly.
- [ ] Open different Reagent pages while usage loads; verify the final chart,
  recipes and history belong to the current item. Exercise shared custom periods,
  all tabs, navigation back, list restoration, incomplete rates and pruning.
- [ ] Toggle Ignore reagent on list, recipe and Reagent pages. Verify immediate
  included totals/useful-savings recalculation, unchanged craft ingredients and factual
  Resourcefulness rate, Show ignored/Restore, and item-wide state. Reload to verify persistence.
  Prune a copy of history and verify durable returns remain without inventing
  missing allocation totals. Compare with the attached Reagents mockup.
- [ ] Visit characters with 0, 1 and 2 recorded primary professions, including
  secondary professions and historical profession changes. There must never be
  more than two primary slots or an invented portrait. Test per-character filters.
  Switch periods where one profession has no crafts, then an empty period: the
  slots stay unchanged while the chart, totals, and most-crafted recipes update.
- [ ] Visit professions across characters; verify graph, aggregate figures, top
  recipes and recent crafts. Navigate to recipes and back without losing state.
- [ ] Inspect every Recipe Detail view. Test All time, Today, 7/30/90/365 days,
  individual characters, valid custom dates, leap days and invalid dates. Switch
  recipes and return; selected view, filters and list/material positions persist.
  Verify the shared 30-day default, empty/preset/custom graph bounds, both
  Multicraft percentages, captured output-quality splits, unknown quality and
  explicit missing-quality coverage after pruning.
- [ ] Open Craft Detail from Logbook, Profession and Recipe History after scrolling.
  Inspect every outcome, multiple individual returns and the resulting item.
  Close with Close, X and Escape; verify the exact originating view and offsets.
  A second Escape closes the journal. Closing the journal while modal must clean up.
- [ ] Toggle Ignore from catalogue and Recipe reagent rows as well as the entity
  page; controls synchronize, filters may remove ignored rows, and quantities stay
  unchanged. Recipe and Craft Detail reagent names open Reagent pages; returning
  preserves filters and list positions. Craft Detail remains inspection-only.
- [ ] Craft while the journal is open, including while a modal covers a scrolled
  list. Verify safe sidebar refresh, delayed metadata enrichment, and updates on
  subsequent navigation without lost filters or fabricated values.
- [ ] Change retention and reload/prune a copy of history. Durable totals, returned
  quantities and pins survive; expired factual crafts are not reconstructed. Clear
  Core history through confirmed Core management and verify UI preferences survive.

The pre-#21 migration replay caveat remains unchanged: the previously supplied
untouched SavedVariables was content-audited, not fully replayed through
`Ledger.New`. Its denominator differs from the later screenshot. Full replay,
reload idempotence, pruning, and repair checks on a **copy** of that untouched
file remain outstanding; this UI redesign does not change migration rules.

## Automated validation

From the repository root, run `bash src/addon/scripts/package.sh`. It runs all
trace, probe, adapter, ledger, API and addon integration tests, stages all three
addons, checks TOC/dependency/SavedVariables boundaries, builds the three
individual archives and the bundle, and checks their
contents and integrity. For the focused UI suite:

```sh
lua5.1 src/addon/tests/addon_test.lua src/addon/src/ArtisanLogbook_Core src/addon/src/ArtisanLogbook
```

Navigation tests cover independent filters, entity/recipe view state, lazy pages,
modal return and Escape, zero/one/two profession slots, pins/limits/persistence,
and outcome coverage. API tests exercise global profession ordering across page
boundaries and after retention. These are behavioral tests, not visual approval.