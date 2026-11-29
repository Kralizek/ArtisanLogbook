local root = arg[1] or "src/ArtisanLogbook_Core"
local testsRoot = arg[2] or "tests"
local addon = {}
assert(loadfile(root .. "/Storage/Ledger.lua"))("ArtisanLogbook", addon)
local Ledger = addon.Ledger
local legacyAddon = {}
assert(loadfile(testsRoot .. "/fixtures/legacy/Ledger-schema1.lua"))("ArtisanLogbook", legacyAddon)
local LegacyLedger = legacyAddon.Ledger
local fixture = assert(loadfile(testsRoot .. "/fixtures/retail-build-69933.lua"))()
local personalFixture = assert(loadfile(testsRoot .. "/fixtures/retail-personal-69933.lua"))()
local passed = 0
local maxInteger = 9007199254740991
local function rowCount(rows)
  local count = 0
  for _ in pairs(rows) do count = count + 1 end
  return count
end

local function unstamp(data)
  data.captureLineage = nil
  for _, row in ipairs(data.dimensions.sessions) do row.captureSession = nil end
  for _, row in ipairs(data.crafts) do row.captureObservation = nil end
  return data
end

local function unchangedAfter(value, action)
  local snapshots = {}
  local function capture(row)
    if type(row) ~= "table" or snapshots[row] then return end
    local snapshot = {}
    snapshots[row] = snapshot
    for key, child in pairs(row) do
      snapshot[key] = child
      capture(child)
    end
  end
  capture(value)
  local rejected, reason = action()
  assert(rejected == nil and type(reason) == "string")
  for row, snapshot in pairs(snapshots) do
    for key, child in pairs(row) do assert(snapshot[key] == child, tostring(key)) end
    for key, child in pairs(snapshot) do assert(row[key] == child, tostring(key)) end
  end
end

local function test(name, callback)
  if arg[3] and not name:find(arg[3], 1, true) then return end
  callback()
  passed = passed + 1
  print("PASS " .. name)
end

local function newLedger(options, implementation)
  local clock = { current = 1800000000 }
  function clock.wall() return clock.current end
  local ledger = assert((implementation or Ledger).New(nil, clock, options))
  local sessionId = ledger:CreateSession({
    addonVersion = "0.2.0-ledger",
    wowVersion = fixture.version,
    wowBuild = fixture.build,
    startedAt = clock.current,
    characterName = "Sanitized Crafter",
    characterGUID = "Player-Sanitized",
    realmName = "Sanitized Realm",
    capabilities = { flavor = "retail", measurements = {} },
  })
  return ledger, clock, sessionId
end

-- Schema-1 history written by the verbatim schema-1 Ledger (outcomeVersion = 2).
local function newLegacyLedger(options)
  return newLedger(options, LegacyLedger)
end

local function primaryResult(ledger, result)
  local payload = {}
  for key, value in pairs(result) do payload[key] = value end
  payload.operationID = payload.operationID or ledger.database.nextCraftId
  payload.itemID = payload.itemID or 900000
  payload.quantity = payload.quantity or 1
  if ledger.database.schemaVersion >= 2 and ledger.operationKind == nil then ledger:InvalidateCraft("CraftEnchant") end
  return ledger:RecordResult(payload)
end

local function fixtureResult(ledger, result)
  local payload = {}
  for key, value in pairs(result) do payload[key] = value end
  payload.operationID = payload.operationID or ledger.database.nextCraftId
  payload.itemID = payload.itemID or 900000
  payload.quantity = payload.quantity or 1
  return ledger:RecordResult(payload)
end

local function inputEvidence(itemIds, fixed, complete)
  local inputs = { evidenceVersion = 1, complete = complete ~= false, fixed = fixed or {}, completeItemIDs = {} }
  for _, itemId in ipairs(itemIds) do inputs.completeItemIDs[#inputs.completeItemIDs + 1] = { itemID = itemId } end
  return inputs
end

-- Converts schema-1 outcomeVersion=2 data to the pre-#21 variant (no outcome fields).
local function legacyDatabase(ledger)
  local data = ledger.database
  assert(data.schemaVersion == 1, "legacyDatabase requires schema-1 data")
  data.outcomeVersion, data.resourcefulnessSets, data.returnedReagents = nil, nil, nil
  for _, craft in ipairs(data.crafts) do
    craft.hasResourcefulnessProc, craft.resourcefulnessComplete = nil, nil
  end
  for _, row in ipairs(data.craftSeries) do
    for _, metric in ipairs({ "multicraftProcCount", "resourcefulnessProcCount", "resourcefulnessCompleteProcCount" }) do
      row[metric], row[metric .. "ObservedCount"] = nil, nil
    end
  end
  return data
end

local function reagentRow(data, itemId, recipeId)
  for _, row in ipairs(data.reagentSeries) do
    if row.itemId == itemId and (recipeId == nil or row.recipeId == recipeId) then return row end
  end
end

local function returnedQuantities(data)
  local quantities, count = {}, 0
  for _, row in ipairs(data.reagentSeries) do
    if row.returnedQuantity then
      quantities[row.itemId] = (quantities[row.itemId] or 0) + row.returnedQuantity
      count = count + 1
    end
  end
  return quantities, count
end

test("owned salvage outputs belong to one durable attempt", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1, { allocations = {
    { itemId = 245807, allocatedQuantity = 5 },
  } }))
  local first = assert(ledger:RecordResult({ operationID = 3533599395, itemID = 500, quantity = 1 }))
  local identity = assert(first.captureObservation)
  local sibling = assert(ledger:RecordResult({ operationID = 3533599395, itemID = 501, quantity = 1 }))
  assert(first.id == sibling.id and #ledger.database.crafts == 1, "one operation must be one attempt")
  assert(sibling.captureObservation == identity, "additional callbacks are not new observations")
  assert(#sibling.outputs == 2 and ledger.database.craftSeries[1].craftCount == 1)
  assert(ledger.database.craftSeries[1].outputQuantity == 2)
  assert(#ledger.database.reagents == 1 and ledger.database.reagents[1].allocatedQuantity == 5)
  assert(Ledger.New(ledger.database, clock))
end)

test("salvage six-operation eight-result evidence retains configuration and input grain across reload", function()
  local evidence = dofile(testsRoot .. "/fixtures/retail-prospecting-70448.lua")
  local ledger, clock = newLedger()
  ledger.database.nextConfigurationKey = evidence.configurationKey
  local callbacks = 0
  for _, submission in ipairs(evidence.submissions) do
    assert(ledger:SubmitSalvage(evidence.recipeId, submission.count, evidence.capture))
    for _, result in ipairs(submission.results) do
      local craft = assert(ledger:RecordResult(result))
      assert(craft.configurationKey == 197 and craft.recipeId == evidence.recipeId)
      callbacks = callbacks + 1
    end
  end
  assert(callbacks == 8 and #ledger.database.crafts == 6 and #ledger.database.reagents == 6)
  assert(ledger.recipeCounts[evidence.recipeId] == 6)
  local outputs = 0
  for _, craft in ipairs(ledger.database.crafts) do outputs = outputs + #craft.outputs end
  assert(outputs == 8 and ledger.database.reagentSeries[1].allocatedQuantity == 30)
  assert(ledger.database.craftSeries[1].craftCount == 6)
  assert(ledger.database.craftSeries[1].resourcefulnessProcCountObservedCount == 0)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(#loaded.database.crafts == 6 and loaded.database.craftSeries[1].craftCount == 6)
  assert(loaded.database.craftSeries[1].outputQuantity == ledger.database.craftSeries[1].outputQuantity)
  assert(loaded.database.reagentSeries[1].allocatedQuantity == 30)
  assert(loaded.craftById[2].outputs[2].quantity == 1 and loaded.craftById[4].outputs[2].quantity == 2)
  assert(loaded.craftById[2].configurationKey == 197 and loaded.migration == nil)
end)

test("salvage indistinguishable delivery retains both observations without inventing quantity", function()
  for _, quantity in ipairs({ 1, 2 }) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitSalvage(1231127, 1))
    local first = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1,
      concentrationSpent = 4, hasIngenuityProc = false, multicraft = 0,
      resourcesReturned = { { reagent = { itemID = 700 }, quantity = 2 } } }))
    assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = quantity,
      concentrationSpent = 4, hasIngenuityProc = false, multicraft = 0,
      resourcesReturned = { { reagent = { itemID = 700 }, quantity = 2 } } }).id == first.id)
    local row = ledger.database.craftSeries[1]
    assert(#first.outputs == 2 and first.outputAmbiguous == true and first.outputQuantity == nil)
    assert(row.craftCount == 1 and row.outputQuantityObservedCount == 0 and row.outputQuantity == nil)
    assert(row.concentrationSpent == 4 and row.concentrationSpentObservedCount == 1)
    assert(row.multicraftProcCount == 0 and row.multicraftProcCountObservedCount == 1)
    assert(row.resourcefulnessProcCount == 1 and row.resourcefulnessProcCountObservedCount == 1)
    assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 0)
    assert(ledger.database.reagentSeries[1].returnedQuantity == 2)
    assert(Ledger.New(ledger.database, clock))
  end
end)

test("salvage conflicting attempt measurements preserve raw evidence and withdraw only affected coverage", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1))
  local first = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1,
    concentrationSpent = 4, hasIngenuityProc = true, ingenuityRefund = 3,
    resourcesReturned = { { reagent = { itemID = 700 }, quantity = 2 } } }))
  assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 2,
    concentrationSpent = 5, hasIngenuityProc = false, ingenuityRefund = 3,
    resourcesReturned = { { reagent = { itemID = 700 }, quantity = 3 } } }))
  local row = ledger.database.craftSeries[1]
  assert(first.outputQuantity == 3 and row.outputQuantityObservedCount == 1)
  assert(first.concentrationSpent == nil and row.concentrationSpentObservedCount == 0)
  assert(first.hasIngenuityProc == nil and row.ingenuityProcCountObservedCount == 0)
  assert(first.outputs[1].measurements.concentrationSpent == 4 and first.outputs[2].measurements.concentrationSpent == 5)
  assert(first.hasResourcefulnessProc == true and #ledger.database.reagentSeries == 0)
  assert(first.outputs[1].returns[1].returnedQuantity == 2 and first.outputs[2].returns[1].returnedQuantity == 3)
  assert(Ledger.New(ledger.database, clock))
end)

test("salvage historical correction requires proven input ownership and is idempotent", function()
  local ledger, clock = newLedger()
  local evidence = dofile(testsRoot .. "/fixtures/retail-prospecting-70448.lua")
  assert(ledger:SubmitSalvage(evidence.recipeId, 1, evidence.capture))
  local first = assert(ledger:RecordResult({ operationID = 3533599395, itemID = 900001, quantity = 1 }))
  first.outputs, first.attemptKind = nil, nil
  local second = Ledger.CopyObservation(first)
  second.id, second.outputItemId, second.outputQuantity = 2, 900002, 2
  assert(ledger:AddDimension("item", 900002))
  ledger.database.crafts[2], ledger.database.nextCraftId = second, 3
  local row = ledger.database.craftSeries[1]
  row.craftCount, row.outputQuantityObservedCount, row.outputQuantity = 2, 2, 3
  ledger.database.schemaVersion = 4
  local saved = unstamp(Ledger.CopyObservation(ledger.database))
  local loaded = assert(Ledger.New(saved, clock))
  assert(saved.schemaVersion == 4 and #saved.crafts == 2)
  assert(#loaded.database.crafts == 1 and loaded.database.nextCraftId == 3)
  assert(loaded.database.crafts[1].outputs[2].legacyCraftId == 2)
  assert(loaded.database.craftSeries[1].craftCount == 1 and loaded.database.craftSeries[1].outputQuantity == 3)
  assert(loaded.database.reagentSeries[1].allocatedQuantity == 5)
  assert(loaded.migration.correctedAttemptCount == 1 and loaded.migration.mergedOutputCount == 1)
  local reloaded = assert(Ledger.New(loaded.database, clock))
  assert(reloaded.migration == nil and #reloaded.database.crafts == 1)
  saved.crafts[2].configurationKey = nil
  saved.crafts[2].configurationScope = nil
  saved.crafts[2].statsCoverage = nil
  assert(#assert(Ledger.New(saved, clock)).database.crafts == 2)
end)

test("salvage cached delayed output amends historical aggregates after pruning without another attempt", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1, { allocations = { { itemId = 700, allocatedQuantity = 5 } } }))
  local first = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
  clock.current = clock.current + 61 * 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and ledger.recipeCounts[1231127] == 1)
  local late = assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 2 }))
  assert(late.id == first.id and #ledger.database.crafts == 1 and #late.outputs == 2)
  assert(ledger.database.craftSeries[1].craftCount == 1 and ledger.database.craftSeries[1].outputQuantity == 3)
  assert(ledger.database.reagentSeries[1].allocatedQuantity == 5 and #ledger.database.reagents == 1)
  assert(ledger.recipeCounts[1231127] == 1)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(#loaded.database.crafts == 1 and loaded.database.craftSeries[1].craftCount == 1)
  clock.current = clock.current + 61 * 86400
  loaded:Prune(clock.current)
  assert(#loaded.database.crafts == 0 and loaded.database.craftSeries[1].outputQuantity == 3)
end)

test("salvage reload never correlates an in-flight callback across session identities", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded:CreateSession({}))
  local late = assert(loaded:RecordResult({ operationID = 10, itemID = 501, quantity = 2 }))
  assert(late.recipeId == nil and late.attemptKind == nil and loaded.recipeCounts[1231127] == 1)
  assert(#loaded.database.crafts == 2 and #loaded.database.crafts[1].outputs == 1)
end)

test("salvage whole-attempt unknown recovery intersects sibling evidence and preserves measurements", function()
  for _, conflicting in ipairs({ false, true }) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitSalvage(1231127, 1, { allocations = { { itemId = 700, allocatedQuantity = 5 } } }))
    local first = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
    assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 2 }))
    first.recipeId = nil
    ledger.database.craftSeries[1].recipeId = nil
    ledger.database.reagentSeries[1].recipeId = nil
    assert(ledger:AddDimension("recipe", 1231132))
    ledger:RebuildIndexes()
    assert(ledger:LearnRecipeOutput(1231127, 500))
    assert(ledger:LearnRecipeOutput(conflicting and 1231132 or 1231127, 501))
    local repair = assert(ledger:RepairUnknownRecipes({ [500] = true, [501] = true }))
    assert(repair.repairedCount == (conflicting and 0 or 1))
    assert(ledger.database.crafts[1].recipeId == (not conflicting and 1231127 or nil))
    assert(ledger.database.craftSeries[1].craftCount == 1 and ledger.database.craftSeries[1].outputQuantity == 3)
    assert(ledger.database.reagentSeries[1].allocatedQuantity == 5)
    assert(Ledger.New(ledger.database, clock))
  end
end)

test("issue 32 original four Prospecting operations remain four attempts with six outputs", function()
  local ledger, clock = newLedger()
  -- The issue reports output names but not item IDs; operation IDs and quantities are unchanged.
  assert(ledger:SubmitSalvage(1231127, 4))
  local results = {
    { 92305409, 900101, 1 }, { 92305409, 900102, 3 },
    { 652383086, 900102, 4 },
    { 2660449560, 900101, 1 }, { 2660449560, 900103, 1 },
    { 1676882099, 900102, 3 },
  }
  for _, result in ipairs(results) do
    assert(ledger:RecordResult({ operationID = result[1], itemID = result[2], quantity = result[3] }))
  end
  assert(#ledger.database.crafts == 4 and ledger.recipeCounts[1231127] == 4)
  assert(ledger.database.craftSeries[1].craftCount == 4 and ledger.database.craftSeries[1].outputQuantity == 13)
  local expected = {
    [92305409] = { [900101] = 1, [900102] = 3 },
    [652383086] = { [900102] = 4 },
    [2660449560] = { [900101] = 1, [900103] = 1 },
    [1676882099] = { [900102] = 3 },
  }
  local expectedCounts = { [92305409] = 2, [652383086] = 1, [2660449560] = 2, [1676882099] = 1 }
  for _, craft in ipairs(ledger.database.crafts) do
    assert(craft.recipeId == 1231127 and #craft.outputs == expectedCounts[craft.gameOperationId])
    for _, output in ipairs(craft.outputs) do
      assert(expected[craft.gameOperationId][output.itemId] == output.quantity)
    end
  end
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(#loaded.database.crafts == 4 and loaded.database.craftSeries[1].craftCount == 4 and
    loaded.database.craftSeries[1].outputQuantity == 13)
end)

test("Prospecting, Crushing, Recycling and Milling share bounded CraftSalvage grouping", function()
  -- The Milling ID is a stand-in; all families use the same CraftSalvage hook.
  local families = { { "Prospecting", 1231127 }, { "Crushing", 1231132 },
    { "Recycling", 1229930 }, { "Milling", 990002 } }
  for index, family in ipairs(families) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitSalvage(family[2], 1))
    local first = assert(ledger:RecordResult({ operationID = 8000 + index, itemID = 900201, quantity = 1 }))
    local sibling = assert(ledger:RecordResult({ operationID = 8000 + index, itemID = 900202, quantity = 2 }))
    assert(sibling.id == first.id and first.recipeId == family[2])
    assert(#ledger.database.crafts == 1 and #ledger.database.crafts[1].outputs == 2)
    assert(ledger.database.craftSeries[1].craftCount == 1 and ledger.database.craftSeries[1].outputQuantity == 3)
    local loaded = assert(Ledger.New(ledger.database, clock))
    assert(#loaded.database.crafts == 1 and loaded.database.crafts[1].recipeId == family[2])
  end
end)

test("Companion input completeness moves once with a multi-output unknown attempt", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1, { allocations = { { itemId = 700, allocatedQuantity = 5 } } }))
  local first = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1,
    concentrationSpent = 4, multicraft = 1 }))
  assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 2,
    concentrationSpent = 4, multicraft = 1 }).id == first.id)

  local craft = ledger.craftById[first.id]
  unstamp(ledger.database)
  craft.recipeId = nil
  craft.attemptKind = "restored-operation"
  craft.companionCraftOrigin, craft.companionCraftObservation = "restored", "unknown-1"
  craft.companionInputsComplete = true
  craft.configurationKey, craft.configurationScope = 197, "request"
  ledger.database.configurations[197] = { useConcentration = false }
  ledger.database.nextConfigurationKey = 198
  local unknownSeries = ledger.database.craftSeries[1]
  unknownSeries.configurationKey, unknownSeries.configurationScope = craft.configurationKey, craft.configurationScope
  unknownSeries.recipeId, unknownSeries.inputCompleteCount = nil, 1
  local unknownReagentSeries = ledger.database.reagentSeries[1]
  unknownReagentSeries.recipeId = nil
  unknownReagentSeries.configurationKey, unknownReagentSeries.configurationScope =
    craft.configurationKey, craft.configurationScope
  assert(ledger:LearnRecipeOutput(1231127, 500))
  assert(ledger:LearnRecipeOutput(1231127, 501))
  ledger:RebuildIndexes()

  local loaded = assert(Ledger.New(ledger.database, clock))
  local before = loaded.database.craftSeries[1]
  assert(before.craftCount == 1 and before.inputCompleteCount == 1 and before.matchedCraftCount == 0)
  assert(before.outputQuantity == 3 and before.concentrationSpent == 4 and before.multicraftBonus == 1)
  assert(loaded.database.reagentSeries[1].allocatedQuantity == 5)
  local session = loaded.dimensionRows.session[loaded.craftById[first.id].sessionId]
  local bucket = loaded.seriesByKey[math.floor(craft.timestamp / 86400) * 86400]
  local characterGrains = bucket and bucket[session.characterDimensionId or 0]
  assert(characterGrains and characterGrains[Ledger.GrainKey(nil, loaded.craftById[first.id])],
    "Companion-restored input grain did not survive load")

  local repair = assert(loaded:RepairUnknownRecipes())
  assert(repair.repairedCount == 1 and loaded.craftById[first.id].recipeId == 1231127)
  local repaired = loaded.database.craftSeries[1]
  assert(repaired.recipeId == 1231127 and repaired.craftCount == 1)
  assert(repaired.inputCompleteCount == 1 and repaired.matchedCraftCount == 0)
  assert(repaired.outputQuantity == 3 and repaired.concentrationSpent == 4 and repaired.multicraftBonus == 1)
  assert(loaded.database.reagentSeries[1].recipeId == 1231127 and
    loaded.database.reagentSeries[1].allocatedQuantity == 5)
  assert(loaded.craftById[first.id].companionInputsComplete == true and
    loaded.craftById[first.id].configurationKey == 197 and #loaded.craftById[first.id].outputs == 2)
  assert(loaded:RepairUnknownRecipes().repairedCount == 0)

  local reloaded = assert(Ledger.New(loaded.database, clock))
  assert(reloaded:RepairUnknownRecipes().repairedCount == 0)
  assert(reloaded.database.craftSeries[1].inputCompleteCount == 1 and
    reloaded.database.craftSeries[1].matchedCraftCount == 0)
  assert(reloaded.craftById[first.id].companionInputsComplete == true and
    reloaded.craftById[first.id].configurationKey == 197 and #reloaded.craftById[first.id].outputs == 2)
end)

test("Companion input completeness cannot impersonate a native request or downgrade schemas", function()
  local ledger, clock = newLedger()
  ledger:BeginCraft(123)
  assert(ledger:SubmitCraft(123, 1, false))
  assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
  assert(ledger.database.crafts[1].requestId ~= nil)

  local malformedType = Ledger.CopyObservation(ledger.database)
  malformedType.crafts[1].companionInputsComplete = "true"
  unchangedAfter(malformedType, function() return Ledger.New(malformedType, clock) end)

  local requestConflict = Ledger.CopyObservation(ledger.database)
  requestConflict.crafts[1].companionInputsComplete = true
  unchangedAfter(requestConflict, function() return Ledger.New(requestConflict, clock) end)

  local legacy = Ledger.CopyObservation(ledger.database)
  unstamp(legacy)
  legacy.schemaVersion = 4
  legacy.crafts[1].companionInputsComplete = true
  unchangedAfter(legacy, function() return Ledger.New(legacy, clock) end)
end)

test("salvage corrupted outputs and summaries are refused without changing saved data", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
  for _, corrupt in ipairs({
    function(data) data.crafts[1].outputQuantity = 2 end,
    function(data) data.crafts[1].outputs[1].quantity = 0 end,
    function(data) data.crafts[1].outputs[1].measurements.concentrationSpent = "4" end,
    function(data) data.crafts[1].outputs[1].quantityAmbiguous = true end,
    function(data) data.crafts[1].outputs[1].legacyCraftId = data.nextCraftId end,
    function(data) data.crafts[1].lastObservedAt = "yesterday" end,
  }) do
    local data = Ledger.CopyObservation(ledger.database)
    corrupt(data)
    unchangedAfter(data, function() return Ledger.New(data, clock) end)
  end
  unchangedAfter(ledger.database, function()
    return ledger:RecordResult({ operationID = 10, itemID = 501, quantity = maxInteger })
  end)
  assert(#ledger.database.crafts[1].outputs == 1 and ledger.dimensionRows.item[501] == nil)
  ledger.database.nextCraftId = maxInteger
  assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }).id == 1)
end)

test("legacy ambiguous zero plus unavailable return does not prove false", function()
  local ledger, clock = newLegacyLedger()
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 3, quantity = 2, reagent = { itemID = 9 } },
  }))
  assert(ledger:RecordResult({ resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 0 }, { reagent = { itemID = 10 } },
  } }))
  local data = legacyDatabase(ledger)
  assert(#data.reagents == 4 and data.reagents[1].returnedQuantity == nil and
    data.reagents[2].returnedQuantity == nil and data.reagents[3].returnedQuantity == 0 and
    data.reagents[4].returnedQuantity == 0)
  local loaded = assert(Ledger.New(data, clock))
  assert(loaded.database.schemaVersion == Ledger.schemaVersion and loaded.migration.fromSchemaVersion == 1 and
    loaded.migration.toSchemaVersion == Ledger.schemaVersion)
  assert(loaded.database.crafts[1].hasResourcefulnessProc == nil)
  assert(loaded.database.crafts[1].outcomeSource == nil)
  local row = loaded.database.craftSeries[1]
  assert(row.resourcefulnessProcCountObservedCount == 0)
  assert(row.resourcefulnessCompleteProcCountObservedCount == 0)
  assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 0 and row.matchedCraftCount == 0)
  -- Allocations are durable inputs; slot 8 + 8 consolidates without slot attribution.
  assert(row.quoteObservedCount == 1 and loaded.database.crafts[1].quoteObserved == true)
  assert(row.inputCompleteCount == 0 and loaded.database.crafts[1].inputComplete == nil)
  local eight = reagentRow(loaded.database, 8)
  assert(eight.allocatedQuantity == 4 and eight.allocationCount == 1 and eight.matchedCraftCount == nil)
end)

test("legacy partial positive return is not a complete returned item set", function()
  local ledger, clock = newLegacyLedger()
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 9 } },
  }))
  assert(ledger:RecordResult({ resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 1 }, { reagent = { itemID = 9 } },
  } }))
  local data = legacyDatabase(ledger)
  assert(data.reagents[1].returnedQuantity == 1 and data.reagents[2].returnedQuantity == 0)
  local loaded = assert(Ledger.New(data, clock))
  local row = loaded.database.craftSeries[1]
  assert(row.resourcefulnessProcCount == 1 and row.resourcefulnessProcCountObservedCount == 1)
  assert(row.resourcefulnessCompleteProcCountObservedCount == 0)
  assert(#loaded.database.resourcefulnessSets == 0 and reagentRow(loaded.database, 8).returnedQuantity == 1)
  assert(reagentRow(loaded.database, 9).returnedQuantity == nil and reagentRow(loaded.database, 9).allocatedQuantity == 2)
  assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 0 and row.matchedCraftCount == 0)
  assert(Ledger.New(loaded.database, clock))
end)

test("legacy positive fractional return cannot become an observed no proc", function()
  local ledger, clock = newLegacyLedger()
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 3, quantity = 2, reagent = { itemID = 9 } },
  }))
  assert(ledger:RecordResult({ resourcesReturned = { { reagent = { itemID = 8 }, quantity = 0.5 } } }))
  local data = legacyDatabase(ledger)
  assert(data.reagents[1].returnedQuantity == nil and data.reagents[2].returnedQuantity == nil and
    data.reagents[3].returnedQuantity == 0 and data.reagents[4].returnedQuantity == 0.5)
  local loaded = assert(Ledger.New(data, clock))
  assert(loaded.database.crafts[1].hasResourcefulnessProc == true)
  assert(loaded.database.craftSeries[1].resourcefulnessProcCount == 1)
  assert(loaded.database.craftSeries[1].resourcefulnessCompleteProcCountObservedCount == 0)
  assert(reagentRow(loaded.database, 8).returnedQuantity == 0.5)
end)

test("rounded Multicraft aggregate cannot prove the pruned residual outcome", function()
  local ledger, clock = newLegacyLedger({ retentionDays = 1 })
  assert(ledger:SubmitCraft(12, 1, false))
  assert(ledger:RecordResult({ multicraft = 1 }))
  clock.current = clock.current + 2
  assert(ledger:SubmitCraft(12, 1, false))
  assert(ledger:RecordResult({ multicraft = 1e16 }))
  ledger:Prune(clock.current + 86399)
  assert(#ledger.database.crafts == 1 and ledger.database.crafts[1].multicraftBonus == 1e16)
  local loaded = assert(Ledger.New(legacyDatabase(ledger), clock))
  local row = loaded.database.craftSeries[1]
  assert(row.craftCount == 2 and row.multicraftBonus == 1e16 and row.multicraftBonusObservedCount == 2)
  assert(row.multicraftProcCount == 1 and row.multicraftProcCountObservedCount == 1)
  local versionOne = assert(LegacyLedger.New(ledger.database, clock)).database
  versionOne.outcomeVersion = 1
  versionOne.craftSeries[1].resourcefulnessCompleteProcCountObservedCount = nil
  versionOne.craftSeries[1].multicraftProcCountObservedCount = 2
  local corrected = assert(Ledger.New(versionOne, clock))
  assert(corrected.database.craftSeries[1].multicraftProcCountObservedCount == 1)
end)

test("prior PR outcome backfill drops unsupported completeness without replaying quantities", function()
  local ledger, clock = newLegacyLedger({ retentionDays = 1 })
  local function record(result)
    result.itemID = 100
    local craft = assert(ledger:RecordResult(result))
    clock.current = clock.current + 2
    return craft
  end
  record({ resourcesReturned = { { reagent = { itemID = 10 }, quantity = 3 } } })
  record({ resourcesReturned = {} })
  record({ resourcesReturned = { { reagent = { itemID = 8 }, quantity = 1 } } })
  local fractional = record({ resourcesReturned = { { reagent = { itemID = 9 }, quantity = 0.5 } } })
  ledger:Prune(1800000000 + 86401)
  local data = ledger.database
  data.outcomeVersion = 1
  for _, craft in ipairs(data.crafts) do craft.resourcefulnessComplete = nil end
  fractional.hasResourcefulnessProc = false
  local row = data.craftSeries[1]
  row.resourcefulnessCompleteProcCount, row.resourcefulnessCompleteProcCountObservedCount = nil, nil
  row.resourcefulnessProcCount, row.resourcefulnessProcCountObservedCount = 2, 4
  for index, returned in ipairs(data.returnedReagents) do
    if returned.itemId == 9 then table.remove(data.returnedReagents, index); break end
  end
  local loaded = assert(Ledger.New(data, clock))
  assert(data.outcomeVersion == 1 and fractional.hasResourcefulnessProc == false)
  assert(loaded.database.schemaVersion == Ledger.schemaVersion and loaded.database.outcomeVersion == nil)
  assert(#loaded.database.resourcefulnessSets == 0)
  row = loaded.database.craftSeries[1]
  assert(row.resourcefulnessProcCount == 3 and row.resourcefulnessProcCountObservedCount == 3)
  assert(row.resourcefulnessCompleteProcCountObservedCount == 0)
  local quantities, rows = returnedQuantities(loaded.database)
  assert(rows == 3 and quantities[8] == 1 and quantities[9] == 0.5 and quantities[10] == 3)
  loaded = assert(Ledger.New(loaded.database, clock))
  assert(loaded.database.craftSeries[1].resourcefulnessProcCount == 3)
  assert(#loaded.database.reagentSeries == 3)
  assert(loaded:AddDimension("recipe", 12))
  assert(loaded:LearnRecipeOutput(12, 100))
  assert(loaded:RepairUnknownRecipes().repairedCount == 3)
  loaded = assert(Ledger.New(loaded.database, clock))
  local known, unknown
  for _, aggregate in ipairs(loaded.database.craftSeries) do
    if aggregate.recipeId == 12 then known = aggregate else unknown = aggregate end
  end
  assert(known.resourcefulnessProcCount == 2 and known.resourcefulnessCompleteProcCountObservedCount == 0)
  assert(unknown.resourcefulnessProcCount == 1)
  clock.current = clock.current + 2 * 86400
  loaded:Prune(clock.current)
  assert(#loaded.database.crafts == 0 and #loaded.database.reagentSeries == 3)
  assert(Ledger.New(loaded.database, clock))
end)

test("outcomes record authoritative true and false with canonical return sets", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local function record(result)
    assert(ledger:SubmitCraft(12, 1, false))
    return assert(primaryResult(ledger, result))
  end
  record({ multicraft = 0, quantity = 5, hasIngenuityProc = false, ingenuityRefund = 99,
    resourcesReturned = {} })
  record({ multicraft = 3, quantity = 8, hasIngenuityProc = true, ingenuityRefund = 12,
    resourcesReturned = {
      { reagent = { itemID = 20 }, quantity = 2 },
      { reagent = { itemID = 3 }, quantity = 1 },
      { reagent = { itemID = 20 }, quantity = 3 },
    } })
  record({ resourcesReturned = {
    { reagent = { itemID = 3 }, quantity = 2 },
    { reagent = { itemID = 20 }, quantity = 4 },
  } })
  record({})
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 4 and row.multicraftProcCount == 1 and row.multicraftProcCountObservedCount == 2)
  assert(row.multicraftBonus == 3 and row.outputQuantity == 15)
  assert(row.ingenuityProcCount == 1 and row.ingenuityProcCountObservedCount == 2)
  assert(row.ingenuityRefund == 12 and row.ingenuityRefundObservedCount == 2)
  -- A validated primary result without resourcesReturned is a complete negative.
  assert(row.resourcefulnessProcCount == 2 and row.resourcefulnessProcCountObservedCount == 4)
  assert(row.resourcefulnessCompleteProcCount == 2 and row.resourcefulnessCompleteProcCountObservedCount == 4)
  assert(row.resourcefulnessAuthoritativeProcCount == 2 and row.resourcefulnessAuthoritativeProcCountObservedCount == 4)
  assert(ledger.database.crafts[4].outcomeSource == "native" and ledger.database.crafts[4].hasResourcefulnessProc == false)
  assert(#ledger.database.resourcefulnessSets == 1)
  assert(ledger.database.resourcefulnessSets[1].returnedItemSet == "3,20")
  assert(ledger.database.resourcefulnessSets[1].craftCount == 2)
  assert(ledger.database.resourcefulnessSets[1].authoritativeCraftCount == 2)
  local quantities = returnedQuantities(ledger.database)
  assert(quantities[3] == 3 and quantities[20] == 9)
  clock.current = clock.current + 86401
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and #ledger.database.reagents == 0)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.craftSeries[1].resourcefulnessProcCountObservedCount == 4)
  assert(loaded.database.resourcefulnessSets[1].craftCount == 2 and #loaded.database.reagentSeries == 2)
end)

test("legacy outcome upgrade never infers measured false Resourcefulness from absence", function()
  local ledger, clock = newLegacyLedger()
  assert(ledger:RecordResult({ multicraft = 0, resourcesReturned = {} }))
  assert(ledger:RecordResult({ multicraft = 4, resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 2 },
  } }))
  assert(ledger:RecordResult({}))
  local data = legacyDatabase(ledger)
  local loaded = assert(Ledger.New(data, clock))
  local row = loaded.database.craftSeries[1]
  assert(row.craftCount == 3 and row.multicraftProcCount == 1 and row.multicraftProcCountObservedCount == 2)
  assert(row.resourcefulnessProcCount == 1 and row.resourcefulnessProcCountObservedCount == 1)
  assert(data.outcomeVersion == nil and data.crafts[2].hasResourcefulnessProc == nil)
  local again = assert(Ledger.New(loaded.database, clock))
  assert(#again.database.resourcefulnessSets == 0)
  assert(again.database.craftSeries[1].resourcefulnessProcCountObservedCount == 1)
  data.crafts, data.reagents = {}, {}
  local pruned = assert(Ledger.New(data, clock)).database.craftSeries[1]
  assert(pruned.craftCount == 3 and pruned.multicraftProcCount == nil and pruned.resourcefulnessProcCount == nil)
  assert(pruned.multicraftProcCountObservedCount == 0 and pruned.resourcefulnessProcCountObservedCount == 0)
end)

test("legacy zeros lack completeness but singleton pruned Multicraft outcomes are provable", function()
  local ledger, clock = newLegacyLedger()
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
  }))
  assert(ledger:RecordResult({ multicraft = 0, resourcesReturned = {} }))
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
  }))
  assert(ledger:RecordResult({ multicraft = 5 }))
  assert(ledger:SubmitCraft(13, 1, false))
  assert(ledger:RecordResult({ multicraft = 2 }))
  local data = legacyDatabase(ledger)
  table.remove(data.crafts, 3)
  local loaded = assert(Ledger.New(data, clock))
  local row = loaded.database.craftSeries[1]
  assert(row.resourcefulnessProcCount == nil and row.resourcefulnessProcCountObservedCount == 0)
  assert(loaded.database.crafts[1].hasResourcefulnessProc == nil)
  assert(loaded.database.crafts[2].hasResourcefulnessProc == nil)
  assert(loaded.database.craftSeries[2].multicraftProcCount == 1)
  assert(loaded.database.craftSeries[2].multicraftProcCountObservedCount == 1)
  assert(loaded.database.craftSeries[2].resourcefulnessProcCountObservedCount == 0)
  assert(Ledger.New(loaded.database, clock))
end)

test("malformed lists keep provable positives but never claim a complete set or false", function()
  local ledger, clock = newLedger()
  assert(primaryResult(ledger, { resourcesReturned = { { reagent = { currencyID = 9 }, quantity = 2 } } }))
  assert(primaryResult(ledger, { resourcesReturned = { [2] = { reagent = { itemID = 8 }, quantity = 2 } } }))
  assert(primaryResult(ledger, { resourcesReturned = { { reagent = { itemID = 8 } } } }))
  assert(primaryResult(ledger, { resourcesReturned = { { reagent = { itemID = 8 }, quantity = 0 } } }))
  assert(primaryResult(ledger, { resourcesReturned = { { reagent = { itemID = 8 }, quantity = 2 }, {} } }))
  assert(primaryResult(ledger, { resourcesReturned = "unreadable" }))
  local crafts = ledger.database.crafts
  for _, index in ipairs({ 1, 3, 6 }) do
    assert(crafts[index].outcomeSource == "partial" and crafts[index].hasResourcefulnessProc == nil)
  end
  for _, index in ipairs({ 2, 5 }) do
    assert(crafts[index].outcomeSource == "partial" and crafts[index].hasResourcefulnessProc == true)
    assert(crafts[index].resourcefulnessComplete == nil)
  end
  assert(crafts[4].outcomeSource == "native" and crafts[4].hasResourcefulnessProc == false)
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 6 and row.resourcefulnessProcCount == 2 and row.resourcefulnessProcCountObservedCount == 3)
  assert(row.resourcefulnessCompleteProcCountObservedCount == 1 and row.resourcefulnessCompleteProcCount == 0)
  assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 1)
  assert(#ledger.database.resourcefulnessSets == 0 and reagentRow(ledger.database, 8).returnedQuantity == 4)
  assert(Ledger.New(ledger.database, clock))
end)

test("return set and quantity overflow reject the entire craft and pending consumption", function()
  for _, collection in ipairs({ "resourcefulnessSets", "reagentSeries" }) do
    local ledger = newLedger()
    local result = { operationID = 1, itemID = 900000, quantity = 1,
      resourcesReturned = { { reagent = { itemID = 8 }, quantity = 1 } } }
    assert(ledger:SubmitCraft(12, 2, false))
    assert(ledger:RecordResult(result))
    local metric = collection == "resourcefulnessSets" and "craftCount" or "returnedQuantity"
    ledger.database[collection][1][metric] = maxInteger
    result.operationID = 2
    unchangedAfter(ledger, function() return ledger:RecordResult(result) end)
  end
end)

test("repair transfers all outcome grains atomically and preserves pruned contributions", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local result = { itemID = 100, multicraft = 2, resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 2 }, { reagent = { itemID = 9 }, quantity = 3 },
  } }
  assert(primaryResult(ledger, result))
  clock.current = clock.current + 100
  assert(primaryResult(ledger, result))
  assert(ledger:AddDimension("recipe", 12))
  assert(ledger:LearnRecipeOutput(12, 100))
  clock.current = clock.current + 86301
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 1)
  assert(ledger:RepairUnknownRecipes().repairedCount == 1)
  local sets = ledger.database.resourcefulnessSets
  assert(#sets == 2 and sets[1].craftCount == 1 and sets[2].craftCount == 1)
  assert(sets[1].recipeId == nil and sets[2].recipeId == 12)
  assert(sets[1].authoritativeCraftCount == 1 and sets[2].authoritativeCraftCount == 1)
  assert(#ledger.database.reagentSeries == 4)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.craftSeries[1].resourcefulnessProcCount == 1)
  assert(loaded.database.craftSeries[2].resourcefulnessProcCount == 1)
  assert(loaded.database.craftSeries[2].resourcefulnessAuthoritativeProcCount == 1)
  assert(loaded:ClearHistory())
  assert(#loaded.database.resourcefulnessSets == 0 and #loaded.database.reagentSeries == 0)
end)

test("reload rejects malformed canonical identities and inconsistent returned aggregates", function()
  local ledger, clock = newLedger()
  assert(primaryResult(ledger, { resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 1 }, { reagent = { itemID = 9 }, quantity = 2 },
  } }))
  for _, key in ipairs({ "9,8", "8,8,9", "08,9", "8,,9", "8,99", "" }) do
    local data = assert(Ledger.New(ledger.database, clock)).database
    data.resourcefulnessSets[1].returnedItemSet = key
    unchangedAfter(data, function() return Ledger.New(data, clock) end)
  end
  local data = assert(Ledger.New(ledger.database, clock)).database
  data.resourcefulnessSets[1].craftCount = 2
  unchangedAfter(data, function() return Ledger.New(data, clock) end)
end)

local function serializedSize(value, depth)
  if type(value) == "string" then return #string.format("%q", value) end
  if type(value) ~= "table" then return #tostring(value) end
  depth = depth or 0
  local size = 3 + depth
  for key, child in pairs(value) do
    size = size + depth + 1 + 7 + serializedSize(key) + serializedSize(child, depth + 1)
  end
  return size
end

test("239-craft storage sample stays at 62 return sets and 75 item measurement rows", function()
  local function sample(implementation)
    local ledger, clock = newLedger(nil, implementation)
    for index = 1, 239 do
      local pattern = (index - 1) % 62 + 1
      local returns = { { reagent = { itemID = pattern }, quantity = 1 } }
      if pattern <= 12 then returns[2] = { reagent = { itemID = 62 + pattern }, quantity = 2 } end
      assert(ledger:SubmitCraft(12, 1, false, nil, {
        { dataSlotIndex = 1, quantity = 3, reagent = { itemID = pattern } },
        { dataSlotIndex = 2, quantity = 5, reagent = { itemID = 200 } },
      }))
      assert(primaryResult(ledger, { quantity = 5, multicraft = index % 3 == 0 and 2 or 0,
        concentrationSpent = 20, hasIngenuityProc = index % 5 == 0,
        ingenuityRefund = 10, resourcesReturned = returns }))
    end
    return ledger, clock
  end
  local ledger, clock = sample(Ledger)
  local data = ledger.database
  assert(#data.resourcefulnessSets == 62 and #data.reagentSeries == 75)
  local _, returnedRows = returnedQuantities(data)
  assert(returnedRows == 74 and reagentRow(data, 200).allocatedQuantity == 239 * 5)
  -- Returns outside the quote never remove a craft from item-level matching. Without a
  -- schematic snapshot no craft has complete recipe inputs.
  assert(data.craftSeries[1].quoteObservedCount == 239 and data.craftSeries[1].inputCompleteCount == 0)
  assert(data.craftSeries[1].matchedCraftCount == 0 and reagentRow(data, 200).matchedCraftCount == nil)
  local legacy = sample(LegacyLedger).database
  local legacyBytes, currentBytes = serializedSize(legacy), serializedSize(data)
  local started = os.clock()
  local migrated = assert(Ledger.New(legacy, clock))
  local elapsed = os.clock() - started
  local migratedBytes = serializedSize(migrated.database)
  assert(#migrated.database.resourcefulnessSets == 62 and #migrated.database.reagentSeries == 75)
  assert(migrated.database.resourcefulnessSets[1].authoritativeCraftCount == nil)
  assert(migrated.database.craftSeries[1].resourcefulnessCompleteProcCountObservedCount == 239)
  assert(migrated.database.craftSeries[1].resourcefulnessAuthoritativeProcCountObservedCount == 0)
  assert(migrated.database.craftSeries[1].quoteObservedCount == data.craftSeries[1].quoteObservedCount)
  assert(migrated.database.craftSeries[1].matchedCraftCount == 0)
  print(string.format("STORAGE synthetic 239 crafts: schema1 %d, migrated %d (+%d), fresh schema2 %d (+%d) " ..
    "estimated Lua bytes; 62 sets, 75 item rows; migration %.4fs",
    legacyBytes, migratedBytes, migratedBytes - legacyBytes, currentBytes, currentBytes - legacyBytes, elapsed))
  clock.current = clock.current + 61 * 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and #ledger.database.resourcefulnessSets == 62)
  assert(#ledger.database.reagentSeries == 75 and reagentRow(ledger.database, 200).matchedCraftCount == nil)
end)

local function replay(ledger, cases)
  for _, scenario in ipairs(cases) do
    for _, observed in ipairs(scenario.events) do
      local arguments = observed.arguments
      if observed.name == "TRADE_SKILL_CRAFT_BEGIN" then
        ledger:BeginCraft(arguments[1])
      elseif observed.name == "TRADE_SKILL_ITEM_CRAFTED_RESULT" then
        assert(ledger:RecordResult(arguments[1]))
      end
    end
  end
end

local function craftByOperation(ledger, operationId)
  for _, craft in ipairs(ledger.database.crafts) do
    if craft.gameOperationId == operationId then return craft end
  end
end

test("build-69933 replay records one fact per observed result", function()
  local ledger = newLedger()
  replay(ledger, fixture.cases)
  assert(#ledger.database.crafts == 7)
  local basic = craftByOperation(ledger, 3923109748)
  assert(basic and basic.outputQuantity == 5 and basic.outputQuality == 1)
  assert(basic.multicraftBonus == 0 and basic.concentrationSpent == 0)
  assert(basic.hasIngenuityProc == false and basic.ingenuityRefund == 65)
  assert(basic.recipeId and basic.outputItemId)
end)

test("concentration and Multicraft facts preserve the observed result fields", function()
  local ledger = newLedger()
  replay(ledger, fixture.cases)
  local concentration = craftByOperation(ledger, 660565636)
  assert(concentration and concentration.concentrationSpent == 185)
  assert(concentration.hasIngenuityProc == false and concentration.ingenuityRefund == 93)
  local multicraft = craftByOperation(ledger, 952287519)
  assert(multicraft and multicraft.multicraftBonus == 10 and multicraft.outputQuantity == 15)
  assert(multicraft.gameOperationId ~= concentration.gameOperationId)
end)

test("Resourcefulness returns create reagent facts for every returned item", function()
  local ledger = newLedger()
  replay(ledger, fixture.cases)
  assert(#ledger.database.reagents == 9)
  local craft = craftByOperation(ledger, 1373831620)
  local rows = {}
  for _, reagent in ipairs(ledger.database.reagents) do
    if reagent.craftId == craft.id then rows[#rows + 1] = reagent end
  end
  assert(#rows == 3)
  assert(rows[1].returnedQuantity == 4 and rows[2].returnedQuantity == 5 and rows[3].returnedQuantity == 6)
  assert(rows[1].allocatedQuantity == nil and rows[1].quality == nil and rows[1].source == nil)
end)

test("zero and false remain distinct from unavailable result fields", function()
  local ledger = newLedger()
  local zero = assert(ledger:RecordResult({
    operationID = 0,
    itemID = 0,
    quantity = 0,
    concentrationSpent = 0,
    multicraft = 0,
    hasIngenuityProc = false,
    ingenuityRefund = 0,
  }))
  local unknown = assert(ledger:RecordResult({}))
  assert(zero.gameOperationId == 0 and zero.outputQuantity == 0)
  assert(zero.outputItemId == 0 and ledger.database.dimensions.items[0].id == 0)
  assert(zero.concentrationSpent == 0 and zero.multicraftBonus == 0)
  assert(zero.hasIngenuityProc == false and zero.ingenuityRefund == 0)
  assert(unknown.gameOperationId == nil and unknown.outputQuantity == nil)
  assert(unknown.concentrationSpent == nil and unknown.hasIngenuityProc == nil)
end)

test("reload preserves craft IDs and session identity advances", function()
  local ledger, clock, firstSession = newLedger()
  local first = assert(ledger:RecordResult({ operationID = 10, quantity = 1 }))
  local reloaded = assert(Ledger.New(ledger.database, clock))
  local secondSession = reloaded:CreateSession({ startedAt = clock.current })
  local second = assert(reloaded:RecordResult({ operationID = 11, quantity = 1 }))
  assert(first.id == 1 and second.id == 2)
  assert(first.sessionId == firstSession and second.sessionId == secondSession)
  assert(reloaded.database.nextCraftId == 3)
end)

test("age pruning removes craft and reagent rows but leaves dimensions and IDs", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local old = assert(ledger:RecordResult({
    itemID = 50,
    resourcesReturned = { { reagent = { itemID = 51 }, quantity = 2 } },
  }))
  local dimensionCount = rowCount(ledger.database.dimensions.items)
  clock.current = clock.current + 86401
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and #ledger.database.reagents == 0)
  assert(rowCount(ledger.database.dimensions.items) == dimensionCount)
  local newer = assert(ledger:RecordResult({ quantity = 1 }))
  assert(newer.id == old.id + 1)
end)

test("capture retains all facts and keeps append-only dimensions", function()
  local ledger = newLedger()
  local itemDimension = ledger:AddDimension("item", 700)
  assert(ledger:AddDimension("item", 700, { name = "ignored" }) == itemDimension)
  local expansionId = ledger:AddDimension("expansion", "era-test", {
    displayName = "Test Era",
    chronologicalOrder = 90,
  })
  local recipeId = ledger:AddDimension("recipe", 800, {
    expansionDimensionId = expansionId,
  })
  local first = assert(ledger:RecordResult({ operationID = 1, quantity = 1,
    resourcesReturned = { { reagent = { itemID = 700 }, quantity = 1 } } }))
  local second = assert(ledger:RecordResult({ operationID = 2, quantity = 1 }))
  local third = assert(ledger:RecordResult({ operationID = 3, quantity = 1 }))
  assert(#ledger.database.crafts == 3 and ledger.database.crafts[1].id == first.id)
  assert(ledger.database.crafts[3].id == third.id and #ledger.database.reagents == 1)
  assert(ledger.database.nextCraftId == 4 and ledger.database.dimensions.items[700].id == itemDimension)
  assert(ledger.database.dimensions.recipes[800].id == recipeId)
  assert(ledger.database.dimensions.recipes[800].expansionDimensionId == expansionId)
  assert(ledger.database.dimensions.expansions[1].chronologicalOrder == 90)
  local invalidExpansion = ledger:AddDimension("item", 701, { expansionDimensionId = 999 })
  assert(invalidExpansion == nil)
  assert(first.id < second.id)
  ledger:BeginCraft(801)
  local reusedOperation = assert(ledger:RecordResult({ operationID = 1, quantity = 1 }))
  assert(reusedOperation.recipeId == nil)
end)

test("ambiguous begins and repeated or late results are retained without merging", function()
  local ledger = newLedger()
  ledger:BeginCraft(900)
  local zeroId = assert(fixtureResult(ledger, { operationID = 0, quantity = 1 }))
  assert(zeroId.recipeId == nil)
  ledger:BeginCraft(900)
  local first = assert(fixtureResult(ledger, { operationID = 42, itemID = 1, quantity = 1 }))
  local repeated = assert(fixtureResult(ledger, { operationID = 42, itemID = 1, quantity = 1 }))
  assert(first.id ~= repeated.id and first.gameOperationId == repeated.gameOperationId)

  ledger:BeginCraft(901)
  ledger:BeginCraft(902)
  local ambiguous = assert(fixtureResult(ledger, { operationID = 43, quantity = 1 }))
  assert(ambiguous.recipeId == nil)
  ledger:CancelCraft()
  ledger:BeginCraft(903)
  local later = assert(fixtureResult(ledger, { operationID = 44, quantity = 1 }))
  assert(later.recipeId == 903)
  ledger:BeginCraft(904)
  local late = assert(fixtureResult(ledger, { operationID = 42, quantity = 1 }))
  assert(late.recipeId == nil and late.gameOperationId == 42)
  ledger:BeginCraft(905)
  local missingId = assert(fixtureResult(ledger, { quantity = 1 }))
  assert(missingId.recipeId == nil)
  assert(#ledger.database.crafts == 7)
end)

test("unsupported flavor measurements remain absent", function()
  local ledger = assert(Ledger.New(nil, { wall = function() return 1800000000 end }))
  ledger:CreateSession({ capabilities = {
    flavor = "classic", events = {}, hooks = {}, measurements = {},
  } })
  local craft = assert(ledger:RecordResult({ quantity = 1 }))
  assert(craft.concentrationSpent == nil and craft.hasIngenuityProc == nil)
  assert(craft.professionId == nil and craft.recipeId == nil)
  assert(ledger.database.dimensions.sessions[1].capabilities.measurements.concentrationSpent == nil)
end)

test("newer and failed schemas are refused without changing saved data", function()
  local newer = { schemaVersion = Ledger.schemaVersion + 1, preserved = "yes" }
  local refused = Ledger.New(newer)
  assert(refused == nil and newer.schemaVersion == Ledger.schemaVersion + 1)
  assert(newer.preserved == "yes")

  local invalidLegacy = { schemaVersion = 0, crafts = false }
  local failed = Ledger.New(invalidLegacy)
  assert(failed == nil and invalidLegacy.schemaVersion == 0 and invalidLegacy.crafts == false)

  local malformedDimensions = assert(Ledger.New(nil)).database
  malformedDimensions.dimensions.items = {
    [7] = { id = 8 },
  }
  assert(Ledger.New(malformedDimensions) == nil)
end)

test("configuration conditions exclude context scope and coverage without dropping unknown fields", function()
  local personal = { context = { kind = "personal", isRecraft = false, source = "submitted-call" },
    configuration = { scope = "request", statsCoverage = "partial", stats = { baseSkill = 123.125 },
      buffsCoverage = "supported-list", buffListVersion = 1, buffs = {}, useConcentration = false } }
  local order = Ledger.CopyObservation(personal)
  order.context = { kind = "patron", isRecraft = true, source = "claimed-order" }
  order.configuration.scope, order.configuration.statsCoverage = "attempt-start", "reported"
  local first, conditions = Ledger.SplitObservation(personal)
  local second, same = Ledger.SplitObservation(order)
  assert(serializedSize(conditions) == serializedSize(same) and conditions.stats.baseSkill == same.stats.baseSkill)
  assert(first.craftType == "personal" and first.isRecraft == false and first.configurationScope == "request")
  assert(second.craftType == "patron" and second.isRecraft == true and second.configurationScope == "attempt-start")
  assert(first.statsCoverage == "partial" and second.statsCoverage == "reported")
  assert(conditions.scope == nil and conditions.statsCoverage == nil and conditions.context == nil)
  assert(conditions.buffListVersion == nil and first.buffListVersion == 1)
  assert(conditions.stats.multicraft == nil and conditions.equipment == nil and #conditions.buffs == 0)
  assert(conditions.useConcentration == false)
  conditions.stats.baseSkill = 999
  assert(personal.configuration.stats.baseSkill == 123.125)
end)

test("unified observations partition every measurement and survive pruning without stale attribution", function()
  local ledger, clock = newLedger()
  local personal = { context = { kind = "personal", source = "submitted-call", isRecraft = false },
    configuration = { scope = "request", stats = { baseSkill = 150 } } }
  local order = { context = { kind = "patron", source = "claimed-order", isRecraft = false } }
  local function craft(observation, operationId, savingsEligible)
    assert(ledger:SubmitCraft(12, 1, false, nil,
      { { dataSlotIndex = 1, reagent = { itemID = 101 }, quantity = 5 } }, nil, savingsEligible, observation))
    return assert(ledger:RecordResult({ operationID = operationId, itemID = 100, quantity = 3, multicraft = 2,
      resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } } }))
  end
  local first = craft(personal, 1, true)
  local second = craft(order, 2, false)
  assert(first.configurationKey ~= second.configurationKey and #ledger.database.craftSeries == 2)
  assert(#ledger.database.resourcefulnessSets == 2 and #ledger.database.reagentSeries == 2)
  craft(personal, 3, true)
  assert(#ledger.database.configurations == 1 and ledger.database.craftSeries[1].craftCount == 2)
  assert(ledger:SubmitCraft(12, 2, false, nil, {}, nil, true, personal))
  assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, false, order))
  local ambiguous = assert(ledger:RecordResult({ operationID = 4, itemID = 100, quantity = 1 }))
  assert(ambiguous.configurationKey == nil and ambiguous.requestId == nil)
  clock.current = clock.current + 61 * 86400
  ledger:Prune(clock.current)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(#reloaded.database.crafts == 0 and #reloaded.database.configurations == 1)
  assert(#reloaded.database.craftSeries == 3 and #reloaded.database.reagentSeries == 2)
end)

test("batch configurations require fresh begin evidence and changes invalidate only configuration", function()
  local ledger = newLedger()
  local observation = { context = { kind = "personal", source = "submitted-call" },
    configuration = { scope = "request", stats = { baseSkill = 100 } } }
  assert(ledger:SubmitCraft(12, 4, false, nil, {}, nil, true, observation))
  local first = assert(ledger:RecordResult({ operationID = 1, itemID = 100, quantity = 1 }))
  assert(first.configurationScope == "request")
  local second = assert(ledger:RecordResult({ operationID = 2, itemID = 100, quantity = 1 }))
  assert(second.configurationKey == nil and second.configurationUnavailableReason == "batch-unobserved")
  observation.configuration.scope, observation.configuration.stats.baseSkill = "attempt-start", 110
  ledger:ObserveAttempt(12, observation)
  local third = assert(ledger:RecordResult({ operationID = 3, itemID = 100, quantity = 1 }))
  assert(ledger.database.configurations[third.configurationKey].stats.baseSkill == 110)
  ledger:ObserveAttempt(12, observation)
  ledger:ConfigurationChanged(Ledger.CopyObservation(observation))
  assert(ledger.configurationChanged == nil, "unchanged snapshots must survive routine refresh events")
  local refreshed = Ledger.CopyObservation(observation)
  refreshed.configuration.stats.baseSkill = 111
  ledger:ConfigurationChanged(refreshed)
  local fourth = assert(ledger:RecordResult({ operationID = 4, itemID = 100, quantity = 1 }))
  assert(fourth.configurationKey == nil and fourth.craftType == "personal" and fourth.configurationUnavailableReason == "changed")
  assert(fourth.outcomeSource == "native")
  assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, observation))
  ledger:ObserveAttempt(12, observation)
  ledger:ConfigurationChanged(nil)
  local unavailable = assert(ledger:RecordResult({ operationID = 5, itemID = 100, quantity = 1 }))
  assert(unavailable.configurationKey == nil and unavailable.configurationUnavailableReason == "changed")
end)

test("observation validation and unknown recipe repair preserve the same evidence partitions", function()
  local ledger, clock = newLedger()
  local observation = { context = { kind = "personal", source = "submitted-call", isRecraft = false },
    configuration = { scope = "request", stats = { multicraft = { rating = 100 } } } }
  ledger:InvalidateCraft("CraftEnchant", observation)
  local craft = assert(ledger:RecordResult({ operationID = 1, itemID = 100, quantity = 1,
    resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } } }))
  assert(craft.recipeId == nil and craft.configurationKey ~= nil)
  ledger:AddDimension("recipe", 12)
  assert(ledger:LearnRecipeOutput(12, 100))
  assert(ledger:RepairUnknownRecipes())
  assert(ledger.database.craftSeries[1].recipeId == 12 and ledger.database.craftSeries[1].configurationKey == craft.configurationKey)
  assert(ledger.database.resourcefulnessSets[1].configurationKey == craft.configurationKey)
  assert(ledger.database.reagentSeries[1].configurationKey == craft.configurationKey)
  local original = ledger.database
  assert(Ledger.New(original, clock))
  original.configurations[craft.configurationKey].stats.multicraft.rating = "invalid"
  unchangedAfter(original, function() return Ledger.New(original, clock) end)
end)

test("pruning collects only orphan snapshots and never reuses surviving or deleted keys", function()
  local ledger, clock = newLedger()
  local function observation(rating, scope)
    return { context = { kind = "personal", source = "submitted-call" },
      configuration = { scope = scope or "request", stats = { multicraft = { rating = rating } } } }
  end
  local request = assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, observation(10)))
  ledger:ObserveAttempt(12, observation(11, "attempt-start"))
  local craft = assert(ledger:RecordResult({ operationID = 1, itemID = 100, quantity = 1,
    resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } } }))
  local orphan = assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, observation(12)))
  ledger:CancelCraft()
  ledger:Prune(clock.current)
  assert(ledger.database.configurations[request.configurationKey] and ledger.database.configurations[orphan.configurationKey])
  local nextKey = ledger.database.nextConfigurationKey
  clock.current = clock.current + 61 * 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and #ledger.database.requests == 0)
  assert(ledger.database.configurations[request.configurationKey] == nil)
  assert(ledger.database.configurations[orphan.configurationKey] == nil)
  assert(ledger.database.configurations[craft.configurationKey].stats.multicraft.rating == 11)
  assert(ledger.database.nextConfigurationKey == nextKey)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.configurations[craft.configurationKey])
  loaded:CreateSession({ characterGUID = "Player-Sanitized", realmName = "Sanitized Realm" })
  local repeated = assert(loaded:SubmitCraft(12, 1, false, nil, {}, nil, true, observation(11, "attempt-start")))
  assert(repeated.configurationKey == craft.configurationKey and loaded.database.nextConfigurationKey == nextKey)
  local fresh = assert(loaded:SubmitCraft(12, 1, false, nil, {}, nil, true, observation(12)))
  assert(fresh.configurationKey == nextKey and fresh.configurationKey ~= orphan.configurationKey)
  loaded:ClearHistory()
  assert(next(loaded.database.configurations) == nil and loaded.database.nextConfigurationKey == nextKey + 1)
end)

test("snapshot collection marks every retained fact request and durable aggregate root", function()
  local ledger, clock = newLedger()
  local data = ledger.database
  for key = 1, 8 do
    data.configurations[key] = { stats = { baseSkill = key } }
  end
  data.nextConfigurationKey = 9
  data.crafts = { { id = 1, timestamp = clock.current, configurationKey = 1 } }
  data.requests = { { id = 1, timestamp = clock.current, configurationKey = 2 } }
  for index, collection in ipairs({ "craftSeries", "resourcefulnessSets", "reagentSeries",
      "reagentRequirementSeries", "firstCraftRewards" }) do
    data[collection] = { { configurationKey = index + 2 } }
  end
  Ledger.Prune({ database = data, wall = clock.wall }, clock.current)
  for key = 1, 7 do assert(data.configurations[key], "lost root " .. key) end
  assert(data.configurations[8] == nil and data.nextConfigurationKey == 9)
end)

test("master schema 3 migrates to the current schema without replaying aggregates", function()
  local ledger, clock = newLedger()
  local request = assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true))
  local craft = assert(ledger:RecordResult({ operationID = 1, itemID = 100, quantity = 3,
    resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } } }))
  local data = unstamp(ledger.database)
  data.schemaVersion, data.configurations, data.nextConfigurationKey = 3, nil, nil
  local before = serializedSize(data)
  local loaded = assert(Ledger.New(data, clock))
  assert(data.schemaVersion == 3 and data.configurations == nil)
  assert(serializedSize(data) == before and data.nextConfigurationKey == nil)
  assert(loaded.database.schemaVersion == Ledger.schemaVersion and loaded.database.nextConfigurationKey == 1)
  assert(loaded.migration.fromSchemaVersion == 3 and loaded.migration.toSchemaVersion == Ledger.schemaVersion)
  assert(next(loaded.database.configurations) == nil and loaded.database.requests[1].id == request.id)
  assert(loaded.database.crafts[1].craftType == nil and loaded.database.crafts[1].configurationKey == nil)
  assert(loaded.database.crafts[1].id == craft.id and loaded.database.craftSeries[1].outputQuantity == 3)
  assert(loaded.database.resourcefulnessSets[1].craftCount == 1 and loaded.database.reagentSeries[1].returnedQuantity == 1)
  local reloaded = assert(Ledger.New(loaded.database, clock))
  assert(reloaded.migration == nil and serializedSize(reloaded.database) == serializedSize(loaded.database))
  loaded.database.crafts[1].configurationKey = 99
  unchangedAfter(loaded.database, function() return Ledger.New(loaded.database, clock) end)
end)

test("master-generated schema 3 fixture preserves every fact and aggregate through direct migration", function()
  local fixtureData = assert(loadfile(testsRoot .. "/fixtures/legacy/ledger-schema3.lua"))()
  local expected = Ledger.CopyObservation(fixtureData)
  local function same(actual, wanted)
    assert(type(actual) == type(wanted))
    if type(wanted) ~= "table" then assert(actual == wanted); return end
    for key, value in pairs(wanted) do same(actual[key], value) end
    for key in pairs(actual) do assert(wanted[key] ~= nil, tostring(key)) end
  end
  local clock = { current = 1800000000 }
  clock.wall = function() return clock.current end
  local loaded = assert(Ledger.New(fixtureData, clock))
  same(fixtureData, expected)
  expected.schemaVersion, expected.configurations, expected.nextConfigurationKey = Ledger.schemaVersion, {}, 1
  same(loaded.database, expected)
  assert(loaded.migration.fromSchemaVersion == 3 and loaded.migration.toSchemaVersion == Ledger.schemaVersion)
  same(assert(Ledger.New(loaded.database, clock)).database, expected)
  clock.current = clock.current + 61 * 86400
  loaded:Prune(clock.current)
  expected.crafts, expected.requests, expected.reagents = {}, {}, {}
  same(loaded.database, expected)
end)

test("unreleased review schemas are rejected instead of migrated", function()
  local ledger, clock = newLedger()
  local draft = ledger.database
  draft.configurations, draft.nextConfigurationKey = nil, nil
  draft.observations, draft.nextObservationKey = {}, 1
  for _, version in ipairs({ 4, 5 }) do
    draft.schemaVersion = version
    unchangedAfter(draft, function() return Ledger.New(draft, clock) end)
  end
end)

test("large valid snapshots preserve all entries strings and floating point values", function()
  local ledger, clock = newLedger()
  local configuration = { scope = "request", stats = { multicraft = {
    rating = 123.12345678901234, ratingPct = 7.987654321012345, bonusRatingPct = 0 } }, equipment = {}, finishingReagents = {} }
  for index = 1, 80 do
    configuration.finishingReagents[index] = { itemID = 1000 + index, quantity = index }
    configuration.equipment[index] = { slot = index, itemID = 1000 + index,
      guid = "Item-" .. index .. string.rep("x", 150), itemString = "item:" .. index .. string.rep(":123", 600) }
  end
  local observation = { context = { kind = "personal" }, configuration = configuration }
  local first = assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, observation))
  local second = assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, Ledger.CopyObservation(observation)))
  assert(first.configurationKey == second.configurationKey)
  local loaded = assert(Ledger.New(ledger.database, clock))
  local stored = loaded.database.configurations[first.configurationKey]
  assert(#stored.finishingReagents == 80 and stored.equipment[80].itemString == configuration.equipment[80].itemString)
  assert(stored.stats.multicraft.rating == configuration.stats.multicraft.rating)
  assert(stored.stats.multicraft.ratingPct == configuration.stats.multicraft.ratingPct)
end)

test("configuration storage growth follows cardinality without losing equipment or buff changes", function()
  local previousBytes = 0
  for _, cardinality in ipairs({ 1, 16, 256, 1024, 10000 }) do
    collectgarbage("collect")
    local ledger, clock = newLedger()
    local started, memory = os.clock(), collectgarbage("count")
    for index = 1, 10000 do
      local variant = math.floor((index - 1) * cardinality / 10000)
      local tool = variant % 2 + 1
      local buffActive = math.floor(variant / 2) % 2 == 1
      local finishingActive = math.floor(variant / 4) % 2 == 1
      local concentrate = math.floor(variant / 8) % 2 == 1
      local statVariant = math.floor(variant / 16)
      local selections = { { dataSlotIndex = 1, reagent = { itemID = 101 }, quantity = 5 } }
      if finishingActive then selections[2] = { dataSlotIndex = 2, reagent = { itemID = 222 }, quantity = 1 } end
      assert(ledger:SubmitCraft(12, 1, concentrate, nil, selections, nil, true, {
          context = { kind = "personal", source = "submitted-call", isRecraft = false },
          configuration = { scope = "request", useConcentration = concentrate, statsCoverage = "reported",
            stats = { baseSkill = 250 + statVariant / 8, bonusSkill = 20,
              multicraft = { rating = 180 + statVariant / 16, ratingPct = 12.5, bonusRatingPct = 0 },
              resourcefulness = { rating = 100 + statVariant / 32, ratingPct = 8.25, bonusRatingPct = 0 } },
            equipmentCoverage = "observed", equipment = {
              { slot = 20, itemID = 1001, guid = "Item-Sanitized-Tool-" .. tool, itemString = "item:1001:" .. tool .. ":0:0:0" },
              { slot = 21, itemID = 1002, guid = "Item-Sanitized-Accessory", itemString = "item:1002:0:0:0:0" } },
            buffsCoverage = "supported-list", buffListVersion = 1,
            buffs = buffActive and { { spellID = 432306, applications = 1 } } or {},
            finishingCoverage = "submitted", finishingReagents = finishingActive and { { itemID = 222, quantity = 1 } } or {} } }))
      assert(ledger:RecordResult({ operationID = index, itemID = 100, quantity = 2, multicraft = 1,
        resourcesReturned = index % 5 == 0 and { { reagent = { itemID = 101 }, quantity = 1 } } or nil }))
    end
    local elapsed, retainedBytes = os.clock() - started, serializedSize(ledger.database)
    collectgarbage("collect")
    local used = collectgarbage("count") - memory
    clock.current = clock.current + 61 * 86400
    local pruneStart = os.clock()
    ledger:Prune(clock.current)
    local pruneElapsed = os.clock() - pruneStart
    local reloadStart = os.clock()
    local loaded = assert(Ledger.New(ledger.database, clock))
    local reloadElapsed = os.clock() - reloadStart
    local total = 0
    for _, row in ipairs(loaded.database.craftSeries) do total = total + row.craftCount end
    assert(total == 10000 and #loaded.database.craftSeries == cardinality)
    assert(rowCount(loaded.database.configurations) == cardinality)
    local durableBytes = serializedSize(loaded.database)
    assert(durableBytes > previousBytes)
    previousBytes = durableBytes
    print(string.format("CONFIG 10000 crafts / %d configurations: capture %.2fs; retained %d bytes; runtime %.0f KiB; durable %d bytes; prune %.3fs; reload %.3fs",
      cardinality, elapsed, retainedBytes, used, durableBytes, pruneElapsed, reloadElapsed))
  end
end)

test("mixed contexts scopes and coverage reuse conditions without multiplying snapshot storage", function()
  local kinds = { "personal", "patron", "public", "guild", "personal-order", "order" }
  for _, populationCount in ipairs({ 1, 6, 48 }) do
    collectgarbage("collect")
    local ledger, clock = newLedger()
    local started, memory = os.clock(), collectgarbage("count")
    local coupled, seen = {}, {}
    for index = 1, 12000 do
      local variant = math.floor((index - 1) * populationCount / 12000)
      local kind = kinds[variant % 6 + 1]
      local recraft = math.floor(variant / 6) % 2 == 1
      local scope = math.floor(variant / 12) % 2 == 1 and "attempt-start" or "request"
      local coverage = math.floor(variant / 24) % 2 == 1 and "partial" or "reported"
      local observation = { context = { kind = kind, isRecraft = recraft,
        source = (kind == "personal" or kind == "order") and "submitted-call" or "claimed-order" },
        configuration = { scope = "request", statsCoverage = coverage, useConcentration = false,
          stats = { baseSkill = 250, bonusSkill = 20, multicraft = { rating = 180, ratingPct = 12.5, bonusRatingPct = 0 } },
          equipmentCoverage = "observed", equipment = { { slot = 20, itemID = 1001, guid = "Item-Sanitized-Tool",
            itemString = "item:1001:123:0:0:0" } }, buffsCoverage = "supported-list", buffListVersion = 1,
          buffs = { { spellID = 432306, applications = 1 } }, finishingCoverage = "submitted",
          finishingReagents = { { itemID = 222, quantity = 1 } } } }
      assert(ledger:SubmitCraft(12, 1, false, nil, { { dataSlotIndex = 1, reagent = { itemID = 101 }, quantity = 5 } },
        nil, kind == "personal", observation))
      observation.configuration.scope = scope
      if scope == "attempt-start" then ledger:ObserveAttempt(12, observation) end
      local craft = assert(ledger:RecordResult({ operationID = index, itemID = 100, quantity = 2, multicraft = 1,
        resourcesReturned = index % 5 == 0 and { { reagent = { itemID = 101 }, quantity = 1 } } or nil }))
      local key = Ledger.GrainKey(nil, craft)
      if not seen[key] then seen[key] = true; coupled[#coupled + 1] = observation end
    end
    local elapsed, retainedBytes = os.clock() - started, serializedSize(ledger.database)
    collectgarbage("collect")
    local used = collectgarbage("count") - memory
    clock.current = clock.current + 61 * 86400
    local pruneStart = os.clock()
    ledger:Prune(clock.current)
    local pruneElapsed, reloadStart = os.clock() - pruneStart, os.clock()
    local loaded = assert(Ledger.New(ledger.database, clock))
    local reloadElapsed = os.clock() - reloadStart
    assert(rowCount(loaded.database.configurations) == 1 and #loaded.database.craftSeries == populationCount)
    local total = 0
    for _, row in ipairs(loaded.database.craftSeries) do total = total + row.craftCount; assert(row.configurationKey == 1) end
    assert(total == 12000 and #coupled == populationCount)
    print(string.format("MIXED 12000 crafts / %d populations: 1 configuration; conditions %d bytes; coupled reference %d bytes; retained %d bytes; durable %d bytes; runtime %.0f KiB; capture %.2fs; prune %.3fs; reload %.3fs",
      populationCount, serializedSize(loaded.database.configurations), serializedSize(coupled), retainedBytes,
      serializedSize(loaded.database), used, elapsed, pruneElapsed, reloadElapsed))
  end
end)

test("every distinct configuration retains exact values beyond former admission limits", function()
  local ledger, clock = newLedger()
  for index = 1, 300 do
    assert(ledger:SubmitCraft(12, 1, false, nil, {}, nil, true, {
      context = { kind = "personal", source = "submitted-call", isRecraft = false },
      configuration = { scope = "request", stats = { baseSkill = index } } }))
    assert(ledger:RecordResult({ operationID = index, itemID = 100, quantity = 1 }))
  end
  assert(#ledger.database.configurations == 300)
  assert(#ledger.database.craftSeries == 300)
  local total = 0
  for _, row in ipairs(ledger.database.craftSeries) do total = total + row.craftCount end
  assert(total == 300)
  local last = ledger.database.configurations[ledger.database.crafts[300].configurationKey]
  assert(ledger.database.crafts[300].craftType == "personal" and last.stats.baseSkill == 300)
  assert(ledger.database.crafts[300].configurationUnavailableReason == nil)
  assert(Ledger.New(ledger.database, clock))
end)

test("schema 1 requires its format identity and refuses every experimental version atomically", function()
  for version = 0, 5 do
    local ledger, clock = newLedger()
    assert(ledger:SubmitCraft(12, 2, false))
    assert(ledger:RecordResult({ quantity = 2, hasIngenuityProc = true, ingenuityRefund = 3 }))
    ledger.database.schemaVersion = version
    ledger.database.schemaIdentity = nil
    clock.current = clock.current + 61 * 86400
    unchangedAfter(ledger.database, function() return Ledger.New(ledger.database, clock) end)
    if version ~= Ledger.schemaVersion and version ~= 4 then
      ledger.database.schemaIdentity = "ArtisanLogbookLedger"
      unchangedAfter(ledger.database, function() return Ledger.New(ledger.database, clock) end)
    end
  end
  for _, identity in ipairs({ "", "OtherLedger", false, 1, {} }) do
    local ledger, clock = newLedger()
    ledger.database.schemaIdentity = identity
    unchangedAfter(ledger.database, function() return Ledger.New(ledger.database, clock) end)
  end
end)

test("clean schema 2 initializes the complete model and reload does not rebuild durable totals", function()
  local ledger = assert(Ledger.New(nil))
  assert(ledger.database.schemaVersion == Ledger.schemaVersion and ledger.database.schemaIdentity == "ArtisanLogbookLedger")
  assert(ledger.database.retentionDays == 60 and ledger.database.maxCrafts == nil)
  assert(ledger.database.nextCraftId == 1 and ledger.database.nextRequestId == 1)
  assert(#ledger.database.crafts == 0 and #ledger.database.requests == 0)
  assert(#ledger.database.reagents == 0 and #ledger.database.craftSeries == 0)
  for kind, rows in pairs(ledger.dimensionRows) do
    assert(next(rows) == nil)
    if kind == "item" or kind == "recipe" or kind == "profession" then
      assert(ledger.database.nextDimensionId[kind] == nil)
    else
      assert(ledger.database.nextDimensionId[kind] == 1)
    end
  end
  local populated, clock = newLedger()
  assert(populated:RecordResult({ quantity = 4, multicraft = 2, concentrationSpent = 5,
    hasIngenuityProc = true, ingenuityRefund = 3 }))
  local first = assert(Ledger.New(populated.database, clock))
  local second = assert(Ledger.New(first.database, clock))
  assert(second.database ~= first.database and first.database ~= populated.database)
  local row = second.database.craftSeries[1]
  assert(row.craftCount == 1 and row.outputQuantity == 4 and row.multicraftBonus == 2)
  assert(row.concentrationSpent == 5 and row.ingenuityProcCount == 1 and row.ingenuityRefund == 3)
  for _, metric in ipairs({ "outputQuantity", "multicraftBonus", "concentrationSpent",
    "ingenuityProcCount", "ingenuityRefund" }) do
    assert(row[metric .. "ObservedCount"] == 1)
  end
  assert(second.currentSessionId == nil and second.pendingRequest == nil)
end)

test("dimension enrichment is monotonic, atomic, and includes expansion metadata", function()
  local ledger = newLedger()
  for _, kind in ipairs({ "realm", "character", "profession", "recipe", "item", "session", "expansion" }) do
    local key = (kind == "recipe" or kind == "item" or kind == "profession") and 700 or "sparse"
    local id = assert(ledger:AddDimension(kind, key))
    assert(ledger:AddDimension(kind, key, { name = "Known" }) == id)
    assert(ledger:AddDimension(kind, key, { name = "Known" }) == id)
    local failed, reason = ledger:AddDimension(kind, key, { name = "Conflict", extra = "no" })
    assert(failed == nil and reason:find("conflicting", 1, true))
    assert(ledger:AddDimension(kind, key, { extra = "yes" }) == id)
    assert(ledger:AddDimension(kind, key, { id = id + 1 }) == nil)
  end
  local expansion = assert(ledger:AddDimension("expansion", "era", {
    displayName = "Observed Era", chronologicalOrder = 0,
  }))
  for _, kind in ipairs({ "recipe", "item", "profession" }) do
    local id = assert(ledger:AddDimension(kind, 700, { expansionDimensionId = expansion }))
    assert(ledger.dimensionRows[kind][id].expansionDimensionId == expansion)
    assert(ledger:AddDimension(kind, 700, { expansionDimensionId = expansion }) == id)
    assert(ledger:AddDimension(kind, 700, { expansionDimensionId = 999 }) == nil)
  end
  local metadata = { capabilities = { measurements = { available = false } } }
  local session = assert(ledger:AddDimension("session", "nested", metadata))
  metadata.capabilities.measurements.available = true
  assert(ledger.dimensionRows.session[session].capabilities.measurements.available == false)
  assert(ledger:AddDimension("session", "nested", metadata) == nil)
  assert(ledger:AddDimension("session", "nested", { capabilities = { flavor = "retail" } }) == session)
  assert(ledger.dimensionRows.session[session].capabilities.flavor == "retail")
  assert(Ledger.New(ledger.database))
end)

test("every persisted reference is validated before startup can prune", function()
  local cases = {
    { "crafts", "sessionId" }, { "crafts", "recipeId" },
    { "crafts", "outputItemId" }, { "crafts", "professionId" },
    { "reagents", "craftId" }, { "reagents", "itemId" },
    { "characters", "realmDimensionId" }, { "sessions", "characterDimensionId" },
    { "sessions", "realmDimensionId" }, { "recipes", "expansionDimensionId" },
    { "items", "expansionDimensionId" }, { "professions", "expansionDimensionId" },
    { "recipes", "professionId" },
  }
  for _, reference in ipairs(cases) do
    local ledger, clock = newLedger()
    replay(ledger, fixture.cases)
    ledger:AddDimension("profession", 164)
    local data = ledger.database
    local rows = data[reference[1]] or data.dimensions[reference[1]]
    local row = reference[1] == "recipes" and rows[fixture.cases[1].events[1].arguments[1]] or
      reference[1] == "items" and rows[next(rows)] or
      reference[1] == "professions" and rows[164] or rows[1]
    row[reference[2]] = 999
    clock.current = clock.current + 200 * 86400
    local refused, reason = Ledger.New(data, clock)
    assert(refused == nil and reason:find(reference[2], 1, true), reference[2])
    assert(data.schemaVersion == Ledger.schemaVersion and #data.crafts == 7 and #data.reagents == 9)
    assert(row[reference[2]] == 999)
  end
end)

test("natural metadata names are validated before commit and reload", function()
  for _, kind in ipairs({ "recipe", "item", "profession" }) do
    local ledger = newLedger()
    assert(ledger:AddDimension(kind, 700, { name = false }) == nil)
    assert(ledger.database.dimensions[kind .. "s"][700] == nil)
    assert(ledger:AddDimension(kind, 700, { name = "Known" }) == 700)
    ledger.database.dimensions[kind .. "s"][700].name = false
    assert(Ledger.New(ledger.database) == nil)
  end
end)

test("sparse collections and missing counters cannot be silently repaired", function()
  for _, collection in ipairs({ "crafts", "reagents" }) do
    local ledger = newLedger()
    replay(ledger, fixture.cases)
    local data = ledger.database
    local rows = data[collection] or data.dimensions[collection]
    rows[2] = nil
    assert(Ledger.New(data) == nil)
    assert(rows[3] ~= nil and data.schemaVersion == Ledger.schemaVersion)
  end
  local ledger = newLedger()
  local data = ledger.database
  data.nextCraftId = nil
  assert(Ledger.New(data) == nil and data.nextCraftId == nil)
  data.nextCraftId = 100
  data.nextDimensionId.item = 100
  assert(Ledger.New(data) == nil and data.nextDimensionId.item == 100)
  data.nextDimensionId.item = nil
  data.retentionDays = false
  assert(Ledger.New(data) == nil and data.retentionDays == false)
  data.retentionDays = 180
  data.loop = data
  assert(Ledger.New(data) == nil and data.loop == data)
end)

test("dimension reference validation also rejects live invalid enrichment", function()
  local ledger = newLedger()
  for _, kind in ipairs({ "character", "session", "recipe", "item", "profession" }) do
    local key = (kind == "recipe" or kind == "item" or kind == "profession") and 700 or "target"
    local id = assert(ledger:AddDimension(kind, key))
    local field = (kind == "character" or kind == "session") and "realmDimensionId" or "expansionDimensionId"
    local counter = ledger.database.nextDimensionId[kind]
    assert(ledger:AddDimension(kind, key, { [field] = 999, name = "Must not stick" }) == nil)
    assert(ledger:AddDimension(kind, key, { name = "Valid" }) == id)
    assert(ledger.database.nextDimensionId[kind] == counter)
  end
end)

test("realm identities are scoped by runtime IDs, never inferred from names", function()
  local ledger = newLedger()
  local metadata = { projectId = 1, regionId = 1, gameRealmId = 12,
    realmName = "Shared Name", characterGUID = "Player-Test", characterName = "Crafter" }
  local first = assert(ledger:CreateSession(metadata))
  local firstRow = ledger.dimensionRows.session[first]
  local realmId = firstRow.realmDimensionId
  local characterId = firstRow.characterDimensionId
  local same = assert(ledger:CreateSession(metadata))
  assert(ledger.dimensionRows.session[same].realmDimensionId == realmId)
  assert(ledger.dimensionRows.session[same].characterDimensionId == characterId)
  metadata.regionId = 3
  local other = assert(ledger:CreateSession(metadata))
  assert(ledger.dimensionRows.session[other].realmDimensionId ~= realmId)
  assert(ledger.dimensionRows.session[other].characterDimensionId ~= characterId)
  metadata.projectId = 2
  local otherProject = assert(ledger:CreateSession(metadata))
  assert(ledger.dimensionRows.session[otherProject].realmDimensionId ~= ledger.dimensionRows.session[other].realmDimensionId)
  metadata.regionId = nil
  local unknown = assert(ledger:CreateSession(metadata))
  local unknownAgain = assert(ledger:CreateSession(metadata))
  local unresolved = ledger.dimensionRows.realm[ledger.dimensionRows.session[unknown].realmDimensionId]
  assert(unresolved.regionId == nil and unresolved.identityScope == "session")
  assert(ledger.dimensionRows.session[unknown].realmDimensionId ~= ledger.dimensionRows.session[unknownAgain].realmDimensionId)
  assert(Ledger.New(ledger.database))
end)

test("temporarily unresolved realms reuse only one verified identity for the same GUID", function()
  local ledger = newLedger()
  local resolved = { projectId = 18, regionId = 3, gameRealmId = 6941, realmName = "Realm",
    characterGUID = "Player-6941-A", characterName = "Crafter", characterClassFile = "DRUID" }
  local first = ledger.dimensionRows.session[assert(ledger:CreateSession(resolved))]
  local function fallback(overrides)
    local metadata = { projectId = 18, regionId = 3, realmName = "", characterGUID = "Player-6941-A",
      characterName = "Crafter", characterClassFile = "DRUID" }
    for field, value in pairs(overrides or {}) do metadata[field] = value end
    return ledger.dimensionRows.session[assert(ledger:CreateSession(metadata))]
  end
  local reused = fallback()
  assert(reused.realmDimensionId == first.realmDimensionId)
  assert(reused.characterDimensionId == first.characterDimensionId)
  assert(ledger.dimensionRows.realm[first.realmDimensionId].name == "Realm")
  local function unresolved(session)
    local realm = ledger.dimensionRows.realm[session.realmDimensionId]
    assert(realm.identityScope == "session" and session.characterDimensionId ~= first.characterDimensionId)
  end
  unresolved(fallback({ regionId = 1 }))
  unresolved(fallback({ projectId = 1 }))
  unresolved(fallback({ characterGUID = "Player-6941-B" }))
  unresolved(fallback({ realmName = "Another Realm" }))
  unresolved(fallback({ characterClassFile = "MAGE" }))
  assert(ledger:CreateSession({ projectId = 18, regionId = 3, gameRealmId = 7000, realmName = "Other",
    characterGUID = "Player-6941-A", characterName = "Crafter", characterClassFile = "DRUID" }))
  unresolved(fallback())
  assert(Ledger.New(ledger.database))
end)

test("a session-scoped fallback identity is replaced at login only before anything is recorded", function()
  local function unresolvedLedger()
    local ledger = newLedger()
    assert(ledger:CreateSession({ projectId = 18, regionId = 3, realmName = "",
      characterGUID = "Player-6941-New", characterName = "Newcomer", characterClassFile = "DRUID" }))
    return ledger
  end
  local resolved = { projectId = 18, regionId = 3, gameRealmId = 6941, realmName = "Realm",
    characterGUID = "Player-6941-New", characterName = "Newcomer", characterClassFile = "DRUID" }
  local ledger = unresolvedLedger()
  local session = ledger.dimensionRows.session[ledger.currentSessionId]
  local fallbackRealm, fallbackCharacter = session.realmDimensionId, session.characterDimensionId
  assert(ledger.dimensionRows.realm[fallbackRealm].identityScope == "session")

  -- Still unreadable: nothing changes and the caller may retry.
  local changed, reason = ledger:ResolveSessionIdentity({ projectId = 18, regionId = 3, realmName = "",
    characterGUID = "Player-6941-New", characterName = "Newcomer", characterClassFile = "DRUID" })
  assert(changed == false and reason == nil and session.realmDimensionId == fallbackRealm)

  assert(ledger:ResolveSessionIdentity(resolved) == true)
  local realm = ledger.dimensionRows.realm[session.realmDimensionId]
  local character = ledger.dimensionRows.character[session.characterDimensionId]
  assert(realm.key == "project:18:region:3:realm:6941" and realm.identityScope == "runtime" and realm.name == "Realm")
  assert(character.key == "project:18:region:3:realm:6941:guid:Player-6941-New" and character.realmDimensionId == realm.id)
  assert(not ledger.dimensionRows.realm[fallbackRealm] and not ledger.dimensionRows.character[fallbackCharacter])
  local fallbackKey = "unresolved:session:" .. session.key:match("%d+")
  for _, row in ipairs(ledger.database.dimensions.realms) do assert(row.id ~= fallbackRealm and row.key ~= fallbackKey) end
  for _, row in ipairs(ledger.database.dimensions.characters) do
    assert(row.id ~= fallbackCharacter and row.key:sub(1, #fallbackKey) ~= fallbackKey)
  end
  changed, reason = ledger:ResolveSessionIdentity(resolved)
  assert(changed == false and reason == "session identity is not session-scoped")
  assert(ledger:SubmitCraft(123, 1, false))
  local reloaded = assert(Ledger.New(ledger.database))
  assert(reloaded.dimensionIndex.character["project:18:region:3:realm:6941:guid:Player-6941-New"] == character.id)

  -- A later session of the same character reuses the identity resolved at login.
  local later = ledger.dimensionRows.session[assert(ledger:CreateSession({ projectId = 18, regionId = 3,
    realmName = "", characterGUID = "Player-6941-New", characterName = "Newcomer", characterClassFile = "DRUID" }))]
  assert(later.characterDimensionId == character.id)

  -- Once anything was recorded under the fallback, it is kept rather than rewritten.
  ledger = unresolvedLedger()
  assert(ledger:SubmitCraft(123, 1, false))
  changed, reason = ledger:ResolveSessionIdentity(resolved)
  assert(changed == nil and reason == "session identity cannot change while a craft is pending")
  ledger:CancelCraft()
  changed, reason = ledger:ResolveSessionIdentity(resolved)
  assert(changed == nil and reason == "session identity cannot change after crafting evidence was recorded")
  assert(ledger.dimensionRows.realm[ledger.dimensionRows.session[ledger.currentSessionId].realmDimensionId]
    .identityScope == "session")

  -- A session that already had a runtime identity is never touched.
  ledger = newLedger()
  assert(ledger:CreateSession(resolved))
  changed, reason = ledger:ResolveSessionIdentity({ projectId = 18, regionId = 3, gameRealmId = 7000,
    realmName = "Other", characterGUID = "Player-6941-New", characterName = "Newcomer", characterClassFile = "DRUID" })
  assert(changed == false and reason == "session identity is not session-scoped")
end)

test("invalid result snapshots cannot partially persist a craft", function()
  local ledger = newLedger()
  local result = { operationID = 51, itemID = 100, resourcesReturned = {} }
  result.resourcesReturned[1] = result
  assert(ledger:RecordResult(result) == nil)
  assert(#ledger.database.crafts == 0 and #ledger.database.reagents == 0)
  assert(ledger.database.nextCraftId == 1 and rowCount(ledger.database.dimensions.items) == 0)
  assert(ledger:AddDimension("item", 100, { id = 101 }) == nil)
  assert(ledger:AddDimension("item", 100))
  assert(ledger:AddDimension("item", 100, { expansionDimensionId = 999 }) == nil)
  assert(ledger.dimensionRows.item[100].expansionDimensionId == nil)
  local recorded = assert(ledger:RecordResult({ itemID = 200, resourcesReturned = {
    { reagent = { itemID = 100 }, quantity = 1 },
  } }))
  assert(recorded.outputItemId == 200 and ledger.database.reagents[1].itemId == 100)
  assert(ledger.database.nextCraftId == 2 and next(ledger.operationIndex) == nil)
  ledger.wall = function() return nil end
  assert(ledger:RecordResult({}) == nil)
  assert(ledger.database.nextCraftId == 2)
end)

test("pruning is deterministic at age boundaries with consistent indexes", function()
  local ledger, clock, sessionId = newLedger({ retentionDays = 1 })
  local first = assert(primaryResult(ledger, { operationID = 10, quantity = 1 }))
  local second = assert(primaryResult(ledger, { operationID = 10, quantity = 1,
    resourcesReturned = { { reagent = { itemID = 100 }, quantity = 0 } } }))
  clock.current = clock.current + 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 2)
  ledger.database.crafts[1], ledger.database.crafts[2] = second, first
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(#reloaded.database.crafts == 2)
  assert(reloaded.craftIds[1] == first.id and reloaded.craftIds[2] == second.id)
  assert(reloaded.craftIdsByTime[1] == first.id and reloaded.craftIdsByTime[2] == second.id)
  -- A complete all-zero return list is an observed negative and needs no reagent row.
  assert(#reloaded.database.reagents == 0 and reloaded.database.crafts[2].hasResourcefulnessProc == false)
  assert(reloaded.operationIndex[sessionId][10] == 2)
  clock.current = clock.current + 1
  reloaded:Prune(clock.current)
  assert(#reloaded.database.crafts == 0 and #reloaded.database.reagents == 0)
  assert(reloaded.operationIndex[sessionId] == nil and reloaded.database.nextCraftId == 3)
  assert(next(reloaded.craftById) == nil and next(reloaded.reagentsByCraftId) == nil)
  assert(#reloaded.craftIds == 0 and #reloaded.craftIdsByTime == 0)
  assert(rowCount(reloaded.database.dimensions.items) == 1)
end)

test("real concentration batch retains separate results with intentionally absent recipe attribution", function()
  local ledger = newLedger()
  replay(ledger, { fixture.cases[2] })
  assert(#ledger.database.crafts == 2)
  local first, second = ledger.database.crafts[1], ledger.database.crafts[2]
  assert(first.id ~= second.id and first.gameOperationId ~= second.gameOperationId)
  for _, craft in ipairs(ledger.database.crafts) do
    assert(craft.recipeId == nil)
    assert(craft.concentrationSpent == 185 and craft.hasIngenuityProc == false and craft.ingenuityRefund == 93)
    assert(craft.netConcentration == nil and craft.actualRefund == nil)
  end
end)

test("one submission snapshot links only its observed batch results", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(456, 3, false, {
    concentrationCost = 81, baseSkill = 120, baseDifficulty = 200, craftingQuality = 2,
  }, {
    { dataSlotIndex = 1, quantity = 3, reagent = { itemID = 101 }, quality = 2 },
    { dataSlotIndex = 1, quantity = 0, reagent = { itemID = 102 } },
  }))
  assert(request.id == 1 and request.requestedCount == 3 and request.useConcentration == false)
  assert(request.concentrationCost == 81 and #request.allocations == 1)
  assert(request.allocations[1].allocatedQuantity == 3 and request.allocations[1].quality == 2)
  for operationId = 1, 3 do
    local craft = assert(primaryResult(ledger, { operationID = operationId,
      concentrationSpent = 80, resourcesReturned = operationId == 1 and {
        { reagent = { itemID = 101 }, quantity = 1 },
      } or {} }))
    assert(craft.requestId == request.id and craft.concentrationSpent == 80)
  end
  assert(#ledger.database.crafts == 3 and #ledger.database.reagents == 3)
  assert(ledger.database.reagents[1].allocatedQuantity == 3)
  assert(ledger.database.reagents[1].returnedQuantity == 1)
  assert(ledger.database.reagents[2].returnedQuantity == 0)
  assert(assert(ledger:RecordResult({ operationID = 4 })).requestId == nil)
end)

test("allocations record their schematic slot role", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(456, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 3, reagent = { itemID = 101 } },
    { dataSlotIndex = 2, quantity = 1, reagent = { itemID = 102 } },
    { dataSlotIndex = 3, quantity = 1, reagent = { itemID = 103 } },
  }, { slotRoles = { [1] = "basic", [2] = "finishing", [3] = "unrecognized" } }))
  assert(request.allocations[1].reagentType == "basic")
  assert(request.allocations[2].reagentType == "finishing")
  assert(request.allocations[3].reagentType == nil)
  local reloaded = assert(Ledger.New(ledger.database, { wall = function() return 1800000000 end }))
  assert(reloaded.database.requests[1].allocations[2].reagentType == "finishing")
  ledger.database.requests[1].allocations[1].reagentType = "bogus"
  assert(Ledger.New(ledger.database, { wall = function() return 1800000000 end }) == nil)
end)

test("allocation snapshots reject zero slot and item IDs", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(456, 1, false, nil, {
    { dataSlotIndex = 0, quantity = 1, reagent = { itemID = 101 } },
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 0 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 102 } },
  }))
  assert(request.allocations and #request.allocations == 1)
  assert(request.allocations[1].dataSlotIndex == 2)
  local item = ledger.dimensionRows.item[request.allocations[1].itemId]
  assert(item.id == 102)

  local unknown = assert(ledger:SubmitCraft(457, 1, false, nil, {
    { dataSlotIndex = 0, quantity = 1, reagent = { itemID = 103 } },
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 0 } },
  }))
  assert(unknown.allocations == nil)
end)

test("sanitized personal craft replay preserves quote, allocation, returns, and partial batch", function()
  local ledger = newLedger()
  assert(personalFixture.build == fixture.build and personalFixture.version == fixture.version)
  for _, scenario in ipairs(personalFixture.cases) do
    local request = assert(ledger:SubmitCraft(scenario.recipeId, scenario.requestedCount,
      scenario.useConcentration, scenario.quote, scenario.selections))
    assert(request.requestedCount == scenario.requestedCount)
    for _, result in ipairs(scenario.results) do
      local craft = assert(fixtureResult(ledger, result))
      assert(craft.requestId == request.id and craft.recipeId == request.recipeId)
    end
    if scenario.failedQueuedOperation then ledger:CancelCraft() end
  end
  local data = ledger.database
  assert(#data.requests == 4 and #data.crafts == 6 and #data.reagents == 8)
  assert(data.requests[1].allocations[1].allocatedQuantity == 3)
  assert(data.requests[1].allocations[1].quality == 1)
  assert(data.requests[2].allocations[1].itemId ~= data.requests[1].allocations[1].itemId)
  assert(data.requests[2].useConcentration and data.requests[2].concentrationCost == 81)
  assert(data.crafts[2].concentrationSpent == 80 and data.crafts[2].hasIngenuityProc == false)
  assert(data.reagents[1].returnedQuantity == 1 and data.reagents[2].returnedQuantity == 1)
  assert(data.reagents[3].returnedQuantity == 0 and data.reagents[4].returnedQuantity == 0)
  assert(data.crafts[3].requestId == data.crafts[4].requestId)
  assert(data.crafts[4].requestId == data.crafts[5].requestId)
  assert(data.requests[4].requestedCount == 3 and data.crafts[6].requestId == data.requests[4].id)
  assert(assert(fixtureResult(ledger, { operationID = 3002 })).requestId == nil)
end)

test("new submissions supersede unfinished personal requests without guessing duplicate returns", function()
  local ledger = newLedger()
  local first = assert(ledger:SubmitCraft(1, 3, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 100 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 100 } },
  }))
  local result = assert(fixtureResult(ledger, { operationID = 4, resourcesReturned = {
    { reagent = { itemID = 100 }, quantity = 1 },
  } }))
  assert(result.requestId == first.id and #ledger.database.reagents == 3)
  assert(ledger.database.reagents[1].returnedQuantity == nil)
  assert(ledger.database.reagents[2].returnedQuantity == nil)
  assert(ledger.database.reagents[3].allocatedQuantity == nil)
  assert(ledger.database.reagents[3].returnedQuantity == 1)
  local second = assert(ledger:SubmitCraft(2, 2, false))
  local resumed = assert(fixtureResult(ledger, { operationID = 5 }))
  assert(resumed.requestId == nil and resumed.recipeId == nil and resumed.outcomeSource == "unverified")
  ledger:CancelCraft()
  ledger:SubmitCraft(3, 2, false)
  assert(assert(fixtureResult(ledger, { operationID = 5 })).requestId == nil)
  assert(assert(fixtureResult(ledger, {})).requestId == nil)
end)

test("a partial batch is superseded by a new recipe in the same session", function()
  local ledger = newLedger()
  local first = assert(ledger:SubmitCraft(101, 25, false))
  ledger:BeginCraft(101)
  assert(assert(fixtureResult(ledger, { operationID = 1 })).requestId == first.id)
  local second = assert(ledger:SubmitCraft(102, 2, false))
  for operationId = 2, 3 do
    ledger:BeginCraft(102)
    local craft = assert(fixtureResult(ledger, { operationID = operationId }))
    assert(craft.requestId == nil and craft.recipeId == nil and craft.outcomeSource == "unverified")
  end
  assert(ledger.pendingRequest == nil and ledger.requestAmbiguous == true)
  assert(ledger.database.requests[1].requestedCount == 25)
end)

test("unknown recipe repair transfers uniquely evidenced crafts and preserves durable series", function()
  local ledger, clock = newLedger()
  ledger:AddDimension("profession", 800, { name = "Sanitized Profession" })
  ledger:AddDimension("recipe", 101, { professionId = 800 })
  ledger:BeginCraft(101)
  local attributed = assert(fixtureResult(ledger, { operationID = 1, itemID = 500,
    quantity = 1, multicraft = 0, concentrationSpent = 0, hasIngenuityProc = false }))
  ledger:BeginCraft(102)
  assert(fixtureResult(ledger, { operationID = 2, itemID = 600 }))
  ledger:BeginCraft(103)
  assert(fixtureResult(ledger, { operationID = 3, itemID = 600 }))

  local request = assert(ledger:SubmitCraft(101, 1, false))
  ledger:CancelCraft()
  local function unknown(operationId, itemId, result)
    result = result or {}
    result.operationID = operationId
    result.itemID = itemId
    ledger:BeginCraft(nil)
    return assert(ledger:RecordResult(result))
  end
  local first = unknown(4, 500, { quantity = 2, multicraft = 1,
    concentrationSpent = 10, hasIngenuityProc = true, ingenuityRefund = 3 })
  local second = unknown(5, 500, { quantity = 4, concentrationSpent = 20,
    hasIngenuityProc = false })
  local ambiguous = unknown(6, 600)
  local unsupported = unknown(7, 700)
  local missingOutput = unknown(8, nil)
  local unknownSeries
  for _, row in ipairs(ledger.database.craftSeries) do
    if row.recipeId == nil then unknownSeries = row; break end
  end
  assert(unknownSeries and unknownSeries.craftCount == 5)
  unknownSeries.craftCount = unknownSeries.craftCount + 1
  unknownSeries.outputQuantity = unknownSeries.outputQuantity + 7
  unknownSeries.outputQuantityObservedCount = unknownSeries.outputQuantityObservedCount + 1

  local analysis = assert(ledger:AnalyzeUnknownRecipeRepair())
  assert(analysis.unattributedCount == 5 and analysis.repairableCount == 2)
  assert(ledger.unknownRecipeCount == 5)
  assert(analysis.ambiguousCount == 1 and analysis.insufficientEvidenceCount == 1)
  assert(analysis.missingOutputCount == 1 and #analysis.repairs == 2)
  assert(analysis.ambiguous[1].craftId == ambiguous.id)
  assert(#analysis.ambiguous[1].recipeIds == 2)
  assert(first.recipeId == nil and second.recipeId == nil)

  local originalAttributed = {
    recipeId = attributed.recipeId,
    requestId = attributed.requestId,
    outputItemId = attributed.outputItemId,
    timestamp = attributed.timestamp,
  }
  local result = assert(ledger:RepairUnknownRecipes())
  assert(result.repairedCount == 2)
  assert(ledger.unknownRecipeCount == 3)
  assert(ledger.database.schemaVersion == Ledger.schemaVersion)
  local repairedFirst, repairedSecond = ledger.craftById[first.id], ledger.craftById[second.id]
  assert(repairedFirst.recipeId == 101 and repairedSecond.recipeId == 101)
  assert(repairedSecond.requestId == nil)
  assert(ledger.craftById[ambiguous.id].recipeId == nil)
  assert(ledger.craftById[unsupported.id].recipeId == nil)
  assert(ledger.craftById[missingOutput.id].recipeId == nil)
  assert(attributed.recipeId == originalAttributed.recipeId and
    attributed.requestId == originalAttributed.requestId and
    attributed.outputItemId == originalAttributed.outputItemId and
    attributed.timestamp == originalAttributed.timestamp)
  assert(#ledger.craftIdsByRecipe[101] == 3 and ledger.recipeCounts[101] == 3)
  assert(ledger.dimensionRows.recipe[101].professionId == 800)

  local unknownAfter, targetAfter
  for _, row in ipairs(ledger.database.craftSeries) do
    if row.recipeId == nil then unknownAfter = row end
    if row.recipeId == 101 then targetAfter = row end
  end
  assert(unknownAfter and unknownAfter.craftCount == 4)
  assert(unknownAfter.outputQuantity == 7 and unknownAfter.outputQuantityObservedCount == 1)
  assert(unknownAfter.multicraftBonusObservedCount == 0 and unknownAfter.multicraftBonus == nil)
  assert(unknownAfter.concentrationSpentObservedCount == 0 and unknownAfter.concentrationSpent == nil)
  assert(unknownAfter.ingenuityProcCountObservedCount == 0 and unknownAfter.ingenuityProcCount == nil)
  assert(unknownAfter.ingenuityRefundObservedCount == 0 and unknownAfter.ingenuityRefund == nil)
  assert(targetAfter and targetAfter.craftCount == 3)
  assert(targetAfter.outputQuantity == 7 and targetAfter.outputQuantityObservedCount == 3)
  assert(targetAfter.multicraftBonus == 1 and targetAfter.multicraftBonusObservedCount == 2)
  assert(targetAfter.concentrationSpent == 30 and targetAfter.concentrationSpentObservedCount == 3)
  assert(targetAfter.ingenuityProcCount == 1 and targetAfter.ingenuityProcCountObservedCount == 3)
  assert(targetAfter.ingenuityRefund == 3 and targetAfter.ingenuityRefundObservedCount == 3)

  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.database.schemaVersion == Ledger.schemaVersion and reloaded.craftById[first.id].recipeId == 101)
  assert(reloaded.recipeCounts[101] == 3)
  assert(ledger:RepairUnknownRecipes().repairedCount == 0)
end)

test("recipe-output knowledge is idempotent, supports multiple outputs, and preserves ambiguity", function()
  local ledger = newLedger()
  local unknownX = assert(fixtureResult(ledger, { operationID = 1, itemID = 1200 }))
  local unknownY = assert(fixtureResult(ledger, { operationID = 2, itemID = 1201 }))
  ledger:BeginCraft(1100)
  assert(fixtureResult(ledger, { operationID = 3, itemID = 1200 }))
  ledger:BeginCraft(1100)
  assert(fixtureResult(ledger, { operationID = 4, itemID = 1201 }))
  ledger:BeginCraft(1100)
  assert(fixtureResult(ledger, { operationID = 5, itemID = 1200 }))
  assert(ledger.database.recipeOutputs[1100][1200] == true)
  assert(ledger.database.recipeOutputs[1100][1201] == true)
  assert(ledger.recipeOutputCount == 2)
  assert(ledger.recipeIdsByOutputItemId[1200][1100] == true)
  assert(ledger.recipeIdsByOutputItemId[1201][1100] == true)
  local analysis = assert(ledger:AnalyzeUnknownRecipeRepair())
  assert(analysis.repairableCount == 2 and analysis.ambiguousCount == 0)
  assert(ledger:RepairUnknownRecipes().repairedCount == 2)
  assert(ledger.craftById[unknownX.id].recipeId == 1100 and
    ledger.craftById[unknownY.id].recipeId == 1100)

  ledger:BeginCraft(1101)
  assert(fixtureResult(ledger, { operationID = 6, itemID = 1200 }))
  assert(ledger.database.recipeOutputs[1101][1200] == true)
  assert(ledger.recipeOutputCount == 3)
  assert(ledger.recipeIdsByOutputItemId[1200][1100] == true and
    ledger.recipeIdsByOutputItemId[1200][1101] == true)
  local ambiguous = assert(fixtureResult(ledger, { operationID = 7, itemID = 1200 }))
  analysis = assert(ledger:AnalyzeUnknownRecipeRepair())
  assert(analysis.ambiguousCount == 1 and analysis.repairableCount == 0)
  assert(ledger:RepairUnknownRecipes().repairedCount == 0)
  assert(ledger.craftById[ambiguous.id].recipeId == nil and ledger.unknownRecipeCount == 1)
  assert(ledger.database.recipeOutputs[1100][1200] == true)
end)

test("recipe-output bootstrap is idempotent and survives source-craft retention", function()
  local ledger, clock = newLegacyLedger({ retentionDays = 1 })
  ledger:BeginCraft(1300)
  assert(ledger:RecordResult({ operationID = 1, itemID = 1400, quantity = 2 }))
  assert(ledger.recipeOutputCount == 1)
  ledger.database.recipeOutputs = nil
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.schemaVersion == Ledger.schemaVersion and loaded.database.recipeOutputs ~= nil)
  assert(next(loaded.database.recipeOutputs) == nil)
  local bootstrap = assert(loaded:BootstrapRecipeOutputs())
  assert(bootstrap.learned == 1 and bootstrap.existing == 0 and bootstrap.relationshipCount == 1)
  bootstrap = assert(loaded:BootstrapRecipeOutputs())
  assert(bootstrap.learned == 0 and bootstrap.existing == 1 and bootstrap.relationshipCount == 1)
  assert(loaded.recipeIdsByOutputItemId[1400][1300] == true)

  clock.current = clock.current + 2 * 86400
  local pruned = assert(Ledger.New(loaded.database, clock))
  assert(#pruned.database.crafts == 0 and pruned.database.recipeOutputs[1300][1400] == true)
  assert(pruned.recipeIdsByOutputItemId[1400][1300] == true)
  assert(pruned:CreateSession({ startedAt = clock.current, characterName = "Later Crafter" }))
  local unknown = assert(pruned:RecordResult({ operationID = 2, itemID = 1400, quantity = 3 }))
  local analysis = assert(pruned:AnalyzeUnknownRecipeRepair())
  assert(analysis.repairableCount == 1)
  assert(pruned:RepairUnknownRecipes().repairedCount == 1)
  assert(pruned.craftById[unknown.id].recipeId == 1300 and pruned.unknownRecipeCount == 0)
  assert(pruned.database.schemaVersion == Ledger.schemaVersion and pruned.database.recipeOutputs[1300][1400] == true)
  local reloaded = assert(Ledger.New(pruned.database, clock))
  assert(reloaded.recipeIdsByOutputItemId[1400][1300] == true)
  assert(reloaded.craftById[unknown.id].recipeId == 1300)
end)

test("unknown recipe repair evidence can improve and staged index failures are atomic", function()
  local ledger = newLedger()
  ledger:BeginCraft(nil)
  local historical = assert(fixtureResult(ledger, { operationID = 1, itemID = 900 }))
  local before = assert(ledger:AnalyzeUnknownRecipeRepair())
  assert(before.insufficientEvidenceCount == 1 and before.repairableCount == 0)
  assert(ledger.unknownRecipeCount == 1)
  ledger:BeginCraft(901)
  assert(fixtureResult(ledger, { operationID = 2, itemID = 900 }))
  assert(ledger:AnalyzeUnknownRecipeRepair().repairableCount == 1)

  local database = ledger.database
  local oldRebuild = Ledger.RebuildIndexes
  Ledger.RebuildIndexes = function() error("injected staged rebuild failure") end
  local failed, reason = ledger:RepairUnknownRecipes()
  Ledger.RebuildIndexes = oldRebuild
  assert(failed == nil and reason:match("repair index staging failed"))
  assert(ledger.database == database and ledger.craftById[historical.id].recipeId == nil)
  assert(ledger.unknownRecipeCount == 1)
  assert(ledger:RepairUnknownRecipes().repairedCount == 1)
  assert(ledger.craftById[historical.id].recipeId == 901)
  assert(ledger.unknownRecipeCount == 0)
end)

test("unknown recipe count is derived on load and follows commits pruning and clear", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  for index = 1, 3 do
    ledger:BeginCraft(101)
    assert(fixtureResult(ledger, { operationID = index, itemID = 500 }))
  end
  assert(ledger.unknownRecipeCount == 0)
  ledger:BeginCraft(nil)
  local prunedUnknown = assert(fixtureResult(ledger, { operationID = 4, itemID = 600 }))
  assert(ledger.unknownRecipeCount == 1)
  ledger:BeginCraft(nil)
  assert(fixtureResult(ledger, { operationID = 5, itemID = 600 }))
  assert(ledger.unknownRecipeCount == 2)
  local database = ledger.database
  assert(database.unknownRecipeCount == nil)

  local reloaded = assert(Ledger.New(database, clock))
  assert(reloaded.database ~= database and reloaded.unknownRecipeCount == 2)
  assert(reloaded:RecordResult("invalid") == nil and reloaded.unknownRecipeCount == 2)
  reloaded.craftById[prunedUnknown.id].timestamp = clock.current - 86401
  reloaded:Prune(clock.current)
  assert(reloaded.unknownRecipeCount == 1)
  local durableUnknownSeries
  for _, row in ipairs(database.craftSeries) do
    if row.recipeId == nil then durableUnknownSeries = row end
  end
  assert(durableUnknownSeries and durableUnknownSeries.craftCount == 2)
  assert(reloaded:ClearHistory() and reloaded.unknownRecipeCount == 0)
end)

test("a late begin keeps its observed recipe without claiming the newer request", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(101, 3, false))
  local second = assert(ledger:SubmitCraft(102, 1, false))
  ledger:BeginCraft(101)
  local late = assert(fixtureResult(ledger, { operationID = 1 }))
  assert(late.requestId == nil and late.recipeId == nil)
  ledger:BeginCraft(102)
  local craft = assert(fixtureResult(ledger, { operationID = 2 }))
  assert(craft.requestId == nil and craft.recipeId == nil)
  assert(ledger.requestById[second.id] and ledger.requestById[second.id].recipeId == 102 and
    ledger.requestById[second.id].requestedCount == 1)
end)

test("a new submission clears an abandoned begin without a result", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(101, 3, false))
  ledger:BeginCraft(101)
  local second = assert(ledger:SubmitCraft(102, 1, false))
  local craft = assert(fixtureResult(ledger, { operationID = 1 }))
  assert(craft.requestId == nil and craft.recipeId == nil and craft.outcomeSource == "unverified")
end)

test("a completed batch does not obstruct a subsequent recipe", function()
  local ledger = newLedger()
  local first = assert(ledger:SubmitCraft(101, 1, false))
  assert(assert(fixtureResult(ledger, { operationID = 1 })).requestId == first.id)
  local second = assert(ledger:SubmitCraft(102, 1, false))
  assert(assert(fixtureResult(ledger, { operationID = 2 })).requestId == second.id)
end)

test("a same-recipe restart uses the latest submission and allocations", function()
  local ledger = newLedger()
  local first = assert(ledger:SubmitCraft(101, 3, false))
  assert(assert(fixtureResult(ledger, { operationID = 1 })).requestId == first.id)
  local second = assert(ledger:SubmitCraft(101, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 501 } },
  }))
  ledger:BeginCraft(101)
  local craft = assert(fixtureResult(ledger, { operationID = 2 }))
  assert(craft.requestId == nil and craft.recipeId == nil and craft.outcomeSource == "unverified")
  assert(#ledger.database.reagents == 0)
end)

test("cancelled batches and profession-window close discard pending correlation", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(101, 3, false))
  ledger:CancelCraft()
  assert(assert(fixtureResult(ledger, { operationID = 1 })).requestId == nil)
  local second = assert(ledger:SubmitCraft(102, 2, false))
  assert(assert(fixtureResult(ledger, { operationID = 2 })).requestId == nil)
  ledger:CancelCraft()
  assert(ledger.pendingRequest == nil and ledger.requestAmbiguous == nil)
  assert(assert(fixtureResult(ledger, { operationID = 3 })).requestId == nil)
  local third = assert(ledger:SubmitCraft(103, 1, false))
  assert(assert(fixtureResult(ledger, { operationID = 4 })).requestId == nil)
end)

test("a character switch cannot inherit an unfinished request", function()
  local ledger = newLedger()
  local first = assert(ledger:SubmitCraft(101, 3, false))
  local newSession = assert(ledger:CreateSession({ startedAt = 1800000001,
    characterName = "Other Crafter", characterGUID = "Player-Other", realmName = "Sanitized Realm" }))
  assert(ledger.pendingRequest == nil and ledger.requestAmbiguous == nil)
  assert(assert(fixtureResult(ledger, { operationID = 1 })).requestId == nil)
  local second = assert(ledger:SubmitCraft(102, 1, false))
  local craft = assert(fixtureResult(ledger, { operationID = 2 }))
  assert(craft.requestId == second.id and craft.sessionId == newSession and first.sessionId ~= newSession)
end)

test("authoritative begin supersedes a stale incomplete request from another recipe", function()
  local ledger = newLedger()
  local stale = assert(ledger:SubmitCraft(101, 5, true))
  ledger:BeginCraft(101)
  local first = assert(fixtureResult(ledger, { operationID = 1, quantity = 1 }))
  assert(first.requestId == stale.id and first.recipeId == 101)
  assert(ledger.pendingRequest and ledger.pendingRequest.remaining == 4)

  -- Retail can stop an incomplete batch without a close/cancel signal. A later
  -- begin for a different recipe is authoritative and must not remain unknown.
  ledger:BeginCraft(202)
  local nextCraft = assert(fixtureResult(ledger, { operationID = 2, quantity = 1 }))
  assert(nextCraft.requestId == nil and nextCraft.recipeId == nil)
  assert(ledger.pendingRequest == nil and ledger.requestAmbiguous == true)

  ledger:BeginCraft(303)
  local following = assert(fixtureResult(ledger, { operationID = 3, quantity = 1 }))
  assert(following.recipeId == nil)
end)

test("unsupported concurrent crafts cannot be superseded into personal results", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(101, 3, false))
  ledger:InvalidateCraft()
  assert(ledger:SubmitCraft(102, 1, false))
  ledger:BeginCraft(102)
  local craft = assert(fixtureResult(ledger, { operationID = 1 }))
  assert(craft.requestId == nil and craft.recipeId == nil)
  ledger:CancelCraft()
  assert(ledger:CreateSession({}))
  local nextRequest = assert(ledger:SubmitCraft(103, 1, false))
  assert(assert(fixtureResult(ledger, { operationID = 2 })).requestId == nextRequest.id)
end)

test("unsupported craft submission cannot inherit a personal request", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(456, 2, false))
  ledger:InvalidateCraft()
  ledger:BeginCraft(789)
  assert(assert(ledger:RecordResult({ operationID = 1 })).requestId == nil)
  assert(ledger.database.crafts[1].recipeId == nil)
  assert(#ledger.database.requests == 1 and #ledger.database.crafts == 1)
end)

test("unrelated quote fields cannot leak into or block a request", function()
  local ledger = newLedger()
  local quote = { concentrationCost = 0, customer = function() end }
  local request = assert(ledger:SubmitCraft(456, 1, false, quote))
  assert(request.concentrationCost == 0 and request.customer == nil)
  assert(Ledger.New(ledger.database))
end)

test("reload preserves partial returns and refuses invalid request references", function()
  local ledger, clock = newLedger()
  local result = assert(ledger:RecordResult({ operationID = 1, resourcesReturned = {
    { reagent = { itemID = 101 }, quantity = 2 },
  } }))
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.database.schemaVersion == Ledger.schemaVersion and reloaded.database.nextRequestId == 1)
  assert(#reloaded.database.requests == 0 and reloaded.database.crafts[1].id == result.id)
  assert(reloaded.database.reagents[1].allocatedQuantity == nil)
  reloaded:CreateSession({})
  local request = assert(reloaded:SubmitCraft(456, 1, false))
  assert(request.id == 1 and assert(reloaded:RecordResult({})).id == 2)
  assert(assert(Ledger.New(reloaded.database)).database.requests[1].completedCount == nil)
  for _, field in ipairs({ "requestId", "sessionId", "recipeId", "itemId" }) do
    local data = reloaded.database
    local copied = assert(Ledger.New(data)).database
    local row = field == "requestId" and copied.crafts[2] or
      field == "itemId" and copied.requests[1].allocations or copied.requests[1]
    if field == "itemId" then
      copied.requests[1].allocations = { { dataSlotIndex = 1, allocatedQuantity = 1, itemId = 999 } }
    else
      row[field] = 999
    end
    local refused = Ledger.New(copied)
    assert(refused == nil and copied.schemaVersion == Ledger.schemaVersion and copied.requests[1].id == 1, field)
  end
  local mismatched = assert(Ledger.New(reloaded.database)).database
  mismatched.crafts[2].recipeId = 999
  assert(Ledger.New(mismatched) == nil)
end)

test("request reload and pruning keep surviving references and monotonic IDs", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local first = assert(ledger:SubmitCraft(1, 2, false))
  local craft = assert(ledger:RecordResult({ operationID = 1 }))
  local reloaded = assert(Ledger.New(ledger.database, clock))
  reloaded:CreateSession({})
  assert(assert(reloaded:RecordResult({ operationID = 2 })).requestId == nil)
  assert(#reloaded.database.requests == 1 and #reloaded.database.crafts == 2)
  local second = assert(reloaded:SubmitCraft(2, 1, true))
  assert(first.id == 1 and second.id == 2 and craft.id == 1)
  clock.current = clock.current + 86401
  reloaded:Prune(clock.current)
  assert(#reloaded.database.requests == 0 and #reloaded.database.reagents == 0)
  assert(reloaded.database.nextRequestId == 3 and reloaded.database.nextCraftId == 3)
end)

test("age pruning retains an old request while a newer craft references it", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local request = assert(ledger:SubmitCraft(456, 2, false))
  clock.current = clock.current + 86401
  local craft = assert(fixtureResult(ledger, { operationID = 9 }))
  assert(craft.requestId == request.id and #ledger.database.requests == 1)
  assert(Ledger.New(ledger.database, clock))
  ledger:CancelCraft()
  clock.current = clock.current + 86401
  ledger:Prune(clock.current)
  assert(#ledger.database.requests == 0 and #ledger.database.crafts == 0)
end)

test("schema 2 refuses persisted and configured count caps", function()
  local ledger, clock = newLedger()
  for _, cap in ipairs({ false, 0, 1, 50000 }) do
    local refused, reason = Ledger.New(ledger.database, clock, { maxCrafts = cap })
    assert(refused == nil and reason:find("maxCrafts", 1, true))
    assert(ledger.database.maxCrafts == nil)
    ledger.database.maxCrafts = cap
    refused, reason = Ledger.New(ledger.database, clock)
    assert(refused == nil and reason:find("maxCrafts", 1, true))
    assert(ledger.database.schemaVersion == Ledger.schemaVersion and ledger.database.maxCrafts == cap)
    ledger.database.maxCrafts = nil
  end
end)

test("startup prunes before building runtime indexes once", function()
  local ledger, clock, sessionId = newLedger()
  local request = assert(ledger:SubmitCraft(12, 2, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 100 } },
  }))
  local old = assert(fixtureResult(ledger, { operationID = 10 }))
  clock.current = clock.current + 60 * 86400 + 1
  local retained = assert(fixtureResult(ledger, { operationID = 11 }))
  assert(#ledger.database.crafts == 2 and #ledger.database.reagents == 2)
  local orphan = assert(ledger:SubmitCraft(13, 1, false))
  orphan.timestamp = old.timestamp
  ledger:CancelCraft()
  local builds = 0
  local rebuild = Ledger.RebuildIndexes
  Ledger.RebuildIndexes = function(self)
    builds = builds + 1
    assert(self.craftById == nil and self.dimensionRows == nil and self.operationIndex == nil)
    assert(#self.database.crafts == 1 and self.database.crafts[1].id == retained.id)
    assert(#self.database.requests == 1 and #self.database.reagents == 1)
    rebuild(self)
  end
  local reloaded, reason = Ledger.New(ledger.database, clock)
  Ledger.RebuildIndexes = rebuild
  assert(reloaded, reason)
  assert(builds == 1 and #ledger.database.crafts == 2)
  assert(reloaded.craftById[old.id] == nil and reloaded.reagentsByCraftId[old.id] == nil)
  assert(reloaded.requestById[orphan.id] == nil)
  assert(reloaded.craftById[retained.id] == reloaded.database.crafts[1])
  assert(reloaded.requestById[request.id] == reloaded.database.requests[1])
  assert(reloaded.reagentsByCraftId[retained.id][1] == reloaded.database.reagents[1])
  assert(reloaded.operationIndex[sessionId][10] == nil)
  assert(reloaded.operationIndex[sessionId][11] == 1)
  assert(reloaded.pendingRequest == nil)
  reloaded.currentSessionId = sessionId
  reloaded:BeginCraft(14)
  assert(assert(reloaded:RecordResult({ operationID = 10, itemID = 900000, quantity = 1 })).recipeId == 14)
end)

test("secondary indexes track domain identities and monotonic dimension enrichment", function()
  local ledger, clock = newLedger()
  local sessionId = assert(ledger:CreateSession({}))
  local request = assert(ledger:SubmitCraft(12, 1, false))
  local craft = assert(fixtureResult(ledger, {}))
  local unknown = assert(fixtureResult(ledger, {}))
  assert(ledger.craftIdsByRecipe[12][1] == craft.id)
  assert(next(ledger.craftIdsByCharacter) == nil and next(ledger.craftIdsByRealm) == nil)
  assert(next(ledger.craftIdsByProfession) == nil and next(ledger.craftIdsByExpansion) == nil)
  local indexes = ledger.craftIdsByRecipe
  local expansion = assert(ledger:AddDimension("expansion", "era", {}))
  local otherExpansion = assert(ledger:AddDimension("expansion", "other-era", {}))
  local profession = assert(ledger:AddDimension("profession", 164, {
    expansionDimensionId = otherExpansion,
  }))
  local realm = assert(ledger:AddDimension("realm", "realm-key", {}))
  local character = assert(ledger:AddDimension("character", "character-key", {
    realmDimensionId = realm,
  }))
  assert(ledger.craftIdsByRecipe == indexes)
  assert(ledger:AddDimension("recipe", 12, {
    professionId = profession, expansionDimensionId = expansion,
  }) == request.recipeId)
  assert(ledger.craftIdsByExpansion.era[1] == craft.id)
  assert(ledger.craftIdsByExpansion["other-era"] == nil)
  assert(ledger.craftIdsByProfession[164][1] == craft.id)
  local session = ledger.dimensionRows.session[sessionId]
  assert(ledger:AddDimension("session", session.key, {
    characterDimensionId = character, realmDimensionId = realm,
  }) == sessionId)
  for _, ids in ipairs({ ledger.craftIdsByCharacter["character-key"], ledger.craftIdsByRealm["realm-key"] }) do
    assert(#ids == 2 and ids[1] == craft.id and ids[2] == unknown.id)
  end
  indexes = ledger.craftIdsByRecipe
  assert(ledger:AddDimension("recipe", 12, {
    professionId = profession, expansionDimensionId = expansion,
  }))
  assert(ledger.craftIdsByRecipe == indexes)
  assert(ledger:AddDimension("recipe", 12, { professionId = 999, name = "Conflict" }) == nil)
  assert(ledger.craftIdsByRecipe == indexes and ledger.dimensionRows.recipe[request.recipeId].name == nil)
  local override = assert(ledger:AddDimension("profession", 171))
  craft.professionId = override
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.craftIdsByProfession[164] == nil)
  assert(reloaded.craftIdsByProfession[171][1] == craft.id)
  assert(reloaded.craftIdsByExpansion.era[1] == craft.id)
end)

test("time indexes append ties and insert backdated timestamps with ID tie breaks", function()
  local ledger, clock = newLedger()
  local first = assert(ledger:RecordResult({}))
  local second = assert(ledger:RecordResult({}))
  clock.current = clock.current - 10
  local third = assert(ledger:RecordResult({}))
  local fourth = assert(ledger:RecordResult({}))
  clock.current = clock.current + 20
  local fifth = assert(ledger:RecordResult({}))
  local expected = { third.id, fourth.id, first.id, second.id, fifth.id }
  for index, id in ipairs(expected) do assert(ledger.craftIdsByTime[index] == id) end
  ledger.database.crafts[1], ledger.database.crafts[5] = fifth, first
  local reloaded = assert(Ledger.New(ledger.database, clock))
  for index, id in ipairs(expected) do
    assert(reloaded.craftIdsByTime[index] == id and reloaded.craftIds[index] == index)
    assert(reloaded.craftById[index].id == index)
  end
end)

test("metadata-only dimension enrichment never rebuilds filter indexes", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(12, 1, false))
  assert(ledger:RecordResult({ itemID = 100 }))
  local expansion = assert(ledger:AddDimension("expansion", "era", {}))
  local profession = assert(ledger:AddDimension("profession", 164))
  local session = ledger.dimensionRows.session[ledger.currentSessionId]
  local character = ledger.dimensionRows.character[session.characterDimensionId]
  local realm = ledger.dimensionRows.realm[session.realmDimensionId]
  local indexedRecipes = ledger.craftIdsByRecipe
  ledger.RebuildFilterIndexes = function() error("metadata enrichment rebuilt filter indexes") end
  local ok, reason = pcall(function()
    assert(ledger:AddDimension("recipe", 12, { name = "Recipe" }) == request.recipeId)
    assert(ledger:AddDimension("item", 100, { name = "Item", expansionDimensionId = expansion }))
    assert(ledger:AddDimension("expansion", "era", { displayName = "Era", chronologicalOrder = 1 }))
    assert(ledger:AddDimension("profession", 164, {
      name = "Profession", expansionDimensionId = expansion,
    }) == profession)
    assert(ledger:AddDimension("session", session.key, {
      locale = "enUS", capabilities = { measurements = { available = false } },
    }))
    assert(ledger:AddDimension("character", character.key, { metadata = { note = "Observed" } }))
    assert(ledger:AddDimension("realm", realm.key, { metadata = { note = "Observed" } }))
    assert(ledger.craftIdsByRecipe == indexedRecipes)
    assert(session.capabilities.measurements.available == false)
    assert(ledger.dimensionRows.recipe[request.recipeId].name == "Recipe")
  end)
  ledger.RebuildFilterIndexes = nil
  assert(ok, reason)
end)

test("pruning a backdated result does not discard its recent request", function()
  local ledger, clock = newLedger()
  local request = assert(ledger:SubmitCraft(12, 1, false))
  clock.current = clock.current - 181 * 86400
  local craft = assert(ledger:RecordResult({}))
  clock.current = request.timestamp
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.craftById[craft.id] == nil and #reloaded.database.crafts == 0)
  assert(reloaded.requestById[request.id] == reloaded.database.requests[1])
end)

test("incremental indexes are complete before the committed callback", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 100 } },
  }))
  assert(ledger.requestById[request.id] == request)
  local callbackCompleted = false
  ledger.onCraftCommitted = function(self, craft)
    assert(self.craftById[craft.id] == craft and self.database.crafts[1] == craft)
    assert(self.requestById[craft.requestId] == request)
    assert(self.reagentsByCraftId[craft.id][1] == self.database.reagents[1])
    assert(self.reagentsByCraftId[craft.id][1].returnedQuantity == 0)
    assert(self.craftIds[1] == craft.id and self.craftIdsByTime[1] == craft.id)
    assert(self.craftIdsByRecipe[12][1] == craft.id)
    assert(self.operationIndex[craft.sessionId][10] == 1)
    local series = self.database.craftSeries[1]
    local characterId = self.dimensionRows.session[craft.sessionId].characterDimensionId
    assert(series.craftCount == 1 and series.recipeId == request.recipeId)
    assert(series.characterDimensionId == characterId)
    assert(self.seriesByKey[series.bucketStart][characterId][request.recipeId] == series)
    assert(series.ingenuityProcCount == 1 and series.ingenuityProcCountObservedCount == 1)
    assert(series.ingenuityRefund == 162 and series.ingenuityRefundObservedCount == 1)
    callbackCompleted = true
  end
  assert(primaryResult(ledger, { operationID = 10, resourcesReturned = {},
    hasIngenuityProc = true, ingenuityRefund = 162 }))
  assert(callbackCompleted)
end)

test("more than 50000 crafts survive capture and reload without historical scans", function()
  local ledger, clock = newLedger()
  local selections = { { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 100 } } }
  for index = 1, 50001 do
    local request = assert(ledger:SubmitCraft(12, 1, false, nil, selections))
    local craft = assert(fixtureResult(ledger, { operationID = index, resourcesReturned = {} }))
    assert(craft.requestId == request.id)
  end
  assert(#ledger.database.crafts == 50001 and #ledger.database.requests == 50001)
  assert(#ledger.database.reagents == 50001 and #ledger.craftIdsByRecipe[12] == 50001)
  assert(#ledger.database.craftSeries == 1 and ledger.database.craftSeries[1].craftCount == 50001)
  local oldIpairs, oldPairs, oldSort, oldInsert = ipairs, pairs, table.sort, table.insert
  local forbidden = {
    [ledger.database.crafts] = true, [ledger.database.requests] = true,
    [ledger.database.reagents] = true, [ledger.craftIds] = true, [ledger.craftIdsByTime] = true,
    [ledger.craftById] = true, [ledger.requestById] = true, [ledger.reagentsByCraftId] = true,
    [ledger.database.craftSeries] = true, [ledger.seriesByKey] = true,
    [ledger.database.reagentSeries] = true, [ledger.database.resourcefulnessSets] = true,
    [ledger.reagentIndex] = true, [ledger.returnSetIndex] = true,
  }
  local function noScan() error("capture scanned or rebuilt historical state") end
  ipairs = function(rows)
    if forbidden[rows] then noScan() end
    return oldIpairs(rows)
  end
  pairs = function(rows)
    if forbidden[rows] then noScan() end
    return oldPairs(rows)
  end
  table.sort = function(rows, compare)
    if forbidden[rows] then noScan() end
    return oldSort(rows, compare)
  end
  table.insert = noScan
  ledger.Prune, ledger.RebuildIndexes, ledger.RebuildFilterIndexes = noScan, noScan, noScan
  local indexedRecipes, indexedCrafts = ledger.craftIdsByRecipe, ledger.craftById
  local ok, reason = pcall(function()
    local request = assert(ledger:SubmitCraft(12, 1, false, nil, selections))
    local craft = assert(fixtureResult(ledger, { operationID = 50002, resourcesReturned = {},
      hasIngenuityProc = true, ingenuityRefund = 162 }))
    assert(craft.requestId == request.id)
    assert(ledger.requestById[request.id] == request and ledger.craftById[craft.id] == craft)
    assert(ledger.reagentsByCraftId[craft.id][1] == ledger.database.reagents[50002])
    request = assert(ledger:SubmitCraft(13, 1, false))
    craft = assert(fixtureResult(ledger, { operationID = 50003, itemID = 101,
      hasIngenuityProc = false, ingenuityRefund = 162 }))
    assert(craft.requestId == request.id and ledger.craftIdsByRecipe[13][1] == craft.id)
  end)
  ipairs, pairs, table.sort, table.insert = oldIpairs, oldPairs, oldSort, oldInsert
  ledger.Prune, ledger.RebuildIndexes, ledger.RebuildFilterIndexes = nil, nil, nil
  assert(ok, reason)
  assert(ledger.craftIdsByRecipe == indexedRecipes and ledger.craftById == indexedCrafts)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(#reloaded.database.crafts == 50003 and #reloaded.database.requests == 50003)
  assert(#reloaded.craftIds == 50003 and #reloaded.craftIdsByTime == 50003)
  assert(#reloaded.craftIdsByRecipe[12] == 50002 and reloaded.craftIdsByRecipe[13][1] == 50003)
  assert(reloaded.craftById[50003] == reloaded.database.crafts[50003])
  assert(reloaded.requestById[50003] == reloaded.database.requests[50003])
  assert(reloaded.reagentsByCraftId[50002][1] == reloaded.database.reagents[50002])
  assert(#reloaded.database.craftSeries == 2 and reloaded.database.craftSeries[1].craftCount == 50002)
  assert(reloaded.database.craftSeries[2].craftCount == 1)
  assert(reloaded.database.craftSeries[1].ingenuityProcCount == 1)
  assert(reloaded.database.craftSeries[1].ingenuityRefund == 162)
  assert(reloaded.database.craftSeries[1].ingenuityRefundObservedCount == 1)
  assert(reloaded.database.craftSeries[2].ingenuityProcCount == 0)
  assert(reloaded.database.craftSeries[2].ingenuityRefund == 0)
  assert(reloaded.database.craftSeries[2].ingenuityRefundObservedCount == 1)
end)

test("daily series distinguish observed zero from unavailable metrics", function()
  local ledger = newLedger()
  assert(ledger:RecordResult({}))
  local series = ledger.database.craftSeries[1]
  assert(series.craftCount == 1 and series.recipeId == nil)
  for _, metric in ipairs({ "outputQuantity", "multicraftBonus", "concentrationSpent",
    "ingenuityProcCount", "ingenuityRefund" }) do
    assert(series[metric] == nil and series[metric .. "ObservedCount"] == 0)
  end
  assert(ledger:RecordResult({ quantity = 0, multicraft = 0, concentrationSpent = 0 }))
  assert(series.craftCount == 2)
  for _, metric in ipairs({ "outputQuantity", "multicraftBonus", "concentrationSpent" }) do
    assert(series[metric] == 0 and series[metric .. "ObservedCount"] == 1)
  end
  assert(ledger:RecordResult({ quantity = 5, concentrationSpent = 7, ingenuityRefund = 3,
    resourcesReturned = { { reagent = { itemID = 100 }, quantity = 2 } } }))
  assert(series.craftCount == 3 and series.outputQuantity == 5 and series.concentrationSpent == 7)
  assert(series.outputQuantityObservedCount == 2 and series.concentrationSpentObservedCount == 2)
  assert(series.multicraftBonusObservedCount == 1 and series.ingenuityRefund == nil)
  assert(series.resourcesReturned == nil and #ledger.database.craftSeries == 1)
end)

test("daily series grain uses UTC day character and optional recipe across sessions", function()
  local ledger, clock = newLedger()
  clock.current = 1800000000 - 1800000000 % 86400
  local metadata = { projectId = 1, regionId = 1, gameRealmId = 12,
    realmName = "Realm", characterGUID = "Player-Test" }
  ledger:CreateSession(metadata)
  local request = assert(ledger:SubmitCraft(12, 1, false))
  assert(fixtureResult(ledger, { quantity = 1 }))
  local first = ledger.database.craftSeries[1]
  ledger:CreateSession(metadata)
  assert(ledger:SubmitCraft(12, 1, false))
  clock.current = clock.current + 86399
  assert(fixtureResult(ledger, { quantity = 2 }))
  assert(#ledger.database.craftSeries == 1 and first.craftCount == 2 and first.outputQuantity == 3)
  clock.current = clock.current + 1
  assert(ledger:SubmitCraft(12, 1, false))
  assert(fixtureResult(ledger, {}))
  assert(#ledger.database.craftSeries == 2)
  assert(ledger.database.craftSeries[2].bucketStart == first.bucketStart + 86400)
  ledger:CreateSession({})
  assert(fixtureResult(ledger, {}))
  ledger:CreateSession({})
  assert(fixtureResult(ledger, {}))
  local unknown = ledger.database.craftSeries[3]
  assert(unknown.characterDimensionId == nil and unknown.recipeId == nil)
  assert(unknown.craftCount == 2 and ledger.seriesByKey[unknown.bucketStart][0][0] == unknown)
  assert(ledger:SubmitCraft(12, 1, false))
  assert(fixtureResult(ledger, {}))
  assert(ledger.database.craftSeries[4].characterDimensionId == nil)
  assert(ledger.database.craftSeries[4].recipeId == request.recipeId)
  metadata.characterGUID = "Player-Other"
  ledger:CreateSession(metadata)
  assert(ledger:SubmitCraft(12, 1, false))
  assert(fixtureResult(ledger, {}))
  assert(#ledger.database.craftSeries == 5)
  assert(ledger.database.craftSeries[5].characterDimensionId ~= first.characterDimensionId)
end)

test("Ogrim Ingenuity series count observed procs and only applied refunds", function()
  local cases = {
    { result = { concentrationSpent = 323, hasIngenuityProc = true, ingenuityRefund = 162 },
      proc = 1, procCoverage = 1, refund = 162, refundCoverage = 1 },
    { result = { concentrationSpent = 323, hasIngenuityProc = false, ingenuityRefund = 162 },
      proc = 0, procCoverage = 1, refund = 0, refundCoverage = 1 },
    { result = { hasIngenuityProc = false },
      proc = 0, procCoverage = 1, refund = 0, refundCoverage = 1 },
    { result = { hasIngenuityProc = true },
      proc = 1, procCoverage = 1, refundCoverage = 0 },
    { result = { ingenuityRefund = 162 }, procCoverage = 0, refundCoverage = 0 },
    { result = {}, procCoverage = 0, refundCoverage = 0 },
  }
  local combined, clock = newLedger()
  for _, case in ipairs(cases) do
    local ledger = newLedger()
    local craft = assert(ledger:RecordResult(case.result))
    local row = ledger.database.craftSeries[1]
    assert(row.ingenuityProcCount == case.proc and row.ingenuityProcCountObservedCount == case.procCoverage)
    assert(row.ingenuityRefund == case.refund and row.ingenuityRefundObservedCount == case.refundCoverage)
    assert(craft.ingenuityRefund == case.result.ingenuityRefund)
    assert(craft.concentrationSpent == case.result.concentrationSpent)
    assert(combined:RecordResult(case.result))
  end
  local row = combined.database.craftSeries[1]
  assert(row.craftCount == 6 and row.concentrationSpent == 646)
  assert(row.ingenuityProcCount == 2 and row.ingenuityProcCountObservedCount == 4)
  assert(row.ingenuityRefund == 162 and row.ingenuityRefundObservedCount == 3)
  local loaded = assert(Ledger.New(combined.database, clock)).database.craftSeries[1]
  assert(loaded.ingenuityRefund == 162 and loaded.ingenuityRefundObservedCount == 3)
end)

test("reload preserves a persisted unknown-character grain after session enrichment", function()
  local ledger, clock = newLedger()
  ledger:CreateSession({})
  ledger:BeginCraft(77)
  local craft = assert(ledger:RecordResult({
    operationID = 1, hasIngenuityProc = true, ingenuityRefund = 162,
  }))
  local row = ledger.database.craftSeries[#ledger.database.craftSeries]
  assert(row.characterDimensionId == nil and row.recipeId == craft.recipeId)

  local characterId = assert(ledger:AddDimension("character", "late-character", { name = "Late Character" }))
  local session = ledger.dimensionRows.session[craft.sessionId]
  assert(ledger:AddDimension("session", session.key, { characterDimensionId = characterId }) == session.id)
  assert(session.characterDimensionId == characterId)
  assert(row.characterDimensionId == nil)

  local reloaded = assert(Ledger.New(ledger.database, clock))
  local loadedRow = reloaded.database.craftSeries[#reloaded.database.craftSeries]
  assert(loadedRow.characterDimensionId == nil)
  assert(loadedRow.recipeId == craft.recipeId)
  assert(loadedRow.ingenuityProcCount == 1 and loadedRow.ingenuityProcCountObservedCount == 1)
  assert(loadedRow.ingenuityRefund == 162 and loadedRow.ingenuityRefundObservedCount == 1)
end)

test("reload with all detail pruned preserves all durable measures", function()
  local ledger, clock = newLedger()
  assert(ledger:RecordResult({ quantity = 2, hasIngenuityProc = false, ingenuityRefund = 162 }))
  clock.current = clock.current + 61 * 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  local row = reloaded.database.craftSeries[1]
  assert(row.craftCount == 1 and row.outputQuantity == 2 and row.outputQuantityObservedCount == 1)
  assert(row.ingenuityProcCount == 0 and row.ingenuityProcCountObservedCount == 1)
  assert(row.ingenuityRefund == 0 and row.ingenuityRefundObservedCount == 1)
end)

test("startup preserves durable history before 60 day pruning exactly once", function()
  local ledger, clock = newLedger()
  local originalTime = clock.current
  for _, age in ipairs({ 200, 61, 60, 0 }) do
    clock.current = originalTime - age * 86400
    assert(ledger:RecordResult({ quantity = age, multicraft = 0,
      hasIngenuityProc = true, ingenuityRefund = 162 }))
  end
  clock.current = originalTime
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.schemaVersion == Ledger.schemaVersion and loaded.database.retentionDays == 60)
  assert(#loaded.database.crafts == 2 and #loaded.database.craftSeries == 4)
  assert(loaded.database.craftSeries[1].outputQuantity == 200)
  assert(loaded.database.craftSeries[2].outputQuantity == 61)
  assert(#ledger.database.crafts == 4)
  local reloaded = assert(Ledger.New(loaded.database, clock))
  assert(#reloaded.database.craftSeries == 4)
  for _, row in ipairs(reloaded.database.craftSeries) do
    assert(row.craftCount == 1 and row.outputQuantityObservedCount == 1)
    assert(row.multicraftBonus == 0 and row.multicraftBonusObservedCount == 1)
    assert(row.concentrationSpent == nil and row.concentrationSpentObservedCount == 0)
    assert(row.ingenuityProcCount == 1 and row.ingenuityProcCountObservedCount == 1)
    assert(row.ingenuityRefund == 162 and row.ingenuityRefundObservedCount == 1)
  end
  reloaded:CreateSession({})
  assert(reloaded:RecordResult({ quantity = 2 }))
  assert(#reloaded.database.craftSeries == 5)
end)

test("reload preserves nondefault retention and honors an explicit 180 day override", function()
  for _, retention in ipairs({ 1, 90, 365 }) do
    local ledger, clock = newLedger({ retentionDays = retention })
    assert(assert(Ledger.New(ledger.database, clock)).database.retentionDays == retention)
  end
  local ledger, clock = newLedger()
  local reloaded = assert(Ledger.New(ledger.database, clock, { retentionDays = 180 }))
  assert(reloaded.database.retentionDays == 180)
  assert(assert(Ledger.New(reloaded.database, clock)).database.retentionDays == 180)
end)

test("series keep dimensions and enrichable metadata after all detailed facts expire", function()
  local ledger, clock = newLedger()
  local request = assert(ledger:SubmitCraft(12, 1, false))
  assert(fixtureResult(ledger, { quantity = 2 }))
  local row = ledger.database.craftSeries[1]
  clock.current = clock.current + 61 * 86400
  assert(#ledger.database.crafts == 1)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(#reloaded.database.crafts == 0 and #reloaded.database.requests == 0)
  local series = reloaded.database.craftSeries[1]
  assert(series.craftCount == 1 and series.outputQuantity == 2)
  assert(reloaded.dimensionRows.character[row.characterDimensionId])
  local profession = assert(reloaded:AddDimension("profession", 164))
  local expansion = assert(reloaded:AddDimension("expansion", "era", {}))
  assert(reloaded:AddDimension("recipe", 12, {
    professionId = profession, expansionDimensionId = expansion, name = "Enriched",
  }) == request.recipeId)
  assert(series.recipeId == request.recipeId)
  assert(series.professionId == nil and series.expansionDimensionId == nil)
  assert(reloaded.dimensionRows.recipe[series.recipeId].professionId == profession)
  reloaded:Prune(clock.current + 1000 * 86400)
  assert(reloaded.database.craftSeries[1] == series and series.outputQuantity == 2)
  assert(reloaded.seriesByKey[series.bucketStart][series.characterDimensionId][series.recipeId] == series)
  assert(#assert(Ledger.New(reloaded.database, clock)).database.craftSeries == 1)
end)

test("series validation rejects malformed grains references coverage and sums atomically", function()
  local mutations = {
    function(data) data.craftSeries = nil end,
    function(data) data.craftSeries[3] = data.craftSeries[1] end,
    function(data) data.craftSeries[2] = data.craftSeries[1] end,
    function(data) data.craftSeries[1].bucketStart = 1 end,
    function(data) data.craftSeries[1].bucketStart = math.huge end,
    function(data) data.craftSeries[1].characterDimensionId = 999 end,
    function(data) data.craftSeries[1].recipeId = 999 end,
    function(data) data.craftSeries[1].realmDimensionId = 1 end,
    function(data) data.craftSeries[1].craftCount = 0 end,
    function(data) data.craftSeries[1].craftCount = 1.5 end,
    function(data) data.craftSeries[1].outputQuantityObservedCount = nil end,
    function(data) data.craftSeries[1].outputQuantityObservedCount = -1 end,
    function(data) data.craftSeries[1].outputQuantityObservedCount = 0.5 end,
    function(data) data.craftSeries[1].outputQuantityObservedCount = 2 end,
    function(data) data.craftSeries[1].outputQuantityObservedCount = 0 end,
    function(data) data.craftSeries[1].outputQuantity = nil end,
    function(data) data.craftSeries[1].outputQuantity = "1" end,
    function(data) data.craftSeries[1].outputQuantity = math.huge end,
    function(data) data.craftSeries[1].outputQuantity = 0 / 0 end,
    function(data) data.craftSeries[1].multicraftBonus = 0 end,
  }
  for index, mutate in ipairs(mutations) do
    local ledger, clock = newLedger()
    assert(ledger:RecordResult({ quantity = 1 }))
    mutate(ledger.database)
    clock.current = clock.current + 61 * 86400
    assert(Ledger.New(ledger.database, clock) == nil, tostring(index))
    assert(#ledger.database.crafts == 1 and ledger.database.schemaVersion == Ledger.schemaVersion)
  end
end)

test("series overflow cannot partially commit facts or increment aggregate coverage", function()
  local ledger, clock = newLedger()
  assert(ledger:RecordResult({ quantity = 1e308 }))
  local callbackCalled = false
  ledger.onCraftCommitted = function() callbackCalled = true end
  local rejected, reason = ledger:RecordResult({ quantity = 1e308 })
  assert(rejected == nil and reason:find("overflow", 1, true))
  assert(#ledger.database.crafts == 1 and ledger.database.nextCraftId == 2 and not callbackCalled)
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 1 and row.outputQuantityObservedCount == 1 and row.outputQuantity == 1e308)
  assert(Ledger.New(ledger.database, clock))
end)

test("failed series accumulation preserves recipe correlation and adds no dimensions", function()
  local ledger = newLedger()
  ledger:BeginCraft(77)
  assert(fixtureResult(ledger, {
    operationID = 1, quantity = 1e308, itemID = 100,
    resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } },
  }))
  local itemCount = rowCount(ledger.database.dimensions.items)
  local recipeCount = rowCount(ledger.database.dimensions.recipes)
  local row = ledger.database.craftSeries[1]
  assert(row.outputQuantity == 1e308 and row.craftCount == 1)

  ledger:BeginCraft(77)
  local rejected, reason = fixtureResult(ledger, {
    operationID = 2, quantity = 1e308, itemID = 200,
    resourcesReturned = { { reagent = { itemID = 201 }, quantity = 1 } },
  })
  assert(rejected == nil and reason:find("overflow", 1, true))
  assert(#ledger.database.crafts == 1 and ledger.database.nextCraftId == 2)
  assert(rowCount(ledger.database.dimensions.items) == itemCount)
  assert(rowCount(ledger.database.dimensions.recipes) == recipeCount)
  assert(ledger.dimensionRows.item[200] == nil and ledger.dimensionRows.item[201] == nil)
  assert(ledger.pendingRecipeId == 77 and ledger.ambiguousRecipe == nil)
  assert(row.outputQuantity == 1e308 and row.craftCount == 1)

  local recovered = assert(fixtureResult(ledger, { operationID = 3, quantity = 1 }))
  assert(recovered.recipeId == 77)
  assert(ledger.pendingRecipeId == nil and ledger.ambiguousRecipe == nil)
  assert(row.craftCount == 2 and row.outputQuantityObservedCount == 2)
end)

test("schema 1 validates Ingenuity coverage sums and cross-metric constraints atomically", function()
  local mutations = {
    function(row) row.ingenuityProcCount = -1 end,
    function(row) row.ingenuityProcCount = 0.5 end,
    function(row) row.ingenuityProcCount = 2 end,
    function(row) row.ingenuityProcCount = 0 end,
    function(row)
      row.ingenuityProcCount = 0
      row.ingenuityRefund = nil
      row.ingenuityRefundObservedCount = 0
    end,
    function(row)
      row.craftCount = 3
      row.ingenuityProcCountObservedCount = 3
      row.ingenuityProcCount = 1
      row.ingenuityRefundObservedCount = 1
    end,
    function(row)
      row.ingenuityRefundObservedCount = 2
      row.craftCount = 2
    end,
  }
  for _, metric in ipairs({ "ingenuityProcCount", "ingenuityRefund" }) do
    local field = metric
    for _, value in ipairs({ -1, 0, 0.5, 2, "1", false, math.huge, 0 / 0 }) do
      local invalid = value
      mutations[#mutations + 1] = function(row) row[field .. "ObservedCount"] = invalid end
    end
    for _, value in ipairs({ "1", false, math.huge, -math.huge, 0 / 0 }) do
      local invalid = value
      mutations[#mutations + 1] = function(row) row[field] = invalid end
    end
    mutations[#mutations + 1] = function(row) row[field] = nil end
    mutations[#mutations + 1] = function(row) row[field .. "ObservedCount"] = nil end
  end
  for index, mutate in ipairs(mutations) do
    local ledger, clock = newLedger()
    assert(ledger:RecordResult({ hasIngenuityProc = true, ingenuityRefund = 162 }))
    local data = ledger.database
    mutate(data.craftSeries[1])
    clock.current = clock.current + 61 * 86400
    local refused, reason = Ledger.New(data, clock)
    assert(refused == nil and type(reason) == "string", tostring(index))
    assert(data.schemaVersion == Ledger.schemaVersion and #data.crafts == 1 and data.nextCraftId == 2)
  end
  for _, metric in ipairs({ "ingenuityProcCount", "ingenuityRefund" }) do
    local ledger, clock = newLedger()
    assert(ledger:RecordResult({}))
    ledger.database.craftSeries[1][metric] = 0
    assert(Ledger.New(ledger.database, clock) == nil)
  end
end)

test("Ingenuity refund overflow leaves facts coverage indexes request and callback uncommitted", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitCraft(12, 2, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 100 } },
  }))
  assert(fixtureResult(ledger, { operationID = 1, quantity = 1, concentrationSpent = 323,
    hasIngenuityProc = true, ingenuityRefund = 1e308, resourcesReturned = {} }))
  local called = false
  ledger.onCraftCommitted = function() called = true end
  local rejected, reason = fixtureResult(ledger, { operationID = 2, quantity = 1, concentrationSpent = 323,
    hasIngenuityProc = true, ingenuityRefund = 1e308, resourcesReturned = {} })
  assert(rejected == nil and reason:find("overflow", 1, true))
  assert(not called and #ledger.database.crafts == 1 and ledger.database.nextCraftId == 2)
  assert(#ledger.database.reagents == 1 and #ledger.craftIds == 1 and ledger.craftById[2] == nil)
  assert(#ledger.craftIdsByRecipe[12] == 1 and ledger.operationIndex[ledger.currentSessionId][2] == nil)
  assert(ledger.pendingRequest.remaining == 1)
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 1 and row.outputQuantity == 1 and row.outputQuantityObservedCount == 1)
  assert(row.concentrationSpent == 323 and row.concentrationSpentObservedCount == 1)
  assert(row.ingenuityProcCount == 1 and row.ingenuityProcCountObservedCount == 1)
  assert(row.ingenuityRefund == 1e308 and row.ingenuityRefundObservedCount == 1)
  assert(Ledger.New(ledger.database, clock))
  assert(fixtureResult(ledger, { operationID = 2, hasIngenuityProc = false, ingenuityRefund = 1e308 }))
  assert(row.craftCount == 2 and row.ingenuityRefund == 1e308 and row.ingenuityRefundObservedCount == 2)
end)

test("persisted craft and request measurements reject malformed values before pruning", function()
  local collections = {
    crafts = { "timestamp", "gameOperationId", "outputQuality", "outputItemLevel", "outputQuantity",
      "multicraftBonus", "concentrationSpent", "concentrationCurrencyId", "ingenuityRefund" },
    requests = { "timestamp", "concentrationCost", "baseSkill", "baseDifficulty", "craftingQuality" },
  }
  for collection, fields in pairs(collections) do
    for _, field in ipairs(fields) do
      for _, value in ipairs({ "0", false, true, {}, math.huge, -math.huge, 0 / 0 }) do
        local ledger, clock = newLedger()
        assert(ledger:SubmitCraft(12, 1, false))
        assert(ledger:RecordResult({ quantity = 1 }))
        local data = ledger.database
        local series = data.craftSeries
        data[collection][1][field] = value
        clock.current = clock.current + 61 * 86400
        local refused, reason = Ledger.New(data, clock)
        assert(refused == nil and type(reason) == "string", collection .. "." .. field)
        assert(data.schemaVersion == Ledger.schemaVersion and data.craftSeries == series)
        assert(#data.crafts == 1 and #data.requests == 1 and data.nextCraftId == 2)
        local original = data[collection][1][field]
        assert(original == value or (original ~= original and value ~= value))
      end
    end
  end
end)

test("persisted craft and request booleans reject non-booleans without coercion", function()
  for _, target in ipairs({ { "crafts", "hasIngenuityProc" }, { "requests", "useConcentration" } }) do
    for _, value in ipairs({ 0, 1, "false", "true", {}, math.huge, 0 / 0 }) do
      local ledger, clock = newLedger()
      assert(ledger:SubmitCraft(12, 1, false))
      assert(ledger:RecordResult({}))
      local data = ledger.database
      local series = data.craftSeries
      data[target[1]][1][target[2]] = value
      assert(Ledger.New(data, clock) == nil, target[2])
      assert(data.schemaVersion == Ledger.schemaVersion and data.craftSeries == series and #data.crafts == 1)
    end
  end
end)

test("persisted finite measurements and optional booleans preserve existing value semantics", function()
  for _, value in ipairs({ 0, -1.5, 2.5 }) do
    for _, flag in ipairs({ false, true, "absent" }) do
      local ledger, clock = newLedger()
      assert(ledger:SubmitCraft(12, 1, false, {
        concentrationCost = value, baseSkill = value, baseDifficulty = value, craftingQuality = value,
      }))
      local result = { operationID = value, craftingQuality = value, itemLevel = value, quantity = value,
        multicraft = value, concentrationSpent = value, concentrationCurrencyID = value, ingenuityRefund = value }
      if flag ~= "absent" then result.hasIngenuityProc = flag end
      assert(ledger:RecordResult(result))
      local loaded = assert(Ledger.New(ledger.database, clock))
      for _, field in ipairs({ "gameOperationId", "outputQuality", "outputItemLevel", "outputQuantity",
        "multicraftBonus", "concentrationSpent", "concentrationCurrencyId", "ingenuityRefund" }) do
        assert(loaded.database.crafts[1][field] == value)
      end
      for _, field in ipairs({ "concentrationCost", "baseSkill", "baseDifficulty", "craftingQuality" }) do
        assert(loaded.database.requests[1][field] == value)
      end
      assert(loaded.database.crafts[1].hasIngenuityProc == result.hasIngenuityProc)
      assert(loaded.database.requests[1].useConcentration == false)
      local row = loaded.database.craftSeries[1]
      if flag == true then
        assert(row.ingenuityProcCount == 1 and row.ingenuityRefund == value)
        assert(row.ingenuityProcCountObservedCount == 1 and row.ingenuityRefundObservedCount == 1)
      elseif flag == false then
        assert(row.ingenuityProcCount == 0 and row.ingenuityRefund == 0)
        assert(row.ingenuityProcCountObservedCount == 1 and row.ingenuityRefundObservedCount == 1)
      else
        assert(row.ingenuityProcCount == nil and row.ingenuityRefund == nil)
        assert(row.ingenuityProcCountObservedCount == 0 and row.ingenuityRefundObservedCount == 0)
      end
    end
  end
  local ledger, clock = newLedger()
  assert(ledger:SubmitCraft(12, 1, true))
  assert(ledger:RecordResult({}))
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.database.requests[1].useConcentration == true)
  assert(loaded.database.requests[1].concentrationCost == nil)
  assert(loaded.database.crafts[1].outputQuantity == nil)
end)

test("craft and request IDs stop at the last safely advanceable counter without side effects", function()
  local ledger, clock = newLedger()
  ledger.database.nextCraftId = maxInteger - 2
  ledger.database.nextRequestId = maxInteger - 2
  local first = assert(ledger:SubmitCraft(12, 1, false))
  assert(first.id == maxInteger - 2)
  assert(assert(fixtureResult(ledger, {})).id == maxInteger - 2)
  local second = assert(ledger:SubmitCraft(13, maxInteger, false))
  assert(second.id == maxInteger - 1 and second.requestedCount == maxInteger)
  assert(assert(fixtureResult(ledger, {})).id == maxInteger - 1)
  assert(ledger.pendingRequest.remaining == maxInteger - 1)
  assert(ledger.database.nextCraftId == maxInteger and ledger.database.nextRequestId == maxInteger)
  ledger:BeginCraft(14)
  unchangedAfter(ledger, function()
    return fixtureResult(ledger, { operationID = 1, itemID = 100, quantity = 1 })
  end)
  unchangedAfter(ledger, function()
    return ledger:SubmitCraft(14, 1, false, nil, {
      { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 101 } },
    })
  end)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.database.nextCraftId == maxInteger and reloaded.database.nextRequestId == maxInteger)
  assert(reloaded.craftById[maxInteger - 1] and reloaded.requestById[maxInteger - 1])
end)

test("Core-owned dimension counters allow their final ID and existing keys still work", function()
  for _, kind in ipairs({ "realm", "character", "session", "expansion" }) do
    local ledger, clock = newLedger()
    ledger.database.nextDimensionId[kind] = maxInteger - 1
    local id = assert(ledger:AddDimension(kind, "last", { name = "Last" }))
    assert(id == maxInteger - 1 and ledger.database.nextDimensionId[kind] == maxInteger)
    assert(ledger:AddDimension(kind, "last", { name = "Last" }) == id)
    assert(ledger:AddDimension(kind, "last", { extra = "Enriched" }) == id)
    unchangedAfter(ledger, function() return ledger:AddDimension(kind, "new") end)
    unchangedAfter(ledger, function() return ledger:AddDimension(kind, "last", { name = "Conflict" }) end)
    assert(Ledger.New(ledger.database, clock))
  end
end)

test("session creation stages all dimensions and preserves correlation on every failure", function()
  for _, kind in ipairs({ "realm", "character", "session" }) do
    local ledger = newLedger()
    assert(ledger:SubmitCraft(12, 2, false))
    ledger:BeginCraft(13)
    ledger.database.nextDimensionId[kind] = maxInteger
    unchangedAfter(ledger, function()
      return ledger:CreateSession({ realmName = "New Realm", characterName = "New Character" })
    end)
  end
  local ledger, clock = newLedger()
  ledger.database.nextDimensionId.session = maxInteger - 2
  local first = assert(ledger:CreateSession({ realmName = "Realm", characterName = "Crafter" }))
  local second = assert(ledger:CreateSession({ realmName = "Realm", characterName = "Crafter" }))
  assert(first == maxInteger - 2 and second == maxInteger - 1)
  assert(ledger.dimensionRows.session[first].key ~= ledger.dimensionRows.session[second].key)
  unchangedAfter(ledger, function() return ledger:CreateSession({}) end)
  assert(Ledger.New(ledger.database, clock))

  ledger = newLedger()
  local metadata = { projectId = 1, regionId = 1, gameRealmId = 1,
    realmName = "Realm", characterGUID = "Player", characterName = "Name" }
  assert(ledger:CreateSession(metadata))
  metadata.realmName = nil
  metadata.characterName = "Conflict"
  unchangedAfter(ledger, function() return ledger:CreateSession(metadata) end)
  unchangedAfter(ledger, function()
    return ledger:CreateSession({ realmName = "New Realm", characterName = "New Character",
      capabilities = { bad = function() end } })
  end)
  ledger.database.nextDimensionId.realm = maxInteger
  ledger.database.nextDimensionId.character = maxInteger
  metadata.realmName, metadata.characterName = "Realm", "Name"
  assert(ledger:CreateSession(metadata))
end)

test("result and request record distinct WoW item IDs without allocating surrogates", function()
  for _, capture in ipairs({ "result", "request" }) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitCraft(12, 2, false))
    ledger:BeginCraft(13)
    local function attempt(twoItems)
      if capture == "result" then
        return ledger:RecordResult({ operationID = 1, itemID = 100, resourcesReturned = {
          { reagent = { itemID = twoItems and 101 or 100 }, quantity = 1 },
        } })
      end
      return ledger:SubmitCraft(14, 1, false, nil, {
        { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 100 } },
        { dataSlotIndex = 2, quantity = 1, reagent = { itemID = twoItems and 101 or 100 } },
      })
    end
    assert(attempt(true))
    assert(ledger.dimensionRows.item[100] and ledger.dimensionRows.item[101])
    assert(attempt(false))
    assert(ledger.database.nextDimensionId.item == nil)
    assert(rowCount(ledger.database.dimensions.items) == 2)
    assert(attempt(false))
    assert(Ledger.New(ledger.database, clock))
  end
end)

test("failed captures do not create natural metadata or consume pending correlation", function()
  local ledger = newLedger()
  ledger:BeginCraft(12)
  unchangedAfter(ledger, function() return ledger:RecordResult(false) end)
  unchangedAfter(ledger, function() return ledger:RecordResult({ itemID = 100, quantity = math.huge }) end)
  assert(ledger.dimensionRows.recipe[12] == nil and ledger.dimensionRows.item[100] == nil)
  assert(ledger.pendingRecipeId == 12)
  unchangedAfter(ledger, function() return ledger:SubmitCraft(13, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 101 }, invalid = function() end },
  }) end)
  assert(ledger.dimensionRows.recipe[13] == nil and ledger.dimensionRows.item[101] == nil)
  ledger.wall = function() return nil end
  unchangedAfter(ledger, function() return ledger:RecordResult({}) end)
end)

test("recipe identity is the WoW ID without a surrogate counter", function()
  local ledger, clock = newLedger()
  ledger:BeginCraft(12)
  local first = assert(fixtureResult(ledger, { operationID = 1 }))
  assert(first.recipeId == 12 and ledger.database.nextDimensionId.recipe == nil)
  ledger:BeginCraft(13)
  local second = assert(fixtureResult(ledger, { operationID = 2, itemID = 100 }))
  assert(second.recipeId == 13 and second.outputItemId == 100)
  assert(ledger:SubmitCraft(13, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 100 } },
  }))
  ledger:CancelCraft()
  ledger:BeginCraft(12)
  assert(assert(fixtureResult(ledger, { operationID = 3 })).recipeId == nil)
  assert(ledger:SubmitCraft(12, 1, false))
  assert(rowCount(ledger.database.dimensions.recipes) == 2 and rowCount(ledger.database.dimensions.items) == 2)
  assert(Ledger.New(ledger.database, clock))
end)

test("aggregate counts can reach the exact integer maximum but cannot advance past it", function()
  for _, proc in ipairs({ false, true }) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitCraft(12, 3, false))
    assert(ledger:RecordResult({ quantity = 0, multicraft = 0, concentrationSpent = 0,
      hasIngenuityProc = proc, ingenuityRefund = 0 }))
    local row = ledger.database.craftSeries[1]
    row.craftCount = maxInteger - 1
    row.ingenuityProcCount = proc and maxInteger - 1 or 0
    for _, metric in ipairs({ "outputQuantity", "multicraftBonus", "concentrationSpent",
      "ingenuityProcCount", "ingenuityRefund" }) do
      row[metric .. "ObservedCount"] = maxInteger - 1
    end
    assert(Ledger.New(ledger.database, clock))
    assert(ledger:RecordResult({ quantity = 0, multicraft = 0, concentrationSpent = 0,
      hasIngenuityProc = proc, ingenuityRefund = 0 }))
    assert(row.craftCount == maxInteger and row.outputQuantityObservedCount == maxInteger)
    assert(row.ingenuityProcCount == (proc and maxInteger or 0))
    assert(row.ingenuityProcCountObservedCount == maxInteger and row.ingenuityRefundObservedCount == maxInteger)
    ledger:BeginCraft(12)
    unchangedAfter(ledger, function()
      return ledger:RecordResult({ itemID = 100, hasIngenuityProc = proc, ingenuityRefund = 0 })
    end)
    assert(Ledger.New(ledger.database, clock))
  end
end)

test("persisted counts counters and reference IDs reject unsafe integers before pruning", function()
  local setters = {
    function(data, value) data.nextCraftId = value end,
    function(data, value) data.nextRequestId = value end,
    function(data, value) data.nextDimensionId.session = value end,
    function(data, value) data.crafts[1].id = value end,
    function(data, value) data.crafts[1].sessionId = value end,
    function(data, value) data.crafts[1].requestId = value end,
    function(data, value) data.requests[1].id = value end,
    function(data, value) data.requests[1].requestedCount = value end,
    function(data, value) data.requests[1].allocations[1].dataSlotIndex = value end,
    function(data, value) data.requests[1].allocations[1].allocatedQuantity = value end,
    function(data, value) data.reagents[1].allocatedQuantity = value end,
    function(data, value) data.reagents[1].dataSlotIndex = value end,
    function(data, value) data.dimensions.items[100].id = value end,
    function(data, value) data.craftSeries[1].craftCount = value end,
    function(data, value) data.craftSeries[1].outputQuantityObservedCount = value end,
    function(data, value) data.craftSeries[1].ingenuityProcCount = value end,
    function(data, value) data.craftSeries[1].ingenuityProcCountObservedCount = value end,
    function(data, value) data.craftSeries[1].ingenuityRefundObservedCount = value end,
  }
  for _, value in ipairs({ maxInteger + 1, maxInteger + 3, -1, 0.5 }) do
    for _, mutate in ipairs(setters) do
      local ledger, clock = newLedger()
      assert(ledger:SubmitCraft(12, 1, false, nil, {
        { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 100 } },
      }))
      assert(fixtureResult(ledger, { quantity = 1, hasIngenuityProc = true, ingenuityRefund = 0 }))
      mutate(ledger.database, value)
      clock.current = clock.current + 61 * 86400
      unchangedAfter(ledger.database, function() return Ledger.New(ledger.database, clock) end)
    end
    local ledger = newLedger()
    unchangedAfter(ledger, function() return ledger:SubmitCraft(12, value, false) end)
  end
end)

test("native game IDs and finite signed fractional measurements are not safe-counter constrained", function()
  local ledger, clock = newLedger()
  local nativeId = maxInteger + 1
  local request = assert(ledger:SubmitCraft(nativeId, maxInteger, false, { concentrationCost = -0.5 }, {
    { dataSlotIndex = maxInteger, quantity = maxInteger, quality = nativeId, reagent = { itemID = nativeId } },
  }))
  local craft = assert(ledger:RecordResult({ operationID = nativeId, itemID = nativeId,
    quantity = -0.5, multicraft = 0.25, concentrationSpent = nativeId,
    hasIngenuityProc = true, ingenuityRefund = -0.75,
    resourcesReturned = { { reagent = { itemID = nativeId }, quantity = -0.25 } },
  }))
  assert(request.allocations[1].allocatedQuantity == maxInteger)
  assert(craft.gameOperationId == nativeId and craft.outputQuantity == -0.5)
  -- A negative or unsafe-ID return entry proves nothing; the outcome stays partial and unknown.
  assert(#ledger.database.reagents == 0 and craft.outcomeSource == "unverified")
  assert(craft.hasResourcefulnessProc == nil and craft.quoteObserved == nil)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.database.craftSeries[1].ingenuityRefund == -0.75)
end)

test("adjacent near-limit numeric dimension identities remain distinct across capture and reload", function()
  local ledger, clock = newLedger()
  local lower, upper = maxInteger - 1, maxInteger
  local request = assert(ledger:SubmitCraft(lower, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = lower } },
    { dataSlotIndex = 2, quantity = 1, reagent = { itemID = upper } },
  }))
  local craft = assert(fixtureResult(ledger, { itemID = upper, operationID = upper }))
  assert(request.allocations[1].itemId ~= request.allocations[2].itemId)
  assert(craft.outputItemId == request.allocations[2].itemId)
  ledger:BeginCraft(upper)
  local nextCraft = assert(fixtureResult(ledger, { itemID = lower, operationID = lower }))
  assert(nextCraft.recipeId ~= request.recipeId)
  assert(nextCraft.outputItemId == request.allocations[1].itemId)
  for _, kind in ipairs({ "recipe", "item" }) do
    assert(ledger.dimensionRows[kind][lower] and ledger.dimensionRows[kind][upper])
    assert(ledger.dimensionRows[kind][lower] ~= ledger.dimensionRows[kind][upper])
  end
  local reloaded = assert(Ledger.New(ledger.database, clock))
  assert(reloaded.operationIndex[craft.sessionId][upper] == 1)
  assert(reloaded.operationIndex[craft.sessionId][lower] == 1)
  assert(reloaded:AddDimension("recipe", upper) == nextCraft.recipeId)
  assert(reloaded:AddDimension("item", lower) == nextCraft.outputItemId)
end)

test("reagent return sum overflow does not commit staged dimensions or request changes", function()
  local ledger = newLedger()
  assert(ledger:SubmitCraft(12, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 1, reagent = { itemID = 100 } },
  }))
  unchangedAfter(ledger, function()
    return ledger:RecordResult({ itemID = 101, resourcesReturned = {
      { reagent = { itemID = 100 }, quantity = 1e308 },
      { reagent = { itemID = 100 }, quantity = 1e308 },
    } })
  end)
end)

local function deepCopy(value)
  if type(value) ~= "table" then return value end
  local copy = {}
  for key, child in pairs(value) do copy[key] = deepCopy(child) end
  return copy
end

local function deepEqual(left, right, path)
  path = path or "root"
  if type(left) ~= "table" or type(right) ~= "table" then
    assert(left == right, path .. ": " .. tostring(left) .. " ~= " .. tostring(right))
    return
  end
  for key, value in pairs(left) do deepEqual(value, right[key], path .. "." .. tostring(key)) end
  for key in pairs(right) do assert(left[key] ~= nil, path .. "." .. tostring(key) .. " is unexpected") end
end

local legacyVariants = { "pre21", "outcome1", "outcome2" }
local function legacyFixture(name)
  local clock = { current = 1796004060 }
  function clock.wall() return clock.current end
  return dofile(testsRoot .. "/fixtures/legacy/v1-" .. name .. ".lua"), clock
end

test("issue 24: 100 primary results with 20 positive and 80 nil or empty lists are authoritative", function()
  for _, explicitEmpty in ipairs({ false, true }) do
    local ledger = newLedger()
    for index = 1, 100 do
      assert(ledger:SubmitCraft(12, 1, false, nil, { { dataSlotIndex = 1, quantity = 4, reagent = { itemID = 8 } } },
        inputEvidence({ 8 })))
      local returned = index <= 20 and { { reagent = { itemID = 8 }, quantity = 1 } } or
        (explicitEmpty and {} or nil)
      assert(primaryResult(ledger, { operationID = index, resourcesReturned = returned }))
    end
    local row = ledger.database.craftSeries[1]
    assert(row.craftCount == 100 and row.resourcefulnessProcCount == 20 and row.resourcefulnessProcCountObservedCount == 100)
    assert(row.resourcefulnessAuthoritativeProcCount == 20 and row.resourcefulnessAuthoritativeProcCountObservedCount == 100)
    assert(row.resourcefulnessCompleteProcCountObservedCount == 100)
    assert(row.quoteObservedCount == 100 and row.inputCompleteCount == 100 and row.matchedCraftCount == 100)
    local item = reagentRow(ledger.database, 8)
    assert(item.allocatedQuantity == 400 and item.allocationCount == 100 and item.returnedQuantity == 20)
    assert(item.matchedCraftCount == 100 and item.matchedAllocatedQuantity == 400)
    assert(item.matchedReturnedQuantity == 20 and item.matchedReturnCount == 20)
    assert(ledger.database.resourcefulnessSets[1].authoritativeCraftCount == 20)
    for index = 21, 100 do
      local craft = ledger.database.crafts[index]
      assert(craft.outcomeSource == "native" and craft.hasResourcefulnessProc == false)
      assert(ledger.reagentsByCraftId[craft.id][1].returnedQuantity == 0)
    end
  end
end)

test("issue 24: legacy positive-only history never becomes the authoritative cohort", function()
  local legacy, clock = newLegacyLedger()
  for index = 1, 100 do
    assert(legacy:SubmitCraft(12, 1, false))
    assert(legacy:RecordResult({ operationID = index,
      resourcesReturned = index <= 20 and { { reagent = { itemID = 8 }, quantity = 1 } } or nil }))
  end
  for _, variant in ipairs({ "outcome2", "pre21" }) do
    local source = variant == "pre21" and legacyDatabase({ database = deepCopy(legacy.database) }) or
      deepCopy(legacy.database)
    local original = deepCopy(source)
    local migrated = assert(Ledger.New(source, clock))
    deepEqual(source, original)
    local row = migrated.database.craftSeries[1]
    -- Neither 20/100 nor 20/20 is offered as an authoritative rate.
    assert(row.resourcefulnessProcCount == 20 and row.resourcefulnessProcCountObservedCount == 20)
    assert(row.resourcefulnessCompleteProcCountObservedCount == (variant == "outcome2" and 20 or 0))
    assert(row.resourcefulnessAuthoritativeProcCount == nil and row.resourcefulnessAuthoritativeProcCountObservedCount == 0)
    assert(migrated:CreateSession({ characterName = "Sanitized Crafter", characterGUID = "Player-Sanitized",
      realmName = "Sanitized Realm" }))
    for index = 1, 10 do
      assert(migrated:SubmitCraft(12, 1, false))
      assert(primaryResult(migrated, { operationID = 1000 + index,
        resourcesReturned = index <= 3 and { { reagent = { itemID = 8 }, quantity = 1 } } or nil }))
    end
    local totals = {}
    for _, series in ipairs(migrated.database.craftSeries) do
      for key, value in pairs(series) do
        if type(value) == "number" and key ~= "bucketStart" and key ~= "recipeId" and key ~= "characterDimensionId" then
          totals[key] = (totals[key] or 0) + value
        end
      end
    end
    row = totals
    assert(row.craftCount == 110 and row.resourcefulnessAuthoritativeProcCount == 3)
    assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 10)
    assert(row.resourcefulnessProcCount == 23 and row.resourcefulnessProcCountObservedCount == 30)
    local sets = { craftCount = 0, authoritativeCraftCount = 0 }
    for _, set in ipairs(migrated.database.resourcefulnessSets) do
      sets.craftCount = sets.craftCount + set.craftCount
      sets.authoritativeCraftCount = sets.authoritativeCraftCount + (set.authoritativeCraftCount or 0)
    end
    assert(sets.craftCount == (variant == "outcome2" and 23 or 3) and sets.authoritativeCraftCount == 3)
  end
end)

test("issue 24: duplicate slots consolidate per craft and item for positive and negative outcomes", function()
  local ledger = newLedger()
  local slots = { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 8 } },
    { dataSlotIndex = 2, quantity = 7, reagent = { itemID = 8 } } }
  assert(ledger:SubmitCraft(12, 2, false, nil, slots, inputEvidence({ 8 })))
  local positive = assert(primaryResult(ledger, { operationID = 1,
    resourcesReturned = { { reagent = { itemID = 8 }, quantity = 2 } } }))
  local negative = assert(primaryResult(ledger, { operationID = 2 }))
  local rows = ledger.reagentsByCraftId[positive.id]
  assert(#rows == 3 and rows[1].returnedQuantity == nil and rows[2].returnedQuantity == nil)
  assert(rows[3].allocatedQuantity == nil and rows[3].returnedQuantity == 2)
  rows = ledger.reagentsByCraftId[negative.id]
  assert(#rows == 2 and rows[1].returnedQuantity == 0 and rows[2].returnedQuantity == 0)
  assert(positive.quoteObserved and negative.quoteObserved)
  local item = reagentRow(ledger.database, 8)
  assert(item.allocatedQuantity == 24 and item.allocationCount == 2 and item.returnedQuantity == 2)
  assert(item.matchedCraftCount == 2 and item.matchedAllocatedQuantity == 24)
  assert(item.matchedReturnedQuantity == 2 and item.matchedReturnCount == 1)
end)

test("issue 24: first-craft rewards are children that never inflate attempts or batch counts", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitCraft(12, 2, false, nil, { { dataSlotIndex = 1, quantity = 3, reagent = { itemID = 8 } } }))
  ledger:BeginCraft(12)
  local first = assert(primaryResult(ledger, { operationID = 10, itemID = 500 }))
  local reward, kind = ledger:RecordResult({ operationID = 10, itemID = 600, quantity = 1, firstCraftReward = true })
  assert(kind == "first-craft-reward" and reward.recipeId == 12 and reward.parentCraftId == first.id)
  assert(ledger.pendingRequest and ledger.pendingRequest.remaining == 1 and #ledger.database.crafts == 1)
  local second = assert(primaryResult(ledger, { operationID = 11, itemID = 500,
    resourcesReturned = { { reagent = { itemID = 8 }, quantity = 1 } } }))
  assert(second.requestId == first.requestId and ledger.pendingRequest == nil)
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 2 and row.resourcefulnessAuthoritativeProcCountObservedCount == 2)
  assert(row.resourcefulnessAuthoritativeProcCount == 1 and row.quoteObservedCount == 2)
  local rewards = ledger.database.firstCraftRewards
  assert(#rewards == 1 and rewards[1].recipeId == 12 and rewards[1].itemId == 600)
  assert(rewards[1].rewardCount == 1 and rewards[1].quantity == 1 and rewards[1].quantityObservedCount == 1)
  -- A reward whose parent is unknown keeps pending recipe correlation intact.
  assert(ledger:SubmitCraft(13, 1, false))
  ledger:BeginCraft(13)
  reward = assert(ledger:RecordResult({ operationID = 99, itemID = 600, firstCraftReward = true }))
  assert(reward.recipeId == nil and ledger.pendingRecipeId == 13)
  assert(assert(primaryResult(ledger, { operationID = 20, itemID = 501 })).recipeId == 13)
  assert(#ledger.database.firstCraftRewards == 2 and ledger.database.firstCraftRewards[2].quantityObservedCount == 0)
  unchangedAfter(ledger.database, function()
    return ledger:RecordResult({ operationID = 20, firstCraftReward = true })
  end)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  deepEqual(reloaded.database.firstCraftRewards, ledger.database.firstCraftRewards)
  local broken = deepCopy(ledger.database)
  broken.firstCraftRewards[1].quantityObservedCount = 2
  unchangedAfter(broken, function() return Ledger.New(broken, clock) end)
  assert(reloaded:ClearHistory() and #reloaded.database.firstCraftRewards == 0)
end)

test("issue 24: special operations have explicit attempt and outcome semantics", function()
  local ledger = newLedger()
  -- Enchanting: one primary callback per enchant; no request inputs.
  ledger:InvalidateCraft("CraftEnchant")
  ledger:BeginCraft(1236083)
  local enchant = assert(primaryResult(ledger, { operationID = 1, itemID = 244005, isEnchant = true }))
  assert(enchant.outcomeSource == "native" and enchant.hasResourcefulnessProc == false)
  assert(enchant.requestId == nil and enchant.quoteObserved == nil and enchant.inputComplete == nil)
  -- Prospecting/crushing: several item callbacks per salvage call share one operation ID,
  -- so no callback is treated as an independent attempt with an authoritative outcome.
  ledger:InvalidateCraft("CraftSalvage")
  ledger:BeginCraft(434018)
  local gems = {
    assert(ledger:RecordResult({ operationID = 2, itemID = 700, quantity = 2 })),
    assert(ledger:RecordResult({ operationID = 2, itemID = 701, quantity = 1,
      resourcesReturned = { { reagent = { itemID = 900 }, quantity = 1 } } })),
    assert(ledger:RecordResult({ operationID = 2, itemID = 702, quantity = 1, resourcesReturned = {} })),
  }
  for index, craft in ipairs(gems) do
    assert(craft.outcomeSource == "unverified" and craft.resourcefulnessComplete == nil)
    assert(craft.hasResourcefulnessProc == (index == 2 and true or nil))
  end
  assert(gems[1].recipeId == nil and gems[2].recipeId == nil and gems[3].recipeId == nil)
  -- Recrafts and order crafts are primary attempts without personal input snapshots.
  ledger:InvalidateCraft("RecraftRecipe")
  local recraft = assert(primaryResult(ledger, { operationID = 3, itemID = 703 }))
  assert(recraft.outcomeSource == "unverified" and recraft.quoteObserved == nil)
  ledger:CancelCraft()
  assert(ledger:CreateSession({}))
  assert(ledger:CreateSession({}))
  assert(ledger:CreateSession({}))
  assert(ledger:CreateSession({}))
  assert(ledger:CreateSession({}))
  assert(ledger:SubmitCraft(12, 1, false))
  assert(assert(primaryResult(ledger, { operationID = 4 })).outcomeSource == "native")
  local salvage
  for _, row in ipairs(ledger.database.craftSeries) do
    if row.recipeId == nil then salvage = row end
  end
  assert(salvage.craftCount == 4 and salvage.resourcefulnessAuthoritativeProcCountObservedCount == 0)
  assert(salvage.resourcefulnessProcCountObservedCount == 1)
  assert(reagentRow(ledger.database, 900).returnedQuantity == 1)
end)

test("issue 24: context-free build-69933 replay cannot certify primary outcomes", function()
  local ledger = newLedger()
  replay(ledger, fixture.cases)
  local observed, procs = 0, 0
  for _, row in ipairs(ledger.database.craftSeries) do
    observed = observed + row.resourcefulnessAuthoritativeProcCountObservedCount
    procs = procs + (row.resourcefulnessAuthoritativeProcCount or 0)
  end
  -- Result payloads without supported call context retain positives, never inferred negatives.
  assert(observed == 0 and procs == 0)
end)

test("issue 24: every supported schema-1 fixture migrates exactly once and preserves history", function()
  for _, variant in ipairs(legacyVariants) do
    local source, clock = legacyFixture(variant)
    local original = deepCopy(source)
    local reference = assert(LegacyLedger.New(deepCopy(original), clock)).database
    local migrated = assert(Ledger.New(source, clock))
    deepEqual(source, original, variant .. " source")
    local data = migrated.database
    assert(data.schemaVersion == Ledger.schemaVersion and data.outcomeVersion == nil and data.returnedReagents == nil)
    assert(migrated.migration.fromSchemaVersion == 1 and migrated.migration.quoteObservedCrafts == 7)
    for _, field in ipairs({ "dimensions", "nextDimensionId", "recipeOutputs", "requests", "reagents",
        "nextCraftId", "nextRequestId", "retentionDays", "schemaIdentity" }) do
      deepEqual(data[field], reference[field], variant .. "." .. field)
    end
    assert(#data.crafts == #reference.crafts)
    for index, craft in ipairs(reference.crafts) do
      local copy = deepCopy(craft)
      copy.quoteObserved = data.crafts[index].quoteObserved
      deepEqual(data.crafts[index], copy, variant .. ".crafts")
    end
    assert(#data.craftSeries == #reference.craftSeries)
    for index, row in ipairs(reference.craftSeries) do
      local migratedRow = data.craftSeries[index]
      for key, value in pairs(row) do assert(migratedRow[key] == value, variant .. " series " .. key) end
      assert(migratedRow.resourcefulnessAuthoritativeProcCountObservedCount == 0 and migratedRow.matchedCraftCount == 0)
    end
    deepEqual(data.resourcefulnessSets, reference.resourcefulnessSets, variant .. ".sets")
    local returned = 0
    for index, row in ipairs(reference.returnedReagents) do
      local migratedRow = data.reagentSeries[index]
      assert(migratedRow.itemId == row.itemId and migratedRow.recipeId == row.recipeId and
        migratedRow.bucketStart == row.bucketStart and migratedRow.returnedQuantity == row.returnedQuantity)
      returned = returned + 1
    end
    local _, returnRows = returnedQuantities(data)
    assert(returnRows == returned)
    -- Inputs are recoverable only from retained details: 1230868 (5 crafts) and 1237557 (2 crafts).
    local function recent(itemId, recipeId)
      for _, row in ipairs(data.reagentSeries) do
        if row.itemId == itemId and row.recipeId == recipeId and row.bucketStart > 1790000000 then return row end
      end
    end
    assert(recent(240991, 1230868).allocatedQuantity == 15 and recent(240991, 1230868).allocationCount == 5)
    assert(recent(236761, 1237557).allocatedQuantity == 24 and recent(236761, 1237557).allocationCount == 2)
    for _, row in ipairs(data.reagentSeries) do
      assert(row.matchedCraftCount == nil and (row.bucketStart > 1790000000 or row.allocationCount == nil))
    end
    -- Reload is idempotent and never replays retained details into aggregates.
    local reloaded = assert(Ledger.New(data, clock))
    assert(reloaded.migration == nil)
    deepEqual(reloaded.database, data, variant .. " reload")
    deepEqual(assert(Ledger.New(reloaded.database, clock)).database, data, variant .. " second reload")
    -- Retention removes details only; every durable aggregate survives unchanged.
    local durable = deepCopy({ data.craftSeries, data.resourcefulnessSets, data.reagentSeries, data.firstCraftRewards })
    clock.current = clock.current + 61 * 86400
    local pruned = assert(Ledger.New(data, clock))
    assert(#pruned.database.crafts == 0 and #pruned.database.reagents == 0)
    deepEqual({ pruned.database.craftSeries, pruned.database.resourcefulnessSets,
      pruned.database.reagentSeries, pruned.database.firstCraftRewards }, durable, variant .. " pruned")
  end
end)

test("issue 24: rejected schema-1 inputs leave the original SavedVariables untouched", function()
  local corruptions = {
    function(data) data.reagents[1].craftId = 999 end,
    function(data) data.craftSeries[#data.craftSeries + 1] = deepCopy(data.craftSeries[1]) end,
    function(data) data.returnedReagents[1].bucketStart = data.returnedReagents[1].bucketStart + 86400 end,
    function(data)
      for _, reagent in ipairs(data.reagents) do
        if reagent.itemId == 236761 and reagent.allocatedQuantity then reagent.allocatedQuantity = maxInteger end
      end
    end,
    function(data) data.outcomeVersion = 3 end,
    function(data) data.crafts[1].outcomeSource = "native" end,
    function(data) data.craftSeries[1].quoteObservedCount = 0 end,
    function(data) data.requests[1].fixedReagents = {} end,
    function(data) data.reagentSeries = {} end,
  }
  for index, corrupt in ipairs(corruptions) do
    local source, clock = legacyFixture("outcome2")
    corrupt(source)
    local rejected, reason
    unchangedAfter(source, function()
      rejected, reason = Ledger.New(source, clock)
      return rejected, reason
    end)
    assert(reason:find("refused", 1, true), "corruption " .. index)
  end
  local source, clock = legacyFixture("outcome2")
  assert(Ledger.New(source, clock) and source.schemaVersion == 1)
end)

test("issue 24: unknown-recipe repair transfers migrated and authoritative grains", function()
  local source, fixtureClock = legacyFixture("outcome2")
  local migrated = assert(Ledger.New(source, fixtureClock))
  local before = migrated.unknownRecipeCount
  local result = assert(migrated:RepairUnknownRecipes())
  assert(result.repairedCount == 1 and migrated.unknownRecipeCount == before - 1)
  assert(assert(Ledger.New(migrated.database, fixtureClock)))

  local ledger, clock = newLedger()
  assert(primaryResult(ledger, { operationID = 1, itemID = 100,
    resourcesReturned = { { reagent = { itemID = 8 }, quantity = 2 } } }))
  assert(primaryResult(ledger, { operationID = 2, itemID = 100 }))
  assert(primaryResult(ledger, { operationID = 3, itemID = 100, resourcesReturned = { { reagent = { itemID = 9 } } } }))
  assert(ledger:AddDimension("recipe", 12) and ledger:LearnRecipeOutput(12, 100))
  assert(ledger:RepairUnknownRecipes().repairedCount == 3)
  local data = ledger.database
  assert(#data.craftSeries == 1 and data.craftSeries[1].recipeId == 12 and data.craftSeries[1].craftCount == 3)
  local row = data.craftSeries[1]
  assert(row.resourcefulnessAuthoritativeProcCount == 1 and row.resourcefulnessAuthoritativeProcCountObservedCount == 2)
  assert(row.resourcefulnessProcCountObservedCount == 2 and row.matchedCraftCount == 0)
  assert(#data.resourcefulnessSets == 1 and data.resourcefulnessSets[1].recipeId == 12)
  assert(data.resourcefulnessSets[1].authoritativeCraftCount == 1)
  assert(#data.reagentSeries == 1 and data.reagentSeries[1].recipeId == 12 and data.reagentSeries[1].returnedQuantity == 2)
  assert(Ledger.New(data, clock))
end)

local sterling, ore, flux = 1229000, 237359, 243060
local alloyQuote = { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = ore } } }
local alloyInputs = inputEvidence({ ore, flux }, { { dataSlotIndex = 2, itemID = flux, quantity = 2 } })

-- Mirrors the real-database pattern: Luminant Flux is a fixed reagent quotes never contain.
local function alloyHistory(target, inputs)
  for index = 1, 50 do
    assert(target:SubmitCraft(sterling, 1, false, nil, alloyQuote, inputs))
    local returned
    if index <= 16 then
      returned = { { reagent = { itemID = flux }, quantity = 1 } }
      if index <= 8 then returned[2] = { reagent = { itemID = ore }, quantity = 2 } end
    end
    assert(primaryResult(target, { operationID = 7000 + index, resourcesReturned = returned }))
  end
end

test("issue 24: returns outside the quote keep outcomes and item-level matching", function()
  local ledger = newLedger()
  alloyHistory(ledger, inputEvidence({ ore }, nil, false))
  local row = ledger.database.craftSeries[1]
  assert(row.craftCount == 50 and row.resourcefulnessAuthoritativeProcCount == 16)
  assert(row.resourcefulnessAuthoritativeProcCountObservedCount == 50)
  assert(row.quoteObservedCount == 50 and row.inputCompleteCount == 0 and row.matchedCraftCount == 0)
  for index = 1, 16 do
    local craft = ledger.database.crafts[index]
    assert(craft.outcomeSource == "native" and craft.hasResourcefulnessProc and craft.quoteObserved)
    assert(craft.inputComplete == nil)
  end
  -- The 16 proc crafts stay in the ore population instead of biasing it toward no returns.
  local oreRow, fluxRow = reagentRow(ledger.database, ore), reagentRow(ledger.database, flux)
  assert(oreRow.matchedCraftCount == 50 and oreRow.matchedAllocatedQuantity == 250)
  assert(oreRow.matchedReturnedQuantity == 16 and oreRow.matchedReturnCount == 8)
  -- Flux's required quantity was never observed, so it has no allocation or matched measure.
  assert(fluxRow.returnedQuantity == 16 and fluxRow.allocationCount == nil and fluxRow.matchedCraftCount == nil)
end)

test("issue 24: schematic fixed reagents complete recipe inputs and fixed-reagent savings", function()
  local ledger, clock = newLedger()
  alloyHistory(ledger, alloyInputs)
  local request = ledger.database.requests[1]
  assert(request.inputComplete == true and request.fixedReagents[1].itemId == flux)
  assert(request.fixedReagents[1].requiredQuantity == 2)
  local facts = ledger.reagentsByCraftId[1]
  assert(#facts == 2 and facts[2].fixed == true and facts[2].allocatedQuantity == 2 and facts[2].returnedQuantity == 1)
  local row = ledger.database.craftSeries[1]
  assert(row.quoteObservedCount == 50 and row.inputCompleteCount == 50 and row.matchedCraftCount == 50)
  local fluxRow = reagentRow(ledger.database, flux)
  assert(fluxRow.allocatedQuantity == 100 and fluxRow.allocationCount == 50)
  assert(fluxRow.matchedAllocatedQuantity == 100 and fluxRow.matchedReturnedQuantity == 16)
  assert(fluxRow.matchedReturnCount == 16)
  -- A return outside both quote and schematic disproves completeness, never the outcome.
  assert(ledger:SubmitCraft(sterling, 1, false, nil, alloyQuote, alloyInputs))
  local surprise = assert(primaryResult(ledger, { operationID = 7100,
    resourcesReturned = { { reagent = { itemID = 999 }, quantity = 1 } } }))
  assert(surprise.outcomeSource == "native" and surprise.hasResourcefulnessProc and surprise.quoteObserved)
  assert(surprise.inputComplete == nil and ledger.database.craftSeries[1].inputCompleteCount == 50)
  local reloaded = assert(Ledger.New(ledger.database, clock))
  deepEqual(reloaded.database, ledger.database)
end)

test("issue 24: partial schematic evidence never claims complete recipe inputs", function()
  local invalidSelection = { alloyQuote[1], { dataSlotIndex = 1, quantity = -1, reagent = { itemID = ore } } }
  local cases = {
    { inputs = { complete = false, hasModifiedSlots = true, fixed = alloyInputs.fixed }, fixed = 1 },
    { inputs = { complete = true, hasModifiedSlots = true,
      fixed = { { dataSlotIndex = 2, itemID = flux, quantity = 0 } } }, fixed = 0 },
    { inputs = { complete = true, hasModifiedSlots = true, fixed = {} }, selections = {}, fixed = 0 },
    { inputs = { complete = true, hasModifiedSlots = true, fixed = {} }, selections = invalidSelection, fixed = 0 },
  }
  for index, case in ipairs(cases) do
    local ledger = newLedger()
    local request = assert(ledger:SubmitCraft(sterling, 1, false, nil, case.selections or alloyQuote, case.inputs))
    assert(request.inputComplete == nil and #(request.fixedReagents or {}) == case.fixed, "case " .. index)
    local craft = assert(fixtureResult(ledger, { operationID = 1 }))
    assert(craft.inputComplete == nil and ledger.database.craftSeries[1].matchedCraftCount == 0, "case " .. index)
  end
  local ledger, clock = newLedger()
  local variants = { alloyQuote[1], { dataSlotIndex = 1, quantity = 0, reagent = { itemID = 237360 } } }
  assert(assert(ledger:SubmitCraft(sterling, 1, false, nil, variants,
    inputEvidence({ ore }))).inputComplete == true)
  assert(fixtureResult(ledger, { operationID = 1 }))
  -- All-fixed recipes have no quote but can still have complete recipe inputs.
  local request = assert(ledger:SubmitCraft(sterling, 1, false, nil, nil,
    inputEvidence({ flux }, { { dataSlotIndex = 1, itemID = flux, quantity = 3 } })))
  local craft = assert(fixtureResult(ledger, { operationID = 2 }))
  assert(request.inputComplete and craft.inputComplete and craft.quoteObserved == nil and craft.requestId == request.id)
  for _, corrupt in ipairs({
    function(data) data.requests[2].inputComplete = nil end,
    function(data) data.reagents[1].allocatedQuantity = nil end,
    function(data) data.reagents[1].fixed = false end,
    function(data) data.requests[2].fixedReagents[1].requiredQuantity = 0 end,
  }) do
    local data = deepCopy(ledger.database)
    corrupt(data)
    unchangedAfter(data, function() return Ledger.New(data, clock) end)
  end
end)

test("review F3 repair preserves proven partial and pre-fix item populations across reload", function()
  for _, mode in ipairs({ "proven", "partial", "pre-fix" }) do
    local ledger, clock = newLedger()
    assert(ledger:SubmitCraft(12, 1, false, nil,
      { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 8 } } },
      mode ~= "partial" and inputEvidence({ 8 }) or nil))
    assert(primaryResult(ledger, { itemID = 100,
      resourcesReturned = { { reagent = { itemID = 8 }, quantity = 2 } } }))
    local data = deepCopy(ledger.database)
    data.crafts[1].recipeId, data.crafts[1].requestId = nil, nil
    data.crafts[1].quoteObserved, data.crafts[1].inputComplete = nil, nil
    for _, row in ipairs(data.craftSeries) do
      row.recipeId = nil
      row.quoteObservedCount, row.inputCompleteCount, row.matchedCraftCount = 0, 0, 0
    end
    for _, collection in ipairs({ data.reagentSeries, data.resourcefulnessSets }) do
      for _, row in ipairs(collection) do row.recipeId = nil end
    end
    if mode == "pre-fix" then
      for _, row in ipairs(data.reagents) do row.inputTotalComplete = nil end
      for _, allocation in ipairs(data.requests[1].allocations) do allocation.inputTotalComplete = nil end
    end
    ledger = assert(Ledger.New(data, clock))
    assert(ledger:RepairUnknownRecipes().repairedCount == 1)
    local item = reagentRow(ledger.database, 8, 12)
    assert(item.allocatedQuantity == 5 and item.returnedQuantity == 2)
    assert((item.matchedCraftCount or 0) == (mode == "partial" and 0 or 1))
    local core = { ledger = assert(Ledger.New(ledger.database, clock)) }
    assert(loadfile(root .. "/Core/API.lua"))("ArtisanLogbook", core)
    local row = ArtisanLogbookAPI.GetRecipeReagentStatistics(12).reagents[1]
    assert(row.allocatedQuantity == 5 and row.returnedQuantity == 2)
    assert(row.matchedCraftCount == (mode == "partial" and 0 or 1))
  end
end)

test("issue 30 ambiguous basic requirements retain gross family totals without exact tier or personal savings", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  local inputs = {
    evidenceVersion = 1,
    complete = false,
    grossRequirementsComplete = true,
    fixed = {},
    requirements = { { dataSlotIndex = 1, candidateItemIDs = { 10, 11, 12 },
      requiredQuantity = 5, source = "schematic" } },
    completeItemIDs = { { itemID = 20 } },
  }
  local selection = { { dataSlotIndex = 9, quantity = 1, reagent = { itemID = 20 }, quality = 3 } }
  local request = assert(ledger:SubmitCraft(456, 1, false, nil, selection, inputs))
  assert(request.requirements[1].requiredQuantity == 5 and request.inputComplete == nil)
  local craft = assert(ledger:RecordResult({ operationID = 9001, itemID = 900, quantity = 20,
    resourcesReturned = { { reagent = { itemID = 10 }, quantity = 1 } } }))
  assert(craft.requestId == request.id and craft.grossRequirementsComplete == true and craft.inputComplete == nil)
  assert(craft.reagentRequirements[1].candidateItemIDs[1] == 10 and craft.reagentRequirements[1].requiredQuantity == 5)
  assert(ledger.database.craftSeries[1].grossRequirementsCompleteCount == 1)
  assert(#ledger.database.reagentRequirementSeries == 1)
  local family = ledger.database.reagentRequirementSeries[1]
  assert(family.candidateKey == "10,11,12" and family.requiredQuantity == 5 and family.requirementCraftCount == 1)
  local reagent = reagentRow(ledger.database, 10)
  assert(reagent.returnedQuantity == 1 and reagent.allocatedQuantity == nil and reagent.matchedCraftCount == nil)
  local finishing = reagentRow(ledger.database, 20)
  assert(finishing.allocatedQuantity == 1 and finishing.matchedCraftCount == 1)

  clock.current = clock.current + 2 * 86400
  ledger:Prune(clock.current)
  assert(#ledger.database.crafts == 0 and #ledger.database.reagents == 0)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(#loaded.database.reagentRequirementSeries == 1 and loaded.database.reagentRequirementSeries[1].requiredQuantity == 5)
  assert(loaded.database.craftSeries[1].grossRequirementsCompleteCount == 1)
  loaded:ClearHistory()
  assert(#loaded.database.reagentRequirementSeries == 0 and #loaded.database.craftSeries == 0)
end)

test("issue 30 order requirements never enter personal material-savings aggregates", function()
  local ledger = newLedger()
  local inputs = { evidenceVersion = 1, complete = false, grossRequirementsComplete = true, fixed = {},
    requirements = { { dataSlotIndex = 1, candidateItemIDs = { 30, 31 }, requiredQuantity = 2, source = "schematic" } },
    completeItemIDs = { { itemID = 40 } } }
  local request = assert(ledger:SubmitCraft(456, 1, false, nil,
    { { dataSlotIndex = 9, quantity = 4, reagent = { itemID = 40 } } }, inputs, false))
  assert(request.materialsSavingsEligible == false)
  local craft = assert(ledger:RecordResult({ operationID = 9002, itemID = 901, quantity = 1,
    resourcesReturned = { { reagent = { itemID = 40 }, quantity = 1 } } }))
  assert(craft.materialsSavingsEligible == false and craft.grossRequirementsComplete == true)
  assert(ledger.database.craftSeries[1].matchedCraftCount == 0)
  assert(ledger.database.craftSeries[1].resourcefulnessAuthoritativeProcCount == 1 and
    ledger.database.craftSeries[1].resourcefulnessAuthoritativeProcCountObservedCount == 1)
  assert(ledger.pendingOrderRequest == nil)
  local returned = reagentRow(ledger.database, 40)
  assert(returned.allocatedQuantity == 4 and returned.returnedQuantity == 1)
  assert(returned.matchedCraftCount == nil and returned.matchedAllocatedQuantity == nil)
  assert(ledger.database.reagentRequirementSeries[1].requiredQuantity == 2)
end)

test("issue 31 mismatched submitted quality choices stay visible but never match schematic family savings", function()
  local ledger = newLedger()
  local inputs = { evidenceVersion = 1, complete = false, grossRequirementsComplete = true, fixed = {},
    requirements = { { dataSlotIndex = 7, candidateItemIDs = { 60, 61, 62 },
      requiredQuantity = 5, source = "schematic" } }, completeItemIDs = {} }
  local request = assert(ledger:SubmitCraft(456, 1, false, nil, {
    { dataSlotIndex = 7, quantity = 2, reagent = { itemID = 60 } },
    { dataSlotIndex = 7, quantity = 3, reagent = { itemID = 999 }, quality = 1 },
  }, inputs))
  assert(request.grossRequirementsComplete == true and request.inputComplete == nil)
  assert(request.allocations[1].inputTotalComplete == false and request.allocations[2].inputTotalComplete == false)
  local craft = assert(primaryResult(ledger, { operationID = 9102,
    resourcesReturned = { { reagent = { itemID = 999 }, quantity = 1 } } }))
  assert(craft.grossRequirementsComplete == true and craft.inputComplete == nil)
  assert(craft.reagentRequirements[1].requiredQuantity == 5)
  local unknown = reagentRow(ledger.database, 999)
  assert(unknown.allocatedQuantity == 3 and unknown.returnedQuantity == 1 and unknown.matchedCraftCount == nil)
  assert(reagentRow(ledger.database, 60).matchedCraftCount == nil)
  assert(ledger.database.reagentRequirementSeries[1].candidateKey == "60,61,62")

  local exactExpectation = { evidenceVersion = 1, complete = false, grossRequirementsComplete = true,
    fixed = {}, requirements = { { dataSlotIndex = 8, candidateItemIDs = { 70 },
      requiredQuantity = 2, source = "schematic" } }, completeItemIDs = {} }
  assert(ledger:SubmitCraft(456, 1, false, nil,
    { { dataSlotIndex = 8, quantity = 1, reagent = { itemID = 70 } } }, exactExpectation))
  assert(primaryResult(ledger, { operationID = 9103,
    resourcesReturned = { { reagent = { itemID = 70 }, quantity = 1 } } }))
  local single = reagentRow(ledger.database, 70)
  assert(single.allocatedQuantity == 1 and single.returnedQuantity == 1 and single.matchedCraftCount == nil)
  local expectedQuantity
  for _, family in ipairs(ledger.database.reagentRequirementSeries) do
    if family.candidateKey == "70" then expectedQuantity = family.requiredQuantity end
  end
  assert(expectedQuantity == 2)
end)

test("issue 31 malformed requirement arrays cannot establish gross completeness", function()
  local ledger = newLedger()
  local inputs = { evidenceVersion = 1, complete = false, grossRequirementsComplete = true, fixed = {},
    requirements = { [2] = { dataSlotIndex = 1, candidateItemIDs = { 80, 81 },
      requiredQuantity = 4, source = "schematic" } }, completeItemIDs = {} }
  local request = assert(ledger:SubmitCraft(456, 1, false, nil, {}, inputs))
  assert(request.grossRequirementsComplete == nil and request.requirements == nil)
  local craft = assert(primaryResult(ledger, { operationID = 9105, resourcesReturned = {} }))
  assert(craft.grossRequirementsComplete == false and #craft.reagentRequirements == 0)
  assert(#ledger.database.reagentRequirementSeries == 0)
end)

test("issue 31 clearing an outstanding order retires its request before later crafts", function()
  local ledger = newLedger()
  local order = assert(ledger:SubmitCraft(456, 1, false, nil, {}, nil, false))
  assert(ledger.pendingOrderRequest.id == order.id and ledger.pendingRequest == nil)
  assert(ledger.nonpersonalOperationOutstanding == true)

  ledger:ClearHistory()
  assert(ledger.pendingOrderRequest == nil and ledger.pendingRequest == nil)
  assert(ledger.nonpersonalOperationOutstanding == nil and ledger.requestById[order.id] == nil)
  assert(#ledger.database.requests == 0 and #ledger.database.crafts == 0)

  local personal = assert(ledger:SubmitCraft(457, 1, false))
  assert(ledger.pendingOrderRequest == nil and ledger.pendingRequest.id == personal.id)
  local result = assert(ledger:RecordResult({ operationID = 9101, itemID = 902, quantity = 1,
    resourcesReturned = {} }))
  assert(result.requestId == nil and result.recipeId == nil and result.outcomeSource == "unverified")
  assert(ledger.pendingRequest == nil and ledger.requestAmbiguous == true)
  assert(ledger.requestById[order.id] == nil and result.requestId ~= order.id)
end)

test("issue 31 session reset and purge clear pending order state", function()
  local ledger, clock = newLedger()
  local first = assert(ledger:SubmitCraft(456, 1, false, nil, {}, nil, false))
  assert(ledger.pendingOrderRequest.id == first.id)
  assert(ledger:CreateSession({ startedAt = clock.current + 1 }))
  assert(ledger.pendingOrderRequest == nil and ledger.nonpersonalOperationOutstanding == nil)

  local second = assert(ledger:SubmitCraft(457, 1, false, nil, {}, nil, false))
  assert(ledger.pendingOrderRequest.id == second.id)
  assert(ledger:Purge())
  assert(ledger.pendingOrderRequest == nil and ledger.pendingRequest == nil)
  assert(ledger.nonpersonalOperationOutstanding == nil and #ledger.database.requests == 0)

  local ambiguous = newLedger()
  assert(ambiguous:SubmitCraft(456, 1, false, nil, {}, nil, false))
  ambiguous:BeginCraft(456)
  ambiguous:BeginCraft(456)
  assert(ambiguous.pendingOrderRequest == nil and ambiguous.operationOwnershipUncertain == true)
  assert(ambiguous.nonpersonalOperationOutstanding == true)
  local late = assert(ambiguous:RecordResult({ operationID = 9104, itemID = 904, quantity = 1 }))
  assert(late.requestId == nil and late.outcomeSource == "unverified")

  local cancelled = newLedger()
  assert(cancelled:SubmitCraft(456, 1, false, nil, {}, nil, false))
  cancelled:CancelCraft()
  assert(cancelled.pendingOrderRequest == nil and cancelled.nonpersonalOperationOutstanding == nil)

  local invalidated = newLedger()
  assert(invalidated:SubmitCraft(456, 1, false, nil, {}, nil, false))
  invalidated:InvalidateCraft("CraftEnchant")
  assert(invalidated.pendingOrderRequest == nil and invalidated.operationOwnershipUncertain == true)
end)

test("issue 30 schema-2 migration preserves facts and is idempotent without inventing family allocations", function()
  local ledger = newLedger()
  local craft = assert(primaryResult(ledger, { resourcesReturned = { { reagent = { itemID = 50 }, quantity = 1 } } }))
  local originalReturn = reagentRow(ledger.database, 50).returnedQuantity
  local schema2 = {}
  local function copy(source)
    if type(source) ~= "table" then return source end
    local target = {}
    for key, value in pairs(source) do target[key] = copy(value) end
    return target
  end
  schema2 = unstamp(copy(ledger.database))
  schema2.schemaVersion = 2
  schema2.configurations = nil
  schema2.nextConfigurationKey = nil
  schema2.reagentRequirementSeries = nil
  for _, row in ipairs(schema2.craftSeries) do row.grossRequirementsCompleteCount = nil end
  for _, fact in ipairs(schema2.crafts) do
    fact.reagentRequirements, fact.grossRequirementsComplete, fact.materialsSavingsEligible = nil, nil, nil
  end
  for _, request in ipairs(schema2.requests) do
    request.requirements, request.grossRequirementsComplete, request.materialsSavingsEligible = nil, nil, nil
  end
  local migrated = assert(Ledger.New(schema2))
  assert(migrated.database.schemaVersion == Ledger.schemaVersion and migrated.migration.fromSchemaVersion == 2)
  assert(#migrated.database.reagentRequirementSeries == 0)
  assert(migrated.craftById[craft.id].outputItemId == craft.outputItemId)
  assert(reagentRow(migrated.database, 50).returnedQuantity == originalReturn)
  local reloaded = assert(Ledger.New(migrated.database))
  assert(reloaded.migration == nil and #reloaded.database.reagentRequirementSeries == 0)
  assert(reagentRow(reloaded.database, 50).returnedQuantity == originalReturn)
  assert(schema2.schemaVersion == 2)
end)

test("ordinary batch repeated begins preserve request inputs and independent operation IDs", function()
  local ledger = newLedger()
  local request = assert(ledger:SubmitCraft(1230869, 2, false, nil,
    { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 240991 } } },
    inputEvidence({ 240991 })))
  for operation = 9201, 9202 do
    ledger:BeginCraft(1230869)
    ledger:BeginCraft(1230869)
    local craft = assert(ledger:RecordResult({ operationID = operation, itemID = 241309, quantity = 5,
      resourcesReturned = { { reagent = { itemID = 240991 }, quantity = 2 } } }))
    assert(craft.recipeId == 1230869 and craft.requestId == request.id)
    assert(craft.inputComplete == true and craft.outcomeSource == "native")
  end
  assert(ledger.pendingRequest == nil and not ledger.operationOwnershipUncertain)
  assert(reagentRow(ledger.database, 240991).matchedAllocatedQuantity == 10)
end)

test("ordinary unowned result independently retains recipe and expected requirements without request facts", function()
  local ledger, clock = newLedger({ retentionDays = 1 })
  assert(ledger:AddDimension("recipe", 1230869))
  assert(ledger:AddDimension("item", 241309))
  assert(ledger:LearnRecipeOutput(1230869, 241309))
  assert(ledger:SubmitCraft(1230869, 2, false))
  ledger:CancelCraft()
  assert(ledger:SubmitCraft(1230869, 1, false, nil,
    { { dataSlotIndex = 9, quantity = 1, reagent = { itemID = 247724 } } }))
  local expected = { recipeId = 1230869, observation = "result", requirements = {
    { dataSlotIndex = 1, candidateItemIDs = { 240990, 240991 }, requiredQuantity = 5, source = "schematic" },
    { dataSlotIndex = 2, candidateItemIDs = { 236761, 236767 }, requiredQuantity = 8, source = "schematic" },
  } }
  local fact = assert(ledger:RecordResult({ operationID = 9301, itemID = 241309, quantity = 5,
    resourcesReturned = {
      { reagent = { itemID = 240991 }, quantity = 2 },
      { reagent = { itemID = 236761 }, quantity = 2 },
    } }, expected))
  assert(fact.recipeId == 1230869 and fact.requestId == nil and fact.inputComplete == nil)
  assert(fact.materialsSavingsEligible == nil and fact.grossRequirementsComplete == nil)
  assert(fact.outcomeSource == "unverified" and fact.resourcefulnessComplete == nil)
  assert(fact.requirementObservation == "result" and fact.requestCorrelationReason == "ownership-quarantine")
  assert(#fact.reagentRequirements == 2 and #ledger.database.reagentRequirementSeries == 2)
  assert(reagentRow(ledger.database, 240991).allocatedQuantity == nil)
  assert(reagentRow(ledger.database, 240991).matchedCraftCount == nil)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.craftById[fact.id].requirementObservation == "result")
  clock.current = clock.current + 2 * 86400
  loaded:Prune(clock.current)
  loaded = assert(Ledger.New(loaded.database, clock))
  assert(#loaded.database.crafts == 0 and #loaded.database.reagentRequirementSeries == 2)
  assert(reagentRow(loaded.database, 240991).returnedQuantity == 2)
end)

test("independent ordinary requirements reject ambiguous outputs and known stale operations", function()
  local ledger = newLedger()
  assert(ledger:AddDimension("recipe", 101))
  assert(ledger:AddDimension("recipe", 102))
  assert(ledger:AddDimension("item", 900))
  assert(ledger:LearnRecipeOutput(101, 900))
  assert(ledger:LearnRecipeOutput(102, 900))
  assert(ledger:SubmitCraft(101, 2, false))
  ledger:CancelCraft()
  assert(ledger:SubmitCraft(101, 1, false))
  local evidence = { recipeId = 101, observation = "result", requirements = {
    { dataSlotIndex = 1, candidateItemIDs = { 50 }, requiredQuantity = 2, source = "schematic" },
  } }
  local fact = assert(ledger:RecordResult({ operationID = 9401, itemID = 900, quantity = 1 }, evidence))
  assert(fact.recipeId == nil and fact.reagentRequirements == nil)
  assert(#ledger.database.reagentRequirementSeries == 0)
  local stale = assert(ledger:RecordResult({ operationID = 9401, itemID = 900, quantity = 1 }, evidence))
  assert(stale.recipeId == nil and stale.reagentRequirements == nil)
  local unique = newLedger()
  assert(unique:AddDimension("recipe", 101))
  assert(unique:AddDimension("item", 900))
  assert(unique:LearnRecipeOutput(101, 900))
  assert(unique:SubmitCraft(101, 2, false))
  unique:CancelCraft()
  assert(unique:SubmitCraft(101, 1, false))
  local missing = assert(unique:RecordResult({ operationID = 9402, itemID = 900, quantity = 1 },
    { recipeId = 101, observation = "result", requirements = {} }))
  assert(missing.recipeId == 101 and missing.reagentRequirements == nil and missing.requestId == nil)
  local duplicate = assert(unique:RecordResult({ operationID = 9402, itemID = 900, quantity = 1 }, evidence))
  assert(duplicate.recipeId == nil and duplicate.reagentRequirements == nil)
end)

test("consecutive completed Patron orders retire only their successful outstanding operation", function()
  local ledger, clock = newLedger()
  ledger:BeginCraft(1230854)
  local first = assert(ledger:SubmitCraft(1230854, 1, false, nil, {}, nil, false))
  local result = assert(ledger:RecordResult({ operationID = 1542737707, itemID = 268954, quantity = 5,
    resourcesReturned = { { reagent = { itemID = 236761 }, quantity = 2 } } }))
  assert(result.requestId == first.id and result.recipeId == first.recipeId)
  assert(ledger.pendingOrderRequest == nil)
  assert(ledger.nonpersonalOperationOutstanding == nil, "completed order must retire outstanding state")
  assert(not ledger.operationOwnershipUncertain)
  clock.current = clock.current + 17
  ledger:BeginCraft(1230869)
  local second = assert(ledger:SubmitCraft(1230869, 1, false, nil, {}, nil, false))
  assert(not ledger.operationOwnershipUncertain, "next clean order must not enter quarantine")
  local stale = assert(ledger:RecordResult({ operationID = 1542737707, itemID = 268954, quantity = 5 }))
  assert(stale.requestId == nil and stale.requestCorrelationReason == "observed-operation")
  assert(ledger.pendingOrderRequest.id == second.id and ledger.nonpersonalOperationOutstanding == true)
  local completed = assert(ledger:RecordResult({ operationID = 2613459660, itemID = 241309, quantity = 5 }))
  assert(completed.requestId == second.id and completed.recipeId == second.recipeId)
  assert(completed.materialsSavingsEligible == false and completed.outcomeSource == "native")
  assert(completed.hasResourcefulnessProc == false and completed.resourcefulnessComplete == true)
  assert(not ledger.pendingOrderRequest and not ledger.nonpersonalOperationOutstanding)
  assert(not ledger.operationOwnershipUncertain)
end)

test("unfinished Patron positions and rejected results never retire outstanding ownership safeguards", function()
  for _, mode in ipairs({ "partial", "bonus", "malformed", "rejected", "conflicting-begin" }) do
    local ledger = newLedger()
    ledger:BeginCraft(1230854)
    local request = assert(ledger:SubmitCraft(1230854, mode == "partial" and 2 or 1,
      false, nil, {}, nil, false))
    local payload = { operationID = 1542737707, itemID = 268954, quantity = 5 }
    if mode == "bonus" then payload.bonusCraft = true
    elseif mode == "malformed" then payload.quantity = nil
    elseif mode == "rejected" then ledger.database.nextCraftId = maxInteger
    elseif mode == "conflicting-begin" then
      ledger:BeginCraft(1230854)
      ledger:BeginCraft(1230869)
    end
    local result = ledger:RecordResult(payload)
    if mode == "rejected" then
      assert(result == nil and ledger.pendingOrderRequest.id == request.id)
      ledger.database.nextCraftId = 1
    elseif mode == "partial" then
      assert(result.requestId == request.id and ledger.pendingOrderRequest.remaining == 1)
    else assert(result.requestId == nil) end
    assert(ledger.nonpersonalOperationOutstanding == true)
    assert(ledger:SubmitCraft(1230869, 1, false, nil, {}, nil, false))
    assert(ledger.operationOwnershipUncertain == true)
    local later = assert(ledger:RecordResult({ operationID = 2613459660, itemID = 241309, quantity = 5 }))
    assert(later.requestId == nil and later.outcomeSource == "unverified")
    assert(later.requestCorrelationReason == "ownership-quarantine")
    assert(ledger.nonpersonalOperationOutstanding == true and ledger.operationOwnershipUncertain == true)
  end
end)

test("historical quarantined Patron repair restores only evidenced recipe identity", function()
  local ledger, clock = newLedger()
  assert(ledger:SubmitCraft(1230854, 1, false, nil, {}, nil, false))
  local request = assert(ledger:SubmitCraft(1230869, 1, false, nil,
    { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 240991 } } },
    inputEvidence({ 240991 }), false))
  local craft = assert(ledger:RecordResult({ operationID = 2613459660, itemID = 241309, quantity = 5 }))
  assert(craft.requestId == nil and craft.recipeId == nil and craft.outcomeSource == "unverified")
  assert(ledger:LearnRecipeOutput(1230869, 241309))
  assert(ledger:RepairUnknownRecipes({ [241309] = true }).repairedCount == 1)
  local repaired = ledger.craftById[craft.id]
  assert(repaired.recipeId == 1230869 and repaired.requestId == nil)
  assert(repaired.outcomeSource == "unverified" and repaired.requestCorrelationReason == "ownership-quarantine")
  assert(repaired.hasResourcefulnessProc == nil and repaired.resourcefulnessComplete == nil)
  assert(repaired.inputComplete == nil and repaired.reagentRequirements == nil)
  assert(#(ledger.reagentsByCraftId[craft.id] or {}) == 0)
  assert(ledger.requestById[request.id].allocations[1].allocatedQuantity == 5)
  local totals = ledger.database.craftSeries[1]
  assert(totals.recipeId == 1230869 and totals.matchedCraftCount == 0)
  assert(totals.resourcefulnessAuthoritativeProcCountObservedCount == 0)
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.craftById[craft.id].requestId == nil)
  assert(loaded:RepairUnknownRecipes({ [241309] = true }).repairedCount == 0)
end)

test("issue 40: persistence-equivalent configurations preserve every referenced key and grain", function()
  local fixture = assert(loadfile(testsRoot .. "/fixtures/configuration-aliases.lua"))()
  for _, digits in ipairs({ 14, 16, 17 }) do
    local clock = { wall = function() return 1800000000 end }
    local source, keys = fixture(Ledger, clock, digits)
    local original = deepCopy(source)
    if digits < 17 then
      assert(keys[1] ~= keys[2])
      deepEqual(source.configurations[keys[1]], source.configurations[keys[2]])
    end
    local loaded = assert(Ledger.New(source, clock))
    deepEqual(source, original)
    deepEqual(loaded.database, original)
    for _, collection in ipairs({ "crafts", "requests", "craftSeries", "resourcefulnessSets",
        "reagentSeries", "reagentRequirementSeries", "firstCraftRewards" }) do
      assert(#loaded.database[collection] > 0, collection)
      for _, row in ipairs(loaded.database[collection]) do
        assert(row.configurationKey and loaded.database.configurations[row.configurationKey], collection)
      end
    end
    assert(loaded:CreateSession({}))
    local conditions = source.configurations[keys[2]]
    local configuration = deepCopy(conditions)
    configuration.scope = "request"
    local request = assert(loaded:SubmitCraft(123, 1, false, nil, {}, nil, true,
      { context = { kind = "personal" }, configuration = configuration }))
    assert(request.configurationKey == math.min(keys[1], keys[2]))
    assert(loaded.database.nextConfigurationKey == source.nextConfigurationKey)
    assert(Ledger.New(loaded.database, clock))
    for _, corrupt in ipairs({
      function(data) data.configurations[keys[2]].stats.ingenuity.ratingPct = "invalid" end,
      function(data) data.nextConfigurationKey = keys[2] end,
      function(data) data.crafts[1].configurationKey = source.nextConfigurationKey + 10 end,
    }) do
      local invalid = deepCopy(source)
      corrupt(invalid)
      unchangedAfter(invalid, function() return Ledger.New(invalid, clock) end)
    end
  end
end)

test("issue 40: percentage signatures use hundredths without changing stored measurements", function()
  local ledger, clock = newLedger()
  local function submit(configuration)
    configuration.scope = "request"
    local observation = { context = { kind = "personal" }, configuration = configuration }
    local original = deepCopy(observation)
    local request = assert(ledger:SubmitCraft(123, 1, false, nil, {}, nil, true, observation))
    deepEqual(observation, original)
    ledger:CancelCraft()
    return request.configurationKey
  end
  for _, stat in ipairs({ "multicraft", "resourcefulness", "ingenuity", "craftingSpeed" }) do
    for _, field in ipairs({ "ratingPct", "bonusRatingPct" }) do
      local function conditions(value) return { stats = { [stat] = { [field] = value } } } end
      local key = submit(conditions(12.34000015258789))
      assert(submit(conditions(12.34)) == key)
      assert(submit(conditions(12.3449)) == key)
      assert(submit(conditions(12.3451)) ~= key)
      assert(submit(conditions(12.35)) == submit(conditions(12.3451)))
      assert(submit(conditions(1)) ~= submit(conditions(100)))
      assert(submit(conditions(0)) == submit(conditions(-0.00001)))
      assert(submit(conditions(0.0049)) == submit(conditions(0)))
      assert(submit(conditions(0.0051)) == submit(conditions(0.01)))
      assert(submit(conditions(99.9999)) == submit(conditions(100)))
      assert(ledger.database.configurations[key].stats[stat][field] == 12.34000015258789)
    end
  end
  for _, field in ipairs({ "baseSkill", "bonusSkill", "baseDifficulty", "bonusDifficulty",
      "craftingQuality", "concentrationCost", "ingenuityRefund", "lowerSkillThreshold", "upperSkillTreshold" }) do
    assert(submit({ stats = { [field] = 100 } }) ~= submit({ stats = { [field] = 101 } }))
    assert(submit({ stats = { [field] = 100.001 } }) ~= submit({ stats = { [field] = 100.002 } }))
  end
  assert(submit({ stats = { multicraft = { rating = 100.001 } } }) ~=
    submit({ stats = { multicraft = { rating = 100.002 } } }))
  assert(submit({ recipeLevel = 1.001 }) ~= submit({ recipeLevel = 1.002 }))
  assert(submit({ equipment = { { slot = 23, itemID = 9007199254740990 } } }) ~=
    submit({ equipment = { { slot = 23, itemID = 9007199254740991 } } }))
  assert(submit({ buffs = { { spellID = 123, applications = 1 } } }) ~=
    submit({ buffs = { { spellID = 123, applications = 2 } } }))
  assert(submit({ finishingReagents = { { itemID = 123, quantity = 1 } } }) ~=
    submit({ finishingReagents = { { itemID = 123, quantity = 2 } } }))
  assert(submit({ useConcentration = true }) ~= submit({ useConcentration = false }))
  local original = deepCopy(ledger.database)
  local loaded = assert(Ledger.New(ledger.database, clock))
  deepEqual(loaded.database, original)
end)

test("issue 40: rebuilt canonical index preserves near-equivalent historical snapshots verbatim", function()
  local fixture = assert(loadfile(testsRoot .. "/fixtures/configuration-aliases.lua"))()
  local clock = { wall = function() return 1800000000 end }
  local source, keys = fixture(Ledger, clock)
  source.configurations[keys[1]].stats.ingenuity.ratingPct = 12.34
  source.configurations[keys[2]].stats.ingenuity.ratingPct = 12.34000015258789
  local original = deepCopy(source)
  local loaded = assert(Ledger.New(source, clock))
  deepEqual(loaded.database, original)
  assert(loaded:CreateSession({}))
  local configuration = deepCopy(source.configurations[keys[2]])
  configuration.scope = "request"
  local request = assert(loaded:SubmitCraft(123, 1, false, nil, {}, nil, true,
    { context = { kind = "personal" }, configuration = configuration }))
  assert(request.configurationKey == keys[1])
  deepEqual(loaded.database.configurations, original.configurations)
  for _, collection in ipairs({ "crafts", "craftSeries", "resourcefulnessSets",
      "reagentSeries", "reagentRequirementSeries", "firstCraftRewards" }) do
    deepEqual(loaded.database[collection], original[collection])
  end
end)

test("issue 40: canonical percentages reuse keys across repeated persistence cycles", function()
  local function roundTrip(value, digits)
    if type(value) == "number" then return tonumber(string.format("%." .. digits .. "g", value)) end
    if type(value) ~= "table" then return value end
    local copy = {}
    for key, child in pairs(value) do copy[key] = roundTrip(child, digits) end
    return copy
  end
  for _, digits in ipairs({ 14, 16, 17 }) do
    local ledger, clock = newLedger()
    local observation = { context = { kind = "personal" },
      configuration = { scope = "request", stats = { ingenuity = {
        rating = 211, ratingPct = 21.100000381469727, bonusRatingPct = 21.100000381469727 } } } }
    for cycle = 1, 8 do
      assert(ledger:CreateSession({}))
      local request = assert(ledger:SubmitCraft(123, 1, false, nil, {}, nil, true, observation))
      assert(request.configurationKey == 1 and ledger.database.nextConfigurationKey == 2)
      ledger:ObserveAttempt(123, observation)
      local refreshed = deepCopy(observation)
      refreshed.configuration.stats.ingenuity.ratingPct = 21.1
      ledger:ConfigurationChanged(refreshed)
      assert(not ledger.configurationChanged)
      refreshed.configuration.stats.ingenuity.ratingPct = 21.11
      ledger:ConfigurationChanged(refreshed)
      assert(ledger.configurationChanged)
      ledger.configurationChanged = nil
      assert(ledger:RecordResult({ operationID = cycle, itemID = 456, quantity = 1 }))
      ledger = assert(Ledger.New(roundTrip(ledger.database, digits), clock))
      assert(#ledger.database.crafts == cycle and ledger.database.nextConfigurationKey == 2)
    end
  end
end)

test("Recycling build-70448 replay keeps submitted identity across next-begin-before-result", function()
  local fixture = dofile(testsRoot .. "/fixtures/retail-recycling-70448.lua")
  local ledger, clock = newLedger()
  for _, event in ipairs(fixture.events) do
    clock.current = 1800000000 + event.elapsed - fixture.events[1].elapsed
    local arguments = event.arguments
    if event.name == "TRADE_SKILL_CRAFT_BEGIN" then ledger:BeginCraft(arguments[1])
    elseif event.name == "CALL_POST:C_TradeSkillUI.CraftSalvage" then
      assert(ledger:SubmitSalvage(arguments[1], arguments[2]))
    elseif event.name == "TRADE_SKILL_ITEM_CRAFTED_RESULT" then
      local craft = assert(ledger:RecordResult(arguments[1]))
      assert(craft.recipeId == fixture.recipeId and craft.requestId == nil)
      assert(craft.outcomeSource == "unverified" and craft.resourcefulnessComplete == nil)
    end
  end
  assert(#ledger.database.crafts == 3 and #ledger.database.requests == 0)
  assert(ledger.pendingSalvage.remaining == 181 and not ledger.ambiguousRecipe)
  assert(ledger.database.crafts[3].hasResourcefulnessProc == true)
  assert(ledger.database.recipeOutputs[fixture.recipeId] == nil)
  assert(Ledger.New(ledger.database, clock))
end)

test("salvage multi-output identity is bounded and independent of subsequent requests", function()
  local ledger = newLedger()
  assert(ledger:SubmitSalvage(1229930, 2))
  local first = assert(ledger:RecordResult({ operationID = 100, itemID = 243581, quantity = 4 }))
  assert(first.recipeId == 1229930 and ledger.pendingSalvage.remaining == 1)
  ledger:BeginCraft(1229930)
  local extra = assert(ledger:RecordResult({ operationID = 100, itemID = 500, quantity = 1, bonusCraft = true }))
  assert(extra.recipeId == first.recipeId and ledger.pendingSalvage.remaining == 1)
  assert(ledger:RecordResult({ operationID = 101, itemID = 243581, quantity = 3 }).recipeId == 1229930)
  assert(not ledger.pendingSalvage and not ledger.nonpersonalOperationOutstanding)
  -- Synthetic different-recipe submission and delayed old output, not observed in the Recycling trace.
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 100, itemID = 501, quantity = 1 }).recipeId == 1229930)
  assert(ledger.pendingSalvage.remaining == 1)
  assert(ledger:RecordResult({ operationID = 102, itemID = 502, quantity = 1 }).recipeId == 1231127)
  assert(not ledger.pendingSalvage and not ledger.operationOwnershipUncertain)
  local request = assert(ledger:SubmitCraft(12, 1, false))
  assert(ledger:RecordResult({ operationID = 102, itemID = 503, quantity = 1 }).recipeId == 1231127)
  assert(ledger.pendingRequest.remaining == 1)
  local personal = assert(ledger:RecordResult({ operationID = 103, itemID = 504, quantity = 1 }))
  assert(personal.recipeId == 12 and personal.requestId == request.id and personal.outcomeSource == "native")
  for id = 104, 104 + Ledger.recentOperationLimit do
    assert(ledger:SubmitSalvage(1229930, 1))
    assert(ledger:RecordResult({ operationID = id, itemID = 243581, quantity = 1 }).recipeId == 1229930)
  end
  assert(#ledger.salvageOperationOrder == Ledger.recentOperationLimit)
  assert(rowCount(ledger.salvageOperations) == Ledger.recentOperationLimit)
  assert(ledger.salvageOperations[100] == nil)
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 100, itemID = 505, quantity = 1 }).recipeId == 1229930)
  assert(ledger.pendingSalvage.remaining == 1)
end)

test("salvage missing fields, conflicting begins and unfinished replacements fail closed", function()
  local ledger = newLedger()
  unchangedAfter(ledger.database, function() return ledger:SubmitSalvage(nil, 1) end)
  unchangedAfter(ledger.database, function() return ledger:SubmitSalvage(1229930, 0) end)
  assert(ledger:SubmitSalvage(1229930, 2))
  ledger:BeginCraft(nil)
  assert(ledger:RecordResult({ itemID = 243581, quantity = 1 }).recipeId == nil)
  assert(ledger:RecordResult({ operationID = 10, itemID = 243581 }).recipeId == nil)
  assert(ledger.pendingSalvage.remaining == 2 and not ledger.operationOwnershipUncertain)
  assert(ledger:RecordResult({ operationID = 11, itemID = 243581, quantity = 1 }).recipeId == 1229930)
  ledger:BeginCraft(1231127)
  assert(ledger:RecordResult({ operationID = 12, itemID = 243581, quantity = 1 }).recipeId == nil)
  assert(ledger.operationOwnershipUncertain)
  assert(ledger:CreateSession({}))
  assert(ledger:SubmitSalvage(1229930, 2))
  assert(ledger:RecordResult({ operationID = 20, itemID = 243581, quantity = 1 }).recipeId == 1229930)
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 21, itemID = 243581, quantity = 1 }).recipeId == nil)
  assert(ledger:RecordResult({ operationID = 20, itemID = 500, quantity = 1 }).recipeId == 1229930)
  assert(ledger.pendingSalvage.remaining == 1)
end)

test("salvage bonus-first outputs count once and first-craft rewards never consume positions", function()
  local ledger = newLedger()
  assert(ledger:SubmitSalvage(1229930, 2))
  local bonus = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1, bonusCraft = true }))
  assert(bonus.recipeId == 1229930 and ledger.pendingSalvage.remaining == 1)
  local reward = assert(ledger:RecordResult({ operationID = 10, itemID = 600, quantity = 1, firstCraftReward = true }))
  assert(reward.firstCraftReward and reward.recipeId == 1229930 and #ledger.database.crafts == 1)
  assert(ledger.pendingSalvage.remaining == 1)
  assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }).recipeId == 1229930)
  assert(ledger.pendingSalvage.remaining == 1)
  assert(ledger:RecordResult({ operationID = 11, itemID = 502, quantity = 1 }).recipeId == 1229930)
  assert(not ledger.pendingSalvage and #ledger.database.crafts == 2)
end)

test("salvage completion does not depend on begin, quote, stop or diagnostic events", function()
  for _, recipeId in ipairs({ 1229930, 1231127, 1231132 }) do
    local ledger = newLedger()
    for id = 1, 3 do
      assert(ledger:SubmitSalvage(recipeId, 1))
      assert(ledger:RecordResult({ operationID = id, itemID = 500, quantity = 1 }).recipeId == recipeId)
      assert(not ledger.pendingSalvage and not ledger.operationOwnershipUncertain)
    end
    assert(#ledger.database.crafts == 3 and #ledger.database.requests == 0)
  end
end)

test("salvage cancellation preserves only known IDs; clear and purge retire positive identity", function()
  for _, reset in ipairs({ "cancel", "clear", "purge" }) do
    local ledger = newLedger()
    assert(ledger:SubmitSalvage(1229930, 2))
    assert(ledger:RecordResult({ operationID = 10, itemID = 243581, quantity = 1 }))
    if reset == "cancel" then ledger:CancelCraft()
    elseif reset == "clear" then assert(ledger:ClearHistory())
    else assert(ledger:Purge()) end
    assert(not ledger.pendingSalvage and ledger.operationOwnershipUncertain)
    assert(ledger:SubmitSalvage(1231127, 1))
    assert(ledger:RecordResult({ operationID = 11, itemID = 500, quantity = 1 }).recipeId == nil)
    local late = assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }))
    assert(late.recipeId == (reset == "cancel" and 1229930 or nil))
    assert(ledger.pendingSalvage.remaining == 1)
  end
end)

-- Synthetic lifecycle extensions; only the fixture replay above is live-trace evidence.
test("salvage unseen late operations cannot cross an unfinished batch boundary", function()
  for _, boundary in ipairs({ "replace", "cancel" }) do
    local ledger = newLedger()
    assert(ledger:SubmitSalvage(1229930, 2))
    assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }).recipeId == 1229930)
    -- Operation 11 belongs to the old batch but has not produced any callback yet.
    assert(ledger.observedOperationIds[11] == nil)
    if boundary ~= "replace" then ledger:CancelCraft() end
    assert(ledger:SubmitSalvage(1231127, 2))
    assert(ledger.operationOwnershipUncertain)
    for _, operationId in ipairs({ 11, 12 }) do
      local craft = assert(ledger:RecordResult({ operationID = operationId, itemID = 500, quantity = 1 }))
      assert(craft.recipeId == nil and craft.outcomeSource == "unverified")
      assert(ledger.pendingSalvage.remaining == 2)
    end
    assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }).recipeId == 1229930)
    assert(ledger.pendingSalvage.remaining == 2)
  end
end)

test("salvage completed batches preserve identity across same and different recipe transitions", function()
  local fixture = dofile(testsRoot .. "/fixtures/retail-recycling-70448.lua")
  for _, nextRecipeId in ipairs({ fixture.recipeId, 1231127, 1231132 }) do
    local ledger = newLedger()
    -- Shorten the real batch to its three retained results; all following events are synthetic.
    assert(ledger:SubmitSalvage(fixture.recipeId, 3))
    local firstOperationId
    for _, event in ipairs(fixture.events) do
      if event.name == "TRADE_SKILL_CRAFT_BEGIN" then ledger:BeginCraft(event.arguments[1])
      elseif event.name == "TRADE_SKILL_ITEM_CRAFTED_RESULT" then
        local payload = event.arguments[1]
        firstOperationId = firstOperationId or payload.operationID
        assert(ledger:RecordResult(payload).recipeId == fixture.recipeId)
      end
    end
    assert(not ledger.pendingSalvage and not ledger.nonpersonalOperationOutstanding)
    -- A known late output between submissions does not reopen the completed batch.
    assert(ledger:RecordResult({ operationID = firstOperationId, itemID = 500, quantity = 1 }).recipeId == fixture.recipeId)
    assert(not ledger.nonpersonalOperationOutstanding and not ledger.operationOwnershipUncertain)
    assert(ledger:SubmitSalvage(nextRecipeId, 2))
    assert(ledger:RecordResult({ operationID = firstOperationId, itemID = 501, quantity = 1 }).recipeId == fixture.recipeId)
    assert(ledger.pendingSalvage.remaining == 2)
    for _, operationId in ipairs({ 10, 11 }) do
      assert(ledger:RecordResult({ operationID = operationId, itemID = 500, quantity = 1 }).recipeId == nextRecipeId)
      local remaining = ledger.pendingSalvage and ledger.pendingSalvage.remaining
      assert(remaining == (operationId == 10 and 1 or nil))
      assert(ledger:RecordResult({ operationID = operationId, itemID = 502, quantity = 1 }).recipeId == nextRecipeId)
      assert((ledger.pendingSalvage and ledger.pendingSalvage.remaining) == remaining)
    end
    assert(not ledger.nonpersonalOperationOutstanding and not ledger.operationOwnershipUncertain)
    assert(#ledger.database.crafts == 5 and #ledger.database.requests == 0)
  end
end)

test("salvage unexpected unseen outputs between batches quarantine later unseen operations", function()
  local ledger = newLedger()
  assert(ledger:SubmitSalvage(1229930, 1))
  assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }).recipeId == 1229930)
  assert(not ledger.nonpersonalOperationOutstanding)
  -- These IDs cannot all belong to the counted, completed one-operation batch.
  -- Once this contradiction is observable, later ownership must fail closed.
  local unexpected = assert(ledger:RecordResult({ operationID = 11, itemID = 500, quantity = 1 }))
  assert(unexpected.recipeId == nil)
  assert(ledger.operationOwnershipUncertain)
  assert(ledger:SubmitSalvage(1231127, 1))
  for _, operationId in ipairs({ 11, 12, 13 }) do
    assert(ledger:RecordResult({ operationID = operationId, itemID = 500, quantity = 1 }).recipeId == nil)
    assert(ledger.pendingSalvage.remaining == 1)
  end
  assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }).recipeId == 1229930)
  assert(ledger.pendingSalvage.remaining == 1 and ledger.database.recipeOutputs[1231127] == nil)
end)

test("salvage 184-operation batches outgrow the identity cache without losing active ownership", function()
  local fixture = dofile(testsRoot .. "/fixtures/retail-recycling-70448.lua")
  local ledger = newLedger()
  assert(ledger:SubmitSalvage(fixture.recipeId, fixture.requestedCount))
  -- Synthetic outputs/count stress, not the 184 individual results from the original trace.
  for operationId = 1, fixture.requestedCount do
    ledger:BeginCraft(fixture.recipeId)
    assert(ledger:RecordResult({ operationID = operationId, itemID = 243581, quantity = 3 }).recipeId == fixture.recipeId)
    assert(rowCount(ledger.salvageOperations) == math.min(operationId, Ledger.recentOperationLimit))
    if operationId < fixture.requestedCount then
      assert(ledger.pendingSalvage.remaining == fixture.requestedCount - operationId)
      assert(ledger.nonpersonalOperationOutstanding)
    else assert(not ledger.pendingSalvage and not ledger.nonpersonalOperationOutstanding) end
    -- Exercise both sides of eviction while the long batch is still active.
    if operationId == Ledger.recentOperationLimit + 1 then
      assert(ledger:RecordResult({ operationID = 1, itemID = 500, quantity = 1 }).recipeId == fixture.recipeId)
      assert(ledger.pendingSalvage.remaining == fixture.requestedCount - operationId)
    end
    assert(not ledger.operationOwnershipUncertain)
  end
  assert(#ledger.salvageOperationOrder == 64 and ledger.observedOperationIds[1])
  -- Known evicted callbacks between batches are negative evidence, not a new contradiction.
  ledger:BeginCraft(fixture.recipeId)
  assert(ledger:RecordResult({ operationID = 1, itemID = 501, quantity = 1 }).recipeId == fixture.recipeId)
  assert(not ledger.operationOwnershipUncertain)
  -- Eviction and negative identity survive history pruning.
  ledger:Prune(ledger.wall() + 61 * 86400)
  assert(ledger.observedOperationIds[1] and ledger.salvageOperations[1] == nil)
  assert(ledger:SubmitSalvage(1231127, 1))
  assert(ledger:RecordResult({ operationID = 1, itemID = 502, quantity = 1 }).recipeId == nil)
  assert(ledger:RecordResult({ operationID = fixture.requestedCount, itemID = 503, quantity = 1 }).recipeId == fixture.recipeId)
  assert(ledger.pendingSalvage.remaining == 1 and not ledger.operationOwnershipUncertain)
  assert(ledger:RecordResult({ operationID = 185, itemID = 504, quantity = 1 }).recipeId == 1231127)
  assert(not ledger.pendingSalvage and not ledger.nonpersonalOperationOutstanding)
  assert(not ledger.operationOwnershipUncertain and #ledger.database.requests == 0)
end)

test("salvage input and request configuration snapshots attach once per distinct operation", function()
  local ledger, clock = newLedger()
  local capture = { allocations = {
      { itemId = 245807, allocatedQuantity = 5 },
      { itemId = 700, allocatedQuantity = 1, dataSlotIndex = 2 },
    }, observation = { context = { kind = "personal", source = "submitted-call", isRecraft = false },
      configuration = { scope = "request", useConcentration = false,
        statsCoverage = "reported", stats = { baseSkill = 100 } } } }
  assert(ledger:SubmitSalvage(1229930, 2, capture))
  capture.allocations[1].allocatedQuantity = 99
  capture.observation.configuration.stats.baseSkill = 999
  local first = assert(ledger:RecordResult({ operationID = 10, itemID = 243581, quantity = 2,
    resourcesReturned = { { reagent = { itemID = 245807 }, quantity = 1 } } }))
  assert(first.configurationKey and first.configurationScope == "request" and first.craftType == "personal")
  assert(first.outcomeSource == "unverified" and first.inputComplete == nil and first.requestId == nil)
  assert(first.grossRequirementsComplete == nil and first.resourcefulnessComplete == nil)
  assert(ledger.database.configurations[first.configurationKey].stats.baseSkill == 100)
  assert(ledger.reagentsByCraftId[first.id][1].allocatedQuantity == 5)
  assert(ledger.reagentsByCraftId[first.id][1].inputTotalComplete == false)
  local extra = assert(ledger:RecordResult({ operationID = 10, itemID = 500, quantity = 1 }))
  assert(extra.recipeId == 1229930 and extra.configurationKey == first.configurationKey)
  assert(extra.id == first.id and #ledger.reagentsByCraftId[extra.id] == 3 and ledger.pendingSalvage.remaining == 1)
  local second = assert(ledger:RecordResult({ operationID = 11, itemID = 243581, quantity = 3 }))
  assert(second.configurationKey == first.configurationKey and second.configurationScope == "request")
  assert(ledger.reagentsByCraftId[second.id][1].allocatedQuantity == 5)
  assert(not ledger.pendingSalvage and #ledger.database.requests == 0)
  assert(ledger.database.recipeOutputs[1229930] == nil)
  assert(ledger:SubmitSalvage(1231127, 1, capture))
  local delayed = assert(ledger:RecordResult({ operationID = 10, itemID = 501, quantity = 1 }))
  assert(delayed.recipeId == 1229930 and delayed.configurationKey == first.configurationKey)
  assert(delayed.id == first.id and #ledger.reagentsByCraftId[delayed.id] == 3 and ledger.pendingSalvage.remaining == 1)
  ledger:CancelCraft()
  local loaded = assert(Ledger.New(ledger.database, clock))
  assert(loaded.craftById[first.id].configurationKey == first.configurationKey)
  local row = reagentRow(loaded.database, 245807)
  assert(row.allocatedQuantity == 10 and row.matchedCraftCount == nil)
  assert(loaded:CreateSession({}))
  assert(loaded:SubmitSalvage(1231127, 2, capture))
  loaded:CancelCraft()
  local late = assert(loaded:RecordResult({ operationID = 12, itemID = 243581, quantity = 1 }))
  assert(late.recipeId == nil and late.configurationKey == nil and #loaded.reagentsByCraftId[late.id] == 0)
end)

test("invalid salvage capture is rejected without mutating persistent data", function()
  local ledger = newLedger()
  for _, capture in ipairs({
    { allocations = { { itemId = 245807, allocatedQuantity = 0 } } },
    { allocations = { false } },
    { observation = { context = { kind = "invalid" } } },
  }) do
    unchangedAfter(ledger.database, function() return ledger:SubmitSalvage(1229930, 1, capture) end)
  end
end)

test("capture lineage survives reload while copies receive fresh recording sessions", function()
  local function literal(value)
    if type(value) == "string" then return string.format("%q", value) end
    if type(value) ~= "table" then return tostring(value) end
    local entries = {}
    for key, child in pairs(value) do entries[#entries + 1] = "[" .. literal(key) .. "]=" .. literal(child) end
    return "{" .. table.concat(entries, ",") .. "}"
  end

  local original, clock = newLedger()
  local craft = assert(primaryResult(original, { itemID = 301 }))
  local snapshot = original.database
  local root, session, observation = assert(snapshot.captureLineage),
    assert(snapshot.dimensions.sessions[1].captureSession), assert(craft.captureObservation)

  local saved = assert(loadstring("return " .. literal(snapshot)))
  local left = assert(Ledger.New(saved(), clock))
  local right = assert(Ledger.New(saved(), clock))
  for _, ledger in ipairs({ left, right }) do
    assert(ledger.database.captureLineage == root)
    assert(ledger.database.dimensions.sessions[1].captureSession == session)
    assert(ledger.database.crafts[1].captureObservation == observation)
    assert(ledger.currentSessionId == nil, "a loaded session must not be resumed")
    assert(ledger:CreateSession({ startedAt = clock.current }))
  end
  assert(left.currentSessionId == right.currentSessionId)
  assert(left.database.dimensions.sessions[2].captureSession ~= right.database.dimensions.sessions[2].captureSession)
  local a = assert(primaryResult(left, { itemID = 302 }))
  local b = assert(primaryResult(right, { itemID = 302 }))
  assert(a.id == b.id and a.timestamp == b.timestamp)
end)

test("different captures separate even with coincident session nonce and local IDs", function()
  local original, clock = newLedger()
  local left = assert(Ledger.New(original.database, clock))
  local right = assert(Ledger.New(original.database, clock))
  math.randomseed(541)
  assert(left:CreateSession({ startedAt = clock.current }))
  math.randomseed(541)
  assert(right:CreateSession({ startedAt = clock.current }))
  assert(left.database.dimensions.sessions[2].captureSession == right.database.dimensions.sessions[2].captureSession)
  local a = assert(primaryResult(left, { itemID = 302 }))
  local b = assert(primaryResult(right, { itemID = 303 }))
  assert(a.id == b.id and a.timestamp == b.timestamp)
  assert(a.captureObservation ~= b.captureObservation)
end)

test("lineage metadata is additive and invalid partial lineage leaves saved data untouched", function()
  local original, clock = newLedger()
  assert(primaryResult(original, { itemID = 301 }))
  local snapshot = unstamp(Ledger.CopyObservation(original.database))
  local loaded = assert(Ledger.New(snapshot, clock))
  assert(loaded.database.captureLineage == nil and loaded.database.crafts[1].captureObservation == nil)
  assert(loaded:CreateSession({}))
  assert(primaryResult(loaded, { itemID = 302 }).captureObservation)
  assert(loaded.database.crafts[1].captureObservation == nil and loaded.database.dimensions.sessions[1].captureSession == nil)
  assert(Ledger.New(loaded.database, clock))

  for _, corrupt in ipairs({
    function(data) data.captureLineage = nil end,
    function(data) data.captureLineage = {} end,
    function(data) data.dimensions.sessions[2].captureSession = nil end,
    function(data) data.crafts[2].captureObservation = nil end,
    function(data) data.crafts[2].captureObservation = "1-00000000000000" end,
    function(data) data.crafts[2].companionCraftOrigin = "ambiguous" end,
  }) do
    local data = Ledger.CopyObservation(loaded.database)
    corrupt(data)
    unchangedAfter(data, function()
      local ledger, reason = Ledger.New(data, clock)
      assert(not ledger and reason:find("capture", 1, true), reason)
      return ledger, reason
    end)
  end
end)

print(string.format("%d ledger tests passed", passed))