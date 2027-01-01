--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the lines train. The town plays its own army and does not chase the
-- enemy's: pikemen screen the shooters while the armies are young, and from
-- the fifteenth minute they lose to horse and shot alike, so the halls
-- train the shooters.
local world = require "@pkg/world"

export type Mix = { pike: number, cavalry: number, guns: number }
local counters = { PIKE_MINUTE = 15 }
local EARLY: Mix = { pike = 0.65, cavalry = 0, guns = 0 }
local LATE: Mix = { pike = 0.1, cavalry = 0, guns = 0 }

function counters.late(): boolean
   return world.minutes >= counters.PIKE_MINUTE
end

function counters.mix(): Mix
   return if counters.late() then LATE else EARLY
end

return counters
