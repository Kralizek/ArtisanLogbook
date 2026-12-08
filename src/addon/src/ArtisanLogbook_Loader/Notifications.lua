local _, loader = ...
local unknownCraftNotified
local subscribedApi

local function supports(metric)
  local api = ArtisanLogbookAPI
  local ok, capabilities = pcall(api.GetCapabilities)
  if not ok or type(capabilities) ~= "table" then return false end
  local measurements = capabilities.measurements
  return not (type(measurements) == "table" and measurements[metric] == false)
end

function loader.Name(value, fallback)
  return value and (value.name or (value.id and "#" .. value.id)) or fallback or "Unknown"
end

function loader.CraftHighlights(craft)
  local details = {}
  if supports("concentrationSpent") and craft.concentrationSpent and craft.concentrationSpent > 0 then
    details[#details + 1] = "Concentration " .. craft.concentrationSpent
  end
  if supports("multicraft") and craft.multicraftBonus and craft.multicraftBonus > 0 then
    details[#details + 1] = "Multicraft +" .. craft.multicraftBonus
  end
  if supports("ingenuityRefund") and craft.hasIngenuityProc then
    details[#details + 1] = craft.ingenuityRefund and craft.ingenuityRefund > 0 and
      "Ingenuity +" .. craft.ingenuityRefund or "Ingenuity proc"
  end
  local returned = 0
  for _, reagent in ipairs(craft.reagents or {}) do
    if reagent.returnedQuantity and reagent.returnedQuantity > 0 then
      returned = returned + reagent.returnedQuantity
    end
  end
  if supports("resourcefulness") and returned > 0 then details[#details + 1] = "Returned material units: " .. returned end
  return details
end

function loader.UnknownCraftMessage(craft)
  if craft.requestCorrelationReason == "ownership-quarantine" then
    return "Artisan Logbook couldn't match a craft to the request that made it, so it was recorded as " ..
      "unknown. This can happen after an interrupted or replaced craft. Until you reload, this " ..
      "character's crafts are recorded without verified recipe and outcome details.\n\nReload now?"
  end
  return "Artisan Logbook couldn't identify the recipe for a craft, so it was recorded as Unknown. " ..
    "It will try to identify the recipe again after a reload.\n\nReload now?"
end

-- Shown once per session, for the first craft recorded as unknown.
function loader.ShowUnknownCraftDialog(craft)
  StaticPopupDialogs.ARTISANLOGBOOK_UNKNOWN_CRAFT = StaticPopupDialogs.ARTISANLOGBOOK_UNKNOWN_CRAFT or {
    text = "%s",
    button1 = "Reload now",
    button2 = "Later",
    OnAccept = function() ReloadUI() end,
    timeout = 0,
    whileDead = true,
    hideOnEscape = true,
    preferredIndex = 3,
  }
  StaticPopup_Show("ARTISANLOGBOOK_UNKNOWN_CRAFT", loader.UnknownCraftMessage(craft))
end

function loader.NotifyCraft(craft)
  local item = craft.outputItem
  local output = loader.Name(item, "Unknown item")
  if item and item.id then
    local getInfo = C_Item and C_Item.GetItemInfo or GetItemInfo
    local link
    if type(getInfo) == "function" then
      local ok, _, cachedLink = pcall(getInfo, item.id)
      if ok then link = cachedLink end
    end
    output = link or ("|Hitem:" .. item.id .. "|h[" .. output .. "]|h")
  end
  if craft.outputQuantity ~= nil then output = output .. "x" .. craft.outputQuantity end
  local message = "Crafted " .. output .. " from " .. loader.Name(craft.recipe, "Unknown recipe")
  local unknown = not craft.recipe or craft.requestCorrelationReason == "ownership-quarantine"
  local dialog = unknown and not unknownCraftNotified and type(StaticPopupDialogs) == "table" and
    type(StaticPopup_Show) == "function"
  if unknown and not unknownCraftNotified and not dialog then
    message = message .. " (Recipe unknown; if it remains unresolved, recovery will be attempted after /reload.)"
  end
  local highlights = loader.CraftHighlights(craft)
  if #highlights > 0 then message = message .. " (" .. table.concat(highlights, "; ") .. ")" end
  DEFAULT_CHAT_FRAME:AddMessage("|cffffd100Artisan Logbook:|r " .. message)
  if unknown and not unknownCraftNotified then
    unknownCraftNotified = true
    if dialog then loader.ShowUnknownCraftDialog(craft) end
  end
end

-- Notifications need Core's callback only; they never load the production UI.
loader.public.OnCoreReady(function()
  local api = ArtisanLogbookAPI
  if subscribedApi == api or type(api) ~= "table" or type(api.RegisterCallback) ~= "function" then return end
  if api.RegisterCallback("CRAFT_COMMITTED", loader.NotifyCraft) then subscribedApi = api end
end)
