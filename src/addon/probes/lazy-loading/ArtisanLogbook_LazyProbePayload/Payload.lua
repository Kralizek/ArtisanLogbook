local addonName = ...
local probe = ArtisanLogbookLazyProbe
if type(probe) ~= "table" then
  DEFAULT_CHAT_FRAME:AddMessage("Artisan Logbook Lazy Probe Payload: observer missing; enable LazyProbe and /reload.")
  return
end
probe.Record("PAYLOAD_CHUNK", { loggedIn = type(IsLoggedIn) == "function" and IsLoggedIn() == true })
local frame = CreateFrame("Frame")
local initialized
frame:RegisterEvent("ADDON_LOADED")
frame:SetScript("OnEvent", function(_, _, loadedName)
  if loadedName ~= addonName or initialized then return end
  frame:UnregisterEvent("ADDON_LOADED")
  local existing = ArtisanLogbookLazyProbePayloadDB
  if existing ~= nil and (type(existing) ~= "table" or existing.version ~= 1) then
    probe.Record("PAYLOAD_INIT_FAILED", "Unsupported disposable payload database")
    probe.Notify("Payload database unsupported; back up/remove only probe data while WoW is closed.")
    return
  end
  ArtisanLogbookLazyProbePayloadDB = existing or { version = 1, loads = 0 }
  local database = ArtisanLogbookLazyProbePayloadDB
  database.loads = database.loads + 1
  probe.Record("PAYLOAD_SAVED_VARIABLES", { sentinel = database.sentinel, loads = database.loads })
  probe.Record("PAYLOAD_IDENTITY", {
    loggedIn = type(IsLoggedIn) == "function" and IsLoggedIn() == true,
    characterAvailable = type(UnitName("player")) == "string",
    guidAvailable = type(UnitGUID("player")) == "string",
    realmAvailable = type(GetRealmName()) == "string" and GetRealmName() ~= "",
    region = probe.Query("GetCurrentRegion", GetCurrentRegion),
    realmID = probe.Query("GetRealmID", GetRealmID),
  })
  probe.RegisterEvents(frame, function(_, event, ...)
    probe.Record("LATE_EVENT", event, ...)
  end)
  probe.HookSubmissions(function(operation, ...)
    probe.Record("LATE_SUBMISSION", operation, ...)
    if probe.Mode() ~= "off" then
      probe.Record("LATE_SNAPSHOT", probe.Snapshot(operation, ...))
    end
  end)
  initialized, probe.payloadReady = true, true
  probe.Record("PAYLOAD_READY")
end)
