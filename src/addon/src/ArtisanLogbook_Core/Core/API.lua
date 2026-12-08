local _, addon = ...
local API = {}
ArtisanLogbookAPI = API

function API.GetVersion()
  return 1
end

function API.SetDiagnosticObserver(observer)
  if observer ~= nil and type(observer) ~= "function" then
    return nil, "invalid-callback"
  end
  addon.diagnosticObserver = observer
  return true
end

local facets = { "characters", "realms", "expansions", "professions", "recipes" }
local filterFields = { time = true, characters = true, realms = true, expansions = true,
  professions = true, recipes = true, craftType = true, isRecraft = true, configuration = true,
  contextSource = true, configurationObservation = true }
local observationFilterFields = { "scope", "statsCoverage", "equipmentCoverage", "buffsCoverage", "finishingCoverage", "buffListVersion" }
local craftTypes = { personal = true, orders = true, order = true, patron = true, public = true,
  guild = true, ["personal-order"] = true, unknown = true }
local subscribers = {}

local function fields(row, names)
  if not row then return nil end
  local result = {}
  for _, name in ipairs(names) do
    local value = row[name]
    if type(value) == "string" or type(value) == "number" or type(value) == "boolean" then
      result[name] = value
    end
  end
  return result
end

local function dimension(ledger, kind, id)
  return ledger.dimensionRows[kind][id]
end

local function expansion(ledger, row)
  return fields(row, { "key", "name", "chronologicalOrder" })
end

local function realm(ledger, row)
  return fields(row, { "key", "name", "identityScope", "projectId", "regionId", "gameRealmId" })
end

local function character(ledger, row)
  local result = fields(row, { "key", "name", "guid", "classFile" })
  if result then result.realm = realm(ledger, dimension(ledger, "realm", row.realmDimensionId)) end
  return result
end

local function profession(ledger, row)
  local result = fields(row, { "name" })
  if result then
    result.skillLineId = row.id
    result.expansion = expansion(ledger, dimension(ledger, "expansion", row.expansionDimensionId))
  end
  return result
end

local function recipe(ledger, row)
  local result = fields(row, { "name", "maxQuality" })
  if result then
    result.id = row.id
    result.profession = profession(ledger, dimension(ledger, "profession", row.professionId))
    result.expansion = expansion(ledger, dimension(ledger, "expansion", row.expansionDimensionId))
  end
  return result
end

local function item(ledger, id)
  local row = dimension(ledger, "item", id)
  local result = fields(row, { "name" })
  if result then
    result.id = row.id
    result.expansion = expansion(ledger, dimension(ledger, "expansion", row.expansionDimensionId))
  end
  return result
end

local projectors = { characters = character, realms = realm, expansions = expansion,
  professions = profession, recipes = recipe }

local function related(ledger, craft)
  local session = dimension(ledger, "session", craft.sessionId)
  local recipeRow = dimension(ledger, "recipe", craft.recipeId)
  return {
    observation = craft, configuration = ledger.database.configurations[craft.configurationKey],
    characters = session and dimension(ledger, "character", session.characterDimensionId),
    realms = session and dimension(ledger, "realm", session.realmDimensionId),
    recipes = recipeRow,
    professions = dimension(ledger, "profession", craft.professionId or
      (recipeRow and recipeRow.professionId)),
    expansions = recipeRow and dimension(ledger, "expansion", recipeRow.expansionDimensionId),
  }
end

local function identity(facet, row)
  if not row then return nil end
  if facet == "recipes" or facet == "professions" then return row.id end
  return row.key
end

local function allocation(ledger, row)
  local result = fields(row, { "dataSlotIndex", "quality", "allocatedQuantity", "returnedQuantity", "source",
    "fixed", "inputTotalComplete" })
  result.item = item(ledger, row.itemId)
  return result
end

local function projectObservation(ledger, row, result)
  local conditions = ledger.database.configurations[row.configurationKey]
  result.context = { kind = row.craftType or "unknown", isRecraft = row.isRecraft, source = row.contextSource }
  result.configurationObservation = fields(row, { "statsCoverage", "equipmentCoverage", "buffsCoverage",
    "finishingCoverage", "buffListVersion" })
  result.configurationObservation.scope = row.configurationScope
  result.configurationCoverage = row.configurationUnavailableReason or "unavailable"
  if conditions then
    result.configuration = ledger.CopyObservation(conditions)
    result.configuration.key = string.format("%.0f", row.configurationKey)
    result.configuration.identityBasis = "observed-fields"
    result.configurationCoverage = row.configurationScope
  end
end

local function projectCraft(ledger, craft)
  local result = fields(craft, { "id", "sessionId", "timestamp", "gameOperationId", "outputQuality", "outputItemLevel",
    "outputQuantity", "multicraftBonus", "concentrationSpent", "concentrationCurrencyId",
    "hasIngenuityProc", "ingenuityRefund", "hasResourcefulnessProc", "resourcefulnessComplete",
    "outcomeSource", "quoteObserved", "inputComplete", "grossRequirementsComplete",
    "materialsSavingsEligible", "requirementObservation", "requestCorrelationReason", "attemptKind",
    "outputAmbiguous", "lastObservedAt" })
  local rows = related(ledger, craft)
  projectObservation(ledger, craft, result)
  result.character = character(ledger, rows.characters)
  result.realm = realm(ledger, rows.realms)
  result.profession = profession(ledger, rows.professions)
  result.recipe = recipe(ledger, rows.recipes)
  result.expansion = expansion(ledger, rows.expansions)
  result.outputItem = item(ledger, craft.outputItemId)
  if craft.outputs then
    result.outputs = {}
    for _, output in ipairs(craft.outputs) do
      local projected = fields(output, { "quantity", "quality", "itemLevel", "timestamp", "legacyCraftId", "quantityAmbiguous" })
      projected.item = item(ledger, output.itemId)
      projected.measurements = ledger.CopyObservation(output.measurements)
      projected.returns = {}
      for _, returned in ipairs(output.returns) do
        projected.returns[#projected.returns + 1] = allocation(ledger, returned)
      end
      result.outputs[#result.outputs + 1] = projected
    end
  end
  result.reagents = {}
  for _, row in ipairs(ledger.reagentsByCraftId[craft.id] or {}) do
    result.reagents[#result.reagents + 1] = allocation(ledger, row)
  end
  result.reagentRequirements = {}
  for _, requirement in ipairs(craft.reagentRequirements or {}) do
    local projected = fields(requirement, { "dataSlotIndex", "requiredQuantity", "source" })
    projected.candidateItems = {}
    for _, itemId in ipairs(requirement.candidateItemIDs) do
      projected.candidateItems[#projected.candidateItems + 1] = item(ledger, itemId)
    end
    result.reagentRequirements[#result.reagentRequirements + 1] = projected
  end
  local request = ledger.requestById[craft.requestId]
  if request then
    result.request = fields(request, { "id", "timestamp", "requestedCount", "useConcentration",
      "concentrationCost", "baseSkill", "baseDifficulty", "craftingQuality", "inputComplete",
      "grossRequirementsComplete" })
    result.request.recipe = recipe(ledger, dimension(ledger, "recipe", request.recipeId))
    projectObservation(ledger, request, result.request)
    if request.allocations then
      result.request.allocations = {}
      for _, row in ipairs(request.allocations) do
        result.request.allocations[#result.request.allocations + 1] = allocation(ledger, row)
      end
    end
    if request.fixedReagents then
      result.request.fixedReagents = {}
      for _, row in ipairs(request.fixedReagents) do
        local fixed = fields(row, { "dataSlotIndex", "requiredQuantity" })
        fixed.item = item(ledger, row.itemId)
        fixed.source = "schematic"
        fixed.inputTotalComplete = row.inputTotalComplete == true
        result.request.fixedReagents[#result.request.fixedReagents + 1] = fixed
      end
    end
    if request.requirements then
      result.request.requirements = {}
      for _, requirement in ipairs(request.requirements) do
        local projected = fields(requirement, { "dataSlotIndex", "requiredQuantity", "source" })
        projected.candidateItems = {}
        for _, itemId in ipairs(requirement.candidateItemIDs) do
          projected.candidateItems[#projected.candidateItems + 1] = item(ledger, itemId)
        end
        result.request.requirements[#result.request.requirements + 1] = projected
      end
    end
    result.request.materialsSavingsEligible = request.materialsSavingsEligible ~= false
  end
  return result
end

local function finite(value)
  return type(value) == "number" and value == value and value > -math.huge and value < math.huge
end

local function integer(value, minimum)
  return finite(value) and value >= minimum and value % 1 == 0
end

local function keysAllowed(value, allowed)
  if type(value) ~= "table" or getmetatable(value) ~= nil then return false end
  for key in pairs(value) do
    if not allowed[key] then return false end
  end
  return true
end

local function normalizeFilter(filter)
  if filter == nil then filter = {} end
  if not keysAllowed(filter, filterFields) then return nil, "invalid-filter" end
  local normalized, signature = {}, {}
  if filter.craftType ~= nil and not craftTypes[filter.craftType] then return nil, "invalid-filter" end
  if filter.isRecraft ~= nil and type(filter.isRecraft) ~= "boolean" then return nil, "invalid-filter" end
  normalized.craftType, normalized.isRecraft = filter.craftType, filter.isRecraft
  if filter.contextSource ~= nil and filter.contextSource ~= "submitted-call" and filter.contextSource ~= "claimed-order" then
    return nil, "invalid-filter"
  end
  normalized.contextSource = filter.contextSource
  local evidenceSignature = {}
  if filter.configurationObservation ~= nil then
    local evidence = filter.configurationObservation
    if not keysAllowed(evidence, { scope = true, statsCoverage = true, equipmentCoverage = true,
        buffsCoverage = true, finishingCoverage = true, buffListVersion = true }) then return nil, "invalid-filter" end
    local available = { statsCoverage = "reported", equipmentCoverage = "observed",
      buffsCoverage = "supported-list", finishingCoverage = "submitted" }
    for key, value in pairs(evidence) do
      if key == "scope" then
        if value ~= "request" and value ~= "attempt-start" then return nil, "invalid-filter" end
      elseif key == "buffListVersion" then
        if not integer(value, 1) then return nil, "invalid-filter" end
      elseif value ~= available[key] and value ~= "partial" and value ~= "unavailable" then return nil, "invalid-filter" end
    end
    normalized.configurationObservation = fields(evidence, observationFilterFields)
    for _, key in ipairs(observationFilterFields) do evidenceSignature[#evidenceSignature + 1] = tostring(evidence[key] or "-") end
  end
  local configurationSignature = {}
  if filter.configuration ~= nil then
    local allowed = { key = true, stat = true, minimumRating = true, maximumRating = true, equipmentItemID = true,
      equipmentGUID = true, buffSpellID = true, finishingItemID = true, useConcentration = true }
    if not keysAllowed(filter.configuration, allowed) then return nil, "invalid-filter" end
    local selection = {}
    for key, value in pairs(filter.configuration) do
      if key == "minimumRating" or key == "maximumRating" then
        if not finite(value) then return nil, "invalid-filter" end
      elseif key == "equipmentItemID" or key == "buffSpellID" or key == "finishingItemID" then
        if not integer(value, 1) then return nil, "invalid-filter" end
      elseif key == "useConcentration" then
        if type(value) ~= "boolean" then return nil, "invalid-filter" end
      elseif type(value) ~= "string" or value == "" then return nil, "invalid-filter" end
      selection[key] = value
      local text = tostring(value)
      configurationSignature[#configurationSignature + 1] = key .. ":" .. #text .. ":" .. text
    end
    if selection.stat and not ({ multicraft = true, resourcefulness = true, ingenuity = true, craftingSpeed = true })[selection.stat] then
      return nil, "invalid-filter"
    end
    if (selection.minimumRating or selection.maximumRating) and not selection.stat then return nil, "invalid-filter" end
    if selection.minimumRating and selection.maximumRating and selection.minimumRating > selection.maximumRating then
      return nil, "invalid-filter"
    end
    normalized.configuration = selection
    table.sort(configurationSignature)
  end
  if filter.time ~= nil then
    if not keysAllowed(filter.time, { from = true, to = true }) then return nil, "invalid-filter" end
    local from, to = filter.time.from, filter.time.to
    if (from ~= nil and not finite(from)) or (to ~= nil and not finite(to)) or
        (from ~= nil and to ~= nil and from > to) then return nil, "invalid-filter" end
    normalized.time = { from = from, to = to }
    signature[#signature + 1] = from and string.format("%.17g", from) or ""
    signature[#signature + 1] = to and string.format("%.17g", to) or ""
  else
    signature = { "", "" }
  end
  for _, facet in ipairs(facets) do
    local values = filter[facet]
    local sorted, set = {}, {}
    if values ~= nil then
      if type(values) ~= "table" or getmetatable(values) ~= nil then return nil, "invalid-filter" end
      local count = 0
      for key, value in pairs(values) do
        if not integer(key, 1) then return nil, "invalid-filter" end
        if facet == "recipes" or facet == "professions" then
          if not integer(value, 0) then return nil, "invalid-filter" end
        elseif type(value) ~= "string" or value == "" then
          return nil, "invalid-filter"
        end
        count = count + 1
        if not set[value] then sorted[#sorted + 1] = value; set[value] = true end
      end
      if count ~= #values then return nil, "invalid-filter" end
      for index = 1, count do
        if values[index] == nil then return nil, "invalid-filter" end
      end
      normalized[facet] = set
    end
    table.sort(sorted)
    local encoded = {}
    for _, value in ipairs(sorted) do
      local text = type(value) == "number" and string.format("%.17g", value) or value
      encoded[#encoded + 1] = #text .. ":" .. text
    end
    signature[#signature + 1] = values ~= nil and ("[" .. table.concat(encoded) .. "]") or "-"
  end
  signature[#signature + 1] = tostring(filter.craftType or "")
  signature[#signature + 1] = tostring(filter.isRecraft)
  signature[#signature + 1] = filter.contextSource or "-"
  signature[#signature + 1] = table.concat(evidenceSignature, ":")
  signature[#signature + 1] = filter.configuration and ("[" .. table.concat(configurationSignature, "|") .. "]") or "-"
  return normalized, table.concat(signature, "|")
end

local function observationMatches(rows, filter)
  local observation = rows.observation or {}
  local kind = observation.craftType or "unknown"
  if filter.craftType == "orders" then
    if kind == "personal" or kind == "unknown" then return false end
  elseif filter.craftType and kind ~= filter.craftType then return false end
  if filter.isRecraft ~= nil and observation.isRecraft ~= filter.isRecraft then return false end
  if filter.contextSource and observation.contextSource ~= filter.contextSource then return false end
  for key, value in pairs(filter.configurationObservation or {}) do
    if observation[key == "scope" and "configurationScope" or key] ~= value then return false end
  end
  local selection = filter.configuration
  if not selection then return true end
  local configuration = rows.configuration
  if not configuration then return false end
  if selection.key and string.format("%.0f", observation.configurationKey) ~= selection.key then return false end
  if selection.useConcentration ~= nil and configuration.useConcentration ~= selection.useConcentration then return false end
  if selection.stat then
    local stat = configuration.stats and configuration.stats[selection.stat]
    if not stat or stat.rating == nil or (selection.minimumRating and stat.rating < selection.minimumRating) or
        (selection.maximumRating and stat.rating > selection.maximumRating) then return false end
  end
  if selection.equipmentItemID or selection.equipmentGUID then
    local found = false
    for _, equipment in ipairs(configuration.equipment or {}) do
      if (not selection.equipmentItemID or selection.equipmentItemID == equipment.itemID) and
          (not selection.equipmentGUID or selection.equipmentGUID == equipment.guid) then found = true end
    end
    if not found then return false end
  end
  for _, spec in ipairs({ { "buffSpellID", "buffs", "spellID" }, { "finishingItemID", "finishingReagents", "itemID" } }) do
    if selection[spec[1]] then
      local found = false
      for _, entry in ipairs(configuration[spec[2]] or {}) do if entry[spec[3]] == selection[spec[1]] then found = true end end
      if not found then return false end
    end
  end
  return true
end

local function matches(craft, rows, filter, excluded)
  if not observationMatches(rows, filter) then return false end
  local time = filter.time
  if time and ((time.from and craft.timestamp < time.from) or
      (time.to and craft.timestamp >= time.to)) then return false end
  for _, facet in ipairs(facets) do
    if facet ~= excluded and filter[facet] then
      local value = identity(facet, rows[facet])
      if value == nil or not filter[facet][value] then return false end
    end
  end
  return true
end

local indexNames = {
  characters = "craftIdsByCharacter", realms = "craftIdsByRealm",
  recipes = "craftIdsByRecipe", professions = "craftIdsByProfession",
  expansions = "craftIdsByExpansion",
}

local function union(left, right)
  local result, i, j = {}, 1, 1
  while i <= #left or j <= #right do
    local a, b = left[i], right[j]
    if b == nil or (a ~= nil and a < b) then
      result[#result + 1] = a; i = i + 1
    elseif a == nil or b < a then
      result[#result + 1] = b; j = j + 1
    else
      result[#result + 1] = a; i = i + 1; j = j + 1
    end
  end
  return result
end

-- Start with the smallest selected population; other facets remain AND constraints.
local function candidateIds(ledger, filter, excluded, maximum)
  local chosen, smallest = nil, math.min(#ledger.craftIds, maximum or math.huge)
  for _, facet in ipairs(facets) do
    if facet ~= excluded and filter[facet] then
      local index, count = ledger[indexNames[facet]], 0
      for value in pairs(filter[facet]) do count = count + #(index[value] or {}) end
      if count <= smallest then chosen, smallest = facet, count end
    end
  end
  if not chosen then return ledger.craftIds end
  local result
  for value in pairs(filter[chosen]) do
    local ids = ledger[indexNames[chosen]][value]
    if ids then result = result and union(result, ids) or ids end
  end
  return result or {}
end

local function timeBefore(left, right)
  if left.timestamp == right.timestamp then return left.id < right.id end
  return left.timestamp < right.timestamp
end

local function lowerBound(ledger, ids, boundary)
  local first, last = 1, #ids + 1
  while first < last do
    local middle = math.floor((first + last) / 2)
    if timeBefore(ledger.craftById[ids[middle]], boundary) then
      first = middle + 1
    else
      last = middle
    end
  end
  return first
end

function API.GetCraft(id)
  if not integer(id, 1) then return nil, "invalid-id" end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local craft = ledger.craftById[id]
  if craft then return projectCraft(ledger, craft) end
  return nil, "not-found"
end

local function projectSession(ledger, row)
  local result = fields(row, { "id", "key", "startedAt", "addonVersion", "wowVersion", "wowBuild",
    "wowBuildDate", "interface", "projectId", "locale" })
  result.character = character(ledger, dimension(ledger, "character", row.characterDimensionId))
  result.realm = realm(ledger, dimension(ledger, "realm", row.realmDimensionId))
  result.capabilities = ledger.CopyObservation(row.capabilities)
  return result
end

function API.GetSession(id)
  if not integer(id, 1) then return nil, "invalid-id" end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local row = dimension(ledger, "session", id)
  if not row then return nil, "not-found" end
  return projectSession(ledger, row)
end

function API.GetSessions(options)
  if options == nil then options = {} end
  if not keysAllowed(options, { limit = true, cursor = true }) then return nil, "invalid-options" end
  local limit = options.limit
  if limit == nil then limit = 20 end
  if not integer(limit, 1) or limit > 200 then return nil, "invalid-options" end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local rows = ledger.database.dimensions.sessions
  local high = rows[#rows] and rows[#rows].id or 0
  local after = math.huge
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" then return nil, "invalid-cursor" end
    local savedHigh, savedAfter = options.cursor:match("^sessions:1:(%d+):(%d+)$")
    savedHigh, savedAfter = tonumber(savedHigh), tonumber(savedAfter)
    if not integer(savedHigh, 1) or savedHigh > high or not integer(savedAfter, 1) or
        savedAfter > savedHigh then return nil, "invalid-cursor" end
    high, after = savedHigh, savedAfter
  end
  local page = { sessions = {}, currentSessionId = ledger.currentSessionId }
  for index = #rows, 1, -1 do
    local row = rows[index]
    if row.id <= high and row.id < after then
      if #page.sessions == limit then
        page.nextCursor = string.format("sessions:1:%d:%d", high, page.sessions[limit].id)
        break
      end
      page.sessions[#page.sessions + 1] = projectSession(ledger, row)
    end
  end
  return page
end

function API.GetCrafts(filter, options)
  local normalized, signature = normalizeFilter(filter)
  if not normalized then return nil, signature end
  if options == nil then options = {} end
  if not keysAllowed(options, { limit = true, direction = true, cursor = true }) then
    return nil, "invalid-options"
  end
  local limit = options.limit
  if limit == nil then limit = 50 end
  local direction = options.direction
  if direction == nil then direction = "desc" end
  if not integer(limit, 1) or limit > 200 or (direction ~= "asc" and direction ~= "desc") then
    return nil, "invalid-options"
  end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local highWater = ledger.database.nextCraftId - 1
  local anchorTime, anchorId
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" then return nil, "invalid-cursor" end
    local order, high, id, timestamp, query =
      options.cursor:match("^1:(%a+):(%d+):(%d+):([^:]+):(.*)$")
    high, id, timestamp = tonumber(high), tonumber(id), tonumber(timestamp)
    if order ~= direction or query ~= signature or not integer(high, 1) or high > highWater or
        not integer(id, 1) or id > high or not finite(timestamp) then
      return nil, "invalid-cursor"
    end
    highWater, anchorId, anchorTime = high, id, timestamp
  end
  local ordered = ledger.craftIdsByTime
  local candidates = candidateIds(ledger, normalized, nil, #ordered / 4)
  -- Sparse selections sort only their IDs. Broad/unfiltered pages seek the time index.
  if #candidates < #ordered / 4 then
    ordered = {}
    for index, id in ipairs(candidates) do ordered[index] = id end
    table.sort(ordered, function(left, right)
      return timeBefore(ledger.craftById[left], ledger.craftById[right])
    end)
  end
  local time = normalized.time or {}
  local first = time.from and lowerBound(ledger, ordered, { timestamp = time.from, id = -math.huge }) or 1
  local last = time.to and lowerBound(ledger, ordered, { timestamp = time.to, id = -math.huge }) - 1 or #ordered
  if anchorId then
    local position = lowerBound(ledger, ordered, { timestamp = anchorTime, id = anchorId })
    if direction == "asc" then
      if ordered[position] == anchorId and ledger.craftById[anchorId].timestamp == anchorTime then
        position = position + 1
      end
      first = math.max(first, position)
    else
      last = math.min(last, position - 1)
    end
  end
  local step = direction == "asc" and 1 or -1
  local position = direction == "asc" and first or last
  local selected = {}
  while position >= first and position <= last and #selected <= limit do
    local craft = ledger.craftById[ordered[position]]
    if craft.id <= highWater and matches(craft, related(ledger, craft), normalized) then
      selected[#selected + 1] = craft
    end
    position = position + step
  end
  local hasMore = #selected > limit
  if hasMore then selected[#selected] = nil end
  local page = { crafts = {} }
  for _, craft in ipairs(selected) do
    page.crafts[#page.crafts + 1] = projectCraft(ledger, craft)
  end
  if hasMore then
    local last = selected[#selected]
    page.nextCursor = string.format("1:%s:%.0f:%.0f:%.17g:%s",
      direction, highWater, last.id, last.timestamp, signature)
  end
  return page
end

local function seriesRelated(ledger, row)
  local characterRow = dimension(ledger, "character", row.characterDimensionId)
  local recipeRow = dimension(ledger, "recipe", row.recipeId)
  return {
    observation = row, configuration = ledger.database.configurations[row.configurationKey],
    characters = characterRow,
    realms = characterRow and dimension(ledger, "realm", characterRow.realmDimensionId),
    recipes = recipeRow,
    professions = recipeRow and dimension(ledger, "profession", recipeRow.professionId),
    expansions = recipeRow and dimension(ledger, "expansion", recipeRow.expansionDimensionId),
  }
end

function API.GetCraftSeries(filter, options)
  local normalized, reason = normalizeFilter(filter)
  if not normalized then return nil, reason end
  local time = normalized.time
  if time and ((time.from and time.from % 86400 ~= 0) or (time.to and time.to % 86400 ~= 0)) then
    return nil, "invalid-filter"
  end
  if options == nil then options = {} end
  if not keysAllowed(options, {}) then return nil, "invalid-options" end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local selected, combined = {}, {}
  local days = ledger.seriesDays
  local first, last = 1, #days + 1
  if time and time.from then
    while first < last do
      local middle = math.floor((first + last) / 2)
      if days[middle] < time.from then first = middle + 1 else last = middle end
    end
  end
  for index = first, #days do
    local day = days[index]
    if time and time.to and day >= time.to then break end
    for _, group in pairs(ledger.seriesByKey[day]) do
      for _, row in pairs(group) do
        if matches({ timestamp = day }, seriesRelated(ledger, row), normalized) then
          local key = day .. ":" .. (row.characterDimensionId or 0) .. ":" .. (row.recipeId or 0)
          local total = combined[key]
          if not total then
            total = ledger.CopyObservation(row)
            total.configurationKey = nil
            combined[key], selected[#selected + 1] = total, total
          else
            for field, value in pairs(row) do
              if type(value) == "number" and field ~= "bucketStart" and field ~= "characterDimensionId" and
                  field ~= "recipeId" and field ~= "configurationKey" and field ~= "buffListVersion" then
                total[field] = (total[field] or 0) + value
              end
            end
          end
        end
      end
    end
  end
  table.sort(selected, function(left, right)
    if left.bucketStart ~= right.bucketStart then return left.bucketStart < right.bucketStart end
    local leftCharacter = dimension(ledger, "character", left.characterDimensionId)
    local rightCharacter = dimension(ledger, "character", right.characterDimensionId)
    local leftKey, rightKey = leftCharacter and leftCharacter.key or "", rightCharacter and rightCharacter.key or ""
    if leftKey ~= rightKey then return leftKey < rightKey end
    local leftRecipe = dimension(ledger, "recipe", left.recipeId)
    local rightRecipe = dimension(ledger, "recipe", right.recipeId)
    local leftId = identity("recipes", leftRecipe) or -1
    local rightId = identity("recipes", rightRecipe) or -1
    if leftId ~= rightId then return leftId < rightId end
    return false
  end)
  local result = { series = {} }
  for _, row in ipairs(selected) do
    local projected = fields(row, { "bucketStart", "craftCount", "outputQuantity", "multicraftBonus",
      "concentrationSpent", "outputQuantityObservedCount", "multicraftBonusObservedCount",
      "concentrationSpentObservedCount", "ingenuityProcCount", "ingenuityProcCountObservedCount",
      "ingenuityRefund", "ingenuityRefundObservedCount", "resourcefulnessProcCount",
      "resourcefulnessProcCountObservedCount", "resourcefulnessAuthoritativeProcCount",
      "resourcefulnessAuthoritativeProcCountObservedCount", "quoteObservedCount", "inputCompleteCount",
      "matchedCraftCount", "grossRequirementsCompleteCount" })
    local rows = seriesRelated(ledger, row)
    projected.character = character(ledger, rows.characters)
    projected.realm = realm(ledger, rows.realms)
    projected.recipe = recipe(ledger, rows.recipes)
    projected.profession = profession(ledger, rows.professions)
    projected.expansion = expansion(ledger, rows.expansions)
    result.series[#result.series + 1] = projected
  end
  return result
end

local outcomeMetrics = { "outputQuantity", "multicraftBonus", "multicraftProcCount",
  "concentrationSpent", "ingenuityProcCount", "ingenuityRefund", "resourcefulnessProcCount",
  "resourcefulnessCompleteProcCount", "resourcefulnessAuthoritativeProcCount" }
local coverageCounts = { "quoteObservedCount", "inputCompleteCount", "matchedCraftCount",
  "grossRequirementsCompleteCount" }

local function outcomeQuery(recipeId, filter)
  if not integer(recipeId, 0) then return nil, "invalid-id" end
  if filter ~= nil and not keysAllowed(filter, { time = true, characters = true, craftType = true,
      isRecraft = true, configuration = true, contextSource = true, configurationObservation = true }) then
    return nil, "invalid-filter"
  end
  local normalized, signature = normalizeFilter(filter)
  if not normalized then return nil, signature end
  local time = normalized.time
  if time and ((time.from and time.from % 86400 ~= 0) or (time.to and time.to % 86400 ~= 0)) then
    return nil, "invalid-filter"
  end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local days = ledger.seriesDays
  local first, last = 1, #days + 1
  if time and time.from then
    while first < last do
      local middle = math.floor((first + last) / 2)
      if days[middle] < time.from then first = middle + 1 else last = middle end
    end
  end
  return { ledger = ledger, recipeId = recipeId, filter = normalized, first = first,
    signature = tostring(recipeId) .. ":" .. signature }
end

local function visitOutcomes(query, visit)
  local ledger, filter = query.ledger, query.filter
  for position = query.first, #ledger.seriesDays do
    local day = ledger.seriesDays[position]
    if filter.time and filter.time.to and day >= filter.time.to then break end
    for characterId, recipes in pairs(ledger.seriesByKey[day]) do
      local characterRow = ledger.dimensionRows.character[characterId]
      if not filter.characters or (characterRow and filter.characters[characterRow.key]) then
        for _, row in pairs(recipes) do
          if (row.recipeId or 0) == query.recipeId and observationMatches(seriesRelated(ledger, row), filter) then
            visit(row, day, characterId)
          end
        end
      end
    end
  end
end

local function observationCoverage(ledger, row, totals)
  local configuration = ledger.database.configurations[row.configurationKey]
  local counts = { contextObservedCount = row.craftType ~= nil and row.craftType ~= "unknown",
    configurationObservedCount = configuration ~= nil,
    requestConfigurationCount = configuration and row.configurationScope == "request",
    attemptStartConfigurationCount = configuration and row.configurationScope == "attempt-start" }
  for _, name in ipairs({ "contextObservedCount", "configurationObservedCount", "requestConfigurationCount",
      "attemptStartConfigurationCount" }) do
    totals[name] = (totals[name] or 0) + (counts[name] and row.craftCount or 0)
  end
end

function API.GetRecipeOutcomes(recipeId, filter, options)
  local query, reason = outcomeQuery(recipeId, filter)
  if not query then return nil, reason end
  if options == nil then options = {} end
  if not keysAllowed(options, { buckets = true }) or
      (options.buckets ~= nil and (not integer(options.buckets, 1) or options.buckets > 200)) then
    return nil, "invalid-options"
  end
  local totals, firstDay, lastDay = { craftCount = 0, firstCraftRewardCount = 0 }, nil, nil
  for _, metric in ipairs(outcomeMetrics) do totals[metric .. "ObservedCount"] = 0 end
  for _, field in ipairs(coverageCounts) do totals[field] = 0 end
  visitOutcomes(query, function(row, day)
    firstDay, lastDay = firstDay or day, day
    totals.craftCount = totals.craftCount + row.craftCount
    observationCoverage(query.ledger, row, totals)
    for _, metric in ipairs(outcomeMetrics) do
      if row[metric] ~= nil then totals[metric] = (totals[metric] or 0) + row[metric] end
      totals[metric .. "ObservedCount"] = totals[metric .. "ObservedCount"] + row[metric .. "ObservedCount"]
    end
    for _, field in ipairs(coverageCounts) do totals[field] = totals[field] + row[field] end
  end)
  -- First-craft rewards are rare child results (at most a few per recipe and character).
  local period, characters = query.filter.time, query.filter.characters
  for _, reward in ipairs(query.ledger.database.firstCraftRewards) do
    local characterRow = query.ledger.dimensionRows.character[reward.characterDimensionId]
    if reward.recipeId == recipeId and (not period or ((not period.from or reward.bucketStart >= period.from) and
        (not period.to or reward.bucketStart < period.to))) and
        (not characters or (characterRow and characters[characterRow.key])) and
        observationMatches(seriesRelated(query.ledger, reward), query.filter) then
      totals.firstCraftRewardCount = totals.firstCraftRewardCount + reward.rewardCount
    end
  end
  local result = { totals = totals, series = {} }
  if not firstDay then return result end
  local time = query.filter.time or {}
  result.from, result.to = time.from or firstDay, time.to or (lastDay + 86400)
  result.bucketSeconds = math.max(1, math.ceil((result.to - result.from) / 86400 /
    (options.buckets or 60))) * 86400
  local buckets = {}
  visitOutcomes(query, function(row, day)
    local position = math.floor((day - result.from) / result.bucketSeconds) + 1
    buckets[position] = (buckets[position] or 0) + row.craftCount
  end)
  for position = 1, math.ceil((result.to - result.from) / result.bucketSeconds) do
    result.series[#result.series + 1] = {
      bucketStart = result.from + (position - 1) * result.bucketSeconds,
      craftCount = buckets[position] or 0,
    }
  end
  return result
end

function API.GetRecipeConfigurations(recipeId, filter, options)
  local query, reason = outcomeQuery(recipeId, filter)
  if not query then return nil, reason end
  options = options or {}
  if not keysAllowed(options, { limit = true, cursor = true }) then return nil, "invalid-options" end
  local limit = options.limit or 50
  if not integer(limit, 1) or limit > 200 then return nil, "invalid-options" end
  local prefix, after = "configurations:" .. query.signature .. "\n", nil
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" or options.cursor:sub(1, #prefix) ~= prefix then return nil, "invalid-cursor" end
    after = options.cursor:sub(#prefix + 1)
    local identity = after:match("^(%d+):")
    if not identity or #identity ~= 16 then return nil, "invalid-cursor" end
  end
  local groups, keys, coverage = {}, {}, { craftCount = 0 }
  visitOutcomes(query, function(row)
    coverage.craftCount = coverage.craftCount + row.craftCount
    observationCoverage(query.ledger, row, coverage)
    local key = string.format("%016.0f:", row.configurationKey or 0) .. tostring(query.ledger.GrainKey(nil, row))
    if after and key <= after then return end
    local group = groups[key]
    if not group then
      group = { totals = { craftCount = 0 } }
      projectObservation(query.ledger, row, group)
      for _, metric in ipairs(outcomeMetrics) do group.totals[metric .. "ObservedCount"] = 0 end
      for _, field in ipairs(coverageCounts) do group.totals[field] = 0 end
      groups[key], keys[#keys + 1] = group, key
    end
    local totals = group.totals
    totals.craftCount = totals.craftCount + row.craftCount
    for _, metric in ipairs(outcomeMetrics) do
      if row[metric] ~= nil then totals[metric] = (totals[metric] or 0) + row[metric] end
      totals[metric .. "ObservedCount"] = totals[metric .. "ObservedCount"] + row[metric .. "ObservedCount"]
    end
    for _, field in ipairs(coverageCounts) do totals[field] = totals[field] + row[field] end
  end)
  table.sort(keys)
  local result = { configurations = {}, coverage = coverage }
  for index = 1, math.min(limit, #keys) do result.configurations[index] = groups[keys[index]] end
  if #keys > limit then result.nextCursor = prefix .. keys[limit] end
  return result
end

local pageMeasures = {
  sets = { "craftCount", "authoritativeCraftCount" },
  items = { "returnedQuantity" },
  reagents = { "returnedQuantity", "allocatedQuantity", "allocationCount", "matchedCraftCount",
    "matchedAllocatedQuantity", "matchedReturnedQuantity", "matchedReturnCount" },
}

local function returnedPage(recipeId, filter, options, kind)
  local query, reason = outcomeQuery(recipeId, filter)
  if not query then return nil, reason end
  if options == nil then options = {} end
  if not keysAllowed(options, { limit = true, cursor = true }) then return nil, "invalid-options" end
  local limit = options.limit or 50
  if not integer(limit, 1) or limit > 200 then return nil, "invalid-options" end
  local prefix = kind .. ":" .. query.signature .. "\n"
  local after
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" or options.cursor:sub(1, #prefix) ~= prefix then
      return nil, "invalid-cursor"
    end
    after = options.cursor:sub(#prefix + 1)
    if kind ~= "sets" then
      after = tonumber(after)
      if not integer(after, 1) then return nil, "invalid-cursor" end
    elseif not after:match("^%d[%d,]*$") then return nil, "invalid-cursor" end
  end
  local index = kind == "sets" and query.ledger.returnSetIndex or query.ledger.reagentIndex
  local measures = pageMeasures[kind]
  local selected, keys = {}, {}
  local coverage = { craftCount = 0, quoteObservedCount = 0, inputCompleteCount = 0, matchedCraftCount = 0,
    returnObservedCount = 0 }
  visitOutcomes(query, function(series, day, characterId)
    coverage.craftCount = coverage.craftCount + series.craftCount
    coverage.quoteObservedCount = coverage.quoteObservedCount + series.quoteObservedCount
    coverage.inputCompleteCount = coverage.inputCompleteCount + series.inputCompleteCount
    coverage.matchedCraftCount = coverage.matchedCraftCount + series.matchedCraftCount
    coverage.returnObservedCount = coverage.returnObservedCount +
      series.resourcefulnessAuthoritativeProcCountObservedCount
    local bucket = index[day]
    local recipes = bucket and bucket[characterId]
    for key, row in pairs(recipes and recipes[query.ledger.GrainKey(recipeId, series)] or {}) do
      if (kind ~= "items" or row.returnedQuantity ~= nil) and (after == nil or key > after) and
          (#keys < limit + 1 or key <= keys[#keys]) then
        if selected[key] == nil then
          keys[#keys + 1] = key
          table.sort(keys)
          if #keys > limit + 1 then
            selected[keys[#keys]] = nil
            keys[#keys] = nil
          end
          selected[key] = {}
        end
        local totals = selected[key]
        for _, measure in ipairs(measures) do
          if row[measure] ~= nil then totals[measure] = (totals[measure] or 0) + row[measure] end
        end
      end
    end
  end)
  local rows = {}
  local result = kind == "reagents" and { reagents = rows, coverage = coverage } or { returns = rows }
  for position = 1, math.min(limit, #keys) do
    local key = keys[position]
    local totals = selected[key]
    for _, measure in ipairs(measures) do
      if totals[measure] ~= nil and not finite(totals[measure]) then return nil, "quantity-overflow" end
    end
    if kind == "sets" then
      local itemIds = {}
      for text in key:gmatch("[^,]+") do itemIds[#itemIds + 1] = tonumber(text) end
      rows[#rows + 1] = { itemIds = itemIds, craftCount = totals.craftCount,
        authoritativeCraftCount = totals.authoritativeCraftCount or 0 }
    elseif kind == "items" then
      rows[#rows + 1] = { item = item(query.ledger, key), returnedQuantity = totals.returnedQuantity }
    else
      totals.item = item(query.ledger, key)
      totals.allocationCount = totals.allocationCount or 0
      totals.matchedCraftCount = totals.matchedCraftCount or 0
      rows[#rows + 1] = totals
    end
  end
  if #keys > limit then result.nextCursor = prefix .. tostring(keys[limit]) end
  return result
end

function API.GetRecipeReturnSets(recipeId, filter, options)
  return returnedPage(recipeId, filter, options, "sets")
end

function API.GetRecipeReturnedReagents(recipeId, filter, options)
  return returnedPage(recipeId, filter, options, "items")
end

function API.GetRecipeReagentStatistics(recipeId, filter, options)
  return returnedPage(recipeId, filter, options, "reagents")
end

function API.GetRecipeReagentRequirements(recipeId, filter, options)
  local query, reason = outcomeQuery(recipeId, filter)
  if not query then return nil, reason end
  options = options or {}
  if not keysAllowed(options, { limit = true, cursor = true }) then return nil, "invalid-options" end
  local limit = options.limit or 50
  if not integer(limit, 1) or limit > 200 then return nil, "invalid-options" end
  local prefix = "requirements:" .. query.signature .. "\n"
  local after = options.cursor
  if after ~= nil and (type(after) ~= "string" or after:sub(1, #prefix) ~= prefix) then
    return nil, "invalid-cursor"
  end
  after = after and after:sub(#prefix + 1) or nil
  if after then
    local previous, count
    count = 0
    for text in after:gmatch("[^,]+") do
      if not text:match("^[1-9]%d*$") then return nil, "invalid-cursor" end
      local itemId = tonumber(text)
      if not integer(itemId, 1) or (previous and itemId <= previous) then return nil, "invalid-cursor" end
      previous, count = itemId, count + 1
    end
    if count < 1 then return nil, "invalid-cursor" end
  end
  local totals = {}
  local ledger, overflow = query.ledger, false
  visitOutcomes(query, function(series, day, characterId)
    local requirementDay = ledger.requirementIndex[day]
        local families = requirementDay and requirementDay[characterId] and
          requirementDay[characterId][ledger.GrainKey(recipeId, series)]
        for key, row in pairs(families or {}) do
          local total = totals[key] or { requiredQuantity = 0, craftCount = 0 }
          total.requiredQuantity = total.requiredQuantity + row.requiredQuantity
          total.craftCount = total.craftCount + row.requirementCraftCount
          if row.resultObservationCount then
            total.resultObservationCount = (total.resultObservationCount or 0) + row.resultObservationCount
          end
          if not finite(total.requiredQuantity) or not integer(total.craftCount, 0) then
            overflow = true
          end
          totals[key] = total
        end
  end)
  if overflow then return nil, "quantity-overflow" end
  local keys = {}
  for key in pairs(totals) do if not after or key > after then keys[#keys + 1] = key end end
  table.sort(keys)
  local result = { requirements = {} }
  for index = 1, math.min(limit, #keys) do
    local key = keys[index]
    local candidateItems = {}
    for text in key:gmatch("[^,]+") do candidateItems[#candidateItems + 1] = item(ledger, tonumber(text)) end
    local total = totals[key]
    result.requirements[#result.requirements + 1] = { candidateItems = candidateItems,
      requiredQuantity = total.requiredQuantity, craftCount = total.craftCount,
      resultObservationCount = total.resultObservationCount }
  end
  if #keys > limit then result.nextCursor = prefix .. keys[limit] end
  return result
end

function API.GetReagentSummaries(options)
  if options == nil then options = {} end
  if not keysAllowed(options, { profession = true, search = true, sort = true, limit = true,
      cursor = true, items = true, excludeItems = true, character = true, time = true, craftType = true,
      isRecraft = true, configuration = true, contextSource = true, configurationObservation = true }) then return nil, "invalid-options" end
  local limit, sort = options.limit or 50, options.sort or "name"
  if not integer(limit, 1) or limit > 200 or
      (options.profession ~= nil and not integer(options.profession, 0)) or
      (options.search ~= nil and type(options.search) ~= "string") or
      (sort ~= "name" and sort ~= "allocated" and sort ~= "returned" and sort ~= "recipes") then
    return nil, "invalid-options"
  end
  local selections, signature = {}, { tostring(options.profession or ""), sort }
  if options.character ~= nil and (type(options.character) ~= "string" or options.character == "") then
    return nil, "invalid-options"
  end
  local filter, filterSignature = normalizeFilter({ time = options.time,
    characters = options.character and { options.character } or nil, craftType = options.craftType,
    isRecraft = options.isRecraft, configuration = options.configuration, contextSource = options.contextSource,
    configurationObservation = options.configurationObservation })
  if not filter then return nil, "invalid-options" end
  for _, bound in pairs(filter.time or {}) do
    if bound % 86400 ~= 0 then return nil, "invalid-options" end
  end
  signature[#signature + 1] = filterSignature
  for _, field in ipairs({ "items", "excludeItems" }) do
    local values, encoded, selected = options[field], {}, {}
    if values ~= nil then
      if type(values) ~= "table" or getmetatable(values) ~= nil then return nil, "invalid-options" end
      local count = 0
      for key, value in pairs(values) do
        if not integer(key, 1) or not integer(value, 1) then return nil, "invalid-options" end
        count = count + 1
        if not selected[value] then selected[value] = true; encoded[#encoded + 1] = value end
      end
      for index = 1, count do if values[index] == nil then return nil, "invalid-options" end end
      selections[field] = selected
    end
    table.sort(encoded)
    for index, value in ipairs(encoded) do encoded[index] = string.format("%.17g", value) end
    signature[#signature + 1] = values and ("[" .. table.concat(encoded, ",") .. "]") or "-"
  end
  local search = (options.search or ""):lower()
  local prefix = "reagents:" .. table.concat(signature, ":") .. ":" .. #search .. ":" .. search .. "\n"
  local offset = 0
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" or options.cursor:sub(1, #prefix) ~= prefix then return nil, "invalid-cursor" end
    local text = options.cursor:sub(#prefix + 1)
    if not text:match("^[1-9]%d*$") then return nil, "invalid-cursor" end
    offset = tonumber(text)
    if not integer(offset, 1) then return nil, "invalid-cursor" end
  end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local characterId = options.character and ledger.dimensionIndex.character[options.character]
  if options.character and characterId == nil then characterId = false end
  local selected, coverage, skipped = {}, {}, {}
  local function reagent(itemId, recipeKey, professionId)
    if skipped[itemId] then return end
    local row = selected[itemId]
    if not row then
      local identity = item(ledger, itemId)
      local name = identity and identity.name or ("Item #" .. itemId)
      if selections.items and not selections.items[itemId] or
          selections.excludeItems and selections.excludeItems[itemId] or
          not name:lower():find(search, 1, true) then
        skipped[itemId] = true
        return
      end
      row = { item = identity, name = name:lower(), recipeIds = {}, professionIds = {}, recipeCount = 0,
        allocationCount = 0, matchedCraftCount = 0 }
      selected[itemId] = row
    end
    if recipeKey ~= 0 and not row.recipeIds[recipeKey] then row.recipeCount = row.recipeCount + 1 end
    row.recipeIds[recipeKey] = true
    if professionId then row.professionIds[professionId] = true end
    return row
  end
  -- Visit only indexed durable day x character x recipe x item grains; retained craft details
  -- are never scanned, so pruning cannot change these totals or their coverage.
  local days, time = ledger.seriesDays, filter.time or {}
  local first, last = 1, #days + 1
  while time.from and first < last do
    local middle = math.floor((first + last) / 2)
    if days[middle] < time.from then first = middle + 1 else last = middle end
  end
  for position = first, #days do
    local day = days[position]
    if time.to and day >= time.to then break end
    local reagentDay = ledger.reagentIndex[day]
    for seriesCharacter, recipes in pairs(ledger.seriesByKey[day]) do
      if characterId == nil or seriesCharacter == characterId then
        local reagentRecipes = reagentDay and reagentDay[seriesCharacter]
        for partitionKey, series in pairs(recipes) do
          local recipeKey = series.recipeId or 0
          local recipeRow = recipeKey ~= 0 and dimension(ledger, "recipe", recipeKey) or nil
          local professionId = recipeRow and recipeRow.professionId
            if (not options.profession or options.profession == professionId) and
              observationMatches(seriesRelated(ledger, series), filter) then
            local counts = coverage[recipeKey] or { crafts = 0, inputs = 0, quotes = 0, returns = 0 }
            counts.crafts = counts.crafts + series.craftCount
            counts.inputs = counts.inputs + series.inputCompleteCount
            counts.quotes = counts.quotes + series.quoteObservedCount
            counts.returns = counts.returns + series.resourcefulnessAuthoritativeProcCountObservedCount
            coverage[recipeKey] = counts
            for itemId, measures in pairs(reagentRecipes and reagentRecipes[partitionKey] or {}) do
              local row = reagent(itemId, recipeKey, professionId)
              if row then
                for _, measure in ipairs({ "allocatedQuantity", "returnedQuantity", "matchedAllocatedQuantity",
                    "matchedReturnedQuantity", "matchedReturnCount" }) do
                  if measures[measure] ~= nil then row[measure] = (row[measure] or 0) + measures[measure] end
                end
                row.allocationCount = row.allocationCount + (measures.allocationCount or 0)
                row.matchedCraftCount = row.matchedCraftCount + (measures.matchedCraftCount or 0)
              end
            end
          end
        end
      end
    end
  end
  local order = {}
  for _, row in pairs(selected) do
    local crafts, inputs, quotes, returns = 0, 0, 0, 0
    for recipeKey in pairs(row.recipeIds) do
      local counts = coverage[recipeKey]
      crafts, inputs = crafts + counts.crafts, inputs + counts.inputs
      quotes, returns = quotes + counts.quotes, returns + counts.returns
    end
    row.craftCount, row.quoteObservedCount = crafts, quotes
    -- Only a full recipe input snapshot proves this item's quantity; quotes omit fixed reagents.
    row.allocationObservedCount, row.allocationUnknownCount = inputs, crafts - inputs
    row.returnObservedCount, row.returnUnknownCount = returns, crafts - returns
    row.allocationComplete = crafts > 0 and inputs == crafts
    row.returnComplete = crafts > 0 and returns == crafts
    if row.returnedQuantity == nil and row.returnComplete then row.returnedQuantity = 0 end
    for _, measure in ipairs({ "allocatedQuantity", "returnedQuantity", "matchedAllocatedQuantity",
        "matchedReturnedQuantity" }) do
      if row[measure] and not finite(row[measure]) then return nil, "quantity-overflow" end
    end
    order[#order + 1] = row
  end
  local metric = ({ allocated = "allocatedQuantity", returned = "returnedQuantity", recipes = "recipeCount" })[sort]
  table.sort(order, function(left, right)
    if metric and left[metric] ~= right[metric] then
      if left[metric] == nil then return false end
      if right[metric] == nil then return true end
      return left[metric] > right[metric]
    end
    if left.name ~= right.name then return left.name < right.name end
    return left.item.id < right.item.id
  end)
  if offset > #order then return nil, "invalid-cursor" end
  local summed = { "allocatedQuantity", "returnedQuantity", "matchedAllocatedQuantity", "matchedReturnedQuantity" }
  local result = { reagents = {}, totalCount = #order,
    totals = { allocationComplete = true, returnComplete = true } }
  for _, row in ipairs(order) do
    for _, measure in ipairs(summed) do
      if row[measure] ~= nil then result.totals[measure] = (result.totals[measure] or 0) + row[measure] end
    end
    result.totals.allocationComplete = result.totals.allocationComplete and row.allocationComplete
    result.totals.returnComplete = result.totals.returnComplete and row.returnComplete
  end
  for _, measure in ipairs(summed) do
    if result.totals[measure] and not finite(result.totals[measure]) then return nil, "quantity-overflow" end
  end
  for index = offset + 1, math.min(offset + limit, #order) do
    local row = order[index]
    local projected = fields(row, { "recipeCount", "craftCount", "allocatedQuantity", "allocationCount",
      "returnedQuantity", "matchedCraftCount", "matchedAllocatedQuantity", "matchedReturnedQuantity",
      "matchedReturnCount", "quoteObservedCount", "allocationObservedCount", "allocationUnknownCount", "returnObservedCount",
      "returnUnknownCount", "allocationComplete", "returnComplete" })
    projected.item, projected.professions = row.item, {}
    for id in pairs(row.professionIds) do
      projected.professions[#projected.professions + 1] = profession(ledger, dimension(ledger, "profession", id))
    end
    table.sort(projected.professions, function(left, right) return left.skillLineId < right.skillLineId end)
    result.reagents[#result.reagents + 1] = projected
  end
  if offset + limit < #order then result.nextCursor = prefix .. (offset + limit) end
  return result
end

function API.GetRecipeSummaries(options)
  if options == nil then options = {} end
  if not keysAllowed(options, { limit = true, cursor = true, character = true,
      profession = true, sort = true, search = true, time = true, craftType = true, isRecraft = true,
      configuration = true, contextSource = true, configurationObservation = true }) then return nil, "invalid-options" end
  local limit = options.limit or 50
  if not integer(limit, 1) or limit > 200 then return nil, "invalid-options" end
  if options.character ~= nil and (type(options.character) ~= "string" or options.character == "") then
    return nil, "invalid-options"
  end
  if options.profession ~= nil and not integer(options.profession, 0) then return nil, "invalid-options" end
  local sort = options.sort or "name"
  if sort ~= "name" and sort ~= "count" and sort ~= "profession" then return nil, "invalid-options" end
  if options.search ~= nil and type(options.search) ~= "string" then return nil, "invalid-options" end
  local normalized, timeSignature = normalizeFilter({ time = options.time, craftType = options.craftType,
    isRecraft = options.isRecraft, configuration = options.configuration, contextSource = options.contextSource,
    configurationObservation = options.configurationObservation })
  local observedFilter = options.craftType ~= nil or options.isRecraft ~= nil or options.configuration ~= nil or
    options.contextSource ~= nil or options.configurationObservation ~= nil
  if not normalized then return nil, "invalid-options" end
  for _, bound in pairs(normalized.time or {}) do if bound % 86400 ~= 0 then return nil, "invalid-options" end end
  local search = (options.search or ""):lower()
  local characterKey = options.character or ""
  local prefix = (search ~= "" or options.time ~= nil or observedFilter) and ("recipe-search:" .. #search .. ":" .. search .. ":" ..
    #characterKey .. ":" .. characterKey .. ":" .. tostring(options.profession or "") .. ":" .. sort .. ":" .. timeSignature .. "\n") or ""
  local offset = 0
  if options.cursor ~= nil then
    if type(options.cursor) ~= "string" or options.cursor:sub(1, #prefix) ~= prefix then
      return nil, "invalid-cursor"
    end
    local cursor = options.cursor:sub(#prefix + 1)
    if not cursor:match("^[1-9]%d*$") then return nil, "invalid-cursor" end
    offset = tonumber(cursor)
    if not integer(offset, 1) then return nil, "invalid-cursor" end
  end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local counts = ledger.recipeCounts
  if options.character or options.time or observedFilter then
    counts = {}
    local characterId = ledger.dimensionIndex.character[options.character]
    for _, row in ipairs(ledger.database.craftSeries) do
      if (not options.character or row.characterDimensionId == characterId) and row.recipeId and
          (not normalized.time or (not normalized.time.from or row.bucketStart >= normalized.time.from) and
            (not normalized.time.to or row.bucketStart < normalized.time.to)) and
          observationMatches(seriesRelated(ledger, row), normalized) then
        counts[row.recipeId] = (counts[row.recipeId] or 0) + row.craftCount
      end
    end
  end
  if not ledger.recipeOrder or options.character or options.profession or options.time or observedFilter or sort ~= "name" or search ~= "" then
    local order = {}
    for id in pairs(counts) do
      local row = dimension(ledger, "recipe", id)
        if row and (not options.profession or row.professionId == options.profession) and
          (row.name or "Recipe #" .. row.id):lower():find(search, 1, true) then
        order[#order + 1] = id
      end
    end
    table.sort(order, function(left, right)
      if sort == "count" and counts[left] ~= counts[right] then return counts[left] > counts[right] end
      local a, b = dimension(ledger, "recipe", left), dimension(ledger, "recipe", right)
      if sort == "profession" then
        local leftProfession = dimension(ledger, "profession", a.professionId)
        local rightProfession = dimension(ledger, "profession", b.professionId)
        local leftLabel = (leftProfession and leftProfession.name or "Unknown"):lower()
        local rightLabel = (rightProfession and rightProfession.name or "Unknown"):lower()
        if leftLabel ~= rightLabel then return leftLabel < rightLabel end
      end
      local leftName = (a.name or "Recipe #" .. a.id):lower()
      local rightName = (b.name or "Recipe #" .. b.id):lower()
      if leftName ~= rightName then return leftName < rightName end
      return a.id < b.id
    end)
    if not options.character and not options.profession and not options.time and not observedFilter and sort == "name" and search == "" then ledger.recipeOrder = order end
    if options.character or options.profession or options.time or observedFilter or sort ~= "name" or search ~= "" then
      local result = { recipes = {} }
      if offset > #order then return nil, "invalid-cursor" end
      for index = offset + 1, math.min(offset + limit, #order) do
        local id = order[index]
        local projected = recipe(ledger, dimension(ledger, "recipe", id))
        if not projected.name then projected.name = "Recipe #" .. projected.id end
        result.recipes[#result.recipes + 1] = {
          recipe = projected, profession = projected.profession, craftCount = counts[id],
        }
      end
      if offset + limit < #order then result.nextCursor = prefix .. tostring(offset + limit) end
      return result
    end
  end
  local order = ledger.recipeOrder
  if offset > #order then return nil, "invalid-cursor" end
  local result = { recipes = {} }
  for index = offset + 1, math.min(offset + limit, #order) do
    local id = order[index]
    local projected = recipe(ledger, dimension(ledger, "recipe", id))
    if not projected.name then projected.name = "Recipe #" .. projected.id end
    result.recipes[#result.recipes + 1] = {
      recipe = projected, profession = projected.profession, craftCount = ledger.recipeCounts[id],
    }
  end
  if offset + limit < #order then result.nextCursor = tostring(offset + limit) end
  return result
end

function API.GetCharacters()
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local result = {}
  for id in pairs(ledger.seriesCharacterIds) do
    local details = character(ledger, dimension(ledger, "character", id))
    if details and details.key then
      result[#result + 1] = details
    end
  end
  table.sort(result, function(left, right) return left.key < right.key end)
  return result
end

function API.GetProfessions(characterKey)
  if characterKey ~= nil and (type(characterKey) ~= "string" or characterKey == "") then
    return nil, "invalid-filter"
  end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local result = {}
  local characterId = characterKey and ledger.dimensionIndex.character[characterKey]
  local recipes = characterKey and (characterId and ledger.seriesRecipeIdsByCharacter[characterId] or {}) or
    ledger.seriesRecipeIds
  local seen = {}
  for id in pairs(recipes or {}) do
    local row = dimension(ledger, "recipe", id)
    local details = row and profession(ledger, dimension(ledger, "profession", row.professionId))
    if details and details.skillLineId ~= nil and not seen[details.skillLineId] then
      seen[details.skillLineId] = true
      result[#result + 1] = details
    end
  end
  table.sort(result, function(left, right) return left.skillLineId < right.skillLineId end)
  return result
end

local function requestedFacets(value)
  if value == nil then return facets end
  if type(value) ~= "table" or getmetatable(value) ~= nil then return nil end
  local count, seen = 0, {}
  for key, name in pairs(value) do
    if not integer(key, 1) or type(name) ~= "string" or not projectors[name] then return nil end
    count = count + 1
    seen[name] = true
  end
  for index = 1, count do if value[index] == nil then return nil end end
  local requested = {}
  for _, name in ipairs(facets) do
    if seen[name] then requested[#requested + 1] = name end
  end
  return requested
end

function API.GetFacets(filter, options)
  local normalized, reason = normalizeFilter(filter)
  if not normalized then return nil, reason end
  if options == nil then options = {} end
  if not keysAllowed(options, { mode = true, facets = true }) then return nil, "invalid-options" end
  local requested = requestedFacets(options.facets)
  if not requested then return nil, "invalid-options" end
  local mode = options.mode
  if mode == nil then mode = "self-excluding" end
  if mode ~= "self-excluding" and mode ~= "strict" then return nil, "invalid-options" end
  local ledger = addon.ledger
  if not ledger then return nil, "not-ready" end
  local result, seen = {}, {}
  for _, facet in ipairs(requested) do result[facet] = {}; seen[facet] = {} end
  for _, facet in ipairs(requested) do
    local excluded = mode == "self-excluding" and facet or nil
    for _, id in ipairs(candidateIds(ledger, normalized, excluded)) do
      local craft = ledger.craftById[id]
      local rows = related(ledger, craft)
      local value = identity(facet, rows[facet])
      if value ~= nil and matches(craft, rows, normalized, excluded) then
        local entry = seen[facet][value]
        if not entry then
          entry = { value = value, count = 0, details = projectors[facet](ledger, rows[facet]) }
          seen[facet][value] = entry
          table.insert(result[facet], entry)
        end
        entry.count = entry.count + 1
      end
    end
  end
  for _, facet in ipairs(requested) do
    table.sort(result[facet], function(left, right) return left.value < right.value end)
  end
  return result
end

function API.GetCapabilities()
  if not addon.adapter then return nil, "not-ready" end
  local capabilities = addon.adapter.capabilities
  local result = { flavor = capabilities.flavor }
  for _, name in ipairs({ "events", "hooks", "measurements" }) do
    result[name] = {}
    for key, value in pairs(capabilities[name] or {}) do
      if type(key) == "string" and type(value) == "boolean" then result[name][key] = value end
    end
  end
  for _, name in ipairs({ "operationInfo", "fixedReagents", "secretValueDetection" }) do
    if type(capabilities[name]) == "boolean" then result[name] = capabilities[name] end
  end
  result.craftResults = capabilities.events.TRADE_SKILL_ITEM_CRAFTED_RESULT == true
  result.personalRequests = result.craftResults and capabilities.hooks.CraftRecipe == true
  result.reagentAllocations = result.personalRequests and
    (capabilities.operationInfo == true or capabilities.fixedReagents == true)
  if capabilities.flavor == "forever" then
    result.captureReady = capabilities.captureReady == true
    result.personalRequests = result.personalRequests and result.captureReady
    result.reagentAllocations = result.reagentAllocations and result.captureReady
    result.support = capabilities.support
    result.resultCorrelation = capabilities.resultCorrelation
    result.craftingStats, result.qualities, result.orders, result.salvage, result.recrafts = false, false, false, false, false
  end
  return result
end

local function copyDiagnosticFields(source, fields)
  if type(source) ~= "table" then return nil end
  local copy = {}
  for _, field in ipairs(fields) do
    local value = source[field]
    local kind = type(value)
    if kind == "string" or kind == "boolean" or
        (kind == "number" and value == value and value ~= math.huge and value ~= -math.huge) then
      copy[field] = value
    end
  end
  return copy
end

function API.GetDiagnostics()
  local ledger, adapter = addon.ledger, addon.adapter
  if not ledger or not adapter then return nil, "not-ready" end
  local capabilities = API.GetCapabilities()
  local recovery = addon.lastRecoverySummary
  local analysis = addon.lastRecipeRepairAnalysis
  return {
    capabilities = capabilities,
    captureHealth = {
      captureError = addon.ledgerCaptureError == true or adapter.capabilities.captureError == true,
      diagnosticObserverError = addon.diagnosticObserverError == true,
      unsupportedReason = adapter.capabilities.lastUnsupportedReason,
    },
    correlation = {
      operationOwnershipUncertain = ledger.operationOwnershipUncertain == true,
      requestAmbiguous = ledger.requestAmbiguous == true,
      ambiguousRecipe = ledger.ambiguousRecipe == true,
      authoritativeCaptureSuspended = ledger.operationOwnershipUncertain == true or
        ledger.requestAmbiguous == true or ledger.ambiguousRecipe == true,
      pendingRecipeId = ledger.pendingRecipeId,
      pendingRequestId = ledger.pendingRequest and ledger.pendingRequest.id,
      pendingOrderRequestId = ledger.pendingOrderRequest and ledger.pendingOrderRequest.id,
      pendingSalvageRecipeId = ledger.pendingSalvage and ledger.pendingSalvage.recipeId,
    },
    recipeOutputs = {
      relationshipCount = ledger.recipeOutputCount or 0,
      unattributedCraftCount = ledger.unknownRecipeCount or 0,
      lastAnalysis = copyDiagnosticFields(analysis, {
        "unattributedCount", "repairableCount", "ambiguousCount",
        "insufficientEvidenceCount", "missingOutputCount",
      }),
      recovery = copyDiagnosticFields(recovery, {
        "unknownCount", "candidateCount", "verifiedCount", "unavailableCount",
        "unconfirmedCount", "learnedCount",
      }),
      recoveryDiagnostic = addon.lastRecoveryDiagnostic,
      knowledgeDiagnostic = addon.lastRecipeOutputDiagnostic,
      maintenanceDiagnostic = addon.lastMaintenanceDiagnostic,
    },
    lifecycle = copyDiagnosticFields(addon.activation, {
      "source", "degraded", "operation", "recipeId", "count", "loadMilliseconds", "at",
    }),
  }
end

function API.RegisterCallback(event, callback)
  if event ~= "CRAFT_COMMITTED" then return nil, "invalid-event" end
  if type(callback) ~= "function" then return nil, "invalid-callback" end
  local subscription = { callback = callback }
  subscribers[#subscribers + 1] = subscription
  return function()
    subscription.callback = nil
    for index, entry in ipairs(subscribers) do
      if entry == subscription then table.remove(subscribers, index); break end
    end
  end
end

function addon.PublishCraftCommitted(ledger, craft)
  if #subscribers == 0 then return end
  local delivery = {}
  for index, subscription in ipairs(subscribers) do delivery[index] = subscription.callback end
  for _, callback in ipairs(delivery) do
    -- Each consumer gets its own projection, including nested related objects.
    pcall(function() callback(projectCraft(ledger, craft)) end)
  end
end
