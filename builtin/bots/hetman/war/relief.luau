--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- An ally losing badly at home gets half of this seat's soldiers, as long
-- as the seat is not in a fight of its own (war/forces sends them). The
-- ally kept helped is the same one until his town is clear; then the next.
local world = require "@pkg/world"
local vec = require "@lib/vec"
local sight = require "@pkg/war/sight"
local force = require "@pkg/war/force"
local intel = require "@pkg/war/intel"
local Enums = require "@lib/enums"

export type Call = {
   ally: number,
   attacker: number,
   point: world.Point,
   strength: number,
   defending: number,
}
local relief = {
   call = nil :: Call?,
   -- The ally worst off, whether or not this seat is free to help.
   losing = nil :: Call?,
}
local reviewed = -math.huge
local unsafe_since: number? = nil
local REVIEW_SECONDS = 5
local SAY_SECONDS = 30
local said = -math.huge
-- The enemies counted against an ally: so near his town, and nearer it than
-- any town of theirs, for by a close border their own camp is as near.
local TOWN_REACH = 110
local ALLY_REACH = 90
local LEAST = 400
-- He is losing badly with the enemy this many times his soldiers, and is
-- helped until less than so much of it is left.
local LOSING_ODDS = 1.5
local CLEAR = 200
-- He is losing badly as well once his army has fallen under this share of
-- the most it was in the last minutes, with enemies about his town.
local FALLEN = 0.6
local ARMY_LEAST = 100
local MEMORY_SECONDS = 180
type Sample = { at: number, army: number }
local armies: { [number]: { Sample } } = {}
-- A short alarm at home does not turn the help back on its way.
local RECALL_SECONDS = 10

local function on_ally_ground(at: sight.Group, town: world.Point): boolean
   local far = world.distance(at, town)
   if far > TOWN_REACH then
      return false
   end
   -- At his own camp an enemy is at home, not at the ally's.
   local owner = intel.by_slot[at.owner]
   return owner == nil or owner.start == nil or world.distance(at, owner.start) >= far
end

-- The allies' armies as the team sees them, by seat, and what each has left
-- of the most it was lately.
local function survey(): { [number]: number }
   local now = world.seconds
   local rows = c3.seen.armies {
      relation = Enums.BotRelation.Ally :: any,
      medium = Enums.ObjectMedium.Land :: any,
   }
   local army: { [number]: number } = {}
   for index = 1, rows.count do
      local owner = rows:owner(index)
      army[owner] = (army[owner] or 0) + rows:foot(index) + rows:horse(index)
   end
   local left: { [number]: number } = {}
   for ally in world.allies do
      local list = armies[ally] or {}
      armies[ally] = list
      list[#list + 1] = { at = now, army = army[ally] or 0 }
      while #list > 1 and now - list[1].at > MEMORY_SECONDS do
         table.remove(list, 1)
      end
      local most = 0
      for _, sample in list do
         most = math.max(most, sample.army)
      end
      left[ally] = if most >= ARMY_LEAST then (army[ally] or 0) / most else 1
   end
   return left
end

-- Seconds the soldiers need to a point, nil where they cannot walk.
function relief.arrival(f: force.Force, to: world.Point): number?
   if f.count == 0 then
      return nil
   end
   local speed = math.huge
   for _, unit in f.units do
      local fact = world.fact(unit)
      if fact and fact.speed > 0 and not fact.artillery then
         speed = math.min(speed, fact.speed)
      end
   end
   if speed == math.huge then
      return nil
   end
   local route = c3.query.route(
      vec.xz(f.center.x, f.center.z),
      vec.xz(to.x, to.z),
      { known_buildings = true, danger_weight = 0.5 }
   )
   return if route.reachable then route.length / speed else nil
end

function relief.review(safe: boolean)
   if world.ally_count == 0 or world.economy.peace then
      relief.call, relief.losing = nil, nil
      return
   end
   local free = safe
   if safe then
      unsafe_since = nil
   else
      local since = unsafe_since or world.seconds
      unsafe_since = since
      free = relief.call ~= nil and world.seconds - since < RECALL_SECONDS
      if not free then
         relief.call = nil
      end
   end
   if world.seconds - reviewed < REVIEW_SECONDS then
      return
   end
   reviewed = world.seconds
   local helped = if relief.call then relief.call.ally else nil
   local best: Call?, best_need = nil, 0
   local land = world.landmass(world.home)
   local left = survey()
   for ally, town in world.allies do
      if land == 0 or world.landmass(town) ~= land then
         continue
      end
      local enemy, mass = 0, nil :: sight.Group?
      for _, group in sight.groups do
         if
            group.landmass ~= land
            or group.confidence < 0.6
            or not on_ally_ground(group, town)
         then
            continue
         end
         enemy += group.strength * group.confidence
         if not mass or group.strength > mass.strength then
            mass = group
         end
      end
      if not mass then
         continue
      end
      local defending = sight.allied(town, ALLY_REACH)
      local need = enemy - defending
      if ally == helped then
         if enemy < CLEAR then
            continue
         end
         need = math.huge
      elseif
         enemy < LEAST
         or enemy < defending * LOSING_ODDS and (left[ally] or 1) > FALLEN
      then
         continue
      end
      need = math.max(need, 1)
      if best == nil or need > best_need then
         best_need = need
         best = {
            ally = ally,
            attacker = mass.owner,
            point = { x = mass.x, z = mass.z },
            strength = enemy,
            defending = defending,
         }
      end
   end
   relief.losing = best
   if world.seconds - said >= SAY_SECONDS then
      said = world.seconds
      for ally, town in world.allies do
         local about = 0
         for _, group in sight.groups do
            if world.distance(group, town) <= TOWN_REACH then
               about += group.strength * group.confidence
            end
         end
         c3.report("ally-state", {
            ally = ally,
            left = math.round((left[ally] or 1) * 100) / 100,
            about = math.round(about),
            defending = math.round(sight.allied(town, ALLY_REACH)),
            free = free,
         })
      end
   end
   relief.call = if free then best else nil
end

return relief
