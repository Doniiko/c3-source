--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The rules of Mod 16 Players (Workshop 3258435811). With this addon on, the
-- mod's data lies over the game's (C3AddonSet.Overlaid), so its ships,
-- research and prices come from its own scripts, which Vanilla reads.
-- What the mod works out while it plays is worked out here instead: the
-- foot's marching column, wedge, checkers and crescent.
local data: C3GameplayData = ...
local floor, ceil, min, max, sqrt = math.floor, math.ceil, math.min, math.max, math.sqrt

type Cell = { row: number, column: number, officer: boolean }
type Shape = { cells: { Cell }, width: number, height: number }

-- The widest rank a formation takes.
local WIDEST = 53

local function put(cells: { Cell }, row: number, column: number)
   cells[#cells + 1] = { row = row, column = column, officer = false }
end

-- Ranks of these widths, each in the middle of the widest.
local function ranks(widths: { number }): Shape
   local width, cells = 0, {}
   for _, count in ipairs(widths) do
      width = max(width, count)
   end
   for row, count in ipairs(widths) do
      local left = floor((width - count) / 2)
      for column = 0, count - 1 do
         put(cells, row - 1, left + column)
      end
   end
   return { cells = cells, width = width, height = #widths }
end

local function march(count: number): Shape
   local width = max(3, min(50, floor(sqrt(count / 4) + 0.5)), floor((count + 36) / 37))
   local widths, left = {}, count
   while left > 0 do
      widths[#widths + 1] = min(width, left)
      left -= width
   end
   return ranks(widths)
end

local function wedge(count: number): Shape
   local add = if count > 60 then 3 else 1
   local widths, left = {}, count
   while left > 0 do
      local width = min(2 * #widths + add, WIDEST, left)
      widths[#widths + 1] = width
      left -= width
   end
   return ranks(widths)
end

local function checkers(count: number): Shape
   local block = if count < 50 then 2 elseif count < 150 then 3 elseif count < 350 then 4 elseif count < 600 then 5 else 6
   local need = ceil(count / (block * block))
   local columns, rows = 3, 1
   while true do
      rows = 1
      while floor((rows * columns + 1) / 2) < need do
         rows += 1
      end
      if columns >= 2 * rows + 1 or (columns + 2) * block > WIDEST + 1 then
         break
      end
      columns += 2
   end
   local cells: { Cell } = {}
   for blockRow = 0, rows - 1 do
      for blockColumn = 0, columns - 1 do
         if (blockRow + blockColumn) % 2 == 0 then
            for row = 0, block - 1 do
               for column = 0, block - 1 do
                  if #cells < count then
                     put(cells, blockRow * block + row, blockColumn * block + column)
                  end
               end
            end
         end
      end
   end
   return { cells = cells, width = columns * block, height = rows * block }
end

local function crescent(count: number): Shape
   local width = min(WIDEST, max(5, 2 * floor(floor(sqrt(count * 5) + 0.5) / 2) + 1))
   local half, curve = floor(width / 2), max(1, floor(width / 5))
   local cells: { Cell }, height = {}, 0
   for rank = 0, ceil(count / width) - 1 do
      for place = 0, width - 1 do
         if #cells < count then
            local column = if place % 2 == 0 then half + place // 2 else half - (place + 1) // 2
            local off = (column - half) / half
            local row = floor(curve * (1 - off * off) + 0.5) + rank
            put(cells, row, column)
            height = max(height, row + 1)
         end
      end
   end
   return { cells = cells, width = width, height = height }
end

local KINDS = {
   { name = "MARCH", shape = march, title = "march" },
   { name = "WEDGE", shape = wedge, title = "wedge" },
   { name = "CHECKERS", shape = checkers, title = "checkers" },
   { name = "CRESCENT", shape = crescent, title = "crescent" },
}

local formations = data.formations or {}
local known: { [string]: C3FormationDefinition } = {}
for _, formation in ipairs(formations) do
   known[formation.id :: string] = formation
end

-- A new kind's formation of as many men as the officer's line has, with
-- the line's own bonuses; the officer and the drummer stand behind it.
local function like(line: C3FormationDefinition, kind: any): string
   local men = 0
   for _, cell in ipairs(line.cells or {}) do
      if not cell.officer then
         men += 1
      end
   end
   local id = kind.name .. string.sub(line.id :: string, 5)
   if not known[id] then
      local shape: Shape = kind.shape(men)
      local height, side = shape.height + 2, floor(shape.width / 4)
      shape.cells[#shape.cells + 1] = { row = height - 1, column = side, officer = true }
      shape.cells[#shape.cells + 1] = { row = height - 1, column = shape.width - 1 - side, officer = true }
      local made: C3FormationDefinition = {
         id = id,
         symmetry = 1,
         bonus_damage = line.bonus_damage,
         bonus_shield = line.bonus_shield,
         bonus_damage_hold = line.bonus_damage_hold,
         bonus_shield_hold = line.bonus_shield_hold,
         width = shape.width,
         height = height,
         cells = shape.cells,
      }
      known[id] = made
      formations[#formations + 1] = made
   end
   return id
end

-- The foot's officers alone, as the mod tells them: their line starts at fifteen.
for _, nation in ipairs(data.nations or {}) do
   for _, officer in ipairs(nation.recruitment or {}) do
      local sets = officer.formations or {}
      local lines = sets[1] and sets[1].shapes or {}
      if #sets == 3 and lines[1] and string.find(lines[1] :: string, "^LINE15") then
         for _, kind in ipairs(KINDS) do
            local shapes = {}
            for index, line in ipairs(lines) do
               shapes[index] = like(known[line :: string], kind)
            end
            sets[#sets + 1] = { shapes = shapes }
         end
      end
   end
end
data.formations = formations

-- Their buttons stand beside the original's three (C3SelectionUiSystem).
local buttons = (data.interface :: any).formation_buttons
for index, kind in ipairs(KINDS) do
   local look = { row = 2 + index, title = "ui.formation." .. kind.title, icon = "sixteen.formation." .. kind.title }
   buttons[#buttons + 1] = { hotkey = "squad:" .. kind.title, foot = look, horse = look }
end

-- The mod's milder price of cannons, and battles shorter than half an hour.
local presets = data.presets :: any
for _, select in ipairs(presets.content_selects) do
   if select.key == "cannons" then
      table.insert(select.values, { id = "dearer-cannons", label = "@ui.match.cannons_dearer" })
   end
end
for index, minutes in ipairs { 10, 15, 20 } do
   table.insert(presets.time_limits, index, {
      id = "minutes" .. minutes,
      minutes = minutes,
      label = "@randommap.settings.peacetime." .. minutes,
   })
end
