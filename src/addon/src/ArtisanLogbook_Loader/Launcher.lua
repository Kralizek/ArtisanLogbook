local _, loader = ...

-- The minimap button is an entry point, so it exists before the production UI is loaded.
function loader.InitializeLauncher()
  if loader.launcher or type(Minimap) ~= "table" then return end
  local settings = ArtisanLogbookLoaderSettings
  local launcher = CreateFrame("Button", "ArtisanLogbookButton", UIParent)
  loader.launcher = launcher
  launcher:SetSize(32, 32)
  launcher:SetFrameStrata("MEDIUM")
  launcher:RegisterForClicks("LeftButtonUp")
  launcher:RegisterForDrag("LeftButton")
  launcher:SetNormalTexture("Interface\\Icons\\INV_Misc_Book_09")
  local icon = launcher:GetNormalTexture()
  icon:ClearAllPoints(); icon:SetPoint("CENTER"); icon:SetSize(22, 22)
  icon:SetTexCoord(.08, .92, .08, .92)
  if type(launcher.CreateMaskTexture) == "function" and type(icon.AddMaskTexture) == "function" then
    local mask = launcher:CreateMaskTexture()
    mask:SetTexture("Interface\\CharacterFrame\\TempPortraitAlphaMask")
    mask:SetAllPoints(icon); icon:AddMaskTexture(mask)
  end
  local border = launcher:CreateTexture(nil, "OVERLAY")
  border:SetTexture("Interface\\Minimap\\MiniMap-TrackingBorder")
  border:SetSize(52, 52); border:SetPoint("TOPLEFT", launcher, "TOPLEFT", 0, 0)
  launcher:SetHighlightTexture("Interface\\Minimap\\UI-Minimap-ZoomButton-Highlight", "ADD")
  local function place()
    local angle = type(settings.minimapAngle) == "number" and settings.minimapAngle or math.pi / 4
    local minimapScale = Minimap:GetEffectiveScale() / UIParent:GetEffectiveScale()
    local radius = math.min(Minimap:GetWidth(), Minimap:GetHeight()) * minimapScale / 2 + 2
    launcher:ClearAllPoints()
    launcher:SetPoint("CENTER", Minimap, "CENTER", math.cos(angle) * radius, math.sin(angle) * radius)
  end
  launcher:SetScript("OnDragStart", function(self)
    self:SetScript("OnUpdate", function()
      local scale = UIParent:GetEffectiveScale()
      local x, y = GetCursorPosition()
      local centerX, centerY = Minimap:GetCenter()
      if x and y and centerX and centerY then
        settings.minimapAngle = math.atan2(y / scale - centerY, x / scale - centerX)
        place()
      end
    end)
  end)
  launcher:SetScript("OnDragStop", function(self) self:SetScript("OnUpdate", nil) end)
  launcher:SetScript("OnClick", function() loader.public.ToggleLogbook() end)
  launcher:SetScript("OnEnter", function(self)
    GameTooltip:SetOwner(self, "ANCHOR_LEFT")
    GameTooltip:SetText("Artisan Logbook")
    GameTooltip:AddLine("Left-click to open or close", 1, 1, 1)
    GameTooltip:Show()
  end)
  launcher:SetScript("OnLeave", function() GameTooltip:Hide() end)
  place()
  loader.placeLauncher = place
end

-- Earlier versions stored the angle in ArtisanLogbookUISettings, readable only once the UI loads.
function loader.public.AdoptLauncherAngle(angle)
  local settings = ArtisanLogbookLoaderSettings
  if type(settings) ~= "table" or settings.minimapAngle ~= nil then return end
  if type(angle) ~= "number" or angle ~= angle or angle == math.huge or angle == -math.huge then return end
  settings.minimapAngle = angle
  if loader.placeLauncher then loader.placeLauncher() end
end
