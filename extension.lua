-- 全屏取色 & 输入法冲突修复 v1.1.0 (零网络本地文件桥接版)
-- 仅支持 Windows (依赖内置轻量 AsepriteHelper.exe)

local isWindows = (package.config:sub(1, 1) == "\\")

local pluginRef = nil
local pollTimer = nil
local startupTimer = nil
local panelDlg = nil

local bridgeDir = ""
local cmdsDir = ""
local evtsDir = ""
local evtFlagFile = ""
local aliveFile = ""

local cmdSeq = 0
local lastSpawnTime = 0
local lastIsTextTool = false
local lastToolCheckTick = 0
local recentColors = {}
local imeStatusText = "快捷键保护已启用（智能模式）"

local MODE_LABEL_SMART  = "智能模式（推荐：按 Shift 可打中文，回车/Esc恢复快捷键）"
local MODE_LABEL_STRICT = "严格防误触（画直线防 Shift 误切，按 Ctrl+Alt+Z 临时打中文）"

local function getPrefs()
  local prefs = pluginRef and pluginRef.preferences or {}
  if prefs.ime_enabled == nil then prefs.ime_enabled = true end
  -- Upgrade default to smart mode on v1.1 if not explicitly migrated
  if prefs.prefs_version ~= 2 then
    prefs.ime_mode = "smart"
    prefs.auto_enter_esc = true
    prefs.prefs_version = 2
  end
  if prefs.ime_mode ~= "strict" and prefs.ime_mode ~= "smart" then
    prefs.ime_mode = "smart"
  end
  if prefs.restore_on_leave == nil then prefs.restore_on_leave = true end
  if prefs.auto_enter_esc == nil then prefs.auto_enter_esc = true end
  if prefs.palette_also_fg == nil then prefs.palette_also_fg = true end
  return prefs
end

local function boolJson(v)
  return v and "true" or "false"
end

local function ensureBridgeDirs()
  if bridgeDir == "" then return end
  pcall(app.fs.makeAllDirectories, cmdsDir)
  pcall(app.fs.makeAllDirectories, evtsDir)
end

local function isHelperAlive()
  if aliveFile == "" then return false end
  local f = io.open(aliveFile, "r")
  if not f then return false end
  local content = f:read("*a")
  f:close()
  if not content then return false end
  local ts = tonumber(content:match("^(%d+)"))
  if not ts then return false end
  return math.abs(os.time() - ts) <= 4
end

local function ensureHelperRunning(force)
  if not isWindows or not pluginRef then return end
  ensureBridgeDirs()
  if not force and isHelperAlive() then return end

  local now = os.time()
  if not force and (now - lastSpawnTime) < 3 then
    return
  end
  lastSpawnTime = now

  local exePath = app.fs.joinPath(pluginRef.path, "AsepriteHelper.exe")
  local cmd = string.format('start "" "%s" --bridge-dir "%s"', exePath, bridgeDir)
  os.execute(cmd)
end

local function sendCommand(payload, autoStart)
  if not isWindows then
    app.alert("此扩展仅支持 Windows 系统。")
    return
  end
  ensureBridgeDirs()

  cmdSeq = cmdSeq + 1
  local fileName = string.format("c_%010d_%05d.json", os.time(), cmdSeq)
  local finalPath = app.fs.joinPath(cmdsDir, fileName)
  local tmpPath = finalPath .. ".tmp"

  local f = io.open(tmpPath, "w")
  if f then
    f:write(payload)
    f:close()
    os.rename(tmpPath, finalPath)
  end

  if autoStart ~= false then
    ensureHelperRunning(false)
  end
end

local function refreshPanelUI()
  if not panelDlg then return end
  pcall(function()
    local prefs = getPrefs()
    panelDlg:modify{ id = "status_lbl", text = imeStatusText }
    panelDlg:modify{ id = "ime_enabled", selected = prefs.ime_enabled }
    panelDlg:modify{
      id = "ime_mode",
      option = (prefs.ime_mode == "strict") and MODE_LABEL_STRICT or MODE_LABEL_SMART
    }
    panelDlg:modify{ id = "auto_enter_esc", selected = prefs.auto_enter_esc }
    panelDlg:modify{ id = "restore_on_leave", selected = prefs.restore_on_leave }
    panelDlg:modify{ id = "recent_shades", colors = recentColors }
  end)
end

local function pushImeConfig()
  local prefs = getPrefs()
  local payload = string.format(
    '{"cmd":"ime_config","enabled":%s,"mode":"%s","restore_on_leave":%s,"auto_enter_esc":%s}',
    boolJson(prefs.ime_enabled),
    prefs.ime_mode,
    boolJson(prefs.restore_on_leave),
    boolJson(prefs.auto_enter_esc)
  )
  sendCommand(payload, true)
end

local function isCurrentToolText()
  local ok, id = pcall(function()
    return app.activeTool and app.activeTool.id or ""
  end)
  return ok and id == "text"
end

local function pushToolState(force)
  local isText = isCurrentToolText()
  if force or isText ~= lastIsTextTool then
    lastIsTextTool = isText
    sendCommand(string.format('{"cmd":"tool_state","is_text":%s}', boolJson(isText)), false)
  end
end

local function addRecentColor(c)
  for i = #recentColors, 1, -1 do
    local rc = recentColors[i]
    if rc.red == c.red and rc.green == c.green and rc.blue == c.blue then
      table.remove(recentColors, i)
    end
  end
  table.insert(recentColors, 1, Color{ r = c.red, g = c.green, b = c.blue, a = 255 })
  while #recentColors > 10 do
    table.remove(recentColors)
  end
  refreshPanelUI()
end

local function addColorToActivePalette(c)
  local spr = app.sprite
  if not spr then return false end
  local pal = spr.palettes[1]
  if not pal then return false end

  for i = 0, #pal - 1 do
    local ec = pal:getColor(i)
    if ec.red == c.red and ec.green == c.green and ec.blue == c.blue then
      return true
    end
  end

  app.transaction("全屏取色加入调色板", function()
    local n = #pal
    pal:resize(n + 1)
    pal:setColor(n, Color{ r = c.red, g = c.green, b = c.blue, a = 255 })
  end)
  return true
end

local function parseSimpleJson(str)
  if type(json) == "table" and type(json.decode) == "function" then
    local ok, obj = pcall(json.decode, str)
    if ok and type(obj) == "table" then return obj end
  end
  local obj = {}
  for k, v in str:gmatch('"([^"]+)"%s*:%s*"([^"]*)"') do
    obj[k] = v
  end
  for k, v in str:gmatch('"([^"]+)"%s*:%s*(-?%d+)') do
    obj[k] = tonumber(v)
  end
  for k, v in str:gmatch('"([^"]+)"%s*:%s*(true|false)') do
    obj[k] = (v == "true")
  end
  return obj
end

local function handleHelperEvent(data)
  local msg = parseSimpleJson(data)
  if not msg or not msg.event then return end

  if msg.event == "ready" then
    pushImeConfig()
    pushToolState(true)

  elseif msg.event == "color" then
    local r = tonumber(msg.r) or 0
    local g = tonumber(msg.g) or 0
    local b = tonumber(msg.b) or 0
    local picked = Color{ r = r, g = g, b = b, a = 255 }
    local target = msg.target or "fg"

    if target == "bg" then
      app.bgColor = picked
    elseif target == "palette" then
      addColorToActivePalette(picked)
      if getPrefs().palette_also_fg then
        app.fgColor = picked
      end
    else
      app.fgColor = picked
    end

    addRecentColor(picked)
    pcall(app.refresh)

  elseif msg.event == "ime" then
    local st = msg.state or ""
    if st == "english_locked" or st == "english_active" then
      imeStatusText = "英文快捷键模式（B/E/I/G 等快捷键畅通）"
    elseif st == "chinese_tool" then
      imeStatusText = "文字工具（已自动允许中文输入）"
    elseif st == "chinese_temp" then
      imeStatusText = "临时允许中文（按回车或 Esc 恢复快捷键）"
    elseif st == "chinese_active" then
      imeStatusText = "中文输入中（按回车或 Esc 恢复快捷键）"
    end
    refreshPanelUI()

  elseif msg.event == "ime_config_ack" then
    local prefs = getPrefs()
    if prefs.ime_enabled then
      imeStatusText = (prefs.ime_mode == "strict")
        and "快捷键保护已启用（严格防误触模式）"
        or "快捷键保护已启用（智能模式）"
    else
      imeStatusText = "快捷键保护已暂停"
    end
    refreshPanelUI()
  end
end

local function pollHelperEvents()
  -- Fast O(1) idle check: skip directory listing completely when no events are pending
  if evtFlagFile ~= "" and not app.fs.isFile(evtFlagFile) then
    return
  end

  -- Remove flag BEFORE listing directory so concurrent writes from helper can never be missed
  if evtFlagFile ~= "" then
    pcall(os.remove, evtFlagFile)
  end

  local ok, files = pcall(app.fs.listFiles, evtsDir)
  if not ok or type(files) ~= "table" then
    return
  end

  local jsonFiles = {}
  for _, name in ipairs(files) do
    if name:sub(-5) == ".json" then
      table.insert(jsonFiles, name)
    end
  end
  if #jsonFiles == 0 then return end

  table.sort(jsonFiles)
  for _, name in ipairs(jsonFiles) do
    local fullPath = app.fs.joinPath(evtsDir, name)
    local f = io.open(fullPath, "r")
    if f then
      local content = f:read("*a")
      f:close()
      pcall(os.remove, fullPath)
      if content and content ~= "" then
        handleHelperEvent(content)
      end
    end
  end
end

local function clearStaleEvents()
  pcall(os.remove, evtFlagFile)
  local ok, files = pcall(app.fs.listFiles, evtsDir)
  if not ok or type(files) ~= "table" then return end
  for _, name in ipairs(files) do
    if name:sub(-5) == ".json" then
      pcall(os.remove, app.fs.joinPath(evtsDir, name))
    end
  end
end

local function openControlPanel()
  if panelDlg then
    pcall(function() panelDlg:close() end)
    panelDlg = nil
  end

  local prefs = getPrefs()
  local dlg = Dialog{
    title = "全屏取色 & 输入法修复",
    onclose = function()
      panelDlg = nil
    end
  }

  dlg:button{
    id = "btn_pick",
    text = "全屏取色 (Ctrl+Alt+C)",
    onclick = function()
      sendCommand('{"cmd":"pick"}', true)
    end
  }

  dlg:shades{
    id = "recent_shades",
    label = "最近取色",
    mode = "pick",
    colors = recentColors,
    onclick = function(ev)
      if ev.color then
        if ev.button == MouseButton.RIGHT then
          app.bgColor = ev.color
        else
          app.fgColor = ev.color
        end
        pcall(app.refresh)
      end
    end
  }

  dlg:separator{ text = "中文输入法快捷键修复 (IMBlocker)" }

  dlg:check{
    id = "ime_enabled",
    text = "启用输入法冲突修复 (Ctrl+Alt+M)",
    selected = prefs.ime_enabled,
    onclick = function()
      prefs.ime_enabled = dlg.data.ime_enabled
      pushImeConfig()
      imeStatusText = prefs.ime_enabled and "快捷键保护已启用" or "快捷键保护已暂停"
      refreshPanelUI()
    end
  }

  dlg:combobox{
    id = "ime_mode",
    label = "保护模式",
    option = (prefs.ime_mode == "strict") and MODE_LABEL_STRICT or MODE_LABEL_SMART,
    options = { MODE_LABEL_SMART, MODE_LABEL_STRICT },
    onchange = function()
      prefs.ime_mode = (dlg.data.ime_mode == MODE_LABEL_STRICT) and "strict" or "smart"
      pushImeConfig()
    end
  }

  dlg:check{
    id = "auto_enter_esc",
    text = "打完中文按回车 / Esc 后自动恢复英文快捷键",
    selected = prefs.auto_enter_esc,
    onclick = function()
      prefs.auto_enter_esc = dlg.data.auto_enter_esc
      pushImeConfig()
    end
  }

  dlg:check{
    id = "restore_on_leave",
    text = "切出 Aseprite 时自动恢复原中文状态",
    selected = prefs.restore_on_leave,
    onclick = function()
      prefs.restore_on_leave = dlg.data.restore_on_leave
      pushImeConfig()
    end
  }

  dlg:button{
    id = "btn_allow_zh",
    text = "临时允许中文输入 (Ctrl+Alt+Z)",
    onclick = function()
      sendCommand('{"cmd":"allow_chinese_once","toggle":true}', true)
    end
  }

  dlg:separator{}
  dlg:label{ id = "status_lbl", text = imeStatusText }

  panelDlg = dlg
  dlg:show{ wait = false }
end

function init(plugin)
  pluginRef = plugin
  if not isWindows then return end

  bridgeDir = app.fs.joinPath(app.fs.tempPath, "AsepritePowerBridge")
  cmdsDir = app.fs.joinPath(bridgeDir, "cmds")
  evtsDir = app.fs.joinPath(bridgeDir, "evts")
  evtFlagFile = app.fs.joinPath(evtsDir, "has_evt")
  aliveFile = app.fs.joinPath(bridgeDir, "alive.txt")

  plugin:newMenuGroup{
    id = "screen_picker_ime_fix_group",
    title = "全屏取色 & 输入法修复",
    group = "edit_insert"
  }

  plugin:newCommand{
    id = "ScreenPickerImeFix_PickColor",
    title = "全屏取色 (桌面/多屏)",
    group = "screen_picker_ime_fix_group",
    onclick = function()
      sendCommand('{"cmd":"pick"}', true)
    end
  }

  plugin:newCommand{
    id = "ScreenPickerImeFix_AllowChineseOnce",
    title = "临时允许中文输入 (回车/Esc恢复英文)",
    group = "screen_picker_ime_fix_group",
    onclick = function()
      sendCommand('{"cmd":"allow_chinese_once","toggle":true}', true)
    end
  }

  plugin:newCommand{
    id = "ScreenPickerImeFix_ToggleImeFix",
    title = "开关输入法冲突修复 (IMBlocker)",
    group = "screen_picker_ime_fix_group",
    onchecked = function()
      return getPrefs().ime_enabled
    end,
    onclick = function()
      local prefs = getPrefs()
      prefs.ime_enabled = not prefs.ime_enabled
      pushImeConfig()
      imeStatusText = prefs.ime_enabled and "快捷键保护已启用" or "快捷键保护已暂停"
      refreshPanelUI()
    end
  }

  plugin:newCommand{
    id = "ScreenPickerImeFix_ShowPanel",
    title = "打开控制面板...",
    group = "screen_picker_ime_fix_group",
    onclick = function()
      openControlPanel()
    end
  }

  if app.isUIAvailable then
    -- Defer helper launch out of init() so Aseprite startup & extension toggles never stutter!
    startupTimer = Timer{
      interval = 0.6,
      ontick = function()
        if startupTimer then
          startupTimer:stop()
          startupTimer = nil
        end
        ensureBridgeDirs()
        clearStaleEvents()
        ensureHelperRunning(false)
        pushImeConfig()
        pushToolState(true)
      end
    }
    startupTimer:start()

    pollTimer = Timer{
      interval = 0.10,
      ontick = function()
        pollHelperEvents()
        lastToolCheckTick = lastToolCheckTick + 1
        if lastToolCheckTick >= 3 then
          lastToolCheckTick = 0
          pushToolState(false)
        end
      end
    }
    pollTimer:start()
  end
end

function exit(plugin)
  if startupTimer then
    pcall(function() startupTimer:stop() end)
    startupTimer = nil
  end
  if pollTimer then
    pcall(function() pollTimer:stop() end)
    pollTimer = nil
  end
  if panelDlg then
    pcall(function() panelDlg:close() end)
    panelDlg = nil
  end
  -- Pause IME guard on disable/reload without killing & respawning the helper process;
  -- the helper automatically exits cleanly when Aseprite itself closes.
  if isWindows and bridgeDir ~= "" and isHelperAlive() then
    sendCommand('{"cmd":"ime_config","enabled":false}', false)
  end
end
