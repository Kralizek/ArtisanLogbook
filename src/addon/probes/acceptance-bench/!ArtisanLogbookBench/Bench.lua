-- Disposable acceptance instrumentation for issue #106. It never loads, enables or writes
-- Artisan Logbook addons or data; it only observes them and records to ArtisanLogbookBenchDB.
local addonName = ...
local tracked = {
  { key = "loader", name = "ArtisanLogbook_Loader" },
  { key = "core", name = "ArtisanLogbook_Core" },
  { key = "ui", name = "ArtisanLogbook" },
  { key = "tracer", name = "ArtisanLogbook_Tracer" },
}
local columns = { "kind", "label", "build", "session", "event", "ms", "luaKiB", "loaderKiB", "coreKiB", "uiKiB",
  "tracerKiB", "coreLoaded", "uiLoaded", "trigger", "degraded", "loaderLoadMs", "peakLuaKiB" }
local clock = GetTimePreciseSec or GetTime
local maxRuns, maxRows = 100, 5000
local db, run
local wrapDepth = 0
local frame, timer = CreateFrame("Frame"), CreateFrame("Frame")
local scheduled = {}

local function say(message)
  DEFAULT_CHAT_FRAME:AddMessage("AL bench: " .. message)
end

local function addonAPI(name)
  if type(C_AddOns) == "table" and type(C_AddOns[name]) == "function" then return C_AddOns[name] end
  if type(_G[name]) == "function" then return _G[name] end
end

local function isLoaded(name)
  local method = addonAPI("IsAddOnLoaded")
  if not method then return nil end
  local ok, loaded = pcall(method, name)
  if ok then return loaded == true end
end

local function clean(value)
  if value == nil then return "" end
  if type(value) == "number" then return string.format("%.3f", value):gsub("%.?0+$", "") end
  return (tostring(value):gsub("[^%w%-_:.+>]", "_"))
end

local function emit(row)
  row.build, row.session = run.build, run.session
  local values = {}
  for index, column in ipairs(columns) do values[index] = clean(row[column]) end
  local rows = db.rows
  rows[#rows + 1] = "ALBENCH," .. table.concat(values, ",")
  while #rows > maxRows do table.remove(rows, 1) end
end

local function copy(value, depth)
  if type(issecretvalue) == "function" and issecretvalue(value) then return "<secret>" end
  local kind = type(value)
  if kind == "function" or kind == "userdata" or kind == "thread" then return nil end
  if kind ~= "table" then return value end
  if depth > 12 then return "<depth>" end
  local result = {}
  for key, item in pairs(value) do
    if type(key) == "string" or type(key) == "number" then result[key] = copy(item, depth + 1) end
  end
  return result
end

local function loaderStatus()
  local loader = ArtisanLogbookLoader
  if type(loader) ~= "table" or type(loader.Status) ~= "function" then return nil end
  local ok, status = pcall(loader.Status)
  if ok and type(status) == "table" then return status end
end

local function after(seconds, callback)
  scheduled[#scheduled + 1] = { at = clock() + seconds, callback = callback }
  timer:Show()
end

timer:Hide()
timer:SetScript("OnUpdate", function(self)
  local now, due = clock(), {}
  for index = #scheduled, 1, -1 do
    if scheduled[index].at <= now then due[#due + 1] = table.remove(scheduled, index) end
  end
  if #scheduled == 0 then self:Hide() end
  for index = #due, 1, -1 do
    local ok, reason = pcall(due[index].callback)
    if not ok then say("sample failed: " .. tostring(reason)) end
  end
end)

local function sample(label, collect)
  local row = { kind = "sample", label = run.label, event = label }
  if collect then
    local ok, reason = pcall(collectgarbage, "collect")
    if not ok then row.event = label .. ":gc-unavailable"; say("full collection unavailable: " .. tostring(reason)) end
  end
  row.luaKiB = collectgarbage("count")
  local update, usage = addonAPI("UpdateAddOnMemoryUsage"), addonAPI("GetAddOnMemoryUsage")
  if update then pcall(update) end
  local parts = {}
  for _, addon in ipairs(tracked) do
    if usage then
      local ok, value = pcall(usage, addon.name)
      if ok and type(value) == "number" then row[addon.key .. "KiB"] = value end
    end
    parts[#parts + 1] = string.format("%s %s", addon.key, row[addon.key .. "KiB"] and
      string.format("%.0f KiB", row[addon.key .. "KiB"]) or "n/a")
  end
  row.coreLoaded, row.uiLoaded = isLoaded("ArtisanLogbook_Core"), isLoaded("ArtisanLogbook")
  local status = loaderStatus()
  if status then row.trigger, row.degraded, row.loaderLoadMs = status.trigger, status.degraded, status.loadMilliseconds end
  emit(row)
  say(string.format("%s: %s; Core loaded=%s, UI loaded=%s", label, table.concat(parts, ", "),
    tostring(row.coreLoaded), tostring(row.uiLoaded)))
end

local function scheduleSamples(label)
  after(0, function() sample(label .. ":immediate") end)
  after(db.settle, function()
    sample(label .. ":settled")
    sample(label .. ":settled+gc", true)
  end)
end

local function pack(...)
  return { n = select("#", ...), ... }
end

local function timed(event, original, ...)
  local trigger = ...
  local coreBefore, uiBefore = isLoaded("ArtisanLogbook_Core"), isLoaded("ArtisanLogbook")
  local outermost = wrapDepth == 0
  local stopped = false
  if outermost and db.peak then stopped = pcall(collectgarbage, "stop") end
  wrapDepth = wrapDepth + 1
  local started = debugprofilestop()
  local results = pack(pcall(original, ...))
  local elapsed = debugprofilestop() - started
  wrapDepth = wrapDepth - 1
  local afterKiB = collectgarbage("count")
  if stopped then pcall(collectgarbage, "restart") end
  local coreAfter, uiAfter = isLoaded("ArtisanLogbook_Core"), isLoaded("ArtisanLogbook")
  local status = loaderStatus() or {}
  local source = type(trigger) == "table" and trigger.source or nil
  emit({ kind = "timing", label = run.label, event = event, ms = elapsed, luaKiB = afterKiB,
    coreLoaded = tostring(coreBefore) .. ">" .. tostring(coreAfter),
    uiLoaded = tostring(uiBefore) .. ">" .. tostring(uiAfter), trigger = source or status.trigger,
    degraded = status.degraded, loaderLoadMs = status.loadMilliseconds,
    -- With collection stopped the heap only grows, so the value after the call is its peak.
    peakLuaKiB = stopped and afterKiB or nil })
  if (coreBefore == false and coreAfter) or (uiBefore == false and uiAfter) then
    local label = event .. (source and (":" .. source) or "")
    say(string.format("%s took %.1f ms (Loader LoadAddOn %.1f ms)%s", label, elapsed,
      tonumber(status.loadMilliseconds) or -1, stopped and string.format("; peak Lua %.0f KiB", afterKiB) or ""))
    scheduleSamples(label)
  end
  if not results[1] then error(results[2], 0) end
  return unpack(results, 2, results.n)
end

local function wrap(name)
  local loader = ArtisanLogbookLoader
  if type(loader) ~= "table" or type(loader[name]) ~= "function" then return end
  local original = loader[name]
  loader[name] = function(...) return timed(name, original, ...) end
end

local function storeCrafts(label, count)
  local api = ArtisanLogbookAPI
  if type(api) ~= "table" or type(api.GetCrafts) ~= "function" then
    say("Core is not active; open a profession or /al first.")
    return
  end
  local ok, page, reason = pcall(api.GetCrafts, nil, { limit = count })
  if not ok then page, reason = nil, tostring(page) end
  local diagnostics
  if type(api.GetDiagnostics) == "function" then
    local diagnosticsOk, value = pcall(api.GetDiagnostics)
    diagnostics = diagnosticsOk and value or tostring(value)
  end
  run.crafts[#run.crafts + 1] = { label = label, at = time(), crafts = page and copy(page.crafts, 0) or nil,
    error = reason, diagnostics = copy(diagnostics, 0), loader = copy(loaderStatus(), 0) }
  say(string.format("stored %d crafts as %s%s", page and #page.crafts or 0, label,
    reason and (" (" .. tostring(reason) .. ")") or ""))
end

local function startRun()
  db = type(ArtisanLogbookBenchDB) == "table" and ArtisanLogbookBenchDB or {}
  ArtisanLogbookBenchDB = db
  db.runs, db.rows = db.runs or {}, db.rows or {}
  db.settle = tonumber(db.settle) or 20
  db.sessionCounter = (tonumber(db.sessionCounter) or 0) + 1
  local version, build = GetBuildInfo()
  run = { session = db.sessionCounter, label = db.label or "unlabelled", startedAt = time(),
    build = tostring(version) .. "." .. tostring(build), benchLoadedAt = clock(), crafts = {} }
  if type(db.pending) == "table" then
    run.reloadRequestedAt, run.label = db.pending.at, db.pending.label or run.label
    db.pending = nil
  end
  db.runs[#db.runs + 1] = run
  while #db.runs > maxRuns do table.remove(db.runs, 1) end
end

frame:RegisterEvent("ADDON_LOADED")
frame:RegisterEvent("PLAYER_LOGIN")
frame:RegisterEvent("PLAYER_ENTERING_WORLD")
frame:SetScript("OnEvent", function(_, event, first, second)
  if event == "ADDON_LOADED" then
    if first == addonName then startRun() end
  elseif event == "PLAYER_LOGIN" then
    run.loginAt = clock()
    emit({ kind = "login", label = run.label, event = "addon-load-phase", ms = (run.loginAt - run.benchLoadedAt) * 1000,
      coreLoaded = isLoaded("ArtisanLogbook_Core"), uiLoaded = isLoaded("ArtisanLogbook") })
    wrap("ActivateCore")
    wrap("OpenLogbook")
  elseif not run.enteredWorld then
    run.enteredWorld, run.initialLogin, run.reloadingUi = true, first == true, second == true
    local reloadMs = run.reloadRequestedAt and (clock() - run.reloadRequestedAt) * 1000
    if reloadMs and (reloadMs < 0 or reloadMs > 600000) then reloadMs = nil end
    if reloadMs then
      emit({ kind = "login", label = run.label, event = "reload-to-world", ms = reloadMs,
        coreLoaded = isLoaded("ArtisanLogbook_Core"), uiLoaded = isLoaded("ArtisanLogbook") })
    end
    say(string.format("%s session %d: addon load phase %.0f ms%s", run.label, run.session,
      (run.loginAt - run.benchLoadedAt) * 1000, reloadMs and string.format(", reload %.0f ms", reloadMs) or ""))
    scheduleSamples("login")
  end
end)

SLASH_ARTISANLOGBOOKBENCH1 = "/albench"
SlashCmdList.ARTISANLOGBOOKBENCH = function(message)
  local command, argument = tostring(message or ""):match("^%s*(%S*)%s*(.-)%s*$")
  command = command:lower()
  if command == "label" and argument ~= "" then
    db.label, run.label = argument, argument
    say("label " .. argument)
  elseif command == "reload" then
    db.pending = { at = clock(), label = argument ~= "" and argument or db.label }
    ReloadUI()
  elseif command == "sample" or command == "gc" then
    sample(argument ~= "" and argument or "manual", command == "gc")
  elseif command == "open" then
    local open = SlashCmdList.ARTISANLOGBOOK
    if type(open) ~= "function" then say("/al is unavailable") return end
    timed("slash-al", open, "")
  elseif command == "crafts" then
    local label, count = argument:match("^(%S+)%s*(%d*)$")
    if not label then say("usage: /albench crafts <label> [count]") return end
    storeCrafts(label, math.min(tonumber(count) or 10, 200))
  elseif command == "peak" and (argument == "on" or argument == "off") then
    db.peak = argument == "on" or nil
    say("peak mode " .. argument .. " (stops collection during activation calls)")
  elseif command == "settle" and tonumber(argument) then
    db.settle = math.max(0, tonumber(argument))
    say("settle " .. db.settle .. " s")
  elseif command == "clear" then
    db.runs, db.rows, db.sessionCounter = { run }, {}, run.session
    say("cleared previous records")
  else
    say("label <name> | reload [label] | sample [label] | gc [label] | open | crafts <label> [count] | " ..
      "peak on|off | settle <seconds> | clear")
  end
end
