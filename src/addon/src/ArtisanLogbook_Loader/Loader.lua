local addonName, loader = ...
local coreName, uiName = "ArtisanLogbook_Core", "ArtisanLogbook"
local clock = GetTimePreciseSec or GetTime
local frame = CreateFrame("Frame")
local readyCallbacks = {}
local reportedFailures = {}
local state = { core = "not-loaded", logbook = "not-loaded" }

-- Core and the production UI are LoadOnDemand. This global is the only always-loaded surface;
-- ArtisanLogbookAPI and ArtisanLogbookManagement appear when Core is activated.
local public = { version = 1, loginStartedAt = GetServerTime() }
ArtisanLogbookLoader = public
loader.public = public

function loader.Notify(message)
  DEFAULT_CHAT_FRAME:AddMessage("Artisan Logbook: " .. message)
end

local function addOnFunction(name)
  if type(C_AddOns) == "table" and type(C_AddOns[name]) == "function" then return C_AddOns[name] end
  if type(_G[name]) == "function" then return _G[name] end
end

local function isLoaded(name)
  local method = addOnFunction("IsAddOnLoaded")
  return method ~= nil and method(name) == true
end

local function plainNumber(value)
  if type(issecretvalue) == "function" and issecretvalue(value) then return nil end
  if type(value) == "number" and value == value and value > 0 and value < math.huge then return value end
end

local failureAdvice = {
  DISABLED = "is disabled. Enable it in the AddOns list, then /reload.",
  MISSING = "is missing. Reinstall the complete Artisan Logbook package, then restart WoW.",
  CORRUPT = "is damaged. Reinstall the complete Artisan Logbook package, then restart WoW.",
  INTERFACE_VERSION = "is out of date for this client. Install the Retail or Forever package that " ..
    "matches this client, or enable out-of-date addons.",
}

local function failureMessage(title, reason)
  local advice = failureAdvice[reason]
  if not advice and type(reason) == "string" and reason:sub(1, 4) == "DEP_" then
    advice = "cannot load because a required Artisan Logbook addon is unavailable (" .. reason ..
      "). Enable and install every Artisan Logbook addon, then /reload."
  end
  return title .. " " .. (advice or ("could not load (" .. tostring(reason) ..
    "). Check the AddOns list and Lua errors, then /reload."))
end

local function report(key, message)
  if reportedFailures[key] then return end
  reportedFailures[key] = true
  loader.Notify(message)
end

local function load(name)
  if isLoaded(name) then return true end
  local method = addOnFunction("LoadAddOn")
  if not method then return false, "LoadAddOn unavailable" end
  local ok, loaded, reason = pcall(method, name)
  if not ok then return false, tostring(loaded) end
  if loaded and isLoaded(name) then return true end
  return false, reason or "UNKNOWN"
end

-- Core calls this from its own ADDON_LOADED handler, however it was loaded.
function public.CoreLoaded(initialized, reason)
  if initialized ~= true then
    state.core, state.failure = "failed", tostring(reason or "core-initialization-failed")
    report("core:init:" .. state.failure, failureMessage("Artisan Logbook Core failed to initialize", reason) ..
      " Crafts are not being recorded.")
    return false, state.failure
  end
  if state.core == "ready" then return end
  state.core = "ready"
  frame:UnregisterEvent("TRADE_SKILL_SHOW")
  local callbacks = readyCallbacks
  readyCallbacks = {}
  for _, callback in ipairs(callbacks) do
    local ok, reason = pcall(callback)
    if not ok then state.callbackError = tostring(reason) end
  end
end

function public.OnCoreReady(callback)
  if type(callback) ~= "function" then return false end
  if state.core == "ready" then
    local ok, reason = pcall(callback)
    if not ok then state.callbackError = tostring(reason) end
  else
    readyCallbacks[#readyCallbacks + 1] = callback
  end
  return true
end

function public.ActivateCore(trigger)
  if state.activated then return true end
  if state.activating then return false, "activation-in-progress" end
  if state.core == "failed" then return false, state.failure end
  trigger = type(trigger) == "table" and trigger or { source = "api" }
  if not isLoaded(coreName) then
    local started = clock()
    state.activating = true
    local ok, reason = load(coreName)
    state.activating = false
    state.loadMilliseconds = (clock() - started) * 1000
    if not ok then
      state.core, state.failure = "failed", tostring(reason)
      report("core:" .. state.failure, failureMessage("Artisan Logbook Core", reason) ..
        " Crafts are not being recorded.")
      return false, reason
    end
    trigger.loadMilliseconds = state.loadMilliseconds
  end
  if state.core == "failed" then return false, state.failure end
  local management = ArtisanLogbookManagement
  if type(management) ~= "table" or type(management.Activate) ~= "function" then
    state.core, state.failure = "failed", "incompatible-core"
    report("core:incompatible", "Artisan Logbook Core is incompatible with this loader. " ..
      "Reinstall the complete Artisan Logbook package, then restart WoW.")
    return false, "incompatible-core"
  end
  -- Older Core versions may not announce readiness. Accept only a successful status check.
  if state.core ~= "ready" then
    local statusOk, status, reason = false, nil, nil
    if type(management.Status) == "function" then statusOk, status, reason = pcall(management.Status) end
    public.CoreLoaded(statusOk and type(status) == "table",
      statusOk and (reason or "ledger-not-ready") or "incompatible-core")
    if state.core ~= "ready" then return false, state.failure end
  end
  local ok, accepted, reason = pcall(management.Activate, trigger)
  if not ok or accepted ~= true then
    state.failure = tostring(ok and (reason or "activation-rejected") or accepted)
    report("core:activation:" .. state.failure,
      "Artisan Logbook Core failed to activate: " .. state.failure .. " Crafts are not being recorded.")
    return false, ok and (reason or state.failure) or state.failure
  end
  state.activated, state.trigger = true, trigger.source
  state.degraded = trigger.source == "submission" or nil
  state.failure = nil
  return true, reason
end

-- The UI registers its window after initialization, or the reason it is unavailable.
function public.RegisterLogbook(window, unavailableReason)
  if window then
    state.window, state.logbook, state.logbookReason = window, "ready", nil
  else
    state.window, state.logbook, state.logbookReason = nil, "unavailable", unavailableReason
  end
end

local function logbookWindow()
  local activated = public.ActivateCore({ source = "logbook" })
  if not activated then return nil end
  if state.logbook == "not-loaded" then
    local ok, reason = load(uiName)
    if not ok then
      report("ui:" .. tostring(reason), failureMessage("Artisan Logbook", reason) ..
        " Crafts are still recorded.")
      return nil
    end
    -- The UI reports its own initialization failure while loading.
    if state.logbook == "unavailable" then return nil end
  end
  if state.window then return state.window end
  loader.Notify(state.logbookReason or "The logbook did not initialize. Check Lua errors, then /reload.")
end

function public.OpenLogbook()
  local window = logbookWindow()
  if window then window:Show() end
end

function public.ToggleLogbook()
  if state.window and state.window:IsShown() then
    state.window:Hide()
  else
    public.OpenLogbook()
  end
end

function public.ToggleInspector()
  if not public.ActivateCore({ source = "inspector" }) then return end
  local management = ArtisanLogbookManagement
  if state.core == "ready" and type(management) == "table" and type(management.ToggleInspector) == "function" then
    management.ToggleInspector()
  end
end

function public.Status()
  return { core = state.core, logbook = state.logbook, activated = state.activated == true,
    trigger = state.trigger, degraded = state.degraded == true, failure = state.failure,
    loadMilliseconds = state.loadMilliseconds, callbackError = state.callbackError }
end

local submissions = { "CraftRecipe", "CraftEnchant", "CraftSalvage", "RecraftRecipe", "RecraftRecipeForOrder" }
local submissionHooks, submissionHandlers = {}, {}

function public.RegisterSubmissionHandler(operation, handler)
  if not submissionHooks[operation] then return false end
  submissionHandlers[operation] = handler
  return true
end

-- Defensive only: the triggering craft cannot be captured fully once Core loads inside its post-hook.
local function hookSubmissions()
  local tradeSkill = C_TradeSkillUI
  if type(hooksecurefunc) ~= "function" or type(tradeSkill) ~= "table" then return end
  for _, name in ipairs(submissions) do
    local operation = name
    if type(tradeSkill[operation]) == "function" then
      submissionHooks[operation] = pcall(hooksecurefunc, tradeSkill, operation, function(...)
        -- A handler installed during activation starts with the next invocation, not this one.
        local handler = submissionHandlers[operation]
        if handler then handler(...); return end
        -- A Core loaded by any other path already observes submissions through its own hooks.
        if state.activated or state.activating or state.core ~= "not-loaded" then return end
        local recipeId, count
        if operation == "CraftRecipe" or operation == "CraftSalvage" then
          recipeId, count = plainNumber((select(1, ...))), plainNumber((select(2, ...)))
        end
        public.ActivateCore({ source = "submission", operation = operation, recipeId = recipeId, count = count })
      end)
    end
  end
end

frame:RegisterEvent("ADDON_LOADED")
frame:SetScript("OnEvent", function(_, event, loadedName)
  if event == "TRADE_SKILL_SHOW" then
    public.ActivateCore({ source = "profession-window" })
    return
  end
  if loadedName ~= addonName then return end
  frame:UnregisterEvent("ADDON_LOADED")
  if type(ArtisanLogbookLoaderSettings) ~= "table" then ArtisanLogbookLoaderSettings = {} end
  hookSubmissions()
  if isLoaded(coreName) and type(ArtisanLogbookManagement) == "table" then
    local statusOk, status, reason = false, nil, nil
    if type(ArtisanLogbookManagement.Status) == "function" then
      statusOk, status, reason = pcall(ArtisanLogbookManagement.Status)
    end
    public.CoreLoaded(statusOk and type(status) == "table",
      statusOk and (reason or "ledger-not-ready") or "incompatible-core")
  else
    frame:RegisterEvent("TRADE_SKILL_SHOW")
  end
  if type(loader.InitializeLauncher) == "function" then
    local ok, reason = pcall(loader.InitializeLauncher)
    if not ok then loader.Notify("Minimap button unavailable: " .. tostring(reason) .. " Use /al.") end
  end
end)

SLASH_ARTISANLOGBOOK1 = "/al"
SLASH_ARTISANLOGBOOK2 = "/artisanlogbook"
SlashCmdList.ARTISANLOGBOOK = function() public.OpenLogbook() end
SLASH_ARTISANLOGBOOKDEBUG1 = "/al_debug"
SlashCmdList.ARTISANLOGBOOKDEBUG = function() public.ToggleInspector() end
