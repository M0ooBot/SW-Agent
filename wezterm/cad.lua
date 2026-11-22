local wezterm = require 'wezterm'
local cad = dofile(wezterm.config_dir .. '/sw-agent.lua')
local config = wezterm.config_builder()
cad.start()
return cad.apply(config)
