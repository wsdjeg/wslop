-- examples/wslop.lua
--
-- Neovim integration for wslop.
--
-- Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
-- SPDX-License-Identifier: GPL-3.0-or-later
--
-- Drop this file on your runtimepath (e.g. ~/.config/nvim/lua/wslop.lua) and use:
--
--     local wslop = require('wslop')
--     wslop.select(function(region, err)
--       if not region then
--         vim.notify(err or 'selection cancelled', vim.log.levels.WARN)
--         return
--       end
--       print(string.format('x=%d y=%d w=%d h=%d', region.x, region.y, region.w, region.h))
--     end)
--
-- The job is started asynchronously: Neovim stays responsive while the user
-- drags the selection, and the callback fires on the main loop once the process
-- exits.

local M = {}

M.default_exe = 'wslop.exe'

---@param opts table|nil
---@return string
local function exe_path(opts)
  if opts and opts.exe then
    return opts.exe
  end
  return vim.env.WSLOP_EXE or M.default_exe
end

---@class WslopRegion
---@field x integer
---@field y integer
---@field w integer
---@field h integer

--- Run wslop and invoke `on_result(region, err)` when the user finishes.
---
---@param on_result fun(region: WslopRegion|nil, err: string|nil)
---@param opts table|nil  { exe = 'path/to/wslop.exe', format = '...', args = { ... } }
---@return integer job_id
function M.select(on_result, opts)
  opts = opts or {}

  local argv = { exe_path(opts) }
  if opts.args then
    vim.list_extend(argv, opts.args)
  else
    vim.list_extend(argv, {
      '-f', opts.format or '{"x":%x,"y":%y,"w":%w,"h":%h}',
    })
  end

  local stdout = {}
  local stderr = {}

  local ok, job_id = pcall(vim.fn.jobstart, argv, {
    stdout_buffered = true,
    stderr_buffered = true,
    on_stdout = function(_, data)
      stdout = data or {}
    end,
    on_stderr = function(_, data)
      stderr = data or {}
    end,
    on_exit = function(_, code)
      local out = table.concat(stdout, ''):gsub('%s+$', '')
      local err = table.concat(stderr, ''):gsub('%s+$', '')

      if code ~= 0 then
        -- 1 = cancelled, 2 = bad arguments, 3 = fatal error
        on_result(nil, err ~= '' and err or ('selection cancelled (exit ' .. code .. ')'))
        return
      end

      if opts.format then
        -- Caller asked for a custom format: hand back the raw text.
        on_result(out, nil)
        return
      end

      local decoded_ok, region = pcall(vim.json.decode, out)
      if not decoded_ok or type(region) ~= 'table' then
        on_result(nil, 'wslop returned unparseable output: ' .. out)
        return
      end

      on_result(region, nil)
    end,
  })

  if not ok then
    on_result(nil, 'failed to start wslop: ' .. tostring(job_id))
    return -1
  end

  return job_id
end

--- Blocking variant, for use in command-line style flows.
---@param opts table|nil
---@return WslopRegion|nil, string|nil
function M.select_sync(opts)
  opts = opts or {}
  local argv = { exe_path(opts) }
  if opts.args then
    vim.list_extend(argv, opts.args)
  else
    vim.list_extend(argv, {
      '-f', opts.format or '{"x":%x,"y":%y,"w":%w,"h":%h}',
    })
  end

  local out = vim.fn.system(argv)
  if vim.v.shell_error ~= 0 then
    return nil, out ~= '' and out or ('selection cancelled (exit ' .. vim.v.shell_error .. ')')
  end

  local decoded_ok, region = pcall(vim.json.decode, out)
  if not decoded_ok or type(region) ~= 'table' then
    return nil, 'wslop returned unparseable output: ' .. out
  end

  return region, nil
end

return M

