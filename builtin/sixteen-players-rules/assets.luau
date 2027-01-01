--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The icons of the formations gameplay.luau adds, four in a row.
local data: C3AssetData = ...
local hud = data.hud :: any
table.insert(hud.textures, { lib_texture_name = "sixteen.formations", image = "@sixteen-players-rules/formations.bmp" })
for index, kind in ipairs { "march", "wedge", "checkers", "crescent" } do
   table.insert(hud.materials, {
      name = "sixteen.formation." .. kind,
      texture_name = "sixteen.formations",
      coordinates = { image_width = 256, image_height = 64, x = 64 * (index - 1), y = 0, width = 64, height = 64 },
   })
end
