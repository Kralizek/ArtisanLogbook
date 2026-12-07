local addonName, probe = ...
ArtisanLogbookLazyProbe = probe
local payloadName = "ArtisanLogbook_LazyProbePayload"
local frame = CreateFrame("Frame")
local clock = GetTimePreciseSec or GetTime
local chunkTime = clock()
local database, activating, overflowNotified
local limit = 4000

probe.events = {
  "ADDON_LOADED", "PLAYER_LOGIN", "PLAYER_ENTERING_WORLD", "PLAYER_LOGOUT",
  "ADDONS_UNLOADING", "PLAYER_REGEN_DISABLED", "PLAYER_REGEN_ENABLED",
  "ADDON_RESTRICTION_STATE_CHANGED", "ADDON_ACTION_BLOCKED", "ADDON_ACTION_FORBIDDEN",
  "PLAYER_INTERACTION_MANAGER_FRAME_SHOW", "PLAYER_INTERACTION_MANAGER_FRAME_HIDE",
  "TRADE_SKILL_SHOW", "TRADE_SKILL_LIST_UPDATE", "TRADE_SKILL_CLOSE",
  "TRADE_SKILL_DATA_SOURCE_CHANGED", "CRAFT_SHOW", "CRAFT_UPDATE", "CRAFT_CLOSE",
  "TRADE_SKILL_CRAFT_BEGIN", "TRADE_SKILL_ITEM_CRAFTED_RESULT",
  "TRADE_SKILL_CURRENCY_REWARD_RESULT", "UPDATE_TRADESKILL_CAST_STOPPED",
  "CRAFTING_DETAILS_UPDATE", "UNIT_SPELLCAST_SENT", "UNIT_SPELLCAST_START",
  "UNIT_SPELLCAST_SUCCEEDED", "UNIT_SPELLCAST_STOP", "UNIT_SPELLCAST_FAILED",
  "UNIT_SPELLCAST_FAILED_QUIET", "UNIT_SPELLCAST_INTERRUPTED", "UI_ERROR_MESSAGE",
}
probe.functions = { "CraftRecipe", "CraftEnchant", "CraftSalvage", "RecraftRecipe", "RecraftRecipeForOrder" }

function probe.Notify(message)
  DEFAULT_CHAT_FRAME:AddMessage("Artisan Logbook Lazy Probe: " .. message)
end

local function copy(value, depth, seen)
  if type(issecretvalue) == "function" and issecretvalue(value) then return "<secret>" end
  local kind = type(value)
  if kind == "nil" or kind == "boolean" or kind == "number" then return value end
  if kind == "string" then
    return #value <= 512 and value or value:sub(1, 512) .. "<truncated>"
  end
  if kind ~= "table" then return "<" .. kind .. ">" end
  if type(canaccesstable) == "function" and not canaccesstable(value) then return "<inaccessible>" end
  if depth == 0 then return "<depth-limit>" end
  if seen[value] then return "<cycle>" end
  seen[value] = true
  local result, count = {}, 0
  for key, item in pairs(value) do
    if count == 128 then result._probeTruncated = true; break end
    local copiedKey = copy(key, 0, seen)
    if type(copiedKey) == "string" or type(copiedKey) == "number" then
      result[copiedKey] = copy(item, depth - 1, seen)
      count = count + 1
    end
  end
  seen[value] = nil
  return result
end

function probe.Pack(...)
  return copy({ n = select("#", ...), ... }, 8, {})
end

local function addonAPI(name)
  return C_AddOns and C_AddOns[name] or _G[name]
end

function probe.Loaded()
  local method = addonAPI("IsAddOnLoaded")
  return type(method) == "function" and method(payloadName) == true
end

-- High-frequency events keep their first delivery in sequence; repeats are summarized in one
-- COALESCED record written before the next distinct observation, preserving relative order.
probe.coalesced = { CRAFTING_DETAILS_UPDATE = true }
local bursts = {}

local function append(event, ...)
  if #database.records >= limit then
    database.dropped = database.dropped + 1
    if not overflowNotified then
      overflowNotified = true
      probe.Notify("Log full; observations are being dropped. Export, then /al_probe clear.")
    end
    return
  end
  database.sequence = database.sequence + 1
  database.records[#database.records + 1] = {
    sequence = database.sequence, run = database.run, elapsed = clock(),
    event = event, loaded = probe.Loaded(),
    combat = type(InCombatLockdown) == "function" and InCombatLockdown() == true,
    arguments = probe.Pack(...),
  }
end

local function flush()
  for _, kind in ipairs({ "EARLY_EVENT", "LATE_EVENT" }) do
    local burst = bursts[kind]
    bursts[kind] = nil
    if burst and burst.suppressed > 0 then
      append("COALESCED", { kind = kind, event = burst.event, firstSequence = burst.firstSequence,
        suppressed = burst.suppressed, firstElapsed = burst.firstElapsed, lastElapsed = burst.lastElapsed,
        lastLoaded = burst.lastLoaded })
    end
  end
end

function probe.Record(event, ...)
  if not database then return end
  local native = (event == "EARLY_EVENT" or event == "LATE_EVENT") and select(1, ...)
  if native and probe.coalesced[native] then
    local burst = bursts[event]
    if burst and burst.event == native then
      burst.suppressed, burst.lastElapsed, burst.lastLoaded = burst.suppressed + 1, clock(), probe.Loaded()
      return
    end
    append(event, ...)
    bursts[event] = { event = native, firstSequence = database.sequence, suppressed = 0,
      firstElapsed = clock() }
    return
  end
  flush()
  append(event, ...)
end

function probe.Query(label, method, ...)
  if type(method) ~= "function" then return { unavailable = label } end
  local results = probe.Pack(pcall(method, ...))
  if results[1] ~= true then
    probe.Record("QUERY_ERROR", label, results)
    probe.Notify("Query failed: " .. label .. "; inspect QUERY_ERROR.")
  end
  return results
end

function probe.Snapshot(operation, ...)
  local args = probe.Pack(...)
  local tradeSkill = C_TradeSkillUI or {}
  local result = { operation = operation, arguments = args }
  if operation == "CraftRecipe" or operation == "CraftSalvage" then
    local recipeId = args[1]
    if type(recipeId) == "number" and recipeId > 0 then
      result.recipe = probe.Query("GetRecipeInfo", tradeSkill.GetRecipeInfo, recipeId)
      result.schematic = probe.Query("GetRecipeSchematic", tradeSkill.GetRecipeSchematic,
        recipeId, false, operation == "CraftRecipe" and args[4] or nil)
      result.profession = probe.Query("GetProfessionInfoByRecipeID",
        tradeSkill.GetProfessionInfoByRecipeID, recipeId)
      local selections = operation == "CraftRecipe" and args[3] or args[4]
      if selections ~= nil and type(selections) ~= "table" then
        result.quote = { unavailable = "Unreadable reagent selections; no native query attempted" }
      elseif operation == "CraftRecipe" and selections == nil then
        -- Mirrors the production adapter, which skips quotes without selections.
        result.quote = { unavailable = "No reagent selections; no native query attempted" }
      elseif operation == "CraftRecipe" then
        result.quote = args[5] ~= nil and
          probe.Query("GetCraftingOperationInfoForOrder", tradeSkill.GetCraftingOperationInfoForOrder,
            recipeId, args[3], args[5], args[6]) or
          probe.Query("GetCraftingOperationInfo", tradeSkill.GetCraftingOperationInfo,
            recipeId, args[3], nil, args[6])
      else
        local location = select(3, ...)
        result.salvageItem = probe.Query("GetItemID", C_Item and C_Item.GetItemID, location)
        result.salvageGUID = probe.Query("GetItemGUID", C_Item and C_Item.GetItemGUID, location)
      end
    end
  end
  return result
end

function probe.Mode()
  return database and database.mode or "off"
end

function probe.RegisterEvents(target, callback)
  for _, event in ipairs(probe.events) do
    local ok, reason = pcall(function()
      if event:sub(1, 5) == "UNIT_" then
        target:RegisterUnitEvent(event, "player")
      else
        target:RegisterEvent(event)
      end
      assert(target:IsEventRegistered(event), "registration did not take effect")
    end)
    probe.Record("EVENT_REGISTRATION", event, ok, not ok and tostring(reason) or nil)
  end
  target:SetScript("OnEvent", callback)
end

function probe.HookSubmissions(callback)
  for _, name in ipairs(probe.functions) do
    local operation = name
    local ok, reason = pcall(function()
      assert(type(hooksecurefunc) == "function", "hooksecurefunc unavailable")
      assert(C_TradeSkillUI and type(C_TradeSkillUI[operation]) == "function", operation .. " unavailable")
      hooksecurefunc(C_TradeSkillUI, operation, function(...) callback(operation, ...) end)
    end)
    probe.Record("HOOK_REGISTRATION", operation, ok, not ok and tostring(reason) or nil)
  end
end

function probe.Sample(label)
  local update, memory = addonAPI("UpdateAddOnMemoryUsage"), addonAPI("GetAddOnMemoryUsage")
  local result = { label = label, luaKiB = collectgarbage("count") }
  result.update = probe.Query("UpdateAddOnMemoryUsage", update)
  result.addons = {}
  for _, name in ipairs({ addonName, payloadName, "ArtisanLogbook_Loader",
      "ArtisanLogbook_Core", "ArtisanLogbook", "ArtisanLogbook_Tracer" }) do
    result.addons[name] = probe.Query("GetAddOnMemoryUsage:" .. name, memory, name)
  end
  probe.Record("MEMORY_SAMPLE", result)
end

function probe.Activate(reason)
  if activating then probe.Record("ACTIVATION_REENTRANT", reason); return false end
  if probe.Loaded() then
    local ready = probe.payloadReady == true
    probe.Record("ACTIVATION_REPEATED", reason, ready)
    if not ready then probe.Notify("Payload loaded but initialization incomplete; inspect log and /reload.") end
    return ready
  end
  activating = true
  probe.Record("ACTIVATION_START", reason)
  local started, before = clock(), collectgarbage("count")
  local method = addonAPI("LoadAddOn")
  local ok, loaded, failure
  if type(method) == "function" then
    ok, loaded, failure = pcall(method, payloadName)
  else
    ok, failure = false, "LoadAddOn unavailable"
  end
  activating = false
  local ready = ok and loaded == true and probe.Loaded() and probe.payloadReady == true
  probe.Record("ACTIVATION_RETURN", {
    reason = reason, callOK = ok, returnedLoaded = loaded, failure = failure,
    ready = ready, milliseconds = (clock() - started) * 1000,
    luaKiBDelta = collectgarbage("count") - before,
  })
  if not ready then
    probe.Notify("Activation failed: " .. tostring(failure or loaded or "payload not ready") ..
      ". Enable both probe addons, check dependencies/Lua errors, then /reload. See ACTIVATION_RETURN.")
  end
  return ready
end

local function onEvent(_, event, ...)
  probe.Record("EARLY_EVENT", event, ...)
  if event == "PLAYER_LOGIN" then
    probe.Record("LOGIN_INTERVAL", (clock() - chunkTime) * 1000)
  end
  local interaction = event == "PLAYER_INTERACTION_MANAGER_FRAME_SHOW" and select(1, ...)
  if type(issecretvalue) == "function" and issecretvalue(interaction) then interaction = nil end
  local types = Enum and Enum.PlayerInteractionType or {}
  if database.mode == "interface" and
      (event == "TRADE_SKILL_SHOW" or event == "CRAFT_SHOW" or
        (types.ProfessionsCraftingOrder ~= nil and interaction == types.ProfessionsCraftingOrder)) then
    probe.Activate("event:" .. event)
  end
end

frame:RegisterEvent("ADDON_LOADED")
frame:SetScript("OnEvent", function(_, _, loadedName)
  if loadedName ~= addonName then return end
  local existing = ArtisanLogbookLazyProbeDB
  if existing ~= nil and (type(existing) ~= "table" or existing.version ~= 1) then
    probe.Notify("Unsupported probe database; back it up and remove only probe SavedVariables while WoW is closed.")
    frame:UnregisterEvent("ADDON_LOADED")
    return
  end
  database = existing or { version = 1, mode = "off", run = 0, sequence = 0, dropped = 0, records = {} }
  ArtisanLogbookLazyProbeDB = database
  database.run = database.run + 1
  probe.Record("BOOTSTRAP", { build = probe.Pack(GetBuildInfo()), project = WOW_PROJECT_ID,
    mode = database.mode, chunkTime = chunkTime, wall = GetServerTime() })
  probe.RegisterEvents(frame, onEvent)
  probe.HookSubmissions(function(operation, ...)
    probe.Record("EARLY_SUBMISSION", operation, ...)
    if database.mode ~= "off" then
      probe.Record("EARLY_SNAPSHOT", probe.Snapshot(operation, ...))
    end
    if database.mode == "submission" then probe.Activate("hook:" .. operation) end
    probe.Record("EARLY_HOOK_RETURN", operation)
  end)
  probe.Notify("Mode " .. database.mode .. "; /al_probe help. Payload loaded: " .. tostring(probe.Loaded()))
end)

SLASH_ARTISANLOGBOOKLAZYPROBE1 = "/al_probe"
SlashCmdList.ARTISANLOGBOOKLAZYPROBE = function(message)
  local command, argument = (message or ""):match("^%s*(%S*)%s*(.-)%s*$")
  command = command:lower()
  if not database then probe.Notify("Probe database unavailable; inspect Lua errors."); return end
  if command == "mode" and (argument == "off" or argument == "interface" or argument == "submission") then
    database.mode = argument
    probe.Record("MODE", argument)
    probe.Notify("Mode " .. argument .. ". /reload before a fresh activation test; addons cannot unload.")
  elseif command == "load" then
    probe.Activate("slash")
  elseif command == "mark" then
    probe.Record("MARK", argument)
  elseif command == "sample" then
    probe.Sample(argument)
  elseif command == "seed" then
    if probe.Activate("seed") then
      ArtisanLogbookLazyProbePayloadDB.sentinel = argument ~= "" and argument or "preserve-106"
      probe.Record("SENTINEL", ArtisanLogbookLazyProbePayloadDB.sentinel)
      probe.Notify("Sentinel set. Logout to save; use mode off and a new session for preservation tests.")
    end
  elseif command == "clear" then
    bursts = {}
    database.records, database.dropped = {}, 0
    overflowNotified = nil
    probe.Record("CLEARED")
    probe.Notify("Log cleared; sequence/run retained. This does not unload the payload or erase its sentinel.")
  elseif command == "" or command == "status" then
    probe.Record("STATUS", { mode = database.mode, loaded = probe.Loaded(), ready = probe.payloadReady == true,
      payloadGlobalPresent = ArtisanLogbookLazyProbePayloadDB ~= nil, dropped = database.dropped })
    probe.Notify(string.format("mode=%s loaded=%s ready=%s records=%d dropped=%d",
      database.mode, tostring(probe.Loaded()), tostring(probe.payloadReady == true),
      #database.records, database.dropped))
  elseif command == "tail" then
    for index = math.max(1, #database.records - 19), #database.records do
      local row = database.records[index]
      probe.Notify(string.format("%d run=%d %.6f %s loaded=%s",
        row.sequence, row.run, row.elapsed, row.event, tostring(row.loaded)))
    end
  else
    probe.Notify("Commands: mode off|interface|submission, load, seed <sentinel>, mark <label>, " ..
      "sample <label>, status, tail, clear. Full export: probe SavedVariables after logout.")
  end
end
