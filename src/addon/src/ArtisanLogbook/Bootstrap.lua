local addonName, addon = ...
local lifecycle = CreateFrame("Frame")
local initialized

function addon.Notify(message)
  DEFAULT_CHAT_FRAME:AddMessage("Artisan Logbook: " .. message)
end

-- The UI is demand-loaded by ArtisanLogbook_Loader, which owns /al, the minimap button and
-- craft notifications. The loader is told about the window, or why it is unavailable.
local function register(window, reason)
  local loader = ArtisanLogbookLoader
  if type(loader) == "table" and type(loader.RegisterLogbook) == "function" then
    pcall(loader.RegisterLogbook, window, reason)
  end
end

local function unavailable(reason)
  addon.Notify(reason)
  register(nil, reason)
end

lifecycle:RegisterEvent("ADDON_LOADED")
lifecycle:SetScript("OnEvent", function(_, _, loadedName)
  if loadedName ~= addonName or initialized then return end
  lifecycle:UnregisterEvent("ADDON_LOADED")
  local loader = ArtisanLogbookLoader
  if type(loader) == "table" and type(loader.AdoptLauncherAngle) == "function" and
      type(ArtisanLogbookUISettings) == "table" then
    pcall(loader.AdoptLauncherAngle, ArtisanLogbookUISettings.minimapAngle)
  end
  local api = ArtisanLogbookAPI
  local management = ArtisanLogbookManagement
  local ok, version = pcall(function() return api.GetVersion() end)
  if not ok or version ~= 1 or type(management) ~= "table" then
    unavailable("Compatible Artisan Logbook Core API v1 is required."); return
  end
  local ready, reason = addon.UI.CheckPrimitives()
  if not ready then
    unavailable(reason .. ". Enable Blizzard UI addons, disable UI replacements and /reload."); return
  end
  local created, errorMessage = pcall(addon.CreateProductionWindow)
  if not created then
    if addon.productionWindow then addon.productionWindow:Hide(); addon.productionWindow = nil end
    unavailable("Production UI could not initialize: " .. tostring(errorMessage) ..
      " Enable Blizzard UI addons, disable UI replacements and /reload."); return
  end
  initialized = true
  register(addon.productionWindow)
  local metadata = C_AddOns and C_AddOns.GetAddOnMetadata or GetAddOnMetadata
  local addonVersion = type(metadata) == "function" and metadata(addonName, "Version") or nil
  addon.Notify("Loaded (version " .. (addonVersion or "Unknown") .. ").")
end)
