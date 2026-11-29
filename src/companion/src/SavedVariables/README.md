# SavedVariables adapter

`ArtisanLogbook.Companion.SavedVariables` is the C04 boundary between the addon's SavedVariables data and Core craft history. It only parses/serializes in-memory text; it does not read or replace files, monitor WoW, orchestrate imports, persist history, or merge aggregate snapshots.

## Source format evidence

The adapter was grounded in the addon's actual storage implementation:

- [`Ledger.lua`](../../../addon/src/ArtisanLogbook_Core/Storage/Ledger.lua) defines `ArtisanLogbookLedger`, schema 5, migrations from schemas 1-4, validation, retention pruning, dimensions, logical salvage attempts/output observations, requests, reagents and rollups.
- [`Bootstrap.lua`](../../../addon/src/ArtisanLogbook_Core/Core/Bootstrap.lua) creates a session with the WoW `WOW_PROJECT_ID`, realm IDs, and character GUID. Each craft references its session.
- [`Trace.lua`](../../../addon/src/ArtisanLogbook_Core/Capture/Trace.lua) documents the addon's data-only Lua literal serialization conventions.
- Sanitized, repository-maintained schema-1 snapshots [`v1-outcome1.lua`](../../../addon/tests/fixtures/legacy/v1-outcome1.lua) and [`v1-outcome2.lua`](../../../addon/tests/fixtures/legacy/v1-outcome2.lua), plus the schema-3 snapshot [`ledger-schema3.lua`](../../../addon/tests/fixtures/legacy/ledger-schema3.lua), exercise legacy ledger shapes and recovery/pruning behavior. These are test-generated historical ledger snapshots, not a claim of production-user capture coverage. The only live-derived schema-5 sample is [`retail-69933-sanitized-sample.lua`](../../tests/SavedVariables/Fixtures/retail-69933-sanitized-sample.lua): twelve crafts selected from a Retail build 69933 export, with characters, realm, player and item GUIDs replaced by placeholders and session capabilities and series aggregates removed. It covers Concentration/Ingenuity eligibility, patron and finishing-reagent configurations, return-only quality variants, salvage and an unknown-recipe craft.

### Relationships and authority

| Source | Meaning | Canonical treatment |
|---|---|---|
| `crafts[].id` | Ledger-local craft row identity | Local provenance only; never globally unique by itself |
| `crafts[].sessionId` → `dimensions.sessions[]` | Craft's session | Required source of `projectId`; missing/invalid context is an error |
| session `characterDimensionId` → `dimensions.characters[]` | Character | Requires stable `project/region/realm/GUID` identity |
| session `realmDimensionId` → `dimensions.realms[]` | Realm metadata | Cross-checks project and can establish a missing stable character key with a GUID |
| `crafts[].requestId` → `requests[]` | Submission/session correlation | Preserved as provenance; request allocations supply input evidence only when craft reagent facts are absent |
| `crafts[].recipeId` → `dimensions.recipes` | Recipe identity | A recovered recipe is authoritative when persisted by Core; absent recipe remains unknown |
| recipe `professionId` → `dimensions.professions` | Profession classification | Optional numeric skill-line dimension |
| recipe `expansionDimensionId` → `dimensions.expansions` | Addon expansion dimension | Only a stable `skillLine:<id>` key is exposed as the canonical profession expansion |
| `crafts[].outputItemId`, `outputQuantity`, `outputQuality` | Observed output | Mapped to the craft × item × quality grain |
| schema-5 `crafts[].outputs` | Ordered callback observations on one logical attempt | Folded into craft × item × quality facts; ambiguous exact quantities remain null. Callback order, per-callback measurements/returns, timestamps and legacy IDs remain attached as source evidence |
| `reagents[]` → craft and item IDs | Per-craft allocated/returned materials | Duplicate slots fold to craft × item; allocation and return stay independently nullable. A reagent's slot role comes from an explicit addon allocation `reagentType` or Companion `companionRole`, otherwise from the same craft's schematic candidates/fixed reagents (basic) or submitted finishing selections (finishing); conflicting reports stay unknown |
| `craftSeries`, `reagentSeries`, `resourcefulnessSets`, other `*Series` | Derived historical rollups | Used only to detect aggregate-only coverage; never turned into craft facts |
| session version/build/capabilities, `configurations` | Operational metadata | Configuration references/snapshots are attached as source evidence for round trips; session build metadata remains unavailable and is never invented |

The recorder's `outcomeSource`, `hasResourcefulnessProc`, and `resourcefulnessComplete` are separate evidence. Missing `returnedQuantity` remains unknown, while an explicit zero remains zero. Allocation slots and independent item-level return rows are summed separately: a return-only row does not erase known allocations, and an allocation-only row does not erase a known return. Pre-`outcomeVersion = 2` schema-1 observations follow the addon's documented correction: unproven false/set-completeness claims become unknown; retained positive evidence survives. No aggregate quantity is allocated back to a craft. Core dimensions are scoped by game context, including repeated item, recipe, and profession IDs.

## Lua subset and API

`LuaDataParser` accepts only:

- top-level `ArtisanLogbookDB = { ... }`/other global assignments or one `return { ... }`;
- nested table constructors, implicit sequence entries, non-keyword identifier fields, numeric/string/boolean keys, finite numbers, booleans, `nil`, UTF-8 quoted strings and Lua 5.1 short-string escapes;
- line comments and `--[[...]]` comments.

It never evaluates Lua. Calls, functions, operators, metatables, long strings, and arbitrary expressions are rejected with source line/column diagnostics. Input size, nesting, and table-entry limits are bounded. Assigning `nil` removes a table field, as in Lua; escaped physical newlines remain newlines. Decimal byte escapes are decoded as UTF-8; non-UTF-8 binary strings and newer-Lua escapes such as `\z` are explicitly unsupported, not silently converted. Truncated tokens/comments and numeric overflow produce diagnostics rather than escaping as indexing/arithmetic exceptions.

```csharp
using ArtisanLogbook.SavedVariables;

SavedVariablesImportResult parsed = SavedVariablesReader.Parse(savedVariablesText, "snapshot.lua");
if (!parsed.IsSuccessful)
    throw new InvalidDataException(string.Join(Environment.NewLine, parsed.Diagnostics));

CraftHistory history = parsed.History!;
SavedVariablesWriteResult exported = SavedVariablesWriter.Serialize(
    history,
    existingTargetState: targetSnapshot,
    options: new SavedVariablesWriteOptions(
        Now: DateTimeOffset.UtcNow,
        GameContext: new GameContext(GameProject.Retail),
        SourceCoverage: parsed.Coverage,
        ExistingTargetPolicy: SavedVariablesTargetPolicy.Regenerate));
if (!exported.IsSuccessful)
    throw new InvalidDataException(string.Join(Environment.NewLine, exported.Diagnostics));

string convertedText = exported.Content!;
```

`SavedVariablesReader.Parse` supports ledger schema versions 1-5. It interprets persisted facts directly; it does not run Lua migrations or apply retention pruning. Schema-5 logical attempts import once, not once per child. Malformed output observations and summaries are explicit errors. Unknown game/character context and future schemas remain errors; unsupported observations are never silently classified.

Reader diagnostics retain severity, code, location, and message, and additionally
expose `Scope` (`Unattributed`, `Observation`, or `Ledger`) and optional
`ObservationIdentity`. Diagnostics generated during a complete grouped craft
mapping are associated only after its canonical identity is established; no
location/message parsing or global uniqueness of local IDs is assumed. Schematic
variation occurrences belong to the current differing craft snapshot. Legacy
lineage/outcome, missing-rollup, and aggregate-only conditions are ledger-level.
Other diagnostics remain unattributed if no confident mapping is available
(including early mapping failures and missing collections).
This is source attribution, not rejection status or a suppression policy.
Original diagnostic evidence and existing lineage semantics remain unchanged.

`CraftObservation.OutputEvidence` and `ConfigurationEvidence` are attached source-evidence sidecars, independent of canonical craft facts and excluded from canonical fact equality. Output evidence preserves ordered callbacks, per-callback measurements/returns, original timestamps, ambiguity and legacy IDs; configuration evidence preserves the original local key, request-time snapshot and craft-level coverage metadata. Reconciliation idempotently retains distinct evidence variants without reporting callback-order differences as craft conflicts; canonical output item/quality/quantity conflicts remain conflicts. An ambiguous repeated callback produces a canonical output row with unknown quantity, never zero or a guessed sum. Output completeness stays explicit and unknown unless the source states otherwise. Source-only items remain dimensioned, and explicit zero measurements remain zero.

`RecipeSchematicEvidence` separately retains original request/result
`fixedReagents`, `requirements`, `reagentRequirements`, source record references,
timestamps, and supplementary completeness/observation fields in a deterministic
data-only Lua payload. Candidate rows retain all their source fields; absent
data-slot type/UI index stays absent. Historical snapshots are not promoted
into one immutable recipe-slot dimension. Different known required quantities
or candidate sets produce informational `historical-recipe-schematic-variation` notices while
all distinct snapshots survive; duplicate native/retained copies do not repeat
the same variance notice. Retained payload fields, request/craft identities,
associations and consistency with the enclosing craft are validated. Malformed or
sparse schematic collections and inconsistent evidence reject rather than
being silently filtered. Supplementary
metadata disagreement does not override or excuse contradictory canonical
craft inputs/outputs, identities, timestamps, or outcomes.

Request-originated requirements retain a separate `request` section with its
original request ID, timestamp and fields. The `craft` section retains the
request association but does not acquire `reagentRequirements` when the source
had none. Direct craft requirements stay in the `craft` section; no request
association is manufactured. Explicitly empty direct lists remain empty even
when the associated request contains requirements; absent lists remain absent.
These origin distinctions survive persistence and
every supported round trip, including distinct variants for the same craft.
The sanitized `recipe-1236483-history.lua` regression fixture reproduces the
October 12 versus October 19-20 quantities, candidate sets and timestamps
without real character/session identities.

Supported regeneration serializes every schematic evidence variant under
`companionRecipeSchematicEvidence` on the detailed craft; it does not choose one
variant to publish as a native recipe requirement. Reparse validates these
payloads through the same schematic validation path and verifies exact evidence
retention. Pruned detailed crafts still have the existing explicit retention
warning; full evidence remains in authoritative Companion history.

Item quality is the client-reported crafting-reagent quality tier of an item ID (for example, two same-named reagents with tiers 1 and 2). The reader takes it from request allocation and reagent-row `quality` values, the addon's `reagentQuality` item-row field (also recorded for never-allocated schematic candidates), or a Companion-written `companionQuality` item-row extension. A single consistent value becomes the item quality; contradictory values produce a `conflicting-item-quality` warning and leave it unknown. The writer emits known qualities as `companionQuality`. A crafted output's per-craft quality remains separate.

Craft/request links must agree on session and recipe before request-only input fallback is permitted; orphan reagent references and malformed collection members fail explicitly. That fallback includes both allocation slots and fixed reagents without inventing returns. Recipe dimension enrichment remains independent of per-craft classification, and profession parents use `companionParent` because the actual loader rejects native `parentId`/`professionId` fields on profession rows.

The current source supplies `projectId` on each session, but has no trusted progression-track field. The adapter reads a `companionProgressionTrack` session extension only when it was explicitly serialized by this adapter; it never infers a track from the build, version, date, or profession expansion. Existing ledgers without `projectId` cannot be safely classified.

## Identity and reconciliation

For native [capture lineage](../../../../docs/addon/storage.md#capture-lineage-and-copied-ledgers), the Core origin combines the recorder's ledger and session IDs with the validated game context and stable character key. The observation part is the persisted craft stamp. `CraftProvenance.SourceId` holds the ledger lineage (with the `wow-capture-v1:` namespace); `SourceSessionId` holds the persisted recording session ID. Local craft, request and operation IDs stay provenance, not global identifiers. The adapter rejects partial or malformed native lineage and native rows with competing Companion identity overrides. This uses the existing Core identity, provenance, reconciliation and store contracts without changes.

For legacy input, the deterministic Core origin still uses the project, stable character key, and persisted session key; the observation still uses the ledger-local craft ID. The adapter emits one `legacy-identity-lineage` warning on imports containing such rows, even in a mixed ledger or after regeneration. Diverged legacy copies can reuse the same session and local craft IDs; the adapter does not invent new identities for them. [`CraftHistoryReconciler`](../Core/History/CraftHistoryReconciler.cs) rejects contradictory known facts for reused identities.

Update Companion before importing newly stamped crafts. Older Companion versions ignore the optional stamps and can store those crafts under legacy identities; a later import cannot safely guess that those legacy entries and the stamped entries are the same observations.

A session-scoped fallback character (realm key `unresolved:session:<id>`, written when the realm API was unavailable at session start) is reconciled with a stable character in the same ledger only when exactly one stable identity claims the identical GUID within the session's project and region, and no known class or non-empty realm name contradicts it. The GUID is never parsed and no realm is synthesized. A recovered dimension emits one `character-identity-recovered` notice; otherwise each affected craft is rejected with `unknown-character-identity` naming the session, character dimension, realm key and reason, without printing the GUID. The source ledger is not modified.

Recipe/item IDs remain Blizzard numeric IDs scoped by `GameContext`. Recovered recipe IDs are accepted only when the source has recorded them (or when rows were deliberately grouped by this adapter's companion metadata). No recipe fingerprints, content-era namespaces, catalog integration, GUID identities, or cross-game equivalence are introduced.

## Serialization, rollups, and limitations

The writer emits schema 5 with collision-free local IDs and one detail row per logical craft. Multi-output exports use `attemptKind = "restored-operation"`, native `outputs`, and explicit companion identity. These rows cannot become live salvage correlation tokens. A canonical-compatible callback evidence set is preserved; canonical-only output rows use `companionOutputObservationsPresent = false`, so loader-required synthetic rows are never claimed as original callback evidence. If several or incompatible evidence variants cannot fit the single native callback list, the writer reports that limitation and retains them in Companion history. Ambiguous canonical quantities require compatible callback evidence or export fails rather than fabricating a callback. Legacy schema-4 companion grouping remains readable and conflicting shared facts remain errors. Namespaced source IDs and precise timestamps survive supported round trips.

Complete input evidence without an original native request is exported as `companionInputsComplete = true`, never as native `inputComplete` and never with an invented `requestId`, quote, or request row. Core accepts this marker only in schema 5, only as a boolean, and only when no native request/input-complete claim is present. It contributes once to `inputCompleteCount`; `matchedCraftCount` and matched material-savings populations still require native request-backed `inputComplete`, authoritative Resourcefulness evidence, and the existing eligibility gates. Unknown inputs omit the marker; explicitly incomplete Companion evidence may use `false`.

Before returning content, the writer reparses it and checks exact semantic equality of all retained canonical craft observations. Unsafe integer quantities/rollup sums and unrepresentable fractional precision fail explicitly rather than returning subtly changed observations. Subsecond timestamps, independent per-craft profession/expansion classification, absent versus empty collections, and original operation/request/session provenance use companion metadata where native fields cannot represent them.

Detailed craft/reagent rows are limited to `RetentionDays` (default 60); `craftSeries`, `reagentSeries`, and `resourcefulnessSets` are regenerated from every craft observation supplied, including older observations. If the source contained rollup-only/pruned periods, the reader reports them and the writer carries that coverage warning forward when `SourceCoverage` is supplied. It does not fabricate crafts.

### Existing-target regeneration contract

`existingTargetState` is **not a lossless merge/backup API**. With an existing `ArtisanLogbookDB`, the default `SavedVariablesTargetPolicy.Reject` returns `target-regeneration-policy-required`. Explicit `Regenerate` consent enables the following guarded operation:

1. Parse the existing target and reject unsupported/invalid history or mismatched/unknown session game contexts.
2. Use Core's `CraftHistoryReconciler` to verify that **every target craft and its known evidence are already included in the supplied history**. Missing crafts, conflicts and missing enrichment return `target-history-not-reconciled`; the writer never silently ingests them on the caller's behalf.
3. Emit a `target-operational-state-regenerated` warning describing replaced/discarded row counts. Automatically diagnose aggregate-only target coverage even if the caller omitted `SourceCoverage`.
4. Preserve unrelated global assignments, ungenerated ledger settings, matching character descriptive metadata and existing configuration rows/counter allocation. Rebuild dimensions, synthetic sessions, recent craft/reagent rows, recipe-output relationships and supported rollups from canonical observations. Remove obsolete schema-1 `outcomeVersion`/`returnedReagents` fields.
5. Explicitly discard native requests, first-craft rewards, requirement rollups and original operational sessions. Retain the target ledger's capture lineage if present, and carry restored crafts' canonical identities and original provenance in Companion metadata, not as stamps on synthetic sessions. Preserve configuration snapshots and their craft links when attached source evidence is available; do not blindly merge old aggregates or invent submission facts.

Configuration rows and craft links survive supported Companion round trips, not a promise of permanent addon retention: `Ledger:Prune` removes configuration rows no longer referenced by facts. If configuration evidence was absent from the imported history, the writer does not invent a link. Unreferenced dimensions/recipe-output knowledge are regenerated rather than preserved.

C09 must preview these diagnostics, ingest/reconcile the latest target, obtain explicit restoration consent, retain a verified backup, check that WoW is not running, and perform validated filesystem replacement/recovery. None of those orchestration or filesystem actions belongs to this library. A returned-table fixture is valid reader input; existing target state must use SavedVariables global assignments.

The following limits are intentional:

- A SavedVariables ledger represents one selected `GameContext`; exporting several contexts requires one conversion per context. The writer rejects implicit multi-context selection.
- The canonical fact model does not contain historical recipe input requirements, first-craft reward observations, or every request's operational intent. Configuration snapshots are retained as source evidence, not promoted to analytical facts. First-craft reward rollups are cleared; `reagentRequirementSeries` is empty because no canonical per-craft requirement fact exists.
- Detailed `InputsComplete` and Resourcefulness completeness/source evidence use companion metadata if the old addon's native field requires request state absent from the canonical craft model. The addon's native `requests` array is not reconstructed with guessed `useConcentration` or requested counts.
- The addon rejects an explicit zero `allocatedQuantity` (its `isInteger` requires a positive integer). Canonical zero is therefore stored as `companionAllocatedQuantity = 0`, with the native field absent. Unknown remains absent, and positive allocations use the native field. Zero allocations do not create positive addon allocation coverage; the reader restores zero exactly.
- Complete Resourcefulness **does not imply native authority**: only original `ResourcefulnessEvidence = "native"` produces native/authoritative counts. Legacy complete sets stay non-authoritative. Complete false/no-proc observations are supported. Restored native facts set `materialsSavingsEligible = false`; missing historical submission/requirement eligibility cannot justify matched material-savings populations.
- Native schema-5 logical output rows eliminate the old physical-row count mismatch. Legacy source callback rows without explicit ownership remain independent; the reader does not invent a historical grouping that the addon itself cannot prove.
- Unknown-recipe single- and multi-output restoration with complete Companion-only inputs now supports whole-attempt recipe repair and aggregate transfer, tested through the real Lua 5.1 loader. Repair transfers input completeness, outputs, reagents, and Resourcefulness aggregates once; ambiguous recipe attribution remains untouched. Restored observations remain excluded from matched material-savings populations.
- Sessions are explicitly `companionSynthetic = true`, start at export time, and contain no copied historical build, addon version, locale or capabilities. Craft-level source IDs, original session/request/operation IDs and Resourcefulness provenance survive independently, even for crafts originally from different sessions. Core does not model historical session builds/timestamps/capabilities; preserving those would require a separate source-metadata contract, not falsely attributing one target session's metadata to all history. No session-history subsystem is introduced.
- Fractional legacy returned-material measurements are preserved as `decimal` in Core; Lua's numeric runtime remains IEEE-754. Values that cannot round-trip through that representation without changing the canonical observation are rejected.
- The repository has sanitized historical and synthetic cases and one sanitized live Retail subset, not a personal live export. The shared six-attempt/eight-result fixture is evidence-derived; unspecified IDs/items/configuration contents are explicit synthetic stand-ins, not a complete live trace.
- The raw schema-3 fixture has deliberately unresolved project/character metadata and is rejected, not assumed Retail. A clearly synthetic context-enriched variant exercises schema-3 conversion/loader compatibility. Schema-2 conversion is likewise exercised with a generated supported-layout case, not misrepresented as a live snapshot.
- No emergency capture stream is inferred from diagnostic traces. A future fallback recorder must supply authoritative game/character context and distinct durable observation lineage before C04/C02 can import/reconcile it safely.

No output is written to the filesystem. Callers remain responsible for choosing where returned text goes; this library never replaces a live SavedVariables file.

## Tests

From `src/companion`:

```sh
dotnet test tests/SavedVariables/Tests.SavedVariables.csproj -c Release
dotnet test tests/Core/Tests.Core.csproj -c Release
```

On Linux, tests require `lua5.1`, pass generated output through the real addon loader, exercise unknown-recipe repair and re-import, and verify native-request versus Companion-only input completeness. Cases cover schemas 1-5, zero/unknown values, single/multi-output recovery, unique/ambiguous candidates, evidence variants, canonical-only synthetic outputs, ambiguous callbacks, the shared six-attempt/eight-result scenario, and 100 seeded randomized round trips. Every truncated Lua prefix is checked for exception safety. Windows runs .NET assertions but not Lua subprocess checks.
