# Public Lua API

This document defines the stable, read-only Lua API introduced by issue #5.
It is the consumer contract for the production UI and other addons. It is
separate from the SavedVariables persistence schema documented in
[storage-ledger.md](storage.md) and from any future portable AL1 export.

## API v1

The additive context/configuration filters, detached craft projections and
`GetRecipeConfigurations` query are specified in
[Crafting observations: Public API](crafting-observations.md#public-api).
Every measurement retains independent coverage; a quote is not a completed
operation's effective-stat report. Existing daily-series granularity is unchanged.
All successfully observed configurations are retained without admission quotas.
Configuration keys identify persisted observation populations, not globally unique
condition hashes. Equivalent conditions may have distinct keys after numeric
save/reload round-trips. Existing keys and key-specific filter populations are
preserved; unfiltered queries add their contributions once each.
New captures compare stat `ratingPct` and `bonusRatingPct` at two decimal places
on the 0-100 scale for identity only. Projections retain the original stored
measurements; other numbers and identifiers are not rounded.
Configuration keys identify observed condition fields only, independently of
`context` and `configurationObservation` (scope/coverage/provenance). Shared partial
values are not proof of identical full configurations. Keys remain stable through
pruning and orphan collection; paging does not limit retention. Configuration
summary rows keep context/evidence populations separate even when their keys match.
Queries can select `contextSource` and `configurationObservation` independently.

API version 1 remains stable. PR #43 adds schema 5 over target schema 4;
supported older persistence schemas migrate without changing API version.

UI and addon consumers use the global `ArtisanLogbookAPI`, not SavedVariables,
dimension rows, or the private Core addon namespace. `ArtisanLogbook_Core` is
load-on-demand ([lazy loading](lazy-loading.md)): `ArtisanLogbookAPI` and
`ArtisanLogbookManagement` do not exist until Core is activated by a profession
window, the logbook, the inspector or `ArtisanLogbookLoader.ActivateCore()`.
Use `ArtisanLogbookLoader.OnCoreReady(callback)` to run once Core is ready
without forcing activation. The API is loaded before Core's `ADDON_LOADED`;
queries become available after Core initializes. A load-on-demand consumer may
declare `## RequiredDeps: ArtisanLogbook_Core`; an always-loaded consumer
should not, since that loads Core at login. Consumers should check
`ArtisanLogbookAPI.GetVersion() == 1` before using this API. A different version
is incompatible; there is no version negotiation. This contract version is
independent of the Core addon's TOC version, persistence `schemaVersion`, and any future AL1
portable export. No portable export, general statistics or costing API is
implemented here. The production UI uses this read-only contract.

All calls use **dot syntax**, not colon syntax:

```lua
local version = ArtisanLogbookAPI.GetVersion() -- 1
local craft, reason = ArtisanLogbookAPI.GetCraft(id)
local page, reason = ArtisanLogbookAPI.GetCrafts(filter, options)
local sessions, reason = ArtisanLogbookAPI.GetSessions({ limit = 20 })
local session, reason = ArtisanLogbookAPI.GetSession(id)
local series, reason = ArtisanLogbookAPI.GetCraftSeries(filter, options)
local facets, reason = ArtisanLogbookAPI.GetFacets(filter, options)
local capabilities, reason = ArtisanLogbookAPI.GetCapabilities()
local recipes, reason = ArtisanLogbookAPI.GetRecipeSummaries({ limit = 50 })
local characters, reason = ArtisanLogbookAPI.GetCharacters()
local professions, reason = ArtisanLogbookAPI.GetProfessions(characterKey)
local outcomes, reason = ArtisanLogbookAPI.GetRecipeOutcomes(recipeId, filter, { buckets = 60 })
local sets, reason = ArtisanLogbookAPI.GetRecipeReturnSets(recipeId, filter, { limit = 50 })
local materials, reason = ArtisanLogbookAPI.GetRecipeReturnedReagents(recipeId, filter, { limit = 50 })
local statistics, reason = ArtisanLogbookAPI.GetRecipeReagentStatistics(recipeId, filter, { limit = 50 })
local requirements, reason = ArtisanLogbookAPI.GetRecipeReagentRequirements(recipeId, filter, { limit = 50 })
local unsubscribe, reason = ArtisanLogbookAPI.RegisterCallback("CRAFT_COMMITTED", function(craft)
  -- Refresh consumer state using the committed craft projection.
end)
```

Successful calls return the requested value; failures return `nil, reason`.
`GetCraft` returns `nil, "not-found"` for an absent/pruned positive local craft
ID, or `"invalid-id"` for a non-positive, fractional, non-finite, or non-numeric
ID. Data queries return `"not-ready"` before initialization or when the ledger
was refused. Capabilities require the adapter, independently of ledger loading.
Other errors are `"invalid-filter"`, `"invalid-options"`, `"invalid-cursor"`,
`"invalid-event"`, and `"invalid-callback"`. Correct a failed request rather than
retrying it as an unfiltered query.

### Projection shape and identities

Both craft queries and callback payloads use the same shape:

```lua
{
  id = 123, sessionId = 7, timestamp = 1800000000, -- local craft/session IDs; observed server timestamp
  character = { key = "...", name = "...", guid = "...", realm = realm },
  realm = realm,
  profession = profession,
  recipe = recipe,
  expansion = expansion, -- ONLY the attributed recipe's expansion
  outputItem = item,
  gameOperationId = 0,
  outputQuantity = 5, outputQuality = 0, outputItemLevel = 0,
  multicraftBonus = 0, concentrationSpent = 0, concentrationCurrencyId = 0,
  hasIngenuityProc = false, ingenuityRefund = 9,
  hasResourcefulnessProc = false, resourcefulnessComplete = true,
  outcomeSource = "native", quoteObserved = true, grossRequirementsComplete = true,
  materialsSavingsEligible = true,
  request = {
    id = 42, timestamp = 1800000000, recipe = recipe,
    requestedCount = 1, useConcentration = false,
    concentrationCost = 0, baseSkill = 10, baseDifficulty = 20, craftingQuality = 0,
    allocations = {
      { item = item, dataSlotIndex = 1, allocatedQuantity = 3, quality = 0,
        inputTotalComplete = true },
    },
    fixedReagents = {
      { item = fluxItem, dataSlotIndex = 2, requiredQuantity = 2, source = "schematic",
        inputTotalComplete = true },
    },
    requirements = {
      { dataSlotIndex = 3, candidateItems = { quality1, quality2, quality3 },
        requiredQuantity = 5, source = "schematic" },
    },
    grossRequirementsComplete = true,
    materialsSavingsEligible = true,
  },
  reagentRequirements = {
    { dataSlotIndex = 3, candidateItems = { quality1, quality2, quality3 },
      requiredQuantity = 5, source = "schematic" },
  },
  reagents = {
    { item = item, dataSlotIndex = 1, quality = 0,
      allocatedQuantity = 3, returnedQuantity = 0, inputTotalComplete = true, source = nil },
    { item = fluxItem, dataSlotIndex = 2, fixed = true,
      allocatedQuantity = 2, returnedQuantity = 0, inputTotalComplete = true },
  },
}
```

This is an illustrative shape, **not a set of defaults**. Fields without evidence
are absent (`nil`); observed zero/false survive unchanged. `id`, `timestamp`, and
the `reagents` array are always supplied. An empty reagent array means no
retained reagent facts, not proof of no reagent consumption. `request` is absent
without a correlated submission; `request.allocations` is absent without a
captured selection. No context, order/customer data, or source is fabricated.
Request quotes remain separate from observed result measurements.
Logical attempts add `attemptKind`, `outputs`, optional `lastObservedAt` and
`outputAmbiguous`. Each detached output has resolved `item`, `quantity`, optional
`quality`/`itemLevel`, `timestamp`, `measurements`, positive `returns`, optional
`legacyCraftId` and `quantityAmbiguous`. These are ordered observations, not extra
attempts. Repeated indistinguishable identities must not be summed as guaranteed
additional items. `outputQuantity` sums distinct observed outputs only while
unambiguous, with once-per-attempt coverage; uncertain quantities remain absent.
Single-item aliases are absent for multiple observations. Inputs/configuration
belong to the parent, not duplicated children. `CRAFT_COMMITTED` may publish an
updated existing ID when a sibling arrives; consumers refresh/upsert by ID.
`hasResourcefulnessProc` is present only when a return outcome was captured;
`resourcefulnessComplete` is true only when the callback's returned-item list was
complete and valid. A positive item fact can establish a proc even when the full
list is incomplete. These fields are factual; consumers should not treat missing
as a negative result.

`outcomeSource` records how schema-2-and-later capture classified the result
(absent for crafts captured before schema 2):

- `"native"`: a validated primary result whose complete return set is known.
  An absent or empty `resourcesReturned` is an authoritative **no return**;
  `hasResourcefulnessProc = false` and `resourcefulnessComplete = true`.
- `"partial"`: a primary result with a malformed, currency-only or otherwise
  unprovable list. Individually valid positive returns still set
  `hasResourcefulnessProc = true`; nothing else is claimed.
- `"unverified"`: a callback without affirmative supported call context and a
  valid operation/output payload, including salvage, unknown/cleared context,
  failed submission, ambiguous operations and `bonusCraft = true`. Only
  positive returns are recorded; no negative or complete set is claimed.

New input evidence comes from the actual submitted `CraftRecipe` selections,
never a cached quote. Blizzard submits full modified choices in manual mode but
only optional/finishing choices in automatic mode. Missing automatic basic choices
stay unknown. Fixed basic reagents such as Luminant Flux are absent from either
table. A Basic/Reagent slot may list several alternative item IDs and
`quantityRequired`; when that required schematic slot is unallocated in the
submitted table, Core stores the gross quantity and candidate family without
assigning quantity to any one quality. If actual submitted selections are
present, their item/slot/quantity are authoritative only when they reconcile to
the schematic. A validated primary additionally requires a supported call, nonambiguous
context, nonnegative integer operation ID, positive item ID and positive integer
output quantity and a positive operation ID not already observed in this runtime
session, except that a non-primary observation may be completed within the same
still-pending request. Its ID cannot move to a newer request.
Malformed/bonus callbacks do not inherit inputs or consume a pending
request. A correctly associated primary with a malformed return list can retain
complete inputs while its outcome remains partial.

Interrupted/replaced requests and transitions away from outstanding nonpersonal
calls (salvage, enchant, recraft and orders) leave new operation identity
uncertain. Known stale IDs cannot acquire the new request; unseen IDs in this
state are unverified/unowned and invalidate pending batch correlation. This guard
lasts until a new runtime session, not merely until another craft hook. Therefore
even the actual new craft can lose coverage after an uncertain transition. No
incorrect output relationship is learned from those callbacks. The ID registry
survives detail pruning in memory but is not persisted across runtime sessions;
reload/login ordering with in-flight callbacks remains a live-validation boundary.

Call-backed `CraftSalvage` results can carry recipe identity without a personal
request or authoritative outcome. Runtime correlation counts distinct operation
IDs against the submitted batch count; multiple outputs amend one persisted
attempt without consuming extra positions. Explicit retained attempts are indexed
by session/operation, supplemented by a 64-ID parent cache after pruning. This
bounds pruned-parent recovery, not batch size. Eviction retains the existing
session-long seen-ID rejection, so an evicted ID cannot acquire a new recipe.
Completing the submitted count retires outstanding salvage state; an unexpected
complete unseen result before the next submission quarantines future unseen
operations. Count-based completion assumes one distinct operation ID per counted
operation. An unseen external result first arriving during a clean new batch
cannot be distinguished from that batch's own result using the available payload;
quarantine does not guarantee rejection without an observable uncertain boundary.
Salvage results do not teach output-to-recipe
relationships or repair history. See the
[Recycling evidence and limitations](crafting-observations.md#recycling-build-70448-investigation).
The first attributable output per operation can carry partial `reagents`
allocations from the submitted target/schematic quantity and supplied selections.
They do not set input completeness or matched savings. A target-GUID operation
quote and independently observed equipment/buffs can populate `configuration`
with `configurationObservation.scope = "request"`: the batch submission snapshot,
not a fresh observation of every cast. Cached additional outputs can share that
configuration but never duplicate the allocations. Missing APIs retain explicit
unavailable coverage; no historical setup is reconstructed.
Nonpersonal outstanding context is runtime-only and independent of personal
requests. Closing or replacing it does not prove all callbacks have arrived.
Successful purge retains observed IDs but retires every old same-request
completion exception before numeric request IDs can be reused. Clear/pruning
retain their normal monotonic IDs and live same-request behavior.

The separate `ArtisanLogbookManagement.Status()` projection adds read-only
`operationOwnershipUncertain` and `authoritativeCaptureSuspended` booleans. The
latter is true for quarantine or ambiguous request/begin state. False is not a
per-callback eligibility guarantee. These detached diagnostics neither reset
quarantine nor change factual API version 1; no UI or recovery control is added.

- `quoteObserved = true`: the compatibility name for a correlated request with
  positive allocations (`request.allocations`), submitted selections for new
  captures and quote snapshots historically. It says nothing about other slots, so it
  is **partial** input evidence.
- `inputComplete = true`: every exact submitted/required item and quantity is
  reconciled to the recipe schematic. This does not verify bag consumption. The request
  also recorded the recipe schematic's fixed basic reagents
  (`request.fixedReagents`, copied to reagent rows with `fixed = true` and
  `allocatedQuantity` = the required quantity), the schematic accounted for every
  slot (`request.inputComplete = true`), and every positively returned item is
  among the submitted or fixed rows. Every required modified slot must have valid
  submitted items whose quantities exactly fill its requirement. Optional absence
  needs a readable dense submission; selected optional slots must also be filled.

  A projected reagent fact may also carry `inputTotalComplete`: true means the
  complete required total for this exact item is reconciled across its slots;
  false means a submitted quantity is retained but is not an exact savings basis.
  Missing means no per-item completeness evidence was captured. This is distinct
  from schematic-level `grossRequirementsComplete`.

- `grossRequirementsComplete = true`: the complete set of expected required
  quantities is known from the craft-time schematic. This is recipe expectation,
  not proof that submitted or consumed inputs matched it. `reagentRequirements`
  preserves schematic requirements that cannot safely be represented as
  reconciled per-item inputs. `candidateItems` contains one or more possibilities;
  with multiple qualities, the schematic quantity is not divided among them. A
  return of one quality does not prove that all required units used that quality.
- `materialsSavingsEligible = false`: an order's gross recipe requirements and
  returns may be reported, but the supplier/owner of ingredients is unknown. Such
  crafts never enter personal `Materials saved` matched quantities. This flag
  does not change Resourcefulness proc-rate populations.

- `requirementObservation = "result"`: requirements were sampled from a readable
  schematic when processing an ordinary unowned result whose output uniquely
  identifies the recipe. They are expectations, not a submitted allocation or a
  craft-time recipe-level snapshot. No request, exact input completeness, gross
  completeness or player ownership is implied. Missing this flag keeps the
  existing submission-capture semantics.
- `requestCorrelationReason`: an additive diagnostic on results for which a
  pending or uncertain request could not be owned. Values are
  `observed-operation`, `ownership-quarantine`, `conflicting-begin`,
  `ambiguous-context`, and `nonprimary-result`. Recipe recovery does not alter
  this reason or upgrade the Resourcefulness cohort.

A returned item outside the known inputs never changes the craft's outcome
(`hasResourcefulnessProc`, `outcomeSource`); it only prevents `inputComplete`.
Without `inputComplete`, quantities of unlisted inputs are unknown. Fixed
quantities come from `C_TradeSkillUI.GetRecipeSchematic` at submission and are
recorded only for single-item, required, visible, basic slots without variable
quantities. Missing/underfilled slots, sparse structures, conflicting identities,
variable/hidden/automatic slots and unreadable evidence leave the snapshot partial.
They are not yet verified
in game against actual bag consumption.
First-craft rewards (`firstCraftReward = true`) are child rewards of an attempt and
never appear as crafts.

Related objects have these allowlisted fields (each metadata field is optional):

| Object | Public fields |
| --- | --- |
| realm | `key`, `name`, `identityScope`, `projectId`, `regionId`, `gameRealmId` |
| character | `key`, `name`, `guid`, `classFile`, resolved `realm` |
| expansion | `key`, `name`, `chronologicalOrder` |
| profession | WoW `skillLineId`, `name`, resolved `expansion` |
| recipe | WoW recipe `id`, `name`, `maxQuality`, resolved `profession`, resolved `expansion` |
| item | WoW item `id`, `name`, resolved `expansion` |

Character/realm keys are **opaque, case-sensitive API identities**, stable within
this ledger, not names or dimension IDs. Store/pass them back unchanged; do not
parse them. Known runtime identities are scoped by project, region, and realm.
Unresolved identities remain session-scoped rather than guessing cross-session
equivalence. Earlier stored identities retain their original scope; absent
`identityScope` is unknown, not proof of runtime scope. Transfers, identity repair,
and cross-ledger cursor/key portability are not promised.

Profession uses explicit craft attribution when present, otherwise the
attributed recipe's profession. Unknown native identity is not replaced with
a surrogate ID. Expansion always follows `craft -> recipe -> expansion`, never
output/reagent items, profession, or the current client. Item expansion describes
the item itself. No catalog is synthesized for missing metadata.

`request.id` identifies a shared submission across batch results. Its allocations
and quotes are the shared request snapshot, not totals to multiply or combine
implicitly. Craft reagents retain allocation/return-only distinctions and
ambiguous return matching described below. A positive `ingenuityRefund` is not
an applied refund when `hasIngenuityProc` is false; the API does not derive a proc
or net concentration.

All returned tables are detached, including nested related objects, request
allocations, facet details, and callback payloads. Consumers may mutate their
copies without affecting persistence, another query, or another subscriber.
The API has no write methods; detached copies are not immutable Lua proxies.
Internal dimension IDs, session rows, and unlisted persistence fields are not
public. Metadata may become known through ledger enrichment; reads project
current retained metadata without rewriting observed measurements. `classFile`
is the authoritative player class file token from `UnitClass` when that
character's session is observed. `maxQuality` is the recipe's supported quality
scale from `GetRecipeInfo` when `supportsQualities` is true; neither is guessed
for historical dimensions that lack the evidence.

### Shared filter

`nil`/`{}` selects all retained crafts. The only supported fields are:

```lua
{
  time = { from = 1800000000, to = 1800600000 },
  characters = { "opaque character key", "another character key" },
  realms = { "opaque realm key" },
  expansions = { "midnight" },
  professions = { 171, 333 }, -- WoW skill-line IDs
  recipes = { 12345, 67890 }, -- WoW recipe IDs
}
```

Selections are dense arrays: values within a field are ORed; different fields
are ANDed. Duplicates have no effect. An omitted selection imposes no restriction;
an empty array matches nothing for that field. Unknown identities never match a
selected known value. String keys must be nonempty and numeric identities must
be finite nonnegative integers (observed zero remains a value).

Time is a half-open absolute interval: `from <= timestamp < to`. Either bound
may be omitted, equal bounds select nothing, and reversed bounds are invalid.
Timestamps must be finite numbers. Relative calendar/UI presets are resolved
by consumers. The time constraint is never self-excluded by facets.

Unknown fields, non-table filters, metatables, sparse arrays, wrong value types,
and invalid times return `"invalid-filter"`. Context/property filters and
paging/sorting fields in a filter are intentionally rejected, not ignored.

### Craft ordering and paging

`GetCraft` and `GetCrafts` are factual-only: one returned craft is one observed
result, never a daily summary or a reconstructed expired craft. Default detailed
retention is **60 days**, with startup-only pruning and no count ceiling. Use the
separate daily series API for long-range history; it never substitutes rows into
the factual APIs.

`GetCrafts(filter, { limit = 50, direction = "desc", cursor = nil })` returns
`{ crafts = { ... }, nextCursor = "..." }`. `nextCursor` is absent on the final
page (including an empty dataset). The default limit is 50; the **hard maximum
is 200**. Limits must be integers from 1 through 200; oversized limits are
rejected rather than clamped. Only `"asc"` and `"desc"` are supported, ordered
lexicographically by `(timestamp, local craft ID)` in that direction. Descending,
newest-first is the default. Ties always use craft ID.

Pass the opaque `nextCursor` unchanged, with the same filter and direction;
the limit may change. Equivalent reordered/deduplicated selections are accepted.
Cursors bind an exclusive timestamp/ID boundary, direction, normalized filter,
and the initial craft-ID high-water mark. Later commits are excluded from that
traversal, even if their clocks move backward. Start without a cursor to refresh.
This is **not a persistent snapshot**: startup pruning may remove pending rows or the
anchor, and metadata enrichment may change matches/details. A pruned anchor
does not invalidate the boundary. Cursors have no server-side cache or expiry,
survive reload against the same ledger, and must not be shared across ledgers
or edited (they are not authorization tokens).

Malformed cursors, impossible ID bounds, or mismatched filters/directions return
`"invalid-cursor"`. Unknown options, invalid limits/directions, and non-table
options return `"invalid-options"`; offset paging and arbitrary sort fields are
not supported. Filters are applied before ordering/page selection. Only selected
crafts' relationships are projected. `GetCraft` and callback projection use direct
runtime craft/request/reagent maps, with no retained-history scans. Unfiltered and
broadly filtered pages seek the timestamp/ID index with binary search, then walk
until the page and one lookahead match are found. Selective filters use the
smallest selected secondary-index population (OR-union of sorted craft-ID arrays)
and check the remaining AND constraints; sparse populations sort only their
candidate IDs for time ordering. No denormalized projections are cached.

History-sized work remains possible for explicit analytical queries, particularly
broad filters with few matches, but ordinary pages do not sort full history.
Facets reuse secondary-index candidate populations with the appropriate
self-exclusion; their counts may require traversing the full retained population.
Indexes are runtime-only and rebuilt after startup retention, never persisted
as another ledger. See [storage-ledger.md](storage.md) for details.

### Recipe Outcomes

The four recipe-specific queries above operate on durable facts, including
history older than detailed retention. `recipeId` is a WoW recipe ID. Their
filter accepts **only** `time` and `characters`, with the same half-open and
OR-selection semantics as the shared filter. Time bounds must be UTC-midnight
aligned; omitted bounds mean all available aggregate history. No feature-start
date is imposed. Empty/unknown populations return zero crafts and zero coverage,
not measured-zero outcomes. Invalid inputs use the existing API error codes.

`GetRecipeOutcomes(recipeId, filter, { buckets = 60 })` returns:

```lua
{
  totals = {
    craftCount = 4,
    multicraftProcCount = 1, multicraftProcCountObservedCount = 2,
    multicraftBonus = 3, multicraftBonusObservedCount = 2,
    outputQuantity = 13, outputQuantityObservedCount = 2,
    resourcefulnessProcCount = 2, resourcefulnessProcCountObservedCount = 3,
    resourcefulnessCompleteProcCount = 1, resourcefulnessCompleteProcCountObservedCount = 2,
    resourcefulnessAuthoritativeProcCount = 1, resourcefulnessAuthoritativeProcCountObservedCount = 2,
    quoteObservedCount = 2, inputCompleteCount = 2, matchedCraftCount = 2,
    grossRequirementsCompleteCount = 3, firstCraftRewardCount = 0,
    ingenuityProcCount = 1, ingenuityProcCountObservedCount = 2,
    ingenuityRefund = 20, ingenuityRefundObservedCount = 2,
    concentrationSpentObservedCount = 0, -- sum absent when unobserved
  },
  from = 1800057600, to = 1800403200,
  bucketSeconds = 172800,
  series = { { bucketStart = 1800057600, craftCount = 3 }, ... },
}
```

Three Resourcefulness populations are exposed, each with its own numerator and
denominator:

| Population | Numerator / denominator | Includes |
| --- | --- | --- |
| Authoritative cohort | `resourcefulnessAuthoritativeProcCount` / `...ObservedCount` | Schema-2-and-later `native` outcomes. Every validated primary result enters it, positive or negative, so it is not selectively observed. |
| Complete return sets | `resourcefulnessCompleteProcCount` / `...ObservedCount` | The authoritative cohort plus legacy complete lists. Legacy capture recorded complete lists mostly for positives, so this population can be biased. |
| Raw evidence | `resourcefulnessProcCount` / `...ObservedCount` | Any known outcome, including legacy positive-only evidence. **Not a rate.** |

`resourcefulnessProcCount` adds at most one positive observation per saved result
record, regardless of how many material items that result returned. It is not a
material-entry count or an authoritative attempt count; unverified results may
contribute.

Use the authoritative cohort for proc rates. Its coverage is
`resourcefulnessAuthoritativeProcCountObservedCount` out of `craftCount`; crafts
outside it (legacy history, partial lists, salvage callbacks) are unknown, not
negative. A single unknown legacy craft never removes newer authoritative
observations from the cohort. Never compute positives divided by the raw observed
count: positive evidence was observed selectively.

`quoteObservedCount` counts crafts with submitted allocations (partial input
evidence). `inputCompleteCount` counts crafts whose exact submitted choices and
schematic-derived fixed inputs reconciled into a complete input set.
`matchedCraftCount` counts personally attributable crafts in **both** the
complete-input and authoritative cohorts. Patron/order crafts with unknown
supplier ownership are excluded from matched savings even when gross recipe
requirements are known. `craftCount - inputCompleteCount` is the missing-input
count, including quoted crafts without fixed-reagent evidence, crafts with no
reagent rows at all and crafts whose details were later pruned. Schema-1 history
never has complete inputs.
`grossRequirementsCompleteCount` counts crafts whose required slot quantities
are known, including crafts where a multi-item Basic slot prevents exact quality
allocation. It can exceed `inputCompleteCount` and is not an ownership or savings
denominator.
`firstCraftRewardCount` counts first-craft reward callbacks attributed to this
recipe; they are not crafts and never enter any denominator.

`buckets` defaults to 60 and is an integer from 1 to 200. The equal-width
whole-day buckets cover the selected interval, with empty buckets filled with
zero **craft counts**, never synthetic measurement observations. `from`, `to`,
and `bucketSeconds` are absent for an empty population and `series` is empty.
No character/session/persistence rows are exposed. The older `GetCraftSeries`
projection remains compatible; this query is the bounded recipe summary/chart
alternative, not a requirement to download and sum daily history in the UI.

`GetRecipeReturnSets(recipeId, filter, { limit = 50, cursor = nil })` returns:

```lua
{ returns = { { itemIds = { 3, 20 }, craftCount = 7, authoritativeCraftCount = 5 }, ... }, nextCursor = "..." }
```

Each row combines the selected days/characters for one observed positive-return
set. Item IDs are distinct and numerically sorted. A consumer classifies the
set once: if **any** item is currently non-trivial, add that row's count
once to its non-trivial numerator. For an unbiased rate use
`authoritativeCraftCount` over `resourcefulnessAuthoritativeProcCountObservedCount`
(both describe the authoritative cohort). `craftCount` pairs with
`resourcefulnessCompleteProcCountObservedCount` and includes legacy complete sets.
The raw any-proc rate instead uses
`resourcefulnessProcCountObservedCount`, which can additionally include legacy
positive evidence without complete set coverage. Never use returned-item count,
set-row count, or total crafts as a proxy
for that denominator. Empty sets are represented by measured-false coverage,
not return-set rows. Partial/unknown sets do not join the complete-return denominator.
Legacy zero/nil facts cannot prove list completeness because old capture could
discard unavailable entries. Zero complete-return coverage means an unknown
non-trivial rate, even if the raw positive proc rate is known.

These observations need not be a representative sample: legacy backfill may
prove only positive outcomes. For an unbiased probability, use only
`resourcefulnessAuthoritativeProcCount` over its paired observed count. The
gameplay UI intentionally presents a recorded-proc frequency instead: positive
`resourcefulnessProcCount` result records divided by all selected `craftCount`
rows. Missing outcomes contribute no recorded proc to this display but remain
unknown in Core's factual populations; this is not a claim about the true
probability. The numerator is at most one per saved result record, regardless of
how many items it returned; first-craft rewards are not craft rows. Useful
Resourcefulness counts each durable positive return-set row once when it
contains a non-ignored item, then divides by that same total craft count. Core's
`authoritativeCraftCount` remains available for consumers that require an
unbiased cohort rate; the UI does not substitute it for the gameplay frequency.

`GetRecipeReturnedReagents` has the same parameters/paging shape and returns
`{ returns = { { item = { id = 3, name = "..." }, returnedQuantity = 12 } } }`.
Each row combines one material's positive quantities across the selected period
and characters, including individually known quantities from partially observed
results. Identity is the item ID, not its name: same-named quality variants can
legitimately have separate rows. No proc rate may be derived from these quantity rows.
An absent per-item quantity remains unavailable; recipe-wide return coverage does
not create a row-level zero measurement.

`GetRecipeReagentStatistics` has the same parameters and paging (ordered by item
ID, with its own cursors) and returns per-item durable measurements plus the
selected recipe population's coverage:

```lua
{
  coverage = { craftCount = 11, quoteObservedCount = 10, inputCompleteCount = 10,
    matchedCraftCount = 10, grossRequirementsCompleteCount = 10, returnObservedCount = 10 },
  reagents = {
    { item = { id = 8, name = "..." },
      allocatedQuantity = 40, allocationCount = 10, returnedQuantity = 4,
      matchedCraftCount = 10, matchedAllocatedQuantity = 40,
      matchedReturnedQuantity = 4, matchedReturnCount = 4 },
  },
  nextCursor = "...",
}
```

- `allocatedQuantity` / `allocationCount`: gross observed allocation subtotals (not
  net consumption): submitted selections plus schematic fixed reagents, historical
  quotes, and the number of crafts with that evidence. Duplicate slots of one item
  are added per craft; no slot is assigned the return. An item never quoted and
  never read from a schematic has no allocation measure.
- `returnedQuantity`: all known positive returns of the item, any cohort.
- `matched...`: the same item measured only over crafts with an authoritative
  return outcome **and** proof of this item's complete required total across all
  applicable slots. An unresolved slot blocks every item it could contain; an
  unknown slot identity blocks all totals. Disjoint items' coverage does not matter,
  so proven ore stays matched when the craft also returned
  unquoted Flux. `matchedReturnedQuantity / matchedAllocatedQuantity` is the
  saved-material share for one population; `matchedAllocatedQuantity -
  matchedReturnedQuantity` is matched net consumption. `matchedReturnCount` counts
  matched crafts that returned this item. The production UI shows the matched
  sample beside each per-item share. Never divide `returnedQuantity` by
  `allocatedQuantity`: they cover different crafts.
- `coverage.returnObservedCount` is the authoritative-cohort observed count.
  `coverage.matchedCraftCount` is the craft-level complete-input ∩ authoritative
  count; a reagent row's `matchedCraftCount` can exceed it because it requires
  only that item's complete total. `craftCount - inputCompleteCount` crafts have
  incomplete inputs. `quoteObservedCount` counts crafts with correlated allocations;
  a recipe without modified slots can have complete inputs and no quote.

Absent quantities mean no measurement; `allocationCount` and `matchedCraftCount`
are always present (zero when no crafts qualify).

`GetRecipeReagentRequirements(recipeId, filter, { limit = 50, cursor = nil })`
returns gross slot requirements grouped by their exact candidate set (one or more
item IDs):

```lua
{ requirements = {
  { candidateItems = { quality1, quality2, quality3 }, requiredQuantity = 25, craftCount = 5 },
}, nextCursor = "..." }
```

The sum and craft count cover crafts with schematic evidence in the selected
day/character population. These are expected recipe quantities, not validated
submitted allocations or proof of consumption. Candidate items are canonicalized
by item ID, rows have separate opaque cursors, and ambiguous quantities are not
assigned to an individual alternative. A single-item row is a schematic
expectation whose submitted allocation did not reconcile. These rows can include order crafts; that is recipe
requirement evidence, not player-owned savings. Use
`GetCraft` for the retained per-craft slot index and provenance. The result is
durable after detail pruning.
Requirement rows can also carry `resultObservationCount`: the number of selected
crafts whose schematic was read at result processing rather than submission. The
UI labels that population explicitly; it is not a saved-material denominator.

Return-page limits default to 50 and have a hard maximum of 200. Pass opaque
`nextCursor` values unchanged with the same recipe, filter, and query method;
the limit may change. Set ordering is deterministic and opaque; material pages
are ordered by item ID. Cursors are exclusive key boundaries, not historical
snapshots. Restart after capture, repair, or a population/preference change.
Final pages omit the cursor. All projections are detached copies.

Core traverses selected aggregate-day indexes, directly looks up the requested
recipe, and never scans retained crafts or sends persistence rows. Working
result memory is capped at the requested chart size or page size plus one
lookahead identity. Aggregating a broad period can still visit its occupied
aggregate grains; it is not constant-time. The UI processes returned sets one
100-row page per frame, discards processed pages, and renders only three
returned-material rows at a time. There is no full-history daily-row UI scan.

Rates and interpretation remain consumer-owned. Every rate or saved-material
percentage must use a numerator and denominator from the same population; Core
exposes the populations rather than bare percentages. Multicraft and Ingenuity proc
rates divide their counts by their own observed counts. Ingenuity refund totals
are **applied** refunds, not the raw reported refund on false/unknown outcomes.
Missing coverage is unknown. Equal marginal observation counts alone do not
prove the same crafts were measured. The production UI shows bonus/output and
refund/spend percentages only when both measures cover the complete selected
population and the denominator is positive; otherwise quantities are shown with
a short missing-details note where needed, and the percentage is omitted.
Ignored-item preferences are not part of the factual API. With the production UI
loaded, its preferences module extends `ArtisanLogbookManagement` with UI-owned
operations; Core-only consumers do not depend on those optional methods.

#### Optional production UI preference management

The UI persistence boundary retains `ArtisanLogbookUISettings.pinnedRecipes`,
`hiddenRecipes` and the legacy item-wide `trivialReagents` key. These operations
never change `ArtisanLogbookDB`, craft facts, measurements or correlation:

- `GetPinnedRecipes()` returns all valid detached display metadata, alphabetically
  sorted, including legacy stores exceeding five pins. `IsRecipePinned(recipeId)`
  returns a boolean for any stored valid pin.
- `ToggleRecipePin(recipe)` takes a recipe projection with a positive integer ID,
  returning `true` or `nil, reason` (including the five-pin limit on additions).
  Removal remains possible above the limit; unrelated stored entries are preserved.
- `UpdatePinnedRecipe(recipe)` refreshes an existing pin's display metadata.
- `IsRecipeHidden(recipeId)` / `SetRecipeHidden(recipeId, hidden)` read/write
  independent visibility preferences.
- `GetIgnoredReagents()` returns a detached sorted array of positive item IDs.
  `IsReagentIgnored(itemId)` / `SetReagentIgnored(itemId, ignored)` read/write
  item-wide classification, shared across recipes.
- Setters return `true` or `nil, reason`. `RegisterPreferenceCallback(callback)`
  observes changed preferences as `(kind, id)`, where kind is `pin`, `hidden`
  or `ignored`; callbacks are UI-session-only.

Presentation uses generic item selectors to exclude ignored items before catalogue
totals and paging. Show ignored removes this exclusion; it does not rewrite evidence.
The UI resolves optional item display names through compatible WoW cache APIs without
persisting them or extending the public craft/item projection.

### Durable daily craft series

`GetCraftSeries(filter, options)` returns `{ series = { ... } }`. `options` may
be omitted or `{}`; other fields/non-tables return `"invalid-options"`. This is an
explicit analytical query over durable aggregates, not cursor-paged craft access.
It returns every matching occupied grain, ordered ascending by UTC bucket start,
character key, then recipe ID (unknown identities first, stable internal
tie-breaking for sparse recipe metadata). Empty results contain an empty array.
No empty days or unknown measurements are filled with zero.

The grain is **UTC calendar day × character × recipe**, continuously updated
at successful craft commit time. The same aggregate store supplies both recent
and old days; there is no query-time switch at the detail cutoff, and pruning
details never removes these daily rows.

```lua
{
  bucketStart = 1800057600, -- Unix timestamp at UTC midnight
  character = character, realm = realm,
  recipe = recipe, profession = profession, expansion = expansion,
  craftCount = 4,
  outputQuantity = 12, outputQuantityObservedCount = 3,
  multicraftBonus = 0, multicraftBonusObservedCount = 2,
  concentrationSpentObservedCount = 0, -- concentrationSpent absent, not zero
  ingenuityProcCount = 1, ingenuityProcCountObservedCount = 3,
  ingenuityRefund = 162, ingenuityRefundObservedCount = 2, -- APPLIED refund only
  resourcefulnessProcCount = 2, resourcefulnessProcCountObservedCount = 3, -- known positive result records; not a rate denominator
  resourcefulnessAuthoritativeProcCount = 1, resourcefulnessAuthoritativeProcCountObservedCount = 3,
  quoteObservedCount = 3, inputCompleteCount = 3, matchedCraftCount = 3,
}
```

Related objects use the same detached domain shapes as craft projections.
Unknown character/recipe identities remain absent and are grouped separately,
not guessed into known categories. Realm derives **only through character**;
profession/expansion derive **only through recipe**. A craft's explicit profession
or session-only realm cannot override the specified series grain. Enriched
dimension metadata is resolved on read even after detailed facts expire.

`craftCount` counts all committed facts in that grain. Each of `outputQuantity`,
`multicraftBonus`, and `concentrationSpent` sums only crafts where that measurement
was observed. Its corresponding `...ObservedCount` is always present, from zero
through `craftCount`. A sum is absent when coverage is zero; observed zero produces
a present zero sum and positive coverage. A sum covers all crafts only when its
observed count equals `craftCount`; missing evidence must not be interpreted as
zero. There are no reagent totals, output-item grouping,
request counts, or derived net/profit measures.

Verified Ingenuity adds two metrics to this same series shape:

- `ingenuityProcCount` counts true proc flags; false contributes zero. Its
  `ingenuityProcCountObservedCount` counts known boolean flags, not just procs.
- `ingenuityRefund` sums **applied refund only**, unlike the raw per-craft field.
  True adds the observed refund; false contributes zero even when the raw field
  is positive or absent. An absent flag contributes no value or coverage. True
  with no refund amount contributes to proc coverage but not refund coverage.
  `ingenuityRefundObservedCount` counts crafts with a known applied amount.

  `resourcefulnessProcCount` and its observed count are also projected in the
  series so consumers can calculate display-only recorded-proc rates over the
  same `craftCount` population without querying every recipe. The positive count
  is at most one per saved craft-result record with a known positive return, not
  per material entry; it may include unverified/legacy records and is not an
  attempt denominator by itself. First-craft rewards remain separate from
  `craftCount`.

Both metrics retain absent-sum/zero-coverage semantics. The Ogrim export's true
proc, spend 323, refund 162 contributes one proc and 162 applied refund; a
non-proc result with raw refund 93 contributes zero applied refund. The factual
`GetCraft`/`GetCrafts` refund fields remain untouched. The authoritative
Resourcefulness cohort and quote/complete-input/matched coverage counts have the same meaning
as in `GetRecipeOutcomes`.

These metrics are captured continuously in the persistence contract (schema 2,
migrated from schema 1 with its format identity marker). Partial coverage reflects
unknown observations, not invented zeros. Reload preserves coverage even when
detailed facts have expired; it never replays facts into aggregates.
Experimental prerelease formats are not supported upgrade sources; development
users may need to reset SavedVariables. See [storage-ledger.md](storage.md)
for the format discriminator, migration and reset guidance.

The shared dimensional filter has the same OR-within/AND-across semantics.
For this API alone, supplied `time.from`/`time.to` **must be UTC-midnight-aligned**
Unix timestamps (multiples of 86,400). The interval is half-open:
`from <= bucketStart < to`. Non-aligned bounds return `"invalid-filter"`; they are
not rounded, overlapped, or partially evaluated using recent details. Either bound
may be absent; equal bounds return no rows. UTC buckets are computed from the
observed timestamp, independent of locale, daylight saving, or login time.
`GetCrafts` and factual facets continue to accept arbitrary timestamp bounds.

Series are accumulated when each craft commits, never manufactured at startup
or when detail expires. Previously unrecorded history is not invented.
Per-metric coverage describes observed facts within a stored
grain, not a guarantee that the addon observed every craft ever made that day.
Successful commits update series before callbacks; querying from a
callback sees the new counts. Queries return copies and cannot mutate storage.

### Facets

`GetFacets(filter, { mode = "self-excluding" })` returns five arrays:
`characters`, `realms`, `expansions`, `professions`, and `recipes`. Entries are
`{ value = <filter identity>, count = <matching craft count>, details = <related object> }`,
sorted ascending by identity (numeric for recipes/professions, lexical for keys).
Each craft counts once per known identity; requests and reagent quantities do not
inflate counts. Unknown identities and unreferenced dimensions are omitted.
Facets describe retained factual crafts, not durable-series-only history.

Supply `facets = { "recipes", "professions" }` to compute and return only those
facets. Omission returns all five. An empty array returns `{}` without traversing
craft populations. Duplicates are deduplicated; invalid names, sparse arrays,
non-arrays, or metatables return `"invalid-options"`. Unrequested facet populations
are not computed. Active filters still apply even when their facet is not requested.

Default `"self-excluding"` computes each facet with every active constraint
**except that facet's selection**. Midnight + Alchemy therefore lists all
professions available in Midnight, while recipe choices still require Alchemy.
`"strict"` applies the complete filter to every facet. Values always come from
the retained population, never current-flavor support or an expansion catalog.
Only `mode` and `facets` are accepted: paging, cursors, craft sort directions, and invalid modes
return `"invalid-options"`.

### Recipe catalogue

The production Recipes catalogue uses one read-only factual query:

```lua
local page, reason = ArtisanLogbookAPI.GetRecipeSummaries({
  limit = 40, cursor = nil, character = characterKey,
  profession = 171, sort = "count", search = "potion",
})
-- { recipes = { { recipe = recipe, profession = profession, craftCount = 12 } },
--   nextCursor = "opaque cursor" }
```

This catalogue includes recipes with a known WoW recipe ID and at least one
committed craft. Counts come from the durable daily series, so detailed
retention and explicit pruning do not reduce them. Optional `character` selects
an opaque character key; `profession` selects a WoW skill-line ID. Both
constraints apply together, and unknown values yield an empty catalogue.
Unnamed recipes display as `Recipe #<ID>`. `sort = "name"` (the default) is
case-insensitive by display name with ID as a tie-breaker; `sort = "count"`
orders most-crafted first, using name and ID to break ties. `sort = "profession"`
orders by case-insensitive profession name (missing names use `Unknown`), then
recipe name and ID. Optional `search` is a literal case-insensitive substring of
the display name, applied before sorting and pagination. Recipe and
profession are detached domain projections.

The default page size is 50, maximum 200. Only `limit`, `cursor`, `character`,
`profession`, `sort`, `search`, and `time` are accepted; invalid options return
`"invalid-options"`. Without search the cursor retains its positive-offset
format when no time filter is present. Nonempty search or a time filter uses an
opaque cursor bound to search, character, profession, sort and time; do not
construct cursors. Malformed/out-of-range cursors
return `"invalid-cursor"`. No cursor means the first page; an empty catalogue
returns `{ recipes = {} }` without a cursor. This is not a snapshot: new recipes
or metadata enrichment can change ordering between pages, so restart at page one
when the catalogue or filters change. The runtime caches the unfiltered name
order; filtered/count/profession-sorted calls derive an order from durable totals and
project only the requested page. The name `GetRecipeSummaries` distinguishes
these lifetime counts from full recipe or craft facts. This query does not add a general statistics
or write API; for filtered activity use `GetCraftSeries`.

`time` accepts half-open `{ from, to }` bounds aligned to UTC days, matching
`GetReagentSummaries` and the UI's shared period selector. Missing bounds are
unbounded. Invalid/reversed/non-day-aligned bounds return `invalid-options`.
Time-filtered counts use durable daily craft series and survive detail pruning.
The default API sort remains name; the production Recipes page explicitly asks
for count order as its default.

### Reagent catalogue

`GetReagentSummaries(options)` is a read-only API v1 query over the durable
day × character × recipe × item reagent measurements and daily coverage. It never
scans retained craft or reagent details, so pruning does not change its results.
It adds no inventory queries, valuation, external dependencies, or UI preferences.

```lua
local page, reason = ArtisanLogbookAPI.GetReagentSummaries({
  profession = 171, search = "bloom", sort = "allocated", limit = 40,
  character = characterKey, time = { from = utcDayStart, to = nextUtcDayStart },
  cursor = nil, items = nil, excludeItems = nil,
})
-- {
--   reagents = {
--     {
--       item = { id = 8, name = "Bloom" },
--       professions = { { skillLineId = 171, name = "Alchemy" } },
--       recipeCount = 2, craftCount = 4,
--       allocatedQuantity = 12, allocationCount = 2, returnedQuantity = 3,
--       matchedCraftCount = 2, matchedAllocatedQuantity = 12,
--       matchedReturnedQuantity = 3, matchedReturnCount = 1, quoteObservedCount = 3,
--       allocationObservedCount = 2, allocationUnknownCount = 2,
--       returnObservedCount = 4, returnUnknownCount = 0,
--       allocationComplete = false, returnComplete = true,
--     },
--   },
--   totalCount = 45, nextCursor = "opaque cursor",
--   totals = { allocatedQuantity = 120, returnedQuantity = 30,
--     matchedAllocatedQuantity = 100, matchedReturnedQuantity = 25,
--     allocationComplete = false, returnComplete = true },
-- }
```

One row represents one WoW item ID. Same-named IDs and quality-variant IDs remain
distinct. Schema 2 removed the retained-only `quality` and `hasPrunedReturns`
fields: they described the 60-day detail window rather than the durable
population. Consumers use guarded Blizzard item-quality metadata for display.
Item/profession projections are detached copies.

Options:

- `character`: optional opaque character key. Unknown characters yield no rows.
- `time`: optional half-open `{ from, to }` UTC bounds, each aligned to a whole
  UTC day because the measurements are daily facts. Missing bounds are unbounded.
  Reversed, nonfinite, or non-day-aligned bounds return `invalid-options`.
  Character/time filters apply to quantities and coverage together.
- `profession`: optional nonnegative skill-line ID, resolved through each
  recipe's current metadata. Quantities, coverage and recipe counts are scoped
  together. Unknown professions yield no rows. Unattributed recipes only appear
  unfiltered.
- `search`: optional literal substring of the recorded item name, lowercased for
  matching. Unnamed items use `Item #<ID>` for search/sorting. Pattern characters
  are literal; there is no regular-expression or inventory search.
- `sort`: `name` (default, ascending), `allocated`, `returned`, or `recipes`
  (numeric sorts descending). Missing quantities follow known quantities. Ties
  use case-insensitive name then numeric item ID. Sorting applies to the complete
  matching population **before pagination**.
- `items` / `excludeItems`: optional dense arrays of positive item IDs. Duplicates
  are ignored. Inclusion and exclusion compose; an empty inclusion matches none.
  These are generic identity filters, not a Core classification preference. UI
  excludes ignored items by default using `excludeItems`, with Show ignored to
  reveal them, using its single `ArtisanLogbookUISettings.trivialReagents` store
  via UI management. `trivial` is not an
  accepted API option; Core never reads that UI store.
- `limit`: integer 1-200, default 50. UI requests 40. `cursor` is an opaque
  filter/sort-bound offset; do not construct it. Changed filters/sort, malformed
  cursors, or offsets beyond the matching population return `invalid-cursor`.
  Page size may change. This is not a frozen snapshot: restart paging after a
  commit, metadata enrichment, pruning, or preference-filter change.

`totalCount` counts matching item identities, not crafts. `recipeCount` counts
distinct known recipe IDs with a durable measurement of the reagent (allocation or
positive return); no association is inferred from names, output items, or recipe
schematics. Unknown recipe attribution does not increment it.
`professions` lists the matching recorded associations, sorted by skill-line ID.

`totals` sums known quantities over the **entire filtered selection**, not only
this page. No known amount stays absent. Completeness flags require every included
row to meet the corresponding coverage rule. Gross totals do not establish a
shared denominator; only the matched totals do. Quantity overflow returns
`quantity-overflow`.

Quantity/coverage semantics:

- An item's craft population is every craft (in the selected period/characters/
  profession) of every recipe with a durable measurement of that item.
  `craftCount` counts it, including crafts with no reagent facts at all.
- `allocationObservedCount` / `allocationUnknownCount` split that population into
  crafts with and without **complete recipe inputs** (`inputCompleteCount`).
  Quote allocations alone never count as observed, because the quote omits fixed
  basic reagents. `quoteObservedCount` is reported separately: crafts in the
  population whose quote was captured, which may or may not list this item.
  `allocationComplete` is true only when every craft has complete inputs; then
  `allocatedQuantity` is the item's complete gross required quantity. Pruning
  never makes coverage look complete.
- `returnObservedCount` / `returnUnknownCount` split the same population into the
  authoritative return cohort and the rest. `returnComplete` requires every craft
  to be authoritative; then an absent `returnedQuantity` is reported as `0`.
- `allocatedQuantity`, `allocationCount` and `returnedQuantity` are gross known
  amounts that may cover different crafts. `matched...` fields are restricted to
  matched crafts and are the only valid inputs to a saved-material percentage
  or net-consumption figure.

The query visits occupied daily grains in the selected period via the runtime
day index, groups by item ID, sorts the matching items, and returns at most
`limit` detached summaries. Runtime work is proportional to the number of
aggregate grains in the period plus matching-item sorting, not to the number of
crafts. Empty results return `{ reagents = {}, totalCount = 0 }`. Unsupported
options return `invalid-options`; an unavailable ledger returns `not-ready`; a
nonfinite quantity sum returns `quantity-overflow` without writing anything.

### Durable observed identities

`GetCharacters()` returns detached character projections (with `key` and `name`);
`GetProfessions(characterKey)` returns detached profession projections (with
`skillLineId` and `name`). Omit the character key for global professions or
pass an opaque character key to select professions that character crafted.
Characters represented in durable daily series remain available after detail
pruning; professions derive from observed recipes' metadata and omit unknown
skill-line identities. Results are sorted by public identity. An unknown key
returns an empty profession list, while invalid keys return
`nil, "invalid-filter"`; before ledger initialization the result is
`nil, "not-ready"`. Unlike `GetFacets`, these queries have no craft counts and
include identities whose factual details were pruned. They read distinct
runtime identity sets, not the full daily series. Commit updates the sets;
reload/prune rebuild them, clear empties them, and metadata enrichment resolves
on read. The UI converts domain projections into dropdown choices. `GetFacets`
retains its retained-detail-only semantics.

### Runtime capabilities

`GetCapabilities()` returns a fresh
`{ flavor = "...", craftResults = boolean, personalRequests = boolean, reagentAllocations = boolean,
events = {...}, hooks = {...}, measurements = {...} }`.
The additive maps are detached copies of Core's declared boolean event
registration, request hook and measurement flags. Missing entries mean
undeclared, not supported. Optional `operationInfo`, `fixedReagents` and
`secretValueDetection` flags are supplied when the adapter declares them.
Forever currently declares `resourcefulness`, `multicraft`, `concentrationSpent`,
`ingenuityRefund` and `quality` false, and reports `craftingStats`, `qualities`,
`orders`, `salvage` and `recrafts` false. `fixedReagents` identifies the schematic
requirements path; `operationInfo` identifies the crafting-operation query path.
`craftResults` reports successful registration of the authoritative result event;
`personalRequests` additionally requires the personal `CraftRecipe` hook;
`reagentAllocations` additionally requires the production adapter's
`GetCraftingOperationInfo` query capability, or Forever's fixed reagent snapshot
capability. This is a runtime capability for the
selected reagent allocation/quote capture path, not proof that any individual
craft supplied a readable quote or complete allocation measurements. Tracer's
diagnostic hooks do not affect these values.
Unsupported adapters report false for these capture paths. True means the path
is available, **not** that every craft will contain every related measurement or
that every event's semantics have been verified. Optional fields still depend on
payload evidence and unambiguous correlation. Orders/recraft requests and reagent
ownership depend on the selected adapter's support.

Capabilities describe the current adapter, not the session stored with a craft.
Historical facets/measurements are never hidden or reclassified when runtime
capabilities differ. Tracer hook maps and events are not included in
the public capability fields or the `"CRAFT_COMMITTED"` event. Forever additionally
declares `captureReady`, `support`, `resultCorrelation` and unavailable
`craftingStats`, `qualities`, `orders`, `salvage`, `recrafts` flags.

### Session projections

`GetSession(id)` returns a detached session by positive local ID, or
`nil, "invalid-id" / "not-found" / "not-ready"` using the same conventions as
GetCraft. `GetSessions({ limit = 20, cursor = nil })` returns
`{ sessions = {...}, currentSessionId = id, nextCursor = "..." }`. Sessions are
ordered by descending local ID; the default limit is 20, maximum 200. Follow
the opaque cursor for older pages. New sessions are excluded from an already
started page sequence; a removed high-water session may invalidate the cursor.
Invalid options/limits/cursors return the corresponding standard API error.

Each session includes observed scalar fields when present: `id`, `key`,
`startedAt`, `addonVersion`, `wowVersion`, `wowBuild`, `wowBuildDate`, `interface`,
`projectId`, `locale`, plus detached `character`, `realm` and saved `capabilities`.
The saved capabilities include flavor and event/hook/measurement declarations
as observed at creation, not current capture health. Missing metadata is not
fabricated. Craft projections expose `sessionId` so a consumer can retrieve the
associated session without a parallel persistence reader. Neither query modifies
the ledger or creates sessions; schema and API version remain unchanged.

Core's [diagnostics inspector](diagnostics.md) uses these safe read APIs.

### Core diagnostic snapshot

`GetDiagnostics()` returns a detached, read-only snapshot of current Core
capture capabilities and health, correlation state, and cached recipe-output
recovery/repair diagnostics. Its `lifecycle` table reports the activation
`source`, whether it was `degraded` (a submission fallback, with `operation`,
`recipeId` and `count` when readable), `loadMilliseconds` and `at`. It returns `nil, "not-ready"` before Core's ledger
and adapter are ready. The snapshot contains scalar values and copied nested
tables only; callers may modify it without changing Core state. It does not scan
the retained ledger, discover recipes, or run repair analysis. Analysis requiring
a ledger scan is available as the explicit
`ArtisanLogbookManagement.AnalyzeUnknownRecipeRepair()` operation.
Recipe/output metadata discovery is a separate explicit
`ArtisanLogbookManagement.DiscoverRecipeOutputs()` operation. It uses Core's
existing best-effort recovery queries and may add verified relationships to
Core's durable knowledge; it defers repair so callers can inspect refreshed
analysis and confirm any uniquely supported repair separately.

Capture observation `accepted` fields describe whether the Core operation was
accepted. `reason` is present only when Core supplied an explanatory rejection
or a protected call failed; successful calls without a reason omit it.
`correlationReason` carries an observed correlation decision when available.
Neither field is synthesized from successful return values or Lua object
identities.

Production UI Settings separates read-only unknown-recipe analysis from
explicit recipe-output discovery. Discovery records verified relationships
without repairing crafts and refreshes the analysis. It also offers confirmed
repair of uniquely supported matches and a separately confirmed permanent
database purge. Ambiguous or unsupported crafts are not repaired by these
controls. Purging does not clear Tracer data; Clear Trace does not affect the
Logbook.

### Optional diagnostic observer

`SetDiagnosticObserver(callback)` installs one optional Core observation
callback; pass `nil` to remove it. It returns `true` when updated, or
`nil, "invalid-callback"` for a non-function value. A callback receives
`(event, context)` for
`"craft-begin"`, `"attempt-observation"`, `"craft-result"`, and
`"craft-submission"` decisions. `context` is a new table of primitive values
only; event-specific IDs, accepted/rejected state, reasons, operation type and
counts may be absent when unavailable. It never exposes a ledger table or
controls capture, correlation, or persistence. This is a narrow diagnostic
interface, not a general event bus.

Observer errors are isolated from production capture and disable that observer.
`ArtisanLogbookManagement.Status().diagnosticObserverError` reports that a
failure occurred. Keep observers short and non-yielding; they may be called on
the capture path.

### Callbacks

Only `"CRAFT_COMMITTED"` is supported. Its callback receives **one craft
projection**, synchronously after craft/reagent facts and their runtime indexes
are updated. The craft is queryable during delivery. Automatic retention runs
only at ledger startup, not during submission, capture, or callbacks; facts that
age out during gameplay remain available until the next startup. Failed
capture, request submissions, reload, and pruning do not emit public events.
Callbacks also run while diagnostic tracing is off.

Subscriptions run in registration order, once per successful result commit.
Each gets its own projection. Errors are protected and swallowed independently:
they neither stop subsequent consumers nor break capture/retention. Consumers
should keep synchronous handlers short and must not yield.
`RegisterCallback` returns an idempotent `unsubscribe()` closure; subscriptions
are runtime-only and may be registered before ledger initialization. Duplicate
registrations are separate subscriptions. A delivery snapshots its subscribers:
registering/unsubscribing during a handler affects the next event, not the current
one. Unrecognized events/non-functions fail without subscribing.
