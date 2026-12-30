--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What an allied player asks of the seat with a ping: a mark on the enemy
-- sends soldiers there, one on the team's own ground has them hold that
-- place, one in the seat's own town calls them home, and one on a resource of
-- the panel asks for some of it. war/forces makes a force of its own for it
-- at once, whatever the seat is at, and it is carried out without a question;
-- the newest mark replaces the one before.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
type Point = world.Point
local sight = require "@pkg/war/sight"
local intel = require "@pkg/war/intel"
local force = require "@pkg/war/force"
type Force = force.Force
type Goal = force.Goal
local vec = require "@lib/vec"
local treasury = require "@pkg/economy/treasury"

export type Order = {
   key: string,
   kind: "attack" | "defend" | "home",
   x: number,
   z: number,
   target: number?,
   from: number,
   at: number,
   -- What was last answered of it, so that nothing is said twice.
   said: string?,
   begun: number?,
   arrived: number?,
   reached: number?,
   quiet: number?,
   -- Called out of a fight: it walks away from the enemy until it is near.
   away: boolean?,
   -- The buildings brought down round the mark one after another.
   next: number?,
}
export type Saved = { order: Order?, count: number, gave_at: number? }

local wishes = { order = nil :: Order? }
local count = 0

local MARK = Enums.BotEventKind.AllyMark :: any
local PLACE, RESOURCE = 1, 2
-- A mark in the town itself, this near its middle, with no enemy by it calls
-- the army home. Further out it means the place marked, the seat's own mines
-- and fields too: on a small map a wider reach took in half the way to the
-- next town, and the soldiers went home from where they were sent.
local HOME_REACH = 30
-- Enemies this near a mark on the team's ground are what it is about.
local NEAR = 60
-- How far from a mark the ground it means may lie.
local GROUND_REACH = 40
-- Fewer soldiers than this are no army to send: the order waits for them,
-- and after so long goes with as few as there are.
local LEAST = 15
local FEW, FEW_SECONDS = 5, 180
-- Out of a fight it walks past the enemy for so long, on its way to attack.
local AWAY_SECONDS = 20
-- What stands this near the mark is brought down with it.
local RAZE_REACH = 60
local ARRIVED = 40
-- An attack is over only at the mark itself, where the soldiers see what
-- stands there, or when they got no nearer for so long.
local REACHED = 12
local REACH_SECONDS = 60
-- An order ends when nothing was left to fight there for so long, a place
-- held once it was held so long, and either after so long on the way.
local QUIET_SECONDS = 15
local HOLD_SECONDS = 600
-- An army called home stays so long before the seat sends it out again.
local HOME_SECONDS = 90
local MOST_SECONDS = 1200
-- An order there were no soldiers for in this time is forgotten.
local WAIT_SECONDS = 600
-- The share of a stock given at one asking, in lots, never under one lot
-- and never over the most.
local GIFT_SHARE = 0.5
local GIFT_LOT = 100
local GIFT_MOST = 1000
-- The seat gives one gift in this time, whatever is asked and whoever asks.
local GIFT_SECONDS = 180
local gave_at: number? = nil

local function answer(slot: number, text: string)
   c3.answer(slot, text)
   c3.report("wish", { from = slot, answer = text })
end

local function say(order: Order, text: string)
   if order.said ~= text then
      order.said = text
      answer(order.from, text)
   end
end

local function give(slot: number, kind: number)
   if (c3.rules.settings["resource-transfers"] or "allies") == "disabled" then
      answer(slot, "no_gifts")
      return
   end
   local stock = (world.stock :: any)[kind] or 0
   local amount = math.min(GIFT_MOST, stock * GIFT_SHARE, treasury.available(kind :: any))
   amount = math.floor(amount / GIFT_LOT) * GIFT_LOT
   if gave_at and world.seconds - gave_at < GIFT_SECONDS then
      answer(slot, "gave")
      return
   end
   if amount < GIFT_LOT then
      answer(slot, "poor")
      return
   end
   gave_at = world.seconds
   -- The game itself tells the player what came and from whom.
   c3.command.resource_transfer { recipient_slot = slot, resource = kind :: any, amount = amount }
   c3.report("wish-gift", { to = slot, resource = kind, amount = amount })
end

local function hostile(slot: number): boolean
   return table.find(world.opponents, slot) ~= nil
end

-- How far the nearest start of a list lies.
local function nearest(at: Point, starts: { [number]: Point }): number
   local least = math.huge
   for _, start in starts do
      least = math.min(least, world.distance(at, start))
   end
   return least
end

local function mark(from: number, at: Point, object: number, owner: number)
   local kind: "attack" | "defend"
   local enemies = intel.near(at, NEAR) > 0
   if owner > 0 and hostile(owner) then
      kind = "attack"
   else
      local home = world.distance(at, world.home)
      local friendly = math.min(home, nearest(at, world.allies))
      if (owner == c3.seat.slot or owner == 0) and home == friendly and home <= HOME_REACH and not enemies then
         count += 1
         wishes.order = {
            key = "wish:" .. count,
            kind = "home",
            x = world.home.x,
            z = world.home.z,
            from = from,
            at = world.seconds,
            said = "home",
         }
         answer(from, "home")
         return
      end
      kind = if owner > 0 or friendly <= nearest(at, world.enemy_starts) then "defend" else "attack"
   end
   -- A mark on a rock or a pond means the ground beside it; one across the
   -- water is no place the main army walks to, which stays on home's land.
   local land = world.landmass(world.home)
   local ground = world.ground(at, land)
   if world.landmass(ground) ~= land or world.distance(ground, at) > GROUND_REACH then
      wishes.order = nil
      answer(from, "unreachable")
      return
   end
   at = ground
   count += 1
   wishes.order = {
      key = "wish:" .. count,
      kind = kind,
      x = at.x,
      z = at.z,
      target = if kind == "attack" and object ~= 0 then object else nil,
      from = from,
      at = world.seconds,
   }
end

function wishes.observe(events: EventRows)
   for index = 1, events.count do
      if events:kind(index) ~= MARK then
         continue
      end
      local from, reason = events:slot(index), events:reason(index)
      if reason == RESOURCE then
         give(from, events:extra(index))
      elseif reason == PLACE then
         local at = events:position(index)
         mark(from, { x = at.x, z = at.z }, events:id(index), events:other(index))
      end
   end
end

-- Whether an order not yet begun is begun now, with so many soldiers in all.
function wishes.ready(soldiers: number): boolean
   local order = wishes.order
   if not order or order.begun then
      return false
   end
   -- In peace a soldier who strikes over the border falls himself.
   if world.economy.peace then
      if order.kind == "home" then
         wishes.order = nil
      else
         say(order, "after_peace")
         order.at = world.seconds
      end
      return false
   end
   local least = if world.seconds - order.at > FEW_SECONDS then FEW else LEAST
   if soldiers < least then
      if order.kind == "home" or world.seconds - order.at > WAIT_SECONDS then
         wishes.order = nil
      else
         say(order, "no_army")
      end
      return false
   end
   return true
end

-- How many of so many soldiers go: the share, and never a handful of an army
-- that could send more.
function wishes.party(soldiers: number, share: number): number
   return math.max(1, math.floor(soldiers * share), math.min(soldiers, LEAST))
end

-- There was nobody to send yet.
function wishes.wait()
   local order = wishes.order
   if order == nil then
      return
   end
   if world.seconds - order.at > WAIT_SECONDS then
      wishes.order = nil
   else
      say(order, "no_army")
   end
end

function wishes.begin(sent: number, of: number, fighting: boolean)
   local order = wishes.order
   if not order then
      return
   end
   order.begun = world.seconds
   order.away = order.kind == "home" or fighting
   say(order, order.kind)
   c3.report("wish-begin", {
      kind = order.kind,
      x = math.round(order.x),
      z = math.round(order.z),
      sent = sent,
      of = of,
      enemy = math.round(sight.defence(order)),
   })
end

-- The force the order had is no more.
function wishes.gone()
   local order = wishes.order
   local begun = order and order.begun
   if order and begun and world.seconds - begun > 10 then
      say(order, "lost")
      c3.report("wish-end", { kind = order.kind, why = "no one left" })
      wishes.order = nil
   end
end

-- The next building of the enemy's round the mark, once nobody fights there.
local function raze(order: Order): boolean
   local seen = c3.seen.objects {
      hostile = true,
      visible = true,
      at = vec.xz(order.x, order.z),
      radius = RAZE_REACH,
      nearest = true,
   }
   for index = 1, seen.count do
      local found = c3.data.definitions[seen:definition(index)]
      if
         found
         and found.object.kind == Enums.GameplayMovementClassification.Building
         and found.object.medium == Enums.ObjectMedium.Land
         and hostile(seen:owner(index))
      then
         local at = seen:position(index)
         order.target = seen:id(index)
         order.next = (order.next or 0) + 1
         order.x, order.z = at.x, at.z
         return true
      end
   end
   return false
end

-- What the force sent does about the order, nil once it is done.
function wishes.goal(f: Force): Goal?
   local order = wishes.order
   local begun = order and order.begun
   if not order or not begun then
      return nil
   end
   local now = world.seconds
   local home = order.kind == "home"
   if home then
      order.x, order.z = f.rally.x, f.rally.z
   end
   local target = order.target
   if target then
      local row = c3.seen.object(target)
      if row == nil or row.count == 0 or not row:hostile(1) then
         order.target, target = nil, nil
      end
   end
   local far = world.distance(f.center, order)
   if order.arrived == nil and far <= ARRIVED then
      order.arrived = now
      c3.report("wish-arrived", { kind = order.kind, after = math.round(now - begun), units = f.count })
   end
   if
      order.away
      and (far <= NEAR or order.kind == "attack" and now - begun >= AWAY_SECONDS)
   then
      order.away = nil
   end
   local _, fighting, middle = intel.groups(order, NEAR, NEAR)
   if fighting > 0 or target or f.state == "engage" then
      order.quiet = nil
   elseif order.quiet == nil then
      order.quiet = now
   end
   local quiet, arrived = order.quiet, order.arrived
   local calm = if quiet then now - quiet else 0
   local held = if arrived then now - arrived else 0
   local breaking = f.goal ~= nil and string.sub(f.goal.key, 1, 7) == "breach:"
   if order.reached == nil and arrived and (far <= REACHED or held >= REACH_SECONDS and not breaking) then
      order.reached = now
   end
   local reached = order.reached
   local over = reached ~= nil and calm >= QUIET_SECONDS and now - reached >= QUIET_SECONDS
   if order.kind == "attack" and arrived and calm >= 3 and target == nil and raze(order) then
      target = order.target
      order.quiet = nil
      calm = 0
   end
   if
      now - begun > MOST_SECONDS
      or arrived
         and calm >= QUIET_SECONDS
         and (if order.kind == "attack" then over else held >= (if home then HOME_SECONDS else HOLD_SECONDS))
   then
      if not home and arrived then
         say(order, "done")
      end
      c3.report("wish-end", {
         kind = order.kind,
         why = if arrived then "done" else "too long",
         after = math.round(now - begun),
         units = f.count,
      })
      wishes.order = nil
      return nil
   end
   -- It goes to the place first; enemies about it are met from there on.
   if home or order.away or order.kind == "defend" and not (arrived and fighting > 0 and middle) then
      return {
         kind = "hold",
         key = order.key,
         x = order.x,
         z = order.z,
         disengage = order.away or nil,
         why = if home then "an ally called soldiers home" elseif order.kind == "attack"
            then "an ally asked to attack here"
            else "an ally asked to hold here",
      }
   end
   local at: Point = if order.kind == "defend" and middle then middle else order
   return {
      kind = "attack",
      key = order.key .. (if order.next then ":" .. order.next else ""),
      x = at.x,
      z = at.z,
      target = target,
      why = if order.kind == "defend" then "defending where an ally asked" else "an ally asked to attack here",
   }
end

function wishes.save(): Saved
   return { order = wishes.order, count = count, gave_at = gave_at }
end

function wishes.load(saved: Saved?)
   if saved then
      wishes.order, count, gave_at = saved.order, saved.count, saved.gave_at
   end
end

return wishes
