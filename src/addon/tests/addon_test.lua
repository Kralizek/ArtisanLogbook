local frames, notices = {}, {}
local function rowCount(rows)
  local count = 0
  for _ in pairs(rows) do count = count + 1 end
  return count
end
local environment = setmetatable({}, { __index = _G })
environment._G = environment
local methods = {}
local object

for _, name in ipairs({
  "SetSize", "SetPoint", "SetClampedToScreen", "SetMovable", "EnableMouse", "RegisterForDrag",
  "StartMoving", "StopMovingOrSizing", "SetJustifyH", "SetAutoFocus", "SetMaxLetters",
  "ClearFocus", "SetMultiLine", "SetFontObject", "SetWidth", "SetCursorPosition",
  "UpdateScrollChildRect", "SetScrollChild", "SetNormalTexture", "SetHighlightTexture",
  "SetAllPoints", "SetJustifyV", "SetNumeric", "SetThickness", "SetColorTexture",
  "SetStartPoint", "SetEndPoint", "SetWordWrap", "SetMaxLines",
  "SetFrameStrata", "RegisterForClicks", "ClearAllPoints", "SetTexture", "SetTexCoord",
  "LockHighlight", "UnlockHighlight", "SetToplevel", "Raise", "SetAtlas",
  "SetTextColor", "AddMaskTexture", "SetScale", "SetShadowOffset", "SetBlendMode",
  "SetBackdrop", "SetBackdropColor", "SetBackdropBorderColor",
  "SetPropagateMouseClicks", "SetClipsChildren",
  "SetResizable", "SetResizeBounds", "SetTextInsets", "SetOrientation", "SetThumbTexture",
  "SetValueStep", "SetMinMaxValues", "SetValue", "EnableMouseWheel",
  "StartSizing", "SetFocus", "HighlightText",
}) do
  methods[name] = function() end
end
function methods:SetSize(width, height) self.width, self.height = width, height end
function methods:SetWidth(width) self.width = width end
function methods:SetTexture(texture) self.texture = texture end
function methods:SetAtlas(atlas) self.atlas = atlas end
function methods:SetAllPoints(relative) self.allPoints = relative or self.parent end
function methods:SetColorTexture(...) self.color = { ... } end
function methods:SetBackdropColor(...) self.backdropColor = { ... } end
function methods:SetBackdropBorderColor(...) self.backdropBorderColor = { ... } end
function methods:SetAlpha(alpha) self.alpha = alpha end
function methods:SetTextColor(...) self.textColor = { ... } end
function methods:SetPoint(point, relative, relativePoint, x, y)
  if type(relative) == "number" then
    x, y, relative, relativePoint = relative, relativePoint, nil, nil
  end
  self.point, self.relative, self.relativePoint = point, relative, relativePoint
  self.x, self.y = x, y
  self.anchors = self.anchors or {}
  self.anchors[point] = { relative = relative, relativePoint = relativePoint, x = x, y = y }
end
function methods:ClearAllPoints() self.anchors = {} end
function methods:SetEnabled(value) self.enabled = value end
function methods:SetChecked(value) self.checked = value end
function methods:GetChecked() return self.checked end
function methods:SetText(value) assert(type(value) == "string"); self.text = value end
function methods:SetHeight(value) self.height = value end
function methods:GetText() return self.text or "" end
function methods:GetParent() return self.parent end
function methods:IsMouseOver() return self.mouseOver == true end
function methods:GetScript(name) return self.scripts[name] end
function methods:GetWidth() return self.width or 1024 end
function methods:GetHeight() return self.height or (self.kind == "ScrollFrame" and 300 or 768) end
function methods:GetCenter() return 500, 500 end
function methods:SetFrameLevel(level) self.frameLevel = level end
function methods:GetFrameLevel() return self.frameLevel or 1 end
function methods:GetEffectiveScale() return 1 end
function methods:GetNormalTexture() return object() end
function methods:GetFontString() return self.fontString end
function methods:SetFontString(fontString) self.fontString = fontString end
function methods:GetStringHeight()
  local _, lineCount = (self.text or ""):gsub("\n", "")
  return math.max(14, (lineCount + 1) * 14)
end
function methods:SetScript(name, callback) self.scripts[name] = callback end
function methods:HookScript(name, callback)
  local previous = self.scripts[name]
  self.scripts[name] = function(...)
    if previous then previous(...) end
    callback(...)
  end
end
function methods:SetPropagateMouseClicks(value) self.propagateClicks = value end
function methods:SetClipsChildren(value) self.clipsChildren = value end
function methods:RegisterEvent(event)
  if environment.rejectEvents and environment.rejectEvents[event] then
    error("Unsupported event: " .. event)
  end
  self.events[event] = true
end
function methods:UnregisterEvent(event) self.events[event] = nil end
function methods:RegisterUnitEvent(event, unit) assert(unit == "player"); self:RegisterEvent(event) end
function methods:IsEventRegistered(event) return self.events[event] or false end
function methods:Hide()
  local shown = self.shown
  self.shown = false
  if shown and self.scripts.OnHide then self.scripts.OnHide(self) end
end
function methods:SetShown(value) self.shown = value end
function methods:Show()
  self.shown = true
  if self.scripts.OnShow then self.scripts.OnShow(self) end
end
function methods:IsShown() return self.shown end
function methods:SetVerticalScroll(offset) self.offset = offset end
function methods:GetVerticalScroll() return self.offset or 0 end
function methods:GetVerticalScrollRange() return self.verticalScrollRange or 0 end
function methods:EnableMouseWheel(enabled) self.mouseWheelEnabled = enabled end
function methods:CreateLine() return object() end
function methods:CreateTexture()
  local texture = object()
  texture.parent = self
  frames[#frames + 1] = texture
  return texture
end
function methods:CreateMaskTexture() return object() end

object = function()
  return setmetatable({ scripts = {}, events = {}, shown = true }, { __index = methods })
end
function methods:CreateFontString()
  local label = object()
  label.parent = self
  frames[#frames + 1] = label
  return label
end
environment.CreateFrame = function(kind, name, parent, template)
  if environment.rejectTemplates and template and environment.rejectTemplates[template] then
    error("Unavailable template: " .. template)
  end
  local frame = object()
  frame.kind, frame.name, frame.parent, frame.template = kind, name, parent, template
  if kind == "EditBox" then frame.GetStringHeight = false end -- FontString-only API
  if template == "BasicFrameTemplateWithInset" then frame.TitleText = object() end
  if template == "TabSystemButtonArtTemplate" then
    frame.Text = object()
    frame.HandleRotation = function(self) self.rotated = self.isTabOnTop end
    frame.SetTabSelected = function(self, selected) self.isSelected = selected end
  end
  if kind == "ScrollFrame" and template == "UIPanelScrollFrameTemplate" and
      not environment.forceScrollFrameFallback then frame.ScrollBar = object() end
  frames[#frames + 1] = frame
  return frame
end
environment.testCreateFrame = environment.CreateFrame
environment.UIParent = object()
environment.Minimap = object()
environment.Minimap:SetSize(140, 140)
environment.GetCursorPosition = function() return 600, 500 end
environment.ChatFontNormal = {}
environment.UISpecialFrames = {}
environment.StaticPopupDialogs = {}
environment.SlashCmdList = {}
environment.tinsert = table.insert
environment.StaticPopup_Show = function(name) environment.popup = name end
environment.UIDropDownMenu_SetWidth = function(frame, width)
  frame.middleWidth = width
  frame:SetWidth(width + 50)
end
environment.UIDropDownMenu_JustifyText = function(frame, alignment) frame.textAlignment = alignment end
environment.UIDropDownMenu_SetText = function(frame, text) frame.text = text end
environment.UIDropDownMenu_Initialize = function(frame, callback) frame.initialize = callback end
environment.UIDropDownMenu_CreateInfo = function() return {} end
environment.UIDropDownMenu_AddButton = function() end
environment.GameTooltip = { SetOwner = function(self, owner, anchor) self.owner, self.anchor = owner, anchor end,
  SetClampedToScreen = function(self, clamped) self.clamped = clamped end,
  IsOwned = function(self, owner) return self.owner == owner end,
  ClearLines = function(self) self.lines, self.rows = {}, {} end,
  SetText = function(self, text, ...) self.text, self.lines, self.itemId, self.titleStyle = text, {}, nil, { ... } end,
  SetItemByID = function(self, itemId) self.itemId, self.lines, self.text = itemId, {}, nil end,
  AddLine = function(self, text, ...)
    self.lines[#self.lines + 1] = text
    self.lineStyles = self.lineStyles or {}
    self.lineStyles[text] = { ... }
  end,
  AddDoubleLine = function(self, label, value, ...)
    self.rows = self.rows or {}
    self.rows[#self.rows + 1] = { label = label, value = value, colors = { ... } }
    self.lines[#self.lines + 1] = label .. " " .. value
  end,
  Show = function(self) self.shown = true end, Hide = function(self) self.shown = false end }
environment.date = os.date
environment.DEFAULT_CHAT_FRAME = { AddMessage = function(_, message) notices[#notices + 1] = message end }
environment.GetServerTime = function() return 1800000000 end
environment.GetTimePreciseSec = function() return 100.5 end
environment.GetTime = function() return 100.5 end
environment.GetBuildInfo = function() return "12.1.0", "69933", "mock", 120100 end
environment.GetLocale = function() return "enUS" end
environment.UnitName = function() return "TestCrafter" end
environment.UnitGUID = function() return "Player-1-123" end
environment.UnitClass = function() return nil, "MAGE", 8 end
environment.GetRealmName = function() return "TestRealm" end
environment.GetRealmID = function() return 12 end
environment.GetCurrentRegion = function() return 3 end
environment.C_AddOns = { GetAddOnMetadata = function() return "0.1.0-tracer" end }
environment.loadedAddOns = {}
environment.C_AddOns.IsAddOnLoaded = function(name) return environment.loadedAddOns[name] == true end
environment.C_AddOns.LoadAddOn = function(name)
  if environment.loadedAddOns[name] then return true end
  return false, "MISSING"
end
environment.RAID_CLASS_COLORS = { MAGE = { r = .2, g = .5, b = 1, colorStr = "ff3399ff" } }
environment.GetItemIcon = function() return "Interface\\Icons\\INV_Misc_Gem_01" end
environment.WOW_PROJECT_ID = 1
environment.WOW_PROJECT_MAINLINE = 1
local hooks = {}
environment.C_TradeSkillUI = {
  CraftRecipe = function() end,
  GetCraftingOperationInfo = function() return { concentrationCost = 81, baseSkill = 120 } end,
  GetItemReagentQualityByItemInfo = function() return 2 end,
  GetRecipeItemQualityInfo = function(recipeID, quality)
    if recipeID == 42 then return { icon = "Quality-" .. quality } end
    if recipeID == 99 then error("quality data unavailable") end
  end,
}
environment.hooksecurefunc = function(_, name, callback) hooks[name] = callback end

function environment.RecordFixtureResult(ledger, result)
  local payload = {}
  for key, value in pairs(result) do payload[key] = value end
  payload.operationID = payload.operationID or ledger.database.nextCraftId
  payload.itemID = payload.itemID or 900000
  payload.quantity = payload.quantity or 1
  return ledger:RecordResult(payload)
end

local coreRoot = arg[1] or "src/ArtisanLogbook_Core"
local uiRoot = arg[2] or "src/ArtisanLogbook"
environment.loaderRoot = arg[4] or "src/ArtisanLogbook_Loader"
local function load(root, name, afterFile)
  local namespace = {}
  for line in io.lines(root .. "/" .. name .. ".toc") do
    if line:match("%.lua$") then
      local chunk = assert(loadfile(root .. "/" .. line))
      setfenv(chunk, environment)
      chunk(name, namespace)
      if afterFile then afterFile(line, namespace) end
    end
  end
  return namespace
end
local addon = load(coreRoot, "ArtisanLogbook_Core")
local lifecycle = frames[1]
local api = environment.ArtisanLogbookAPI
assert(type(api) == "table")
assert(api.GetVersion() == 1)
local unavailable, reason = api.GetCrafts()
assert(unavailable == nil and reason == "not-ready")
local committed = {}
api.RegisterCallback("CRAFT_COMMITTED", function() error("consumer failure") end)
api.RegisterCallback("CRAFT_COMMITTED", function(craft) committed[#committed + 1] = craft end)
lifecycle.scripts.OnEvent(lifecycle, "ADDON_LOADED", "OtherAddon")
assert(addon.recorder == nil)
lifecycle.scripts.OnEvent(lifecycle, "ADDON_LOADED", "ArtisanLogbook_Core")
assert(addon.recorder == nil and addon.window == nil and environment.SLASH_ARTISANLOGBOOKTRACE1 == nil)
assert(environment.ArtisanLogbookTraceDB == nil)
assert(addon.ledger and environment.ArtisanLogbookDB == addon.ledger.database)
api.SetDiagnosticObserver(function() error("diagnostic callback failure") end)
assert(pcall(addon.ObserveDiagnostic, "callback-failure", { accepted = true }))
assert(addon.diagnosticObserver == nil and addon.diagnosticObserverError)
assert(environment.ArtisanLogbookManagement.Status().diagnosticObserverError)
assert(addon.ledger.database.schemaVersion == addon.Ledger.schemaVersion)
assert(addon.ledger.database.schemaVersion == 5)
assert(addon.ledger.database.schemaIdentity == "ArtisanLogbookLedger")
assert(#addon.ledger.database.dimensions.sessions == 1)
assert(addon.ledger.database.dimensions.realms[1].key == "project:1:region:3:realm:12")
assert(addon.ledger.database.dimensions.characters[1].classFile == "MAGE")
assert(api.GetCharacters()[1] == nil)
environment.capabilitiesWithoutTracer = api.GetCapabilities()
assert(environment.capabilitiesWithoutTracer.flavor == "retail" and
  environment.capabilitiesWithoutTracer.craftResults and
  environment.capabilitiesWithoutTracer.personalRequests and
  environment.capabilitiesWithoutTracer.reagentAllocations)
addon.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 456)
assert(addon.ledger.pendingRecipeId == 456 and addon.diagnosticObserver == nil)
addon.HandleRetailEvent("TRADE_SKILL_CLOSE")
assert(addon.ledger.pendingRecipeId == nil)
do
  local frameStart = #frames
  environment.testTracer = load(arg[3] or "src/ArtisanLogbook_Tracer", "ArtisanLogbook_Tracer")
  tracer = environment.testTracer
  lifecycle = frames[frameStart + 1]
  lifecycle.scripts.OnEvent(lifecycle, "ADDON_LOADED", "ArtisanLogbook_Tracer")
  lifecycle.scripts.OnEvent(lifecycle, "PLAYER_LOGIN")
  assert(tracer.recorder and not tracer.recorder.recording)
  assert(environment.ArtisanLogbookTraceDB == tracer.recorder.database)
end
assert(tracer.window and not tracer.window:IsShown())
assert(not addon.productionWindow and not environment.SLASH_ARTISANLOGBOOK1)
assert(environment.SLASH_ARTISANLOGBOOKTRACE1 == "/al_trace")
environment.SlashCmdList.ARTISANLOGBOOKTRACE("")
assert(tracer.window:IsShown())
tracer.Start()
tracer.Mark("basic craft")
assert(notices[#notices] == "Artisan Logbook Tracer: Marker: basic craft")
do
  local capabilitiesWithTracer = api.GetCapabilities()
  assert(capabilitiesWithTracer.flavor == environment.capabilitiesWithoutTracer.flavor and
    capabilitiesWithTracer.craftResults == environment.capabilitiesWithoutTracer.craftResults and
    capabilitiesWithTracer.personalRequests == environment.capabilitiesWithoutTracer.personalRequests and
    capabilitiesWithTracer.reagentAllocations == environment.capabilitiesWithoutTracer.reagentAllocations)
end
addon.adapter.frame.scripts.OnEvent(addon.adapter.frame, "TRADE_SKILL_CRAFT_BEGIN", 456)
addon.adapter.frame.scripts.OnEvent(addon.adapter.frame, "TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 1, itemID = 900000, quantity = 1 })
tracer.eventFrame.scripts.OnEvent(tracer.eventFrame, "TRADE_SKILL_CRAFT_BEGIN", 456)
tracer.eventFrame.scripts.OnEvent(tracer.eventFrame, "TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 1, itemID = 900000, quantity = 1 })
assert(#addon.ledger.database.crafts == 1)
assert(addon.ledger.database.crafts[1].gameOperationId == 1)
assert(addon.ledger.database.crafts[1].recipeId == 456)
assert(#committed == 1 and committed[1].recipe.id == 456)
assert(api.GetCraft(1).recipe.id == 456 and api.GetCrafts().crafts[1].id == 1)
assert(api.GetCraftSeries().series[1].craftCount == 1)
assert(api.GetCraftSeries().series[1].recipe.id == 456)
assert(addon.ledger.database.retentionDays == 60)
do
  local diagnosticSnapshot = assert(api.GetDiagnostics())
  local diagnosticSnapshotAgain = assert(api.GetDiagnostics())
  assert(diagnosticSnapshot.recipeOutputs.relationshipCount == diagnosticSnapshotAgain.recipeOutputs.relationshipCount)
  diagnosticSnapshot.capabilities.reagentAllocations = false
  diagnosticSnapshot.correlation.pendingRecipeId = -1
  diagnosticSnapshot.recipeOutputs.relationshipCount = -1
  diagnosticSnapshotAgain = assert(api.GetDiagnostics())
  assert(diagnosticSnapshotAgain.capabilities.reagentAllocations == true and
    diagnosticSnapshotAgain.recipeOutputs.relationshipCount >= 0 and
    diagnosticSnapshotAgain.correlation.pendingRecipeId == nil)
  assert(addon.ledger.database.crafts[1].recipeId == 456)
end
do
  local rawBegin, rawResult, beginDecision, resultDecision = 0, 0, 0, 0
  for _, record in ipairs(tracer.recorder.database.records) do
    if record.event == "TRADE_SKILL_CRAFT_BEGIN" then rawBegin = rawBegin + 1 end
    if record.event == "TRADE_SKILL_ITEM_CRAFTED_RESULT" then rawResult = rawResult + 1 end
    if record.event == "CORE_CAPTURE_DECISION" then
      local observation = assert(loadstring("return " .. record.payload))()
      local eventName, context = observation[1], observation[2]
      if eventName == "craft-begin" then
        beginDecision = beginDecision + 1
        assert(context.recipeId == 456 and context.accepted == true)
      elseif eventName == "craft-result" then
        resultDecision = resultDecision + 1
        assert(context.operationID == 1 and context.accepted == true and context.recipeId == 456)
        assert(context.reason == nil)
      end
    end
  end
  assert(rawBegin == 1 and rawResult == 1 and beginDecision == 1 and resultDecision == 1)
end
local recipeFacets = api.GetFacets(nil, { facets = { "recipes" } })
assert(recipeFacets.recipes[1].value == 456 and recipeFacets.characters == nil)
assert(api.GetCapabilities().personalRequests == true)
assert(not addon.ledgerCaptureError and not addon.adapter.capabilities.captureError)
committed[1].recipe.id = 999
assert(api.GetCraft(1).recipe.id == 456)
do
local function lastDiagnosticContext(name)
  for index = #tracer.recorder.database.records, 1, -1 do
    local record = tracer.recorder.database.records[index]
    if record.event == "CORE_CAPTURE_DECISION" then
      local observation = assert(loadstring("return " .. record.payload))()
      if observation[1] == name then return observation[2] end
    end
  end
  error("Missing diagnostic observation: " .. name)
end
local originalRecordResult = addon.ledger.RecordResult
addon.ledger.RecordResult = function() return nil, "rejected evidence" end
addon.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 2, itemID = 900001, quantity = 1 })
addon.ledger.RecordResult = originalRecordResult
local rejectedResult = lastDiagnosticContext("craft-result")
assert(rejectedResult.accepted == false and rejectedResult.reason == "rejected evidence")
addon.ledger.RecordResult = function() error("record result exception") end
addon.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 3, itemID = 900001, quantity = 1 })
addon.ledger.RecordResult = originalRecordResult
local thrownResult = lastDiagnosticContext("craft-result")
assert(thrownResult.accepted == false and thrownResult.reason:find("record result exception", 1, true))
local originalSubmitSalvage = addon.ledger.SubmitSalvage
addon.InvalidateCraft("CraftSalvage", nil, 700, 1, { allocations = {} })
local acceptedSalvage = lastDiagnosticContext("craft-submission")
assert(acceptedSalvage.operation == "CraftSalvage" and acceptedSalvage.accepted == true and
  acceptedSalvage.reason == nil)
addon.ledger:CancelCraft()
addon.ledger.SubmitSalvage = function() return nil, "salvage rejected" end
addon.InvalidateCraft("CraftSalvage", nil, 701, 1, {})
local rejectedSalvage = lastDiagnosticContext("craft-submission")
assert(rejectedSalvage.accepted == false and rejectedSalvage.reason == "salvage rejected")
addon.ledger.SubmitSalvage = originalSubmitSalvage
local originalObserveAttempt = addon.ledger.ObserveAttempt
addon.ledger.ObserveAttempt = function() return true end
addon.HandleRetailEvent("CRAFT_ATTEMPT_OBSERVATION", 456, {})
local acceptedAttempt = lastDiagnosticContext("attempt-observation")
assert(acceptedAttempt.accepted == true and acceptedAttempt.reason == nil)
addon.ledger.ObserveAttempt = function() return false, "ambiguous-context" end
addon.HandleRetailEvent("CRAFT_ATTEMPT_OBSERVATION", 456, {})
local rejectedAttempt = lastDiagnosticContext("attempt-observation")
assert(rejectedAttempt.accepted == false and rejectedAttempt.reason == "ambiguous-context")
addon.ledger.ObserveAttempt = originalObserveAttempt
local originalInvalidateCraft = addon.ledger.InvalidateCraft
addon.ledger.InvalidateCraft = function() error("invalidation exception") end
addon.InvalidateCraft("RecraftRecipe", nil, 456, 1)
addon.ledger.InvalidateCraft = originalInvalidateCraft
local failedInvalidation = lastDiagnosticContext("craft-submission")
assert(failedInvalidation.accepted == false and
  failedInvalidation.reason:find("invalidation exception", 1, true))
addon.ledger.RecordResult = function() return { id = 1, requestCorrelationReason = "ambiguous-evidence" } end
addon.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 4, itemID = 900001, quantity = 1 })
addon.ledger.RecordResult = originalRecordResult
local unknownAttribution = lastDiagnosticContext("craft-result")
assert(unknownAttribution.accepted == true and unknownAttribution.attribution == "unknown" and
  unknownAttribution.correlationReason == "ambiguous-evidence" and unknownAttribution.reason == nil)
addon.ledgerCaptureError = nil
end
tracer.Stop()
assert(#tracer.recorder.database.records == 15)
assert(tracer.recorder.database.records[2].event == "TRACE_MARK")
assert(not tracer.recorder.recording)
environment.SlashCmdList.ARTISANLOGBOOKTRACE("export")
assert(tracer.window:IsShown())
environment.SlashCmdList.ARTISANLOGBOOKTRACE("status")
environment.SlashCmdList.ARTISANLOGBOOKTRACE("mark from slash")
environment.SlashCmdList.ARTISANLOGBOOKTRACE("stop")

local function click(text)
  for _, frame in ipairs(frames) do
    if frame.kind == "Button" and frame.text == text then
      frame.scripts.OnClick(frame)
      return
    end
  end
  error("Missing button: " .. text)
end
local ledgerBeforeDiagnostics = tracer.Trace.Serialize(addon.ledger.database)
local repairAnalysisBeforeDiagnostics = addon.lastRecipeRepairAnalysis
click("Diagnostics")
assert(tracer.Trace.Serialize(addon.ledger.database) == ledgerBeforeDiagnostics and
  addon.lastRecipeRepairAnalysis == repairAnalysisBeforeDiagnostics)
do
  local diagnosticText
  for _, frame in ipairs(frames) do
    if frame.kind == "EditBox" and frame.parent and frame.parent.kind == "ScrollFrame" then
      diagnosticText = frame:GetText()
    end
  end
  assert(diagnosticText and diagnosticText:find("captureHealth", 1, true) and
    diagnosticText:find("recipeOutputs", 1, true))
  local savedAPI = environment.ArtisanLogbookAPI
  environment.ArtisanLogbookAPI = nil
  click("Diagnostics")
  local unavailableDiagnostics
  for _, frame in ipairs(frames) do
    if frame.kind == "EditBox" and frame.parent and frame.parent.kind == "ScrollFrame" then
      unavailableDiagnostics = frame:GetText()
    end
  end
  assert(unavailableDiagnostics and unavailableDiagnostics:find("Core diagnostics are unavailable", 1, true))
  environment.ArtisanLogbookAPI = savedAPI
end
click("Export")
click(">")
click("<")
click("Clear Trace")
assert(environment.popup == "ARTISANLOGBOOK_CLEAR_TRACE")
assert(#tracer.recorder.database.records == 15)
environment.StaticPopupDialogs.ARTISANLOGBOOK_CLEAR_TRACE.OnAccept()
assert(#tracer.recorder.database.records == 0)
assert(#addon.ledger.database.crafts == 1)
local textEditBox, scrollFrame
for _, frame in ipairs(frames) do
  if frame.kind == "EditBox" and frame.parent and frame.parent.kind == "ScrollFrame" then textEditBox = frame end
  if frame.kind == "ScrollFrame" then scrollFrame = frame end
end
assert(textEditBox and scrollFrame)
local savedRecords = tracer.recorder.database.records
local exportRecords = {}
for index = 1, 25 do
  exportRecords[index] = { sequence = index, timestamp = 1800000000, elapsed = index,
    event = "TRACE_MARK", payload = "{}" }
end
tracer.recorder.database.records = exportRecords
local function displayedExport()
  return assert(loadstring(textEditBox:GetText()))()
end
environment.SlashCmdList.ARTISANLOGBOOKTRACE("export")
assert(#displayedExport().records == 5 and displayedExport().records[1].sequence == 21)
assert(displayedExport().totalRecords == 25)
click("<")
assert(#displayedExport().records == 10 and displayedExport().records[1].sequence == 11)
click("<")
assert(#displayedExport().records == 10 and displayedExport().records[1].sequence == 1)
click(">")
assert(#displayedExport().records == 10 and displayedExport().records[1].sequence == 11)
click("Export")
assert(#displayedExport().records == 5 and displayedExport().records[1].sequence == 21)
tracer.recorder.database.records = savedRecords
click("Export")
assert(#displayedExport().records == 0)
print("PASS bounded trace export with latest-page default and pagination")
-- Retail multiline EditBoxes size themselves; do not invoke FontString-only methods.
assert(textEditBox.GetStringHeight == false)
assert(textEditBox.scripts.OnTextChanged == nil)
textEditBox:SetText("short export")
textEditBox:SetText(string.rep("long line\n", 100))
click("Start")
click("Clear Trace")
assert(#tracer.recorder.database.records == 1)
click("Stop")
assert(tracer.recorder.database.records[1].sequence == 16)
tracer.window.scripts.OnUpdate(tracer.window, 0.6)
environment.SlashCmdList.ARTISANLOGBOOKTRACE("start")
assert(tracer.recorder.recording)
environment.SlashCmdList.ARTISANLOGBOOKTRACE("mark from slash")
assert(tracer.recorder.database.records[#tracer.recorder.database.records].event == "TRACE_MARK")
environment.SlashCmdList.ARTISANLOGBOOKTRACE("status")
assert(notices[#notices] == "Artisan Logbook Tracer: " .. tracer.GetTraceStatus())
environment.SlashCmdList.ARTISANLOGBOOKTRACE("stop")
assert(not tracer.recorder.recording)
print("PASS Core-only TOC, lifecycle, tracer slash commands and debug UI controls (mocked)")

;(function()
  local database = tracer.recorder.database
  local oldBytes = database.bytes
  database.bytes = 12 * 1024 * 1024 + 1
  tracer.window.scripts.OnUpdate(tracer.window, 0.6)
  local foundStatus
  for _, frame in ipairs(frames) do
    if frame.parent == tracer.window and frame:GetText():find("KiB estimated", 1, true) then
      foundStatus = frame:GetText()
    end
  end
  assert(foundStatus and foundStatus:find("Stopped", 1, true))
  assert(foundStatus:find("Large trace:", 1, true) and not foundStatus:find("FULL", 1, true))
  click("Start")
  assert(database.recordingEnabled and tracer.recorder.recording)
  local count = #database.records
  environment.StaticPopupDialogs.ARTISANLOGBOOK_CLEAR_TRACE.OnAccept()
  assert(#database.records == count and database.recordingEnabled)
  click("Stop")
  assert(not database.recordingEnabled)
  database.bytes = oldBytes + database.bytes - (12 * 1024 * 1024 + 1)
  print("PASS warning-only large trace status and persistent Start/Stop with guarded Clear")
end)()

local function reload(database, afterFile)
  environment.ArtisanLogbookDB = database
  local frameStart = #frames
  local reloaded = load(coreRoot, "ArtisanLogbook_Core", afterFile)
  local frame = frames[frameStart + 1]
  environment.loadedAddOns.ArtisanLogbook_Core = true
  frame.scripts.OnEvent(frame, "ADDON_LOADED", "ArtisanLogbook_Core")
  return reloaded
end

local function loadUI()
  local frameStart = #frames
  environment.loadedAddOns.ArtisanLogbook = true
  local ui = load(uiRoot, "ArtisanLogbook")
  local frame
  for index = frameStart + 1, #frames do
    if frames[index].events.ADDON_LOADED then frame = frames[index] end
  end
  assert(frame, "UI lifecycle listener missing")
  local noticeCount = #notices
  frame.scripts.OnEvent(frame, "ADDON_LOADED", "AnotherAddon")
  assert(#notices == noticeCount)
  frame.scripts.OnEvent(frame, "ADDON_LOADED", "ArtisanLogbook")
  if ui.productionWindow then
    assert(notices[#notices] == "Artisan Logbook: Loaded (version " ..
      (environment.C_AddOns.GetAddOnMetadata("ArtisanLogbook", "Version") or "Unknown") .. ").")
    noticeCount = #notices
    frame.scripts.OnEvent(frame, "ADDON_LOADED", "ArtisanLogbook")
    assert(#notices == noticeCount)
  else
    assert(notices[#notices] == "Artisan Logbook: Compatible Artisan Logbook Core API v1 is required.",
      "Unexpected UI initialization failure: " .. tostring(notices[#notices]))
  end
  return ui
end

-- The always-loaded loader owns slash commands, the minimap button and craft notifications.
-- Its submission hooks are kept apart from Core's single-slot hook fixture.
function environment.LoadTestLoader(settings)
  local savedHooks = environment.hooksecurefunc
  local loaderHooks = {}
  environment.hooksecurefunc = function(_, name, callback) loaderHooks[name] = callback end
  environment.ArtisanLogbookLoaderSettings = settings
  local frameStart = #frames
  local namespace = load(environment.loaderRoot, "ArtisanLogbook_Loader")
  local frame = frames[frameStart + 1]
  frame.scripts.OnEvent(frame, "ADDON_LOADED", "ArtisanLogbook_Loader")
  environment.hooksecurefunc = savedHooks
  namespace.public.RegisterSubmissionHandler = nil
  namespace.frame, namespace.hooks = frame, loaderHooks
  return namespace
end

local maintenance = reload(nil)
maintenance.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 9901)
maintenance.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 1, itemID = 9902, quantity = 1 })
maintenance.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 2, itemID = 9902, quantity = 1 })
local maintenanceDatabase = maintenance.ledger.database
assert(maintenance.window == nil and maintenance.ledger.database.crafts[2].recipeId == nil)
local repairResult = assert(environment.ArtisanLogbookManagement.RepairUnknownRecipes())
assert(repairResult.repairedCount == 1)
assert(maintenance.ledger.database ~= maintenanceDatabase)
assert(environment.ArtisanLogbookDB == maintenance.ledger.database)
assert(maintenance.ledger.database.crafts[2].recipeId == 9901)
assert(maintenance.lastMaintenanceDiagnostic:find("success=true", 1, true))
maintenance.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 3, itemID = 9903, quantity = 1 })
maintenanceDatabase = maintenance.ledger.database
environment.popup = nil
assert(maintenance.ledger.database == maintenanceDatabase)
assert(maintenance.ledger:AddDimension("recipe", 9903, { name = "Recovered recipe" }))
assert(maintenance.ledger:AddDimension("item", 9903, { name = "Recovered recipe" }))
assert(maintenance.ledger:LearnRecipeOutput(9903, 9903))
do
  local previousSettings = environment.ArtisanLogbookUISettings
  if type(environment.ArtisanLogbookUISettings) ~= "table" then environment.ArtisanLogbookUISettings = {} end
  local previousShowUnknown = environment.ArtisanLogbookUISettings.showUnknownCrafts
  environment.ArtisanLogbookUISettings.showUnknownCrafts = true
  local maintenanceUI = loadUI()
  local productionWindow = maintenanceUI.productionWindow
  productionWindow:Show()
  productionWindow:Activate("Logbook")
  local maintenanceHistory = productionWindow.pages.Logbook.history
  local function recoveredRow()
    for _, row in ipairs(maintenanceHistory.items) do
      if row.outputItem and row.outputItem.id == 9903 then return row end
    end
  end
  assert(recoveredRow() and recoveredRow().recipe == nil)
  local liveRepair = assert(environment.ArtisanLogbookManagement.RepairUnknownRecipes())
  assert(liveRepair.repairedCount == 1)
  assert(recoveredRow() and recoveredRow().recipe.id == 9903,
    "visible Logbook did not refresh after recipe repair")
  if previousSettings then environment.ArtisanLogbookUISettings.showUnknownCrafts = previousShowUnknown
  else environment.ArtisanLogbookUISettings = nil end
end
print("PASS confirmed offline recipe repair preview and no-evidence no-write flow")

local function startupDatabase(knownOutput, unknownOutputs, competingRecipe)
  local source = assert(maintenance.Ledger.New(nil, { wall = function() return 1800000000 end }))
  assert(source:CreateSession({ startedAt = 1800000000, characterName = "Startup Crafter",
    realmName = "Startup Realm", capabilities = {} }))
  local operationId = 1
  if knownOutput then
    source:BeginCraft(9910)
    assert(source:RecordResult({ operationID = operationId, itemID = knownOutput, quantity = 2 }))
    operationId = operationId + 1
  end
  if competingRecipe then
    source:BeginCraft(competingRecipe)
    assert(source:RecordResult({ operationID = operationId, itemID = knownOutput, quantity = 1 }))
    operationId = operationId + 1
  end
  for _, output in ipairs(unknownOutputs) do
    source:BeginCraft(nil)
    assert(source:RecordResult({ operationID = operationId, itemID = output, quantity = 3 }))
    operationId = operationId + 1
  end
  return source.database
end

local automaticDatabase = startupDatabase(9920, { 9920, 9921 })
-- Schema 2 always persists the map; start empty so bootstrap must learn from attributed crafts.
automaticDatabase.recipeOutputs = {}
local noticesBeforeAutomatic = #notices
local automatic = reload(automaticDatabase)
assert(automatic.ledger and automatic.ledger.unknownRecipeCount == 1)
assert(automatic.ledger.craftById[2].recipeId == 9910 and
  automatic.ledger.craftById[3].recipeId == nil)
assert(#automatic.ledger.craftIdsByRecipe[9910] == 2 and automatic.ledger.recipeCounts[9910] == 2)
assert(environment.ArtisanLogbookDB == automatic.ledger.database and
  environment.ArtisanLogbookDB ~= automaticDatabase)
assert(automatic.lastMaintenanceDiagnostic:find("automatic unknown=2 repairable=1 repaired=1", 1, true))
assert(automatic.lastRecipeOutputDiagnostic:find("bootstrap learned=1 existing=0 total=1", 1, true))
for index = noticesBeforeAutomatic + 1, #notices do
  assert(notices[index]:find("Automatically repaired", 1, true) == nil)
end
local automaticSeries = automatic.ledger.database.craftSeries
local repairedSeriesCount, unknownSeriesCount = 0, 0
for _, row in ipairs(automaticSeries) do
  if row.recipeId == 9910 then repairedSeriesCount = row.craftCount end
  if row.recipeId == nil then unknownSeriesCount = row.craftCount end
end
assert(repairedSeriesCount == 2 and unknownSeriesCount == 1)
assert(environment.ArtisanLogbookAPI.GetCraft(2).recipe.id == 9910)
print("PASS Core startup repairs unique historical evidence and rebuilds runtime indexes")

local ambiguousDatabase = startupDatabase(9925, { 9925, 9926 }, 9912)
local ambiguousStartup = reload(ambiguousDatabase)
assert(ambiguousStartup.ledger and ambiguousStartup.ledger.unknownRecipeCount == 2)
assert(ambiguousStartup.ledger.craftById[3].recipeId == nil and
  ambiguousStartup.ledger.craftById[4].recipeId == nil)
assert(ambiguousStartup.lastMaintenanceDiagnostic:find("ambiguous=1 insufficient=1", 1, true))
print("PASS Core startup leaves ambiguous and unsupported crafts Unknown")

local noUnknownDatabase = startupDatabase(9922, {})
local noOpDatabaseAtMaintenance
local noUnknown = reload(noUnknownDatabase, function(file, namespace)
  if file == "Core/Management.lua" then
    local automaticRepair = environment.ArtisanLogbookManagement.AutomaticRepairUnknownRecipes
    environment.ArtisanLogbookManagement.AutomaticRepairUnknownRecipes = function()
      noOpDatabaseAtMaintenance = namespace.ledger.database
      return automaticRepair()
    end
  end
end)
assert(noUnknown.ledger.unknownRecipeCount == 0)
assert(noUnknown.ledger.database == noOpDatabaseAtMaintenance)
assert(environment.ArtisanLogbookDB == noUnknown.ledger.database)
print("PASS Core startup skips repair without retained Unknown crafts")

local unsupportedDatabase = startupDatabase(nil, { 9923 })
local unsupportedOriginalCraft = unsupportedDatabase.crafts[1]
local unsupportedAtMaintenance
local unsupported = reload(unsupportedDatabase, function(file, namespace)
  if file == "Core/Management.lua" then
    local automaticRepair = environment.ArtisanLogbookManagement.AutomaticRepairUnknownRecipes
    environment.ArtisanLogbookManagement.AutomaticRepairUnknownRecipes = function()
      unsupportedAtMaintenance = namespace.ledger.database
      return automaticRepair()
    end
  end
end)
assert(unsupported.ledger and unsupported.ledger.unknownRecipeCount == 1)
assert(unsupported.ledger.database == unsupportedAtMaintenance)
assert(environment.ArtisanLogbookDB == unsupported.ledger.database)
assert(unsupported.ledger.database.crafts[1].recipeId == nil and
  unsupportedOriginalCraft.recipeId == nil)
assert(unsupported.lastMaintenanceDiagnostic:find("automatic unknown=1 repairable=0", 1, true))
unsupported.ledger:BeginCraft(9911)
assert(unsupported.ledger:RecordResult({ operationID = 2, itemID = 9923, quantity = 1 }))
assert(unsupported.ledger.unknownRecipeCount == 0)
assert(unsupported.ledger.craftById[1].recipeId == 9911)
assert(unsupported.lastRecipeOutputDiagnostic:find("targeted-repair", 1, true) == nil)
assert(unsupported.lastMaintenanceDiagnostic:find("targeted unknown=1 repairable=1 repaired=1", 1, true))
local improved = reload(unsupported.ledger.database)
assert(improved.ledger.unknownRecipeCount == 0 and improved.ledger.craftById[1].recipeId == 9911)
assert(environment.ArtisanLogbookDB == improved.ledger.database)
print("PASS startup leaves unsupported Unknowns and repairs them after evidence improves")

local failureDatabase = startupDatabase(9924, { 9924 })
local failureDatabaseAtRepair
local failingAutomatic = reload(failureDatabase, function(file, namespace)
  if file == "Storage/Ledger.lua" then
    namespace.Ledger.RepairUnknownRecipes = function(ledger)
      failureDatabaseAtRepair = ledger.database
      error("injected automatic repair failure")
    end
  end
end)
assert(failingAutomatic.ledger and failingAutomatic.ledger.unknownRecipeCount == 1)
assert(failingAutomatic.ledger.database == failureDatabaseAtRepair and
  environment.ArtisanLogbookDB == failureDatabaseAtRepair)
assert(failingAutomatic.ledger.database.crafts[2].recipeId == nil)
assert(failingAutomatic.lastMaintenanceDiagnostic:find("automatic success=false error=", 1, true))
assert(failingAutomatic.recorder == nil and environment.ArtisanLogbookTraceDB == tracer.recorder.database)
print("PASS automatic repair failure leaves Core and original loaded ledger available")

do
  local previousSchematic = environment.C_TradeSkillUI.GetRecipeSchematic
  local previousQualities = environment.C_TradeSkillUI.GetRecipeQualityItemIDs
  local previousIds = environment.C_TradeSkillUI.GetAllRecipeIDs
  local previousReady = environment.C_TradeSkillUI.IsTradeSkillReady
  local previousChanging = environment.C_TradeSkillUI.IsDataSourceChanging
  local previousInfo = environment.C_TradeSkillUI.GetRecipeInfo
  local function candidateDatabase(recipes, outputs)
    local database = startupDatabase(nil, outputs or { 243807 })
    local name = "Gleeful Glamour - Lightforged Draenei"
    for _, item in pairs(database.dimensions.items) do item.name = name end
    local source = assert(maintenance.Ledger.New(database))
    for _, recipeId in ipairs(recipes or { 1236472 }) do
      source:AddDimension("recipe", recipeId, { name = name })
    end
    return source.database
  end
  local queries = 0
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId, isRecraft)
    queries = queries + 1
    assert(recipeId == 1236472 and isRecraft == false)
    return nil
  end
  local noticeCount = #notices
  local unavailableCore = reload(candidateDatabase())
  assert(unavailableCore.ledger.unknownRecipeCount == 1)
  assert(unavailableCore.ledger.recipeOutputCount == 0)
  assert(queries == 1 and #notices == noticeCount)
  assert(environment.ArtisanLogbookAPI.GetCraft(1).recipe == nil)

  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId, isRecraft)
    queries = queries + 1
    assert(recipeId == 1236472 and isRecraft == false)
    return { recipeID = recipeId, outputItemID = 243807 }
  end
  local confirmed = reload(candidateDatabase())
  assert(queries == 2 and #notices == noticeCount)
  assert(confirmed.ledger.unknownRecipeCount == 0)
  assert(confirmed.ledger.database.recipeOutputs[1236472][243807])
  assert(confirmed.ledger.craftById[1].recipeId == 1236472)
  assert(confirmed.ledger.craftById[1].requestId == nil)
  assert(confirmed.ledger.database.schemaVersion == 5)
  local reloadedKnowledge = reload(confirmed.ledger.database)
  assert(queries == 2 and reloadedKnowledge.ledger.database.recipeOutputs[1236472][243807])
  print("PASS candidate confirmation, silence, schema v1 and durable reload")

  queries = 0
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    queries = queries + 1
    return { recipeID = recipeId, outputItemID = 999999 }
  end
  local disproved = reload(candidateDatabase())
  assert(disproved.ledger.unknownRecipeCount == 1 and disproved.ledger.recipeOutputCount == 0)
  assert(disproved.lastRecoverySummary.unconfirmedCount == 1)
  assert(disproved.ledger.dimensionRows.item[999999] == nil)
  local noCandidate = reload(candidateDatabase({}))
  local differentName = candidateDatabase()
  differentName.dimensions.recipes[1236472].name = "gleeful glamour - lightforged draenei"
  reload(differentName)
  local knownMapping = candidateDatabase()
  knownMapping.recipeOutputs[1236472] = { [243807] = true }
  local known = reload(knownMapping)
  assert(known.ledger.unknownRecipeCount == 0)
  assert(noCandidate.ledger.unknownRecipeCount == 1 and queries == 1)
  print("PASS disproved, absent and nonexact candidates; known mappings skip discovery queries")

  local results = { [1236472] = 243807, [1236473] = 999999 }
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    queries = queries + 1
    return { recipeID = recipeId, outputItemID = results[recipeId] }
  end
  local single = reload(candidateDatabase({ 1236472, 1236473 }))
  assert(single.ledger.craftById[1].recipeId == 1236472)
  assert(single.ledger.database.recipeOutputs[1236473] == nil)
  assert(single.lastRecoverySummary.candidateCount == 2 and single.lastRecoverySummary.verifiedCount == 1)
  results[1236473] = 243807
  local shared = reload(candidateDatabase({ 1236472, 1236473 }))
  assert(shared.ledger.recipeOutputCount == 2 and shared.ledger.unknownRecipeCount == 1)
  assert(shared.ledger:AnalyzeUnknownRecipeRepair().ambiguousCount == 1)
  assert(shared.lastRecoverySummary.verifiedCount == 2)
  print("PASS all name candidates verified before shared-output ambiguity is evaluated")

  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = function(recipeId)
    assert(recipeId == 1236472)
    return { 243807, 243808, 243808, 0, -1 }
  end
  local targetedCalls = 0
  local multiple = reload(candidateDatabase(nil, { 243807, 243808 }), function(file)
    if file == "Core/Management.lua" then
      local original = environment.ArtisanLogbookManagement.RepairUnknownRecipesForOutputs
      environment.ArtisanLogbookManagement.RepairUnknownRecipesForOutputs = function(filter)
        targetedCalls = targetedCalls + 1
        assert(filter[243807] and filter[243808])
        return original(filter)
      end
    end
  end)
  assert(multiple.ledger.recipeOutputCount == 2 and multiple.ledger.unknownRecipeCount == 0)
  assert(targetedCalls == 1)
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = previousQualities
  print("PASS multiple authoritative outputs deduplicate and use one staged targeted repair")

  queries = 0
  environment.C_TradeSkillUI.GetRecipeSchematic = function()
    queries = queries + 1
    error("metadata unavailable")
  end
  local manual = reload(candidateDatabase())
  local beforeManual = tracer.Trace.Serialize(manual.ledger.database)
  queries = 0
  local analysis = assert(environment.ArtisanLogbookManagement.AnalyzeUnknownRecipeRepair())
  assert(queries == 0)
  assert(analysis.repairableCount == 0 and analysis.insufficientEvidenceCount == 1)
  assert(tracer.Trace.Serialize(manual.ledger.database) == beforeManual)
  assert(manual.recorder == nil and not manual.ledgerError and #notices == noticeCount)
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId, isRecraft)
    queries = queries + 1
    assert(recipeId == 1236472 and isRecraft == false)
    return { recipeID = recipeId, outputItemID = 243807 }
  end
  local discovery = assert(environment.ArtisanLogbookManagement.DiscoverRecipeOutputs())
  assert(queries == 1 and discovery.candidateCount == 1 and discovery.verifiedCount == 1 and
    discovery.learnedCount == 1)
  assert(manual.ledger.database.recipeOutputs[1236472][243807])
  assert(manual.ledger.craftById[1].recipeId == nil and manual.ledger.unknownRecipeCount == 1)
  analysis = assert(environment.ArtisanLogbookManagement.AnalyzeUnknownRecipeRepair())
  assert(analysis.repairableCount == 1 and manual.ledger.craftById[1].recipeId == nil)
  print("PASS Core repair analysis is read-only and Tracer-independent")

  noticeCount = #notices
  local metadataReady = false
  local queriesByRecipe = {}
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    queriesByRecipe[recipeId] = (queriesByRecipe[recipeId] or 0) + 1
    if metadataReady then return { recipeID = recipeId, outputItemID = results[recipeId] } end
  end
  environment.C_TradeSkillUI.GetRecipeInfo = function(recipeId) return { recipeID = recipeId } end
  local eventsCore = reload(candidateDatabase())
  local currentIds = { 7654321 }
  environment.C_TradeSkillUI.GetAllRecipeIDs = function() return currentIds end
  environment.C_TradeSkillUI.IsTradeSkillReady = function() return true end
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
  eventsCore.HandleRetailEvent("TRADE_SKILL_SHOW")
  eventsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  for index = 1, 20 do
    eventsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
    eventsCore.HandleRetailEvent("TRADE_SKILL_SHOW")
    eventsCore.HandleRetailEvent("CRAFTING_DETAILS_UPDATE")
  end
  assert(queriesByRecipe[1236472] == 1 and queriesByRecipe[7654321] == 2)
  assert(eventsCore.ledger.unknownRecipeCount == 1)
  eventsCore.HandleRetailEvent("TRADE_SKILL_CLOSE")
  currentIds = { 1236472, 1236472 }
  metadataReady = true
  environment.C_TradeSkillUI.IsTradeSkillReady = function() return false end
  eventsCore.HandleRetailEvent("TRADE_SKILL_SHOW")
  assert(queriesByRecipe[1236472] == 1)
  environment.C_TradeSkillUI.IsTradeSkillReady = function() return true end
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return true end
  eventsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(queriesByRecipe[1236472] == 1)
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
  eventsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(queriesByRecipe[1236472] == 2 and eventsCore.ledger.craftById[1].recipeId == 1236472)
  eventsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(queriesByRecipe[1236472] == 2 and #notices == noticeCount)
  assert(not eventsCore.ledgerCaptureError and not eventsCore.adapter.capabilities.captureError)
  metadataReady = false
  local changingCore = reload(candidateDatabase())
  changingCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(changingCore.ledger.unknownRecipeCount == 1 and queriesByRecipe[1236472] == 4)
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return true end
  changingCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  metadataReady = true
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
  changingCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(changingCore.ledger.unknownRecipeCount == 0 and queriesByRecipe[1236472] == 5)
  environment.C_TradeSkillUI.GetAllRecipeIDs = function() return nil end
  changingCore.HandleRetailEvent("TRADE_SKILL_SHOW")
  changingCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
  assert(queriesByRecipe[1236472] == 5)
  environment.C_TradeSkillUI.GetAllRecipeIDs = previousIds
  environment.C_TradeSkillUI.IsTradeSkillReady = previousReady
  environment.C_TradeSkillUI.IsDataSourceChanging = previousChanging
  environment.C_TradeSkillUI.GetRecipeInfo = previousInfo
  print("PASS profession-scoped ready events heal without reload; duplicate and irrelevant events stop querying")

  environment.C_TradeSkillUI.GetRecipeSchematic = nil
  local absentApi = reload(candidateDatabase())
  assert(absentApi.ledger.unknownRecipeCount == 1 and absentApi.lastRecoverySummary.unavailableCount == 1)
  assert(absentApi.recorder == nil and environment.ArtisanLogbookAPI.GetCraft(1))
  local previousSecret, previousAccessible = environment.issecretvalue, environment.canaccesstable
  environment.issecretvalue = function(value) return value == 243807 end
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    return { recipeID = recipeId, outputItemID = 243807 }
  end
  local secret = reload(candidateDatabase())
  assert(secret.ledger.unknownRecipeCount == 1 and secret.ledger.recipeOutputCount == 0)
  environment.issecretvalue = previousSecret
  local forbidden = setmetatable({}, { __index = function() error("forbidden access") end })
  environment.canaccesstable = function(value) return value ~= forbidden end
  environment.C_TradeSkillUI.GetRecipeSchematic = function() return forbidden end
  local inaccessible = reload(candidateDatabase())
  assert(inaccessible.ledger.unknownRecipeCount == 1 and inaccessible.ledger.recipeOutputCount == 0)
  environment.canaccesstable = previousAccessible
  environment.C_TradeSkillUI.GetRecipeSchematic = function() return { recipeID = 7654321, outputItemID = 243807 } end
  local wrongIdentity = reload(candidateDatabase())
  assert(wrongIdentity.ledger.unknownRecipeCount == 1 and wrongIdentity.ledger.recipeOutputCount == 0)
  assert(#notices == noticeCount)
  print("PASS secret, inaccessible and mismatched metadata cannot become durable evidence")

  local large = assert(maintenance.Ledger.New(startupDatabase(9920, {}), {
    wall = function() return 1800000000 end,
  }))
  assert(large:CreateSession({ startedAt = 1800000000, characterName = "Startup Crafter",
    realmName = "Startup Realm", capabilities = {} }))
  for recipeId = 2000000, 2001999 do large:AddDimension("recipe", recipeId, { name = "Unrelated " .. recipeId }) end
  for operationId = 2, 2000 do
    large:BeginCraft(9910)
    assert(large:RecordResult({ operationID = operationId, itemID = 9920, quantity = 1 }))
  end
  for index = 1, 14 do
    local outputId = 3000000 + index
    large:BeginCraft(nil)
    assert(large:RecordResult({ operationID = 2000 + index, itemID = outputId, quantity = 2 }))
    large:AddDimension("item", outputId, { name = "Missing " .. index })
    if index <= 9 then large:AddDimension("recipe", 4000000 + index, { name = "Missing " .. index }) end
  end
  local candidateQueries, enumerationQueries, infoQueries = 0, 0, 0
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    candidateQueries = candidateQueries + 1
    assert(recipeId > 4000000 and recipeId <= 4000009)
    if recipeId <= 4000003 then return { recipeID = recipeId, outputItemID = recipeId - 1000000 } end
  end
  environment.C_TradeSkillUI.GetAllRecipeIDs = function() enumerationQueries = enumerationQueries + 1; return {} end
  environment.C_TradeSkillUI.GetRecipeInfo = function() infoQueries = infoQueries + 1 end
  local started = os.clock()
  local bounded = reload(large.database)
  assert(candidateQueries == 9 and enumerationQueries == 0 and infoQueries == 0)
  assert(bounded.lastRecoverySummary.candidateCount == 9 and bounded.lastRecoverySummary.verifiedCount == 3)
  assert(bounded.ledger.unknownRecipeCount == 11 and bounded.ledger.recipeOutputCount == 4)
  assert(bounded.ledger.database.schemaVersion == 5 and #notices == noticeCount)
  print(string.format("PASS bounded startup: 2010 recipe dimensions, 2000 good crafts, 14 Unknowns, 9 queries (%.3fs mocked full load)", os.clock() - started))
  environment.C_TradeSkillUI.GetRecipeSchematic = previousSchematic
  environment.C_TradeSkillUI.GetAllRecipeIDs = previousIds
  environment.C_TradeSkillUI.GetRecipeInfo = previousInfo
end

local saved = addon.ledger.database
local reloaded = reload(saved)
assert(reloaded.ledger and reloaded.recorder == nil)
assert(#reloaded.ledger.database.dimensions.sessions == 2)
assert(#reloaded.ledger.database.dimensions.realms == 1)
assert(#reloaded.ledger.database.dimensions.characters == 1)
reloaded.HandleRetailEvent("UNIT_SPELLCAST_SUCCEEDED", "player", "Cast-Test", 999)
reloaded.HandleRetailEvent("CRAFTING_DETAILS_UPDATE")
assert(#reloaded.ledger.database.crafts == 1)
reloaded.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 456)
reloaded.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 1, quantity = 1 })
assert(#reloaded.ledger.database.crafts == 2 and reloaded.ledger.database.crafts[2].id == 2)
assert(#saved.crafts == 1)

local invalid = { schemaVersion = 999, marker = "preserved" }
assert(reload(invalid).ledger == nil and environment.ArtisanLogbookDB == invalid)
for version = 0, 5 do
  local experimental = { schemaVersion = version, marker = "experimental" }
  local rejected = reload(experimental)
  assert(rejected.ledger == nil and environment.ArtisanLogbookDB == experimental)
  assert(experimental.schemaVersion == version and experimental.marker == "experimental")
  assert(rejected.ledgerError:find("unsupported", 1, true))
end
local missing, missingReason = environment.ArtisanLogbookAPI.GetCrafts()
assert(missing == nil and missingReason == "not-ready")
assert(invalid.marker == "preserved")
local conflicting = reloaded.ledger.database
environment.GetRealmName = function() return "Conflicting Display Name" end
local refused = reload(conflicting)
assert(refused.ledger == nil and refused.ledgerError:find("conflicting", 1, true))
assert(environment.ArtisanLogbookDB == conflicting and #conflicting.dimensions.sessions == 2)

environment.GetCurrentRegion = function() error("unavailable") end
environment.GetRealmID = nil
local unknown = reload(nil)
assert(unknown.ledger)
local realm = unknown.ledger.database.dimensions.realms[1]
assert(realm.regionId == nil and realm.gameRealmId == nil and realm.identityScope == "session")
local batchPayloads = {}
environment.ArtisanLogbookAPI.RegisterCallback("CRAFT_COMMITTED", function(craft)
  batchPayloads[#batchPayloads + 1] = craft
end)
print("PASS passive ledger capture, reload, identity fallback, and SavedVariables failure safety")

hooks.CraftRecipe(456, 2, {
  { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 101 } },
}, nil, nil, true)
assert(unknown.recorder == nil and #unknown.ledger.database.requests == 1)
unknown.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 1, itemID = 900000, quantity = 1,
  concentrationSpent = 80, resourcesReturned = { { reagent = { itemID = 101 }, quantity = 1 } } })
unknown.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 2, itemID = 900000, quantity = 1,
  concentrationSpent = 80, resourcesReturned = {} })
assert(#unknown.ledger.database.crafts == 2 and #unknown.ledger.database.reagents == 2)
assert(unknown.ledger.database.crafts[1].requestId == unknown.ledger.database.crafts[2].requestId)
assert(unknown.ledger.database.requests[1].concentrationCost == 81)
assert(unknown.ledger.database.reagents[1].allocatedQuantity == 2)
assert(unknown.ledger.database.reagents[1].quality == 2)
assert(unknown.ledger.database.reagents[1].returnedQuantity == 1)
assert(#batchPayloads == 2 and batchPayloads[1].request.id == batchPayloads[2].request.id)
assert(batchPayloads[1].reagents[1].item.id == 101 and batchPayloads[1].reagents[1].returnedQuantity == 1)
assert(batchPayloads[2].reagents[1].returnedQuantity == 0)
local daily = environment.ArtisanLogbookAPI.GetCraftSeries().series
assert(#daily == 1 and daily[1].craftCount == 2)
assert(daily[1].concentrationSpent == 160 and daily[1].concentrationSpentObservedCount == 2)
assert(batchPayloads[1].realm.identityScope == "session")
batchPayloads[1].request.allocations[1].allocatedQuantity = 999
assert(batchPayloads[2].request.allocations[1].allocatedQuantity == 2)
print("PASS passive personal request capture and shared batch allocation")

hooks.CraftRecipe(456, 3, {
  { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 101 } },
}, nil, nil, true)
local partialRequest = unknown.ledger.database.requests[2]
unknown.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 3, itemID = 900000, quantity = 1, concentrationSpent = 80 })
unknown.HandleRetailEvent("UNIT_SPELLCAST_FAILED", "player", "Cast-Unrelated", 999)
unknown.HandleRetailEvent("UNIT_SPELLCAST_FAILED_QUIET", "player", "Cast-Unrelated", 999)
unknown.HandleRetailEvent("UNIT_SPELLCAST_INTERRUPTED", "player", "Cast-Unrelated", 999)
unknown.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
  { operationID = 4, itemID = 900000, quantity = 1, concentrationSpent = 80 })
assert(unknown.ledger.database.crafts[4].requestId == partialRequest.id)
unknown.HandleRetailEvent("UNIT_SPELLCAST_FAILED", "player", "Cast-Queued", 456)
unknown.HandleRetailEvent("UPDATE_TRADESKILL_CAST_STOPPED", false)
assert(#unknown.ledger.database.crafts == 4 and unknown.ledger.pendingRequest ~= nil)
unknown.HandleRetailEvent("TRADE_SKILL_CLOSE")
assert(unknown.ledger.pendingRequest == nil and #unknown.ledger.database.crafts == 4)
assert(partialRequest.requestedCount == 3 and unknown.ledger.database.crafts[3].requestId == partialRequest.id)

local durableDatabase = unknown.ledger.database
tracer.Start()
tracer.Mark("stored")
assert(notices[#notices] == "Artisan Logbook Tracer: Marker: stored")
tracer.Stop()
assert(tracer.recorder:Clear())
assert(unknown.ledger.database == durableDatabase and #durableDatabase.crafts == 4)
print("PASS unrelated spell failures, partial batch and independent Tracer clear")

do
  local frameStart = #frames
  local late = reload(nil)
  local lifecycleFrame = frames[frameStart + 1]
  local session = late.ledger.dimensionRows.session[late.ledger.currentSessionId]
  local fallbackRealm = session.realmDimensionId
  assert(late.ledger.dimensionRows.realm[fallbackRealm].identityScope == "session")
  -- Still unreadable at login: the fallback stays and the next world entry retries.
  lifecycleFrame.scripts.OnEvent(lifecycleFrame, "PLAYER_LOGIN")
  assert(session.realmDimensionId == fallbackRealm and lifecycleFrame.events.PLAYER_ENTERING_WORLD)
  environment.GetCurrentRegion = function() return 3 end
  environment.GetRealmID = function() return 12 end
  lifecycleFrame.scripts.OnEvent(lifecycleFrame, "PLAYER_ENTERING_WORLD")
  local realm = late.ledger.dimensionRows.realm[session.realmDimensionId]
  assert(realm.identityScope == "runtime" and realm.gameRealmId == 12 and realm.regionId == 3)
  assert(not late.ledger.dimensionRows.realm[fallbackRealm])
  assert(not lifecycleFrame.events.PLAYER_LOGIN and not lifecycleFrame.events.PLAYER_ENTERING_WORLD)
  environment.GetCurrentRegion = function() error("unavailable") end
  environment.GetRealmID = nil
end
print("PASS a fallback session identity is resolved once the realm is readable after login")

environment.GetCurrentRegion = function() return 3 end
environment.GetRealmID = function() return 12 end
environment.GetRealmName = function() return "TestRealm" end
environment.GetProfessions = function() return 1, 2 end
environment.GetProfessionInfo = function(index)
  return index == 1 and "Enchanting" or "Alchemy", nil, nil, nil, nil, nil,
    index == 1 and 333 or 171
end
local uiCore = reload(nil)
local uiLedger = uiCore.ledger
environment.testLoader = environment.LoadTestLoader(nil)
local savedAPI = environment.ArtisanLogbookAPI
environment.ArtisanLogbookAPI = nil
assert(not loadUI().productionWindow)
environment.ArtisanLogbookAPI = { GetVersion = function() return 2 end }
local incompatible = loadUI()
assert(not incompatible.productionWindow)
environment.ArtisanLogbookAPI = savedAPI
local savedManagement = environment.ArtisanLogbookManagement
environment.ArtisanLogbookManagement = nil
assert(not loadUI().productionWindow)
environment.ArtisanLogbookManagement = savedManagement
environment.ArtisanLogbookDB = nil
environment.ArtisanLogbookTraceDB = nil
local uiAddon = loadUI()
assert(not uiAddon.ledger and not uiAddon.recorder and not uiAddon.Ledger and not uiAddon.Trace)
local uiWindow = uiAddon.productionWindow
local UI = uiAddon.UI
do
  local management = environment.ArtisanLogbookManagement
  local database = uiCore.ledger.database
  local beforeAnalysis = tracer.Trace.Serialize(database)
  local actualAnalysis = assert(management.AnalyzeUnknownRecipeRepair())
  assert(tracer.Trace.Serialize(database) == beforeAnalysis and actualAnalysis.repairableCount == 0)

  local originalAnalyze = management.AnalyzeUnknownRecipeRepair
  local originalDiscover = management.DiscoverRecipeOutputs
  local originalRepair = management.RepairUnknownRecipes
  local originalPurge = management.PurgeLogbookDB
  local analysis = { unattributedCount = 3, repairableCount = 1, ambiguousCount = 1,
    insufficientEvidenceCount = 1, missingOutputCount = 0 }
  local analysisCalls, discoveryCalls, repairCalls, purgeCalls = 0, 0, 0, 0
  management.AnalyzeUnknownRecipeRepair = function()
    analysisCalls = analysisCalls + 1
    return analysis
  end
  management.DiscoverRecipeOutputs = function()
    discoveryCalls = discoveryCalls + 1
    return { candidateCount = 2, verifiedCount = 1, learnedCount = 1 }
  end
  management.RepairUnknownRecipes = function()
    repairCalls = repairCalls + 1
    return nil, "injected repair failure"
  end
  management.PurgeLogbookDB = function()
    purgeCalls = purgeCalls + 1
    return nil, "injected purge failure"
  end
  local function clickSettings(text)
    for _, frame in ipairs(frames) do
      if frame.parent == uiWindow.pages.Settings and frame.kind == "Button" and frame.text == text then
        frame.scripts.OnClick(frame)
        return
      end
    end
    error("Missing Settings button: " .. text)
  end
  uiWindow:Show()
  uiWindow:Activate("Settings")
  clickSettings("Analyze unknown recipes")
  assert(analysisCalls == 1 and uiWindow.pages.Settings:IsShown())
  local repairButton
  for _, frame in ipairs(frames) do
    if frame.parent == uiWindow.pages.Settings and frame.kind == "Button" and
        frame.text == "Repair unique matches" then repairButton = frame end
  end
  assert(repairButton and repairButton:IsShown())
  local analysisText
  for _, frame in ipairs(frames) do
    if frame.parent == uiWindow.pages.Settings and
        frame:GetText():find("Unattributed crafts:", 1, true) then analysisText = frame:GetText() end
  end
  assert(analysisText and analysisText:find("Uniquely repairable: 1", 1, true) and
    analysisText:find("Ambiguous: 1", 1, true) and
    analysisText:find("Insufficient evidence: 1", 1, true))
  clickSettings("Discover recipe outputs")
  assert(discoveryCalls == 1 and analysisCalls == 2)
  local discoveryText
  for _, frame in ipairs(frames) do
    if frame.parent == uiWindow.pages.Settings and
        frame:GetText():find("Discovery: 2 candidate", 1, true) then discoveryText = frame:GetText() end
  end
  assert(discoveryText and discoveryText:find("Uniquely repairable: 1", 1, true))
  management.DiscoverRecipeOutputs = function()
    discoveryCalls = discoveryCalls + 1
    return nil, "injected discovery failure"
  end
  clickSettings("Discover recipe outputs")
  local discoveryFailure
  for _, frame in ipairs(frames) do
    if frame.parent == uiWindow.pages.Settings and
        frame:GetText():find("injected discovery failure", 1, true) then
      discoveryFailure = frame:GetText()
    end
  end
  assert(discoveryCalls == 2 and analysisCalls == 2 and discoveryFailure)
  management.DiscoverRecipeOutputs = function()
    discoveryCalls = discoveryCalls + 1
    return { candidateCount = 2, verifiedCount = 1, learnedCount = 1 }
  end
  clickSettings("Analyze unknown recipes")
  clickSettings("Repair unique matches")
  assert(environment.popup == "ARTISANLOGBOOK_REPAIR_UNKNOWN_RECIPES" and repairCalls == 0)
  environment.popup = nil
  analysis.repairableCount = 0
  clickSettings("Analyze unknown recipes")
  clickSettings("Repair unique matches")
  assert(environment.popup == nil and repairCalls == 0)
  analysis.repairableCount = 1
  clickSettings("Analyze unknown recipes")
  local beforeFailedRepair = tracer.Trace.Serialize(database)
  clickSettings("Repair unique matches")
  environment.StaticPopupDialogs.ARTISANLOGBOOK_REPAIR_UNKNOWN_RECIPES.OnAccept()
  assert(repairCalls == 1 and tracer.Trace.Serialize(database) == beforeFailedRepair)
  assert(notices[#notices]:find("injected repair failure", 1, true))
  management.RepairUnknownRecipes = function()
    repairCalls = repairCalls + 1
    management.OnUnknownRecipesRepaired(1)
    return { repairedCount = 1 }
  end
  click("Repair unique matches")
  local revisionBeforeRepair = uiWindow.pages.Settings.revision
  environment.StaticPopupDialogs.ARTISANLOGBOOK_REPAIR_UNKNOWN_RECIPES.OnAccept()
  assert(repairCalls == 2 and uiWindow.pages.Settings.revision > revisionBeforeRepair)
  assert(notices[#notices]:find("1 craft", 1, true))

  local traceDatabase = tracer.recorder.database
  local traceCount = #traceDatabase.records
  clickSettings("Purge Logbook DB")
  assert(environment.popup == "ARTISANLOGBOOK_PURGE_LOGBOOK" and purgeCalls == 0)
  environment.popup = nil
  local beforeFailedPurge = tracer.Trace.Serialize(database)
  environment.StaticPopupDialogs.ARTISANLOGBOOK_PURGE_LOGBOOK.OnAccept()
  assert(purgeCalls == 1 and tracer.Trace.Serialize(database) == beforeFailedPurge)
  assert(notices[#notices]:find("injected purge failure", 1, true))
  management.PurgeLogbookDB = function()
    purgeCalls = purgeCalls + 1
    management.OnLogbookPurged()
    return true
  end
  local revisionBeforePurge = uiWindow.pages.Settings.revision
  environment.StaticPopupDialogs.ARTISANLOGBOOK_PURGE_LOGBOOK.OnAccept()
  assert(purgeCalls == 2 and uiWindow.pages.Settings.revision > revisionBeforePurge)
  assert(notices[#notices]:find("Logbook database purged.", 1, true))
  local resetAnalysis = false
  for _, frame in ipairs(frames) do
    if frame.parent == uiWindow.pages.Settings and
        frame:GetText() == "Analyze unknown recipes to inspect retained crafts." then
      resetAnalysis = true
    end
  end
  assert(not repairButton:IsShown() and resetAnalysis)
  assert(tracer.recorder.database == traceDatabase and #traceDatabase.records == traceCount)

  management.AnalyzeUnknownRecipeRepair = originalAnalyze
  management.DiscoverRecipeOutputs = originalDiscover
  management.RepairUnknownRecipes = originalRepair
  management.PurgeLogbookDB = originalPurge
  uiWindow:Activate("Overview")
  uiWindow:Hide()
end
local paperProbe = environment.CreateFrame("Frame", nil, environment.UIParent)
environment.ArtisanLogbookUISettings.hideUnknownCrafts = nil
environment.ArtisanLogbookUISettings.showUnknownCrafts = nil
environment.ArtisanLogbookUISettings.showHiddenRecipesInLogbook = nil
local paperSurface = UI.Surface(paperProbe, true)
assert(paperSurface.color[4] == 1 and paperSurface.allPoints == paperProbe)
assert(paperSurface.grain.allPoints == paperProbe)
assert(paperSurface.grain.texture == "Interface\\AchievementFrame\\UI-Achievement-Parchment-Horizontal")
assert(paperSurface.grain.alpha == .16)
assert(UI.Number(34766) == "34.8k" and UI.Number(1200000) == "1.2M")
assert(UI.Number(0) == "0" and UI.Number(nil) == "-" and UI.Number(34766, true) == "34766")
assert(UI.Number(999999) == "1M" and UI.Number(999999999) == "1B")
assert(UI.Amount(34766, false) == "34.8k" and UI.Amount(34766, true) == "34.8k")
assert(UI.Amount(260, false) == "260" and UI.Amount(0, false) == "-" and UI.Amount(0, true) == "0")
assert(UI.AmountTooltip(260, false):find("total may be higher", 1, true))
assert(UI.AmountTooltip(260, true) == "260")
assert(not UI.IsRecipeHidden(501))
assert(UI.CraftVisibilityOptions().showUnknownRecipes == false and
  UI.CraftVisibilityOptions().showHiddenRecipes == false)
assert(not UI.VisibleCraft({}))
assert(UI.VisibleCraft({ recipe = { id = 501 } }))
environment.ArtisanLogbookUISettings.showUnknownCrafts = nil
environment.ArtisanLogbookUISettings.hideUnknownCrafts = false
assert(UI.CraftVisibilityOptions().showUnknownRecipes == true and
  environment.ArtisanLogbookUISettings.hideUnknownCrafts == nil)
environment.ArtisanLogbookUISettings.showUnknownCrafts = nil
environment.ArtisanLogbookUISettings.hideUnknownCrafts = true
assert(UI.CraftVisibilityOptions().showUnknownRecipes == false and
  environment.ArtisanLogbookUISettings.hideUnknownCrafts == nil)
UI.SetCraftVisibilityOptions({ showUnknownRecipes = false, showHiddenRecipes = false })
assert(not UI.SetRecipeHidden(0, true) and not UI.SetRecipeHidden(0 / 0, true))
assert(not UI.SetRecipeHidden(math.huge, true) and not UI.SetRecipeHidden(501, "true"))
local hiddenProbe = UI.HiddenRecipeCheckbox(paperProbe, 0, 0, true)
hiddenProbe:SetRecipe(501)
assert(UI.SetRecipeHidden(501, true) and hiddenProbe:GetChecked())
assert(environment.ArtisanLogbookUISettings.hiddenRecipes[501])
assert(not UI.VisibleRecipe({ recipe = { id = 501 } }) and not UI.VisibleRecipe({}))
assert(not UI.VisibleCraft({ recipe = { id = 501 } }) and not UI.VisibleCraft({}))
UI.SetCraftVisibilityOptions({ showUnknownRecipes = true, showHiddenRecipes = false })
assert(UI.VisibleCraft({}) and not UI.VisibleCraft({ recipe = { id = 501 } }))
UI.SetCraftVisibilityOptions({ showUnknownRecipes = false, showHiddenRecipes = true })
assert(not UI.VisibleCraft({}) and UI.VisibleCraft({ recipe = { id = 501 } }, true))
UI.SetCraftVisibilityOptions({ showUnknownRecipes = false, showHiddenRecipes = false })
hiddenProbe:SetChecked(false); hiddenProbe.scripts.OnClick(hiddenProbe)
assert(not UI.IsRecipeHidden(501) and environment.ArtisanLogbookUISettings.hiddenRecipes[501] == nil)
local professionSummary = UI.ProductionSummary(paperProbe, 732, 0, function() end, true)
local professionSeries = {
  { craftCount = 55, profession = { skillLineId = 171, name = "Alchemy" },
    recipe = { id = 501, name = "Potion" }, outputQuantity = 300, outputQuantityObservedCount = 55 },
  { craftCount = 47, profession = { skillLineId = 197, name = "Tailoring" },
    recipe = { id = 502, name = "Cloth" }, outputQuantity = 124, outputQuantityObservedCount = 47 },
}
professionSummary:Render(professionSeries, {})
assert(professionSummary.tiles[1].value.text == "Alchemy: 55\nTailoring: 47")
assert(professionSummary.tiles[2].title.text == "Output")
assert(professionSummary.tiles[2].value.text == "Alchemy: 300\nTailoring: 124")
assert(professionSummary.tiles[1].value:GetStringHeight() <= professionSummary.tiles[1].value:GetHeight())
assert(-professionSummary.tiles[2].value.y + professionSummary.tiles[2].value:GetHeight() <= professionSummary:GetHeight())
professionSummary.tiles[2].scripts.OnEnter(professionSummary.tiles[2])
assert(environment.GameTooltip.text == "Output" and environment.GameTooltip.lines[2] == "Tailoring: 124")
professionSeries[2].outputQuantity, professionSeries[2].outputQuantityObservedCount = nil, 0
professionSummary:Render(professionSeries, {})
assert(professionSummary.tiles[2].value.text == "Alchemy: 300\nTailoring: -")
professionSeries[2].outputQuantity, professionSeries[2].outputQuantityObservedCount = 7, 20
professionSummary:Render(professionSeries, {})
assert(professionSummary.tiles[2].value.text == "Alchemy: 300\nTailoring: 7")
professionSummary.tiles[2].scripts.OnEnter(professionSummary.tiles[2])
assert(environment.GameTooltip.lines[2]:find("total may be higher", 1, true))
professionSummary:Render({ professionSeries[1] }, {})
assert(professionSummary.tiles[1].value.text == "55" and professionSummary.tiles[2].value.text == "300")
assert(professionSummary.tiles[1].value:GetHeight() == 20 and professionSummary.tiles[1].note:IsShown())
professionSummary:Render({}, {})
assert(professionSummary.tiles[1].value.text == "0" and professionSummary.tiles[2].value.text == "-")
local accountSummary = UI.ProductionSummary(paperProbe, 900, 0, function() end)
professionSeries[1].resourcefulnessProcCount = 12
professionSeries[2].resourcefulnessProcCount = 7
accountSummary:Render(professionSeries, {})
assert(accountSummary.tiles[1].value.text == "102" and accountSummary.tiles[2].value.text == "307")
assert(accountSummary.tiles[5].note.text == "19 of 102 crafts", accountSummary.tiles[5].note.text)
assert(accountSummary.tiles[5].title.text == "Resourcefulness")
local narrowCharacterSummary = UI.ProductionSummary(paperProbe, 550, 0, function() end, true)
narrowCharacterSummary:Render(professionSeries, {})
assert(narrowCharacterSummary.tiles[5].title.text == "Proc rate")
assert(narrowCharacterSummary.tiles[5].note.text == "19 / 102")
local veryNarrowCharacterSummary = UI.ProductionSummary(paperProbe, 400, 0, function() end, true)
veryNarrowCharacterSummary:Render(professionSeries, {})
assert(veryNarrowCharacterSummary.tiles[5].title.text == "Proc")
assert(veryNarrowCharacterSummary.tiles[5].note.text == "19 / 102")
do
  local api = environment.ArtisanLogbookAPI
  local originalReturnSets = api.GetRecipeReturnSets
  UI.SetTrivial(99999, true)
  api.GetRecipeReturnSets = function()
    return { returns = { { itemIds = { 88888 }, craftCount = 5 } } }
  end
  local guarded = UI.ProductionSummary(paperProbe, 732, 0, function() end)
  guarded:Render({ { craftCount = 4, resourcefulnessProcCount = 1, recipe = { id = 503, name = "Guarded" } } }, {})
  while guarded.usefulWorker.scripts.OnUpdate do
    guarded.usefulWorker.scripts.OnUpdate(guarded.usefulWorker)
  end
  assert(guarded.usefulResourcefulness == 1)
  api.GetRecipeReturnSets = originalReturnSets
  UI.SetTrivial(99999, false)
end
local logbookColumns = UI.HistoryColumns(732, "Logbook")
for _, column in ipairs(logbookColumns) do assert(column.title ~= "When") end
for _, context in ipairs({ "Recipe", "Character" }) do
  local found
  for _, column in ipairs(UI.HistoryColumns(900, context)) do
    if column.title == "Timestamp" then found = column end
  end
  assert(found and found.width == 94 and found.lines == nil)
end
assert(not UI.DateTime(1800000000):find("\n", 1, true))
local hasSixtyDays = false
for _, range in ipairs(UI.ranges) do if range.value == 60 then hasSixtyDays = true end end
assert(hasSixtyDays)
local highlightProbe = UI.ScrollList(paperProbe, 0, 0, 220, 120,
  { { title = "Highlights", width = 196, activity = true, extrasOnly = true } }, function() end)
highlightProbe:Append({ { concentrationSpent = 42, multicraftBonus = 5 } })
assert(highlightProbe.rows[1].indicators[1].label.text == "" and highlightProbe.rows[1].indicators[2].label.text == "")
highlightProbe:Reset(); highlightProbe:Append({ { multicraftBonus = 5 } })
assert(highlightProbe.rows[1].indicators[1].label.text == "")
highlightProbe.rows[1].indicators[1].scripts.OnEnter(highlightProbe.rows[1].indicators[1])
assert(environment.GameTooltip.text == "Multicraft: produced 5 additional items")
local smallCatalogue = environment.CreateFrame("Frame", nil, paperProbe)
UI.CataloguePage(smallCatalogue, 732, 576, function() end)
assert(smallCatalogue.filters:GetHeight() == 46 and smallCatalogue.searchInput.y == -16)
assert(smallCatalogue.resourcefulnessNote == nil)
local itemProbe = UI.ItemCell(paperProbe, 0, 200)
itemProbe:Update({ id = 123, name = "Potion" })
itemProbe.scripts.OnEnter(itemProbe)
assert(environment.GameTooltip.itemId == 123 and environment.GameTooltip.lines[1] == "Item ID: 123")
local nativeItemTooltip = environment.GameTooltip.SetItemByID
environment.GameTooltip.SetItemByID = nil
itemProbe.scripts.OnEnter(itemProbe)
assert(environment.GameTooltip.text == "Potion")
environment.GameTooltip.SetItemByID = nativeItemTooltip
local procCases = {
  { craftCount = 20, resourcefulnessProcCount = 5, resourcefulnessProcCountObservedCount = 20, expected = "25%" },
  { craftCount = 20, resourcefulnessProcCount = 0, resourcefulnessProcCountObservedCount = 20, expected = "0%" },
  { craftCount = 1, resourcefulnessProcCount = 1, resourcefulnessProcCountObservedCount = 1, expected = "100% (1)" },
  { craftCount = 30, resourcefulnessProcCount = 8, resourcefulnessProcCountObservedCount = 8, expected = "26.7%" },
  { craftCount = 30, resourcefulnessProcCountObservedCount = 0, expected = "0%" },
}
for _, totals in ipairs(procCases) do
  assert(UI.ProcValue(totals, "resourcefulnessProcCount", true) == totals.expected,
    tostring(totals.craftCount) .. ": " .. UI.ProcValue(totals, "resourcefulnessProcCount", true))
end
assert(UI.ProcTooltip(procCases[3], "resourcefulnessProcCount"):find("1 proc in 1 craft (100%)", 1, true))
assert(UI.ProcTooltip(procCases[4], "resourcefulnessProcCount"):find("8 procs in 30 crafts (26.7%)", 1, true))
do
assert(UI.ResourcefulnessPresentation({ craftCount = 10, resourcefulnessProcCount = 3 }) == "30%")
assert(UI.ResourcefulnessPresentation({ craftCount = 10, resourcefulnessProcCount = 0 }) == "0%")
local mixed = { craftCount = 100, resourcefulnessProcCount = 18,
  resourcefulnessAuthoritativeProcCount = 8, resourcefulnessAuthoritativeProcCountObservedCount = 40 }
assert(UI.ProcValue(mixed, "resourcefulnessProcCount") == "18%")
assert(UI.ProcTooltip(mixed, "resourcefulnessProcCount"):find("18 procs in 100 crafts", 1, true))
assert(UI.ProcValue({ craftCount = 1, resourcefulnessProcCount = 0 }, "resourcefulnessProcCount", true) == "0% (1)")
assert(UI.ProcValue({ craftCount = 1, resourcefulnessProcCount = 1 }, "resourcefulnessProcCount", true) == "100% (1)")
end
assert(UI.Percent(1, 3) == "33.3%" and UI.Percent(1, 0) == "-")
local filterProbe = UI.FilterBar(paperProbe, 700, 0)
local filterChanges = 0
local periodProbe = filterProbe:Period({ days = 30 }, function() filterChanges = filterChanges + 1 end)
periodProbe:Choose("custom")
assert(filterProbe:GetHeight() == 92 and periodProbe:Time().from < periodProbe:Time().to)
periodProbe:Choose(1)
assert(filterProbe:GetHeight() == 46 and periodProbe:Time().to - periodProbe:Time().from == 86400)
periodProbe:Choose(60)
assert(periodProbe:Time().to - periodProbe:Time().from == 60 * 86400)
local searchProbe = filterProbe:Search(function(value) filterProbe.search = value end)
searchProbe:SetText("Potion"); searchProbe.searchButton.scripts.OnClick()
assert(filterProbe.search == "Potion")
searchProbe.clearButton.scripts.OnClick()
assert(filterProbe.search == "")
assert(searchProbe.searchButton.template == "UIPanelButtonTemplate" and searchProbe.clearButton.template == "UIPanelButtonTemplate")
do
  local tabsProbe = UI.TabbedContent(paperProbe, 700, 400, -100, { "Overview", "Craft History" })
  assert(tabsProbe.body.contentStyle == "parchment" and tabsProbe.body.backdropColor[1] == .86)
  local darkTabsProbe = UI.TabbedContent(paperProbe, 700, 400, -100,
    { "Result", "Ingredients", "Configuration" }, nil, "dark")
  assert(darkTabsProbe.body.contentStyle == "dark" and darkTabsProbe.body.backdropColor[1] == .075)
  assert(tabsProbe.body.backdropColor[1] == .86, "dark styling must not affect other tabbed pages")
  tabsProbe:Select("Craft History")
  assert(tabsProbe.views["Craft History"]:IsShown() and not tabsProbe.views.Overview:IsShown())
end
local chartProbe = UI.Chart(paperProbe, 0, 0, 600)
chartProbe:Render({ { bucketStart = 0, craftCount = 34766 } }, 0, 86400)
assert(not chartProbe.plot:IsShown() and chartProbe.empty.text == "34.8k crafts on 01 Jan")
chartProbe:Render({ { bucketStart = 0, craftCount = 1 } }, 0, 86400)
assert(chartProbe.total.text == "1 craft" and chartProbe.empty.text == "1 craft on 01 Jan")
chartProbe:Render({ { bucketStart = 0, craftCount = 2 } }, 0, 7 * 86400)
assert(chartProbe.plot:IsShown() and chartProbe.bars[1]:GetWidth() <= 28)
chartProbe:Layout(130)
chartProbe:Render({ { bucketStart = 0, craftCount = 2 } }, 0, 7 * 86400)
assert(chartProbe.bars[1]:GetHeight() <= chartProbe.plot:GetHeight() and chartProbe.start.y == -102)
local selectorProbe = UI.Selector(paperProbe, 20, -40, 160, { { label = "All", value = false } }, function() end, "Character")
assert(selectorProbe.x + selectorProbe:GetWidth() == 180)
assert(selectorProbe.textAlignment == "LEFT" and selectorProbe.caption.parent == selectorProbe)
assert(selectorProbe.caption.x == 15 and selectorProbe.caption.y == 13)
local darkProbe = environment.CreateFrame("Frame", nil, environment.UIParent)
UI.Surface(darkProbe, false)
local darkHeading = UI.Section(darkProbe, "Reagents returned", 0, 0, 300)
assert(darkHeading.textColor[1] == .94 and darkHeading.textColor[2] == .82)
local sectionProbe = UI.Section(paperProbe, "Most-crafted recipes", 0, -416, 600)
local sectionRule = frames[#frames]
assert(sectionRule:GetHeight() == 1)
assert(sectionRule.anchors.TOPLEFT.relative == sectionProbe and sectionRule.anchors.TOPLEFT.relativePoint == "BOTTOMLEFT")
assert(sectionRule.anchors.TOPRIGHT.relative == sectionProbe and sectionRule.anchors.TOPRIGHT.relativePoint == "BOTTOMRIGHT")
assert(sectionRule.anchors.TOPLEFT.y == -1 and sectionRule.anchors.TOPRIGHT.y == -1)
sectionProbe:ClearAllPoints(); sectionProbe:SetPoint("TOPLEFT", 20, -350); sectionProbe:SetWidth(420)
assert(sectionRule.anchors.TOPLEFT.relative.x == 20 and sectionRule.anchors.TOPLEFT.relative.y == -350)
assert(sectionRule.anchors.TOPRIGHT.relative:GetWidth() == 420)
assert(#UI.Pins() == 0)
for index = 1, 5 do assert(UI.TogglePin({ id = index, name = "Recipe " .. (6 - index) })) end
assert(UI.Pins()[1].id == 5 and UI.Pins()[5].id == 1)
local pinned, pinReason = UI.TogglePin({ id = 6, name = "Sixth" })
assert(not pinned and pinReason == "Five recipes are already pinned")
assert(not UI.TogglePin({ id = 0 / 0 }) and not UI.TogglePin({ id = math.huge }))
assert(UI.IsPinned(1) and not UI.IsPinned(6))
local reloadedUI = {}
local reloadComponents = assert(loadfile(uiRoot .. "/UI/Components.lua"))
setfenv(reloadComponents, environment)
reloadComponents("ArtisanLogbook", reloadedUI)
assert(#reloadedUI.UI.Pins() == 5 and reloadedUI.UI.IsPinned(1))
for index = 1, 5 do assert(UI.TogglePin({ id = index })) end
assert(#UI.Pins() == 0 and not uiAddon.ledger)
do
  local management = environment.ArtisanLogbookManagement
  for _, method in ipairs({ "GetPinnedRecipes", "IsRecipePinned", "ToggleRecipePin",
      "SetRecipeHidden", "IsRecipeHidden", "GetIgnoredReagents", "IsReagentIgnored",
      "SetReagentIgnored" }) do
    assert(type(management[method]) == "function", "Missing UI-managed method: " .. method)
  end
  local before = tracer.Trace.Serialize(uiLedger.database)
  local recipe = { id = 190001, name = "Preference-only recipe",
    profession = { name = "Alchemy", skillLineId = 171 } }
  assert(management.ToggleRecipePin(recipe) and UI.IsPinned(recipe.id))
  recipe.name, recipe.profession.name = "Mutated", "Mutated"
  local pins = management.GetPinnedRecipes()
  assert(pins[1].name == "Preference-only recipe" and pins[1].profession.name == "Alchemy")
  pins[1].name, pins[1].profession.name = "Detached", "Detached"
  assert(management.GetPinnedRecipes()[1].name == "Preference-only recipe" and
    management.GetPinnedRecipes()[1].profession.name == "Alchemy")
  assert(management.ToggleRecipePin({ id = 190001 }) and not UI.IsPinned(190001))
  assert(management.SetRecipeHidden(190001, true) and UI.IsRecipeHidden(190001))
  assert(UI.SetRecipeHidden(190001, false) and not management.IsRecipeHidden(190001))
  assert(management.SetReagentIgnored(190002, true) and UI.IsTrivial(190002))
  assert(management.GetIgnoredReagents()[1] == 190002 and UI.TrivialItemIds()[1] == 190002)
  local ignored = management.GetIgnoredReagents()
  ignored[1] = 999999
  assert(management.GetIgnoredReagents()[1] == 190002)
  UI.SetTrivial(190002, false)
  assert(not management.IsReagentIgnored(190002) and #management.GetIgnoredReagents() == 0)
  for _, id in ipairs({ 0, -1, .5, math.huge, 0 / 0, "190003" }) do
    assert(not management.ToggleRecipePin({ id = id }))
    assert(not management.SetRecipeHidden(id, true))
    assert(not management.SetReagentIgnored(id, true))
  end
  assert(not management.SetReagentIgnored(190003, "true"))
  local legacy = {}
  for id = 1, 7 do legacy[id] = { id = id, name = "Legacy " .. id, custom = "preserved" } end
  legacy.unrelated = { note = "Do not normalize on toggle" }
  environment.ArtisanLogbookUISettings.pinnedRecipes = legacy
  assert(#management.GetPinnedRecipes() == 7 and management.IsRecipePinned(7))
  local ok, reason = management.ToggleRecipePin({ id = 8 })
  assert(not ok and reason == "Five recipes are already pinned" and rowCount(legacy) == 8)
  assert(management.ToggleRecipePin({ id = 7 }) and not management.IsRecipePinned(7))
  assert(#management.GetPinnedRecipes() == 6 and legacy[6].custom == "preserved" and legacy.unrelated.note)
  assert(management.UpdatePinnedRecipe({ id = 6, name = "Updated legacy pin" }))
  assert(legacy[6].name == "Updated legacy pin")
  assert(management.ToggleRecipePin({ id = 1 }) and #management.GetPinnedRecipes() == 5)
  assert(not management.ToggleRecipePin({ id = 8 }))
  environment.ArtisanLogbookUISettings.pinnedRecipes = {}
  assert(tracer.Trace.Serialize(uiLedger.database) == before, "Preferences mutated Core facts")
  print("PASS UI-managed Management preferences, wrapper interoperability and detached reads")
end
assert(UI.ReturnQuantity(0, 5, 0) == "-" and UI.ReturnQuantity(0, 5, 5) == "0")
assert(UI.ReturnQuantity(7, 5, 0) == "7" and UI.ReturnQuantity(nil) == "Unavailable")
print("PASS UI-owned alphabetical pins, five-pin limit and reload persistence")
assert(UI.Elide("Silvermoon Health Potion", 10) == "Silvermoon...")
assert(UI.Elide("caf\195\169 noir", 4) == "caf\195\169...")
assert(UI.CraftOutput({ recipe = { name = "Potion" }, outputItem = { name = "Potion" } }) == "")
assert(UI.CraftOutput({ recipe = { name = "Potion" }, outputItem = { name = "Vial" } }) == "Vial")
assert(UI.ClassColor("MAGE") == environment.RAID_CLASS_COLORS.MAGE and UI.ClassColor(nil) == nil)
assert(UI.CharacterName({ name = "TestCrafter", classFile = "MAGE" }) == "|cff3399ffTestCrafter|r")
assert(UI.CharacterName({ name = "Other" }) == "Other")
local parchmentMage = UI.ReadableColor(UI.ClassColor("MAGE"), paperProbe)
assert(parchmentMage.b < UI.ClassColor("MAGE").b and parchmentMage.r < parchmentMage.b)
assert(UI.ReadableColor(UI.ClassColor("MAGE"), darkProbe) == UI.ClassColor("MAGE"))
assert(UI.CharacterName({ name = "TestCrafter", classFile = "MAGE" }, paperProbe) ==
  "|c" .. parchmentMage.colorStr .. "TestCrafter|r")
local whiteInk = UI.ReadableColor({ r = 1, g = 1, b = 1 }, paperProbe)
assert(whiteInk.r < .26 and whiteInk.r == whiteInk.g and whiteInk.g == whiteInk.b)
assert(UI.QualityAtlas(42, 2, 3) == "Quality-2" and UI.QualityAtlas(99, 2, 5) == nil)
assert(UI.QualityAtlas(42, 0, 5) == nil and UI.QualityAtlas(42, 2, nil) == nil)
assert(UI.MulticraftAverage({ craftCount = 2, outputQuantity = 7, outputQuantityObservedCount = 2,
  multicraftProcCount = 1, multicraftProcCountObservedCount = 2 }) == 3.5)
assert(UI.MulticraftAverage({ craftCount = 2, outputQuantity = 7, outputQuantityObservedCount = 1,
  multicraftProcCount = 1, multicraftProcCountObservedCount = 2 }) == nil)
assert(UI.MulticraftAverage({ craftCount = 2, outputQuantity = 2, outputQuantityObservedCount = 2,
  multicraftProcCount = 0, multicraftProcCountObservedCount = 2 }) == nil)
local activity = UI.Activity({ recipe = { id = 42, name = "Crushing", maxQuality = 3 },
  outputItem = { id = 42, name = "Gemdust" }, outputQuantity = 12, outputQuality = 2,
  concentrationSpent = 397, multicraftBonus = 11, hasIngenuityProc = true,
  ingenuityRefund = 180, reagents = { { item = { id = 5, name = "Azeroot" }, returnedQuantity = 4 } } })
assert(#activity == 6 and activity[1].atlas == "Quality-2")
assert(activity[2].tooltip:find("Gemdust", 1, true) and
  activity[4].tooltip == "Multicraft: produced 11 additional items" and
  activity[6].tooltip == "Resourcefulness returned 4 materials\n4 Azeroot")
assert(#UI.Activity({ recipe = { name = "Potion", maxQuality = 5 },
  outputItem = { name = "Potion" }, outputQuality = 0, multicraftBonus = 0,
  concentrationSpent = 0, reagents = {} }) == 0)
assert(#environment.testLoader.CraftHighlights({ concentrationSpent = 0, multicraftBonus = 0,
  hasIngenuityProc = false, reagents = { { returnedQuantity = 0 } } }) == 0)
local highlights = table.concat(environment.testLoader.CraftHighlights({ concentrationSpent = 323,
  multicraftBonus = 4, hasIngenuityProc = true, ingenuityRefund = 162,
  reagents = { { returnedQuantity = 4 }, { returnedQuantity = 0 } } }), "; ")
assert(highlights == "Concentration 323; Multicraft +4; Ingenuity +162; Returned material units: 4")
;(function()
  local function shape(rows)
    local parts = {}
    for _, row in ipairs(rows) do
      parts[#parts + 1] = row.name .. "=" .. tostring(row.required) .. "/" .. tostring(row.returned) ..
        (row.qualityUnknown and "?" or "")
    end
    return table.concat(parts, ";")
  end
  local technical = { "schematic", "slot", "famil", "allocation", "reconcil", "observed at result", "expected" }
  local function plain(text)
    for _, word in ipairs(technical) do assert(not text:lower():find(word, 1, true), text) end
    return text
  end
  -- Thalassian Missive of the Harmonious: two fixed items and two quality-alternative inks.
  local vellum, pureVoid = { id = 245001, name = "Lexicologist's Vellum" }, { id = 245002, name = "Mote of Pure Void" }
  local munsell = { { id = 245011, name = "Munsell Ink" }, { id = 245012, name = "Munsell Ink" } }
  local sienna = { { id = 245021, name = "Sienna Ink" }, { id = 245022, name = "Sienna Ink" } }
  local missive = { outcomeSource = "native", resourcefulnessComplete = true, hasResourcefulnessProc = true,
    grossRequirementsComplete = true,
    reagents = {
      { item = vellum, dataSlotIndex = 1, allocatedQuantity = 1, fixed = true, returnedQuantity = 0 },
      { item = pureVoid, dataSlotIndex = 3, allocatedQuantity = 1, fixed = true, returnedQuantity = 0 },
      { item = sienna[2], returnedQuantity = 1 },
    },
    reagentRequirements = {
      { dataSlotIndex = 2, requiredQuantity = 2, candidateItems = munsell },
      { dataSlotIndex = 4, requiredQuantity = 2, candidateItems = sienna },
    } }
  local rows = UI.CraftIngredients(missive)
  assert(shape(rows) == "Lexicologist's Vellum=1/0;Munsell Ink=2/0?;Mote of Pure Void=1/0;Sienna Ink=2/1?", shape(rows))
  assert(plain(UI.IngredientRequiredText(rows[2])) == "This recipe requires 2 Munsell Ink. The quality used wasn't recorded.")
  assert(plain(UI.IngredientRequiredText(rows[1])) == "This recipe requires 1 Lexicologist's Vellum.")
  assert(plain(UI.IngredientReturnedText(rows[4], missive)) == "1 Sienna Ink was returned by Resourcefulness.")
  assert(plain(UI.IngredientReturnedText(rows[2], missive)) == "Resourcefulness didn't return any Munsell Ink.")
  missive.materialsSavingsEligible = false
  assert(UI.IngredientReturnedText(rows[4], missive) ==
    "1 Sienna Ink was returned by Resourcefulness. Crafting-order materials don't count toward your savings.")
  local bloomFamily = { { id = 8, name = "Bloom" }, { id = 18, name = "Bloom" } }
  rows = UI.CraftIngredients({ outcomeSource = "native", resourcefulnessComplete = true,
    reagents = {
      { item = bloomFamily[1], dataSlotIndex = 1, allocatedQuantity = 3, quality = 1 },
      { item = bloomFamily[2], dataSlotIndex = 1, allocatedQuantity = 2, quality = 2, returnedQuantity = 1 },
    }, reagentRequirements = { { dataSlotIndex = 1, requiredQuantity = 5, candidateItems = bloomFamily } } })
  assert(#rows == 2 and rows[1].item.id == 8 and rows[2].item.id == 18)
  assert(rows[1].required == 3 and rows[2].required == 2 and not rows[1].qualityUnknown and not rows[2].qualityUnknown)
  assert(rows[1].item.note == "Recorded quality: 1." and rows[2].item.note == "Recorded quality: 2.")
  assert(rows[1].returned == 0 and rows[2].returned == 1)
  rows = UI.CraftIngredients({ reagents = {
    { item = bloomFamily[1], dataSlotIndex = 1, allocatedQuantity = 5, quality = 1 },
    { item = bloomFamily[2], dataSlotIndex = 1, allocatedQuantity = 0, quality = 2 },
  }, reagentRequirements = { { dataSlotIndex = 1, requiredQuantity = 5, candidateItems = bloomFamily } } })
  assert(#rows == 1 and rows[1].item.id == 8 and rows[1].required == 5 and not rows[1].qualityUnknown)
  assert(rows[1].item.note == "Recorded quality: 1.")
  rows = UI.CraftIngredients({ reagents = {
    { item = bloomFamily[1], dataSlotIndex = 1, allocatedQuantity = 3, quality = 1 },
  }, reagentRequirements = { { dataSlotIndex = 1, requiredQuantity = 5, candidateItems = bloomFamily } } })
  assert(#rows == 1 and rows[1].qualityUnknown and rows[1].required == 5)
  assert(UI.IngredientRequiredText(rows[1]) ==
    "This recipe requires 5 Bloom. Recorded: Bloom (quality 1) x3. The quality used for the remaining 2 wasn't recorded.")
  rows = UI.CraftIngredients({ reagentRequirements = {
    { dataSlotIndex = 1, requiredQuantity = 5, candidateItems = bloomFamily } } })
  assert(#rows == 1 and rows[1].qualityUnknown and rows[1].required == 5)
  assert(UI.IngredientRequiredText(rows[1]) == "This recipe requires 5 Bloom. The quality used wasn't recorded.")
  local missiveTooltip = UI.Activity(missive, true)[1].tooltip
  assert(missiveTooltip == "Resourcefulness returned 1 material\n1 Sienna Ink (2 required)\n" ..
    "Crafting-order materials don't count toward your savings.", missiveTooltip)
  -- Recorded quality selections inside a requirement's slot are the same ingredient, never added again.
  rows = UI.CraftIngredients({ reagents = {
    { item = { id = 8, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 3, returnedQuantity = 1 },
    { item = { id = 18, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 2 },
    { item = { id = 50, name = "Sand" }, dataSlotIndex = 3, allocatedQuantity = 2 },
    { item = { id = 40, name = "Ink" }, dataSlotIndex = 5, allocatedQuantity = 1 },
    { item = { id = 40, name = "Ink" }, dataSlotIndex = 6, allocatedQuantity = 2 },
    { item = { id = 51, name = "Sand" }, returnedQuantity = 1 },
    { item = { id = 77, name = "Stray" }, returnedQuantity = 1 },
  }, reagentRequirements = {
    { dataSlotIndex = 3, requiredQuantity = 4, candidateItemIDs = { 50, 51 } },
    { dataSlotIndex = 5, requiredQuantity = 1, candidateItems = { { id = 40, name = "Ink" } } },
  } })
  assert(shape(rows) == "Bloom=3/1;Bloom=2/nil;#50 or #51=4/1?;Ink=3/nil;Stray=nil/1", shape(rows))
  assert(plain(UI.IngredientRequiredText(rows[5])) == "The required quantity couldn't be determined for this craft.")
  assert(plain(UI.IngredientReturnedText(rows[2])) == "Returns weren't recorded for this craft.")
  assert(#UI.CraftIngredients({}) == 0)
end)()
do
  local craftWithRequirements = {
    recipe = { name = "Light's Potential", maxQuality = 3 },
    outputItem = { id = 241308, name = "Light's Potential" },
    outputQuantity = 20,
    outputQuality = 2,
    multicraftBonus = 15,
    concentrationSpent = 294,
    hasIngenuityProc = true,
    ingenuityRefund = 147,
    reagents = {
      { item = { id = 247724, name = "Multicraft Matrix" }, allocatedQuantity = 1, returnedQuantity = 0, inputTotalComplete = true },
      { item = { id = 240990, name = "Sunglass Vial" }, returnedQuantity = 1 },
      { item = { id = 236761, name = "Tranquility Bloom" }, returnedQuantity = 1 },
    },
    reagentRequirements = {
      { dataSlotIndex = 1, requiredQuantity = 5, candidateItems = { { id = 240990, name = "Sunglass Vial" }, { id = 240991, name = "Sunglass Vial" } } },
      { dataSlotIndex = 2, requiredQuantity = 8, candidateItems = { { id = 236761, name = "Tranquility Bloom" }, { id = 236762, name = "Tranquility Bloom" }, { id = 236763, name = "Tranquility Bloom" } } },
    }
  }
  local lightsActivity = UI.Activity(craftWithRequirements)
  local herbTooltip
  for _, ind in ipairs(lightsActivity) do
    if ind.icon == "Interface\\Icons\\INV_Misc_Herb_19" then herbTooltip = ind.tooltip end
  end
  assert(herbTooltip == "Resourcefulness returned 2 materials\n1 Sunglass Vial (5 required)\n" ..
    "1 Tranquility Bloom (8 required)", herbTooltip)
end
local longName = "Silvermoon Health Potion of the Long Night"
local sampleTable = UI.ScrollList(environment.CreateFrame("Frame"), 0, 0, 140, 140,
  { { title = "Recipe", width = 116, value = function(row) return row.name end } }, function() end)
sampleTable:Append({ { name = longName } })
assert(sampleTable.rows[1].cells[1].label.text ~= longName)
assert(sampleTable.rows[1].cells[1].label.text:sub(-3) == "...")
assert(sampleTable.rows[1].cells[1].label.height == 20)
sampleTable.rows[1].scripts.OnEnter(sampleTable.rows[1])
assert(environment.GameTooltip.text == "Artisan Logbook")
sampleTable:Reset()
assert(sampleTable.empty:IsShown() and not sampleTable.rows[1]:IsShown())
local getSeries = environment.ArtisanLogbookAPI.GetCraftSeries
environment.ArtisanLogbookAPI.GetCraftSeries = function(filter, options)
  assert(filter and ((filter.time and filter.time.from and filter.time.to) or
    (next(filter) == nil and options == nil) or
    (filter.craftType and options == nil) or (filter.recipes and options == nil) or
    (filter.profession and options == nil) or (filter.character and options == nil) or
    (filter.characters and options == nil) or (filter.professions and options == nil)),
    "UI series requests must be bounded")
  return getSeries(filter, options)
end
local currentKey = environment.ArtisanLogbookManagement.CurrentCharacter().key
local alchemy = assert(uiLedger:AddDimension("profession", 171, { name = "Alchemy" }))
local enchanting = assert(uiLedger:AddDimension("profession", 333, { name = "Enchanting" }))
assert(uiLedger:AddDimension("recipe", 501, { name = "Zebra Brew", professionId = alchemy }))
assert(uiLedger:AddDimension("recipe", 502, { name = "Apple Mix", professionId = enchanting }))
for index = 1, 12 do
  uiLedger:BeginCraft(501)
  assert(environment.RecordFixtureResult(uiLedger, { operationID = index, itemID = 900000, quantity = 1, craftingQuality = 0,
    multicraft = 0, concentrationSpent = 0, hasIngenuityProc = false, ingenuityRefund = 9 }))
end
uiLedger:BeginCraft(502)
assert(environment.RecordFixtureResult(uiLedger, { operationID = 13, itemID = 900000, quantity = 1 }))
assert(uiLedger:CreateSession({ startedAt = 1800000000, projectId = 1, regionId = 3,
  gameRealmId = 12, realmName = "TestRealm", characterName = "Other", characterGUID = "Player-Other" }))
uiLedger:BeginCraft(502)
assert(environment.RecordFixtureResult(uiLedger, { operationID = 14, itemID = 900000, quantity = 1 }))
assert(uiLedger:CreateSession({ startedAt = 1800000000, projectId = 1, regionId = 3,
  gameRealmId = 12, realmName = "TestRealm", characterName = "TestCrafter",
  characterGUID = "Player-1-123" }))

local function dropdown(parent, label)
  for _, frame in ipairs(frames) do
    local ancestor = frame.parent
    while ancestor and ancestor ~= parent do ancestor = ancestor.parent end
    if ancestor == parent and frame.choices then
      local function ready()
        if not frame.testSearchPump then
          local choose = frame.Choose
          function frame:Choose(value)
            choose(self, value)
            local count = 0
            while parent.searchWorker and parent.searchWorker.scripts.OnUpdate do
              count = count + 1
              assert(count <= 30, "Reagent search did not finish")
              parent.searchWorker.scripts.OnUpdate(parent.searchWorker)
            end
          end
          frame.testSearchPump = true
        end
        return frame
      end
      if frame.caption and frame.caption:GetText() == label then return ready() end
      for _, choice in ipairs(frame.choices) do
        if choice.label == label then return ready() end
      end
    end
  end
  error("Missing dropdown choice: " .. label)
end
local function button(parent, title)
  for _, frame in ipairs(frames) do
    if frame.parent == parent and frame.kind == "Button" and frame.text == title then return frame end
  end
  error("Missing button: " .. title)
end
local function visibleText(part)
  for _, frame in ipairs(frames) do
    if type(frame.text) == "string" and frame.text:find(part, 1, true) then return frame.text end
  end
end
local function displayedRow(parent, predicate)
  for _, frame in ipairs(frames) do
    if frame.item and predicate(frame.item) then
      local ancestor = frame.parent
      while ancestor do
        if ancestor == parent then return frame end
        ancestor = ancestor.parent
      end
    end
  end
end

assert(not uiWindow:IsShown() and uiCore.window == nil)
assert(environment.SLASH_ARTISANLOGBOOK2 == "/artisanlogbook")
environment.SlashCmdList.ARTISANLOGBOOK("anything")
assert(uiWindow:IsShown() and uiWindow.activeTab == "Overview" and uiCore.window == nil)
assert(uiWindow.pages.Logbook and uiWindow.pages.Recipes and uiWindow.pages.Settings)
assert(uiWindow.pages.Overview and uiWindow.pages.Character and uiWindow.pages.Profession and uiWindow.pages.Recipe)
uiWindow:Hide()
environment.SlashCmdList.ARTISANLOGBOOK("")
assert(uiWindow:IsShown())
local launcher
for _, frame in ipairs(frames) do if frame.name == "ArtisanLogbookButton" then launcher = frame end end
assert(launcher)
assert(launcher.parent == environment.UIParent and launcher.relative == environment.Minimap)
assert(launcher.x > 0 and launcher.y > 0 and type(environment.ArtisanLogbookUISettings) == "table")
local launcherBorder
for _, frame in ipairs(frames) do
  if frame.parent == launcher and frame.texture == "Interface\\Minimap\\MiniMap-TrackingBorder" then
    launcherBorder = frame
  end
end
assert(launcherBorder and launcherBorder.point == "TOPLEFT" and launcherBorder.relative == launcher)
assert(launcherBorder.relativePoint == "TOPLEFT" and launcherBorder.x == 0 and launcherBorder.y == 0)
local initialRadius = math.sqrt(launcher.x ^ 2 + launcher.y ^ 2)
assert(math.abs(initialRadius - 72) < 0.01)
launcher.scripts.OnDragStart(launcher)
assert(launcher.scripts.OnUpdate)
launcher.scripts.OnUpdate(launcher)
launcher.scripts.OnDragStop(launcher)
assert(environment.ArtisanLogbookLoaderSettings.minimapAngle == 0 and launcher.scripts.OnUpdate == nil)
assert(math.abs(launcher.x - 72) < 0.01 and math.abs(launcher.y) < 0.01)
launcher.scripts.OnClick()
assert(not uiWindow:IsShown())
launcher.scripts.OnClick()
assert(uiWindow:IsShown())
local overview = uiWindow.pages.Overview
local chart = overview.chart
assert(chart and chart.title.text == "Craft activity" and chart.total.text == "14 crafts")
assert(#chart.axisLabels == 3 and chart.axisLabels[1].text == "0")
assert(tonumber(chart.axisLabels[3].text) > 0 and #chart.dateLabels == 2)
assert(chart.dateLabels[1]:IsShown() and chart.dateLabels[1].text ~= "")
assert(uiWindow.pages.Recipe.tabs.Overview and uiWindow.navItems[1]:GetHeight() == 24)
assert(uiWindow.pages.Recipe.tabs.Overview.template == "TabSystemButtonArtTemplate")
assert(uiWindow.pages.Recipe.tabs.Overview.rotated)
assert(not overview.history and not uiWindow.pages.Logbook.chart)
uiWindow:Activate("Logbook")
local logbook = uiWindow.pages.Logbook
local history
for _, frame in ipairs(frames) do if frame.parent == logbook and frame.scroll then history = frame end end
assert(history and #history.items == 14 and history.scroll:GetHeight() > 0)
local otherKey
for _, choice in ipairs(dropdown(logbook, "Other").choices) do
  if choice.label == "Other" then otherKey = choice.value end
end
assert(otherKey)
dropdown(logbook, "Alchemy"):Choose(171)
dropdown(logbook, "Other"):Choose(otherKey)
local logbookProfessions = dropdown(logbook, "Enchanting")
assert(logbookProfessions.value == 171 and logbookProfessions:IsShown())
assert(#history.items == 0, "Independent profession selection was silently reset")
logbookProfessions:Choose(333)
assert(#history.items == 1 and history.items[1].profession.skillLineId == 333)
dropdown(logbook, "30 days"):Choose(30)
assert(#history.items == 1 and history.scroll:GetVerticalScroll() == 0)
uiWindow:Hide()
environment.SlashCmdList.ARTISANLOGBOOK("anything")
assert(uiWindow:IsShown() and uiCore.window == nil)
environment.SlashCmdList.ARTISANLOGBOOK("debug")
assert(uiCore.window == nil and uiWindow:IsShown())
environment.SlashCmdList.ARTISANLOGBOOKTRACE("")
assert(tracer.window:IsShown())
tracer.window:Hide()
local recentFirst = displayedRow(logbook, function(item) return item.id == 14 end)
assert(recentFirst)
recentFirst.scripts.OnClick(recentFirst)
assert(uiWindow.openCraftId == 14 and uiWindow.visiblePage ~= logbook)
local sharedDetail = uiWindow.visiblePage
assert(sharedDetail.heading.text ~= "" and
  sharedDetail.tabs.activeView == "Result")
assert(sharedDetail.tabViews.Result:IsShown() and not sharedDetail.tabViews.Ingredients:IsShown() and
  not sharedDetail.tabViews.Configuration:IsShown())
assert(not sharedDetail.timestamp.text:find("\n", 1, true))
button(sharedDetail, "Close").scripts.OnClick()
assert(uiWindow.visiblePage == logbook and logbook:IsShown() and not sharedDetail:IsShown())
recentFirst.scripts.OnClick(recentFirst)
uiWindow:OpenCraft(13)
button(sharedDetail, "Close").scripts.OnClick()
assert(uiWindow.visiblePage == logbook and logbook:IsShown() and not sharedDetail:IsShown())
uiWindow:Activate("Recipes")
local recipes = uiWindow.pages.Recipes
local catalogue
for _, frame in ipairs(frames) do if frame.parent == recipes and frame.scroll then catalogue = frame end end
assert(catalogue and catalogue.items[1].recipe.name == "Zebra Brew")
local apple = displayedRow(recipes, function(item) return item.recipe and item.recipe.id == 502 end)
assert(apple and apple.item.craftCount == 2)
assert(displayedRow(recipes, function(item) return item.recipe and item.recipe.id == 501 end).item.craftCount == 12)
dropdown(recipes, "Most crafted"):Choose("count")
assert(catalogue.items[1].recipe.name == "Zebra Brew")
dropdown(recipes, "Recipe name"):Choose("name")
dropdown(recipes, "Other"):Choose(otherKey)
assert(#catalogue.items == 1 and catalogue.items[1].recipe.id == 502)
dropdown(recipes, "Enchanting"):Choose(333)
assert(#catalogue.items == 1)
dropdown(recipes, "Character"):Choose(false)
dropdown(recipes, "Profession"):Choose(false)
assert(#catalogue.items == 2)
apple = displayedRow(recipes, function(item) return item.recipe and item.recipe.id == 502 end)
apple.scripts.OnClick(apple)
local recipePage = uiWindow.visiblePage
local function assertRecipesSelected()
  local found = false
  for _, item in ipairs(uiWindow.navItems) do
    if item:IsShown() and not item.entry.identity then
      local selected = item.entry.page == "Recipes"
      assert(item.selection:IsShown() == selected, "Recipe Detail must keep Recipes selected")
      found = found or selected
    end
  end
  assert(found)
end
assert(not UI.IsPinned(502))
assertRecipesSelected()
assert(recipePage ~= recipes and visibleText("Apple Mix") and visibleText("Enchanting"))
assert(recipePage.tabs[recipePage.activeView].selected)
assert(recipePage.history.rows[1].cells[3].column.title == "Timestamp")
assert(recipePage.history.rows[1].cells[3].label.text == UI.DateTime(recipePage.history.items[1].timestamp))
assert(recipePage.history.rows[1].widgets[1].column.title == "Result")
assert(recipePage.history.rows[1].activity.extrasOnly)
local recipeCraft = displayedRow(recipePage, function(item) return item.id == 13 end)
assert(recipeCraft)
recipeCraft.scripts.OnClick(recipeCraft)
assert(uiWindow.visiblePage == sharedDetail and uiWindow.returnPage == recipePage and uiWindow.openCraftId == 13)
button(sharedDetail, "Close").scripts.OnClick()
assert(uiWindow.visiblePage == recipePage and recipePage:IsShown() and not sharedDetail:IsShown())
assertRecipesSelected()
uiWindow:Activate("Logbook")
dropdown(logbook, "TestCrafter"):Choose(currentKey)
dropdown(logbook, "Profession"):Choose(171)
local characterCraft = displayedRow(logbook, function(item) return item.id == 12 end)
assert(characterCraft)
characterCraft.scripts.OnClick(characterCraft)
assert(uiWindow.visiblePage == sharedDetail)
uiWindow:OpenCraft(1)
assert(not visibleText("Ingenuity proc: No"))
assert(not visibleText("Net concentration: 0"))
assert(not visibleText("Reported Ingenuity refund: 9"))
uiWindow:Activate("Logbook")
dropdown(logbook, "Character"):Choose(false)
dropdown(logbook, "Profession"):Choose(false)
uiLedger:BeginCraft(502)
uiWindow:Hide()
local noticeCount = #notices
assert(environment.RecordFixtureResult(uiLedger, { operationID = 15, itemID = 900000, quantity = 1 }))
assert(#notices == noticeCount + 1 and notices[#notices] ==
  "|cffffd100Artisan Logbook:|r Crafted |Hitem:900000|h[#900000]|hx1 from Apple Mix")
noticeCount = #notices
local cachedItemLink = "|cff1eff00|Hitem:123|h[Potion]|h|r"
environment.C_Item = { GetItemInfo = function(id)
  assert(id == 123)
  return "Potion", cachedItemLink
end }
environment.testLoader.NotifyCraft({ outputItem = { id = 123, name = "Potion" }, outputQuantity = 3,
  recipe = { name = "Potion recipe" },
  multicraftBonus = 2, hasIngenuityProc = true, ingenuityRefund = 10,
  reagents = { { returnedQuantity = 3 } } })
assert(#notices == noticeCount + 1 and notices[#notices] ==
  "|cffffd100Artisan Logbook:|r Crafted " .. cachedItemLink ..
  "x3 from Potion recipe (Multicraft +2; Ingenuity +10; Returned material units: 3)")
environment.C_Item.GetItemInfo = function() return nil end
environment.testLoader.NotifyCraft({ outputItem = { id = 123, name = "Potion" }, outputQuantity = 1,
  recipe = { name = "Potion recipe" } })
assert(notices[#notices] ==
  "|cffffd100Artisan Logbook:|r Crafted |Hitem:123|h[Potion]|hx1 from Potion recipe")
do
local savedPopupShow = environment.StaticPopup_Show
local popups = {}
environment.StaticPopup_Show = function(name, text) popups[#popups + 1] = { name = name, text = text } end
environment.testLoader.NotifyCraft({ outputItem = { id = 123, name = "Potion" }, outputQuantity = 1 })
-- The first unknown craft opens a dialog; chat keeps only the ordinary craft line.
assert(notices[#notices]:find("Unknown recipe", 1, true) and
  not notices[#notices]:find("recovery will be attempted after /reload", 1, true))
assert(#popups == 1 and popups[1].name == "ARTISANLOGBOOK_UNKNOWN_CRAFT" and
  popups[1].text:find("couldn't identify the recipe", 1, true))
local unknownDialog = environment.StaticPopupDialogs.ARTISANLOGBOOK_UNKNOWN_CRAFT
assert(unknownDialog.text == "%s" and unknownDialog.button1 == "Reload now" and unknownDialog.button2 == "Later")
local reloaded
local savedReloadUI = environment.ReloadUI
environment.ReloadUI = function() reloaded = true end
unknownDialog.OnAccept()
assert(reloaded)
environment.ReloadUI = savedReloadUI
environment.testLoader.NotifyCraft({ outputItem = { id = 124, name = "Second unknown output" }, outputQuantity = 1 })
assert(notices[#notices]:find("Second unknown output", 1, true) and #popups == 1)
assert(environment.testLoader.UnknownCraftMessage({ recipe = { name = "Potion recipe" },
  requestCorrelationReason = "ownership-quarantine" }):find("Until you reload", 1, true))
environment.StaticPopup_Show = savedPopupShow
end
environment.C_Item = nil
uiWindow:Show()
assert(displayedRow(logbook, function(item) return item.id == 15 end))
uiLedger.wall = function() return 1800000000 - 8 * 86400 end
uiLedger:BeginCraft(501)
assert(environment.RecordFixtureResult(uiLedger, { operationID = 16 }))
uiLedger.wall = environment.GetServerTime
uiWindow:Activate("Logbook")
dropdown(logbook, "All"):Choose(false)
local professionFilter = dropdown(logbook, "Enchanting")
professionFilter:Choose(false)
dropdown(logbook, "30 days"):Choose(30)
assert(#history.items == 16)
dropdown(logbook, "7 days"):Choose(7)
assert(#history.items == 15)
dropdown(logbook, "Today"):Choose(1)
assert(#history.items == 15)
local today = math.floor(environment.GetServerTime() / 86400) * 86400
local from, to = uiAddon.UI.Range(environment.GetServerTime(), 1)
assert(from == today and to == today + 86400)
dropdown(logbook, "30 days"):Choose(30)
uiLedger.wall = function() return 1800000000 - 40 * 86400 end
uiLedger:BeginCraft(502)
assert(environment.RecordFixtureResult(uiLedger, { operationID = 17 }))
uiLedger.wall = environment.GetServerTime
assert(#history.items == 16)
dropdown(logbook, "90 days"):Choose(90)
assert(#history.items == 17)
dropdown(logbook, "30 days"):Choose(30)
uiWindow:Activate("Settings")
uiWindow:Activate("Character", { key = currentKey, name = "TestCrafter" })
assert(#uiWindow.pages.Character.professionSlots == 2)
assert(uiWindow.pages.Character.professionSlots[1].entry.details and uiWindow.pages.Character.professionSlots[2].entry.details)
uiWindow:Activate("Settings")
local settings = uiWindow.pages.Settings
local retentionInput
for _, frame in ipairs(frames) do
  if frame.parent == settings and frame.kind == "EditBox" then retentionInput = frame end
end
assert(retentionInput and retentionInput.text == "60" and visibleText("Craft history: 17 crafts"))
retentionInput:SetText("1")
button(settings, "Save").scripts.OnClick()
assert(uiLedger.database.retentionDays == 1)
assert(not pcall(button, settings, "Prune now"))
assert(environment.ArtisanLogbookManagement.Prune())
assert(#uiLedger.database.crafts == 15)
assert(#uiLedger.database.craftSeries == 5)
assert(not pcall(button, settings, "Clear history"))
assert(environment.ArtisanLogbookManagement.Clear())
assert(#uiLedger.database.crafts == 0 and #uiLedger.database.craftSeries == 0)
uiWindow.pages.Logbook.dirty = true
uiWindow:Activate("Logbook")
uiWindow.pages.Overview.dirty = true
uiWindow:Activate("Overview")
assert(chart.total.text:find("0 crafts", 1, true))
assert(chart.empty:IsShown() and history.empty:IsShown())
uiWindow.pages.Recipes.dirty = true
uiWindow:Activate("Recipes")
assert(not displayedRow(recipes, function() return true end))
assert(catalogue.empty:IsShown())
for index = 1, 45 do
  uiLedger:BeginCraft(501)
  assert(environment.RecordFixtureResult(uiLedger, { operationID = 1000 + index }))
end
uiWindow:Activate("Logbook")
assert(#history.items == 40)
history.scroll:SetVerticalScroll(10000)
history.scroll.scripts.OnVerticalScroll(history.scroll)
assert(#history.items == 45)
history.scroll.scripts.OnVerticalScroll(history.scroll)
assert(#history.items == 45)
history.scroll:SetVerticalScroll(210)
uiWindow:Activate("Overview")
dropdown(overview.content, "7 days"):Choose(7)
uiWindow:Activate("Logbook")
assert(#history.items == 45 and history.scroll:GetVerticalScroll() == 210)
assert(dropdown(logbook, "30 days").value == 30)
uiWindow:OpenCraft(history.items[1].id)
uiWindow.escapeFrame:Hide()
assert(uiWindow:IsShown() and not uiWindow.craftDetailWindow:IsShown())
assert(uiWindow.visiblePage == logbook and #history.items == 45 and history.scroll:GetVerticalScroll() == 210)
uiWindow.escapeFrame:Hide()
assert(not uiWindow:IsShown() and not uiWindow.modalShade:IsShown())
uiWindow:Show()
assert(history.scroll:GetVerticalScroll() == 210)
local characterPage, professionPage = uiWindow.pages.Character, uiWindow.pages.Profession
uiWindow:Activate("Character", { key = currentKey, name = "TestCrafter", classFile = "MAGE" })
assert(characterPage.chart.total.text == "45 crafts" and #characterPage.professionSlots == 2)
assert(characterPage.professionSlots[1].entry.details.skillLineId == 171)
assert(characterPage.professionSlots[2].entry.details == nil)
assert(characterPage.professionSlots[1]:IsShown() and not characterPage.professionSlots[2]:IsShown())
assert(not characterPage.professionSlots[1].label:IsShown())
characterPage.professionSlots[1].scripts.OnEnter(characterPage.professionSlots[1])
assert(environment.GameTooltip.text == "Alchemy")
dropdown(characterPage.content, "7 days"):Choose(7)
assert(characterPage.scroll == nil and characterPage.tabbed)
characterPage.tabbed:Select("Craft History")
characterPage.history.scroll:SetVerticalScroll(85)
uiWindow:Activate("Character", { key = "missing", name = "Missing" })
assert(characterPage.chart.total.text == "0 crafts")
assert(characterPage.professionSlots[1].entry.details == nil and characterPage.professionSlots[2].entry.details == nil)
uiWindow:Activate("Character", { key = currentKey, name = "TestCrafter" })
assert(dropdown(characterPage.content, "7 days").value == 7 and characterPage.history.scroll:GetVerticalScroll() == 85)
assert(characterPage.tabbed.activeView == "Craft History")
uiWindow:Activate("Profession", { skillLineId = 171, name = "Alchemy" })
assert(professionPage.chart.total.text == "45 crafts" and #professionPage.history.items == 40)
professionPage.history.scroll:SetVerticalScroll(95)
uiWindow:OpenCraft(professionPage.history.items[1].id)
uiWindow.craftDetailWindow:Hide()
assert(uiWindow.visiblePage == professionPage and professionPage.history.scroll:GetVerticalScroll() == 95)
uiWindow:Activate("Recipes")
dropdown(recipes, "Sort"):Choose("profession")
assert(catalogue.items[1].profession.name == "Alchemy")
uiWindow:OpenRecipe(catalogue.items[1].recipe)
button(uiWindow.pages.Recipe.content, "Pin recipe").scripts.OnClick()
local pinNav
for _, item in ipairs(uiWindow.navItems) do
  if item:IsShown() and item.entry.page == "Recipe" and item.entry.identity.id == 501 then pinNav = item end
end
assert(pinNav and UI.IsPinned(501))
assertRecipesSelected()
uiWindow:Activate("Recipes")
dropdown(recipes, "All"):Choose(otherKey)
assert(#catalogue.items == 0)
pinNav.scripts.OnClick(pinNav)
assert(uiWindow.activeTab == "Recipe" and uiWindow.pages.Recipe.recipe.id == 501)
assertRecipesSelected()
button(uiWindow.pages.Recipe.content, "Unpin recipe").scripts.OnClick()
assert(not UI.IsPinned(501))
assertRecipesSelected()
uiWindow:Activate("Overview")
local selectedCrafts = overview.summary.totals.craftCount
local expectedOverviewZero = UI.ResourcefulnessPresentation({ craftCount = selectedCrafts, resourcefulnessProcCount = 0 })
assert(overview.summary.tiles[5].value.text == expectedOverviewZero)
assert(overview.summary.tiles[5].note.text == (selectedCrafts > 0 and "0 / " .. UI.Number(selectedCrafts) or "No crafts"))
uiWindow:Activate("Logbook")
print("PASS sidebar destinations, independent filters, list preservation, pins and modal Escape")
local present = environment.GetServerTime
environment.GetServerTime = function() return 1800000000 + 40 * 86400 end
dropdown(logbook, "30 days"):Choose(30)
assert(#history.items == 0 and history.scroll:GetVerticalScroll() == 0)
environment.GetServerTime = present
print("PASS unified Logbook, Recipes, filters, scrolling, detail and Settings (mocked)")

do
  local core = reload(nil)
  local ledger = core.ledger
  local api = environment.ArtisanLogbookAPI
  local now = environment.GetServerTime()
  local professions = {
    { id = 171, name = "Alchemy", days = 0 },
    { id = 164, name = "Blacksmithing", days = 45 },
    { id = 129, name = "First Aid", days = 0 },
    { id = 185, name = "Cooking", days = 0 },
    { id = 356, name = "Fishing", days = 0 },
    { id = 794, name = "Archaeology", days = 0 },
  }
  for index, profession in ipairs(professions) do
    local professionId = assert(ledger:AddDimension("profession", profession.id, { name = profession.name }))
    local recipeId = 9500 + index
    assert(ledger:AddDimension("recipe", recipeId, { name = profession.name .. " recipe", professionId = professionId }))
    ledger.wall = function() return now - profession.days * 86400 end
    ledger:BeginCraft(recipeId)
    assert(environment.RecordFixtureResult(ledger, { operationID = index, quantity = 1 }))
  end
  ledger.wall = environment.GetServerTime
  local character = api.GetCharacters()[1]
  assert(#api.GetProfessions(character.key) == 6)
  local ui = loadUI()
  local window, page = ui.productionWindow, ui.productionWindow.pages.Character
  window:Show()
  window:Activate("Character", character)
  local function assertPrimarySlots()
    assert(#page.professionSlots == 2)
    local first = page.professionSlots[1].entry.details
    local second = page.professionSlots[2].entry.details
    assert(first and second, "Both recorded primary professions must remain visible")
    assert(first.skillLineId == 164 and second.skillLineId == 171,
      "Slots must use stable all-history primary professions, excluding secondary professions")
    assert(page.professionSlots[1]:IsShown() and page.professionSlots[2]:IsShown())
    assert(not page.professionSlots[1].label:IsShown() and not page.professionSlots[2].label:IsShown())
  end
  assertPrimarySlots()
  assert(page.summary.totals.craftCount == 5 and #page.topRecipes.items == 5)
  dropdown(page.content, "90 days"):Choose(90)
  assertPrimarySlots()
  assert(page.chart.total.text == "6 crafts" and page.summary.totals.craftCount == 6)
  assert(not page.craftBreakdown and not page.craftBreakdownHover)
  assert(page.summary.tiles[1].value.text:find("Alchemy: 1", 1, true))
  assert(page.summary.tiles[2].value.text:find("Alchemy: 1", 1, true))
  dropdown(page.content, "Today"):Choose(1)
  assertPrimarySlots()
  assert(page.chart.total.text == "5 crafts" and page.summary.totals.craftCount == 5)
  for _, row in ipairs(page.topRecipes.items) do assert(row.recipe.id ~= 9502) end
  dropdown(page.content, "7 days"):Choose(7)
  dropdown(page.content, "Alchemy"):Choose(171)
  assertPrimarySlots()
  assert(page.summary.totals.craftCount == 1 and #page.topRecipes.items == 1)
  assert(page.summary.tiles[1].value.text == "1" and page.summary.tiles[2].value.text == "1")
  page.history.scroll:SetVerticalScroll(85)
  window:Activate("Character", { key = "missing", name = "Missing" })
  assert(not page.professionSlots[1].entry.details and not page.professionSlots[2].entry.details)
  assert(not page.professionSlots[1]:IsShown() and not page.professionSlots[2]:IsShown())
  window:Activate("Character", character)
  assertPrimarySlots()
  assert(dropdown(page.content, "7 days").value == 7 and dropdown(page.content, "Alchemy").value == 171)
  assert(page.history.scroll:GetVerticalScroll() == 85)
  assert(ledger:Prune(now + 400 * 86400))
  assert(#api.GetCrafts().crafts == 0)
  local serverTime = environment.GetServerTime
  environment.GetServerTime = function() return now + 400 * 86400 end
  dropdown(page.content, "Today"):Choose(1)
  assertPrimarySlots()
  assert(page.chart.total.text == "0 crafts" and #page.topRecipes.items == 0)
  environment.GetServerTime = serverTime
  local tailoring = assert(ledger:AddDimension("profession", 197, { name = "Tailoring" }))
  assert(ledger:AddDimension("recipe", 9507, { name = "Tailoring recipe", professionId = tailoring }))
  ledger:BeginCraft(9507)
  assert(environment.RecordFixtureResult(ledger, { operationID = 7, quantity = 1 }))
  assert(#api.GetProfessions(character.key) == 7)
  assertPrimarySlots()
  page.professionSlots[1].scripts.OnClick(page.professionSlots[1])
  assert(window.activeTab == "Profession" and window.identity.skillLineId == 164)
  window:Hide()
  print("PASS character primary professions survive period/profession filters, state restoration and detail pruning")
end

  do
    local core = reload(nil)
    local ledger = core.ledger
    for index = 1, 45 do
      ledger:AddDimension("recipe", 9600 + index, { name = string.format("Recipe %02d", index) })
      ledger:BeginCraft(9600 + index)
      assert(environment.RecordFixtureResult(ledger, { operationID = index }))
    end
    local ui = loadUI()
    local window = ui.productionWindow
    window:Show(); window:Activate("Recipes")
    local page = window.pages.Recipes
    assert(#page.catalogue.items == 40)
    page.searchInput:SetText("Recipe 45")
    page.searchInput.scripts.OnTextChanged(page.searchInput)
    page.catalogue:LoadNext()
    assert(#page.catalogue.items == 45)
    page.searchInput.scripts.OnUpdate(page.searchInput, .3)
    assert(#page.catalogue.items == 1 and page.catalogue.items[1].recipe.id == 9645)
    window:Activate("Overview"); window:Activate("Recipes")
    assert(page.searchInput:GetText() == "Recipe 45" and #page.catalogue.items == 1)
    page.searchInput:SetText("")
    page.searchInput.scripts.OnTextChanged(page.searchInput)
    page.searchInput.scripts.OnEnterPressed(page.searchInput)
    assert(#page.catalogue.items == 40 and not page.searchInput.scripts.OnUpdate)
    window:Hide()
    print("PASS recipe search spans lazy pages and survives navigation")
  end

do
  local core = reload(nil)
  local ledger = core.ledger
  for index = 1, 85 do
    ledger:AddDimension("recipe", 9650 + index, { name = string.format("Recipe %02d", index) })
    local count = index == 1 and 44 or index == 2 and 19 or 1
    for craftIndex = 1, count do
      ledger:BeginCraft(9650 + index)
      assert(environment.RecordFixtureResult(ledger, { operationID = index * 100 + craftIndex }))
    end
  end
  local ui = loadUI()
  local window = ui.productionWindow
  window:Show()
  for _, destination in ipairs({ "Overview", "Recipes" }) do
    window:Activate(destination)
    local page = window.pages[destination]
    local list = page.topRecipes or page.catalogue
    assert(#list.items == 40 and list.items[1].craftCount == 44 and list.items[2].craftCount == 19)
    list.scroll.SetVerticalScroll = function(self, offset)
      local changed = offset ~= self:GetVerticalScroll()
      methods.SetVerticalScroll(self, offset)
      if changed then self.scripts.OnVerticalScroll(self, offset) end
    end
    list.child.SetHeight = function(self, value)
      methods.SetHeight(self, value)
      local maximum = math.max(0, value - list.scroll:GetHeight())
      if list.scroll:GetVerticalScroll() > maximum then list.scroll:SetVerticalScroll(maximum) end
    end
    list.scroll:SetVerticalScroll(180)
    local items = list.items
    list.worker.scripts.OnUpdate(list.worker)
    assert(#list.items == 40, destination .. ": enrichment must not load a page during repaint")
    assert(list.items == items and list.scroll:GetVerticalScroll() == 180)
    for index, row in ipairs(list.rows) do
      if row.item then assert(row.item == list.items[index]) end
    end
    list:LoadNext()
    assert(#list.items == 80)
    list:LoadNext()
    assert(#list.items == 85 and list.finish:IsShown())
    local childHeight = list.child:GetHeight()
    while list.worker.scripts.OnUpdate do list.worker.scripts.OnUpdate(list.worker) end
    assert(#list.items == 85 and list.items == items and list.finish:IsShown())
    assert(list.child:GetHeight() == childHeight and list.scroll:GetVerticalScroll() == 180)
    local seen = {}
    for index, row in ipairs(list.items) do
      assert(not seen[row.recipe.id], destination .. ": duplicate recipe")
      seen[row.recipe.id] = true
      assert(row.totals.craftCount == row.craftCount and list.rows[index].item == row)
      assert(list.rows[index].cells[2].label.text == ui.UI.Number(row.craftCount))
      if index > 1 then assert(list.items[index - 1].craftCount >= row.craftCount) end
    end
  end
  window:Hide()
  print("PASS most-crafted ordering survives enrichment and native scroll callbacks across pages")
end

do
  local core = reload(nil)
  local ledger = core.ledger
  for _, recipeId in ipairs({ 9741, 9742, 9743 }) do
    ledger:AddDimension("recipe", recipeId, { name = "Proc recipe " .. recipeId })
    for index = 1, 20 do
      assert(ledger:SubmitCraft(recipeId, 1, false))
      ledger:BeginCraft(recipeId)
      local returns
      if recipeId == 9741 then
        returns = index <= 5 and { { reagent = { itemID = 8 }, quantity = 1 } } or {}
      elseif recipeId == 9742 then returns = {}
      elseif index <= 8 then returns = { { reagent = { itemID = 8 }, quantity = 1 } }
      else returns = { { reagent = { itemID = 8 } } } end
      assert(environment.RecordFixtureResult(ledger, { operationID = recipeId * 100 + index, itemID = 900000, quantity = 1,
        resourcesReturned = returns,
        multicraft = 0, hasIngenuityProc = false }))
    end
  end
  local ui = loadUI()
  local window = ui.productionWindow
  window:Show()
  for _, destination in ipairs({ "Overview", "Recipes" }) do
    window:Activate(destination)
    local page = window.pages[destination]
    local list = page.topRecipes or page.catalogue
    while list.worker.scripts.OnUpdate do list.worker.scripts.OnUpdate(list.worker) end
    local expected = { [9741] = "25%", [9742] = "0%", [9743] = "40%" }
    for _, row in ipairs(list.rows) do
      if row.item then
        local resource
        for _, cell in ipairs(row.cells) do if cell.column.title == "Resourcefulness" then resource = cell end end
        assert(resource and resource.label.text == expected[row.item.recipe.id])
        for _, cell in ipairs(row.cells) do
          if cell.column.title == "Multicraft" or cell.column.title == "Ingenuity" then assert(cell.label.text == "") end
        end
        if row.item.recipe.id == 9743 then
          row.scripts.OnEnter(row)
          local tooltip = table.concat(environment.GameTooltip.lines, "\n")
          assert(tooltip:find("Resourcefulness: 100.0%", 1, true), tooltip)
          assert(tooltip:find("8/20 authoritative", 1, true), tooltip)
        end
      end
    end
  end
  window:Hide()
  print("PASS recipe Resourcefulness shows measured mixed rates or known procs without treating missing outcomes as failures")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  local now = environment.GetServerTime()
  ledger:AddDimension("recipe", 9901, { name = "Quality recipe", maxQuality = 3 })
  ledger:AddDimension("recipe", 9902, { name = "Second recipe", maxQuality = 3 })
  for index = 1, 3 do ledger:AddDimension("item", 6000 + index, { name = "Quality " .. index .. " result" }) end
  local function record(recipeId, itemId, quality, quantity, operation)
    ledger:BeginCraft(recipeId)
    return assert(environment.RecordFixtureResult(ledger, { operationID = operation, itemID = itemId, craftingQuality = quality,
      quantity = quantity, multicraft = 0, concentrationSpent = quality and quality * 10 or nil,
      hasIngenuityProc = false, resourcesReturned = {} }))
  end
  ledger.wall = function() return now - 40 * 86400 end
  record(9901, 6001, 1, 7, 1)
  ledger.wall = environment.GetServerTime
  local firstCharacter = api.GetCharacters()[1].key
  for index = 1, 105 do
    record(9901, index <= 50 and 6001 or index <= 100 and 6002 or 6003,
      index <= 50 and 1 or index <= 100 and 2 or nil, 1, index + 1)
  end
  ledger:CreateSession({ characterName = "Other quality crafter", characterGUID = "Player-quality-other" })
  record(9901, 6003, 3, 4, 107)
  record(9902, 6002, 2, 2, 108)
  local ui = loadUI()
  local window = ui.productionWindow
  window:Show(); window:OpenRecipe({ id = 9901, name = "Quality recipe", maxQuality = 3 })
  local pane = window.recipeOutcomes
  local queries, originalCrafts = 0, api.GetCrafts
  api.GetCrafts = function(filter, options)
    if options.limit == 100 then queries = queries + 1 end
    return originalCrafts(filter, options)
  end
  pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker)
  assert(queries == 1 and pane.qualityWorker.scripts.OnUpdate)
  pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker)
  assert(queries == 2 and not pane.qualityWorker.scripts.OnUpdate)
  assert(#pane.qualityRows == 4 and pane.qualityCraftCount == 101)
  assert(pane.qualityRows[1].quality == 1 and pane.qualityRows[1].quantity == 50)
  assert(pane.qualityRows[2].quality == 2 and pane.qualityRows[2].quantity == 50)
  assert(pane.qualityRows[3].quality == 3 and pane.qualityRows[3].quantity == 4)
  assert(pane.qualityRows[1].craftCount == 50 and pane.qualityRows[1].concentrationSpent == 500)
  assert(pane.qualityRows[2].concentrationSpent == 1000 and pane.qualityRows[2].concentrationObservedCount == 50)
  assert(pane.qualityList.columns[1].width < pane.qualityList.columns[2].width * 5)
  assert(pane.qualityList.columns[2].title == "Crafts" and pane.qualityList.columns[5].title == "Concentration")
  assert(pane.qualityRows[4].quality == nil and pane.qualityRows[4].quantity == 5)
  assert(pane.tiles[2].value.text == "109" and pane.qualityStatus.text:find("101 crafts of 106", 1, true))
  pane.qualityList.rows[1].widgets[1].widget.scripts.OnEnter(pane.qualityList.rows[1].widgets[1].widget)
  assert(environment.GameTooltip.itemId == 6001)
  dropdown(pane, "All time"):Choose(false)
  while pane.qualityWorker.scripts.OnUpdate do pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker) end
  assert(pane.qualityRows[1].quantity == 57 and pane.tiles[2].value.text == "116")
  dropdown(pane, "TestCrafter"):Choose(firstCharacter)
  while pane.qualityWorker.scripts.OnUpdate do pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker) end
  assert(#pane.qualityRows == 3 and pane.qualityCraftCount == 101)
  assert(pane.tiles[2].value.text == "112")
  dropdown(pane, "Today"):Choose(1)
  while pane.qualityWorker.scripts.OnUpdate do pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker) end
  assert(pane.qualityRows[1].quantity == 50)
  pane:Refresh()
  pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker)
  window:OpenRecipe({ id = 9902, name = "Second recipe", maxQuality = 3 })
  while pane.qualityWorker.scripts.OnUpdate do pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker) end
  assert(#pane.qualityRows == 1 and pane.qualityRows[1].quantity == 2)
  ledger:Prune(now + 61 * 86400)
  pane:Refresh()
  while pane.qualityWorker.scripts.OnUpdate do pane.qualityWorker.scripts.OnUpdate(pane.qualityWorker) end
  assert(#pane.qualityRows == 0 and pane.tiles[2].value.text == "2")
  assert(pane.qualityStatus.text:find("0 crafts of 1", 1, true))
  api.GetCrafts = originalCrafts
  window:Hide()
  print("PASS recipe quality totals are scoped, paged, cancellable and honest after detail pruning")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  environment.ArtisanLogbookUISettings.hiddenRecipes = {}
  environment.ArtisanLogbookUISettings.pinnedRecipes = {}
  environment.ArtisanLogbookUISettings.hideUnknownCrafts = nil
  environment.ArtisanLogbookUISettings.showUnknownCrafts = nil
  environment.ArtisanLogbookUISettings.showHiddenRecipesInLogbook = nil
  ledger:AddDimension("profession", 171, { name = "Alchemy" })
  ledger:AddDimension("item", 6401, { name = "Shared herb" })
  for _, entry in ipairs({ { 10051, "Midnight Prospecting" }, { 10052, "Potion" }, { 10053, "Mulching" } }) do
    ledger:AddDimension("recipe", entry[1], { name = entry[2], professionId = 171 })
  end
  local function record(recipeId, count)
    for _ = 1, count do
      ledger:SubmitCraft(recipeId, 1, false, nil, { { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 6401 } } })
      assert(environment.RecordFixtureResult(ledger, { quantity = 1, resourcesReturned = { { reagent = { itemID = 6401 }, quantity = 1 } } }))
    end
  end
  record(10052, 5); record(10051, 85); record(10053, 20)
  local function serializeFacts(value)
    if type(value) ~= "table" then return type(value) .. ":" .. tostring(value) end
    local keys, parts = {}, {}
    for key in pairs(value) do keys[#keys + 1] = key end
    table.sort(keys, function(left, right) return tostring(left) < tostring(right) end)
    for _, key in ipairs(keys) do parts[#parts + 1] = serializeFacts(key) .. "=" .. serializeFacts(value[key]) end
    return "{" .. table.concat(parts, ";") .. "}"
  end
  local databaseBefore = serializeFacts(ledger.database)
  local ui = loadUI()
  local window, helpers = ui.productionWindow, ui.UI
  assert(helpers.TogglePin({ id = 10051, name = "Midnight Prospecting" }))
  window:Show(); window:Activate("Recipes")
  local catalogue = window.pages.Recipes.catalogue
  local function recipeRow(recipeId)
    for _, row in ipairs(catalogue.rows) do if row.item and row.item.recipe.id == recipeId then return row end end
    error("Missing recipe catalogue row " .. recipeId)
  end
  local function toggleCatalogue(recipeId, hidden)
    local control
    for _, entry in ipairs(recipeRow(recipeId).widgets) do
      if entry.column.title == "Actions" then control = entry.widget.hide end
    end
    assert(control, "Missing independent Hide widget")
    assert(control:GetWidth() <= 60 and control:GetHeight() <= 28)
    if helpers.IsRecipeHidden(recipeId) ~= hidden then control.scripts.OnClick(control) end
    assert(window.activeTab == "Recipes", "Hide navigated away from the recipe list")
  end
  local function finishList(list)
    local framesRun = 0
    while list.pageLoader.scripts.OnUpdate or list.scripts.OnUpdate do
      framesRun = framesRun + 1
      assert(framesRun < 30, "Filtered list did not finish")
      if list.pageLoader.scripts.OnUpdate then list.pageLoader.scripts.OnUpdate(list.pageLoader) end
      if list.scripts.OnUpdate then list.scripts.OnUpdate(list) end
    end
  end
  local function finishAllPages(list)
    local framesRun = 0
    while not list.finish:IsShown() do
      framesRun = framesRun + 1
      assert(framesRun < 30, "Craft page continuation did not finish")
      if list.pageLoader.scripts.OnUpdate then list.pageLoader.scripts.OnUpdate(list.pageLoader)
      else list:LoadNext() end
    end
  end
  toggleCatalogue(10051, true); toggleCatalogue(10053, true)
  assert(#catalogue.items == 3 and helpers.IsRecipeHidden(10051) and helpers.IsPinned(10051))
  assert(helpers.IsRecipeHidden(10051))
  local pinControl
  for _, entry in ipairs(recipeRow(10051).widgets) do
    if entry.column.title == "Actions" then pinControl = entry.widget.pin end
  end
  assert(pinControl and pinControl:GetWidth() <= 60 and pinControl:GetHeight() <= 28,
    "Recipe list needs an independent compact Pin widget")
  pinControl.scripts.OnClick(pinControl)
  assert(not helpers.IsPinned(10051) and helpers.IsRecipeHidden(10051) and window.activeTab == "Recipes")
  pinControl.scripts.OnClick(pinControl)
  assert(helpers.IsPinned(10051) and helpers.IsRecipeHidden(10051) and window.activeTab == "Recipes")
  window:Activate("Overview")
  local overview = window.pages.Overview
  assert(#overview.topRecipes.items == 1 and overview.topRecipes.items[1].recipe.id == 10052)
  assert(overview.summary.tiles[6].value.text == "Potion" and overview.summary.totals.craftCount == 110)
  assert(serializeFacts(ledger.database) == databaseBefore, "Hiding changed Core data")
  local unknownCraft = assert(environment.RecordFixtureResult(ledger, { itemID = 900100, quantity = 1,
    resourcesReturned = {} }))
  assert(unknownCraft.recipeId == nil)
  databaseBefore = serializeFacts(ledger.database)
  local originalCrafts, pageQueries = api.GetCrafts, 0
  api.GetCrafts = function(filter, options)
    assert(filter.hiddenRecipes == nil and options.hiddenRecipes == nil)
    if options.limit == 40 then pageQueries = pageQueries + 1 end
    return originalCrafts(filter, options)
  end
  window:Activate("Logbook")
  local logbook = window.pages.Logbook.history
  local visibility = window.pages.Logbook.craftVisibility
  assert(visibility.selected.showUnknownRecipes == false and visibility.selected.showHiddenRecipes == false)
  local menuItems, addMenuButton = {}, environment.UIDropDownMenu_AddButton
  environment.UIDropDownMenu_AddButton = function(info) menuItems[#menuItems + 1] = info end
  visibility.initialize(visibility)
  environment.UIDropDownMenu_AddButton = addMenuButton
  assert(#menuItems == 2 and menuItems[1].isNotRadio and menuItems[1].keepShownOnClick and not menuItems[1].checked)
  assert(menuItems[2].isNotRadio and menuItems[2].keepShownOnClick and not menuItems[2].checked)
  assert(pageQueries == 1 and #logbook.items == 0 and logbook.pageLoader.scripts.OnUpdate)
  logbook.pageLoader.scripts.OnUpdate(logbook.pageLoader)
  assert(pageQueries == 2 and #logbook.items == 0 and logbook.pageLoader.scripts.OnUpdate)
  logbook.pageLoader.scripts.OnUpdate(logbook.pageLoader)
  finishList(logbook)
  assert(pageQueries == 3 and #logbook.items == 5 and logbook.finish:IsShown())
  for _, row in ipairs(logbook.items) do assert(row.recipe.id == 10052) end
  visibility:SetSelected("showHiddenRecipes", true)
  finishAllPages(logbook)
  assert(#logbook.items == 110, #logbook.items .. " / " .. tostring(visibility.selected.showHiddenRecipes) ..
    " / " .. tostring(helpers.CraftVisibilityOptions().showHiddenRecipes))
  local sawHidden, sawUnknown = false, false
  for _, row in ipairs(logbook.items) do
    sawHidden = sawHidden or row.recipe.id == 10051
    sawUnknown = sawUnknown or row.recipe == nil
  end
  assert(sawHidden and not sawUnknown)
  visibility:SetSelected("showHiddenRecipes", false)
  visibility:SetSelected("showUnknownRecipes", true)
  finishAllPages(logbook)
  assert(#logbook.items == 6)
  sawUnknown = false
  for _, row in ipairs(logbook.items) do sawUnknown = sawUnknown or row.recipe == nil end
  assert(sawUnknown)
  visibility:SetSelected("showUnknownRecipes", false)
  finishAllPages(logbook)
  assert(#logbook.items == 5)
  local character = api.GetCharacters()[1]
  for _, destination in ipairs({ { "Character", character }, { "Profession", { skillLineId = 171, name = "Alchemy" } } }) do
    window:Activate(destination[1], destination[2])
    local page = window.pages[destination[1]]
    finishList(page.history)
      assert(#page.history.items == 5 and #page.topRecipes.items == 1,
        #page.history.items .. " / " .. #page.topRecipes.items .. " / " .. tostring(helpers.CraftVisibilityOptions().showUnknownRecipes))
    assert(page.topRecipes.items[1].recipe.id == 10052)
  end
  window:Activate("Reagent", { id = 6401, name = "Shared herb" })
  local reagent = window.pages.Reagent
  while reagent.worker.scripts.OnUpdate do reagent.worker.scripts.OnUpdate(reagent.worker) end
  finishList(reagent.history); finishList(reagent.recipes)
  assert(#reagent.history.items == 5 and #reagent.recipes.items == 1 and reagent.recipes.items[1].recipe.id == 10052)
  window:OpenRecipe({ id = 10051, name = "Midnight Prospecting" })
  local recipe = window.pages.Recipe
  finishList(recipe.history)
  assert(recipe.hiddenButton.text == "Show recipe" and #recipe.history.items == 0)
  local pinButton = button(recipe.content, "Unpin recipe")
  assert(recipe.hiddenButton.template == pinButton.template and recipe.hiddenButton:GetWidth() == pinButton:GetWidth())
  assert(recipe.hiddenButton.y == pinButton.y and recipe.hiddenButton.x + recipe.hiddenButton:GetWidth() + 8 == pinButton.x)
  assert(recipe.outcomes.tiles[1].value.text == "85")
  recipe.hiddenButton.scripts.OnClick(recipe.hiddenButton)
  finishList(recipe.history)
  assert(not helpers.IsRecipeHidden(10051) and #recipe.history.items == 40)
  assert(recipe.hiddenButton.text == "Hide recipe")
  window:Activate("Recipes")
  assert(#catalogue.items == 3 and not recipeRow(10051).widgets[2].widget:GetChecked())
  toggleCatalogue(10051, true); toggleCatalogue(10052, true)
  assert(recipe.hiddenButton.text == "Show recipe")
  window:Activate("Overview")
  assert(#overview.topRecipes.items == 0 and overview.summary.tiles[6].value.text == "-")
  assert(overview.summary.tiles[6].note.text == "No visible recipes")
  assert(overview.topRecipes.hiddenCount == 3 and overview.topRecipes.empty.text == "No recipes in this period (3 hidden)")
  local hiddenTable = helpers.RecipeTable(environment.CreateFrame("Frame"), 0, 0, 700, 150, function() end)
  hiddenTable:Render({ { recipe = { id = 10051 }, craftCount = 85 } }, {})
  assert(hiddenTable.hiddenCount == 1 and hiddenTable.empty.text == "No recipes in this period (1 hidden)")
  window:Activate("Profession", { skillLineId = 171, name = "Alchemy" })
  local professionRecipes = window.pages.Profession.topRecipes
  assert(professionRecipes.empty:IsShown() and professionRecipes.empty.text == "No recipes in this period (3 hidden)")
  dropdown(window.pages.Profession, "Custom dates"):Choose("custom")
  local professionPeriod = window.pages.Profession.filters.period
  professionPeriod.state.customFrom, professionPeriod.state.customTo = 0, 86400
  window.pages.Profession:Refresh(true)
  assert(professionRecipes.hiddenCount == 0 and professionRecipes.empty.text == "No recipes in this period")
  dropdown(window.pages.Profession, "30 days"):Choose(30)
  assert(professionRecipes.hiddenCount == 3)
  window:Activate("Logbook"); finishList(logbook)
  assert(#logbook.items == 0 and logbook.empty:IsShown() and not logbook.empty.text:find("Loading", 1, true))
  window:Activate("Recipes"); toggleCatalogue(10052, false)
  window:Activate("Overview")
  assert(#overview.topRecipes.items == 1 and overview.topRecipes.items[1].recipe.id == 10052)
  assert(overview.topRecipes.hiddenCount == 2 and not overview.topRecipes.empty:IsShown())
  api.GetCrafts = originalCrafts
  for recipeId = 11001, 11007 do assert(helpers.SetRecipeHidden(recipeId, true)) end
  assert(helpers.IsRecipeHidden(11007), "Hiding must not inherit the five-pin limit")
  assert(serializeFacts(ledger.database) == databaseBefore, "Hiding changed Core data")
  assert(#api.GetCrafts(nil, { limit = 200 }).crafts == 111)
  assert(#api.GetRecipeSummaries().recipes == 3)
  window:Hide()
  local reloaded = loadUI()
  assert(reloaded.UI.IsRecipeHidden(10051) and reloaded.UI.IsRecipeHidden(10053) and not reloaded.UI.IsRecipeHidden(10052))
  assert(reloaded.UI.IsPinned(10051))
  reloaded.productionWindow:Show(); reloaded.productionWindow:Activate("Recipes")
  assert(#reloaded.productionWindow.pages.Recipes.catalogue.items == 3)
  reloaded.productionWindow:Hide()
  print("PASS UI-only recipe hiding, both toggles, all list contexts, bounded hidden-only paging and preference reload")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  environment.ArtisanLogbookUISettings.trivialReagents = {}
  local ui = loadUI()
  local window, helpers = ui.productionWindow, ui.UI
  local page, list = window.pages.Reagents, window.pages.Reagents.catalogue
  assert(list.columns[1].width < 600 and list.columns[2].title == "Profession" and list.columns[2].width == 180)
  assert(list.columns[4].title == "Input" and list.columns[6].title == "Saved share")
  local tooltipOwner = environment.CreateFrame("Frame")
  local function reagentTooltip(row)
    ui.UI.ReagentSummaryTooltip(tooltipOwner, row)
    local lines = { environment.GameTooltip.text }
    for _, line in ipairs(environment.GameTooltip.lines) do lines[#lines + 1] = line end
    for _, entry in ipairs(environment.GameTooltip.rows or {}) do
      lines[#lines + 1] = entry.label .. " " .. entry.value
    end
    return table.concat(lines, "\n")
  end
  local partialSummary = { item = { id = 246448, name = "Artisan's Ledger" }, recipeCount = 3,
    professions = { { name = "Alchemy" }, { name = "Enchanting" }, { name = "Inscription" } },
    allocatedQuantity = 3, allocationComplete = false, allocationUnknownCount = 4,
    returnedQuantity = nil, returnComplete = false, returnUnknownCount = 5,
    matchedCraftCount = 0, matchedAllocatedQuantity = nil, matchedReturnedQuantity = nil }
  local partialText = reagentTooltip(partialSummary)
  assert(environment.GameTooltip.text == "Artisan's Ledger" and environment.GameTooltip.clamped)
  assert(partialText:find("Input: 3 recorded", 1, true) and partialText:find("Returned: -", 1, true), partialText)
  assert(partialText:find("Coverage is incomplete; input total may be higher; savings unavailable.", 1, true), partialText)
  assert(not partialText:find("4 crafts", 1, true) and not partialText:find("5 crafts", 1, true) and
    not partialText:find("About these amounts", 1, true), partialText)
  local coverageLine
  for _, line in ipairs(environment.GameTooltip.lines) do
    if line:find("Coverage is incomplete", 1, true) then coverageLine = line end
  end
  assert(coverageLine and environment.GameTooltip.lineStyles[coverageLine][1] == ui.UI.Tooltip.colors.muted[1])
  for _, internal in ipairs({ "Profession", "Recipes", "Ignore", "gross requirements", "quality may not be identified" }) do
    assert(not partialText:find(internal, 1, true), internal)
  end
  local completeSummary = { item = { id = 88, name = "Dense Dreamleaf", note = "Recorded quality: 2." }, recipeCount = 2,
    allocatedQuantity = 5, allocationComplete = true, allocationUnknownCount = 0,
    returnedQuantity = 2, returnComplete = true, returnUnknownCount = 0,
    matchedCraftCount = 3, matchedAllocatedQuantity = 5, matchedReturnedQuantity = 2 }
  local completeText = reagentTooltip(completeSummary)
  assert(completeText:find("Input: 5", 1, true) and completeText:find("Returned: 2", 1, true))
  assert(completeText:find("Saved share: 40.0%", 1, true) and completeText:find("Saved share uses 3 comparable crafts", 1, true))
  assert(not completeText:lower():find("quality", 1, true))
  local zeroSummary = { item = { id = 89, name = "Zero Return Herb" }, allocatedQuantity = 5, allocationComplete = true,
    returnedQuantity = 0, returnComplete = true, matchedCraftCount = 2,
    matchedAllocatedQuantity = 5, matchedReturnedQuantity = 0 }
  local zeroText = reagentTooltip(zeroSummary)
  assert(zeroText:find("Returned: None", 1, true) and zeroText:find("Saved share: 0.0%", 1, true))
  local partialReturn = { item = { id = 90, name = "Partial Return Herb" }, allocatedQuantity = 5,
    allocationComplete = true, returnedQuantity = 1, returnComplete = false, returnUnknownCount = 2,
    matchedCraftCount = 1, matchedAllocatedQuantity = 5, matchedReturnedQuantity = 1 }
  partialReturn.qualityUnknown = true
  local partialReturnText = reagentTooltip(partialReturn)
  assert(partialReturnText:find("Returned: 1 recorded", 1, true) and
    partialReturnText:find("Return coverage is incomplete. Savings use 1 comparable craft.", 1, true) and
    partialReturnText:find("Saved share: 20.0%", 1, true), partialReturnText)
  assert(not partialReturnText:lower():find("quality", 1, true))
  local partialInputMatched = { item = { id = 92, name = "Matched Partial Input" }, allocatedQuantity = 5,
    allocationComplete = false, returnedQuantity = 1, returnComplete = true, matchedCraftCount = 1,
    matchedAllocatedQuantity = 5, matchedReturnedQuantity = 1 }
  local partialInputText = reagentTooltip(partialInputMatched)
  assert(partialInputText:find("Input: 5 recorded", 1, true) and
    partialInputText:find("Saved share: 20.0%", 1, true) and
    partialInputText:find("Input coverage is incomplete; total may be higher. Savings use 1 comparable craft.", 1, true), partialInputText)
  assert(not partialInputText:find("savings unavailable", 1, true))
  local longName = { item = { id = 91, name = string.rep("Long reagent name ", 8) }, allocationComplete = false,
    returnComplete = false, matchedCraftCount = 0 }
  reagentTooltip(longName)
  assert(#environment.GameTooltip.text <= 47 and environment.GameTooltip.anchor == "ANCHOR_RIGHT",
    tostring(#environment.GameTooltip.text) .. " / " .. tostring(environment.GameTooltip.anchor) .. " / " .. environment.GameTooltip.text)
  local refreshedText = reagentTooltip(completeSummary)
  assert(environment.GameTooltip.text == "Dense Dreamleaf" and refreshedText:find("Saved share: 40.0%", 1, true))
  window:Show(); window:Activate("Reagents")
  assert(window.navItems[3].entry.page == "Recipes" and window.navItems[4].entry.page == "Reagents")
  assert(window.navItems[4].selection:IsShown() and not window.navItems[3].selection:IsShown())
  assert(#list.items == 0 and list.empty:IsShown())
  local summaries = api.GetReagentSummaries
  api.GetReagentSummaries = function(options)
    assert((options.limit == 40 or options.limit == 1 or options.limit == 200) and options.trivial == nil)
    return summaries(options)
  end
  assert(ledger:AddDimension("profession", 171, { name = "Alchemy" }))
  assert(ledger:AddDimension("profession", 333, { name = "Enchanting" }))
  assert(ledger:AddDimension("recipe", 9701, { name = "Potion", professionId = 171 }))
  assert(ledger:AddDimension("recipe", 9702, { name = "Enchant", professionId = 333 }))
  local function record(recipeId, itemId, name, quantity, returned, quality)
    assert(ledger:AddDimension("item", itemId, { name = name }))
    assert(ledger:SubmitCraft(recipeId, 1, false, nil, {
      { dataSlotIndex = 1, quantity = quantity, quality = quality, reagent = { itemID = itemId } },
    }))
    return assert(environment.RecordFixtureResult(ledger, { resourcesReturned = { { reagent = { itemID = itemId }, quantity = returned } } }))
  end
  local firstCraft = record(9701, 4008, "Bloom", 5, 2, 1)
  assert(#list.items == 1 and list.items[1].item.id == 4008 and list.items[1].quality == nil)
  assert(list.items[1].allocatedQuantity == 5 and list.items[1].returnedQuantity == 2)
  record(9701, 4009, "Bloom", 7, 3, 2)
  record(9702, 4008, "Bloom", 3, 1, 1)
  assert(#list.items == 2 and list.items[2].item.id == 4009)
  assert(#list.items[1].professions == 2 and list.items[1].recipeCount == 2)
  local firstReagentRow, secondReagentRow
  for _, row in ipairs(list.rows) do
    if row.item and row.item.item.id == 4008 then firstReagentRow = row end
    if row.item and row.item.item.id == 4009 then secondReagentRow = row end
  end
  assert(firstReagentRow and secondReagentRow)
  firstReagentRow.scripts.OnEnter(firstReagentRow)
  assert(environment.GameTooltip.text == "Bloom" and environment.GameTooltip.clamped)
  local firstInput = environment.GameTooltip.rows[1].value
  secondReagentRow.scripts.OnEnter(secondReagentRow)
  assert(environment.GameTooltip.text == "Bloom" and environment.GameTooltip.rows[1].value ~= firstInput)
  assert(not table.concat(environment.GameTooltip.lines, "\n"):find("Profession", 1, true))
  local savedCell
  for _, cell in ipairs(list.rows[1].cells) do
    if cell.column.title == "Saved share" then savedCell = cell end
  end
  assert(savedCell and savedCell.label.text == helpers.MatchedSavingsText(list.items[1]))
  assert(savedCell.label.text == "-")
  assert(list.rows[1].widgets[1].widget.label.text == "Bloom" and not list.rows[1].widgets[1].widget.identity)
  list.rows[1].widgets[1].widget.scripts.OnEnter(list.rows[1].widgets[1].widget)
  assert(environment.GameTooltip.itemId == 4008 and environment.GameTooltip.lines[1] == "Item ID: 4008")
  assert(list.rows[2].widgets[1].widget.item.id == 4009)
  local catalogueCheck = list.rows[1].widgets[2].widget
  assert(catalogueCheck:GetWidth() <= 76 and catalogueCheck:GetHeight() <= 28)
  catalogueCheck.scripts.OnClick(catalogueCheck)
  assert(helpers.IsTrivial(4008) and window.activeTab == "Reagents")
  assert(#list.items == 1 and list.items[1].item.id == 4009, "Ignored reagent remained in default catalogue")
  dropdown(page, "Show ignored"):Choose(true)
  assert(#list.items == 2)
  for _, cell in ipairs(list.rows[1].cells) do
    if cell.column.title == "Saved share" then savedCell = cell end
  end
  assert(savedCell and savedCell.label.text == "-")
  assert(savedCell.column.exact(list.items[1]) == "Excluded from savings by your preference. Recorded quantities are unchanged.")
  catalogueCheck = list.rows[1].widgets[2].widget
  catalogueCheck.scripts.OnClick(catalogueCheck)
  assert(not helpers.IsTrivial(4008))
  dropdown(page, "Show ignored"):Choose(false)
  for index = 1, 45 do record(9701, 4100 + index, string.format("Herb %02d", index), index, index, 1) end
  assert(#list.items == 40)
  page.searchInput:SetText("Bloom")
  page.searchInput.scripts.OnTextChanged(page.searchInput)
  list.scroll:SetVerticalScroll(1200); list.scroll.scripts.OnVerticalScroll(list.scroll)
  assert(#list.items == 47)
  page.searchInput.scripts.OnUpdate(page.searchInput, .3)
  while page.searchWorker and page.searchWorker.scripts.OnUpdate do
    page.searchWorker.scripts.OnUpdate(page.searchWorker)
  end
  assert(#list.items == 2)
  page.searchInput:SetText("")
  page.searchInput.scripts.OnTextChanged(page.searchInput)
  page.searchInput.scripts.OnUpdate(page.searchInput, .3)
  dropdown(page, "Most returned"):Choose("returned")
  assert(#list.items == 40 and list.items[1].item.id == 4145)
  dropdown(page, "Most required"):Choose("allocated")
  assert(list.items[1].item.id == 4145)
  dropdown(page, "Recipe count"):Choose("recipes")
  assert(list.items[1].item.id == 4008)
  dropdown(page, "Name"):Choose("name")
  dropdown(page, "Enchanting"):Choose(333)
  assert(#list.items == 1 and list.items[1].allocatedQuantity == 3 and list.items[1].returnedQuantity == 1)
  local filteredRow
  for _, row in ipairs(list.rows) do if row.item and row.item.item.id == 4008 then filteredRow = row end end
  assert(filteredRow)
  filteredRow.scripts.OnEnter(filteredRow)
  assert(environment.GameTooltip.rows[1].value == "3 recorded" and environment.GameTooltip.rows[2].value == "1")
  assert(environment.GameTooltip.rows[3].value == "-" and
    table.concat(environment.GameTooltip.lines, "\n"):find("Input coverage is incomplete; total may be higher; savings unavailable.", 1, true))
  environment.GameTooltip:Hide()
  dropdown(page, "Alchemy"):Choose(false)
  local function search(text)
    page.searchInput:SetText(text)
    page.searchInput.scripts.OnTextChanged(page.searchInput)
    page.searchInput.scripts.OnUpdate(page.searchInput, .3)
    while page.searchWorker and page.searchWorker.scripts.OnUpdate do
      page.searchWorker.scripts.OnUpdate(page.searchWorker)
    end
  end
  search("BLOOM")
  assert(#list.items == 2)
  helpers.SetTrivial(4008, true)
  assert(helpers.IsTrivial(4008) and environment.ArtisanLogbookUISettings.trivialReagents[4008])
  dropdown(page, "Show ignored"):Choose(false)
  assert(#list.items == 1 and list.items[1].item.id == 4009)
  dropdown(page, "Show ignored"):Choose(true)
  assert(#list.items == 2)
  window:OpenRecipe({ id = 9701 })
  local outcomes = window.recipeOutcomes
  local function finish()
    while outcomes.scripts.OnUpdate do outcomes.scripts.OnUpdate() end
    while outcomes.materialWorker.scripts.OnUpdate do outcomes.materialWorker.scripts.OnUpdate(outcomes.materialWorker) end
    while page.searchWorker and page.searchWorker.scripts.OnUpdate do page.searchWorker.scripts.OnUpdate(page.searchWorker) end
  end
  finish()
  assert(#outcomes.materialList.items > 0 and
    not helpers.IsTrivial(outcomes.materialList.items[1].item.id))
  dropdown(outcomes, "Show ignored"):Choose(true)
  finish()
  assert(helpers.IsTrivial(outcomes.materialList.items[1].item.id))
  local before = outcomes.resourcefulness.nonTrivial.text
  local procBefore = tracer.Trace.Serialize(api.GetRecipeOutcomes(9701).totals)
  window:Activate("Reagents")
  finish()
  assert(#list.items == 2 and page.searchInput:GetText() == "BLOOM")
  assert(environment.ArtisanLogbookManagement.SetReagentIgnored(4008, false))
  finish()
  assert(not helpers.IsTrivial(4008) and outcomes.resourcefulness.nonTrivial.text ~= before)
  assert(tracer.Trace.Serialize(api.GetRecipeOutcomes(9701).totals) == procBefore,
    "Ignoring changed Retail proc statistics")
  list.rows[1].scripts.OnClick(list.rows[1])
  assert(window.activeTab == "Reagent" and window.identity.id == 4008)
  local preference = window.pages.Reagent.classification
  assert(preference and preference.itemId == 4008)
  preference.scripts.OnClick(preference)
  assert(helpers.IsTrivial(4008))
  window:Activate("Reagents")
  assert(helpers.IsTrivial(4008))
  dropdown(page, "Show ignored"):Choose(false)
  assert(#list.items == 1)
  helpers.SetTrivial(4008, false)
  finish()
  assert(#list.items == 2 and not list.empty:IsShown())
  dropdown(page, "Show ignored"):Choose(true)
  search("Herb")
  dropdown(page, "Alchemy"):Choose(171)
  dropdown(page, "Most required"):Choose("allocated")
  list.scroll:SetVerticalScroll(1200); list.scroll.scripts.OnVerticalScroll(list.scroll)
  assert(#list.items == 45)
  list.scroll:SetVerticalScroll(150)
  window:Activate("Recipes"); window:Activate("Reagents")
  finish()
  assert(#list.items == 45 and list.scroll:GetVerticalScroll() == 150 and page.searchInput:GetText() == "Herb")
  assert(dropdown(page, "Alchemy").value == 171 and dropdown(page, "Most required").value == "allocated")
  search("not recorded")
  assert(#list.items == 0 and list.empty:IsShown())
  assert(helpers.ReagentAmount({ allocatedQuantity = 4, allocationComplete = false }, "allocatedQuantity", "allocationComplete") == "4")
  assert(helpers.ReagentAmount({}, "returnedQuantity", "returnComplete") == "-")
  assert(helpers.ReagentAmount({ returnedQuantity = 0, returnComplete = true }, "returnedQuantity", "returnComplete") == "0")
  api.GetReagentSummaries = summaries
  window:Hide()
  print("PASS Reagents navigation, global filters/sorts, quality identities, shared preferences and scroll restoration")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  ledger:AddDimension("recipe", 9751, { name = "Test potion" })
  ledger:AddDimension("item", 4501, { name = "First herb" })
  ledger:AddDimension("item", 4502, { name = "Second herb" })
  for index = 1, 101 do
    ledger:SubmitCraft(9751, 1, false, nil, {
      { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 4501 } },
    })
    assert(environment.RecordFixtureResult(ledger, { operationID = index, itemID = 900000, quantity = 1,
      resourcesReturned = { { reagent = { itemID = 4501 }, quantity = 2 } } }))
  end
  ledger:SubmitCraft(9751, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 3, reagent = { itemID = 4502 } },
  })
  assert(environment.RecordFixtureResult(ledger, { operationID = 102, resourcesReturned = { { reagent = { itemID = 4502 } } } }))
  local ui = loadUI()
  local window = ui.productionWindow
  window:Show(); window:Activate("Reagents")
  local page, detail = window.pages.Reagents, window.pages.Reagent
  page.catalogue.rows[1].scripts.OnClick(page.catalogue.rows[1])
  local crafts, calls = api.GetCrafts, 0
  api.GetCrafts = function(filter, options)
    assert(options.limit == 100 or options.limit == 40)
    if options.limit == 100 then calls = calls + 1 end
    return crafts(filter, options)
  end
  assert(window.activeTab == "Reagent" and detail.item.id == 4501 and page.detail == nil)
  assert(page.summary[1].value.text == "2" and page.summary[2].value.text == "508")
  detail.worker.scripts.OnUpdate(detail.worker)
  assert(calls == 1 and detail.worker.scripts.OnUpdate and detail.fields.crafts.text == "102")
  detail.worker.scripts.OnUpdate(detail.worker)
  assert(calls == 2 and not detail.worker.scripts.OnUpdate)
  assert(detail.totals.crafts == 101 and detail.fields.rate.text == "-")
  assert(detail.fields.characters.text == "1" and #detail.recipes.items == 1)
  assert(detail.recipes.items[1].crafts == 101 and detail.recipes.items[1].returnedQuantity == 202)
  assert(#detail.chart.bars <= 60 and detail.chart.bars[1].returned:IsShown())
  assert(detail.chart.bars[1].tooltip:find("Required: 505", 1, true))
  assert(detail.status.text:find("Item details are available for 101 of 102 crafts", 1, true))
  assert(detail.status.text:find("Saved share compares required amounts", 1, true))
  detail:SelectView("Used in Recipes")
  assert(detail.tabs["Used in Recipes"].selected and detail.recipes:IsShown())
  detail.recipes.rows[1].scripts.OnClick(detail.recipes.rows[1])
  assert(window.activeTab == "Recipe" and window.identity.id == 9751)
  window:Activate("Reagents")
  assert(detail.item.id == 4501 and detail.activeView == "Used in Recipes")
  page.catalogue.rows[2].scripts.OnClick(page.catalogue.rows[2])
  detail:SelectView("Overview")
  while detail.worker.scripts.OnUpdate do detail.worker.scripts.OnUpdate(detail.worker) end
  assert(detail.item.id == 4502 and detail.totals.crafts == 1)
  assert(detail.fields.rate.text == "-" and detail.fields.returned.text == "-")
  assert(not detail.chart.bars[1].returned:IsShown())
  assert(detail.chart.bars[1].tooltip:find("Known returned: Unknown", 1, true))
  page.catalogue.rows[1].scripts.OnClick(page.catalogue.rows[1])
  detail.worker.scripts.OnUpdate(detail.worker)
  page.catalogue.rows[2].scripts.OnClick(page.catalogue.rows[2])
  while detail.worker.scripts.OnUpdate do detail.worker.scripts.OnUpdate(detail.worker) end
  assert(detail.row.item.id == 4502 and detail.totals.crafts == 1)
  dropdown(detail, "Today"):Choose(1)
  while detail.worker.scripts.OnUpdate do detail.worker.scripts.OnUpdate(detail.worker) end
  assert(detail:Filter().time.to - detail:Filter().time.from == 86400)
  dropdown(detail, "All time"):Choose(false)
  window:Activate("Reagent", page.catalogue.items[1].item)
  ledger:Prune(ledger.wall() + 61 * 86400)
  detail:Refresh(true)
  while detail.worker.scripts.OnUpdate do detail.worker.scripts.OnUpdate(detail.worker) end
  assert(detail.fields.crafts.text == "102" and detail.fields.returned.text:find("202", 1, true))
  -- Durable gross inputs survive detail pruning; unmatched savings remain unavailable.
  assert(detail.fields.allocated.text:find("505", 1, true) and detail.fields.rate.text == "-")
  assert(#detail.recipes.items == 0 and detail.chart.empty:IsShown())
  api.GetCrafts = crafts
  window:Hide()
  print("PASS reagent detail bounded work, selection, native tabs, quantities, partial rates and pruning")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  for itemId = 5101, 5103 do
    assert(ledger:AddDimension("item", itemId, { name = "Cached herb " .. itemId }))
    assert(ledger:SubmitCraft(9801, 1, false))
    assert(environment.RecordFixtureResult(ledger, { resourcesReturned = { { reagent = { itemID = itemId }, quantity = itemId - 5100 } } }))
  end
  local ui = loadUI()
  local window = ui.productionWindow
  local page, list = window.pages.Reagents, window.pages.Reagents.catalogue
  local savedIcon, savedQuality, savedItemApi = environment.GetItemIcon,
    environment.C_TradeSkillUI.GetItemReagentQualityInfo, environment.C_Item
  local iconCalls, qualityCalls, ready = {}, {}, {}
  environment.GetItemIcon = nil
  environment.C_Item = { GetItemIconByID = function(itemId)
    iconCalls[itemId] = (iconCalls[itemId] or 0) + 1
    if itemId ~= 5102 or ready.icon then return "Icon-" .. itemId end
  end }
  environment.C_TradeSkillUI.GetItemReagentQualityInfo = function(itemId)
    qualityCalls[itemId] = (qualityCalls[itemId] or 0) + 1
    if itemId == 5103 and not ready.profession then error("Quality metadata unavailable") end
    if itemId == 5101 or itemId == 5102 and ready.quality or itemId == 5103 and ready.profession then
      return { icon = "Quality-" .. itemId }
    end
  end
  local savedSummaries, queries = api.GetReagentSummaries, 0
  api.GetReagentSummaries = function(options)
    queries = queries + 1
    return savedSummaries(options)
  end
  local savedSettings = tracer.Trace.Serialize(environment.ArtisanLogbookUISettings)
  local savedFacts = tracer.Trace.Serialize(ledger.database)
  window:Show(); window:Activate("Reagents")
  local function cell(itemId)
    for _, row in ipairs(list.rows) do
      if row.item and row.item.item.id == itemId then return row.widgets[1].widget end
    end
    error("Missing reagent cell " .. itemId)
  end
  assert(cell(5101).icon.texture == "Icon-5101" and cell(5101).quality.atlas == "Quality-5101")
  assert(cell(5102).icon.texture == "Interface\\Icons\\INV_Misc_QuestionMark" and not cell(5102).quality:IsShown())
  local itemCell = ui.UI.ItemCell(environment.CreateFrame("Frame"), 0, 100)
  itemCell:Update({ id = 5199, name = "Cached herb 5199" })
  assert(itemCell.icon.texture == "Icon-5199")
  assert(ui.UI.Activity({ outputItem = { id = 5199, name = "Cached herb 5199" }, outputQuantity = 1 })[1].icon == "Icon-5199")
  page:Refresh(true)
  dropdown(page, "Most returned"):Choose("returned")
  window:Activate("Recipes"); window:Activate("Reagents")
  for itemId = 5101, 5103 do
    assert(iconCalls[itemId] == 1 and qualityCalls[itemId] == 1, "Reagent rerenders must reuse metadata, including unresolved entries")
  end
  assert(page:IsEventRegistered("GET_ITEM_INFO_RECEIVED") and page:IsEventRegistered("TRADE_SKILL_LIST_UPDATE"))
  list.scroll:SetVerticalScroll(45)
  local items, queriesBeforeEvent = list.items, queries
  local function event(name, ...)
    page.scripts.OnEvent(page, name, ...)
  end
  event("GET_ITEM_INFO_RECEIVED", 999999, true)
  event("GET_ITEM_INFO_RECEIVED", 5102, false)
  assert(not iconCalls[999999] and iconCalls[5102] == 1)
  ready.icon = true
  event("GET_ITEM_INFO_RECEIVED", 5102, true)
  assert(iconCalls[5102] == 2 and qualityCalls[5102] == 2)
  assert(cell(5102).icon.texture == "Icon-5102" and not cell(5102).quality:IsShown())
  assert(iconCalls[5101] == 1 and qualityCalls[5101] == 1 and qualityCalls[5103] == 1)
  ready.quality = true
  event("GET_ITEM_INFO_RECEIVED", 5102, true)
  assert(iconCalls[5102] == 2 and qualityCalls[5102] == 3, "Resolved icon must survive quality retry")
  assert(cell(5102).quality:IsShown() and cell(5102).quality.atlas == "Quality-5102")
  event("GET_ITEM_INFO_RECEIVED", 5102, true)
  assert(iconCalls[5102] == 2 and qualityCalls[5102] == 3)
  window:Activate("Recipes")
  ready.profession = true
  event("TRADE_SKILL_LIST_UPDATE")
  assert(iconCalls[5103] == 1 and qualityCalls[5103] == 2)
  assert(cell(5103).quality:IsShown() and cell(5103).quality.atlas == "Quality-5103")
  assert(qualityCalls[5101] == 1 and qualityCalls[5102] == 3)
  assert(window.activeTab == "Recipes")
  window:Activate("Reagents")
  assert(queries == queriesBeforeEvent and list.items == items and list.scroll:GetVerticalScroll() == 45)
  assert(window.activeTab == "Reagents" and dropdown(page, "Most returned").value == "returned")
  page.searchInput:SetText("5102")
  page.searchInput.scripts.OnTextChanged(page.searchInput); page.searchInput.scripts.OnUpdate(page.searchInput, .3)
  while page.searchWorker and page.searchWorker.scripts.OnUpdate do page.searchWorker.scripts.OnUpdate(page.searchWorker) end
  assert(#list.items == 1 and cell(5102).icon.texture == "Icon-5102")
  assert(iconCalls[5102] == 2 and qualityCalls[5102] == 3)
  local visibleCell = cell(5102)
  event("GET_ITEM_INFO_RECEIVED", 5101, true)
  event("TRADE_SKILL_LIST_UPDATE")
  assert(visibleCell.icon.texture == "Icon-5102" and visibleCell.quality.atlas == "Quality-5102")
  assert(iconCalls[5101] == 1 and qualityCalls[5101] == 1 and qualityCalls[5103] == 2)
  page.searchInput:SetText("")
  page.searchInput.scripts.OnTextChanged(page.searchInput); page.searchInput.scripts.OnUpdate(page.searchInput, .3)
  assert(cell(5103).quality.atlas == "Quality-5103" and qualityCalls[5103] == 2)
  assert(tracer.Trace.Serialize(environment.ArtisanLogbookUISettings) == savedSettings)
  assert(tracer.Trace.Serialize(ledger.database) == savedFacts)
  environment.GetItemIcon, environment.C_TradeSkillUI.GetItemReagentQualityInfo, environment.C_Item =
    savedIcon, savedQuality, savedItemApi
  api.GetReagentSummaries = savedSummaries
  window:Hide()
  print("PASS session reagent metadata reuse, delayed item/quality events, targeted row updates and no persistence")
end

do
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  ledger:AddDimension("profession", 171, { name = "Alchemy" })
  ledger:AddDimension("recipe", 9850, { name = "Test potion", professionId = 171, maxQuality = 3 })
  ledger:AddDimension("item", 5301, { name = "Bloom" })
  ledger:AddDimension("item", 5302, { name = "Potion" })
  ledger:SubmitCraft(9850, 1, true, nil, { { dataSlotIndex = 1, quantity = 10, reagent = { itemID = 5301 } } })
  local craft = assert(environment.RecordFixtureResult(ledger, { operationID = 1, itemID = 5302, quantity = 4, craftingQuality = 2,
    multicraft = 1, concentrationSpent = 100, hasIngenuityProc = true, ingenuityRefund = 20,
    resourcesReturned = { { reagent = { itemID = 5301 }, quantity = 2 } } }))
  environment.savedRecipeQualityInfo = environment.C_TradeSkillUI.GetRecipeItemQualityInfo
  environment.C_TradeSkillUI.GetRecipeItemQualityInfo = function(recipeId, quality)
    if recipeId == 9850 then return { icon = "Quality-" .. quality } end
    return environment.savedRecipeQualityInfo and environment.savedRecipeQualityInfo(recipeId, quality)
  end
  environment.ArtisanLogbookUISettings.trivialReagents = {}
  local ui = loadUI()
  local window = ui.productionWindow
  local getReturnedReagents = api.GetRecipeReturnedReagents
  api.GetRecipeReturnedReagents = function() error("Resourcefulness rate waited on returned materials") end
  window:Show()
  local overview = window.pages.Overview
  assert(overview.summary.returnedWorker.scripts.OnUpdate)
  assert(not overview.summary.usefulWorker.scripts.OnUpdate)
  local overviewTotals = overview.summary.totals
  local overviewValue = ui.UI.ResourcefulnessPresentation(overviewTotals)
  assert(overview.summary.tiles[5].value.text == overviewValue)
  local selectedCrafts = overviewTotals.craftCount
  local expectedSample = overview.summary.tiles[5]:GetWidth() < 100 and
    ui.UI.Number(overviewTotals.resourcefulnessProcCount or 0) .. " / " .. ui.UI.Number(selectedCrafts) or
    ui.UI.Number(overviewTotals.resourcefulnessProcCount or 0) .. " of " .. ui.UI.Count(selectedCrafts, "craft")
  assert(overview.summary.tiles[5].note.text == expectedSample)
  assert(overview.summary.tiles[5].note:GetStringHeight() <= overview.summary.tiles[5].note:GetHeight())
  assert(overview.summary.returnedWorker.scripts.OnUpdate)
  api.GetRecipeReturnedReagents = getReturnedReagents
  while overview.summary.returnedWorker.scripts.OnUpdate do
    overview.summary.returnedWorker.scripts.OnUpdate(overview.summary.returnedWorker)
  end
  overview.summary.tiles[5].scripts.OnEnter(overview.summary.tiles[5])
  local overviewTooltip = tostring(environment.GameTooltip.text) .. "\n" .. table.concat(environment.GameTooltip.lines, "\n")
  assert(overviewTooltip:find("Resourcefulness:", 1, true))
  assert(overviewTooltip:find(ui.UI.Count(overviewTotals.resourcefulnessProcCount or 0, "proc") .. " in " ..
    ui.UI.Count(overviewTotals.craftCount, "craft"), 1, true))
  assert(overviewTooltip:find("Useful Resourcefulness: 1 of 1 crafts (100%)", 1, true), overviewTooltip)
  assert(overviewTooltip:find("Known returned material units: " ..
    ui.UI.Number(overview.summary.returnedQuantity), 1, true))
  local overallBeforeIgnore = overview.summary.tiles[5].value.text
  ui.UI.SetTrivial(5301, true)
  assert(overview.summary.tiles[5].value.text == overallBeforeIgnore)
  assert(overview.summary.usefulWorker.scripts.OnUpdate)
  while overview.summary.usefulWorker.scripts.OnUpdate do
    overview.summary.usefulWorker.scripts.OnUpdate(overview.summary.usefulWorker)
  end
  overview.summary.tiles[5].scripts.OnEnter(overview.summary.tiles[5])
  local ignoredTooltip = tostring(environment.GameTooltip.text) .. "\n" .. table.concat(environment.GameTooltip.lines, "\n")
  assert(ignoredTooltip:find("Useful Resourcefulness: 0 of 1 crafts (0%)", 1, true))
  ui.UI.SetTrivial(5301, false)
  while overview.topRecipes.worker.scripts.OnUpdate do overview.topRecipes.worker.scripts.OnUpdate(overview.topRecipes.worker) end
  assert(not overview.scroll and #overview.topRecipes.items == 1)
  local ranked = overview.topRecipes.items[1]
  assert(ranked.result.outputItem.id == 5302 and ranked.totals.outputQuantity == 4)
  local itemsCell
  for _, cell in ipairs(overview.topRecipes.rows[1].cells) do
    if cell.column.title == "Items" then itemsCell = cell end
  end
  assert(itemsCell and itemsCell.label.text == "4 / craft")
  assert(itemsCell.column.exact(ranked):find("4 average items per craft", 1, true))
  local resourcefulnessCell
  for _, cell in ipairs(overview.topRecipes.rows[1].cells) do
    if cell.column.title == "Resourcefulness" then resourcefulnessCell = cell end
  end
  assert(resourcefulnessCell and resourcefulnessCell.label.text == "100% (1)")
  assert(ui.UI.Rate(ranked.totals, "multicraftProcCount") == "100.0%")
  overview.summary.tiles[6].scripts.OnEnter(overview.summary.tiles[6])
  assert(environment.GameTooltip.text == ui.UI.Name(ranked.recipe) and environment.GameTooltip.itemId == nil,
    tostring(environment.GameTooltip.text))
  overview.summary.tiles[6].scripts.OnClick()
  assert(window.activeTab == "Recipe" and window.identity.id == 9850)
  local recipe = window.pages.Recipe
  while recipe.outcomes.returnWorker.scripts.OnUpdate do recipe.outcomes.returnWorker.scripts.OnUpdate(recipe.outcomes.returnWorker) end
  assert(recipe.outcomes.production.averageOutput.text == "4")
  assert(recipe.outcomes.production.averageConcentration.text == "100")
  assert(recipe.outcomes.production.netConcentration.text == "80")
  assert(recipe.outcomes.tiles[2].title.text == "Avg output" and recipe.outcomes.tiles[2].value.text == "4")
  assert(recipe.outcomes.tiles[3].title.text == "Avg concentration" and recipe.outcomes.tiles[3].value.text == "100")
  assert(recipe.outcomes.tiles[6].note.text == "100.0% proc rate")
  assert(recipe.outcomes.tiles[4].note.text == "100.0% procs\n25.0% of output")
  assert(recipe.outcomes.tiles[4].note:GetStringHeight() <= recipe.outcomes.tiles[4].note:GetHeight())
  assert(-recipe.outcomes.tiles[4].note.y + recipe.outcomes.tiles[4].note:GetHeight() <= recipe.outcomes.summary:GetHeight())
  recipe.outcomes.qualityWorker.scripts.OnUpdate(recipe.outcomes.qualityWorker)
  assert(recipe.outcomes.qualityList.items[1].quality == 2 and recipe.outcomes.qualityList.items[1].quantity == 4)
  local qualityColumns = recipe.outcomes.qualityList.columns
  assert(#qualityColumns == 6 and qualityColumns[1].title == "Result" and qualityColumns[2].title == "Crafts")
  assert(qualityColumns[1].value(recipe.outcomes.qualityList.items[1]) == ui.UI.Name(recipe.outcomes.qualityList.items[1].item))
  assert(not qualityColumns[1].value(recipe.outcomes.qualityList.items[1]):find("(Q", 1, true),
    qualityColumns[1].value(recipe.outcomes.qualityList.items[1]))
  assert(recipe.outcomes.qualityList.rows[1].widgets[1].widget.quality:IsShown())
  assert(recipe.outcomes.qualityList.rows[1].widgets[1].widget.quality.atlas == "Quality-2")
  assert(recipe.outcomes.qualityList.items[1].craftCount == 1 and
    qualityColumns[3].value(recipe.outcomes.qualityList.items[1]) == "4" and
    qualityColumns[4].value(recipe.outcomes.qualityList.items[1]) == "4")
  assert(qualityColumns[5].value(recipe.outcomes.qualityList.items[1]) == "100" and
    qualityColumns[6].value(recipe.outcomes.qualityList.items[1]) == "100")
  assert(recipe.outcomes.qualityTitle:IsShown())
  assert(recipe.outcomes.tiles[2].note.text == "items per craft")
  environment.C_TradeSkillUI.GetRecipeItemQualityInfo = environment.savedRecipeQualityInfo
  environment.savedRecipeQualityInfo = nil
  local from, to = ui.UI.Range(environment.GetServerTime(), 30)
  assert(recipe.outcomes.chart.start.text == os.date("!%d %b %Y", from),
    tostring(recipe.outcomes.chart.start.text) .. " / " .. os.date("!%d %b %Y", from))
  assert(recipe.outcomes.chart.finish.text == os.date("!%d %b %Y", to - 86400))
  recipe:SelectView("Reagents")
  window:OpenCraft(craft.id)
  local craftDetail = window.craftDetailPage
  assert(craftDetail.tabs.activeView == "Result" and craftDetail.resultView.outcomeCards.quality:IsShown())
  assert(craftDetail.resultView.outcomeCards.quality.value.text == "Rank 2")
  assert(not craftDetail.timestamp.text:find("\n", 1, true))
  button(craftDetail, "Close").scripts.OnClick()
  local reagentRow = recipe.outcomes.materialList.rows[1]
  reagentRow.scripts.OnClick(reagentRow)
  assert(window.activeTab == "Reagent" and window.identity.id == 5301)
  local reagent = window.pages.Reagent
  reagent.iconHover.scripts.OnEnter(reagent.iconHover)
  assert(environment.GameTooltip.itemId == 5301)
  while reagent.worker.scripts.OnUpdate do reagent.worker.scripts.OnUpdate(reagent.worker) end
  assert(reagent.fields.rate.text == "-" and #reagent.history.items == 1)
  reagent:SelectView("Craft History")
  reagent.history.rows[1].scripts.OnClick(reagent.history.rows[1])
  assert(window.openCraftId == craft.id and window.craftDetailPage.craft.outputItem.id == 5302)
  assert(not window.craftDetailPage.reagentSelector)
  window.craftDetailWindow:Hide()
  assert(window.activeTab == "Reagent" and reagent.activeView == "Craft History")
  reagent:SelectView("Used in Recipes")
  reagent.recipes.rows[1].scripts.OnClick(reagent.recipes.rows[1])
  assert(window.activeTab == "Recipe" and recipe.activeView == "Reagents")
  local character = api.GetCharacters()[1]
  for _, entry in ipairs({ { "Character", character }, { "Profession", { skillLineId = 171, name = "Alchemy" } } }) do
    window:Activate(entry[1], entry[2])
    local page = window.pages[entry[1]]
    assert(not page.scroll and page.tabbed and page.history)
    page.tabbed:Select("Craft History")
    assert(#page.history.items == 1 and page.history.items[1].id == craft.id)
    dropdown(page, "Custom dates"):Choose("custom")
    assert(page:Filter().time and page.filters:GetHeight() == 92)
  end
  local bar = reagent.filters.period
  local previousTime = environment.time
  environment.time = os.time
  window:Activate("Reagent", { id = 5301, name = "Bloom" })
  bar:Choose("custom")
  local oldFrom = reagent:Filter().time.from
  bar.inputs[1]:SetText("invalid")
  bar.inputs[1].scripts.OnEnterPressed(bar.inputs[1])
  assert(reagent:Filter().time.from == oldFrom)
  bar.inputs[1]:SetText("2024-02-29"); bar.inputs[2]:SetText("2024-02-29")
  bar.inputs[2].scripts.OnEnterPressed(bar.inputs[2])
  assert(reagent:Filter().time.to - reagent:Filter().time.from == 86400)
  environment.time = previousTime
  window:Hide()
  print("PASS shared entity navigation, enriched recipe analytics, inspect-only modal and custom periods")
  local parentWidth, parentHeight = environment.UIParent.width, environment.UIParent.height
  for _, dimensions in ipairs({ { 1000, 680 }, { 2560, 1440 } }) do
    environment.UIParent:SetSize(dimensions[1], dimensions[2])
    local compact = loadUI().productionWindow
    compact:Show()
    local bodyHeight = compact:GetHeight() - 64
    for _, destination in ipairs({ { "Overview" }, { "Logbook" }, { "Recipes" }, { "Reagents" },
        { "Recipe", { id = 9850 } }, { "Character", character },
        { "Profession", { skillLineId = 171, name = "Alchemy" } }, { "Reagent", { id = 5301, name = "Bloom" } } }) do
      compact:Activate(destination[1], destination[2])
      local page = compact.pages[destination[1]]
      assert(not page.scroll)
      local owner = page.outcomes or page
      dropdown(owner, "Custom dates"):Choose("custom")
      local filters = owner.filters
      for _, control in ipairs(filters.controls) do
        assert(control.middleWidth <= 141 and control.x + control:GetWidth() <= filters:GetWidth())
      end
      local summary = owner.summaryRow or owner.summary
      if summary and summary.tiles then
        assert(summary:GetHeight() <= 80)
        local previousRight = -16
        for _, tile in ipairs(summary.tiles) do
          assert(tile.y == 0 and tile.x >= previousRight + 16 - .01)
          assert(tile.x + tile:GetWidth() <= summary:GetWidth() + .01)
          assert(tile.title:GetWidth() > (destination[1] == "Character" and 50 or 64) and
            -tile.value.y + tile.value:GetHeight() <= summary:GetHeight())
          previousRight = tile.x + tile:GetWidth()
        end
      end
      if owner.tabbed then
        local tabbed = owner.tabbed
        local top = -tabbed.y + (page.outcomes and 62 or 0)
        assert(top + tabbed:GetHeight() <= bodyHeight)
        if owner.topRecipes then
          assert(-owner.topRecipes.y + owner.topRecipes:GetHeight() <= tabbed.views.Overview:GetHeight())
        end
        if destination[1] == "Reagent" then
          assert(-owner.status.y + owner.status:GetHeight() <= tabbed.views.Overview:GetHeight())
        end
      end
    end
    compact:Hide()
  end
  environment.UIParent.width, environment.UIParent.height = parentWidth, parentHeight
  print("PASS bounded filters and entity panels at short and tall window sizes")
end

do
  local core = reload(nil)
  local ledger = core.ledger
  local ui = loadUI()
  local window, helpers = ui.productionWindow, ui.UI
  local api = environment.ArtisanLogbookAPI
  local management = environment.ArtisanLogbookManagement
  local managementStatus = management.Status
  window:RefreshCaptureStatus()
  assert(not window.captureStatus:IsShown())
  management.Status = managementStatus
  environment.ArtisanLogbookUISettings.trivialReagents = {}
  local function record(result, recipeId)
    assert(ledger:SubmitCraft(recipeId or 9001, 1, false))
    result.operationID = ledger.database.nextCraftId
    result.itemID = 900000
    result.quantity = result.quantity or 1
    return assert(environment.RecordFixtureResult(ledger, result))
  end
  local first = record({ quantity = 5, multicraft = 0, concentrationSpent = 0,
    hasIngenuityProc = false, ingenuityRefund = 99, resourcesReturned = {} })
  local second = record({ quantity = 8, multicraft = 3, concentrationSpent = 20,
    hasIngenuityProc = true, ingenuityRefund = 12,
    resourcesReturned = { { reagent = { itemID = 8 }, quantity = 1 } } })
  record({ quantity = 5, multicraft = 0, concentrationSpent = 0, hasIngenuityProc = false,
    resourcesReturned = { { reagent = { itemID = 8 }, quantity = 2 }, { reagent = { itemID = 9 }, quantity = 3 } } })
  record({ quantity = 5, multicraft = 0, concentrationSpent = 0, hasIngenuityProc = false,
    resourcesReturned = { { reagent = { itemID = 9 }, quantity = 2 }, { reagent = { itemID = 10 }, quantity = 3 } } })
  assert(helpers.MeasuredShare(api.GetRecipeOutcomes(9001).totals, "multicraftBonus", "outputQuantity") == "13.0%")
  assert(helpers.MeasuredShare(api.GetRecipeOutcomes(9001).totals, "ingenuityRefund", "concentrationSpent") == "60.0%")
  record({ resourcesReturned = { { reagent = { itemID = 8 } } } })
  assert(helpers.MeasuredShare(api.GetRecipeOutcomes(9001).totals, "multicraftBonus", "outputQuantity") == "Unknown")
  assert(helpers.ProcRate(nil, 0) == "-")
  assert(helpers.ProcRate(0, 4) == "0.0%\n0 / 4 crafts")
  local screenshotTotals = {
    craftCount = 30, multicraftProcCount = 7, multicraftProcCountObservedCount = 30,
    multicraftBonus = 52, multicraftBonusObservedCount = 30, outputQuantity = 202, outputQuantityObservedCount = 30,
    ingenuityProcCount = 5, ingenuityProcCountObservedCount = 30, ingenuityRefund = 800, ingenuityRefundObservedCount = 30,
    concentrationSpent = 7130, concentrationSpentObservedCount = 30,
    resourcefulnessProcCount = 8, resourcefulnessProcCountObservedCount = 8,
    resourcefulnessCompleteProcCountObservedCount = 0,
    resourcefulnessAuthoritativeProcCount = 2, resourcefulnessAuthoritativeProcCountObservedCount = 10,
  }
  local summary = helpers.ResourcefulnessSummary(screenshotTotals, 0)
  assert(summary.any == "26.7% | 8 of 30 crafts")
  assert(summary.nonTrivial == "0% | 0 of 30 crafts")
  assert(summary.complete == "")
  local historical = helpers.ResourcefulnessSummary({ craftCount = 12, resourcefulnessProcCount = 4,
    resourcefulnessProcCountObservedCount = 4, resourcefulnessAuthoritativeProcCountObservedCount = 0 }, 1)
  assert(historical.any == "33.3% | 4 of 12 crafts" and historical.nonTrivial == "8.3% | 1 of 12 crafts")
  local usefulSets = { { itemIds = { 8, 9 }, craftCount = 1 }, { itemIds = { 10 }, craftCount = 1 } }
  helpers.SetTrivial(8, true)
  local usefulCount = helpers.NonTrivialCount(usefulSets)
  local usefulSummary = helpers.ResourcefulnessSummary({ craftCount = 10, resourcefulnessProcCount = 3 }, usefulCount)
  assert(usefulSummary.any == "30% | 3 of 10 crafts" and usefulSummary.nonTrivial == "20% | 2 of 10 crafts")
  assert(usefulCount <= 3)
  local clampedUseful = helpers.ResourcefulnessSummary({ craftCount = 10, resourcefulnessProcCount = 2 }, 8)
  assert(clampedUseful.any == "20% | 2 of 10 crafts" and clampedUseful.nonTrivial == "20% | 2 of 10 crafts")
  local clampedUseful = helpers.ResourcefulnessSummary({ craftCount = 10, resourcefulnessProcCount = 2 }, 8)
  assert(clampedUseful.any == "20% | 2 of 10 crafts" and clampedUseful.nonTrivial == "20% | 2 of 10 crafts")
  helpers.SetTrivial(8, false)
  assert(helpers.ResourcefulnessPresentation({ craftCount = 30, resourcefulnessProcCount = 8 }) == "26.7%")
  assert(helpers.ResourcefulnessPresentation({ craftCount = 12, resourcefulnessProcCount = 0 }) == "0%")
  assert(helpers.MatchedSavings({ matchedCraftCount = 2, matchedAllocatedQuantity = 8,
    matchedReturnedQuantity = 2, allocationComplete = false, inputCompleteCount = 0 }) == "25.0%")
  assert(helpers.MatchedSavingsText({ matchedCraftCount = 2, matchedAllocatedQuantity = 8,
    matchedReturnedQuantity = 2, allocationComplete = false }) == "25.0%")
  assert(helpers.MatchedSavingsText({ matchedCraftCount = 0, matchedAllocatedQuantity = 8,
    matchedReturnedQuantity = 2 }) == "-")
  assert(helpers.MatchedSavings({ matchedCraftCount = 0, matchedAllocatedQuantity = 8,
    matchedReturnedQuantity = 2 }) == "Unavailable")
  local craftLevelReturns = api.GetRecipeOutcomes(9001).totals.resourcefulnessProcCount
  assert(craftLevelReturns == 3)
  assert(helpers.RecipeReturnedQuantity({ coverage = { returnObservedCount = 4, craftCount = 4 } }) == "-")
  assert(helpers.RecipeReturnedQuantity({ returnedQuantity = 0,
    coverage = { returnObservedCount = 4, craftCount = 4 } }) == "0")
  local multi = helpers.CompactOutcome(screenshotTotals, "multicraftProcCount", "multicraftBonus", "outputQuantity", "Bonus", "of output")
  local ingenuity = helpers.CompactOutcome(screenshotTotals, "ingenuityProcCount", "ingenuityRefund", "concentrationSpent", "Refund", "of spent")
  assert(multi == "23.3% | 7 procs\nBonus: 52 | 25.7% of output")
  assert(ingenuity == "16.7% | 5 procs\nRefund: 800 | 11.2% of spent")
  screenshotTotals.resourcefulnessProcCountObservedCount = 30
  screenshotTotals.resourcefulnessCompleteProcCountObservedCount = 30
  screenshotTotals.resourcefulnessCompleteProcCount = 8
  screenshotTotals.resourcefulnessAuthoritativeProcCountObservedCount = 30
  summary = helpers.ResourcefulnessSummary(screenshotTotals, 4)
  assert(summary.any == "26.7% | 8 of 30 crafts" and summary.nonTrivial == "13.3% | 4 of 30 crafts")
  assert(summary.complete == "")
  screenshotTotals.resourcefulnessProcCount = 0
  screenshotTotals.resourcefulnessAuthoritativeProcCount = 0
  summary = helpers.ResourcefulnessSummary(screenshotTotals, 0)
  assert(summary.any == "0% | 0 of 30 crafts")
  screenshotTotals.resourcefulnessProcCountObservedCount = 8
  screenshotTotals.resourcefulnessCompleteProcCountObservedCount = 8
  screenshotTotals.resourcefulnessAuthoritativeProcCountObservedCount = 0
  summary = helpers.ResourcefulnessSummary(screenshotTotals, 0)
  assert(summary.any == "0% | 0 of 30 crafts" and summary.nonTrivial == "0% | 0 of 30 crafts")
  assert(helpers.ResourcefulnessSummary({ craftCount = 0 }, 0).any == "No crafts")
  assert(ledger:AddDimension("item", 8, { name = "Tranquility Bloom" }))
  assert(ledger:AddDimension("item", 9, { name = "Tranquility Bloom" }))
  local oldQuality = environment.C_TradeSkillUI.GetItemReagentQualityInfo
  environment.C_TradeSkillUI.GetItemReagentQualityInfo = function(itemId)
    if itemId == 8 or itemId == 9 then return { icon = "ReagentQuality-" .. itemId } end
  end
  window:Show()
  window:Activate("Recipes")
  local oldSeries = api.GetCraftSeries
  api.GetCraftSeries = function(filter, options)
    assert(filter and options == nil, "UI requested paged daily rows")
    return oldSeries(filter, options)
  end
  window:OpenRecipe({ id = 9001, name = "Observed recipe" })
  local pane = window.recipeOutcomes
  assert(window.recipeDetailPage == window.pages.Recipe and window.recipeDetailPage:IsShown())
  assert(pane.filters:GetHeight() == 46 and window.pages.Recipe.scroll == nil)
  dropdown(pane, "Custom dates"):Choose("custom")
  assert(pane.filters:GetHeight() == 92 and pane.period.inputs[1].parent:IsShown())
  dropdown(pane, "All time"):Choose(false)
  assert(pane.filters:GetHeight() == 46 and not pane.period.inputs[1].parent:IsShown())
  assert(not window.modalShade:IsShown() and not window.craftDetailWindow:IsShown())
  local escapeJournal = false
  for _, frameName in ipairs(environment.UISpecialFrames) do
    if frameName == "ArtisanLogbookEscapeFrame" then escapeJournal = true end
  end
  assert(escapeJournal)
  local function finishCalculation()
    while pane.scripts.OnUpdate do pane.scripts.OnUpdate() end
    while pane.returnWorker.scripts.OnUpdate do pane.returnWorker.scripts.OnUpdate(pane.returnWorker) end
  end
  finishCalculation()
  assert(pane.tiles[5].value.text == "11" and pane.tiles[5].note.text == "")
  assert(pane.returnQuantity.text:find("11 material units returned", 1, true))
  assert(pane.stats[2].text:find("At least 1 proc", 1, true) and pane.stats[4].text:find("12", 1, true))
  assert(pane.stats[3].text == "60% | 3 of 5 crafts")
  assert(pane.resourcefulness.nonTrivial.text == "60% | 3 of 5 crafts")
  assert(pane.resourcefulness.complete.text == "")
  local overallResourcefulness = pane.stats[3].text
  assert(pane.stats[2].text:find("craft has no proc result", 1, true))
  for _, labels in ipairs({ pane.stats, pane.resourcefulness }) do
    for _, label in pairs(labels) do
      for _, technical in ipairs({ "confirmed", "unknown", "observed", "coverage", "unclassified", "fully recorded" }) do
        assert(not label.text:lower():find(technical, 1, true))
      end
    end
  end
  local materialRows = pane.materialList.rows
  local material = materialRows[1].widgets[1].widget
  local recipeSavingsCell, recipeInputCell
  for _, cell in ipairs(materialRows[1].cells) do
    if cell.column.title == "Saved share" then recipeSavingsCell = cell end
    if cell.column.title == "Quantity" then recipeInputCell = cell end
  end
  assert(recipeSavingsCell and recipeSavingsCell.label.text == helpers.MatchedSavingsText(materialRows[1].item))
  assert(recipeInputCell and recipeInputCell.label.text ==
    (materialRows[1].item.allocatedQuantity and ui.UI.Number(materialRows[1].item.allocatedQuantity) or "-"))
  if materialRows[1].item.allocatedQuantity then
    local inputTooltip = recipeInputCell.column.exact(materialRows[1].item)
    assert(inputTooltip:find("recorded for this item across these crafts", 1, true) and
      inputTooltip:find("Returns are shown separately", 1, true))
  end
  assert(material.label.text == materialRows[2].widgets[1].widget.label.text)
  assert(materialRows[1].item.item.id == 8 and materialRows[2].item.item.id == 9)
  assert(materialRows[1].item.returnedQuantity == 3 and materialRows[2].item.returnedQuantity == 5)
  dropdown(pane, "Show ignored"):Choose(true)
  local reagentCheck = materialRows[1].widgets[2].widget
  reagentCheck.scripts.OnClick(reagentCheck)
  assert(helpers.IsTrivial(8))
  for _, cell in ipairs(pane.materialList.rows[1].cells) do
    if cell.column.title == "Saved share" then recipeSavingsCell = cell end
  end
  assert(recipeSavingsCell and recipeSavingsCell.label.text == "-")
  reagentCheck.scripts.OnClick(reagentCheck)
  assert(not helpers.IsTrivial(8))
  assert(material.icon.texture and material.quality.atlas == "ReagentQuality-8")
  assert(materialRows[2].widgets[1].widget.quality.atlas == "ReagentQuality-9")
  assert(not materialRows[3].widgets[1].widget.quality:IsShown())
  assert(not pane.previous and not pane.next)
  environment.C_TradeSkillUI.GetItemReagentQualityInfo = nil
  pane:Refresh()
  assert(material.quality:IsShown() and materialRows[1].item.item.id == 8)
  environment.C_TradeSkillUI.GetItemReagentQualityInfo = oldQuality
  window.pages.Recipe:SelectView("Statistics")
  assert(pane.views.Statistics:IsShown() and not pane.views.Overview:IsShown())
  window.pages.Recipe:SelectView("Reagents")
  assert(pane.views.Reagents:IsShown() and not pane.views.Statistics:IsShown())
  local recipePage = window.visiblePage
  window:OpenCraft(second.id)
  local detail = window.visiblePage
  assert(window.craftDetailWindow.parent == window.modalShade and window.craftDetailWindow:IsShown())
  assert(window.recipeDetailPage:IsShown() and window.modalShade:IsShown())
  local checkbox
  for _, frame in ipairs(frames) do
    if frame.parent == detail and frame.kind == "CheckButton" then checkbox = frame end
  end
  assert(not checkbox and not detail.reagentSelector and not detail.scroll)
  helpers.SetTrivial(8, true)
  assert(helpers.IsTrivial(8))
  assert(pane.stats[3].text == overallResourcefulness)
  assert(detail.resultView.outcomeCards.resourcefulness.value.text == "1 Tranquility Bloom",
    detail.resultView.outcomeCards.resourcefulness.value.text)
  assert(#detail.returnedReagents.items == 1 and detail.returnedReagents.items[1].item.id == 8)
  assert(detail.returnedReagents:GetHeight() >= 150 and detail.resultView)
  local getCraft = api.GetCraft
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.reagents = {
      { item = { id = 8, name = "Bloom" }, allocatedQuantity = 8, returnedQuantity = 1 },
      { item = { id = 9, name = "Petal" }, allocatedQuantity = 2, returnedQuantity = 1 },
    }
    return craft
  end
  detail:ShowCraft(second.id)
  local columns = detail.returnedReagents.columns
  assert(#columns == 4 and columns[1].title == "Material" and columns[2].title == "Required" and
    columns[3].title == "Returned" and columns[4].title == "Net used")
  assert(#detail.returnedReagents.items == 2)
  assert(detail.resultView.outcomeCards.resourcefulness.value.text:find("Bloom", 1, true))
  assert(detail.inputEvidence:GetParent() == detail.tabViews.Ingredients)
  assert(detail.inputEvidence.text:find("required quantities", 1, true), detail.inputEvidence.text)
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.grossRequirementsComplete = true
    craft.reagents = {
      { item = { id = 8, name = "Bloom" }, returnedQuantity = 1 },
      { item = { id = 9, name = "Petal" }, returnedQuantity = 1 },
    }
    craft.reagentRequirements = {
      { requiredQuantity = 8, candidateItems = { { id = 8, name = "Bloom" }, { id = 18, name = "Bloom" } } },
      { requiredQuantity = 2, candidateItems = { { id = 9, name = "Petal" } } },
    }
    return craft
  end
  detail:ShowCraft(second.id)
  assert(detail.inputEvidence.text == "", detail.inputEvidence.text)
  local petalRow = detail.returnedReagents.items[1]
  local bloomRow = detail.returnedReagents.items[2]
  assert(#detail.returnedReagents.items == 2 and petalRow.item.id == 9 and bloomRow.qualityUnknown)
  assert(bloomRow.name == "Bloom" and bloomRow.required == 8 and bloomRow.returned == 1)
  assert(columns[2].value(bloomRow) == "8" and columns[3].value(bloomRow) == "1")
  assert(columns[2].exact(bloomRow) == "This recipe requires 8 Bloom. The quality used wasn't recorded.")
  assert(columns[2].exact(petalRow) == "This recipe requires 2 Petal.")
  assert(columns[3].exact(bloomRow) == "1 Bloom was returned by Resourcefulness.")
  local familyCell = detail.returnedReagents.rows[2].widgets[1].widget
  assert(familyCell.label.text == "Bloom" and not familyCell.quality:IsShown())
  assert(familyCell.item.note == "The quality used wasn't recorded.")
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.grossRequirementsComplete = true
    craft.reagentRequirements = {
      { dataSlotIndex = 2, requiredQuantity = 5,
        candidateItems = { { id = 8, name = "Bloom" }, { id = 18, name = "Bloom" } } },
    }
    craft.reagents = {
      { item = { id = 8, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 3, quality = 1 },
      { item = { id = 18, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 2, quality = 2, returnedQuantity = 1 },
    }
    return craft
  end
  detail:ShowCraft(second.id)
  assert(#detail.returnedReagents.items == 2 and detail.returnedReagents.items[1].item.id == 8 and
    detail.returnedReagents.items[2].item.id == 18)
  assert(not detail.returnedReagents.items[1].qualityUnknown and not detail.returnedReagents.items[2].qualityUnknown)
  assert(detail.returnedReagents.rows[1].widgets[1].widget.item.note == "Recorded quality: 1.")
  assert(detail.returnedReagents.rows[2].widgets[1].widget.item.note == "Recorded quality: 2.")
  assert(columns[2].value(detail.returnedReagents.items[1]) == "3" and
    columns[2].value(detail.returnedReagents.items[2]) == "2")
  local returnedColor = detail.returnedReagents.rows[2].cells[2].label.textColor
  local requiredColor = detail.returnedReagents.rows[2].cells[1].label.textColor
  assert(returnedColor[2] > returnedColor[1] and returnedColor[2] > .8 and requiredColor[1] == 1 and requiredColor[2] == 1)
  ;(function()
    -- Fixed, mixed exact qualities, quality-alternative slots, overlapping selections and an unknown requirement.
    api.GetCraft = function()
      local craft = getCraft(second.id)
      craft.inputComplete, craft.grossRequirementsComplete, craft.materialsSavingsEligible = nil, true, false
      craft.reagents = {
        { item = { id = 9, name = "Petal" }, dataSlotIndex = 1, allocatedQuantity = 2, fixed = true, inputTotalComplete = true },
        { item = { id = 8, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 3, inputTotalComplete = true, returnedQuantity = 1 },
        { item = { id = 18, name = "Bloom" }, dataSlotIndex = 2, allocatedQuantity = 2, inputTotalComplete = true },
        { item = { id = 50, name = "Sand" }, dataSlotIndex = 3, allocatedQuantity = 2, inputTotalComplete = false, returnedQuantity = 1 },
        { item = { id = 40, name = "Ink" }, dataSlotIndex = 5, allocatedQuantity = 1, inputTotalComplete = false },
        { item = { id = 31, name = "Herb" }, returnedQuantity = 2 },
        { item = { id = 77, name = "Stray" }, returnedQuantity = 1 },
      }
      craft.reagentRequirements = {
        { dataSlotIndex = 3, requiredQuantity = 4, candidateItems = { { id = 50, name = "Sand" }, { id = 51, name = "Sand" } } },
        { dataSlotIndex = 4, requiredQuantity = 6, candidateItems = { { id = 30, name = "Herb" }, { id = 31, name = "Herb" }, { id = 32, name = "Herb" } } },
        { dataSlotIndex = 5, requiredQuantity = 1, candidateItems = { { id = 40, name = "Ink" } } },
      }
      return craft
    end
    detail:ShowCraft(second.id)
    local items = detail.returnedReagents.items
    local expected = { { "Petal", 2, 0 }, { "Bloom", 3, 1 }, { "Bloom", 2, 0 }, { "Sand", 4, 1, true },
      { "Herb", 6, 2, true }, { "Ink", 1, 0 }, { "Stray", nil, 1 } }
    assert(#items == #expected, #items)
    local required, returned = 0, 0
    for index, shape in ipairs(expected) do
      local row = items[index]
      assert(row.name == shape[1] and row.required == shape[2] and row.returned == shape[3], index)
      assert((row.qualityUnknown == true) == (shape[4] == true), index)
      required, returned = required + (row.required or 0), returned + (row.returned or 0)
    end
    assert(required == 18 and returned == 5)
    assert(columns[2].value(items[7]) == "-" and columns[3].value(items[3]) == "0")
    assert(columns[2].exact(items[7]) == "The required quantity couldn't be determined for this craft.")
    assert(detail.inputEvidence.text == "", detail.inputEvidence.text)
    assert(columns[3].exact(items[4]) ==
      "1 Sand was returned by Resourcefulness. Crafting-order materials don't count toward your savings.")
    local familyRow = detail.returnedReagents.rows[4]
    familyRow.scripts.OnEnter(familyRow)
    local tooltip = environment.GameTooltip.text .. "\n" .. table.concat(environment.GameTooltip.lines, "\n")
    assert(environment.GameTooltip.text == "Sand")
    assert(tooltip:find("Required: This recipe requires 4 Sand. Recorded: Sand x2. The quality used for the remaining 2 wasn't recorded.", 1, true), tooltip)
    assert(tooltip:find("Returned: 1 Sand was returned by Resourcefulness.", 1, true), tooltip)
    assert(tooltip:find("Net used: 4 required - 1 returned = 3 consumed.", 1, true), tooltip)
    for _, word in ipairs({ "schematic", "slot", "famil", "allocation", "reconcil" }) do
      assert(not tooltip:find(word, 1, true), word)
    end
    local opened = window.activeTab
    familyRow.scripts.OnClick(familyRow)
    assert(window.craftDetailWindow:IsShown() and window.activeTab == opened)
  end)()
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.resourcefulnessComplete = false
    craft.reagents = { { item = { id = 8 }, returnedQuantity = 3 } }
    return craft
  end
  detail:ShowCraft(second.id)
  assert(detail.resultView.outcomeCards.resourcefulness.value.text:find("more may be missing", 1, true))
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.outcomeSource = nil
    craft.resourcefulnessComplete = true
    craft.hasResourcefulnessProc = false
    craft.reagents = { { item = { id = 8 }, allocatedQuantity = 2 } }
    return craft
  end
  detail:ShowCraft(second.id)
  assert(detail.resultView.outcomeCards.resourcefulness.value.text == "-")
  assert(detail.returnedReagents.items[1].returned == nil and columns[3].value(detail.returnedReagents.items[1]) == "-")
  assert(columns[3].exact(detail.returnedReagents.items[1]) == "Returns weren't recorded for this craft.")
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.reagents = {}
    for index = 1, 8 do
      craft.reagents[index] = { item = { id = index }, allocatedQuantity = 2, returnedQuantity = 1 }
    end
    return craft
  end
  detail:ShowCraft(second.id)
  assert(#detail.returnedReagents.items == 8 and detail.returnedReagents:GetHeight() >= 150)
  detail.returnedReagents:SetViewportHeight(120)
  assert(detail.returnedReagents.child:GetHeight() > detail.returnedReagents.scroll:GetHeight())
  api.GetCraft = function()
    local craft = getCraft(second.id)
    craft.reagents = {}
    craft.outputItem = { id = 4567, name = "Flask" }
    return craft
  end
  detail:ShowCraft(second.id)
  assert(not detail.reagentSelector and not checkbox)
  assert(detail.returnedReagents.child:GetHeight() == detail.returnedReagents.scroll:GetHeight())
  assert(detail.craft.outputItem.id == 4567 and detail.heading.text == "Flask")
  assert(#detail.returnedReagents.items == 0 and detail.inputEvidence.text == "")
  assert(detail.returnedReagents.empty.text == "No ingredient details are available for this craft.")
  api.GetCraft = getCraft
  button(detail, "Close").scripts.OnClick()
  finishCalculation()
  assert(window.visiblePage == recipePage, "craft close did not restore recipe page")
  assert(window.recipeDetailPage:IsShown() and not window.craftDetailWindow:IsShown() and not window.modalShade:IsShown())
  assert(pane.resourcefulness.nonTrivial.text == "40% | 2 of 5 crafts",
    "unexpected non-trivial summary: " .. tostring(pane.resourcefulness.nonTrivial.text))
  helpers.SetTrivial(9, true)
  finishCalculation()
  assert(pane.resourcefulness.nonTrivial.text == "20% | 1 of 5 crafts")
  helpers.SetTrivial(10, true); pane:Refresh(); finishCalculation()
  assert(pane.stats[3].text == overallResourcefulness)
  assert(pane.resourcefulness.nonTrivial.text == "0% | 0 of 5 crafts")
  helpers.SetTrivial(9, false); pane:Refresh(); finishCalculation()
  assert(pane.stats[3].text == overallResourcefulness)
  assert(pane.resourcefulness.nonTrivial.text == "40% | 2 of 5 crafts")
  local settings = environment.ArtisanLogbookUISettings
  local anotherUI = loadUI()
  assert(anotherUI.UI.IsTrivial(8) and anotherUI.UI.IsTrivial(10) and not anotherUI.UI.IsTrivial(9))
  assert(environment.ArtisanLogbookUISettings == settings and ledger.database.trivialReagents == nil)
  assert(api.SetTrivial == nil and environment.ArtisanLogbookManagement.SetTrivial == nil)
  local timeFunction = environment.time
  environment.time = os.time
  assert(helpers.ParseUTCDate("2024-02-29") and not helpers.ParseUTCDate("2025-02-29"))
  assert(not helpers.ParseUTCDate("2026-13-01") and not helpers.ParseUTCDate("invalid"))
  environment.time = timeFunction
  local otherSession = assert(ledger:CreateSession({ characterName = "Second outcome crafter" }))
  record({ resourcesReturned = {} })
  pane:Open(9001)
  finishCalculation()
  local chosen
  for _, entry in ipairs(api.GetCharacters()) do if entry.name == "Second outcome crafter" then chosen = entry.key end end
  dropdown(pane, "Second outcome crafter"):Choose(chosen)
  assert(pane.stats[1].text == "1" and pane.stats[3].text:find("0%%"))
  dropdown(pane, "All"):Choose(false)
  assert(pane.stats[1].text == "6")
  ledger.wall = function() return 1800000000 + 61 * 86400 end
  ledger:Prune(ledger.wall())
  assert(#ledger.database.crafts == 0)
  pane:Refresh()
  finishCalculation()
  assert(pane.stats[1].text == "6" and pane.resourcefulness.nonTrivial.text == "33.3% | 2 of 6 crafts")
  for index = 1, 205 do
    record({ resourcesReturned = { { reagent = { itemID = 1000 + index }, quantity = 1 } } }, 9002)
  end
  local oldSets, pages = api.GetRecipeReturnSets, 0
  api.GetRecipeReturnSets = function(...)
    pages = pages + 1
    return oldSets(...)
  end
  window:OpenRecipe({ id = 9002 })
  assert(pane.production.netConcentration.text == "-")
  pages = 0
  dropdown(pane, "All time"):Choose(false)
  assert(pages == 1 and pane.scripts.OnUpdate and pane.resourcefulness.nonTrivial.text:find("Calculating", 1, true))
  pane.scripts.OnUpdate()
  assert(pages == 2 and pane.scripts.OnUpdate)
  pane.scripts.OnUpdate()
  assert(pages == 3 and pane.scripts.OnUpdate == nil)
  finishCalculation()
  assert(pane.scripts.OnUpdate == nil and pane.resourcefulness.nonTrivial.text:find("100%%"))
  pane.materialList:LoadNext()
  assert(#pane.materialList.items == 80)
  local secondPageItem = pane.materialList.items[41].item.id
  pane.materialList.scroll:SetVerticalScroll(1200)
  helpers.SetTrivial(secondPageItem, true)
  finishCalculation()
  while pane.materialList.scripts.OnUpdate do pane.materialList.scripts.OnUpdate(pane.materialList) end
  assert(pane.materialList.items[41].item.id == secondPageItem and pane.materialList.scroll:GetVerticalScroll() == 1200)
  assert(pane.materialList.items[1].item.id == 1001)
  assert(#pane.chart.bars <= 60)
  window:OpenRecipe({ id = 9001, name = "Observed recipe" })
  dropdown(pane, "7 days"):Choose(7)
  window.pages.Recipe:SelectView("Craft History")
  window.pages.Recipe.history.scroll:SetVerticalScroll(60)
  assert(window.pages.Recipe.scroll == nil)
  window:OpenRecipe({ id = 9002 })
  assert(dropdown(pane, "All time").value == false)
  assert(window.pages.Recipe.activeView == "Overview")
  window:OpenRecipe({ id = 9001 })
  assert(dropdown(pane, "7 days").value == 7)
  assert(window.pages.Recipe.activeView == "Craft History" and pane.views["Craft History"]:IsShown())
  assert(window.pages.Recipe.history.scroll:GetVerticalScroll() == 60)
  window:OpenCraft(second.id)
  window.craftDetailWindow:Hide()
  assert(window.pages.Recipe.activeView == "Craft History")
  assert(window.pages.Recipe.history.scroll:GetVerticalScroll() == 60)
  local oldRequirementQuery = api.GetRecipeReagentRequirements
  api.GetRecipeReagentRequirements = function(recipeId, filter, options)
    assert(recipeId == 9001 and options.limit == 200)
    return { requirements = {
      { requiredQuantity = 5, craftCount = 2, candidateItems = {
        { id = 243060, name = "Azeroot Quality One with a deliberately long localized reagent name" },
        { id = 243061, name = "Azeroot Quality Two" },
      } },
      { requiredQuantity = 3, craftCount = 1, candidateItems = {
        { id = 243070, name = "A second alternative reagent family" },
        { id = 243071, name = "A second quality" },
      } },
    } }
  end
  pane:Refresh()
  assert(pane.requirementNote:IsShown())
  assert(pane.requirementNote.height == 18 and pane.requirementNote.text ==
    "Some ingredients aren't listed by quality. Hover for recipe totals.")
  assert(pane.materialList.y == -52)
  pane.requirementNote.scripts.OnEnter(pane.requirementNote)
  local requirementTooltip = environment.GameTooltip.text .. "\n" .. table.concat(environment.GameTooltip.lines, "\n")
  assert(requirementTooltip:find("Recipe requirements", 1, true))
  assert(requirementTooltip:find("Azeroot Quality One with a deliberately long localized reagent name or " ..
    "Azeroot Quality Two: 5 across 2 crafts (quality not recorded)", 1, true))
  assert(requirementTooltip:find("A second alternative reagent family", 1, true))
  assert(not requirementTooltip:lower():find("schematic", 1, true))
  api.GetRecipeReagentRequirements = oldRequirementQuery
  pane:Refresh()
  assert(not pane.requirementNote:IsShown() and pane.materialList.y == -26)
  print("PASS recipe-local views and filters, per-recipe state, durable returned quantities and guarded allocation ratios")
  assert(environment.ArtisanLogbookManagement.Clear())
  assert(helpers.IsTrivial(8) and helpers.IsTrivial(10))
  api.GetCraftSeries, api.GetRecipeReturnSets = oldSeries, oldSets
  window:Hide()
  window.scripts.OnHide(window)
  assert(not window.craftDetailWindow:IsShown() and not window.modalShade:IsShown())
  print("PASS recipe outcomes, exact denominators, reversible UI preferences, pruning and bounded rendering")
end

do
  local core = reload(nil)
  local ledger = core.ledger
  assert(ledger:SubmitCraft(9001, 1, false, nil, {
    { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
    { dataSlotIndex = 2, quantity = 2, reagent = { itemID = 9 } },
  }))
  assert(environment.RecordFixtureResult(ledger, { resourcesReturned = {
    { reagent = { itemID = 8 }, quantity = 1 }, { reagent = { itemID = 9 } },
  } }))
  for index = 2, 30 do
    assert(ledger:SubmitCraft(9001, 1, false, nil, {
      { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 8 } },
    }))
    assert(environment.RecordFixtureResult(ledger, { resourcesReturned = index <= 8 and
      { { reagent = { itemID = 8 }, quantity = 1 } } or {} }))
  end
  local data = ledger.database
  -- Rewrite as a pre-#21 schema-1 database (no outcome or schema-2 measurements).
  data.schemaVersion, data.reagentSeries, data.reagentRequirementSeries, data.firstCraftRewards = 1, nil, nil, nil
  data.captureLineage = nil
  for _, session in ipairs(data.dimensions.sessions) do session.captureSession = nil end
  for _, craft in ipairs(data.crafts) do craft.captureObservation = nil end
  data.configurations = nil
  data.nextConfigurationKey = nil
  data.outcomeVersion, data.resourcefulnessSets, data.returnedReagents = nil, nil, nil
  for _, craft in ipairs(data.crafts) do
    craft.hasResourcefulnessProc, craft.resourcefulnessComplete = nil, nil
    craft.outcomeSource, craft.quoteObserved, craft.inputComplete = nil, nil, nil
    craft.reagentRequirements, craft.grossRequirementsComplete, craft.materialsSavingsEligible = nil, nil, nil
  end
  for _, request in ipairs(data.requests) do
    request.requirements, request.grossRequirementsComplete, request.materialsSavingsEligible = nil, nil, nil
    for _, allocation in ipairs(request.allocations or {}) do allocation.inputTotalComplete = nil end
    for _, fixed in ipairs(request.fixedReagents or {}) do fixed.inputTotalComplete = nil end
  end
  for _, reagent in ipairs(data.reagents) do reagent.inputTotalComplete = nil end
  for _, row in ipairs(data.craftSeries) do
    row.quoteObservedCount, row.inputCompleteCount, row.matchedCraftCount = nil, nil, nil
    row.grossRequirementsCompleteCount = nil
    for _, metric in ipairs({ "multicraftProcCount", "resourcefulnessProcCount", "resourcefulnessCompleteProcCount",
        "resourcefulnessAuthoritativeProcCount" }) do
      row[metric], row[metric .. "ObservedCount"] = nil, nil
    end
  end
  core = reload(data)
  environment.ArtisanLogbookUISettings.trivialReagents = {}
  local ui = loadUI()
  ui.UI.SetTrivial(8, true)
  local window = ui.productionWindow
  window:Show()
  window:Activate("Overview")
  assert(window.pages.Overview.summary.tiles[5].value.text == "26.7%",
    window.pages.Overview.summary.tiles[5].value.text .. " / " .. window.pages.Overview.summary.tiles[5].note.text)
  assert(window.pages.Overview.summary.tiles[5].note.text == "8 / 30")
  window.pages.Overview.summary.tiles[5].scripts.OnEnter(window.pages.Overview.summary.tiles[5])
  local overviewTooltip = tostring(environment.GameTooltip.text) .. "\n" .. table.concat(environment.GameTooltip.lines, "\n")
  assert(overviewTooltip:find("8 procs in 30 crafts (26.7%)", 1, true))
  window:Activate("Recipes")
  local catalogue = window.pages.Recipes.catalogue
  while catalogue.worker.scripts.OnUpdate do catalogue.worker.scripts.OnUpdate(catalogue.worker) end
  local recipeRow
  for _, row in ipairs(catalogue.rows) do
    if row.item and row.item.recipe.id == 9001 then recipeRow = row; break end
  end
  assert(recipeRow)
  local recipeResource
  for _, cell in ipairs(recipeRow.cells) do
    if cell.column.title == "Resourcefulness" then recipeResource = cell end
  end
  assert(recipeResource and recipeResource.label.text == "26.7%")
  recipeRow.scripts.OnEnter(recipeRow)
  local recipeTooltip = table.concat(environment.GameTooltip.lines, "\n")
  assert(recipeTooltip:find("Resourcefulness: Not available", 1, true), recipeTooltip)
  assert(recipeTooltip:find("8 known procs; unverified", 1, true), recipeTooltip)
  window:OpenRecipe({ id = 9001 })
  while ui.productionWindow.recipeOutcomes.scripts.OnUpdate do
    ui.productionWindow.recipeOutcomes.scripts.OnUpdate()
  end
  local text = ui.productionWindow.recipeOutcomes.stats[3].text
  assert(text == "26.7% | 8 of 30 crafts")
  assert(ui.productionWindow.recipeOutcomes.resourcefulness.complete.text == "")
  assert(ui.productionWindow.recipeOutcomes.resourcefulness.nonTrivial.text == "0% | 0 of 30 crafts")
  ui.UI.SetTrivial(8, false)
  ui.productionWindow.recipeOutcomes:Refresh()
  while ui.productionWindow.recipeOutcomes.scripts.OnUpdate do
    ui.productionWindow.recipeOutcomes.scripts.OnUpdate()
  end
  assert(ui.productionWindow.recipeOutcomes.resourcefulness.nonTrivial.text == "26.7% | 8 of 30 crafts",
    ui.productionWindow.recipeOutcomes.resourcefulness.nonTrivial.text)
  print("PASS legacy incomplete positive sets never become measured non-trivial false")
end

local invalidTrace = { traceSchemaVersion = 999 }
environment.ArtisanLogbookTraceDB = invalidTrace
local noTracer = reload(nil)
assert(noTracer.ledger and noTracer.recorder == nil and not noTracer.productionWindow)
local noTracerUI = loadUI()
environment.SlashCmdList.ARTISANLOGBOOK("")
assert(noTracerUI.productionWindow:IsShown() and environment.ArtisanLogbookTraceDB == invalidTrace)
local restoredLauncher
for _, frame in ipairs(frames) do
  if frame.name == "ArtisanLogbookButton" then restoredLauncher = frame end
end
assert(math.abs(restoredLauncher.x - 72) < .01 and math.abs(restoredLauncher.y) < .01)
print("PASS production UI remains available when diagnostic trace storage is refused")

environment.ArtisanLogbookTraceDB = nil
local enriched = reload(nil)
local enrichedApi = environment.ArtisanLogbookAPI
local enrichedCommits = {}
enrichedApi.RegisterCallback("CRAFT_COMMITTED", function(craft)
  enrichedCommits[#enrichedCommits + 1] = craft
end)
environment.C_TradeSkillUI.GetRecipeInfo = function() error("recipe cache unavailable") end
environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = function() return nil end
enriched.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 1230869)
enriched.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
  operationID = 100, itemID = 212345, quantity = 2,
  resourcesReturned = { { reagent = { itemID = 212346 }, quantity = 1 } },
})
local data = enriched.ledger.database
local characterKey = enrichedApi.GetCharacters()[1].key
assert(rowCount(data.dimensions.recipes) == 1 and rowCount(data.dimensions.items) == 2)
assert(data.dimensions.recipes[1230869].name == nil and rowCount(data.dimensions.professions) == 0)
assert(#enrichedApi.GetCrafts({ professions = { 171 } }).crafts == 0)
environment.C_TradeSkillUI.GetRecipeInfo = function(id)
  assert(id == 1230869)
  return { recipeID = id, name = "Midnight Potion", categoryID = 81,
    supportsQualities = true, maxQuality = 3 }
end
environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = function(id)
  assert(id == 1230869)
  return { professionID = 2871, professionName = "Midnight Alchemy",
    parentProfessionID = 171, parentProfessionName = "Alchemy", expansionName = "Unknown" }
end
environment.C_TradeSkillUI.GetProfessionInfoBySkillLineID = function(id)
  assert(id == 2871)
  return { professionID = id, parentProfessionID = 171, expansionName = "Unknown" }
end
environment.C_TradeSkillUI.GetAllRecipeIDs = function() return { 1230869 } end
local itemCacheReady = false
environment.GetItemInfo = function(id)
  if not itemCacheReady then return nil end
  if id == 212345 then return "Midnight Potion" end
  if id == 212346 then return "Test Reagent" end
end
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "TRADE_SKILL_SHOW")
assert(data.dimensions.items[212345].name == nil)
itemCacheReady = true
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "GET_ITEM_INFO_RECEIVED", 999999, true)
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "GET_ITEM_INFO_RECEIVED", 212345, true)
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "GET_ITEM_INFO_RECEIVED", 212346, true)
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "TRADE_SKILL_SHOW")
assert(enriched.adapter.capabilities.events.GET_ITEM_INFO_RECEIVED)
assert(rowCount(data.dimensions.recipes) == 1 and rowCount(data.dimensions.items) == 2)
assert(rowCount(data.dimensions.professions) == 1 and #data.dimensions.expansions == 0)
assert(data.dimensions.recipes[1230869].professionId == 171 and data.dimensions.professions[171].id == 171)
assert(data.dimensions.recipes[1230869].maxQuality == 3)
assert(enrichedApi.GetCharacters()[1].classFile == "MAGE")
assert(enrichedApi.GetCraft(1).recipe.maxQuality == 3)
assert(data.dimensions.items[212345].name == "Midnight Potion")
assert(data.dimensions.items[212346].name == "Test Reagent")
assert(enrichedApi.GetCrafts({ professions = { 171 } }).crafts[1].outputItem.name == "Midnight Potion")
assert(enrichedApi.GetCraftSeries({ professions = { 171 } }).series[1].craftCount == 1)
assert(enrichedApi.GetProfessions(characterKey)[1].name == "Alchemy")
assert(enrichedApi.GetRecipeSummaries().recipes[1].recipe.name == "Midnight Potion")
assert(enrichedApi.GetFacets(nil, { facets = { "professions" } }).professions[1].value == 171)
local historicalCraft, historicalSeries = data.crafts[1], data.craftSeries[1]
environment.C_TradeSkillUI.GetProfessionInfoBySkillLineID = function(id)
  assert(id == 2871)
  return { professionID = id, parentProfessionID = 999, expansionName = "Midnight" }
end
enriched.HandleRetailEvent("TRADE_SKILL_CLOSE")
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "TRADE_SKILL_SHOW")
assert(#data.dimensions.expansions == 0)
environment.C_TradeSkillUI.GetProfessionInfoBySkillLineID = function(id)
  assert(id == 2871)
  return { professionID = id, expansionName = "Midnight" }
end
enriched.HandleRetailEvent("TRADE_SKILL_CLOSE")
enriched.adapter.frame.scripts.OnEvent(enriched.adapter.frame, "TRADE_SKILL_SHOW")
assert(data.crafts[1] == historicalCraft and data.craftSeries[1] == historicalSeries)
assert(data.dimensions.expansions[1].key == "skillLine:2871" and
  data.dimensions.recipes[1230869].expansionDimensionId == 1)
assert(enrichedApi.GetCraft(1).recipe.expansion.name == "Midnight")
assert(enrichedApi.GetCraftSeries().series[1].recipe.expansion.name == "Midnight")
assert(#enrichedApi.GetCrafts({ expansions = { "skillLine:2871" } }).crafts == 1)
enriched.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 1230869)
enriched.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 102, itemID = 212345, quantity = 1 })
assert(enrichedCommits[#enrichedCommits].outputItem.name == "Midnight Potion")
assert(rowCount(data.dimensions.recipes) == 1 and rowCount(data.dimensions.items) == 2 and
  rowCount(data.dimensions.professions) == 1)
local restored = reload(data)
assert(restored.ledger and #environment.ArtisanLogbookAPI.GetCraftSeries({ professions = { 171 } }).series == 1)
assert(rowCount(restored.ledger.database.dimensions.recipes) == 1)
assert(environment.ArtisanLogbookAPI.GetCraft(1).recipe.expansion.name == "Midnight")
assert(restored.ledger:SubmitCraft(1230869, 1, false, nil,
  { { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 212346 } } }))
assert(restored.ledger:RecordResult({ operationID = 103, itemID = 212345, quantity = 1, resourcesReturned = {} }))
assert(#restored.ledger.database.requests == 1 and #restored.ledger.database.reagents == 2)
print("PASS delayed Retail metadata enriches historical facts, indexes, series and reload")

local oldRecipeInfo = environment.C_TradeSkillUI.GetRecipeInfo
local oldProfessionInfo = environment.C_TradeSkillUI.GetProfessionInfoByRecipeID
local oldRecipeIds = environment.C_TradeSkillUI.GetAllRecipeIDs
local oldSchematic = environment.C_TradeSkillUI.GetRecipeSchematic
local oldChanging = environment.C_TradeSkillUI.IsDataSourceChanging
local outputsCore = reload(nil)
for recipeId = 7001, 7005 do outputsCore.ledger:AddDimension("recipe", recipeId) end
assert(outputsCore.adapter.frame:IsEventRegistered("TRADE_SKILL_LIST_UPDATE"))
for index, outputItemId in ipairs({ 8101, 8102, 8104, 8105 }) do
  outputsCore.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
    operationID = 400 + index, itemID = outputItemId,
  })
end
environment.C_TradeSkillUI.GetAllRecipeIDs = function() return { 7001, 7002, 7003, 7004, 7005 } end
environment.C_TradeSkillUI.GetRecipeInfo = function(id) return { recipeID = id } end
environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = function() return nil end
local retryOutputReady = false
environment.C_TradeSkillUI.GetRecipeSchematic = function(id, isRecraft)
  assert(isRecraft == false)
  if id == 7001 then return { recipeID = id, outputItemID = 8101 } end
  if id == 7002 then return { recipeID = id, outputItemID = 8102 } end
  if id == 7003 then return { recipeID = id, outputItemID = 8101 } end
  if id == 7004 and retryOutputReady then return { recipeID = id, outputItemID = 8104 } end
  if id == 7005 then return { recipeID = 7999, outputItemID = 8105 } end
  return { recipeID = id }
end
environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
local knowledgeChangesByOutput, targetedRepairsByOutput = {}, {}
local onKnowledgeChanged = outputsCore.OnRecipeOutputKnowledgeChanged
outputsCore.OnRecipeOutputKnowledgeChanged = function(ledger, outputItemId, source, deferRepair)
  local candidates = 0
  for _ in pairs(ledger.recipeIdsByOutputItemId[outputItemId] or {}) do
    candidates = candidates + 1
  end
  knowledgeChangesByOutput[outputItemId] =
    (knowledgeChangesByOutput[outputItemId] or 0) + 1
  assert(outputItemId ~= 8101 or candidates == 2)
  return onKnowledgeChanged(ledger, outputItemId, source, deferRepair)
end
local repairUnknownRecipes = outputsCore.ledger.RepairUnknownRecipes
outputsCore.ledger.RepairUnknownRecipes = function(ledger, outputFilter)
  for outputItemId in pairs(outputFilter or {}) do targetedRepairsByOutput[outputItemId] = true end
  return repairUnknownRecipes(ledger, outputFilter)
end
outputsCore.HandleRetailEvent("TRADE_SKILL_SHOW")
assert(outputsCore.ledger.database.recipeOutputs[7001][8101] == true and
  outputsCore.ledger.database.recipeOutputs[7003][8101] == true)
assert(outputsCore.ledger.recipeOutputCount == 3)
assert(outputsCore.ledger.unknownRecipeCount == 3)
assert(outputsCore.ledger.craftById[2].recipeId == 7002)
assert(outputsCore.ledger.craftById[1].recipeId == nil and
  outputsCore.ledger.craftById[3].recipeId == nil and
  outputsCore.ledger.craftById[4].recipeId == nil)
assert(outputsCore.ledger.database.recipeOutputs[7005] == nil)
assert(knowledgeChangesByOutput[8101] == 1)
assert(targetedRepairsByOutput[8101] == nil and targetedRepairsByOutput[8102] == true)

retryOutputReady = true
environment.C_TradeSkillUI.IsDataSourceChanging = function() return true end
outputsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
assert(outputsCore.ledger.unknownRecipeCount == 3)
environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
outputsCore.HandleRetailEvent("TRADE_SKILL_LIST_UPDATE")
assert(outputsCore.ledger.database.recipeOutputs[7004][8104] == true)
assert(outputsCore.ledger.craftById[3].recipeId == 7004)
assert(outputsCore.ledger.craftById[1].recipeId == nil and
  outputsCore.ledger.craftById[4].recipeId == nil and
  outputsCore.ledger.unknownRecipeCount == 2)
assert(outputsCore.ledger.recipeIdsByOutputItemId[8101][7001] == true and
  outputsCore.ledger.recipeIdsByOutputItemId[8101][7003] == true)
environment.C_TradeSkillUI.GetRecipeInfo = oldRecipeInfo
environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = oldProfessionInfo
environment.C_TradeSkillUI.GetAllRecipeIDs = oldRecipeIds
environment.C_TradeSkillUI.GetRecipeSchematic = oldSchematic
environment.C_TradeSkillUI.IsDataSourceChanging = oldChanging
print("PASS Retail output batch exposes shared ambiguity before targeted repair")
do
  local oldRecipeInfo, oldProfessionInfo = environment.C_TradeSkillUI.GetRecipeInfo,
    environment.C_TradeSkillUI.GetProfessionInfoByRecipeID
  local oldRecipeIds, oldSchematic = environment.C_TradeSkillUI.GetAllRecipeIDs,
    environment.C_TradeSkillUI.GetRecipeSchematic
  local oldQualityItems, oldChanging = environment.C_TradeSkillUI.GetRecipeQualityItemIDs,
    environment.C_TradeSkillUI.IsDataSourceChanging
  local recipes = {
    [1236083] = { name = "Enchant Helm - Rune of Avoidance", outputItemID = 244004, professionID = 333 },
    [1239999] = { name = "Inquisitor's Gaze of Madness", outputItemID = 237698, professionID = 164 },
  }
  environment.C_TradeSkillUI.GetAllRecipeIDs = function() return { 1236083, 1239999 } end
  environment.C_TradeSkillUI.GetRecipeInfo = function(id)
    return recipes[id] and { recipeID = id, name = recipes[id].name }
  end
  environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = function(id)
    local recipe = recipes[id]
    return recipe and { professionID = recipe.professionID,
      professionName = recipe.professionID == 333 and "Enchanting" or "Blacksmithing" }
  end
  environment.C_TradeSkillUI.GetRecipeSchematic = function(id, isRecraft)
    assert(isRecraft == false)
    return recipes[id] and { recipeID = id, outputItemID = recipes[id].outputItemID }
  end
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = function() return {} end
  environment.C_TradeSkillUI.IsDataSourceChanging = function() return false end
  local recovery = reload(nil)
  for index, itemId in ipairs({ 244004, 237698 }) do
    recovery.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
      operationID = 500 + index, itemID = itemId, quantity = 1,
    })
  end
  assert(recovery.ledger.unknownRecipeCount == 2)
  assert(recovery.ledger.craftById[1].recipeId == nil and recovery.ledger.craftById[2].recipeId == nil)
  recovery.HandleRetailEvent("TRADE_SKILL_SHOW")
  assert(recovery.ledger.craftById[1].recipeId == 1236083)
  assert(recovery.ledger.craftById[2].recipeId == 1239999)
  assert(recovery.ledger.database.recipeOutputs[1236083][244004] and
    recovery.ledger.database.recipeOutputs[1239999][237698])
  assert(recovery.ledger.unknownRecipeCount == 0)
  environment.C_TradeSkillUI.GetRecipeInfo = oldRecipeInfo
  environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = oldProfessionInfo
  environment.C_TradeSkillUI.GetAllRecipeIDs = oldRecipeIds
  environment.C_TradeSkillUI.GetRecipeSchematic = oldSchematic
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = oldQualityItems
  environment.C_TradeSkillUI.IsDataSourceChanging = oldChanging
end
restored = reload(restored.ledger.database)

local traceDatabase = tracer.recorder.database
environment.ArtisanLogbookTraceDB = traceDatabase
tracer.recorder:Start({})
tracer.recorder:Capture("TRACE_MARK", "keep")
tracer.recorder:Stop()
local traceCount = #traceDatabase.records
assert(restored.recorder == nil and restored.window == nil)
for _, frame in ipairs(frames) do
  assert(not (frame.parent == tracer.window and frame.kind == "Button" and frame.text == "Purge Logbook DB"))
end
assert(#restored.ledger.database.crafts == 3)
assert(restored.PurgeLogbookDB())
local clean = restored.ledger.database
assert(environment.ArtisanLogbookDB == clean)
for _, collection in ipairs({ "crafts", "requests", "reagents", "craftSeries" }) do
  assert(#clean[collection] == 0)
end
for _, collection in ipairs({ "recipes", "items", "professions", "expansions" }) do
  assert(rowCount(clean.dimensions[collection]) == 0)
end
assert(#clean.dimensions.sessions == 1 and #clean.dimensions.characters == 1 and
  #clean.dimensions.realms == 1)
assert(clean.nextCraftId == 1 and clean.nextRequestId == 1 and clean.nextDimensionId.recipe == nil)
assert(#traceDatabase.records == traceCount and environment.ArtisanLogbookTraceDB == traceDatabase)
assert(#environment.ArtisanLogbookAPI.GetCrafts().crafts == 0)
assert(#environment.ArtisanLogbookAPI.GetCraftSeries().series == 0)
assert(#environment.ArtisanLogbookAPI.GetRecipeSummaries().recipes == 0)
assert(#environment.ArtisanLogbookAPI.GetCharacters() == 0 and
  #environment.ArtisanLogbookAPI.GetProfessions() == 0)
restored.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 1230869)
restored.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 101, itemID = 212345, quantity = 1 })
assert(#clean.crafts == 1 and clean.crafts[1].id == 1)
assert(clean.crafts[1].sessionId == clean.dimensions.sessions[1].id)
assert(#environment.ArtisanLogbookAPI.GetCrafts({ professions = { 171 } }).crafts == 1)
print("PASS Core ledger purge is independent of Tracer storage and supports immediate recapture")

local reagentRuntime = reload(data)
local reagentApi = environment.ArtisanLogbookAPI
local itemLookups = {}
local cacheReady = false
environment.GetItemInfo = function(id)
  itemLookups[id] = (itemLookups[id] or 0) + 1
  if id == 240991 then return "Cached Herb" end
  if id == 240992 then return cacheReady and "Delayed Herb" or nil end
  if id == 236761 then
    if not cacheReady then error("item cache unavailable") end
    return "Returned Herb"
  end
end
reagentRuntime.SubmitCraft(1230869, 1, false, nil, {
  { dataSlotIndex = 1, quantity = 2, reagent = { itemID = 240991 } },
  { dataSlotIndex = 2, quantity = 1, reagent = { itemID = 240992 } },
})
assert(reagentRuntime.ledger.database.dimensions.items[240991].name == "Cached Herb")
assert(reagentRuntime.ledger.database.dimensions.items[240992].name == nil)
reagentRuntime.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
  operationID = 203, itemID = 212345, quantity = 1, resourcesReturned = {
    { reagent = { itemID = 236761 }, quantity = 1 },
  },
})
local reagentData = reagentRuntime.ledger.database
local reagentCraft = reagentData.crafts[#reagentData.crafts]
local reagentSeries = reagentData.craftSeries[1]
local detail = reagentApi.GetCraft(reagentCraft.id)
assert(detail.reagents[1].item.name == "Cached Herb")
assert(detail.reagents[2].item.id == 240992 and detail.reagents[2].item.name == nil)
assert(detail.reagents[3].item.id == 236761 and detail.reagents[3].item.name == nil)
assert(#reagentData.crafts == 3 and #reagentData.reagents == 4)
local lookupCount = itemLookups[240992]
reagentRuntime.HandleRetailEvent("GET_ITEM_INFO_RECEIVED", 999999, true)
reagentRuntime.HandleRetailEvent("GET_ITEM_INFO_RECEIVED", 240992, false)
assert(itemLookups[240992] == lookupCount and itemLookups[999999] == nil)
cacheReady = true
reagentRuntime.HandleRetailEvent("GET_ITEM_INFO_RECEIVED", 240992, true)
reagentRuntime.HandleRetailEvent("GET_ITEM_INFO_RECEIVED", 236761, true)
reagentRuntime.HandleRetailEvent("GET_ITEM_INFO_RECEIVED", 240991, true)
assert(itemLookups[240991] == 2)
detail = reagentApi.GetCraft(reagentCraft.id)
assert(detail.reagents[2].item.name == "Delayed Herb" and
  detail.reagents[3].item.name == "Returned Herb")
assert(reagentData.crafts[#reagentData.crafts] == reagentCraft and reagentData.craftSeries[1] == reagentSeries)
local reagentReload = reload(reagentData)
assert(reagentReload.ledger and environment.ArtisanLogbookAPI.GetCraft(reagentCraft.id).reagents[3].item.name ==
  "Returned Herb")
print("PASS selected and returned reagent names enrich without altering captured facts")

local refusedData = { schemaVersion = 1, schemaIdentity = "ArtisanLogbookLedger",
  dimensions = { recipes = { { id = 1230869, key = "old-layout" } } } }
local refusedRuntime = reload(refusedData)
local preservedTrace = environment.ArtisanLogbookTraceDB
assert(not refusedRuntime.ledger and refusedRuntime.ledgerError)
assert(environment.ArtisanLogbookDB == refusedData and refusedRuntime.recorder == nil and
  environment.ArtisanLogbookTraceDB == preservedTrace)
local refusedApi = environment.ArtisanLogbookAPI
assert(refusedApi.GetCrafts() == nil and environment.ArtisanLogbookManagement.Status() == nil)
local savedBuildInfo = environment.GetBuildInfo
environment.GetBuildInfo = function() error("runtime build unavailable") end
local purged, purgeReason = refusedRuntime.PurgeLogbookDB()
assert(not purged and purgeReason)
assert(not refusedRuntime.ledger and refusedRuntime.ledgerError:find("runtime build unavailable", 1, true))
assert(environment.ArtisanLogbookDB == refusedData and environment.ArtisanLogbookTraceDB == preservedTrace)
environment.GetBuildInfo = savedBuildInfo
local savedWall = environment.GetServerTime
environment.GetServerTime = function() return 1800000123 end
assert(refusedRuntime.PurgeLogbookDB())
environment.GetServerTime = savedWall
assert(refusedRuntime.ledger and not refusedRuntime.ledgerError and not refusedRuntime.ledgerCaptureError)
assert(environment.ArtisanLogbookDB == refusedRuntime.ledger.database and
  environment.ArtisanLogbookTraceDB == preservedTrace)
assert(#refusedRuntime.ledger.database.dimensions.sessions == 1 and
  #refusedRuntime.ledger.database.dimensions.characters == 1 and
  #refusedRuntime.ledger.database.dimensions.realms == 1)
assert(refusedRuntime.ledger.database.dimensions.sessions[1].startedAt == 1800000123)
assert(refusedRuntime.ledger.database.schemaVersion == 5 and refusedData.dimensions.recipes[1].key ==
  "old-layout")
assert(#refusedApi.GetCrafts().crafts == 0 and environment.ArtisanLogbookManagement.Status().retainedCrafts == 0)
refusedRuntime.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 1230869)
refusedRuntime.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 302, itemID = 212345, quantity = 1 })
assert(#refusedApi.GetCrafts().crafts == 1 and not refusedRuntime.ledgerCaptureError)
assert(environment.ArtisanLogbookTraceDB == preservedTrace)
print("PASS Core purge recovers refused schema without touching trace")

local oldData = data
oldData.dimensions.characters[1].classFile = nil
oldData.dimensions.recipes[1230869].maxQuality = nil
environment.UnitClass = function() return nil, nil end
environment.C_TradeSkillUI.GetRecipeInfo = function() return nil end
local oldCore = reload(oldData)
assert(oldCore.ledger and oldCore.ledger.database.schemaVersion == 5)
assert(oldCore.ledger.database.dimensions.characters[1].classFile == nil)
assert(oldCore.ledger.database.dimensions.recipes[1230869].maxQuality == nil)
environment.UnitClass = function() return "Mage", "MAGE", 8 end
environment.C_TradeSkillUI.GetRecipeInfo = function(id)
  return { recipeID = id, name = "Midnight Potion", supportsQualities = true, maxQuality = 3 }
end
local upgraded = reload(oldCore.ledger.database)
local savedRecipeRow = upgraded.ledger.database.dimensions.recipes[1230869]
assert(upgraded.ledger.database.dimensions.characters[1].classFile == "MAGE")
upgraded.HandleRetailEvent("TRADE_SKILL_SHOW")
assert(upgraded.ledger.database.dimensions.recipes[1230869] == savedRecipeRow)
assert(savedRecipeRow.maxQuality == 3 and upgraded.ledger.database.schemaVersion == 5)
local reloaded = reload(upgraded.ledger.database)
assert(reloaded.ledger.database.dimensions.characters[1].classFile == "MAGE")
assert(reloaded.ledger.database.dimensions.recipes[1230869].maxQuality == 3)
assert(environment.ArtisanLogbookAPI.GetCrafts().crafts[1].recipe.maxQuality == 3)
print("PASS optional schema-v1 class and quality enrichment reuses historical dimensions across reload")

-- A function scope keeps this block below Lua 5.1's 200-local limit for the main chunk.
;(function()
  local function sameTable(left, right)
    if type(left) ~= "table" or type(right) ~= "table" then return left == right end
    for key, value in pairs(left) do if not sameTable(value, right[key]) then return false end end
    for key in pairs(right) do if left[key] == nil then return false end end
    return true
  end
  local fixturePath = "tests/fixtures/legacy/v1-outcome2.lua"
  local savedTime = environment.GetServerTime
  environment.GetServerTime = function() return 1796004060 end
  environment.C_TradeSkillUI.CraftSalvage = function() end
  local legacy = dofile(fixturePath)
  local core = reload(legacy)
  assert(core.ledger and environment.ArtisanLogbookDB == core.ledger.database)
  assert(sameTable(legacy, dofile(fixturePath)), "migration rewrote the supplied SavedVariables")
  local status = environment.ArtisanLogbookManagement.Status()
  assert(status.schemaVersion == 5 and status.migratedFromSchemaVersion == 1 and status.migratedQuoteCrafts == 7)
  local crafts = core.ledger.database.crafts
  local count = #crafts
  core.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", 434018)
  hooks.CraftSalvage(434018, 1, nil, {}, false)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 9001, itemID = 700, quantity = 2 })
  assert(#crafts == count + 1 and crafts[#crafts].outcomeSource == "unverified")
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
    { operationID = 9001, itemID = 701, quantity = 1, firstCraftReward = true })
  assert(#crafts == count + 1 and #core.ledger.database.firstCraftRewards == 1 and not core.ledgerCaptureError)
  assert(core.ledger.database.firstCraftRewards[1].recipeId == 434018)
  core.HandleRetailEvent("TRADE_SKILL_CLOSE")
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 9002, itemID = 702, quantity = 1 })
  assert(crafts[#crafts].outcomeSource == "unverified" and crafts[#crafts].hasResourcefulnessProc == nil)
  local again = reload(core.ledger.database)
  assert(again.ledger and environment.ArtisanLogbookManagement.Status().migratedFromSchemaVersion == nil)
  assert(#again.ledger.database.firstCraftRewards == 1 and #again.ledger.database.crafts == count + 2)
  local noticesBeforeRejected = #notices
  local broken = dofile(fixturePath)
  broken.reagents[1].craftId = 999
  local rejected = reload(broken)
  assert(rejected.ledger == nil and environment.ArtisanLogbookDB == broken)
  local ledgerDisabledReported = false
  for index = noticesBeforeRejected + 1, #notices do
    if notices[index]:find("Ledger disabled", 1, true) then ledgerDisabledReported = true end
  end
  assert(rejected.ledgerError:find("migration failed", 1, true) and ledgerDisabledReported)
  local expected = dofile(fixturePath)
  expected.reagents[1].craftId = 999
  assert(sameTable(broken, expected), "failed migration changed SavedVariables")
  environment.GetServerTime = savedTime
  environment.C_TradeSkillUI.CraftSalvage = nil
  print("PASS schema-1 SavedVariables migrate once at startup, capture v2 outcomes and refuse corrupt input untouched")
end)()
;(function()
  local savedEnum = environment.Enum
  local savedSchematic = environment.C_TradeSkillUI.GetRecipeSchematic
  local savedSalvage = environment.C_TradeSkillUI.CraftSalvage
  local savedNonpersonal = {}
  for _, name in ipairs({ "CraftEnchant", "RecraftRecipe", "RecraftRecipeForOrder" }) do
    savedNonpersonal[name] = environment.C_TradeSkillUI[name]
    environment.C_TradeSkillUI[name] = function() end
  end
  environment.Enum = { TradeskillSlotDataType = { Reagent = 1, ModifiedReagent = 2, Currency = 3 },
    CraftingReagentType = { Basic = 1, Modifying = 0, Finishing = 2, Automatic = 3 } }
  environment.C_TradeSkillUI.CraftSalvage = function() end
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    return { recipeID = recipeId, reagentSlotSchematics = {
      { dataSlotType = 2, dataSlotIndex = 1, reagentType = 1, required = true,
        quantityRequired = 5, reagents = { { itemID = 100 } }, variableQuantities = {} },
    } }
  end
  local function start()
    local core = reload(nil)
    local api = environment.ArtisanLogbookAPI
    local function event(name, ...)
      core.adapter.frame.scripts.OnEvent(core.adapter.frame, name, ...)
    end
    local function result(payload)
      event("TRADE_SKILL_ITEM_CRAFTED_RESULT", payload)
      return core.ledger.database.crafts[#core.ledger.database.crafts]
    end
    local function submit()
      hooks.CraftRecipe(456, 1, { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 100 } } },
        nil, nil, false)
      event("TRADE_SKILL_CRAFT_BEGIN", 456)
      return core.ledger.pendingRequest.id
    end
    return core, api, event, result, submit
  end
  local function unowned(core, api, fact, recipeId)
    local projected = api.GetCraft(fact.id)
    assert(fact.outcomeSource == "unverified" and fact.requestId == nil and fact.recipeId == recipeId)
    assert(projected.inputComplete == nil and projected.quoteObserved == nil and projected.request == nil)
    for _, reagent in ipairs(core.ledger.reagentsByCraftId[fact.id] or {}) do
      assert(reagent.allocatedQuantity == nil and reagent.inputTotalComplete == nil)
    end
  end
  local function stable(core, api)
    local totals = api.GetRecipeOutcomes(456).totals
    local items = api.GetRecipeReagentStatistics(456)
    local loaded = reload(core.ledger.database)
    local loadedApi = environment.ArtisanLogbookAPI
    assert(loadedApi.GetRecipeOutcomes(456).totals.matchedCraftCount == totals.matchedCraftCount)
    assert(#loadedApi.GetRecipeReagentStatistics(456).reagents == #items.reagents)
    loaded.ledger:Prune(loaded.ledger.wall() + 61 * 86400)
    assert(loadedApi.GetRecipeOutcomes(456).totals.inputCompleteCount == totals.inputCompleteCount)
    assert(loadedApi.GetRecipeOutcomes(456).totals.resourcefulnessAuthoritativeProcCountObservedCount ==
      totals.resourcefulnessAuthoritativeProcCountObservedCount)
    local pruned = loadedApi.GetRecipeReagentStatistics(456)
    for index, row in ipairs(items.reagents) do
      assert(pruned.reagents[index].allocatedQuantity == row.allocatedQuantity)
      assert(pruned.reagents[index].matchedCraftCount == row.matchedCraftCount)
      assert(pruned.reagents[index].matchedAllocatedQuantity == row.matchedAllocatedQuantity)
      assert(pruned.reagents[index].matchedReturnedQuantity == row.matchedReturnedQuantity)
    end
  end
  do
    local core, api, event, result = start()
    hooks.CraftEnchant(1236083, 1, {}, { bagID = 0, slotIndex = 9 }, false)
    event("TRADE_SKILL_CRAFT_BEGIN", 1236083)
    local fact = result({ operationID = 321, itemID = 244004, quantity = 1 })
    assert(fact.recipeId == 1236083 and fact.requestId == nil and fact.outcomeSource == "native")
    assert((core.ledger.database.recipeOutputs[1236083] or {})[244004])
    assert(api.GetCraft(fact.id).recipe.id == 1236083)
  end
  do
    local core, api, _, result = start()
    hooks.CraftEnchant(1236083, 1, {}, { bagID = 0, slotIndex = 9 }, false)
    local fact = result({ operationID = 322, itemID = 244004, quantity = 1 })
    assert(fact.recipeId == nil and fact.requestId == nil and fact.outcomeSource == "native")
    assert(api.GetCraft(fact.id).recipe == nil)
    assert(not (core.ledger.database.recipeOutputs[1236083] or {})[244004])
  end
  do
    local core, api, event, result = start()
    hooks.CraftEnchant(1236083, 1, {}, { bagID = 0, slotIndex = 9 }, false)
    event("TRADE_SKILL_CRAFT_BEGIN", 1236083)
    hooks.CraftEnchant(1236083, 1, {}, { bagID = 0, slotIndex = 10 }, false)
    event("TRADE_SKILL_CRAFT_BEGIN", 1236083)
    local fact = result({ operationID = 323, itemID = 244004, quantity = 1 })
    assert(core.ledger.operationOwnershipUncertain)
    assert(fact.recipeId == nil and fact.requestId == nil and fact.outcomeSource == "unverified")
    assert(api.GetCraft(fact.id).recipe == nil)
    assert(not (core.ledger.database.recipeOutputs[1236083] or {})[244004])
  end
  for _, positive in ipairs({ false, true }) do
    local core, api, event, result, submit = start()
    local historical = result({ operationID = 699, itemID = 801, quantity = 1 })
    hooks.CraftSalvage(123, 1, nil, {}, false)
    event("TRADE_SKILL_CRAFT_BEGIN", 123)
    result({ operationID = 700, itemID = 800, quantity = 1 })
    event("TRADE_SKILL_CLOSE")
    local requestId = submit()
    local late = result({ operationID = 700, itemID = 801, quantity = 1,
      resourcesReturned = positive and { { reagent = { itemID = 100 }, quantity = 2 } } or nil })
    unowned(core, api, late, 123)
    assert(core.ledger.pendingRequest.id == requestId and core.ledger.pendingRequest.remaining == 1)
    local actual = result({ operationID = 701, itemID = 900, quantity = 1 })
    assert(actual.requestId == requestId and actual.recipeId == 456 and actual.outcomeSource == "native")
    assert(core.ledger.pendingRequest == nil and not core.ledger.requestAmbiguous)
    assert(not (core.ledger.database.recipeOutputs[456] or {})[801])
    assert(core.ledger.database.recipeOutputs[456][900])
    assert(core.ledger:RepairUnknownRecipes().repairedCount == 0)
    assert(core.ledger.craftById[historical.id].recipeId == nil)
    assert(api.GetRecipeOutcomes(456).totals.resourcefulnessAuthoritativeProcCountObservedCount == 1)
    assert(#api.GetRecipeReagentStatistics(456).reagents == 1)
    stable(core, api)
  end
  do
    local core, api, event, result, submit = start()
    hooks.CraftSalvage(123, 1, nil, {}, false)
    event("TRADE_SKILL_CLOSE")
    submit()
    unowned(core, api, result({ operationID = 702, itemID = 801, quantity = 1 }))
    assert(core.ledger.pendingRequest == nil and core.ledger.requestAmbiguous)
    stable(core, api)
  end
  do
    local core, api, event, result, submit = start()
    hooks.CraftSalvage(123, 1, nil, {}, false)
    event("TRADE_SKILL_CRAFT_BEGIN", 123)
    result({ operationID = 703, itemID = 800, quantity = 1 })
    event("TRADE_SKILL_CLOSE")
    core.ledger:Prune(core.ledger.wall() + 61 * 86400)
    local requestId = submit()
    unowned(core, api, result({ operationID = 703, itemID = 801, quantity = 1 }), 123)
    assert(core.ledger.pendingRequest.id == requestId and core.ledger.pendingRequest.remaining == 1)
  end
  for _, callback in ipairs({ {}, { operationID = 9, itemID = 901, quantity = 1, bonusCraft = true } }) do
    local core, api, _, result, submit = start()
    local requestId = submit()
    unowned(core, api, result(callback))
    assert(core.ledger.pendingRequest.id == requestId and core.ledger.pendingRequest.remaining == 1)
    assert(core.ledger.pendingRecipeId == 456)
    local actual = result({ operationID = callback.operationID or 10, itemID = 900, quantity = 1,
      resourcesReturned = { { reagent = { itemID = 100 }, quantity = 2 } } })
    assert(actual.requestId == requestId and actual.inputComplete and actual.outcomeSource == "native")
    assert(core.ledger.pendingRequest == nil and core.ledger.database.recipeOutputs[456][900])
    assert(not core.ledger.database.recipeOutputs[456][901])
    local item = api.GetRecipeReagentStatistics(456).reagents[1]
    assert(item.matchedCraftCount == 1 and item.matchedAllocatedQuantity == 5 and item.matchedReturnedQuantity == 2)
    stable(core, api)
  end
  do
    local core, api, _, result, submit = start()
    local requestId = submit()
    local actual = result({ operationID = 10, itemID = 900, quantity = 1,
      resourcesReturned = { { reagent = { itemID = 100 }, quantity = 2 }, {} } })
    assert(actual.requestId == requestId and actual.inputComplete and actual.outcomeSource == "partial")
    assert(core.ledger.reagentsByCraftId[actual.id][1].inputTotalComplete == true)
    assert(core.ledger.pendingRequest == nil and core.ledger.database.recipeOutputs[456][900])
    local item = api.GetRecipeReagentStatistics(456).reagents[1]
    assert(item.allocatedQuantity == 5 and item.returnedQuantity == 2 and item.matchedCraftCount == 0)
    stable(core, api)
  end
  local function nonpersonal(kind)
    if kind == "CraftEnchant" then hooks.CraftEnchant(123, 1, {}, nil, false)
    elseif kind == "RecraftRecipe" then hooks.RecraftRecipe("synthetic-item", {}, nil, false)
    elseif kind == "RecraftRecipeForOrder" then hooks.RecraftRecipeForOrder(77, {}, false)
    else hooks.CraftRecipe(123, 1, {}, nil, 77, false) end
  end
  for _, kind in ipairs({ "CraftEnchant", "RecraftRecipe", "RecraftRecipeForOrder", "CraftRecipe" }) do
    for _, boundary in ipairs({ "close", "personal-replacement", "nonpersonal-replacement" }) do
      for _, known in ipairs({ false, true }) do
        for _, positive in ipairs({ false, true }) do
          local core, api, event, result, submit = start()
          local status = environment.ArtisanLogbookManagement.Status()
          assert(status.operationOwnershipUncertain == false and status.authoritativeCaptureSuspended == false)
          local historical = result({ operationID = 699, itemID = 801, quantity = 1 })
          nonpersonal(kind)
          event("TRADE_SKILL_CRAFT_BEGIN", 123)
          assert(core.ledger.pendingRequest == nil and core.ledger.nonpersonalOperationOutstanding)
          if known then result({ operationID = 700, itemID = 800, quantity = 1 }) end
          if boundary == "close" then event("TRADE_SKILL_CLOSE")
          elseif boundary == "nonpersonal-replacement" then nonpersonal(kind) end
          local requestId = submit()
          status = environment.ArtisanLogbookManagement.Status()
          local completedOrder = kind == "CraftRecipe" and known and boundary ~= "nonpersonal-replacement"
          assert(status.operationOwnershipUncertain == not completedOrder and
            status.authoritativeCaptureSuspended == not completedOrder)
          status.operationOwnershipUncertain = completedOrder
          assert(environment.ArtisanLogbookManagement.Status().operationOwnershipUncertain == not completedOrder)
          local late = result({ operationID = 700, itemID = 801, quantity = 1, isEnchant = kind == "CraftEnchant",
            resourcesReturned = positive and { { reagent = { itemID = 100 }, quantity = 2 } } or nil })
          unowned(core, api, late)
          if known then
            assert(core.ledger.pendingRequest.id == requestId and core.ledger.pendingRequest.remaining == 1)
            assert(core.ledger.pendingRecipeId == 456)
          else assert(core.ledger.pendingRequest == nil and core.ledger.requestAmbiguous) end
          local actual = result({ operationID = 701, itemID = 900, quantity = 1 })
          if completedOrder then
            assert(actual.requestId == requestId and actual.recipeId == 456 and actual.outcomeSource == "native")
          else unowned(core, api, actual) end
          assert(core.ledger.pendingRequest == nil)
          assert(not (core.ledger.database.recipeOutputs[456] or {})[801])
          assert(((core.ledger.database.recipeOutputs[456] or {})[900] == true) == completedOrder)
          assert(core.ledger:RepairUnknownRecipes().repairedCount == 0)
          assert(core.ledger.craftById[historical.id].recipeId == nil)
          assert(api.GetRecipeOutcomes(456).totals.resourcefulnessAuthoritativeProcCountObservedCount ==
            (completedOrder and 1 or 0))
          assert(#api.GetRecipeReagentStatistics(456).reagents == (completedOrder and 1 or 0))
          if positive then assert(api.GetReagentSummaries({ items = { 100 } }).reagents[1].returnedQuantity == 2) end
          assert(core.ledger.database.nonpersonalOperationOutstanding == nil)
          assert(core.ledger.database.operationOwnershipUncertain == nil)
          stable(core, api)
        end
      end
    end
  end
  for _, reset in ipairs({ "purge", "clear", "prune" }) do
    for _, mode in ipairs({ "malformed", "bonus", "terminal" }) do
      local core, api, _, result, submit = start()
      local oldRequestId = submit()
      if mode == "terminal" then
        assert(result({ operationID = 700, itemID = 900, quantity = 1 }).requestId == oldRequestId)
      else
        unowned(core, api, result(mode == "malformed" and { operationID = 700 } or
          { operationID = 700, itemID = 901, quantity = 1, bonusCraft = true }))
        assert(core.ledger.pendingRequest.id == oldRequestId)
        assert(result({ operationID = 701, itemID = 900, quantity = 1 }).requestId == oldRequestId)
      end
      local registry = core.ledger.observedOperationIds
      local observation = registry[700]
      assert(observation.consumed == (mode == "terminal"))
      if reset == "purge" then
        assert(core.PurgeLogbookDB())
        assert(core.ledger.database.nextRequestId == 1 and observation.consumed == true)
        assert(core.ledger.database == environment.ArtisanLogbookDB)
      elseif reset == "clear" then assert(environment.ArtisanLogbookManagement.Clear())
      else core.ledger:Prune(core.ledger.wall() + 61 * 86400) end
      assert(core.ledger.observedOperationIds == registry and registry[700] == observation)
      assert(environment.ArtisanLogbookManagement.Status().authoritativeCaptureSuspended == false)
      local requestId = submit()
      assert((requestId == oldRequestId) == (reset == "purge"))
      unowned(core, api, result({ operationID = 700, itemID = 801, quantity = 1,
        resourcesReturned = { { reagent = { itemID = 100 }, quantity = 2 } } }))
      assert(core.ledger.pendingRequest.id == requestId and core.ledger.pendingRequest.remaining == 1)
      assert(core.ledger.pendingRecipeId == 456)
      local actual = result({ operationID = 702, itemID = 900, quantity = 1,
        resourcesReturned = { { reagent = { itemID = 100 }, quantity = 1 } } })
      assert(actual.requestId == requestId and actual.inputComplete and actual.outcomeSource == "native")
      assert(core.ledger.pendingRequest == nil and core.ledger.database.recipeOutputs[456][900])
      assert(not core.ledger.database.recipeOutputs[456][801])
      assert(core.ledger:RepairUnknownRecipes().repairedCount == 0)
      local item = api.GetRecipeReagentStatistics(456).reagents[1]
      assert(item.matchedAllocatedQuantity == (reset == "prune" and 10 or 5))
      assert(item.matchedReturnedQuantity == 1 and item.returnedQuantity == 1)
      assert(environment.ArtisanLogbookManagement.Status().operationOwnershipUncertain == false)
      stable(core, api)
    end
  end
  do
    local core, api, _, result, submit = start()
    local requestId = submit()
    unowned(core, api, result({ operationID = 700 }))
    local observation = core.ledger.observedOperationIds[700]
    core.ledger:Prune(core.ledger.wall())
    assert(core.ledger.observedOperationIds[700] == observation and not observation.consumed)
    local actual = result({ operationID = 700, itemID = 900, quantity = 1 })
    assert(actual.requestId == requestId and actual.inputComplete and actual.outcomeSource == "native")
    assert(observation.consumed)
    stable(core, api)
  end
  environment.Enum = savedEnum
  environment.C_TradeSkillUI.GetRecipeSchematic = savedSchematic
  environment.C_TradeSkillUI.CraftSalvage = savedSalvage
  for _, name in ipairs({ "CraftEnchant", "RecraftRecipe", "RecraftRecipeForOrder" }) do
    environment.C_TradeSkillUI[name] = savedNonpersonal[name]
  end
  print("PASS R1/R2 production ownership gate, stale/unknown IDs, request preservation, output learning, reload and pruning")
  print("PASS N1/N2 nonpersonal boundaries, management purge provenance, lifecycle controls and read-only suspension status")
end)()

;(function()
  local savedEnum = environment.Enum
  local savedSchematic = environment.C_TradeSkillUI.GetRecipeSchematic
  local savedQualities = environment.C_TradeSkillUI.GetRecipeQualityItemIDs
  local savedInfo = environment.C_TradeSkillUI.GetRecipeInfo
  local recipeId, outputId = 1230870, 241310
  local slots = {
    { dataSlotType = 2, reagentType = 1, required = true, dataSlotIndex = 1, quantityRequired = 5,
      reagents = { { itemID = 240990 }, { itemID = 240991 } }, variableQuantities = {} },
    { dataSlotType = 2, reagentType = 1, required = true, dataSlotIndex = 2, quantityRequired = 8,
      reagents = { { itemID = 236761 }, { itemID = 236767 } }, variableQuantities = {} },
    { dataSlotType = 2, reagentType = 2, required = false, dataSlotIndex = 3, quantityRequired = 1,
      reagents = { { itemID = 247724 } }, variableQuantities = {} },
  }
  environment.Enum = { TradeskillSlotDataType = { Reagent = 1, ModifiedReagent = 2, Currency = 3 },
    CraftingReagentType = { Basic = 1, Modifying = 0, Finishing = 2 } }
  environment.C_TradeSkillUI.GetRecipeSchematic = function(id)
    if id == recipeId then return { recipeID = id, outputItemID = outputId, reagentSlotSchematics = slots } end
  end
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = function(id)
    if id == recipeId then return { outputId } end
  end
  environment.C_TradeSkillUI.GetRecipeInfo = function(id)
    if id == recipeId then return { recipeID = id, name = "Void-Shrouded Tincture" } end
  end
  local core = reload(nil)
  local api = environment.ArtisanLogbookAPI
  core.ledger:AddDimension("item", 240991, { name = "Sunglass Vial" })
  core.ledger:AddDimension("item", 236761, { name = "Tranquility Bloom" })

  hooks.CraftRecipe(recipeId)
  assert(core.ledger.pendingRequest and not core.ledgerCaptureError)
  local request = core.ledger.requestById[core.ledger.pendingRequest.id]
  assert(request.requestedCount == 1 and request.useConcentration == false and request.allocations == nil)
  core.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", recipeId)
  core.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", recipeId)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 9501, itemID = outputId,
    quantity = 5, resourcesReturned = {} })
  local initial = api.GetCraft(1)
  assert(initial.recipe.id == recipeId and initial.request.id == request.id)
  assert(initial.outcomeSource == "native" and initial.inputComplete == nil)

  hooks.CraftRecipe(recipeId, 2, {}, nil, nil, false)
  core.HandleRetailEvent("TRADE_SKILL_CLOSE")
  hooks.CraftRecipe(recipeId, 1, { { dataSlotIndex = 3, quantity = 1, reagent = { itemID = 247724 } } }, nil, nil, false)
  core.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", recipeId)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 9502, itemID = outputId, quantity = 5,
    resourcesReturned = { { reagent = { itemID = 240991 }, quantity = 2 },
      { reagent = { itemID = 236761 }, quantity = 2 } } })
  local craft = api.GetCraft(2)
  assert(craft.recipe.id == recipeId and craft.request == nil and craft.outcomeSource == "unverified")
  assert(craft.requirementObservation == "result" and craft.requestCorrelationReason == "ownership-quarantine")
  assert(#craft.reagentRequirements == 2 and #craft.reagents == 2 and craft.materialsSavingsEligible == nil)
  for _, reagent in ipairs(craft.reagents) do assert(reagent.allocatedQuantity == nil) end
  local ui = loadUI()
  local activity = ui.UI.Activity(craft, true)
  assert(#activity == 1 and activity[1].tooltip == "Resourcefulness returned 4 materials\n" ..
    "2 Sunglass Vial (5 required)\n2 Tranquility Bloom (8 required)", activity[1].tooltip)
  ui.productionWindow:OpenCraft(craft.id)
  local resultRows = ui.productionWindow.craftDetailPage.returnedReagents.items
  assert(#resultRows == 2 and resultRows[1].name == "Sunglass Vial" and resultRows[1].required == 5 and
    resultRows[1].returned == 2 and resultRows[1].qualityUnknown)
  assert(not ui.productionWindow.craftDetailPage.inputEvidence.text:find("observed", 1, true))
  local requirements = api.GetRecipeReagentRequirements(recipeId).requirements
  local hasResultObservation = false
  for _, family in ipairs(requirements) do
    hasResultObservation = hasResultObservation or family.resultObservationCount == 1
  end
  assert(hasResultObservation)
  local outcome = api.GetRecipeOutcomes(recipeId).totals
  assert(outcome.resourcefulnessAuthoritativeProcCountObservedCount == 1)
  assert(outcome.resourcefulnessProcCount == 1)
  for _, row in ipairs(api.GetRecipeReagentStatistics(recipeId).reagents) do assert(row.matchedCraftCount == 0) end

  local saved = core.ledger.database
  local loaded = reload(saved)
  assert(environment.ArtisanLogbookAPI.GetCraft(2).requirementObservation == "result")
  assert(loaded.ledger:RepairUnknownRecipes().repairedCount == 0)
  loaded.ledger:Prune(loaded.ledger.wall() + 61 * 86400)
  assert(#loaded.ledger.database.crafts == 0)
  assert(#environment.ArtisanLogbookAPI.GetRecipeReagentRequirements(recipeId).requirements == 2)
  environment.Enum = savedEnum
  environment.C_TradeSkillUI.GetRecipeSchematic = savedSchematic
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = savedQualities
  environment.C_TradeSkillUI.GetRecipeInfo = savedInfo
  print("PASS ordinary optional arguments, repeated begins, result-time requirements, UI evidence, pruning and reload")
end)()

;(function()
  local savedEnum, savedOrders = environment.Enum, environment.C_CraftingOrders
  local savedTime, savedServerTime = environment.time, environment.GetServerTime
  local savedMethods = {}
  for _, name in ipairs({ "GetRecipeSchematic", "GetRecipeInfo", "GetRecipeQualityItemIDs",
      "GetCraftingOperationInfoForOrder" }) do savedMethods[name] = environment.C_TradeSkillUI[name] end
  local current = 1791846498
  environment.time = function() return current end
  environment.GetServerTime = function() return current end
  environment.Enum = { TradeskillSlotDataType = { Reagent = 1, ModifiedReagent = 2, Currency = 3 },
    CraftingReagentType = { Basic = 1, Modifying = 0, Finishing = 2 } }
  local function basic(index, quantity, candidates, fixed)
    local reagents = {}
    for _, itemId in ipairs(candidates) do reagents[#reagents + 1] = { itemID = itemId } end
    return { dataSlotType = fixed and 1 or 2, reagentType = 1, dataSlotIndex = index,
      quantityRequired = quantity, required = true, reagents = reagents }
  end
  local firstSlots = { basic(1, 5, { 240990, 240991 }), basic(2, 3, { 236761, 236767 }) }
  local secondSlots = { basic(1, 1, { 236949 }, true), basic(1, 5, { 240990, 240991 }),
    basic(2, 8, { 236761, 236767 }), basic(3, 3, { 236776, 236777 }), basic(4, 3, { 236774, 236775 }),
    { dataSlotType = 2, reagentType = 2, dataSlotIndex = 5, quantityRequired = 1,
      required = false, reagents = { { itemID = 247726 } } } }
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    return { recipeID = recipeId, reagentSlotSchematics = recipeId == 1230854 and firstSlots or secondSlots }
  end
  environment.C_TradeSkillUI.GetRecipeInfo = function(recipeId)
    return { recipeID = recipeId, name = recipeId == 1230854 and "Entropic Extract" or "Light's Potential" }
  end
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = function(recipeId)
    return { recipeId == 1230854 and 268954 or 241309 }
  end
  local claimedOrder
  environment.C_CraftingOrders = { GetClaimedOrder = function() return claimedOrder end }
  environment.C_TradeSkillUI.GetCraftingOperationInfoForOrder = function(recipeId, _, orderId)
    assert(claimedOrder.orderID == orderId and claimedOrder.spellID == recipeId)
    return { baseSkill = 100, baseDifficulty = recipeId == 1230854 and 475 or 530, craftingQuality = 1 }
  end
  local function selected(index, itemId, quantity)
    return { dataSlotIndex = index, quantity = quantity, reagent = { itemID = itemId } }
  end
  local core = reload(nil)
  core.ledger.database.nextCraftId, core.ledger.database.nextRequestId = 889, 238
  local function event(name, ...)
    core.adapter.frame.scripts.OnEvent(core.adapter.frame, name, ...)
  end
  local function replay(recipeId, orderId, selections, zeros, operationId, outputId, resultTime, returns)
    claimedOrder = { orderID = orderId, spellID = recipeId, orderType = 3,
      reagents = recipeId == 1230869 and { { source = 0, isBasicReagent = true, slotIndex = 4,
        reagentInfo = selected(3, 236777, 3) } } or nil }
    event("TRADE_SKILL_CRAFT_BEGIN", recipeId)
    assert(core.ledger.pendingRecipeId == recipeId)
    hooks.CraftRecipe(recipeId, 1, selections, nil, orderId, false)
    assert(not core.ledger.operationOwnershipUncertain and core.ledger.pendingOrderRequest)
    local cast = "synthetic-" .. recipeId
    event("UNIT_SPELLCAST_SENT", "player", nil, cast, recipeId)
    event("UNIT_SPELLCAST_START", "player", cast, recipeId, recipeId == 1230854 and 1 or 2)
    event("UNIT_SPELLCAST_SUCCEEDED", "player", cast, recipeId, recipeId == 1230854 and 1 or 2)
    event("UNIT_SPELLCAST_STOP", "player", cast, recipeId, recipeId == 1230854 and 1 or 2)
    assert(core.ledger.pendingOrderRequest and core.ledger.nonpersonalOperationOutstanding)
    current = resultTime
    event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = operationId, itemID = outputId, quantity = 5,
      bonusCraft = false, firstCraftReward = false, multicraft = 0, concentrationSpent = 0,
      hasIngenuityProc = false, resourcesReturned = returns })
    assert(not core.ledger.pendingOrderRequest and not core.ledger.nonpersonalOperationOutstanding)
    assert(not core.ledger.operationOwnershipUncertain and not core.ledgerCaptureError)
  end
  local firstZeros = { selected(1, 240991, 0), selected(1, 240990, 0),
    selected(2, 236761, 0), selected(2, 236767, 0) }
  replay(1230854, 1298473129, { selected(1, 240991, 5), selected(2, 236761, 3) }, firstZeros,
    1542737707, 268954, 1791846499, { { reagent = { itemID = 236761 }, quantity = 2 } })
  event("TRADE_SKILL_LIST_UPDATE")
  event("CURRENCY_DISPLAY_UPDATE", 3161)
  current = 1791846514
  local secondZeros = {}
  for _, selection in ipairs(firstZeros) do secondZeros[#secondZeros + 1] = selection end
  for _, selection in ipairs({ selected(3, 236776, 0), selected(3, 236777, 0),
      selected(4, 236774, 0), selected(4, 236775, 0) }) do secondZeros[#secondZeros + 1] = selection end
  replay(1230869, 1298473105, { selected(1, 240991, 5), selected(2, 236761, 8),
    selected(4, 236774, 3), selected(5, 247726, 1) }, secondZeros, 2613459660, 241309, 1791846516)
  local api = environment.ArtisanLogbookAPI
  local first, second = api.GetCraft(889), api.GetCraft(890)
  assert(first.request.id == 238 and first.recipe.id == 1230854 and first.inputComplete)
  assert(first.outcomeSource == "native" and first.hasResourcefulnessProc == true)
  assert(second.request.id == 239 and second.recipe.id == 1230869 and second.requestCorrelationReason == nil)
  assert(second.timestamp - first.timestamp == 17 and second.outcomeSource == "native")
  assert(second.hasResourcefulnessProc == false and second.resourcefulnessComplete == true)
  assert(second.inputComplete == nil and second.grossRequirementsComplete == true)
  assert(#second.request.allocations == 4 and #second.request.fixedReagents == 1 and #second.reagents == 5)
  assert(#second.reagentRequirements == 1 and second.reagentRequirements[1].dataSlotIndex == 3)
  assert(second.reagentRequirements[1].requiredQuantity == 3)
  for _, reagent in ipairs(second.reagents) do
    assert(reagent.inputTotalComplete == true and reagent.item.id ~= 236777)
  end
  for _, recipeId in ipairs({ 1230854, 1230869 }) do
    local totals = api.GetRecipeOutcomes(recipeId).totals
    assert(totals.resourcefulnessAuthoritativeProcCountObservedCount == 1 and totals.matchedCraftCount == 0)
    for _, reagent in ipairs(api.GetRecipeReagentStatistics(recipeId).reagents) do assert(reagent.matchedCraftCount == 0) end
  end
  assert(first.materialsSavingsEligible == false and second.materialsSavingsEligible == false)
  ;(function()
    local window = loadUI().productionWindow
    window:OpenCraft(890)
    local page = window.craftDetailPage
    local shape = {}
    for _, row in ipairs(page.returnedReagents.items) do
      shape[#shape + 1] = (row.qualityUnknown and "?" or row.item.id) .. "=" .. tostring(row.required) .. "/" .. tostring(row.returned)
    end
    assert(table.concat(shape, ";") == "236949=1/0;240991=5/0;236761=8/0;?=3/0;236774=3/0;247726=1/0", table.concat(shape, ";"))
    assert(page.inputEvidence.text == "", page.inputEvidence.text)
    window:OpenCraft(889)
    local returnedRow
    for _, row in ipairs(page.returnedReagents.items) do if row.item.id == 236761 then returnedRow = row end end
    assert(returnedRow.required == 3 and returnedRow.returned == 2)
    assert(page.returnedReagents.columns[3].exact(returnedRow):find("Crafting-order materials don't count toward your savings.", 1, true))
    window:Hide()
  end)()
  local loaded = reload(core.ledger.database)
  assert(environment.ArtisanLogbookAPI.GetCraft(890).request.id == 239)
  loaded.ledger:Prune(current + 61 * 86400)
  assert(environment.ArtisanLogbookAPI.GetRecipeOutcomes(1230869).totals.matchedCraftCount == 0)
  environment.Enum, environment.C_CraftingOrders = savedEnum, savedOrders
  environment.time, environment.GetServerTime = savedTime, savedServerTime
  for _, name in ipairs({ "GetRecipeSchematic", "GetRecipeInfo", "GetRecipeQualityItemIDs",
      "GetCraftingOperationInfoForOrder" }) do environment.C_TradeSkillUI[name] = savedMethods[name] end
  print("PASS consecutive Patron trace ordering, fixed/modified namespaces, customer omission and no personal savings")
end)()

;(function()
  local savedEnum = environment.Enum
  local savedMethods = {}
  for _, name in ipairs({ "GetRecipeSchematic", "GetRecipeInfo", "GetRecipeQualityItemIDs" }) do
    savedMethods[name] = environment.C_TradeSkillUI[name]
  end
  local recipeId, outputId, mote = 1236491, 243734, 236949
  environment.Enum = { TradeskillSlotDataType = { Reagent = 1, ModifiedReagent = 2, Currency = 3 },
    CraftingReagentType = { Basic = 1, Modifying = 0, Finishing = 2 } }
  -- Older captures of this shape stored only Mote of Light: the shared index dropped the family slot.
  environment.C_TradeSkillUI.GetRecipeSchematic = function(id)
    if id ~= recipeId then return nil end
    return { recipeID = id, outputItemID = outputId, reagentSlotSchematics = {
      { dataSlotType = 1, reagentType = 1, required = true, dataSlotIndex = 1, quantityRequired = 5,
        reagents = { { itemID = mote } } },
      { dataSlotType = 2, reagentType = 1, required = true, dataSlotIndex = 1, quantityRequired = 3,
        reagents = { { itemID = 243599 }, { itemID = 243600 } } },
      { dataSlotType = 2, reagentType = 2, required = false, dataSlotIndex = 3, quantityRequired = 1,
        reagents = { { itemID = 247788 } } },
    } }
  end
  environment.C_TradeSkillUI.GetRecipeInfo = function(id)
    if id == recipeId then return { recipeID = id, name = "Thalassian Phoenix Oil" } end
  end
  environment.C_TradeSkillUI.GetRecipeQualityItemIDs = function(id)
    if id == recipeId then return { 243733, outputId } end
  end
  local core = reload(nil)
  core.ledger:AddDimension("item", mote, { name = "Mote of Light" })
  core.ledger:AddDimension("item", 243599, { name = "Eversinging Dust" })
  core.ledger:AddDimension("item", 243600, { name = "Eversinging Dust" })
  hooks.CraftRecipe(recipeId, 1, {}, nil, nil, true)
  core.HandleRetailEvent("TRADE_SKILL_CRAFT_BEGIN", recipeId)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 9601, itemID = outputId, quantity = 5,
    concentrationSpent = 424, resourcesReturned = { { reagent = { itemID = mote }, quantity = 2 } } })
  local api = environment.ArtisanLogbookAPI
  local craft = api.GetCraft(core.ledger.database.crafts[#core.ledger.database.crafts].id)
  assert(craft.request and craft.recipe.id == recipeId and craft.outcomeSource == "native")
  assert(#craft.request.fixedReagents == 1 and craft.request.fixedReagents[1].requiredQuantity == 5)
  assert(craft.grossRequirementsComplete == true and #craft.reagentRequirements == 1)
  local family = craft.reagentRequirements[1]
  assert(family.dataSlotIndex == 1 and family.requiredQuantity == 3 and #family.candidateItems == 2)

  local window = loadUI().productionWindow
  window:OpenCraft(craft.id)
  local page = window.craftDetailPage
  local items = page.returnedReagents.items
  assert(#items == 2, #items)
  assert(items[1].item.id == mote and items[1].name == "Mote of Light" and not items[1].qualityUnknown)
  assert(items[1].required == 5 and items[1].returned == 2)
  assert(items[2].qualityUnknown and items[2].name == "Eversinging Dust")
  assert(items[2].required == 3 and items[2].returned == 0)
  local columns = page.returnedReagents.columns
  assert(#columns == 4 and columns[2].value(items[2]) == "3" and columns[3].value(items[2]) == "0")
  assert(columns[2].value(items[1]) == "5" and columns[3].value(items[1]) == "2")
  assert(columns[4].value(items[1]) == "3" and columns[4].value(items[2]) == "3")
  assert(columns[2].exact(items[2]) == "This recipe requires 3 Eversinging Dust. The quality used wasn't recorded.")
  assert(columns[3].exact(items[1]) == "2 Mote of Light were returned by Resourcefulness.")
  assert(page.inputEvidence.text == "", page.inputEvidence.text)
  environment.Enum = savedEnum
  for _, name in ipairs({ "GetRecipeSchematic", "GetRecipeInfo", "GetRecipeQualityItemIDs" }) do
    environment.C_TradeSkillUI[name] = savedMethods[name]
  end
  print("PASS Thalassian Phoenix Oil detail shows fixed input, quality family expectation and returns without double counting")
end)()

;(function()
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  local now = environment.GetServerTime()
  ledger:AddDimension("profession", 171, { name = "Alchemy" })
  ledger:AddDimension("profession", 333, { name = "Enchanting" })
  ledger:AddDimension("recipe", 3501, { name = "Tooltip potion", professionId = 171 })
  ledger:AddDimension("recipe", 3502, { name = "Tooltip enchant", professionId = 333 })
  ledger:AddDimension("item", 3503, { name = "Potion" })
  ledger:AddDimension("item", 3504, { name = "Dust" })
  local function record(recipeId, itemId, quantity, operation)
    assert(ledger:SubmitCraft(recipeId, 1, false))
    ledger:BeginCraft(recipeId)
    return assert(environment.RecordFixtureResult(ledger, { operationID = operation, itemID = itemId,
      quantity = quantity, multicraft = 0, hasIngenuityProc = false, resourcesReturned = {} }))
  end
  ledger.wall = function() return now - 40 * 86400 end
  record(3501, 3503, 7, 1)
  ledger.wall = environment.GetServerTime
  local firstKey = api.GetCharacters()[1].key
  record(3501, 3503, 2, 2)
  ledger:CreateSession({ characterName = "Other tooltip crafter", characterGUID = "Player-tooltip-other" })
  record(3501, 3504, 3, 3)
  record(3502, 3504, 8, 4)
  local ui = loadUI().UI
  local tooltip, owner = environment.GameTooltip, environment.CreateFrame("Frame")
  local function row(label)
    for _, entry in ipairs(tooltip.rows) do if entry.label == label .. ":" then return entry end end
    error("Missing tooltip row: " .. label)
  end
  local function color(entry, style)
    local expected = ui.Tooltip.colors[style]
    for index = 1, 3 do assert(entry.colors[index + 3] == expected[index], style) end
    for index = 1, 3 do assert(entry.colors[index] == ui.Tooltip.colors.label[index]) end
  end
  local from, to = ui.Range(now, 30)
  local filter = { time = { from = from, to = to }, characters = { firstKey }, professions = { 171 } }
  local recipe = api.GetCraft(2).recipe
  ui.RecipeTooltip(owner, recipe, filter)
  assert(tooltip.text == "Tooltip potion" and row("Total crafts").value == "1")
  assert(row("Characters").value == "1" and row("Total produced").value == "2")
  assert(row("Resourcefulness").value == "0.0% (0/1)")
  color(row("Resourcefulness"), "muted")
  local fromFormat = os.date("!%Y", from) == os.date("!%Y", to - 1) and "!%d %b" or "!%d %b %Y"
  local scope = os.date(fromFormat, from) .. " - " .. os.date("!%d %b %Y", to - 1) ..
    " UTC / |cff3399ffTestCrafter|r"
  assert(tooltip.lines[1] == "Alchemy" and tooltip.lines[2] == scope, tostring(tooltip.lines[2]))
  assert(not table.concat(tooltip.lines, "\n"):find("Profession:", 1, true))
  for index = 1, 3 do
    assert(tooltip.lineStyles[scope][index] == 1)
    assert(tooltip.lineStyles["Alchemy"][index] == 1)
  end
  color(row("Total produced"), "value")
  assert(tooltip.clamped and tooltip.anchor == "ANCHOR_RIGHT" and tooltip.titleStyle[5] == true)
  assert(row("Last crafted (retained)").value == ui.DateTime(now, true))
  local day = math.floor(now / 86400) * 86400
  owner:SetPoint("BOTTOMRIGHT", environment.UIParent, "BOTTOMRIGHT", -4, 4)
  owner:SetScale(.65)
  ui.Tooltip.Begin(owner, "Small-scale edge scope")
  ui.Tooltip.Scope({ time = { from = day, to = day + 86400 } }, recipe)
  assert(#tooltip.lines == 1 and tooltip.lines[1] == os.date("!%d %b %Y", day) .. " UTC / All characters")
  assert(tooltip.clamped and tooltip.anchor == "ANCHOR_RIGHT" and tooltip.titleStyle[5] == true)
  ui.Tooltip.Begin(owner, "Same-year scope")
  ui.Tooltip.Scope({ time = { from = day, to = day + 2 * 86400 } }, recipe)
  assert(#tooltip.lines == 1 and tooltip.lines[1] == os.date("!%d %b", day) .. " - " ..
    os.date("!%d %b %Y", day + 86400) .. " UTC / All characters")
  ui.Tooltip.Begin(owner, "Empty profession selection")
  ui.Tooltip.Scope({ professions = {} }, recipe)
  assert(tooltip.lines[2] == "Profession: No professions")
  ui.RecipeTooltip(owner, recipe, { professions = { 333 } })
  assert(row("Total crafts").value == "0" and row("Total produced").value == "Not available")
  assert(table.concat(tooltip.lines, "\n"):find("Profession: Enchanting", 1, true))
  ui.RecipeTooltip(owner, recipe, {})
  assert(tooltip.lines[2] == "All time / All characters")
  assert(row("Total crafts").value == "3" and row("Characters").value == "2")
  assert(row("Total produced").value == "12")
  ledger:Prune(now + 61 * 86400)
  ui.RecipeTooltip(owner, recipe, {})
  assert(row("Total crafts").value == "3" and row("Characters").value == "2")
  assert(row("Last craft day (UTC)").value == os.date("!%Y-%m-%d", now))
  color(row("Last craft day (UTC)"), "partial")

  local originalOutcomes = api.GetRecipeOutcomes
  api.GetRecipeOutcomes = function(id, scope, options)
    assert(id == recipe.id and scope.time == nil and scope.characters == nil and scope.professions == nil)
    assert(options.buckets == 1)
    return { totals = { craftCount = 3, outputQuantity = 4, outputQuantityObservedCount = 1,
      multicraftProcCount = 1, multicraftProcCountObservedCount = 2,
      multicraftBonus = 2, multicraftBonusObservedCount = 1,
      resourcefulnessProcCount = 2, resourcefulnessProcCountObservedCount = 2,
      resourcefulnessAuthoritativeProcCount = 0, resourcefulnessAuthoritativeProcCountObservedCount = 1,
      ingenuityProcCountObservedCount = 0 } }
  end
  ui.RecipeTooltip(owner, recipe, {})
  assert(row("Multicraft procs").value == "50.0%" and row("Extra output").value == "2 known")
  assert(row("Resourcefulness").value == "0.0% (0/1)" and row("Ingenuity").value == "Not available")
  assert(row("Total produced").value == "4 known")
  color(row("Multicraft procs"), "partial"); color(row("Extra output"), "partial")
  color(row("Resourcefulness"), "partial"); color(row("Ingenuity"), "muted")
  local resourceCoverage = "1/3 authoritative; +2 unverified procs"
  assert(table.concat(tooltip.lines, "\n"):find(resourceCoverage, 1, true))
  assert(tooltip.lineStyles[resourceCoverage][1] == ui.Tooltip.colors.partial[1])
  assert(not table.concat(tooltip.lines, "\n"):find("known return procs", 1, true))
  local coverageLines = 0
  for _, text in ipairs(tooltip.lines) do
    if text:find("authoritative", 1, true) or text:find("unverified", 1, true) then coverageLines = coverageLines + 1 end
  end
  assert(coverageLines == 1)
  api.GetRecipeOutcomes = originalOutcomes

  local craft = { id = 35, timestamp = now, recipe = recipe,
    character = { name = "Crafter", classFile = "MAGE" }, profession = { name = "Alchemy" },
    outputItem = { id = 3503, name = "Potion" }, outputQuantity = 8, outputQuality = 3,
    concentrationSpent = 166, multicraftBonus = 3, hasIngenuityProc = false, ingenuityRefund = 99,
    hasResourcefulnessProc = true, resourcefulnessComplete = true, reagents = {
      { item = { id = 11, name = "Flux" }, returnedQuantity = 2 },
      { item = { id = 12, name = "Herb" }, returnedQuantity = 1 },
      { item = { id = 13, name = "Dust" }, returnedQuantity = 3 },
    } }
  ui.CraftTooltip(owner, craft)
  assert(tooltip.lines[1] == "|cff3399ffCrafter|r - Alchemy")
  for index = 1, 3 do assert(tooltip.lineStyles[tooltip.lines[1]][index] == 1) end
  assert(ui.Tooltip.colors.label[1] == .5 and ui.Tooltip.colors.label[2] == .7 and ui.Tooltip.colors.label[3] == 1)
  assert(row("Quality").value == "Rank 3" and row("Concentration").value == "166")
  assert(row("Produced").value == "8" and row("Multicraft").value == "+3 extra")
  assert(row("Ingenuity").value == "No proc" and row("Resourcefulness").value == "Triggered")
  color(row("Multicraft"), "positive"); color(row("Ingenuity"), "muted")
  assert(table.concat(tooltip.lines, "\n"):find("+1 more materials", 1, true))
  assert(#tooltip.rows == 11 and row("Craft type").value == "Craft type not recorded")
  assert(tooltip.titleStyle[1] == 1 and tooltip.titleStyle[2] == .82 and tooltip.titleStyle[5] == true)
  craft.outputItem.name = recipe.name
  craft.outputQuantity, craft.multicraftBonus, craft.hasIngenuityProc, craft.ingenuityRefund = 19, 14, true, 218
  ui.CraftTooltip(owner, craft)
  assert(#tooltip.rows == 10 and row("Produced").value == "19")
  for _, entry in ipairs(tooltip.rows) do assert(entry.label ~= "Output:") end
  assert(row("Multicraft").value == "+14 extra" and row("Ingenuity").value == "+218 refunded")
  color(row("Multicraft"), "positive"); color(row("Ingenuity"), "positive")
  craft.outputItem.name = "Different output"
  ui.CraftTooltip(owner, craft)
  assert(row("Output").value == "Different output" and row("Produced").value == "19")
  craft.outputItem.name = "Potion"
  craft.outputQuantity, craft.multicraftBonus, craft.hasIngenuityProc, craft.ingenuityRefund = 8, 3, false, 99
  craft.resourcefulnessComplete = nil
  ui.CraftTooltip(owner, craft)
  assert(tooltip.lineStyles["Returns partially recorded"][1] == 1)
  craft.multicraftBonus = 0
  ui.CraftTooltip(owner, craft)
  assert(row("Multicraft").value == "No proc"); color(row("Multicraft"), "muted")
  ui.CraftTooltip(owner, { recipe = { name = string.rep("Long recipe name ", 25) } })
  assert(tooltip.text == ui.Elide(string.rep("Long recipe name ", 25), 90) and #tooltip.rows == 9)
  for _, label in ipairs({ "Date", "Quality", "Concentration", "Produced", "Multicraft", "Resourcefulness", "Ingenuity" }) do
    assert(row(label).value == "Not recorded", label); color(row(label), "muted")
  end
  assert(not table.concat(tooltip.lines, "\n"):find("Materials Returned", 1, true))

  local clicks = 0
  local list = ui.ScrollList(owner, 0, 0, 600, 120, ui.HistoryColumns(600), function() clicks = clicks + 1 end)
  local second = { id = 36, timestamp = now, recipe = recipe, outputItem = { id = 3504, name = "Dust" }, outputQuantity = 3 }
  list:Append({ craft, second })
  local parent, cell = list.rows[1], list.rows[1].widgets[1].widget
  parent.mouseOver = true
  parent.scripts.OnEnter(parent)
  assert(tooltip.text == "Tooltip potion" and row("Produced").value == "8")
  cell.scripts.OnEnter(cell)
  assert(tooltip.itemId == 3503 and cell.propagateClicks)
  parent.scripts.OnEnter(parent)
  parent.scripts.OnLeave(parent)
  assert(tooltip.itemId == 3503 and tooltip.owner == cell and tooltip.shown)
  cell.scripts.OnLeave(cell)
  ui.Tooltip.lifecycle.scripts.OnUpdate(ui.Tooltip.lifecycle)
  assert(tooltip.text == "Tooltip potion" and tooltip.owner == parent and tooltip.shown)
  local otherCell = ui.ItemCell(parent, 300, 100)
  otherCell:Update({ id = 3504, name = "Dust" })
  cell.scripts.OnEnter(cell); cell.scripts.OnLeave(cell); otherCell.scripts.OnEnter(otherCell)
  assert(not ui.Tooltip.lifecycle.scripts.OnUpdate and tooltip.itemId == 3504)
  cell.scripts.OnLeave(cell)
  assert(tooltip.shown and tooltip.owner == otherCell)
  parent.scripts.OnClick(parent)
  assert(clicks == 1)
  otherCell.scripts.OnLeave(otherCell)
  parent.mouseOver = false
  ui.Tooltip.lifecycle.scripts.OnUpdate(ui.Tooltip.lifecycle)
  assert(not tooltip.shown)
  parent.scripts.OnEnter(parent); list:Repaint(); assert(not tooltip.shown)
  parent.scripts.OnEnter(parent); list.scroll.scripts.OnVerticalScroll(list.scroll); assert(not tooltip.shown)
  parent.scripts.OnEnter(parent); list:Hide(); assert(not tooltip.shown)
  list:Show(); list.rows[2].scripts.OnEnter(list.rows[2])
  assert(row("Output").value == "Dust" and row("Produced").value == "3")
  assert(row("Multicraft").value == "Not recorded")
  list:Reset(); assert(not tooltip.shown)
  list:Append({ second }); parent.scripts.OnEnter(parent)
  assert(row("Output").value == "Dust" and not table.concat(tooltip.lines, "\n"):find("Flux", 1, true))
  local native = tooltip.SetItemByID
  tooltip.SetItemByID = function() error("Item data unavailable") end
  cell.scripts.OnEnter(cell)
  assert(tooltip.text == "Dust" and tooltip.itemId == nil)
  tooltip.SetItemByID = native
  list:Reset()
  parent.scripts.OnEnter(parent)
  assert(not tooltip.shown)
  print("PASS structured tooltips: filter scope, pruned/partial measurements, semantic colors, native precedence, lifecycle and multiple outputs")
end)()

;(function()
  local core = reload(nil)
  local ledger, api = core.ledger, environment.ArtisanLogbookAPI
  ledger:AddDimension("profession", 171, { name = "Alchemy" })
  ledger:AddDimension("recipe", 16001, { name = "Configuration potion", professionId = 171 })
  ledger:AddDimension("item", 16002, { name = "Configuration potion" })
  for index, kind in ipairs({ "personal", "patron" }) do
    assert(ledger:SubmitCraft(16001, 1, true, nil,
      { { dataSlotIndex = 1, quantity = 5, reagent = { itemID = 8 } } }, nil, kind == "personal", {
        context = { kind = kind, source = "submitted-call", isRecraft = false },
        configuration = { scope = "request", stats = { multicraft = { rating = 180, ratingPct = 12.5 } },
          useConcentration = true, finishingCoverage = "submitted", finishingReagents = {},
          buffsCoverage = "supported-list", buffs = {} } }))
    assert(ledger:RecordResult({ operationID = index, itemID = 16002, quantity = index + 1, multicraft = index,
      resourcesReturned = { { reagent = { itemID = 8 }, quantity = 1 } } }))
  end
  if type(environment.ArtisanLogbookUISettings) ~= "table" then environment.ArtisanLogbookUISettings = {} end
  local initialSettings = environment.ArtisanLogbookUISettings
  local previousLegacyCraftType = initialSettings.craftType
  initialSettings.craftType = "orders"
  local consumer = loadUI()
  local ui, window = consumer.UI, consumer.productionWindow
  local settingsBeforeFilters = tracer.Trace.Serialize(environment.ArtisanLogbookUISettings)
  assert(ui.DefaultCraftType() == false)
  window:Show(); window:Activate("Overview")
  local overview = window.pages.Overview
  assert(overview.filters.craftType.value == false and overview.filters.period.state.days == 30)
  assert(window.pages.Overview.summary.totals.craftCount == 2)
  overview.filters.craftType:Choose("personal")
  overview.filters.period:Choose(7)
  assert(overview:Filter().craftType == "personal" and
    overview:Filter().time.to - overview:Filter().time.from == 7 * 86400)
  assert(window.pages.Overview.summary.totals.craftCount == 1)
  window:Activate("Reagents")
  local reagentCatalogue = window.pages.Reagents
  assert(reagentCatalogue.filters.craftType.value == false and reagentCatalogue.filters.period.state.days == false)
  reagentCatalogue.filters.craftType:Choose("patron")
  reagentCatalogue.filters.period:Choose(30)
  assert(reagentCatalogue:Filter().craftType == "patron" and
    reagentCatalogue:Filter().time.to - reagentCatalogue:Filter().time.from == 30 * 86400)
  window:Activate("Overview")
  assert(overview.filters.craftType.value == "personal" and overview.filters.period.state.days == 7)
  assert(overview:Filter().craftType == "personal")
  local character = api.GetCharacters()[1]
  for _, destination in ipairs({ { "Logbook" }, { "Recipes" }, { "Character", character },
      { "Profession", { skillLineId = 171, name = "Alchemy" } }, { "Reagents" },
      { "Recipe", { id = 16001, name = "Configuration potion", profession = { skillLineId = 171 } } } }) do
    window:Activate(destination[1], destination[2])
    local page = window.pages[destination[1]]
    if page.filters and page.filters.craftType then assert(page.filters.craftType.value ~= "personal") end
  end
  local recipePage = window.pages.Recipe
  assert(recipePage.outcomes:Filter().craftType == nil)
  recipePage.outcomes.filters.craftType:Choose("orders")
  assert(recipePage.outcomes:Filter().craftType == "orders")
  window:Activate("Overview")
  assert(overview.filters.craftType.value == "personal")
  window:Activate("Recipe", { id = 16001, name = "Configuration potion", profession = { skillLineId = 171 } })
  assert(recipePage.outcomes:Filter().craftType == "orders")
  window:Activate("Reagent", { id = 8, name = "Bloom" })
  local reagentDetail = window.pages.Reagent
  assert(reagentDetail:Filter().craftType == nil)
  reagentDetail.filters.craftType:Choose("personal")
  assert(reagentDetail:Filter().craftType == "personal")
  assert(reagentCatalogue.filters.craftType.value == "patron")
  window:Activate("Overview")
  window:Activate("Reagent", { id = 8, name = "Bloom" })
  assert(reagentDetail.filters.craftType.value == "personal" and reagentDetail:Filter().craftType == "personal")
  assert(tracer.Trace.Serialize(environment.ArtisanLogbookUISettings) == settingsBeforeFilters,
    "active page filters must not write SavedVariables")
  local detail = ui.CraftDetail(environment.CreateFrame("Frame"), 800, 640, function() end)
  detail:ShowCraft(1)
  assert(detail.tabs.body.contentStyle == "dark" and detail.tabViews.Result.parent == detail.tabs.body and
    detail.tabViews.Ingredients.parent == detail.tabs.body and detail.tabViews.Configuration.parent == detail.tabs.body)
  assert(#detail.configurationPanel.rows.stats == 6)
  assert(detail.configurationPanel.rows.stats[3].value == "12.5%")
  assert(detail.configurationPanel.rows.buffsStatus == "No supported profession phial detected; other buffs aren't checked.")
  for _, selected in ipairs({ "Ingredients", "Configuration", "Result", "Configuration", "Ingredients" }) do
    detail.tabs:Select(selected)
    for _, name in ipairs({ "Result", "Ingredients", "Configuration" }) do
      assert(detail.tabViews[name]:IsShown() == (name == selected), name)
    end
  end
  detail:ShowCraft(1)
  assert(detail.tabs.activeView == "Result")
  detail.configurationTab.scripts.OnClick(detail.configurationTab)
  assert(detail.tabViews.Configuration:IsShown() and detail.configurationPanel:IsShown() and
    not detail.tabViews.Ingredients:IsShown())
  local inspected = api.GetCraft(1)
  assert(inspected.configuration.scope == nil and inspected.configurationObservation.scope == "request")
  inspected.configurationObservation.scope = "attempt-start"
  assert(ui.ConfigurationRows(inspected).provenance:find("Observed when crafting started", 1, true))
  local partial = ui.ConfigurationRows({
    configuration = { stats = { baseSkill = 100, multicraft = { rating = 80, ratingPct = 23.799999237061 } } },
    configurationObservation = { equipmentCoverage = "partial", buffsCoverage = "partial",
      finishingCoverage = "partial", scope = "request" },
  })
  assert(partial.stats[1].value == "Base 100" and partial.stats[1].explanation:find("total isn't shown", 1, true))
  assert(partial.stats[3].value == "23.8%" and partial.equipment[1] == nil)
  assert(partial.buffsStatus:find("couldn't be checked", 1, true))
  assert(partial.finishingStatus:find("weren't identified", 1, true))
  assert(partial.provenance:find("Observed when crafting was requested", 1, true))
  local absent = ui.ConfigurationRows({ context = { kind = "unknown" }, configurationCoverage = "unavailable" })
  assert(absent.emptyTitle == "Configuration unavailable" and
    absent.emptyMessage == "Equipment, stats and buffs aren't available for this craft.")
  assert(ui.ConfigurationRows({ configurationCoverage = "changed" }).emptyMessage ==
    "Conditions changed during this attempt, so no single setup can be shown.")
  assert(ui.ConfigurationRows({ configurationCoverage = "batch-unobserved" }).emptyMessage ==
    "No separate setup observation is available for this batch attempt.")
  assert(ui.ConfigurationRows({ configuration = { equipment = {}, buffs = {}, finishingReagents = {} },
    configurationObservation = { equipmentCoverage = "observed", buffsCoverage = "supported-list",
      finishingCoverage = "submitted" } }).finishingStatus == "None selected")
  local requestOnly = ui.ConfigurationRows({ configurationCoverage = "changed", context = { kind = "personal" },
    request = { configuration = { stats = { baseSkill = 125 } },
      configurationObservation = { scope = "request" } } })
  assert(requestOnly.stats[1].value == "Base 125" and requestOnly.provenance ==
    "Request-time setup shown; conditions changed during this attempt")
  local savedGetCraft = api.GetCraft
  api.GetCraft = function(id)
    local craft = savedGetCraft(id)
    craft.multicraftBonus, craft.concentrationSpent = 0, 0
    craft.hasIngenuityProc, craft.hasResourcefulnessProc, craft.resourcefulnessComplete = false, false, true
    craft.outcomeSource = "native"
    craft.reagents = { { item = { id = 8, name = "Bloom" }, allocatedQuantity = 2, returnedQuantity = 0 } }
    return craft
  end
  detail:ShowCraft(1)
  assert(detail.resultView.outcomeCards.multicraft.value.text == "No bonus items")
  assert(detail.resultView.outcomeCards.concentration.value.text == "None spent")
  assert(detail.resultView.outcomeCards.ingenuity.value.text == "Not triggered")
  assert(detail.resultView.outcomeCards.resourcefulness.value.text == "Not triggered")
  api.GetCraft = function(id)
    local craft = savedGetCraft(id)
    craft.multicraftBonus, craft.concentrationSpent, craft.hasIngenuityProc = nil, nil, nil
    craft.resourcefulnessComplete, craft.hasResourcefulnessProc, craft.outcomeSource = nil, nil, nil
    craft.outputQuality, craft.recipe.maxQuality = 1, nil
    craft.reagents = { { item = { id = 8, name = "Bloom" }, allocatedQuantity = 2 } }
    return craft
  end
  detail:ShowCraft(1)
  assert(detail.resultView.outcomeCards.multicraft.value.text == "-" and
    detail.resultView.outcomeCards.ingenuity.value.text == "-" and
    detail.resultView.outcomeCards.concentration.value.text == "-" and
    detail.resultView.outcomeCards.quality.value.text == "Rank 1" and
    detail.resultView.outcomeCards.resourcefulness.value.text == "-")
  api.GetCraft = savedGetCraft
  detail:ShowCraft(1)
  local savedItemApi, savedItemIcon, savedSpellApi = environment.C_Item, environment.GetItemInfo, environment.C_Spell
  environment.C_Item = environment.C_Item or {}
  local savedItemInfo = environment.C_Item.GetItemInfo
  local itemReady = false
  environment.C_Item.GetItemInfo = function(itemId)
    if itemReady and itemId == 88001 then return "Profession Tool" end
    if itemReady and itemId == 88002 then return "Finishing Salt" end
  end
  environment.C_Item.RequestLoadItemDataByID = function() end
  environment.C_Spell = { GetSpellName = function() return "Ingenuity phial" end,
    GetSpellTexture = function() return "Spell-Ingenuity" end }
  environment.GetItemInfo = nil
  local equipmentPanel = detail.configurationPanel
  local equipmentCraft = { configuration = { equipment = { { slot = 20, itemID = 88001, guid = "private-guid" } },
      stats = {}, buffs = { { spellID = 432306, applications = 2 } },
      finishingReagents = { { itemID = 88002, quantity = 3 } } },
    configurationObservation = { scope = "attempt-start", equipmentCoverage = "observed",
      buffsCoverage = "supported-list", finishingCoverage = "submitted" } }
  detail.craft = equipmentCraft
  equipmentPanel:ShowCraft(equipmentCraft)
  assert(equipmentPanel.itemCells[1].cell.label.text == "#88001" and
    equipmentPanel.itemCells[1].cell.item.name == nil)
  assert(equipmentPanel.rows.equipment[1].role == "Profession tool" and equipmentPanel.itemCells[1].cell.item.guid == nil)
  assert(equipmentPanel.buffRows[1].label.text == "Ingenuity phial" and
    equipmentPanel.buffRows[1].stacks.text == "x2" and equipmentPanel.buffRows[1].icon.texture == "Spell-Ingenuity")
  assert(equipmentPanel.reagentCells[1].label.text == "#88002" and
    equipmentPanel.reagentCells[1].item.name == nil)
  equipmentPanel:ShowCraft({ context = { kind = "unknown" }, configurationCoverage = "unavailable" })
  assert(equipmentPanel.emptyTitle:IsShown() and not equipmentPanel.statCards[1]:IsShown())
  equipmentPanel:ShowCraft(equipmentCraft)
  assert(not equipmentPanel.emptyTitle:IsShown() and equipmentPanel.statCards[1]:IsShown())
  itemReady = true
  for _, id in ipairs({ 88001, 88002 }) do
    local count = #frames
    for index = 1, count do
      local frame = frames[index]
      if frame.events.GET_ITEM_INFO_RECEIVED and frame.scripts.OnEvent then
        frame.scripts.OnEvent(frame, "GET_ITEM_INFO_RECEIVED", id, true)
      end
    end
  end
  assert(equipmentPanel.itemCells[1].cell.label.text == "Profession Tool")
  assert(equipmentPanel.reagentCells[1].label.text == "Finishing Salt")
  local narrowPanel = ui.ConfigurationPanel(environment.CreateFrame("Frame"), 0, 0, 500, 180)
  assert(narrowPanel.statColumns == 2)
  local compactDetail = ui.CraftDetail(environment.CreateFrame("Frame"), 500, 380, function() end)
  compactDetail:ShowCraft(1)
  assert(compactDetail.tabs.views.Result:GetHeight() > 0 and compactDetail.tabs.views.Ingredients:GetHeight() > 0 and
    compactDetail.tabs.views.Configuration:GetHeight() > 0)
  assert(compactDetail.configurationPanel.statColumns == 2)
  local savedCraftQuery = api.GetCraft
  api.GetCraft = function(id)
    local craft = savedCraftQuery(id)
    craft.outputItem.name = string.rep("Long item name ", 8)
    return craft
  end
  compactDetail:ShowCraft(1)
  assert(not compactDetail.heading.text:find("\n", 1, true) and compactDetail.heading.text:find("...", 1, true))
  api.GetCraft = savedCraftQuery

  local modalDetail = window.craftDetailPage
  window:OpenCraft(1)
  modalDetail.tabs:Select("Ingredients")
  modalDetail.returnedReagents.scroll:SetVerticalScroll(25)
  modalDetail.tabs:Select("Configuration")
  modalDetail.configurationPanel.scroll:SetVerticalScroll(35)
  window:OpenCraft(2)
  assert(window.openCraftId == 2 and modalDetail.tabs.activeView == "Result")
  assert(modalDetail.producedValue.text == "3 items" and #modalDetail.returnedReagents.items > 0)
  assert(modalDetail.returnedReagents.scroll:GetVerticalScroll() == 0 and
    modalDetail.configurationPanel.scroll:GetVerticalScroll() == 0)
  window:OpenCraft(1)
  assert(window.openCraftId == 1 and modalDetail.tabs.activeView == "Result" and modalDetail.producedValue.text == "2 items")
  for _, selected in ipairs({ "Ingredients", "Result", "Configuration", "Ingredients", "Result" }) do
    modalDetail.tabs:Select(selected)
    for _, name in ipairs({ "Result", "Ingredients", "Configuration" }) do
      assert(modalDetail.tabViews[name]:IsShown() == (name == selected), name)
    end
  end
  window.craftDetailWindow:Hide()
  environment.C_Item.GetItemInfo, environment.C_Item, environment.GetItemInfo, environment.C_Spell =
    savedItemInfo, savedItemApi, savedItemIcon, savedSpellApi
  window:Activate("Overview")
  assert(overview.filters.craftType.value == "personal" and overview.filters.period.state.days == 7)
  assert(overview.summary.totals.craftCount == 1 and overview.summary.totals.outputQuantity == 2)
  window:Activate("Reagents")
  assert(reagentCatalogue.filters.craftType.value == "patron" and reagentCatalogue.filters.period.state.days == 30)
  window:Activate("Recipe", { id = 16001, name = "Configuration potion", profession = { skillLineId = 171 } })
  assert(recipePage.outcomes:Filter().craftType == "orders")
  window:Activate("Reagent", { id = 8, name = "Bloom" })
  assert(reagentDetail.filters.craftType.value == "personal")
  window:Hide()
  window:Show()
  window:Activate("Overview")
  assert(overview.filters.craftType.value == "personal" and overview.filters.period.state.days == 7)
  assert(environment.ArtisanLogbookUISettings.craftType == "orders" and
    tracer.Trace.Serialize(environment.ArtisanLogbookUISettings) == settingsBeforeFilters)
  window:Hide()

  assert(ui.ContextText({ context = { kind = "personal-order", isRecraft = true } }) == "Personal order (recraft)")
  assert(ui.ConfigurationRows({ context = { kind = "unknown" } }).emptyMessage ==
    "Equipment, stats and buffs aren't available for this craft.")
  local reloaded = loadUI()
  assert(reloaded.UI.DefaultCraftType() == false)
  assert(reloaded.productionWindow.pages.Overview.filters.craftType.value == false and
    reloaded.productionWindow.pages.Overview.filters.period.state.days == 30)
  assert(reloaded.productionWindow.pages.Reagents.filters.craftType.value == false and
    reloaded.productionWindow.pages.Reagents.filters.period.state.days == false)
  local settings = environment.ArtisanLogbookUISettings
  local oldDefault = settings.defaultCraftType
  settings.defaultCraftType = "patron"
  assert(reloaded.productionWindow.pages.Overview.filters.craftType.value == false,
    "changing defaults must not rewrite an initialized page")
  local configured = loadUI()
  assert(configured.UI.DefaultCraftType() == "patron")
  assert(configured.productionWindow.pages.Overview.filters.craftType.value == "patron" and
    configured.productionWindow.pages.Reagents.filters.craftType.value == "patron")
  assert(configured.productionWindow.pages.Overview.filters.period.state.days == 30 and
    configured.productionWindow.pages.Reagents.filters.period.state.days == false)
  settings.defaultCraftType = oldDefault
  local afterReload = loadUI()
  assert(afterReload.productionWindow.pages.Overview.filters.craftType.value == false and
    afterReload.productionWindow.pages.Reagents.filters.craftType.value == false)
  initialSettings.craftType = previousLegacyCraftType
  print("PASS page-local craft and period filters, defaults, embedded filter state and configuration inspection")
end)()

;(function()
  -- Event order observed on Retail when concentration runs out mid-batch: two crafts
  -- complete, then the next cast fails quietly without succeeding or producing a result.
  local core = reload(nil)
  local ledger = core.ledger
  local decisions = {}
  core.diagnosticObserver = function(event, context) decisions[#decisions + 1] = { event = event, context = context } end
  local nextOperation = 81000
  local function succeed(guid)
    core.HandleRetailEvent("UNIT_SPELLCAST_START", "player", guid, 16001)
    core.HandleRetailEvent("UNIT_SPELLCAST_SUCCEEDED", "player", guid, 16001)
  end
  local function result()
    nextOperation = nextOperation + 1
    return core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
      { operationID = nextOperation, itemID = 456, quantity = 1 })
  end
  local batch = assert(ledger:SubmitCraft(16001, 4, true))
  for index = 1, 2 do
    succeed("Batch-" .. index)
    assert(result().requestId == batch.id)
  end
  core.HandleRetailEvent("UNIT_SPELLCAST_START", "player", "Batch-3", 16001)
  core.HandleRetailEvent("UNIT_SPELLCAST_FAILED_QUIET", "player", "Batch-3", 16001)
  core.HandleRetailEvent("UNIT_SPELLCAST_FAILED_QUIET", "player", "Batch-3", 16001)
  core.HandleRetailEvent("UPDATE_TRADESKILL_CAST_STOPPED", false)
  assert(ledger.pendingRequest == nil and not ledger.operationOwnershipUncertain)
  local decision = decisions[#decisions]
  assert(decision.event == "attempt-failed" and decision.context.ended == true and
    decision.context.event == "UNIT_SPELLCAST_FAILED_QUIET")
  core.HandleRetailEvent("TRADE_SKILL_CLOSE")
  local next = assert(ledger:SubmitCraft(16001, 1, false))
  succeed("Next-1")
  local craft = result()
  assert(craft.requestId == next.id and craft.requestCorrelationReason == nil)
  assert(not ledger.operationOwnershipUncertain)

  -- A cast that fails while an earlier successful cast still awaits its result stays
  -- conservative: that result could still arrive and cannot be told apart.
  assert(ledger:SubmitCraft(16001, 3, false))
  succeed("Lagged-1")
  core.HandleRetailEvent("UNIT_SPELLCAST_START", "player", "Lagged-2", 16001)
  core.HandleRetailEvent("UNIT_SPELLCAST_FAILED", "player", "Lagged-2", 16001)
  assert(ledger.pendingRequest == nil and ledger.operationOwnershipUncertain)
  assert(decisions[#decisions].context.ended == false and
    decisions[#decisions].context.correlationReason == "ownership-uncertain")
  assert(result().requestCorrelationReason == "ownership-quarantine")

  -- A matched interruption after the cast succeeded also keeps the quarantine.
  assert(ledger:CreateSession({}))
  assert(ledger:SubmitCraft(16001, 2, false))
  succeed("Succeeded-1")
  core.HandleRetailEvent("UNIT_SPELLCAST_INTERRUPTED", "player", "Succeeded-1", 16001)
  assert(ledger.pendingRequest == nil and ledger.operationOwnershipUncertain)

  -- Unrelated failures still change nothing.
  assert(ledger:CreateSession({}))
  assert(ledger:SubmitCraft(16001, 2, false))
  core.HandleRetailEvent("UNIT_SPELLCAST_START", "player", "Own-1", 16001)
  core.HandleRetailEvent("UNIT_SPELLCAST_FAILED", "player", "Other-1", 16001)
  assert(ledger.pendingRequest and ledger.pendingRequest.remaining == 2 and not ledger.operationOwnershipUncertain)
  print("PASS a batch that runs out of concentration ends cleanly; uncertain failures still quarantine")
end)()

;(function()
  local fixture = assert(loadfile("tests/fixtures/configuration-aliases.lua"))()
  local data = fixture(addon.Ledger, { wall = environment.GetServerTime })
  local restored = reload(data)
  assert(restored.ledger and not restored.ledgerError)
  assert(#environment.ArtisanLogbookAPI.GetCrafts().crafts == 2)
  local restoredUI = loadUI()
  local window = restoredUI.productionWindow
  local function poll(target)
    for _, frame in ipairs(frames) do
      if frame.parent == target and frame.scripts.OnUpdate then
        frame.scripts.OnUpdate(frame, 1.1)
      end
    end
  end
  window:Show()
  window:Activate("Logbook")
  assert(not window.unavailable:IsShown() and not window.captureStatus:IsShown())
  assert(#window.pages.Logbook.history.items == 2)
  window:OpenCraft(1)
  local activeLedger = restored.ledger
  restored.ledger, restored.ledgerError = nil, "Synthetic periodic failure"
  poll(window)
  assert(window.unavailable:IsShown() and not window.openCraftId)
  assert(not window.craftDetailWindow:IsShown())
  assert(window.visiblePage == window.unavailable)
  assert(window.unavailable.message:GetText():find("Synthetic periodic failure", 1, true))
  window:Activate("Recipes")
  assert(window.activeTab == "Recipes" and not window.pages.Recipes:IsShown())
  restored.ledgerError = "Synthetic updated error"
  poll(window)
  assert(window.unavailable.message:GetText():find("Synthetic updated error", 1, true))
  restored.ledger, restored.ledgerError = activeLedger, nil
  poll(window)
  assert(not window.unavailable:IsShown() and window.pages.Recipes:IsShown())
  window:Activate("Recipe", { id = 123, name = "Synthetic recipe" })
  window:OpenCraft(1)
  restored.ledger, restored.ledgerError = nil, "Synthetic recipe failure"
  poll(window)
  assert(window.unavailable:IsShown() and not window.openCraftId)
  assert(not window.pages.Recipe:IsShown())
  restored.ledger, restored.ledgerError = activeLedger, nil
  poll(window)
  assert(window.pages.Recipe:IsShown() and not window.unavailable:IsShown())
  window:Activate("Logbook")
  restored.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
    { operationID = 3, itemID = 456, quantity = 1 })
  assert(#restored.ledger.database.crafts == 3 and not restored.ledgerCaptureError)
  local broken = restored.Ledger.CopyObservation(data)
  broken.crafts[1].configurationKey = broken.nextConfigurationKey + 10
  local refused = reload(broken)
  assert(not refused.ledger and refused.ledgerError)
  local refusedUI = loadUI()
  window = refusedUI.productionWindow
  window:Show()
  assert(window.unavailable:IsShown() and window.captureStatus:IsShown())
  assert(window.unavailable.message:GetText():find(refused.ledgerError, 1, true))
  assert(window.unavailable.message:GetText():find("New crafts are not being recorded.", 1, true))
  assert(window.captureStatus:GetText() == "Craft capture is disabled.")
  for _, tab in ipairs({ "Overview", "Logbook", "Recipes", "Reagents", "Settings" }) do
    window:Activate(tab)
    window:Refresh()
    assert(window.unavailable:IsShown() and not window.pages[tab]:IsShown())
    assert(window.activeTab == tab and window.visiblePage == window.unavailable)
  end
  refused.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT",
    { operationID = 4, itemID = 456, quantity = 1 })
  assert(environment.ArtisanLogbookDB == broken and #broken.crafts == 2)
  refused.ledger = assert(refused.Ledger.New(nil, { wall = environment.GetServerTime }))
  assert(refused.CreateCurrentSession(refused.ledger))
  refused.ledgerError = nil
  window:Refresh()
  assert(not window.unavailable:IsShown() and not window.captureStatus:IsShown())
  assert(window.pages.Settings:IsShown())
  print("PASS issue 40: equivalent configurations load and capture; refused Core shows explicit error instead of empty history")
end)()

;(function()
  local fixture = dofile("tests/fixtures/retail-recycling-70448.lua")
  local savedSalvage = environment.C_TradeSkillUI.CraftSalvage
  local savedSchematic = environment.C_TradeSkillUI.GetRecipeSchematic
  environment.C_TradeSkillUI.CraftSalvage = function() end
  environment.C_TradeSkillUI.GetRecipeSchematic = function(recipeId)
    return { recipeID = recipeId, reagentSlotSchematics = {} }
  end
  local core = reload(nil)
  local function event(name, ...)
    core.adapter.frame.scripts.OnEvent(core.adapter.frame, name, ...)
  end
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 1, itemID = 243581, quantity = 1 })
  local historical = core.ledger.database.crafts[1]
  assert(historical.recipeId == nil and core.recorder == nil)
  for _, record in ipairs(fixture.events) do
    local arguments = record.arguments
    if record.name == "CALL_POST:C_TradeSkillUI.CraftSalvage" then
      -- Shorten only the batch count to exercise completion with the three real results.
      hooks.CraftSalvage(arguments[1], 3, arguments[3], arguments[4], arguments[5])
    else event(record.name, unpack(arguments, 1, arguments.n)) end
  end
  assert(#core.ledger.database.crafts == 4 and #core.ledger.database.requests == 0)
  assert(not core.ledger.pendingSalvage and not core.ledger.nonpersonalOperationOutstanding)
  assert(not core.ledger.operationOwnershipUncertain and not core.ledgerCaptureError and not core.craftCastGUID)
  for index = 2, 4 do
    local craft = core.ledger.database.crafts[index]
    assert(craft.recipeId == fixture.recipeId and craft.requestId == nil and craft.outcomeSource == "unverified")
    assert(environment.ArtisanLogbookAPI.GetCraft(craft.id).recipe.id == fixture.recipeId)
  end
  assert(historical.recipeId == nil and core.ledger.database.recipeOutputs[fixture.recipeId] == nil)
  hooks.CraftSalvage(1231127, 1, {}, {}, false)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 3854211863, itemID = 500, quantity = 1 })
  assert(#core.ledger.database.crafts == 4 and #core.ledger.database.crafts[2].outputs == 2)
  assert(core.ledger.pendingSalvage.remaining == 1)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 2, itemID = 501, quantity = 1 })
  assert(core.ledger.database.crafts[5].recipeId == 1231127 and not core.ledger.pendingSalvage)
  hooks.CraftSalvage(fixture.recipeId, 2, {}, {}, false)
  event("UNIT_SPELLCAST_START", "player", "Cast-Cancel", fixture.recipeId)
  event("UNIT_SPELLCAST_FAILED", "player", "Cast-Unrelated", fixture.recipeId)
  assert(core.ledger.pendingSalvage.remaining == 2)
  event("UNIT_SPELLCAST_INTERRUPTED", "player", "Cast-Cancel", fixture.recipeId)
  assert(not core.ledger.pendingSalvage and core.ledger.operationOwnershipUncertain)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 3, itemID = 243581, quantity = 1 })
  assert(core.ledger.database.crafts[6].recipeId == nil and not core.ledgerCaptureError)
  assert(core.ledger:CreateSession({}))
  hooks.CraftSalvage(nil, nil, {}, {}, false)
  assert(core.ledgerCaptureError and not core.ledger.pendingSalvage)
  -- Synthetic unexpected-result boundary after a completed batch.
  core = reload(nil)
  hooks.CraftSalvage(fixture.recipeId, 1, {}, {}, false)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 10, itemID = 243581, quantity = 1 })
  assert(not core.ledger.pendingSalvage and not core.ledger.nonpersonalOperationOutstanding)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 11, itemID = 243581, quantity = 1 })
  assert(core.ledger.database.crafts[2].recipeId == nil and core.ledger.operationOwnershipUncertain)
  assert(environment.ArtisanLogbookManagement.Status().authoritativeCaptureSuspended)
  hooks.CraftSalvage(1231127, 1, {}, {}, false)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 12, itemID = 243581, quantity = 1 })
  assert(core.ledger.database.crafts[3].recipeId == nil and core.ledger.pendingSalvage.remaining == 1)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 10, itemID = 500, quantity = 1 })
  assert(#core.ledger.database.crafts == 3 and #core.ledger.database.crafts[1].outputs == 2)
  assert(core.ledger.pendingSalvage.remaining == 1 and not core.ledgerCaptureError)
  core = reload(nil)
  hooks.CraftSalvage(fixture.recipeId, 2, {}, {}, false)
  event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = 10, itemID = 243581, quantity = 1 })
  event("TRADE_SKILL_CLOSE")
  hooks.CraftSalvage(1231127, 2, {}, {}, false)
  assert(core.ledger.operationOwnershipUncertain)
  -- Neither the unseen old operation nor the actual new operation can claim ownership.
  for _, operationId in ipairs({ 11, 12 }) do
    event("TRADE_SKILL_ITEM_CRAFTED_RESULT", { operationID = operationId, itemID = 243581, quantity = 1 })
    local crafts = core.ledger.database.crafts
    assert(crafts[#crafts].recipeId == nil and core.ledger.pendingSalvage.remaining == 2)
  end
  assert(not core.ledgerCaptureError)
  environment.C_TradeSkillUI.CraftSalvage = savedSalvage
  environment.C_TradeSkillUI.GetRecipeSchematic = savedSchematic
  print("PASS Recycling build-70448 production replay, batch boundaries, delayed outputs and matched interruption")
end)()

;(function()
  local saved = { item = environment.C_Item, location = environment.ItemLocation, enum = environment.Enum,
    aura = environment.C_UnitAuras, info = environment.C_TradeSkillUI.GetCraftingOperationInfo,
    schematic = environment.C_TradeSkillUI.GetRecipeSchematic,
    profession = environment.C_TradeSkillUI.GetProfessionInfoByRecipeID,
    slots = environment.C_TradeSkillUI.GetProfessionSlots, salvage = environment.C_TradeSkillUI.CraftSalvage }
  local target = { bagID = 5, slotIndex = 3 }
  environment.Enum = { TradeskillRecipeType = { Salvage = 3 } }
  environment.ItemLocation = { CreateFromEquipmentSlot = function(_, slot) return slot end }
  environment.C_Item = {
    GetItemID = function(location) return location == target and 245807 or 800 end,
    GetItemGUID = function(location) return location == target and "Item-Target" or "Item-Tool" end,
    GetItemLink = function() return "|Hitem:800:0:0|h[Tool]|h" end,
    DoesItemExist = function() return true end,
  }
  environment.C_UnitAuras = { GetPlayerAuraBySpellID = function(id)
    if id == 432306 then return { spellId = id, applications = 1 } end
  end }
  environment.C_TradeSkillUI.CraftSalvage = function() end
  environment.C_TradeSkillUI.GetProfessionInfoByRecipeID = function()
    return { profession = 4, professionID = 202 }
  end
  environment.C_TradeSkillUI.GetProfessionSlots = function() return { 20 } end
  environment.C_TradeSkillUI.GetRecipeSchematic = function(id)
    return { recipeID = id, recipeType = 3, quantityMax = 5, reagentSlotSchematics = {} }
  end
  environment.C_TradeSkillUI.GetCraftingOperationInfo = function(id, _, guid)
    assert(guid == "Item-Target")
    return { recipeID = id, baseSkill = 100, bonusSkill = 25, baseDifficulty = 200, bonusDifficulty = 0,
      bonusStats = {} }
  end
  local core = reload(nil)
  local fixture = dofile("tests/fixtures/retail-recycling-70448.lua")
  -- Real result payloads; target APIs and equipment/quote data are synthetic.
  for _, event in ipairs(fixture.events) do
    if event.name == "CALL_POST:C_TradeSkillUI.CraftSalvage" then
      hooks.CraftSalvage(fixture.recipeId, 3, target, {}, false)
    elseif event.name == "TRADE_SKILL_CRAFT_BEGIN" or event.name == "TRADE_SKILL_ITEM_CRAFTED_RESULT" then
      core.HandleRetailEvent(event.name, unpack(event.arguments, 1, event.arguments.n))
    end
  end
  local api = environment.ArtisanLogbookAPI
  local UI = loadUI().UI
  for id = 1, 3 do
    local craft = api.GetCraft(id)
    assert(craft.recipe.id == fixture.recipeId and craft.outputItem.id == 243581)
    assert(craft.outputQuantity == (id == 1 and 4 or 3))
    assert(craft.configurationObservation.scope == "request" and craft.configuration.stats.baseSkill == 100)
    assert(craft.configuration.equipment[1].itemID == 800 and craft.configuration.buffs[1].spellID == 432306)
    assert(craft.inputComplete == nil and craft.grossRequirementsComplete == nil and craft.request == nil)
    assert(craft.outcomeSource == "unverified" and craft.resourcefulnessComplete == nil)
    local ingredients = UI.CraftIngredients(craft)
    local input
    for _, row in ipairs(ingredients) do if row.item.id == 245807 then input = row end end
    assert(input and input.required == 5)
    local configuration = UI.ConfigurationRows(craft)
    assert(configuration.scope == "request" and #configuration.equipment == 1 and #configuration.buffs == 1)
  end
  local total = 0
  for _, row in ipairs(core.ledger.database.reagentSeries) do
    if row.itemId == 245807 then total = total + (row.allocatedQuantity or 0) end
  end
  assert(total == 15 and not core.ledgerCaptureError)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
    operationID = 3854211863, itemID = 900002, quantity = 2, craftingQuality = 2 })
  local multi = api.GetCraft(1)
  assert(#core.ledger.database.crafts == 3 and #multi.outputs == 2 and multi.outputQuantity == 6)
  assert(#multi.reagents == 1 and UI.CraftIngredients(multi)[1].required == 5)
  assert(UI.CraftOutput(multi):find("2", 1, true))
  local detail = UI.CraftDetail(environment.UIParent, 600, 500, function() end)
  detail:ShowCraft(1)
  assert(detail.observedOutputs:GetText():find("\n", 1, true))
  assert(detail.producedValue:GetText():find("6", 1, true))
  UI.CraftTooltip(detail, multi)
  core.HandleRetailEvent("TRADE_SKILL_ITEM_CRAFTED_RESULT", {
    operationID = 3854211863, itemID = 900002, quantity = 2, craftingQuality = 2 })
  multi = api.GetCraft(1)
  assert(multi.outputAmbiguous and multi.outputQuantity == nil and #multi.outputs == 3)
  assert(multi.outputs[2].quantityAmbiguous and multi.outputs[3].quantityAmbiguous)
  detail:ShowCraft(1)
  assert(detail.observedOutputs:GetText():find("quantity uncertain", 1, true))
  assert(core.ledger.database.craftSeries[1].craftCount == 3)
  local data = core.ledger.database
  local loaded = reload(data)
  assert(loaded.ledger and environment.ArtisanLogbookAPI.GetCraft(1).configuration.stats.baseSkill == 100)
  environment.C_Item, environment.ItemLocation, environment.Enum, environment.C_UnitAuras =
    saved.item, saved.location, saved.enum, saved.aura
  environment.C_TradeSkillUI.GetCraftingOperationInfo, environment.C_TradeSkillUI.GetRecipeSchematic =
    saved.info, saved.schematic
  environment.C_TradeSkillUI.GetProfessionInfoByRecipeID, environment.C_TradeSkillUI.GetProfessionSlots,
    environment.C_TradeSkillUI.CraftSalvage = saved.profession, saved.slots, saved.salvage
  print("PASS salvage target inputs, request configuration, output, API/UI projection and reload")
end)()

;(function()
  environment.ArtisanLogbookTraceDB = nil
  local core = reload(nil)
  local frameStart = #frames
  local capture = load(arg[3] or "src/ArtisanLogbook_Tracer", "ArtisanLogbook_Tracer")
  local lifecycle = frames[frameStart + 1]
  lifecycle.scripts.OnEvent(lifecycle, "ADDON_LOADED", "ArtisanLogbook_Tracer")
  lifecycle.scripts.OnEvent(lifecycle, "PLAYER_LOGIN")
  local observer, records = core.diagnosticObserver, #capture.recorder.database.records
  local database, pending = core.ledger.database, core.ledger.pendingRecipeId
  environment.SlashCmdList.ARTISANLOGBOOKDEBUG()
  assert(core.debugWindow:IsShown() and capture.window)
  for _, section in ipairs({ "Capabilities", "Diagnostics", "Crafts", "Sessions" }) do
    core.debugWindow:Section(section)
  end
  environment.SlashCmdList.ARTISANLOGBOOKTRACE("")
  assert(capture.window:IsShown() and core.debugWindow:IsShown())
  assert(core.diagnosticObserver == observer and core.ledger.database == database)
  assert(core.ledger.pendingRecipeId == pending and #capture.recorder.database.records == records)
  core.debugWindow:Hide()
  assert(capture.window:IsShown())
  print("PASS Core inspector coexists with actual Tracer without replacing observers or affecting capture")
end)()

;(function()
  local originalCreateFrame = environment.CreateFrame
  environment.CreateFrame = function(kind, name, parent, template)
    if template then error("Unavailable template: " .. template) end
    return originalCreateFrame(kind, name, parent)
  end
  environment.ArtisanLogbookAPI = nil
  environment.ArtisanLogbookTraceDB = nil
  environment.StaticPopupDialogs, environment.StaticPopup_Show = nil, nil
  environment.WOW_PROJECT_CAMELOT, environment.WOW_PROJECT_ID = 18, 18
  environment.GetBuildInfo = function() return "1.60.1", "70862", "mock", 16001 end
  local frameStart = #frames
  local standalone = load(arg[3] or "src/ArtisanLogbook_Tracer", "ArtisanLogbook_Tracer")
  local lifecycle = frames[frameStart + 1]
  lifecycle.scripts.OnEvent(lifecycle, "ADDON_LOADED", "ArtisanLogbook_Tracer")
  lifecycle.scripts.OnEvent(lifecycle, "PLAYER_LOGIN")
  assert(standalone.recorder and standalone.window and standalone.capabilities.window)
  assert(standalone.capabilities.flavor == "forever" and not standalone.capabilities.coreObserver)
  environment.SlashCmdList.ARTISANLOGBOOKTRACE("start")
  environment.SlashCmdList.ARTISANLOGBOOKTRACE("mark template-free")
  environment.SlashCmdList.ARTISANLOGBOOKTRACE("stop")
  environment.SlashCmdList.ARTISANLOGBOOKTRACE("export")
  assert(standalone.window:IsShown())
  local foundExport = false
  for index = frameStart + 1, #frames do
    local frame = frames[index]
    if frame.kind == "EditBox" and frame:GetText():match("^return {") then
      local exported = assert(loadstring(frame:GetText()))()
      assert(exported.traceExportVersion == 2 and #exported.records == 3)
      foundExport = true
    end
    assert(frame:GetText() ~= "Clear Trace")
  end
  assert(foundExport)
  print("PASS standalone Forever template-free recording/export and unavailable Clear confirmation")
end)()

;(function()
  local fixture = dofile("tests/fixtures/forever-ui-schema5.lua")
  local function copy(value)
    if type(value) ~= "table" then return value end
    local result = {}
    for key, child in pairs(value) do result[key] = copy(child) end
    return result
  end

  environment.CreateFrame = environment.testCreateFrame
  environment.WOW_PROJECT_CAMELOT, environment.WOW_PROJECT_ID, environment.WOW_PROJECT_MAINLINE = 18, 18, 1
  environment.GetBuildInfo = function() return "1.60.1", "70862", "mock", 16001 end
  environment.SlashCmdList = {}
  environment.UISpecialFrames = {}
  environment.StaticPopupDialogs = {}
  environment.StaticPopup_Show = function(name) environment.popup = name end
  environment.ArtisanLogbookTraceDB = nil
  environment.ArtisanLogbookUISettings = {}
  environment.rejectTemplates = nil
  environment.forceScrollFrameFallback = nil
  environment.C_TradeSkillUI = {
    CraftRecipe = function() end, CraftEnchant = function() end, CraftSalvage = function() end,
    RecraftRecipe = function() end, RecraftRecipeForOrder = function() end,
    GetAllRecipeIDs = function() return {} end,
    GetRecipeInfo = function() end, GetRecipeSchematic = function() end,
    GetProfessionInfoByRecipeID = function() end,
  }

  local core = reload(nil)
  local api = assert(environment.ArtisanLogbookAPI)
  assert(api.GetVersion() == 1)
  fixture.Populate(core.ledger)
  assert(core.ledger and not core.productionWindow and not core.recorder)
  local database = copy(core.ledger.database)
  assert(database.schemaVersion == 5 and database.schemaIdentity == "ArtisanLogbookLedger")
  assert(#database.crafts == 4)
  local capabilities = api.GetCapabilities()
  assert(capabilities.flavor == "forever" and capabilities.captureReady and
    capabilities.operationInfo == false and capabilities.fixedReagents and
    capabilities.personalRequests and capabilities.reagentAllocations)
  assert(capabilities.craftingStats == false and capabilities.qualities == false and
    capabilities.orders == false and capabilities.salvage == false and capabilities.recrafts == false)

  local all = assert(api.GetCrafts({}, { limit = 10, direction = "asc" }))
  assert(#all.crafts == 4 and not all.nextCursor)
  local expected = { { 2331, 2455 }, { 7183, 5997 }, { 7183, 5997 }, { 2329, 2454 } }
  for index, pair in ipairs(expected) do
    local craft = assert(api.GetCraft(all.crafts[index].id))
    assert(craft.recipe.id == pair[1] and craft.outputItem.id == pair[2])
    assert(craft.outputQuantity == 1 and craft.request and craft.request.materialsSavingsEligible == false)
    assert(craft.grossRequirementsComplete and #craft.reagents == 3)
    assert(craft.outputQuality == nil and craft.concentrationSpent == nil and craft.multicraftBonus == nil and
      craft.hasResourcefulnessProc == nil and craft.resourcefulnessComplete == nil)
    for _, reagent in ipairs(craft.reagents) do
      assert(reagent.fixed and reagent.allocatedQuantity == 1 and reagent.returnedQuantity == nil)
    end
  end
  local detached = assert(api.GetCraft(all.crafts[1].id))
  detached.recipe.id, detached.outputItem.id = 999998, 999999
  detached.reagents[1].item.id, detached.request.fixedReagents[1].item.id = 999996, 999997
  local unchanged = assert(api.GetCraft(all.crafts[1].id))
  assert(unchanged.recipe.id == 2331 and unchanged.outputItem.id == 2455 and
    unchanged.reagents[1].item.id == 785 and unchanged.request.fixedReagents[1].item.id == 785)
  local defense = assert(api.GetCraft(all.crafts[2].id))
  assert(defense.request.requestedCount == 2)
  assert(all.crafts[2].id ~= all.crafts[3].id)
  local filtered = assert(api.GetCrafts({ recipes = { 7183 } }, { limit = 1, direction = "asc" }))
  assert(#filtered.crafts == 1 and filtered.crafts[1].recipe.id == 7183 and filtered.nextCursor)
  local nextPage = assert(api.GetCrafts({ recipes = { 7183 } }, {
    limit = 1, direction = "asc", cursor = filtered.nextCursor }))
  assert(#nextPage.crafts == 1 and nextPage.crafts[1].recipe.id == 7183 and
    nextPage.crafts[1].id ~= filtered.crafts[1].id and not nextPage.nextCursor)
  local emptyPage = assert(api.GetCrafts({ recipes = { 999999 } }, { limit = 10 }))
  assert(#emptyPage.crafts == 0 and not emptyPage.nextCursor)
  local defenseTotals = assert(api.GetRecipeOutcomes(7183)).totals
  assert(defenseTotals.craftCount == 2 and defenseTotals.outputQuantity == 2)
  assert(defenseTotals.concentrationSpent == nil and defenseTotals.multicraftBonus == nil and
    defenseTotals.resourcefulnessProcCount == nil)
  local reagentTotals = assert(api.GetReagentSummaries({ items = { 765 } }))
  assert(#reagentTotals.reagents == 1 and reagentTotals.reagents[1].allocatedQuantity == 2)
  local vialTotals = assert(api.GetReagentSummaries({ items = { 3371 } }))
  assert(#vialTotals.reagents == 1 and vialTotals.reagents[1].allocatedQuantity == 4)
  local missingMetadata = assert(api.GetCraft(all.crafts[4].id))
  assert(missingMetadata.recipe.id == 2329 and missingMetadata.recipe.name == nil)

  local savedItemAPI, savedItemInfo = environment.C_Item, environment.GetItemInfo
  local resolvedNames, itemRequests = {}, {}
  environment.C_Item = {
    GetItemInfo = function(id) return resolvedNames[id] end,
    GetItemNameByID = function(id) return resolvedNames[id] end,
    RequestLoadItemDataByID = function(id) itemRequests[id] = (itemRequests[id] or 0) + 1 end,
  }
  environment.GetItemInfo = function(id) return resolvedNames[id] end
  database.dimensions.items[2454].name, database.dimensions.items[2452].name = nil, nil
  core = reload(database)
  assert(itemRequests[2454] == 1 and itemRequests[2452] == 1, "Core requests unnamed item data at startup")
  for id in pairs(itemRequests) do itemRequests[id] = nil end
  api = assert(environment.ArtisanLogbookAPI)
  environment.LoadTestLoader({})
  local metadataFrameStart = #frames
  local loadedUI = loadUI()
  local window = assert(loadedUI.productionWindow)
  assert(environment.ArtisanLogbookTraceDB == nil)
  local UI = loadedUI.UI
  assert(UI.Supports("quality") == false and UI.Supports("multicraft") == false and
    UI.Supports("resourcefulness") == false and UI.Supports("concentrationSpent") == false and
    UI.Supports("ingenuityRefund") == false and UI.Supports("operationInfo") == false)
  assert(UI.Supports("fixedReagents") and UI.FixedInputs())
  assert(UI.InputLabel() == "Expected requirements")
  assert(UI.InputExplanation():find("not measured inventory changes", 1, true) and #UI.InputExplanation() < 120)
  assert(UI.InputHelp():find("schematics", 1, true) and
    UI.InputHelp():find("Not independently measured bag consumption", 1, true))
  assert(UI.Name(missingMetadata.recipe) == "#2329")
  assert(UI.MeasurementState("resourcefulness", 1, 1, 1, true) == "unsupported")
  do
    local getCharacters, getProfessions, getSeries = api.GetCharacters, api.GetProfessions, api.GetCraftSeries
    local count, queriedScopes = 0, {}
    local characterEntries = { { key = "A", name = "A" }, { key = "B", name = "B" } }
    local professionEntries = { { skillLineId = 171, name = "Alchemy" }, { skillLineId = 333, name = "Enchanting" } }
    api.GetCharacters = function() return count == 0 and {} or
      count == 1 and { characterEntries[1] } or characterEntries end
    api.GetProfessions = function(character)
      assert(character == nil, "Contextual choices were narrowed by another active selector")
      return count == 0 and {} or count == 1 and { professionEntries[1] } or professionEntries
    end
    api.GetCraftSeries = function(scope)
      queriedScopes[#queriedScopes + 1] = scope
      local series = {}
      for index = 1, count do
        local kind = index == 1 and "personal" or "patron"
        if not scope.craftType or scope.craftType == kind or scope.craftType == "orders" and kind == "patron" then
          series[#series + 1] = { character = characterEntries[index], profession = professionEntries[index],
            craftCount = 1, context = { kind = kind } }
        end
      end
      return { series = series }
    end
    local bar = UI.FilterBar(environment.CreateFrame("Frame", nil, window), 350)
    local period = bar:Period({ days = false }, function() end, true)
    local craftType = bar:CraftType({ craftType = false }, function() end)
    local character = bar:Select("Character", UI.Choices("characters"), function() end)
    local profession = bar:Select("Profession", UI.Choices("professions"), function() end)
    local search = bar:Search(function() end)
    for _, total in ipairs({ 0, 1, 2, 1, 0, 2 }) do
      count = total
      UI.InvalidateFilterContexts()
      bar:Scope({})
      character:Update(UI.Choices("characters"), false)
      profession:Update(UI.Choices("professions"), false)
      bar:Reflow()
      assert(character:IsShown() == (total > 1) and profession:IsShown() == (total > 1) and
        craftType:IsShown() == (total > 1), "Contextual zero/one/multiple visibility mismatch")
      assert(bar:GetHeight() == (total > 1 and 138 or 92), "Contextual reflow did not restore dimensions")
      assert(search:GetText() == "" and period.state.days == false)
    end
    count = 1
    UI.InvalidateFilterContexts()
    bar:Scope({})
    character:Update(UI.Choices("characters"), "A")
    profession:Update(UI.Choices("professions"), 171)
    craftType:UpdateState({ craftType = "personal" })
    bar:Reflow()
    assert(character:IsShown() and profession:IsShown() and craftType:IsShown(),
      "Active contextual filter became impossible to clear")
    character:Choose(false); profession:Choose(false); craftType:Choose(false); bar:Reflow()
    assert(not character:IsShown() and not profession:IsShown() and not craftType:IsShown())
    count = 2
    bar:Scope({ recipes = { 7183 } })
    assert(character:IsShown() and profession:IsShown() and craftType:IsShown())
    for _, scope in ipairs(queriedScopes) do
      assert(scope.time == nil and scope.character == nil and scope.profession == nil,
        "Active period or dimension selection trapped another contextual selector")
    end
    api.GetCharacters, api.GetProfessions, api.GetCraftSeries = getCharacters, getProfessions, getSeries
    UI.InvalidateFilterContexts()
    print("PASS contextual zero/one/multiple filters, reversible selections and reflow")
  end
  do
    local getSeries = api.GetCraftSeries
    local history, calls, projections = {}, 0, 0
    for day = 1, 25000 do
      history[day] = { bucketStart = day * 86400, craftCount = 1,
        character = { key = "Large-history crafter", name = "Crafter" },
        profession = { skillLineId = 171, name = "Alchemy" } }
    end
    api.GetCraftSeries = function(scope)
      calls = calls + 1
      local rows = (not scope.craftType or scope.craftType == "personal") and history or {}
      projections = projections + #rows
      return { series = rows }
    end
    UI.InvalidateFilterContexts()
    local bar = UI.FilterBar(environment.CreateFrame("Frame", nil, window), 350)
    bar:Scope({ recipes = { 7183 } })
    assert(calls == 5, "Expected one cold scoped context query batch")
    local coldCalls, coldProjections = calls, projections
    for _ = 1, 20 do
      local other = UI.FilterBar(environment.CreateFrame("Frame", nil, window), 350)
      for _ = 1, 20 do
        other:Scope({ recipes = { 7183 } })
        other:Reflow()
        UI.Choices("characters", nil, { recipes = { 7183 } })
        UI.Choices("professions", nil, { recipes = { 7183 } })
      end
    end
    assert(calls == coldCalls and projections == coldProjections,
      "25,000-day history was reprojected while revisiting scopes or changing filters")
    UI.InvalidateFilterContexts()
    bar:Scope({ recipes = { 7183 } })
    assert(calls == coldCalls + 5, "New facts did not invalidate the context cache exactly once")
    assert(bar:Context().craftTypes == 1)
    api.GetCraftSeries = getSeries
    UI.InvalidateFilterContexts()
    print("PASS 25,000-day context cache: 400 revisits add zero historical projections")
  end
  do
    local savedClock, savedAPI, savedInfo = environment.GetTime, environment.C_Item, environment.GetItemInfo
    local now, attempts, names, requests = 0, {}, {}, {}
    environment.GetTime = function() return now end
    environment.C_Item = {
      GetItemInfo = function(id) return names[id] end,
      RequestLoadItemDataByID = function(id)
        attempts[id] = (attempts[id] or 0) + 1
        requests[#requests + 1] = id
        if id == 90001 and attempts[id] == 1 then error("Transient request failure") end
      end,
    }
    environment.GetItemInfo = function(id) return names[id] end
    local probeAddon = { Notify = loadedUI.Notify }
    local probeChunk = assert(loadfile(uiRoot .. "/UI/Components.lua"))
    setfenv(probeChunk, environment)
    probeChunk("ArtisanLogbook", probeAddon)
    local resolver = probeAddon.UI
    local start = #frames
    local owner, updates = environment.CreateFrame("Frame", nil, window), 0
    resolver.RegisterItemCallback(owner, function() updates = updates + 1 end)
    assert(resolver.ItemName(90001) == "#90001" and attempts[90001] == 1)
    local loader
    for index = start + 1, #frames do
      if frames[index].events.GET_ITEM_INFO_RECEIVED then loader = frames[index] end
    end
    assert(loader and not loader.scripts.OnUpdate, "Resolver added a polling loop")
    for _ = 1, 100 do resolver.ItemName(90001) end
    assert(attempts[90001] == 1)
    now = 5; resolver.ItemName(90001)
    assert(attempts[90001] == 2, "Thrown request could not recover after cooldown")
    names[90001] = "Recovered item"
    loader.scripts.OnEvent(loader, "GET_ITEM_INFO_RECEIVED", 90001, true)
    assert(resolver.ItemName(90001) == "Recovered item" and updates == 1)
    resolver.ItemName(90002)
    loader.scripts.OnEvent(loader, "ITEM_DATA_LOAD_RESULT", 90002, false)
    resolver.ItemName(90002); assert(attempts[90002] == 1)
    now = 10; resolver.ItemName(90002); assert(attempts[90002] == 2)
    resolver.ItemName(90003)
    for _ = 1, 100 do resolver.ItemName(90003) end
    assert(attempts[90003] == 1)
    now = 40; resolver.ItemName(90003); assert(attempts[90003] == 2)
    now = 70; resolver.ItemName(90003); assert(attempts[90003] == 3)
    now = 1000
    for _ = 1, 100 do resolver.ItemName(90003) end
    assert(attempts[90003] == 3, "Never-completing item requests were not bounded")
    names[90003] = "Late success after exhausted requests"
    loader.scripts.OnEvent(loader, "GET_ITEM_INFO_RECEIVED", 90003, true)
    assert(resolver.ItemName(90003) == names[90003])
    loader.scripts.OnEvent(loader, "ITEM_DATA_LOAD_RESULT", 90003, true)
    assert(updates == 2, "Duplicate success events were not coalesced")
    environment.GetTime, environment.C_Item, environment.GetItemInfo = savedClock, savedAPI, savedInfo
    print("PASS recoverable exception/failure/timeout item states, bounded requests and late success")
  end

  window:Hide()
  assert(not window:IsShown())
  environment.SlashCmdList.ARTISANLOGBOOK()
  assert(window:IsShown())
  window:Hide()
  assert(not window:IsShown())
  window:Show()
  local runtimeStatus, statusReason = environment.ArtisanLogbookManagement.Status()
  assert(runtimeStatus, statusReason)
  for _, pageName in ipairs({ "Overview", "Logbook", "Recipes", "Reagents", "Settings" }) do
    window:Activate(pageName)
    assert(window.activeTab == pageName, "active page did not change: " .. pageName)
    assert(window.pages[pageName]:IsShown(), "page did not show: " .. pageName)
  end
  local characters = assert(api.GetCharacters())
  local professions = assert(api.GetProfessions())
  window:Activate("Character", characters[1])
  assert(window.activeTab == "Character" and window.pages.Character:IsShown())
  window:Activate("Profession", professions[1])
  assert(window.activeTab == "Profession" and window.pages.Profession:IsShown())
  window:OpenRecipe(assert(api.GetCraft(1)).recipe)
  assert(window.activeTab == "Recipe" and window.pages.Recipe:IsShown())
  window:Activate("Reagent", assert(api.GetCraft(1)).reagents[1].item)
  assert(window.activeTab == "Reagent" and window.pages.Reagent:IsShown())
  window:OpenCraft(1)
  assert(window.openCraftId == 1 and window.craftDetailWindow:IsShown())
  window.craftDetailWindow:Hide()
  assert(window.openCraftId == nil and not window.craftDetailWindow:IsShown())

  do
    local before = tracer.Trace.Serialize(core.ledger.database)
    local probe = environment.CreateFrame("Frame", nil, window)
    local output, reagent = UI.ItemCell(probe, 0, 300), UI.ItemCell(probe, 310, 300)
    output:Update({ id = 2454 }); reagent:Update({ id = 2452 })
    assert(output.label:GetText() == "#2454" and reagent.label:GetText() == "#2452")
    assert(UI.ItemName(2454, "Core-first name") == "Core-first name")
    assert(UI.ItemName(2454) == "#2454" and itemRequests[2454] == 1 and itemRequests[2452] == 1)
    for _, invalid in ipairs({ 0, -1, .5, math.huge, 0 / 0, "2454" }) do UI.ItemName(invalid) end
    for id in pairs(itemRequests) do assert(type(id) == "number" and id > 0 and id % 1 == 0) end
    window:Activate("Logbook")
    window:OpenCraft(4)
    window.craftDetailPage.tabs:Select("Ingredients")
    window.craftDetailPage.returnedReagents.scroll:SetVerticalScroll(25)
    local function descendant(frame, owner)
      while frame do if frame == owner then return true end; frame = frame.parent end
      return false
    end
    local function hasText(owner, text)
      for _, frame in ipairs(frames) do
        if descendant(frame, owner) and frame:GetText() == text then return true end
      end
      return false
    end
    local function deliver(event, id, success)
      local count = #frames
      for index = metadataFrameStart + 1, count do
        local frame = frames[index]
        if frame.events[event] and frame.scripts.OnEvent then frame.scripts.OnEvent(frame, event, id, success) end
      end
    end
    deliver("GET_ITEM_INFO_RECEIVED", 2454, false)
    assert(output.label:GetText() == "#2454" and itemRequests[2454] == 1)
    resolvedNames[2454], resolvedNames[2452] = "Late potion", "Late herb"
    deliver("GET_ITEM_INFO_RECEIVED", 2454, true)
    deliver("ITEM_DATA_LOAD_RESULT", 2452, true)
    assert(output.label:GetText() == "Late potion" and reagent.label:GetText() == "Late herb",
      "Resolved cells: " .. output.label:GetText() .. " / " .. reagent.label:GetText() ..
        " (cache " .. UI.ItemName(2452) .. ", item.name " .. tostring(reagent.item.name) .. ")")
    assert(hasText(window.pages.Logbook.history, "Late potion"), "Visible output table did not resolve item metadata")
    assert(hasText(window.craftDetailWindow, "Late potion"), "Visible craft heading did not resolve item metadata")
    assert(hasText(window.craftDetailWindow, "Late herb"), "Visible detail reagent did not resolve item metadata")
    deliver("GET_ITEM_INFO_RECEIVED", 2454, true)
    deliver("ITEM_DATA_LOAD_RESULT", 2452, true)
    assert(itemRequests[2454] == 1 and itemRequests[2452] == 1)
    assert(window.craftDetailPage.tabs.activeView == "Ingredients" and
      window.craftDetailPage.returnedReagents.scroll:GetVerticalScroll() == 25,
      "Metadata refresh reset craft inspection state")
    assert(tracer.Trace.Serialize(core.ledger.database) == before, "Item metadata refresh mutated Core facts")
    window.craftDetailWindow:Hide()
    window:Activate("Reagents")
    local catalogue = window.pages.Reagents.catalogue
    catalogue:SetSelection(3371)
    catalogue.scroll:SetVerticalScroll(42)
    local refresh, invalidate = window.Refresh, window.Invalidate
    local getSeries, getReagents = api.GetCraftSeries, api.GetReagentSummaries
    local refreshes, invalidations, queries = 0, 0, 0
    window.Refresh = function(self) refreshes = refreshes + 1; return refresh(self) end
    window.Invalidate = function(self) invalidations = invalidations + 1; return invalidate(self) end
    api.GetCraftSeries = function(...) queries = queries + 1; return getSeries(...) end
    api.GetReagentSummaries = function(...) queries = queries + 1; return getReagents(...) end
    for _, id in ipairs({ 900101, 900102, 900103 }) do
      UI.ItemName(id)
      resolvedNames[id] = "Separate-frame metadata " .. id
      deliver("GET_ITEM_INFO_RECEIVED", id, true)
      if window.scripts.OnUpdate then window.scripts.OnUpdate(window, .3) end
    end
    assert(refreshes == 0 and invalidations == 0 and queries == 0,
      "Unrelated cross-frame item enrichment restarted production-window queries")
    assert(catalogue.selectedItemId == 3371 and catalogue.scroll:GetVerticalScroll() == 42,
      "Targeted metadata repaint lost catalogue selection or scroll")
    window.Refresh, window.Invalidate = refresh, invalidate
    api.GetCraftSeries, api.GetReagentSummaries = getSeries, getReagents
    print("PASS cross-frame metadata updates: zero whole-window refreshes and preserved selection/scroll")
    environment.C_Item, environment.GetItemInfo = savedItemAPI, savedItemInfo
  end

  local overviewSummary = window.pages.Overview.summary
  assert(overviewSummary.tiles[1]:IsShown() and overviewSummary.tiles[2]:IsShown() and
    not overviewSummary.tiles[3]:IsShown() and not overviewSummary.tiles[4]:IsShown() and
    not overviewSummary.tiles[5]:IsShown() and overviewSummary.tiles[6]:IsShown())
  assert(overviewSummary.tiles[6].title:GetText() == "Recipes crafted")
  assert(overviewSummary.tiles[1].value:GetText() == "4" and
    overviewSummary.tiles[2].value:GetText() == "4" and overviewSummary.tiles[6].value:GetText() == "3")
  local outcomes = window.recipeOutcomes
  assert(outcomes and outcomes.views.Statistics == nil)
  window:OpenRecipe(assert(api.GetCraft(2)).recipe)
  assert(outcomes.tiles[1].value:GetText() == "2" and outcomes.tiles[2].value:GetText() == "2")
  local recipeHeadings = 0
  for _, frame in ipairs(frames) do
    if (frame.parent == window.pages.Recipe or frame.parent == outcomes) and
        frame:GetText() == "Minor Defense Potion" then
      recipeHeadings = recipeHeadings + 1
    end
  end
  assert(recipeHeadings == 1, "Recipe header is absent or repeated inside outcome content")
  outcomes:SelectView("Statistics")
  assert(outcomes.activeView == "Overview" and outcomes.tiles[3] == nil and outcomes.tiles[4] == nil and
    outcomes.tiles[5] == nil and outcomes.tiles[6] == nil)
  local honestExplanation = false
  for _, frame in ipairs(frames) do
    local text = frame:GetText()
    if type(text) == "string" and text == UI.InputExplanation() then
      assert(frame.parent ~= outcomes.views.Overview, "Reagent provenance duplicated in recipe overview")
      if frame.parent == outcomes.views.Reagents then
        assert(#text <= 240, "Recipe reagent provenance should be concise")
        honestExplanation = true
      end
    end
  end
  assert(honestExplanation)

  for _, metric in ipairs({ "resourcefulness", "multicraft", "concentrationSpent", "ingenuityRefund", "quality" }) do
    core.adapter.capabilities.measurements = {
      resourcefulness = false, multicraft = false, concentrationSpent = false,
      ingenuityRefund = false, quality = false,
    }
    core.adapter.capabilities.measurements[metric] = true
    local parent = environment.CreateFrame("Frame", nil, environment.UIParent)
    local pane = UI.RecipeOutcomes(parent, 840, function() end, 620)
    pane:Open(7183)
    local indices = { concentrationSpent = 3, multicraft = 4, resourcefulness = 5, ingenuityRefund = 6 }
    for name, index in pairs(indices) do
      assert((pane.tiles[index] ~= nil) == (name == metric), metric .. " outcome tile gating")
    end
    assert((pane.views.Statistics ~= nil) == (metric ~= "quality"))
    pane:SelectView("Statistics")
    assert(pane.activeView == (metric == "quality" and "Overview" or "Statistics"))
    local summary = UI.ProductionSummary(parent, 840, 0, function() end, true)
    for index = 3, 5 do
      local enabled = (metric == "concentrationSpent" and index == 3) or
        (metric == "multicraft" and index == 4) or (metric == "resourcefulness" and index == 5)
      assert(summary.tiles[index]:IsShown() == enabled, metric .. " production summary gating")
    end
  end
  core.adapter.capabilities.measurements = {
    resourcefulness = false, multicraft = false, concentrationSpent = false,
    ingenuityRefund = false, quality = false,
  }
  assert(UI.MeasurementState("resourcefulness", nil, 0, 2, true) == "unsupported")
  core.adapter.capabilities.measurements.resourcefulness = true
  assert(UI.MeasurementState("resourcefulness", nil, 0, 2, true) == "unobserved")
  assert(UI.MeasurementState("resourcefulness", 2, 1, 2, true) == "insufficient")
  assert(UI.MeasurementState("resourcefulness", 0, 2, 2, true) == "zero")
  assert(UI.MeasurementState("resourcefulness", 3, 2, 2, true) == "value")
  assert(UI.MeasurementState("resourcefulness", 0, 1, 2, false) == "zero")
  local partialStat = UI.Stat(environment.UIParent, "Known zero", "Test", 0, 0, 160)
  partialStat:SetNumber(0, false)
  assert(partialStat.value:GetText() == "0" and partialStat.note:GetText() == "Partial total")

  local reagentPage = window.pages.Reagent
  assert(reagentPage.tiles.returned == nil and reagentPage.tiles.rate == nil and
    reagentPage.classification:IsShown())
  local reagentsPage = window.pages.Reagents
  assert(#reagentsPage.summary == 1, "Forever must not aggregate unlike reagent units into a KPI")
  local fixedColumns = {}
  for _, column in ipairs(reagentsPage.catalogue.columns) do fixedColumns[#fixedColumns + 1] = column.title end
  assert(table.concat(fixedColumns, "|"):find("Expected requirements", 1, true) and
    not table.concat(fixedColumns, "|"):find("Returned", 1, true))
  do
    local before = tracer.Trace.Serialize(core.ledger.database)
    window:Activate("Reagents")
    local list = reagentsPage.catalogue
    assert(#list.items == 5)
    local queries, original = {}, api.GetReagentSummaries
    api.GetReagentSummaries = function(options)
      queries[#queries + 1] = options
      return original(options)
    end
    local ignore
    for _, row in ipairs(list.rows) do
      if row.item and row.item.item.id == 3371 then
        for _, entry in ipairs(row.widgets) do
          if type(entry.widget.SetItem) == "function" then ignore = entry.widget end
        end
      end
    end
    assert(ignore and ignore:GetWidth() <= 76 and ignore:GetHeight() <= 28)
    ignore.scripts.OnClick(ignore)
    assert(UI.IsTrivial(3371) and window.activeTab == "Reagents" and #list.items == 4)
    local excludedQuery
    for _, query in ipairs(queries) do
      if query.excludeItems and query.excludeItems[1] == 3371 then excludedQuery = true end
    end
    assert(excludedQuery,
      "Ignored reagents must be excluded by the real API, including aggregates")
    local included = assert(original({ excludeItems = { 3371 } }))
    assert(included.totalCount == #list.items)
    assert(reagentsPage.summary[1].value:GetText() == tostring(included.totalCount))
    for _, row in ipairs(list.items) do
      local full = assert(original({ items = { row.item.id } })).reagents[1]
      assert(row.allocatedQuantity == full.allocatedQuantity, "Ignoring changed another item's expected quantity")
    end
    dropdown(reagentsPage, "Show ignored"):Choose(true)
    assert(#list.items == 5)
    local vial
    for _, row in ipairs(list.rows) do
      if row.item and row.item.item.id == 3371 then
        vial = row.item
        for _, entry in ipairs(row.widgets) do
          if type(entry.widget.SetItem) == "function" then ignore = entry.widget end
        end
      end
    end
    assert(vial and vial.allocatedQuantity == 4 and ignore:GetText() == "Restore")
    ignore.scripts.OnClick(ignore)
    assert(not UI.IsTrivial(3371) and #list.items == 5)
    dropdown(reagentsPage, "Show ignored"):Choose(false)
    local function searchMetadata(text)
      reagentsPage.searchInput:SetText(text)
      reagentsPage.searchInput.scripts.OnTextChanged(reagentsPage.searchInput)
      reagentsPage.searchInput.scripts.OnUpdate(reagentsPage.searchInput, .3)
      local turns = 0
      while reagentsPage.searchWorker and reagentsPage.searchWorker.scripts.OnUpdate do
        turns = turns + 1
        assert(turns <= 30, "Metadata name search did not finish")
        reagentsPage.searchWorker.scripts.OnUpdate(reagentsPage.searchWorker)
      end
    end
    searchMetadata("Late herb")
    assert(#list.items == 1 and list.items[1].item.id == 2452 and list.items[1].allocatedQuantity == 1,
      "Resolved item name was not searchable without Core mutation")
    searchMetadata("Newly named"); assert(#list.items == 0)
    local savedAPI, savedInfo = environment.C_Item, environment.GetItemInfo
    environment.C_Item = { GetItemInfo = function(id) if id == 2452 then return "Newly named herb" end end }
    environment.GetItemInfo = environment.C_Item.GetItemInfo
    local queries = 0
    api.GetReagentSummaries = function(options) queries = queries + 1; return original(options) end
    for _, name in ipairs({ "GET_ITEM_INFO_RECEIVED", "ITEM_DATA_LOAD_RESULT" }) do
      for index = metadataFrameStart + 1, #frames do
        local frame = frames[index]
        if frame.events[name] and frame.scripts.OnEvent then frame.scripts.OnEvent(frame, name, 2452, true) end
      end
    end
    assert(queries == 0, "Metadata search rebuilt synchronously for each event")
    local worker = reagentsPage.metadataRefresh
    assert(worker.scripts.OnUpdate)
    worker.scripts.OnUpdate(worker, .1); assert(queries == 0)
    worker.scripts.OnUpdate(worker, .1)
    assert(not worker.scripts.OnUpdate, "Metadata debounce did not stop")
    local turns = 0
    while reagentsPage.searchWorker.scripts.OnUpdate do
      turns = turns + 1; assert(turns < 30)
      reagentsPage.searchWorker.scripts.OnUpdate(reagentsPage.searchWorker)
    end
    assert(#list.items == 1 and list.items[1].item.id == 2452 and queries > 0,
      "Targeted metadata refresh did not restore newly matching search results")
    environment.C_Item, environment.GetItemInfo = savedAPI, savedInfo
    searchMetadata("Late herb")
    assert(#list.items == 0, "Old display-name search remained stale after targeted refresh")
    searchMetadata("%"); assert(#list.items == 0)
    searchMetadata(".*"); assert(#list.items == 0, "Metadata name search interpreted a Lua pattern")
    searchMetadata("")
    assert(tracer.Trace.Serialize(core.ledger.database) == before, "Ignore/Restore mutated Forever facts")
    api.GetReagentSummaries = original
  end

  local missingDropdown = environment.UIDropDownMenu_AddButton
  environment.UIDropDownMenu_AddButton = nil
  local ready, reason = UI.CheckPrimitives()
  assert(not ready and reason:find("UIDropDownMenu_AddButton", 1, true))
  environment.UIDropDownMenu_AddButton = missingDropdown

  local fallbackParent = environment.CreateFrame("Frame", nil, environment.UIParent)
  environment.rejectTemplates = {
    BasicFrameTemplateWithInset = true,
    TabSystemButtonArtTemplate = true,
    UIPanelScrollFrameTemplate = true,
  }
  local fallbackWindow = UI.WindowFrame("FallbackWindow", environment.UIParent)
  assert(fallbackWindow.TitleText and fallbackWindow.CloseButton)
  local fallbackTab = UI.Tab(fallbackParent, "Fallback", 0, 0, 100, function() end)
  assert(fallbackTab.template == "UIPanelButtonTemplate")
  local fallbackScroll = UI.ScrollFrame(fallbackParent)
  assert(fallbackScroll.mouseWheelEnabled and fallbackScroll.scripts.OnMouseWheel)
  fallbackScroll.verticalScrollRange = 120
  fallbackScroll.scripts.OnMouseWheel(fallbackScroll, -1)
  assert(fallbackScroll:GetVerticalScroll() == 30)
  environment.rejectTemplates = nil
  environment.forceScrollFrameFallback = nil

  local emptyWindowAPI = api
  assert(core.ledger:ClearHistory())
  assert(#emptyWindowAPI.GetCrafts().crafts == 0)
  window:Activate("Logbook")
  assert(window.pages.Logbook.history.empty:IsShown() and
    window.pages.Logbook.history.empty:GetText() == "No crafts in this period")
  core = reload(database)
  api = assert(environment.ArtisanLogbookAPI)
  assert(#api.GetCrafts().crafts == 4 and api.GetCraft(3).recipe.id == 7183)
  environment.rejectEvents = { ITEM_DATA_LOAD_RESULT = true }
  local eventFrameStart, eventNoticeStart = #frames, #notices
  local reloadedUI = loadUI()
  assert(reloadedUI.productionWindow)
  reloadedUI.UI.ItemName(990001)
  local legacyLoader, warned
  for index = eventFrameStart + 1, #frames do
    local frame = frames[index]
    if frame.events.GET_ITEM_INFO_RECEIVED and not frame.events.ADDON_LOADED and
        not frame.events.TRADE_SKILL_LIST_UPDATE then legacyLoader = frame end
  end
  for index = eventNoticeStart + 1, #notices do
    if notices[index]:find("ITEM_DATA_LOAD_RESULT is unavailable", 1, true) then warned = true end
  end
  assert(legacyLoader and not legacyLoader.events.ITEM_DATA_LOAD_RESULT and warned)
  local oldItemInfo = environment.GetItemInfo
  environment.GetItemInfo = function(id) if id == 990001 then return "Legacy event item" end end
  legacyLoader.scripts.OnEvent(legacyLoader, "GET_ITEM_INFO_RECEIVED", 990001, true)
  assert(reloadedUI.UI.ItemName(990001) == "Legacy event item")
  environment.GetItemInfo, environment.rejectEvents = oldItemInfo, nil
  reloadedUI.productionWindow:Hide()
  environment.SlashCmdList.ARTISANLOGBOOK()
  reloadedUI.productionWindow:Activate("Logbook")
  assert(reloadedUI.productionWindow:IsShown())
  print("PASS Forever production UI with unsupported optional event and legacy name delivery")

  local originalDropdown = environment.UIDropDownMenu_AddButton
  environment.UIDropDownMenu_AddButton = nil
  local blocked = load(uiRoot, "ArtisanLogbook")
  local blockedLifecycle = frames[#frames]
  blockedLifecycle.scripts.OnEvent(blockedLifecycle, "ADDON_LOADED", "ArtisanLogbook")
  assert(not blocked.productionWindow and notices[#notices]:find("Missing Blizzard UI primitive", 1, true))
  environment.SlashCmdList.ARTISANLOGBOOK()
  assert(notices[#notices]:find("UIDropDownMenu_AddButton", 1, true))
  environment.UIDropDownMenu_AddButton = originalDropdown

  environment.rejectTemplates = {
    BasicFrameTemplateWithInset = true,
    TabSystemButtonArtTemplate = true,
    UIPanelScrollFrameTemplate = true,
  }
  local templateFallback = load(uiRoot, "ArtisanLogbook")
  local templateLifecycle = frames[#frames]
  templateLifecycle.scripts.OnEvent(templateLifecycle, "ADDON_LOADED", "ArtisanLogbook")
  assert(templateFallback.productionWindow)
  environment.rejectTemplates = nil
  environment.rejectTemplates = { UIPanelButtonTemplate = true }
  local blockedTemplate = load(uiRoot, "ArtisanLogbook")
  local failedTemplateLifecycle = frames[#frames]
  failedTemplateLifecycle.scripts.OnEvent(failedTemplateLifecycle, "ADDON_LOADED", "ArtisanLogbook")
  assert(not blockedTemplate.productionWindow and
    notices[#notices]:find("Production UI could not initialize", 1, true) and
    notices[#notices]:find("UIPanelButtonTemplate", 1, true))
  environment.rejectTemplates = nil
  assert(#api.GetCrafts().crafts == 4 and core.ledger.database.schemaVersion == 5)
  print("PASS Forever schema-5 projections, fixed-input production UI, honest metrics, pages and fallbacks")
end)()

;(function()
  -- Clients without the global GetItemInfo resolve names through C_Item; uncached names are requested.
  local savedGetItemInfo, savedItemApi = environment.GetItemInfo, environment.C_Item
  local requested = {}
  environment.GetItemInfo = nil
  environment.C_Item = {
    GetItemNameByID = function(id) if id == 212347 then return "Linen Bandage" end end,
    RequestLoadItemDataByID = function(id) requested[#requested + 1] = id end,
  }
  local named = reload(nil)
  named.ledger:AddDimension("item", 212347)
  named.ledger:AddDimension("item", 212348)
  assert(named.EnrichUnnamedItems() == 2)
  local items = named.ledger.database.dimensions.items
  assert(items[212347].name == "Linen Bandage")
  assert(items[212348].name == nil and #requested == 1 and requested[1] == 212348)
  assert(named.EnrichUnnamedItems() == 1 and #requested == 2)

  -- Reagent quality tiers are kept for allocated and never-allocated schematic candidates.
  local savedQuality = environment.C_TradeSkillUI.GetItemReagentQualityByItemInfo
  environment.C_TradeSkillUI.GetItemReagentQualityByItemInfo = function(id)
    if id == 236761 or id == 212347 then return 1 end
    if id == 236767 then return 2 end
  end
  named.ledger.database.reagentRequirementSeries[1] = {
    candidateKey = "236761,236767", characterDimensionId = 1, bucketStart = 0,
    recipeId = 1, requirementCraftCount = 1, requiredQuantity = 1,
  }
  named.EnrichUnnamedItems()
  assert(items[236761].reagentQuality == 1 and items[236767].reagentQuality == 2)
  assert(items[212347].reagentQuality == 1 and items[212347].name == "Linen Bandage")
  assert(items[212348].reagentQuality == nil)
  named.ledger.database.reagentRequirementSeries[1] = nil
  local reloaded = reload(named.ledger.database)
  assert(reloaded.ledger and reloaded.ledger.dimensionRows.item[236767].reagentQuality == 2,
    "A ledger with recorded reagent qualities reloads: " .. tostring(reloaded.ledgerError))
  environment.C_TradeSkillUI.GetItemReagentQualityByItemInfo = savedQuality
  environment.GetItemInfo, environment.C_Item = savedGetItemInfo, savedItemApi
end)()
print("PASS item names and reagent qualities enrich item rows, including unallocated candidates")
