-- Lifecycle and capture regressions for the always-loaded loader and demand-loaded Core/UI.
-- A small simulated client provides event fan-out, real post-hook wrapping, LoadAddOn with
-- LoadOnDemand dependencies and SavedVariables that are written only for loaded addons.
local loaderRoot = arg[1] or "src/ArtisanLogbook_Loader"
local coreRoot = arg[2] or "src/ArtisanLogbook_Core"
local uiRoot = arg[3] or "src/ArtisanLogbook"
local tracerRoot = arg[4] or "src/ArtisanLogbook_Tracer"
local testsRoot = arg[5] or "tests"
local retailFixture = dofile(testsRoot .. "/fixtures/retail-personal-69933.lua")
local foreverFixture = dofile(testsRoot .. "/fixtures/forever-alchemy-70862.lua")
local passed = 0

local function copy(value)
  if type(value) ~= "table" then return value end
  local result = {}
  for key, child in pairs(value) do result[key] = copy(child) end
  return result
end

local function serialize(value)
  if type(value) ~= "table" then
    return type(value) == "string" and string.format("%q", value) or tostring(value)
  end
  local keys = {}
  for key in pairs(value) do keys[#keys + 1] = key end
  table.sort(keys, function(left, right)
    if type(left) == type(right) then return left < right end
    return type(left) < type(right)
  end)
  local parts = {}
  for _, key in ipairs(keys) do parts[#parts + 1] = "[" .. serialize(key) .. "]=" .. serialize(value[key]) end
  return "{" .. table.concat(parts, ",") .. "}"
end

local function differences(left, right, path, out)
  path, out = path or "", out or {}
  if type(left) ~= "table" or type(right) ~= "table" then
    if left ~= right then out[#out + 1] = path .. ": " .. tostring(left) .. " ~= " .. tostring(right) end
    return out
  end
  local keys = {}
  for key in pairs(left) do keys[key] = true end
  for key in pairs(right) do keys[key] = true end
  for key in pairs(keys) do differences(left[key], right[key], path .. "." .. tostring(key), out) end
  return out
end

-- Capture lineage and session tokens are random per installation and session.
local function withoutRandomIdentity(database)
  database = copy(database)
  database.captureLineage = nil
  for _, session in ipairs(database.dimensions.sessions) do session.captureSession = nil end
  return database
end

local function count(list, predicate)
  local total = 0
  for _, value in ipairs(list) do if predicate(value) then total = total + 1 end end
  return total
end

local function test(name, run)
  run()
  passed = passed + 1
  print("PASS " .. name)
end

-- Forever recipe metadata observed by the live capture's API probes.
local foreverMetadata = {}
for _, session in ipairs(foreverFixture.sessions) do
  for _, event in ipairs(session.events) do
    local method = event.name:match("^API_PROBE:C_TradeSkillUI%.(.+)$")
    local observation = method and event.arguments[1]
    if observation and observation.status == "ok" then
      local value = observation.values[1]
      local id = method == "GetProfessionInfoByRecipeID" and
        (session.firstSequence == 31 and 2331 or 7183) or value.recipeID
      foreverMetadata[id] = foreverMetadata[id] or {}
      foreverMetadata[id][method] = copy(value)
    end
  end
end
foreverMetadata[2334] = copy(foreverMetadata[2331])
foreverMetadata[2334].GetRecipeInfo.recipeID = 2334
foreverMetadata[2334].GetRecipeSchematic.recipeID = 2334
foreverMetadata[2334].GetRecipeSchematic.outputItemID = 2458

local frameMethods = {}
function frameMethods:RegisterEvent(event) self.events[event] = true end
function frameMethods:RegisterUnitEvent(event) self.events[event] = true end
function frameMethods:UnregisterEvent(event) self.events[event] = nil end
function frameMethods:IsEventRegistered(event) return self.events[event] == true end
function frameMethods:SetScript(name, handler) self.scripts[name] = handler end
function frameMethods:GetScript(name) return self.scripts[name] end
function frameMethods:Show() self.shown = true end
function frameMethods:Hide() self.shown = false end
function frameMethods:IsShown() return self.shown end
function frameMethods:GetEffectiveScale() return 1 end
function frameMethods:GetWidth() return 140 end
function frameMethods:GetHeight() return 140 end
function frameMethods:GetCenter() return 500, 500 end
function frameMethods:SetPoint(point, relative, relativePoint, x, y) self.x, self.y = x, y end
function frameMethods:GetFrameLevel() return 1 end
function frameMethods:GetStringWidth() return 10 end
function frameMethods:GetStringHeight() return 10 end
function frameMethods:GetLeft() return 0 end
function frameMethods:GetTop() return 0 end
function frameMethods:GetRight() return 140 end
function frameMethods:GetBottom() return 0 end
function frameMethods:GetText() return self.text or "" end
function frameMethods:SetText(text) self.text = text end
function frameMethods:GetVerticalScroll() return 0 end
function frameMethods:GetVerticalScrollRange() return 0 end

local function World(options)
  options = options or {}
  local retail = options.flavor ~= "forever"
  local world = { frames = {}, notices = {}, loaded = {}, loadOrder = {}, namespaces = {},
    saved = options.saved or {}, time = 100, recipeListQueries = 0, calls = {} }
  local env = setmetatable({}, { __index = _G })
  env._G = env
  world.env = env

  local function newFrame(kind, name)
    local frame = setmetatable({ events = {}, scripts = {}, shown = true, kind = kind, name = name }, {
      -- Unknown widget methods are inert; lowercase fields stay nil like real frame tables.
      __index = function(_, key)
        if frameMethods[key] then return frameMethods[key] end
        if type(key) == "string" and key:match("^%u") then return function() end end
      end,
    })
    frame.GetNormalTexture = function() return newFrame("Texture") end
    frame.CreateTexture = function() return newFrame("Texture") end
    frame.CreateMaskTexture = function() return newFrame("Texture") end
    frame.CreateFontString = function() return newFrame("FontString") end
    world.frames[#world.frames + 1] = frame
    if name then env[name] = frame end
    return frame
  end
  world.newFrame = newFrame

  function world.fire(event, ...)
    -- Like the client, only frames registered when delivery starts receive the event.
    local receivers = {}
    for _, frame in ipairs(world.frames) do
      if frame.events[event] and frame.scripts.OnEvent then receivers[#receivers + 1] = frame end
    end
    for _, frame in ipairs(receivers) do frame.scripts.OnEvent(frame, event, ...) end
  end

  env.CreateFrame = newFrame
  env.UIParent, env.Minimap = newFrame("Frame"), newFrame("Frame")
  env.GameTooltip = newFrame("GameTooltip")
  env.GetCursorPosition = function() return 600, 500 end
  env.GetServerTime = function() return 1800000000 end
  env.GetTime = function() return world.time end
  env.GetTimePreciseSec = function() return world.time end
  env.time = env.GetServerTime
  env.WOW_PROJECT_MAINLINE, env.WOW_PROJECT_CAMELOT = 1, 18
  env.WOW_PROJECT_ID = retail and 1 or 18
  env.GetBuildInfo = retail and function() return "12.1.0", "69933", "mock", 120100 end or
    function() return foreverFixture.version, foreverFixture.build, "mock", foreverFixture.interface end
  env.GetLocale = function() return "enUS" end
  env.UnitName = function() return "TestCrafter" end
  env.UnitGUID = function() return "Player-1-123" end
  env.UnitClass = function() return nil, "MAGE", 8 end
  env.GetRealmName = function() return "TestRealm" end
  env.GetRealmID = function() if not world.realmUnavailable then return 12 end end
  env.GetCurrentRegion = function() return 3 end
  env.IsLoggedIn = function() return world.loggedIn == true end
  env.GetItemInfo = function(id) return "Item " .. id end
  env.DEFAULT_CHAT_FRAME = { AddMessage = function(_, message) world.notices[#world.notices + 1] = message end }
  env.SlashCmdList = {}
  env.StaticPopupDialogs = {}
  env.StaticPopup_Show = function(name, text) world.popup = { name = name, text = text } end
  env.Enum = {
    TradeskillRecipeType = { Item = 1, Salvage = 2, Enchant = 3, Gathering = 4 },
    TradeskillSlotDataType = { Reagent = 1, ModifiedReagent = 2, Currency = 3 },
    CraftingReagentType = { Basic = 1, Modifying = 2, Finishing = 3 },
  }

  -- Post-hooks wrap the function. In "live" mode a hook installed during a call also receives
  -- it, which live clients did not do; the variant guards against duplicate capture anyway.
  local hookLists = {}
  env.hooksecurefunc = function(owner, name, callback)
    if type(owner) == "string" then owner, name, callback = env, owner, name end
    local original = owner[name]
    assert(type(original) == "function", "hooking missing function " .. tostring(name))
    if options.hookDelivery == "live" then
      local key = tostring(owner) .. name
      local list = hookLists[key]
      if not list then
        list = {}
        hookLists[key] = list
        owner[name] = function(...)
          local results = { original(...) }
          local index = 1
          while index <= #list do list[index](...); index = index + 1 end
          return unpack(results)
        end
      end
      list[#list + 1] = callback
    else
      owner[name] = function(...)
        local results = { original(...) }
        callback(...)
        return unpack(results)
      end
    end
  end

  local function submission(name, beginRecipe)
    return function(...)
      world.calls[#world.calls + 1] = { name = name, arguments = { ... } }
      -- TRADE_SKILL_CRAFT_BEGIN is delivered inside the call, before post-hooks run.
      if world.windowOpen and beginRecipe and options.autoBegin ~= false then
        world.fire("TRADE_SKILL_CRAFT_BEGIN", (select(1, ...)))
      end
    end
  end
  local function metadata(id, method)
    if retail then
      if method == "GetRecipeInfo" then return { recipeID = id, name = "Recipe " .. id, learned = true } end
      if method == "GetProfessionInfoByRecipeID" then
        return { professionID = 171, parentProfessionID = 171, professionName = "Alchemy" }
      end
      return nil
    end
    return foreverMetadata[id] and copy(foreverMetadata[id][method])
  end
  env.C_TradeSkillUI = {
    CraftRecipe = submission("CraftRecipe", true),
    CraftEnchant = submission("CraftEnchant", true),
    CraftSalvage = submission("CraftSalvage", true),
    RecraftRecipe = submission("RecraftRecipe", false),
    RecraftRecipeForOrder = submission("RecraftRecipeForOrder", false),
    IsTradeSkillReady = function() return true end,
    IsDataSourceChanging = function() return false end,
    GetAllRecipeIDs = function()
      world.recipeListQueries = world.recipeListQueries + 1
      return copy(world.recipeIds or {})
    end,
    GetRecipeInfo = function(id) return metadata(id, "GetRecipeInfo") end,
    GetRecipeSchematic = function(id) return metadata(id, "GetRecipeSchematic") end,
    GetProfessionInfoByRecipeID = function(id) return metadata(id, "GetProfessionInfoByRecipeID") end,
    GetCraftingOperationInfo = function()
      if not retail then error("No operation info for ordinary Forever recipes") end
      return copy(world.quote)
    end,
    GetItemReagentQualityByItemInfo = retail and function(itemId) return world.qualities and world.qualities[itemId] end or nil,
  }

  world.addons = {
    { name = "ArtisanLogbook_Loader", root = loaderRoot, missing = options.eager },
    { name = "ArtisanLogbook_Tracer", root = tracerRoot, enabled = options.tracer == true,
      skip = { ["TraceWindow.lua"] = true },
      before = function(namespace)
        namespace.CreateTraceWindow = function() namespace.window = newFrame("Frame") end
      end },
    { name = "ArtisanLogbook_Core", root = coreRoot, lod = not options.eager,
      enabled = options.coreEnabled ~= false, missing = options.coreMissing },
    -- Only the real UI bootstrap is loaded; its window and primitives are stubs.
    { name = "ArtisanLogbook", root = uiRoot, lod = true, deps = { "ArtisanLogbook_Core" },
      enabled = options.uiEnabled ~= false, only = { ["Bootstrap.lua"] = true },
      before = function(namespace)
        namespace.UI = { CheckPrimitives = function() return true end }
        namespace.CreateProductionWindow = function()
          if options.uiBroken then error("broken window") end
          namespace.productionWindow = newFrame("Frame", "ArtisanLogbookFrame")
          namespace.productionWindow:Hide()
        end
      end },
  }
  local byName = {}
  for _, addon in ipairs(world.addons) do
    if addon.enabled == nil then addon.enabled = true end
    byName[addon.name] = addon
  end

  local function tocFiles(addon)
    local files, saved = {}, {}
    for line in io.lines(addon.root .. "/" .. addon.name .. ".toc") do
      local names = line:match("^## SavedVariables:%s*(.+)$")
      if names then for sv in names:gmatch("[%w_]+") do saved[#saved + 1] = sv end end
      if line:match("%.lua$") then files[#files + 1] = line end
    end
    return files, saved
  end

  local function load(addon)
    local namespace = {}
    if addon.before then addon.before(namespace) end
    local files, saved = tocFiles(addon)
    addon.savedVariables = saved
    world.loading = addon.name
    for _, file in ipairs(files) do
      if not (addon.skip and addon.skip[file]) and (not addon.only or addon.only[file]) then
        local chunk = assert(loadfile(addon.root .. "/" .. file))
        setfenv(chunk, env)(addon.name, namespace)
      end
    end
    for _, sv in ipairs(saved) do env[sv] = copy(world.saved[sv]) end
    world.loaded[addon.name] = true
    world.loadOrder[#world.loadOrder + 1] = addon.name
    world.namespaces[addon.name] = namespace
    world.fire("ADDON_LOADED", addon.name)
    world.loading = nil
  end

  env.C_AddOns = {
    GetAddOnMetadata = function(_, field)
      if field == "Version" then return "0.0.0-test" end
    end,
    IsAddOnLoaded = function(name) return world.loaded[name] == true end,
  }
  function env.C_AddOns.LoadAddOn(name)
    local addon = byName[name]
    if not addon or addon.missing then return false, "MISSING" end
    if not addon.enabled then return false, "DISABLED" end
    if world.loaded[name] then return true end
    if options.loadError then error(options.loadError, 0) end
    for _, dependency in ipairs(addon.deps or {}) do
      local ok, reason = env.C_AddOns.LoadAddOn(dependency)
      if not ok then return false, reason == "MISSING" and "DEP_MISSING" or "DEP_DISABLED" end
    end
    load(addon)
    return true
  end

  function world.login()
    for _, addon in ipairs(world.addons) do
      if not addon.lod and addon.enabled and not addon.missing then load(addon) end
    end
    world.loggedIn = true
    world.fire("PLAYER_LOGIN")
    world.fire("PLAYER_ENTERING_WORLD", true, false)
    return world
  end

  -- Only loaded addons write their SavedVariables at logout.
  function world.logout()
    world.fire("PLAYER_LOGOUT")
    for _, addon in ipairs(world.addons) do
      if world.loaded[addon.name] then
        for _, sv in ipairs(addon.savedVariables) do world.saved[sv] = copy(env[sv]) end
      end
    end
    return world.saved
  end

  function world.core() return world.namespaces.ArtisanLogbook_Core end
  function world.openProfession(recipeIds)
    world.recipeIds = recipeIds or world.recipeIds
    world.windowOpen = true
    world.fire("TRADE_SKILL_SHOW")
    world.fire("TRADE_SKILL_LIST_UPDATE")
  end
  function world.closeProfession()
    world.windowOpen = false
    world.fire("TRADE_SKILL_CLOSE")
  end
  function world.slash(name, text) return env.SlashCmdList[name](text or "") end
  function world.noticesMatching(pattern)
    return count(world.notices, function(message) return message:find(pattern, 1, true) ~= nil end)
  end
  return world
end

local function retailCraft(world, case, options)
  options = options or {}
  world.quote, world.qualities = copy(case.quote), {}
  for _, selection in ipairs(case.selections) do
    if selection.quality then world.qualities[selection.reagent.itemID] = selection.quality end
  end
  local selections = {}
  for index, selection in ipairs(case.selections) do
    selections[index] = { dataSlotIndex = selection.dataSlotIndex, quantity = selection.quantity,
      reagent = copy(selection.reagent) }
  end
  world.env.C_TradeSkillUI.CraftRecipe(case.recipeId, case.requestedCount, selections, nil, nil,
    case.useConcentration)
  for index, result in ipairs(case.results) do
    world.time = world.time + 1
    if index > 1 then world.fire("TRADE_SKILL_CRAFT_BEGIN", case.recipeId) end
    local payload = copy(result)
    payload.itemID = payload.itemID or 241400
    world.fire("TRADE_SKILL_ITEM_CRAFTED_RESULT", payload)
  end
  world.time = world.time + 1
end

local function retailSession(world)
  world.openProfession({ 1230868, 1237557, 1236083 })
  for _, case in ipairs(retailFixture.cases) do retailCraft(world, case) end
  world.closeProfession()
end

local function foreverReplay(world, options)
  options = options or {}
  for index, session in ipairs(foreverFixture.sessions) do
    for _, event in ipairs(session.events) do
      world.time = 1000 * index + event.time
      local arguments = copy(event.arguments)
      if event.name == "CALL_POST:C_TradeSkillUI.CraftRecipe" then
        world.env.C_TradeSkillUI.CraftRecipe(unpack(arguments, 1, arguments.n))
      elseif event.name == "TRADE_SKILL_SHOW" then
        world.windowOpen = true
        if not (options.hideFirstShow and index == 1) then world.fire(event.name) end
      elseif event.name == "TRADE_SKILL_CLOSE" then
        world.closeProfession()
      elseif not event.name:find("[:]") and not event.name:match("^TRACE_") then
        world.fire(event.name, unpack(arguments, 1, arguments.n))
      end
    end
  end
end

local function craftSummary(api)
  local page = assert(api.GetCrafts({}, { limit = 100, direction = "asc" }))
  local summaries = {}
  for _, listed in ipairs(page.crafts) do
    local craft = assert(api.GetCraft(listed.id))
    local reagents = {}
    for _, reagent in ipairs(craft.reagents or {}) do
      reagents[#reagents + 1] = { item = reagent.item and reagent.item.id, allocated = reagent.allocatedQuantity,
        returned = reagent.returnedQuantity, fixed = reagent.fixed }
    end
    summaries[#summaries + 1] = serialize({
      recipe = craft.recipe and craft.recipe.id, output = craft.outputItem and craft.outputItem.id,
      quantity = craft.outputQuantity, quality = craft.outputQuality,
      concentration = craft.concentrationSpent, multicraft = craft.multicraftBonus,
      requested = craft.request and craft.request.requestedCount,
      concentrationCost = craft.request and craft.request.concentrationCost,
      reason = craft.requestCorrelationReason, reagents = reagents,
    })
  end
  return summaries
end

test("ordinary login loads only the loader and leaves Core and UI SavedVariables untouched", function()
  local ledger = { schemaVersion = 5, marker = "existing" }
  local saved = { ArtisanLogbookDB = ledger, ArtisanLogbookUISettings = { minimapAngle = 1.25 } }
  local world = World({ saved = saved }).login()
  assert(world.loadOrder[1] == "ArtisanLogbook_Loader" and #world.loadOrder == 1)
  assert(world.env.ArtisanLogbookAPI == nil and world.env.ArtisanLogbookManagement == nil)
  assert(world.env.ArtisanLogbookLoader.Status().core == "not-loaded")
  assert(world.env.ArtisanLogbookButton and world.env.SLASH_ARTISANLOGBOOK1 == "/al")
  world.fire("BAG_UPDATE")
  local after = world.logout()
  assert(after.ArtisanLogbookDB == ledger and ledger.marker == "existing")
  assert(after.ArtisanLogbookUISettings.minimapAngle == 1.25 and type(after.ArtisanLogbookLoaderSettings) == "table")
  assert(#world.notices == 0, "Ordinary login printed chat output")
end)

test("profession window activates Core once, enriches explicitly and keeps the UI unloaded", function()
  local world = World().login()
  world.openProfession({ 1230868, 1237557 })
  local core = assert(world.core())
  assert(world.loaded.ArtisanLogbook_Core and not world.loaded.ArtisanLogbook)
  assert(core.activation.source == "profession-window" and not core.activation.degraded)
  -- Core never receives the TRADE_SKILL_SHOW that loaded it; activation enriched explicitly,
  -- and the following list update repeats nothing.
  assert(world.recipeListQueries == 2, "recipe list queries: " .. world.recipeListQueries)
  assert(core.ledger.dimensionRows.recipe[1230868] and core.ledger.dimensionRows.recipe[1237557])
  local status = world.env.ArtisanLogbookManagement.Status()
  assert(status.activationSource == "profession-window" and status.degradedActivation == false)
  local diagnostics = world.env.ArtisanLogbookAPI.GetDiagnostics()
  assert(diagnostics.lifecycle.source == "profession-window" and diagnostics.lifecycle.degraded == nil)
  assert(type(diagnostics.lifecycle.loadMilliseconds) == "number")
  local session = core.ledger.dimensionRows.session[core.ledger.currentSessionId]
  assert(session.startedAt == world.env.ArtisanLogbookLoader.loginStartedAt)
  assert(core.ledger.database.dimensions.realms[1].identityScope ~= "session")
  local loads = #world.loadOrder
  world.closeProfession()
  world.openProfession()
  world.slash("ARTISANLOGBOOK")
  world.closeProfession()
  world.openProfession()
  assert(#world.loadOrder == loads + 1 and core.activation.source == "profession-window")
  assert(world.loadOrder[#world.loadOrder] == "ArtisanLogbook")
end)

test("lazy first-craft capture equals eager capture on Retail personal crafts", function()
  local eager = World({ eager = true }).login()
  retailSession(eager)
  local lazy = World().login()
  retailSession(lazy)
  assert(not lazy.loaded.ArtisanLogbook and lazy.loaded.ArtisanLogbook_Core)
  local eagerCrafts, lazyCrafts = craftSummary(eager.env.ArtisanLogbookAPI), craftSummary(lazy.env.ArtisanLogbookAPI)
  assert(#eagerCrafts == 6 and #lazyCrafts == #eagerCrafts)
  for index = 1, #eagerCrafts do assert(lazyCrafts[index] == eagerCrafts[index], lazyCrafts[index]) end
  local eagerDb, lazyDb = eager.logout().ArtisanLogbookDB, lazy.logout().ArtisanLogbookDB
  local diff = differences(withoutRandomIdentity(eagerDb), withoutRandomIdentity(lazyDb))
  assert(#diff == 0, "Persisted eager and lazy ledgers differ: " .. table.concat(diff, "; "))
  assert(lazyDb.crafts[1].requestId and lazyDb.crafts[1].recipeId == 1230868)
  assert(#lazyDb.requests == 4 and #lazyDb.crafts == 6)
  assert(lazy.noticesMatching("Crafted ") == 6, "Notifications without UI: " .. lazy.noticesMatching("Crafted "))
end)

test("lazy first-craft capture equals eager capture on the live Forever trace", function()
  local eager = World({ eager = true, flavor = "forever" }).login()
  foreverReplay(eager)
  local lazy = World({ flavor = "forever" }).login()
  foreverReplay(lazy)
  local eagerCrafts, lazyCrafts = craftSummary(eager.env.ArtisanLogbookAPI), craftSummary(lazy.env.ArtisanLogbookAPI)
  assert(#eagerCrafts == 11 and #lazyCrafts == 11)
  for index = 1, #eagerCrafts do assert(lazyCrafts[index] == eagerCrafts[index], lazyCrafts[index]) end
  local diff = differences(withoutRandomIdentity(eager.logout().ArtisanLogbookDB),
    withoutRandomIdentity(lazy.logout().ArtisanLogbookDB))
  assert(#diff == 0, table.concat(diff, "; "))
  assert(lazy.core().activation.source == "profession-window")
end)

local function degradedRetail(hookDelivery)
  local world = World({ hookDelivery = hookDelivery }).login()
  -- An entry point that submits without a profession-show activation.
  world.windowOpen, world.recipeIds = true, { 1230868, 1237557 }
  local batch = retailFixture.cases[3]
  retailCraft(world, batch)
  local core = assert(world.core())
  assert(core.activation.degraded and core.activation.operation == "CraftRecipe")
  assert(core.activation.recipeId == batch.recipeId and core.activation.count == 3)
  local database = core.ledger.database
  -- The request, inputs, configuration and quote were never observed and are not fabricated.
  assert(#database.requests == 0, "fabricated request")
  assert(#database.crafts == 3, "crafts: " .. #database.crafts)
  for _, craft in ipairs(database.crafts) do assert(craft.requestId == nil) end
  -- The first result is only attributed through the existing unique-output recovery after the
  -- following observed begin; it carries no inputs or quote.
  local first = assert(world.env.ArtisanLogbookAPI.GetCraft(database.crafts[1].id))
  assert(#(first.reagents or {}) == 0 and first.request == nil and database.crafts[1].inputComplete == nil)
  assert(database.crafts[2].recipeId == batch.recipeId and database.crafts[3].recipeId == batch.recipeId)
  local series = assert(world.env.ArtisanLogbookAPI.GetCraftSeries()).series
  local total = 0
  for _, row in ipairs(series) do total = total + row.craftCount end
  assert(total == 3, "aggregate craft count " .. total)
  assert(world.noticesMatching("may be recorded incompletely or not at all") == 1)
  assert(world.env.ArtisanLogbookManagement.Status().degradedActivation == true)
  assert(world.env.ArtisanLogbookAPI.GetDiagnostics().lifecycle.degraded == true)
  -- The next craft is captured normally and matches the same craft under eager loading.
  local following = retailFixture.cases[1]
  retailCraft(world, following)
  assert(#database.requests == 1 and #database.crafts == 4)
  local eager = World({ eager = true }).login()
  eager.windowOpen = true
  retailCraft(eager, following)
  local lazySummary, eagerSummary = craftSummary(world.env.ArtisanLogbookAPI), craftSummary(eager.env.ArtisanLogbookAPI)
  assert(lazySummary[4] == eagerSummary[1], lazySummary[4] .. "\n" .. eagerSummary[1])
  assert(database.crafts[4].requestId == database.requests[1].id and not core.ledger.operationOwnershipUncertain)
  return core
end

test("degraded Retail submission activation records no fabricated request and recovers", function()
  degradedRetail()
end)

test("a client dispatching newly registered hooks immediately cannot duplicate the triggering call", function()
  degradedRetail("live")
end)

test("a later submission with identical arguments still supplies a request", function()
  for _, delivery in ipairs({ "snapshot", "live" }) do
    local world = World({ hookDelivery = delivery }).login()
    local craft = world.env.C_TradeSkillUI.CraftRecipe
    craft(1230868, 1)
    local core = assert(world.core())
    local db = core.ledger.database
    assert(core.activation.degraded and #db.requests == 0)
    world.openProfession({ 1230868 })
    world.env.C_TradeSkillUI.CraftRecipe(1230868, 1)
    assert(#db.requests == 1 and db.requests[1].recipeId == 1230868, delivery)
  end
end)

test("degraded Forever activation drops the unobserved craft and captures the rest normally", function()
  local eager = World({ eager = true, flavor = "forever" }).login()
  foreverReplay(eager)
  local degraded = World({ flavor = "forever" }).login()
  foreverReplay(degraded, { hideFirstShow = true })
  local core = degraded.core()
  assert(core.activation.degraded and core.activation.operation == "CraftRecipe")
  local eagerCrafts = craftSummary(eager.env.ArtisanLogbookAPI)
  local degradedCrafts = craftSummary(degraded.env.ArtisanLogbookAPI)
  -- Session one contained a single craft, submitted before Core existed.
  assert(#degradedCrafts == #eagerCrafts - 1, "degraded crafts: " .. #degradedCrafts)
  for index = 1, #degradedCrafts do assert(degradedCrafts[index] == eagerCrafts[index + 1]) end
  assert(#core.ledger.database.requests == 5)
end)

local function nonPersonalSession(operation, eager)
  local world = World({ eager = eager }).login()
  world.windowOpen = true
  if operation == "CraftSalvage" then
    world.env.C_TradeSkillUI.CraftSalvage(1237557, 5, { bagID = 0, slotIndex = 1 }, {}, false)
  elseif operation == "RecraftRecipeForOrder" then
    world.env.C_TradeSkillUI.RecraftRecipeForOrder(77, "Item-1", {}, nil, false)
  else
    world.env.C_TradeSkillUI[operation](1237557, nil, {}, nil, false)
  end
  world.fire("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 50, itemID = 900001, quantity = 1 })
  retailCraft(world, retailFixture.cases[1])
  retailCraft(world, retailFixture.cases[2])
  return world
end

test("degraded salvage, enchant and recraft activation invalidate like eager capture", function()
  for _, operation in ipairs({ "CraftSalvage", "CraftEnchant", "RecraftRecipe", "RecraftRecipeForOrder" }) do
    local world = nonPersonalSession(operation)
    local core = assert(world.core(), operation)
    assert(core.activation.degraded and core.activation.operation == operation)
    assert(core.activation.count == (operation == "CraftSalvage" and 5 or nil))
    assert(core.activation.recipeId == (operation == "CraftSalvage" and 1237557 or nil))
    local database = core.ledger.database
    local triggering = database.crafts[1]
    assert(triggering.requestId == nil and triggering.gameOperationId == 50, operation)
    -- Later crafts follow the same policy as with eager loading: the non-personal operation is
    -- still outstanding, so ownership stays conservatively quarantined rather than guessed.
    local eager = nonPersonalSession(operation, true)
    local lazySummary, eagerSummary = craftSummary(world.env.ArtisanLogbookAPI), craftSummary(eager.env.ArtisanLogbookAPI)
    assert(#lazySummary == 3 and #eagerSummary == 3, operation)
    assert(lazySummary[2] == eagerSummary[2] and lazySummary[3] == eagerSummary[3], operation)
    assert(#database.requests == #eager.core().ledger.database.requests, operation)
    assert(core.ledger.operationOwnershipUncertain == eager.core().ledger.operationOwnershipUncertain)
  end
end)

test("the logbook loads Core then UI, toggles and is registered once", function()
  local world = World().login()
  local loader = world.env.ArtisanLogbookLoader
  world.slash("ARTISANLOGBOOK")
  assert(world.loadOrder[2] == "ArtisanLogbook_Core" and world.loadOrder[3] == "ArtisanLogbook")
  assert(world.env.ArtisanLogbookFrame:IsShown() and world.core().activation.source == "logbook")
  assert(world.noticesMatching("Loaded (version") == 1)
  world.env.ArtisanLogbookButton.scripts.OnClick()
  assert(not world.env.ArtisanLogbookFrame:IsShown())
  world.env.ArtisanLogbookButton.scripts.OnClick()
  assert(world.env.ArtisanLogbookFrame:IsShown() and #world.loadOrder == 3)
  -- Profession activation after the logbook does not reactivate or re-enrich Core.
  world.openProfession({ 1230868 })
  assert(world.core().activation.source == "logbook" and loader.Status().activated)
  retailCraft(world, retailFixture.cases[1])
  assert(world.noticesMatching("Crafted ") == 1, "Notification registered more than once")
end)

test("the inspector command activates Core and toggles its window", function()
  local world = World().login()
  world.slash("ARTISANLOGBOOKDEBUG")
  local core = assert(world.core())
  assert(core.debugWindow and core.debugWindow:IsShown() and not world.loaded.ArtisanLogbook)
  world.slash("ARTISANLOGBOOKDEBUG")
  assert(not core.debugWindow:IsShown())
end)

test("dependency failures are reported once, actionably and without implying readiness", function()
  local disabled = World({ coreEnabled = false }).login()
  disabled.openProfession({ 1230868 })
  disabled.closeProfession()
  disabled.openProfession()
  disabled.slash("ARTISANLOGBOOK")
  assert(disabled.noticesMatching("Artisan Logbook Core is disabled") == 1)
  assert(disabled.noticesMatching("Crafts are not being recorded") == 1)
  assert(disabled.env.ArtisanLogbookLoader.Status().core == "failed" and not disabled.loaded.ArtisanLogbook)
  disabled.env.C_TradeSkillUI.CraftRecipe(1230868, 1, {}, nil, nil, false)
  assert(#disabled.notices == 1)

  local missing = World({ coreMissing = true }).login()
  missing.slash("ARTISANLOGBOOK")
  assert(missing.noticesMatching("is missing. Reinstall the complete Artisan Logbook package") == 1)

  local noUI = World({ uiEnabled = false }).login()
  noUI.slash("ARTISANLOGBOOK")
  noUI.slash("ARTISANLOGBOOK")
  assert(noUI.loaded.ArtisanLogbook_Core and noUI.core().ledger)
  assert(noUI.noticesMatching("Artisan Logbook is disabled") == 1 and noUI.noticesMatching("Crafts are still recorded") == 1)

  local broken = World({ uiBroken = true }).login()
  broken.slash("ARTISANLOGBOOK")
  assert(broken.noticesMatching("Production UI could not initialize") == 1)
  broken.slash("ARTISANLOGBOOK")
  assert(broken.noticesMatching("Production UI could not initialize") == 2)
  assert(broken.env.ArtisanLogbookLoader.Status().logbook == "unavailable")

  local restricted = World({ loadError = "Interface action failed because of an AddOn" }).login()
  restricted.openProfession({ 1230868 })
  assert(restricted.noticesMatching("could not load (Interface action failed") == 1)
  assert(restricted.env.ArtisanLogbookLoader.Status().core == "failed")
end)

test("a rejected ledger never marks Core ready or caches activation", function()
  local savedLedger = { schemaVersion = 99, marker = "must remain untouched" }
  local world = World({ saved = { ArtisanLogbookDB = savedLedger } }).login()
  world.openProfession({ 1230868 })
  local status = world.env.ArtisanLogbookLoader.Status()
  assert(status.core == "failed" and not status.activated and status.failure)
  assert(not world.loaded.ArtisanLogbook)
  assert(world.noticesMatching("Ledger disabled") == 1)
  assert(world.noticesMatching("failed to initialize") == 1)
  world.slash("ARTISANLOGBOOK")
  world.openProfession({ 1230868 })
  status = world.env.ArtisanLogbookLoader.Status()
  assert(status.core == "failed" and not status.activated)
  assert(world.noticesMatching("failed to initialize") == 1)
  local savedAfter = world.logout().ArtisanLogbookDB
  assert(savedAfter.schemaVersion == 99 and savedAfter.marker == "must remain untouched")
  assert(savedLedger.schemaVersion == 99 and savedLedger.marker == "must remain untouched")
end)

test("a rejected activation is reported and is not cached as successful", function()
  local world = World().login()
  assert(world.env.C_AddOns.LoadAddOn("ArtisanLogbook_Core"))
  local management, attempts = world.env.ArtisanLogbookManagement, 0
  management.Activate = function()
    attempts = attempts + 1
    return false, "synthetic activation rejection"
  end

  local loader = world.env.ArtisanLogbookLoader
  assert(not loader.ActivateCore({ source = "api" }))
  local status = loader.Status()
  assert(status.core == "ready" and not status.activated and
    status.failure == "synthetic activation rejection")
  assert(not loader.ActivateCore({ source = "api" }) and attempts == 2)
  assert(world.noticesMatching("failed to activate: synthetic activation rejection") == 1)
end)

test("Tracer attaches its Core observer once Core is demand-loaded and records activation", function()
  local world = World({ tracer = true }).login()
  local tracer = world.namespaces.ArtisanLogbook_Tracer
  assert(tracer and tracer.capabilities.coreObserver == false and not world.loaded.ArtisanLogbook_Core)
  assert(world.noticesMatching("Core diagnostic observer unavailable") == 0)
  tracer.Start()
  world.openProfession({ 1230868 })
  assert(tracer.capabilities.coreObserver == true)
  local activations = count(tracer.recorder.database.records, function(record)
    return record.event == "CORE_CAPTURE_DECISION" and record.payload:find("lifecycle-activation", 1, true) ~= nil
  end)
  assert(activations == 1, "activation decisions: " .. activations)
  world.closeProfession()
  world.openProfession()
  assert(tracer.capabilities.coreObserver == true)
end)

test("identity resolves at activation and retries while the realm is unreadable", function()
  local function realmKey(core)
    local ledger = core.ledger
    local session = ledger.dimensionRows.session[ledger.currentSessionId]
    return ledger.dimensionRows.realm[session.realmDimensionId].key
  end
  local resolved = World().login()
  resolved.openProfession({ 1230868 })
  assert(realmKey(resolved.core()) == "project:1:region:3:realm:12")

  local late = World()
  late.realmUnavailable = true
  late.login()
  late.openProfession({ 1230868 })
  local core = late.core()
  assert(realmKey(core):match("^unresolved:session:"))
  late.realmUnavailable = nil
  late.fire("PLAYER_ENTERING_WORLD", false, false)
  assert(realmKey(core) == "project:1:region:3:realm:12")
end)

test("existing installations upgrade without ledger changes and keep their minimap position", function()
  local first = World({ eager = true }).login()
  retailSession(first)
  local upgradedFrom = copy(first.logout())
  upgradedFrom.ArtisanLogbookUISettings = { minimapAngle = 2.5 }
  local world = World({ saved = copy(upgradedFrom) }).login()
  assert(world.env.ArtisanLogbookLoaderSettings.minimapAngle == nil)
  world.slash("ARTISANLOGBOOK")
  assert(world.env.ArtisanLogbookLoaderSettings.minimapAngle == 2.5)
  local after = world.logout()
  assert(after.ArtisanLogbookUISettings.minimapAngle == 2.5)
  assert(#after.ArtisanLogbookDB.crafts == #upgradedFrom.ArtisanLogbookDB.crafts)
  assert(serialize(after.ArtisanLogbookDB.crafts) == serialize(upgradedFrom.ArtisanLogbookDB.crafts))
  assert(after.ArtisanLogbookDB.schemaVersion == upgradedFrom.ArtisanLogbookDB.schemaVersion)
  -- A later angle chosen through the loader is not overwritten by the legacy value.
  after.ArtisanLogbookLoaderSettings.minimapAngle = 0.5
  local again = World({ saved = after }).login()
  again.slash("ARTISANLOGBOOK")
  assert(again.env.ArtisanLogbookLoaderSettings.minimapAngle == 0.5)
end)

print(string.format("%d lifecycle tests passed", passed))
