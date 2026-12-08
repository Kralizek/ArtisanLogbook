local root = assert(arg[1], "acceptance bench source root required")
local benchName = "!ArtisanLogbookBench"

local function fixture(options)
  options = options or {}
  local frames, notices, loaded = {}, {}, { ArtisanLogbook_Loader = true }
  local clock, profile, heap = 100, 0, 1000
  local env = setmetatable({}, { __index = _G })
  env._G, env.SlashCmdList = env, {}
  env.ArtisanLogbookBenchDB = options.database
  env.DEFAULT_CHAT_FRAME = { AddMessage = function(_, message) notices[#notices + 1] = message end }
  env.GetTimePreciseSec = function() return clock end
  env.debugprofilestop = function() return profile end
  env.GetBuildInfo = function() return "12.1.7", "71319" end
  env.time = function() return 1800000000 end
  local collections = {}
  env.collectgarbage = function(option)
    if option == "count" then return heap end
    if options.noStop and option == "stop" then error("restricted") end
    collections[#collections + 1] = option
    return 0
  end
  env.C_AddOns = { IsAddOnLoaded = function(name) return loaded[name] == true end }
  env.UpdateAddOnMemoryUsage = function() end
  env.GetAddOnMemoryUsage = function(name)
    return ({ ArtisanLogbook_Loader = 40, ArtisanLogbook_Core = loaded.ArtisanLogbook_Core and 50000 or 0 })[name] or 0
  end
  env.ReloadUI = function() env.reloaded = true end
  env.CreateFrame = function()
    local target = { events = {}, shown = true }
    function target:RegisterEvent(event) self.events[event] = true end
    function target:SetScript(name, callback) self[name] = callback end
    function target:Show() self.shown = true end
    function target:Hide() self.shown = false end
    frames[#frames + 1] = target
    return target
  end
  local loader = {}
  function loader.ActivateCore(trigger)
    profile, heap = profile + 25, heap + 60000
    loaded.ArtisanLogbook_Core = true
    return true, trigger
  end
  function loader.OpenLogbook() loaded.ArtisanLogbook = true; return "opened" end
  function loader.Status() return { trigger = "profession-window", degraded = false, loadMilliseconds = 20 } end
  env.ArtisanLogbookLoader = loader
  local chunk = assert(loadfile(root .. "/" .. benchName .. "/Bench.lua"))
  setfenv(chunk, env)
  chunk(benchName, {})
  local function event(name, ...)
    for _, target in ipairs(frames) do
      if target.events[name] then target.OnEvent(target, name, ...) end
    end
  end
  local function advance(seconds)
    clock = clock + seconds
    for _, target in ipairs(frames) do
      if target.shown and target.OnUpdate then target.OnUpdate(target, seconds) end
    end
  end
  local function rows(kind, event)
    local result = {}
    for _, row in ipairs(env.ArtisanLogbookBenchDB.rows) do
      local fields = {}
      for value in (row .. ","):gmatch("([^,]*),") do fields[#fields + 1] = value end
      if fields[2] == kind and (not event or fields[6] == event) then result[#result + 1] = fields end
    end
    return result
  end
  return { env = env, event = event, advance = advance, rows = rows, loader = loader, notices = notices,
    collections = collections, setClock = function(value) clock = value end }
end

local function login(t, reload)
  t.event("ADDON_LOADED", benchName)
  t.advance(0.5)
  t.event("PLAYER_LOGIN")
  t.event("PLAYER_ENTERING_WORLD", not reload, reload)
end

local tests = {}

tests["records login phases and settled Loader-only memory without loading Core"] = function()
  local t = fixture({ database = { label = "lazy", pending = { at = 99, label = "lazy-reload" } } })
  login(t, true)
  t.advance(0)
  t.advance(20)
  local phase = t.rows("login", "addon-load-phase")[1]
  assert(phase[3] == "lazy-reload" and phase[4] == "12.1.7.71319" and phase[7] == "500", table.concat(phase, ","))
  assert(t.rows("login", "reload-to-world")[1][7] == "1500")
  local settled = t.rows("sample", "login:settled+gc")[1]
  assert(settled[9] == "40" and settled[10] == "0" and settled[13] == "false", table.concat(settled, ","))
  assert(t.collections[1] == "collect")
  assert(t.env.ArtisanLogbookBenchDB.pending == nil)
end

tests["forwards activation unchanged and records latency, transition and peak"] = function()
  local t = fixture({ database = { peak = true } })
  login(t, false)
  local trigger = { source = "profession-window" }
  local ok, returned = t.env.ArtisanLogbookLoader.ActivateCore(trigger)
  assert(ok == true and returned == trigger)
  local timing = t.rows("timing", "ActivateCore")[1]
  assert(timing[7] == "25" and timing[13] == "false>true" and timing[15] == "profession-window", table.concat(timing, ","))
  assert(timing[18] == "61000" and t.collections[1] == "stop" and t.collections[2] == "restart")
  t.advance(0)
  assert(t.rows("sample", "ActivateCore:profession-window:immediate")[1][10] == "50000")
end

tests["nested calls stop collection once and errors still reach the caller"] = function()
  local t = fixture({ database = { peak = true } })
  login(t, false)
  local activate = t.env.ArtisanLogbookLoader.ActivateCore
  t.env.SlashCmdList.ARTISANLOGBOOK = function() activate({ source = "logbook" }); error("window failed", 0) end
  local ok, reason = pcall(t.env.SlashCmdList.ARTISANLOGBOOKBENCH, "open")
  assert(not ok and reason == "window failed", tostring(reason))
  assert(#t.collections == 2, "only the outermost call controls collection")
  assert(t.rows("timing", "slash-al")[1][18] ~= "", "outer call reports peak")
  assert(t.rows("timing", "ActivateCore")[1][18] == "", "nested call does not claim a peak")
  t.loader.ActivateCore = function() error("load failed", 0) end
  t.event("PLAYER_LOGIN")
  ok, reason = pcall(t.env.ArtisanLogbookLoader.ActivateCore, {})
  assert(not ok and reason == "load failed", tostring(reason))
end

tests["restricted collection control is reported, not mistaken for a peak"] = function()
  local t = fixture({ database = { peak = true }, noStop = true })
  login(t, false)
  t.env.ArtisanLogbookLoader.ActivateCore({ source = "api" })
  assert(t.rows("timing", "ActivateCore")[1][18] == "")
end

tests["stores craft projections only when Core is already active"] = function()
  local t = fixture()
  login(t, false)
  t.env.SlashCmdList.ARTISANLOGBOOKBENCH("crafts eager-first 2")
  local run = t.env.ArtisanLogbookBenchDB.runs[1]
  assert(#run.crafts == 0 and t.notices[#t.notices]:find("not active"))
  t.env.ArtisanLogbookAPI = {
    GetCrafts = function(_, options)
      assert(options.limit == 2)
      return { crafts = { { id = 7, recipe = { id = 1 }, callback = function() end } } }
    end,
    GetDiagnostics = function() error("old Core") end,
  }
  t.env.SlashCmdList.ARTISANLOGBOOKBENCH("crafts eager-first 2")
  local stored = run.crafts[1]
  assert(stored.label == "eager-first" and stored.crafts[1].recipe.id == 1 and stored.crafts[1].callback == nil)
  assert(type(stored.diagnostics) == "string")
end

tests["reload records its label before reloading"] = function()
  local t = fixture()
  login(t, false)
  t.env.SlashCmdList.ARTISANLOGBOOKBENCH("reload lazy-r2")
  assert(t.env.reloaded and t.env.ArtisanLogbookBenchDB.pending.label == "lazy-r2")
end

local names = {}
for name in pairs(tests) do names[#names + 1] = name end
table.sort(names)
for _, name in ipairs(names) do
  tests[name]()
  print("PASS " .. name)
end
print(#names .. " acceptance bench tests passed")
