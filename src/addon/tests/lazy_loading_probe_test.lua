local root = assert(arg[1], "probe source root required")
local observerName, payloadName = "ArtisanLogbook_LazyProbe", "ArtisanLogbook_LazyProbePayload"

local function fixture(options)
  options = options or {}
  local frames, hooks, notices, loaded = {}, {}, {}, {}
  local env = setmetatable({}, { __index = _G })
  env._G, env.SlashCmdList = env, {}
  env.ArtisanLogbookLazyProbeDB = options.database
  env.ArtisanLogbookLazyProbePayloadDB = options.payload
  env.DEFAULT_CHAT_FRAME = { AddMessage = function(_, message) notices[#notices + 1] = message end }
  local elapsed = 10
  env.GetTimePreciseSec = function() elapsed = elapsed + 0.001; return elapsed end
  env.GetServerTime = function() return 1800000000 end
  env.GetBuildInfo = function() return "synthetic", "0", "test", 120105 end
  env.WOW_PROJECT_ID = 1
  env.Enum = { PlayerInteractionType = { ProfessionsCraftingOrder = 58 } }
  env.IsLoggedIn = function() return options.login == true end
  env.InCombatLockdown = function() return options.combat == true end
  env.UnitName = function() return "Synthetic" end
  env.UnitGUID = function() return "Synthetic-GUID" end
  env.GetRealmName = function() return "Synthetic realm" end
  env.GetCurrentRegion = function() return 1 end
  env.GetRealmID = function() return 1 end
  env.CreateFrame = function()
    local target = { events = {} }
    function target:RegisterEvent(event)
      if event == options.rejectEvent then error("synthetic unsupported event") end
      self.events[event] = true
    end
    function target:RegisterUnitEvent(event, unit) assert(unit == "player"); self:RegisterEvent(event) end
    function target:IsEventRegistered(event) return self.events[event] == true end
    function target:UnregisterEvent(event) self.events[event] = nil end
    function target:SetScript(name, callback) self[name] = callback end
    frames[#frames + 1] = target
    return target
  end
  local function event(name, ...)
    local delivery = {}
    for _, target in ipairs(frames) do
      if target.events[name] then delivery[#delivery + 1] = target end
    end
    for _, target in ipairs(delivery) do target.OnEvent(target, name, ...) end
  end
  env.C_TradeSkillUI = {
    GetRecipeInfo = function(id) return { recipeID = id } end,
    GetRecipeSchematic = function(id) return { recipeID = id, outputItemID = 2455 } end,
    GetProfessionInfoByRecipeID = function() return { professionID = 171 } end,
    GetCraftingOperationInfo = function() return { baseSkill = 42 } end,
  }
  env.hooksecurefunc = function(_, name, callback)
    if name == options.rejectHook then error("synthetic hook failure") end
    hooks[name] = hooks[name] or {}
    hooks[name][#hooks[name] + 1] = callback
  end
  local function submission(name, ...)
    if options.synchronousBegin then event("TRADE_SKILL_CRAFT_BEGIN", select(1, ...)) end
    -- Deliberately snapshot callbacks: this models the adverse case, not native hook semantics.
    local delivery = {}
    for index, callback in ipairs(hooks[name] or {}) do delivery[index] = callback end
    for _, callback in ipairs(delivery) do callback(...) end
  end
  for _, name in ipairs({ "CraftRecipe", "CraftEnchant", "CraftSalvage", "RecraftRecipe", "RecraftRecipeForOrder" }) do
    local operation = name
    env.C_TradeSkillUI[name] = function(...) submission(operation, ...) end
  end
  local calls = 0
  local function execute(path, ...)
    local chunk = assert(loadfile(root .. "/" .. path))
    setfenv(chunk, env)
    chunk(...)
  end
  env.C_AddOns = {
    IsAddOnLoaded = function(name) return loaded[name] == true end,
    LoadAddOn = function(name)
      assert(name == payloadName, "probe must never load production addons")
      calls = calls + 1
      if options.failure then return nil, options.failure end
      if options.loadError then error(options.loadError) end
      if options.reenter then env.ArtisanLogbookLazyProbe.Activate("nested") end
      execute(payloadName .. "/Payload.lua", payloadName, {})
      loaded[payloadName] = true
      event("ADDON_LOADED", payloadName)
      return true
    end,
    UpdateAddOnMemoryUsage = function() end,
    GetAddOnMemoryUsage = function() return 12 end,
  }
  execute(observerName .. "/Probe.lua", observerName, {})
  loaded[observerName] = true
  event("ADDON_LOADED", observerName)
  local function rows(kind, nativeEvent)
    local result = {}
    for _, row in ipairs(env.ArtisanLogbookLazyProbeDB.records) do
      if row.event == kind and (not nativeEvent or row.arguments[1] == nativeEvent) then
        result[#result + 1] = row
      end
    end
    return result
  end
  return { env = env, event = event, rows = rows, notices = notices,
    command = env.SlashCmdList.ARTISANLOGBOOKLAZYPROBE,
    calls = function() return calls end }
end

local never = fixture()
never.event("PLAYER_LOGIN")
never.event("TRADE_SKILL_SHOW")
never.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
never.event("PLAYER_LOGOUT")
assert(never.calls() == 0 and never.env.ArtisanLogbookLazyProbePayloadDB == nil)
assert(#never.rows("EARLY_SUBMISSION") == 1 and #never.rows("LATE_SUBMISSION") == 0)

local late = fixture({ login = true, combat = true, reenter = true })
late.event("PLAYER_LOGIN")
late.command("load")
late.command("load")
assert(late.calls() == 1)
assert(late.env.ArtisanLogbookLazyProbePayloadDB.loads == 1)
assert(#late.rows("PAYLOAD_READY") == 1 and #late.rows("ACTIVATION_REENTRANT") == 1)
assert(late.rows("PAYLOAD_IDENTITY")[1].arguments[1].loggedIn == true)
assert(late.rows("ACTIVATION_RETURN")[1].arguments[1].ready == true)
assert(late.rows("ACTIVATION_START")[1].combat == true)
assert(late.rows("PAYLOAD_READY")[1].sequence < late.rows("ACTIVATION_RETURN")[1].sequence)
late.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(#late.rows("LATE_SUBMISSION") == 1)
assert(#late.rows("LATE_SNAPSHOT") == 0, "off mode must not collect late snapshots")
local getterCalls = 0
for _, name in ipairs({ "GetRecipeInfo", "GetRecipeSchematic", "GetProfessionInfoByRecipeID",
  "GetCraftingOperationInfo" }) do
  local original = late.env.C_TradeSkillUI[name]
  late.env.C_TradeSkillUI[name] = function(...)
    getterCalls = getterCalls + 1
    return original(...)
  end
end
late.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(#late.rows("LATE_SNAPSHOT") == 0 and getterCalls == 0,
  "manually loaded payload must remain getter-free in off mode")
late.command("seed unique-106")
assert(late.env.ArtisanLogbookLazyProbePayloadDB.sentinel == "unique-106")
late.command("sample settled")
assert(#late.rows("MEMORY_SAMPLE") == 1)

local fallback = fixture({ login = true, synchronousBegin = true })
fallback.command("mode submission")
fallback.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
local begin = fallback.rows("EARLY_EVENT", "TRADE_SKILL_CRAFT_BEGIN")[1]
assert(begin.loaded == false)
assert(begin.sequence < fallback.rows("ACTIVATION_START")[1].sequence)
assert(#fallback.rows("LATE_EVENT", "TRADE_SKILL_CRAFT_BEGIN") == 0)
assert(#fallback.rows("LATE_SUBMISSION") == 0)
assert(#fallback.rows("EARLY_SNAPSHOT") == 1)
fallback.event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 0, itemID = 2455, quantity = 1 })
assert(#fallback.rows("LATE_EVENT", "TRADE_SKILL_ITEM_CRAFTED_RESULT") == 1)
fallback.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(fallback.calls() == 1 and #fallback.rows("LATE_SUBMISSION") == 1)

local interface = fixture()
interface.command("mode interface")
interface.event("PLAYER_INTERACTION_MANAGER_FRAME_SHOW", 21)
assert(interface.calls() == 0, "Auction House must not activate")
interface.event("TRADE_SKILL_SHOW")
assert(interface.calls() == 1)
assert(#interface.rows("LATE_EVENT", "TRADE_SKILL_SHOW") == 0)
interface.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(#interface.rows("LATE_SUBMISSION") == 1)
assert(#interface.rows("LATE_SNAPSHOT") == 1, "interface mode must keep late snapshots")
local orders = fixture()
orders.command("mode interface")
orders.event("PLAYER_INTERACTION_MANAGER_FRAME_SHOW", 58)
assert(orders.calls() == 1)

local failed = fixture({ failure = "DISABLED" })
failed.command("load")
assert(failed.rows("ACTIVATION_RETURN")[1].arguments[1].ready == false)
assert(failed.notices[#failed.notices]:find("DISABLED", 1, true))
failed.command("load")
assert(failed.calls() == 2 and #failed.rows("PAYLOAD_READY") == 0)
local thrown = fixture({ loadError = "synthetic load restriction" })
thrown.command("load")
assert(thrown.rows("ACTIVATION_RETURN")[1].arguments[1].callOK == false)
assert(thrown.notices[#thrown.notices]:find("synthetic load restriction", 1, true))

local invalid = fixture({ payload = { version = 99 } })
invalid.command("load")
assert(#invalid.rows("PAYLOAD_INIT_FAILED") == 1)
assert(invalid.rows("ACTIVATION_RETURN")[1].arguments[1].ready == false)
assert(invalid.env.ArtisanLogbookLazyProbePayloadDB.version == 99)
invalid.command("load")
assert(invalid.calls() == 1 and invalid.rows("ACTIVATION_REPEATED")[1].arguments[2] == false)

local unavailable = fixture({ rejectEvent = "CRAFT_SHOW", rejectHook = "CraftEnchant" })
unavailable.command("load")
local rejected = 0
for _, row in ipairs(unavailable.rows("EVENT_REGISTRATION")) do
  if row.arguments[1] == "CRAFT_SHOW" then assert(row.arguments[2] == false); rejected = rejected + 1 end
end
assert(rejected == 2)
assert(#unavailable.rows("HOOK_REGISTRATION") == 10)
unavailable.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(#unavailable.rows("LATE_SUBMISSION") == 1, "one unavailable capability must not stop other observations")

local snapshots = fixture()
snapshots.command("mode submission")
snapshots.env.C_TradeSkillUI.GetRecipeSchematic = function() error("synthetic metadata failure") end
snapshots.env.C_TradeSkillUI.CraftRecipe(2331, 1, {}, nil, nil, false)
assert(#snapshots.rows("QUERY_ERROR") == 1)
assert(snapshots.rows("EARLY_SNAPSHOT")[1].arguments[1].arguments.n == 6)
assert(snapshots.rows("EARLY_SNAPSHOT")[1].arguments[1].arguments[6] == false)
snapshots.env.issecretvalue = function(value) return type(value) == "table" and value.secret == true end
local secret = { secret = true }
local copied = snapshots.env.ArtisanLogbookLazyProbe.Pack(nil, false, 0, secret)
assert(copied.n == 4 and copied[1] == nil and copied[2] == false and copied[3] == 0)
assert(copied[4] == "<secret>")
local queryCount = 0
snapshots.env.C_TradeSkillUI.GetCraftingOperationInfo = function() queryCount = queryCount + 1 end
local inaccessible = snapshots.env.ArtisanLogbookLazyProbe.Snapshot("CraftRecipe", 2331, 1, secret, nil, nil, false)
assert(inaccessible.quote.unavailable and queryCount == 0, "do not turn secret selections into native query arguments")
local omitted = snapshots.env.ArtisanLogbookLazyProbe.Snapshot("CraftRecipe", 2331, 1)
assert(omitted.quote.unavailable and queryCount == 0, "omitted selections must not become a nil native argument")

local probe = snapshots.env.ArtisanLogbookLazyProbe
local trade = snapshots.env.C_TradeSkillUI
local selections = { { reagent = { itemID = 9 }, quantity = 1 } }
local schematicCalls = 0
local queryErrors = #snapshots.rows("QUERY_ERROR")
trade.GetRecipeSchematic = function() schematicCalls = schematicCalls + 1 end
trade.GetCraftingOperationInfoForOrder = function(_, original, orderId)
  assert(original == selections and orderId == 27)
  queryCount = queryCount + 1
end
assert(probe.Snapshot("CraftRecipe", 2331, 1, selections, nil, 27, false).quote[1])
assert(probe.Snapshot("CraftRecipe", 2331, 1, selections, secret, secret, false).schematic.unavailable)
assert(schematicCalls == 1 and queryCount == 1)
assert(probe.Snapshot("CraftRecipe", 2331, 1, { { reagent = { itemID = secret } } }).quote.unavailable)
local oversized = {}
for index = 1, 129 do oversized[index] = {} end
assert(probe.Snapshot("CraftRecipe", 2331, 1, oversized).quote.unavailable)
assert(queryCount == 1 and #snapshots.rows("QUERY_ERROR") == queryErrors)

local location = {}
local guid = "Item-123"
snapshots.env.C_Item = { GetItemGUID = function(original) assert(original == location); return guid end }
trade.GetCraftingOperationInfo = function(id, original, target, concentration)
  assert(id == 2331 and original == selections and target == guid and concentration == true)
  queryCount = queryCount + 1
  return { baseSkill = 42 }
end
local salvage = probe.Snapshot("CraftSalvage", 2331, 1, location, selections, true)
assert(salvage.quote[2].baseSkill == 42 and queryCount == 2)
guid = secret
assert(probe.Snapshot("CraftSalvage", 2331, 1, location, selections, true).quote.unavailable)
assert(queryCount == 2)

local noisy = fixture({ login = true })
noisy.command("load")
local baseline = #noisy.env.ArtisanLogbookLazyProbeDB.records
for _ = 1, 500 do noisy.event("CRAFTING_DETAILS_UPDATE") end
noisy.event("TRADE_SKILL_CRAFT_BEGIN", 2331)
for _ = 1, 3 do noisy.event("CRAFTING_DETAILS_UPDATE") end
noisy.command("mark end")
local details = noisy.rows("EARLY_EVENT", "CRAFTING_DETAILS_UPDATE")
local lateDetails = noisy.rows("LATE_EVENT", "CRAFTING_DETAILS_UPDATE")
local summaries = noisy.rows("COALESCED")
assert(#details == 2 and #lateDetails == 2 and #summaries == 4, "bursts must be coalesced per observer")
local beginRow = noisy.rows("EARLY_EVENT", "TRADE_SKILL_CRAFT_BEGIN")[1]
assert(summaries[1].arguments[1].suppressed == 499 and summaries[2].arguments[1].suppressed == 499)
assert(summaries[1].arguments[1].firstSequence == details[1].sequence)
assert(details[1].sequence < summaries[1].sequence and summaries[2].sequence < beginRow.sequence,
  "a burst summary must precede the next distinct observation")
assert(beginRow.sequence < details[2].sequence and summaries[3].arguments[1].suppressed == 2)
assert(summaries[4].sequence < noisy.rows("MARK")[1].sequence)
assert(#noisy.env.ArtisanLogbookLazyProbeDB.records - baseline == 11)

local bounded = fixture()
for _ = 1, 4010 do bounded.env.ArtisanLogbookLazyProbe.Record("FILL") end
assert(#bounded.env.ArtisanLogbookLazyProbeDB.records == 4000)
assert(bounded.env.ArtisanLogbookLazyProbeDB.dropped > 0)
bounded.command("clear")
assert(#bounded.env.ArtisanLogbookLazyProbeDB.records == 1 and bounded.env.ArtisanLogbookLazyProbeDB.dropped == 0)
print("Lazy-loading probe tests passed (synthetic lifecycle only; no native SavedVariables/hook guarantees).")
