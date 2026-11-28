local wezterm = require 'wezterm'
local action = wezterm.action
local cad = {}
local command_panes = wezterm.GLOBAL.sw_agent_panes or {}

local asks = {
  { id = 'status', label = 'Check the SolidWorks session',
    text = 'Use SW-Agent to report the active SolidWorks document, configuration, and connection state.' },
  { id = 'inspect', label = 'Inspect the active model',
    text = 'Inspect the active SolidWorks model. Summarize its main features and dimensions without making changes.' },
  { id = 'measure', label = 'Measure the active model',
    text = 'Use SW-Agent to measure the active model and summarize its units, mass properties, and bounding box.' },
  { id = 'plan', label = 'Plan a CAD change',
    text = 'Inspect the current model and outline a safe plan for the following change. Wait for approval before applying it: ' },
}

local function clean(value)
  return type(value) == 'string' and value:gsub('%c', ' ') or ''
end

local function table_or_empty(value)
  return type(value) == 'table' and value or {}
end

local function base(path)
  return clean(path):match('([^\\/]+)$')
end

local function utc_seconds(text)
  return tonumber(wezterm.time.parse_rfc3339(text):format_utc('%s'))
end

local function fields(path)
  local file = io.open(path, 'rb')
  if not file then return nil end
  local text = file:read(65537)
  file:close()
  if not text or #text > 65536 then return nil end
  local data = wezterm.json_parse(text)
  if type(data) ~= 'table' or data.schema ~= 1 then return nil end
  return data
end

-- Shared status schema. Reads only the atomic file and WezTerm's in-process clock.
function cad.status_text(path)
  if not path then return 'CAD bridge unavailable' end
  local ok, data = pcall(fields, path)
  if not ok or not data then return 'CAD bridge unavailable' end
  local sw = table_or_empty(data.solidWorks)
  if sw.state == 'stopped' then return 'CAD bridge stopped' end
  local valid, as_of = pcall(utc_seconds, data.asOf)
  local now = tonumber(wezterm.time.now():format_utc('%s'))
  if not valid or not as_of or math.abs(now - as_of) > 30 then return 'CAD bridge stale' end

  local label = 'CAD'
  local revision = tonumber(tostring(sw.revision):match('^(%d+)'))
  if revision and revision >= 32 then label = 'SW ' .. tostring(1992 + revision) end
  local pending = table_or_empty(data.pendingConfirmation)
  local write = table_or_empty(data.currentWrite)
  local doc = base(table_or_empty(data.activeDocument).path)
  local parts = { label }
  if next(pending) then parts[#parts + 1] = 'Confirm ' .. clean(pending.slot or 'write') end
  if next(write) then parts[#parts + 1] = 'Write ' .. clean(write.stage or write.slot):gsub('_', ' ') end
  if sw.notResponding then parts[#parts + 1] = 'Not responding' end
  if doc then parts[#parts + 1] = doc end
  if #parts == 1 then parts[#parts + 1] = clean(sw.connection or sw.state):gsub('_', ' ') end
  if type(data.flags) == 'number' and data.flags > 0 then parts[#parts + 1] = data.flags .. ' flags' end
  return table.concat(parts, '  |  ')
end

local function settings(options)
  options = options or {}
  local instance = options.instance or os.getenv('SW_AGENT_CAD_INSTANCE')
  local base_dir = os.getenv('LOCALAPPDATA')
  if instance == '' then instance = nil end
  if instance and (#instance > 32 or not instance:match('^[a-z0-9][a-z0-9-]*$')) then
    error('Invalid SW-Agent instance name')
  end
  local suffix = instance and '-' .. instance or ''
  local installed = options.app_directory or (base_dir and base_dir .. '/SwAgent' .. suffix .. '/app')
  local claude = options.claude or { os.getenv('SW_AGENT_CAD_CLAUDE') or 'claude.exe' }
  local monitor_path = installed and installed .. '/monitor/SwAgent.Monitor.exe'
  if base_dir and not instance and not options.app_directory then
    local marker = io.open(base_dir .. '/SwAgentData/cache/release-provisioned', 'r')
    if marker then
      marker:close()
      monitor_path = base_dir .. '/SwAgentData/bin/SwAgent.Monitor.exe'
    end
  end
  local monitor = { options.monitor or monitor_path or 'SwAgent.Monitor.exe' }
  if instance then
    monitor[#monitor + 1] = '--instance'
    monitor[#monitor + 1] = instance
  end
  local status = options.status_file or (base_dir and base_dir .. '/SwAgentData' .. (instance and '-' .. instance or '') .. '/status.json')
  return { claude = claude, monitor = monitor, status = status, status_setter = options.status_setter,
    env = options.claude_environment, status_side = options.status_side or 'left' }
end

local function attach_monitor(tab, agent, cfg, cwd)
  local monitor = agent:split { direction = 'Right', size = 0.33, args = cfg.monitor, cwd = cwd }
  tab:set_title('SW-Agent CAD')
  agent:activate()
  command_panes[tostring(tab:tab_id())] = { agent = agent:pane_id(), monitor = monitor:pane_id() }
  wezterm.GLOBAL.sw_agent_panes = command_panes
end

local function prompt_folder(window, pane, cfg)
  local here = pane:get_current_working_dir()
  local initial = type(here) == 'userdata' and here.file_path or ''
  if initial:match('^/[A-Za-z]:') then initial = initial:sub(2) end
  window:perform_action(action.PromptInputLine {
    description = 'SW-Agent CAD project folder',
    initial_value = initial,
    action = wezterm.action_callback(function(w, _, cwd)
      if not cwd or cwd == '' then return end
      local ok, err = pcall(function()
        local tab, agent = w:mux_window():spawn_tab { cwd = cwd, args = cfg.claude, set_environment_variables = cfg.env }
        attach_monitor(tab, agent, cfg, cwd)
      end)
      if not ok then wezterm.log_error('SW-Agent CAD: ' .. tostring(err)) end
    end),
  }, pane)
end

local function cad_panes(pane)
  local tab = pane:tab()
  return tab and command_panes[tostring(tab:tab_id())] or nil
end

local function palette_entries(pane, cfg)
  local commands = {
    { brief = 'SW-Agent CAD: Open project',
      action = wezterm.action_callback(function(w, p) prompt_folder(w, p, cfg) end) },
  }
  local panes = cad_panes(pane)
  if panes and panes.agent == pane:pane_id() then
    for _, ask in ipairs(asks) do
      commands[#commands + 1] = { brief = 'SW-Agent CAD: ' .. ask.label,
        action = wezterm.action_callback(function(_, p) p:send_paste(ask.text) end) }
    end
  end
  return commands
end

function cad.palette_entries(pane, options)
  return palette_entries(pane, settings(options))
end

local function assignment_id(binding)
  local key = binding.key:gsub('^mapped:', '')
  local mods = {}
  local known = {}
  for part in (binding.mods or ''):upper():gmatch('[^|]+') do
    known[part] = true
  end
  if key:match('^[A-Z]$') then known.SHIFT = true end
  for mod in pairs(known) do mods[#mods + 1] = mod end
  table.sort(mods)
  return key:lower() .. ':' .. table.concat(mods, '|')
end

function cad.apply(config, options)
  local cfg = settings(options)
  local cad_windows = {}
  wezterm.on('update-status', function(window, pane)
    local id = window:window_id()
    local panes = cad_panes(pane)
    local status = panes and cad.status_text(cfg.status) or nil
    if cfg.status_setter then
      cfg.status_setter(window, pane, status)
    elseif status or cad_windows[id] then
      if cfg.status_side == 'right' then window:set_right_status(status or '')
      else window:set_left_status(status or '') end
    end
    cad_windows[id] = status ~= nil or nil
  end)
  if not options or options.register_palette ~= false then
    wezterm.on('augment-command-palette', function(_, pane) return palette_entries(pane, cfg) end)
  end
  local bind = options and options.ask_key
  if bind then
    local keys = config.keys or {}
    local exists = false
    local chosen = assignment_id(bind)
    for _, key in ipairs(keys) do
      if assignment_id(key) == chosen then exists = true end
    end
    if not exists then
      keys[#keys + 1] = {
        key = bind.key, mods = bind.mods,
        action = wezterm.action_callback(function(w, pane)
          local panes = cad_panes(pane)
          if not panes or panes.agent ~= pane:pane_id() then return end
          local choices = {}
          for _, ask in ipairs(asks) do choices[#choices + 1] = { id = ask.id, label = ask.label } end
          w:perform_action(action.InputSelector {
            title = 'SW-Agent CAD asks',
            choices = choices,
            action = wezterm.action_callback(function(_, agent, id)
              for _, ask in ipairs(asks) do
                if ask.id == id then agent:send_paste(ask.text) end
              end
            end),
          }, pane)
        end),
      }
      config.keys = keys
    end
  end
  return config
end

function cad.start(options)
  local cfg = settings(options)
  wezterm.on('gui-startup', function(cmd)
    local cwd = cmd and cmd.cwd or os.getenv('SW_AGENT_CAD_FOLDER')
    local tab, agent = wezterm.mux.spawn_window { args = cfg.claude, cwd = cwd, set_environment_variables = cfg.env }
    attach_monitor(tab, agent, cfg, cwd)
  end)
end

return cad
