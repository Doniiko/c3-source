--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Breaching: where an enemy wall stands across the main army's way to its
-- target, the army opens it. The units whose weapons hurt the wall attack
-- one piece of it and the army stands short of that piece; with none of
-- them, soldiers walk onto the piece and take it, and a piece taken falls.
-- Once a piece has fallen the army goes on to its target.
-- An enemy gate counts as shut: its owner shuts it as the army comes, so
-- a way that gets through only by an enemy gate is no way, and the gate
-- is what the army opens.
-- Ground near a walled target the team has never seen counts as walled:
-- the team's routes take unseen wall for open ground, and an army sent
-- round to the far side of a town it saw walled on this side found it
-- walled there too and never got in.
local Enums = require "@lib/enums"
local Usage = Enums.ObjectUsage
local Kind = Enums.GameplayMovementClassification
local WeaponKind = Enums.WeaponKind
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local force = require "@pkg/war/force"
type Force = force.Force
type Goal = force.Goal

local breach = {}

-- How often the way to a target is asked for, how far from the army an
-- enemy wall piece is looked for, and how often the breachers are told
-- again.
local ROUTE_SECONDS = 6
local REACH = 90
local SHELL_SECONDS = 10
-- A way passing this near an enemy gate goes through it: a gate is three
-- cells wide and the way's legs are straight lines between its turns.
local GATE_NEAR = 4
-- A piece this near a gate is passed over for the gate itself or a piece
-- further along: one beside a gate stood every shot.
local GATE_SIDE = 3.5
-- How far short of the piece the army stands to open it.
local STANDOFF = 6
-- A piece whose health has not dropped for so long while the army stands
-- at it, or that the army has not reached so long after choosing it, is
-- given up, and passed over for so long.
local STALL_SECONDS = 50
-- An army on its way there counts as coming while it still gets nearer:
-- on a large map the walk alone takes minutes.
local REACH_SECONDS = 120
local NEARER = 3
-- The first of the army at the piece open it, however long its tail.
local FRONT_NEAR = 12
local FRONT = 8
-- An army beaten below this share of what it set out with leaves the wall.
local BEATEN = 0.6
-- How far past where it set out an army is taken to have been drawn off.
local ASTRAY = 40
-- After a piece that would not fall, how many others the army tries though
-- its target is out of sight; and how long it goes on in through the gap.
local TRIES = 3
local ENTER_SECONDS = 90
local ENTERED = 12
local GIVE_UP_SECONDS = 240
-- The army stands at its piece within this of the point short of it.
local AT_STAND = 15
-- Wall pieces seen this near a target make the ground round it walled
-- as far as the furthest of them and this margin; a way is looked along
-- every so far for ground never seen.
local WALLED_LOOK = 60
local WALLED_MARGIN = 10
local LOOK_STEP = 4
-- Soldiers sent to take a piece when no unit of the army hurts it.
local CAPTORS = 6
-- Shots meant for a piece fall on its neighbours too: the wall this near
-- it is what is falling or not, and a piece already hurt is that much
-- nearer the line for each share of its health lost.
local AROUND = 2.5
local HURT_PULL = 12

type Known = { at: number, blocked: boolean, piece: number?, gate: boolean, x: number, z: number }
local known: { [string]: Known } = {}
local shelled = -math.huge
local reported = 0
local given_up: { [number]: number } = {}
-- Where the army opened the wall, and when, kept for so long.
local GAP_SECONDS = 300
local gaps: { { x: number, z: number, at: number } } = {}

-- The piece being opened, kept from look to look and goal to goal until
-- it falls or is given up: a piece chosen anew each look turned the army
-- from one to the next and it never got there, and an army sent after
-- another goal left its breach half made.
type Opening = {
   piece: number,
   gate: boolean,
   x: number,
   z: number,
   -- The target the wall shuts off, and when the way to it was last asked.
   to: Point,
   asked: number,
   -- When the breach began, when this piece was chosen, the health of the
   -- wall round it when last seen lower, and when that was or the army last
   -- came to it.
   since: number,
   chosen: number,
   health: number,
   moved: number,
   reached: boolean,
   -- How far the army set out from, the nearest it came, and its strength
   -- as it set out.
   far: number,
   nearest: number,
   strength: number,
}
local opening: Opening? = nil
-- When a breach whose piece was given up began: the next piece goes on
-- with it.
local resumed: number? = nil

local function definition_of(index: number): BotDefinition?
   return c3.data.definitions[world.name(index)]
end

local function wall_usage(index: number): boolean
   local found = definition_of(index)
   local kind = found and found.object.usage
   return kind == Usage.WeakWall or kind == Usage.HardWall
end

local function gate(index: number): boolean
   local found = definition_of(index)
   return found ~= nil and found.object.kind == Kind.Gate
end

-- Whether a weapon of the unit's definition hurts the wall's: a weapon
-- hurts only the materials it targets.
local hurt_cache: { [string]: boolean } = {}
local function hurts(unit: string, wall: string): boolean
   local key = unit .. "|" .. wall
   local cached = hurt_cache[key]
   if cached ~= nil then
      return cached
   end
   local attacker, target = c3.data.definitions[unit], c3.data.definitions[wall]
   local result = false
   if attacker and target then
      for _, mount in attacker.object.combat.mounts do
         local weapon = if mount.enabled and mount.weapon
            then c3.data.weapons[mount.weapon]
            else nil
         -- A weapon without targets of its own takes its holder's.
         local targets = if weapon and weapon.targets ~= 0
            then weapon.targets
            else attacker.object.combat.targets
         if
            weapon
            and (weapon.damage ~= 0 or weapon.projectile ~= nil)
            and weapon.kind ~= WeaponKind.None
            and weapon.kind ~= WeaponKind.Heal
            and bit32.band(targets, target.object.materials) ~= 0
         then
            result = true
            break
         end
      end
   end
   hurt_cache[key] = result
   return result
end

local function hostile_row(piece: number): SeenRows?
   local row = c3.seen.object(piece)
   return if row ~= nil and row:hostile(1) then row else nil
end

-- The enemy gates the team sees round a point.
local function gates_near(at: vector, radius: number): { vector }
   local rows = c3.seen.objects { hostile = true, at = at, radius = radius }
   local found: { vector } = {}
   for index = 1, rows.count do
      if gate(rows:definition(index)) then
         found[#found + 1] = vec.flat(rows:position(index))
      end
   end
   return found
end

-- The enemy wall piece or gate the team sees nearest the line from the
-- army to the target, within reach of the army: not one given up, nor one
-- right beside a gate.
local function piece_across(from: Point, to: Point): (number?, Point, boolean)
   local centre = vec.xz(from.x, from.z)
   local rows = c3.seen.objects { hostile = true, at = centre, radius = REACH }
   local gates = gates_near(centre, REACH + GATE_SIDE)
   local length = math.max(1e-6, world.distance(from, to))
   local ux, uz = (to.x - from.x) / length, (to.z - from.z) / length
   local now = world.seconds
   local best: number?, least, at, is_gate = nil, math.huge, from, false
   for index = 1, rows.count do
      local definition = rows:definition(index)
      local a_gate = gate(definition)
      if not a_gate and not wall_usage(definition) then
         continue
      end
      local id = rows:id(index)
      if now < (given_up[id] or -math.huge) then
         continue
      end
      local p = vec.flat(rows:position(index))
      if not a_gate then
         local beside = false
         for _, g in gates do
            if vec.dist(g, p) <= GATE_SIDE then
               beside = true
               break
            end
         end
         if beside then
            continue
         end
      end
      local along = (p.x - from.x) * ux + (p.z - from.z) * uz
      if along < 0 or along > length then
         continue
      end
      local aside = math.abs((p.x - from.x) * uz - (p.z - from.z) * ux)
      local most = rows:maximum_health(index)
      local lost = if most > 0 then 1 - rows:health(index) / most else 0
      local score = aside * 2 + along * 0.25 - lost * HURT_PULL
      if score < least then
         best, least, at, is_gate = id, score, { x = p.x, z = p.z }, a_gate
      end
   end
   return best, at, is_gate
end

-- How far the point is from the leg a to b.
local function off_leg(p: vector, a: vector, b: vector): number
   local dx, dz = b.x - a.x, b.z - a.z
   local span = dx * dx + dz * dz
   local t = if span > 0 then math.clamp(((p.x - a.x) * dx + (p.z - a.z) * dz) / span, 0, 1) else 0
   return vec.dist(p, vec.xz(a.x + dx * t, a.z + dz * t))
end

-- The seen enemy gate round the target the way passes through, the first
-- along it.
local function gate_on(legs: { vector }, to: vector): (number?, Point)
   local rows = c3.seen.objects { hostile = true, at = to, radius = REACH }
   local from = legs[1]
   local best: number?, first, at = nil, math.huge, { x = from.x, z = from.z }
   for index = 1, rows.count do
      if not gate(rows:definition(index)) then
         continue
      end
      local id = rows:id(index)
      if world.seconds < (given_up[id] or -math.huge) then
         continue
      end
      local p = vec.flat(rows:position(index))
      local walked = 0
      for leg = 1, #legs - 1 do
         if off_leg(p, legs[leg], legs[leg + 1]) <= GATE_NEAR then
            local along = walked + vec.dist(p, legs[leg])
            if along < first then
               best, first, at = id, along, { x = p.x, z = p.z }
            end
            break
         end
         walked += vec.dist(legs[leg], legs[leg + 1])
      end
   end
   return best, at
end

-- Whether the way runs over ground never seen within the walls the team
-- sees round the target.
local function through_unseen(legs: { vector }, to: vector): boolean
   local rows = c3.seen.objects { hostile = true, at = to, radius = WALLED_LOOK }
   local walled = 0
   for index = 1, rows.count do
      local definition = rows:definition(index)
      if wall_usage(definition) or gate(definition) then
         walled = math.max(walled, vec.dist(vec.flat(rows:position(index)), to))
      end
   end
   if walled == 0 then
      return false
   end
   walled += WALLED_MARGIN
   local map = c3.map
   local explored = c3.query.layer "explored"
   for leg = 1, #legs - 1 do
      local a, b = legs[leg], legs[leg + 1]
      local steps = math.max(1, math.ceil(vec.dist(a, b) / LOOK_STEP))
      for step = 0, steps do
         local t = step / steps
         local p = vec.xz(a.x + (b.x - a.x) * t, a.z + (b.z - a.z) * t)
         if vec.dist(p, to) > walled then
            continue
         end
         local column = math.floor((p.x - map.origin.x) / map.cell_size)
         local row = math.floor((p.z - map.origin.z) / map.cell_size)
         if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
            continue
         end
         if buffer.readu8(explored, row * map.columns + column) == 0 then
            return true
         end
      end
   end
   return false
end

-- The way from the army to the target as the team knows it: whether a
-- wall shuts it, the piece to open and whether that piece is a gate.
local function look(from: vector, to: vector): (boolean, number?, Point, boolean)
   local route = c3.query.route(from, to, { known_buildings = true, waypoints = true })
   if route.reachable then
      local legs = { from }
      local turns: { vector } = route.waypoints or {}
      for _, turn in turns do
         legs[#legs + 1] = turn
      end
      legs[#legs + 1] = to
      -- A way by a gap the army opened is open, though the gate stands
      -- beside it: the way's coarse legs pass both alike, and an army that
      -- took it for the gate broke the wall piece by piece and never went in.
      for _, gap in gaps do
         for leg = 1, #legs - 1 do
            if off_leg(vec.xz(gap.x, gap.z), legs[leg], legs[leg + 1]) <= GATE_NEAR then
               return false, nil, { x = from.x, z = from.z }, false
            end
         end
      end
      local piece, at = gate_on(legs, to)
      if piece then
         return true, piece, at, true
      end
      if not through_unseen(legs, to) then
         return false, nil, { x = from.x, z = from.z }, false
      end
   elseif not c3.query.route(from, to, {}).reachable then
      return false, nil, { x = from.x, z = from.z }, false
   end
   local piece, at, is_gate = piece_across({ x = from.x, z = from.z }, { x = to.x, z = to.z })
   return true, piece, at, is_gate
end

-- A point short of the piece on the army's side, since the piece's own
-- ground is no place to walk to.
local function short_of(at: Point, from: Point, by: number): Point
   local far = world.distance(at, from)
   if far <= by then
      return from
   end
   local point = { x = at.x + (from.x - at.x) / far * by, z = at.z + (from.z - at.z) / far * by }
   return world.ground(point, world.landmass(from))
end

-- The health of the enemy wall round a point.
local function wall_health(at: Point): number
   local rows = c3.seen.objects { hostile = true, at = vec.xz(at.x, at.z), radius = AROUND }
   local sum = 0
   for index = 1, rows.count do
      local definition = rows:definition(index)
      if wall_usage(definition) or gate(definition) then
         sum += rows:health(index)
      end
   end
   return sum
end

local function begin(
   main: Force,
   piece: number,
   at: Point,
   is_gate: boolean,
   to: Point,
   since: number
)
   local now = world.seconds
   local far = world.distance(main.center, at)
   opening = {
      piece = piece,
      gate = is_gate,
      x = at.x,
      z = at.z,
      to = to,
      asked = now,
      since = since,
      chosen = now,
      health = wall_health(at),
      moved = now,
      reached = false,
      far = far,
      nearest = far,
      strength = main.strength,
   }
end

-- Whether the head of the army stands at the piece.
local function front_at(main: Force, open: Opening): boolean
   local near = 0
   for _, unit in main.units do
      local dx, dz = unit.x - open.x, unit.z - open.z
      if dx * dx + dz * dz <= FRONT_NEAR * FRONT_NEAR then
         near += 1
         if near >= math.min(FRONT, main.count) then
            return true
         end
      end
   end
   return false
end

-- Whether the piece is not falling: its health has not dropped for a
-- while the army stood at it, or the army never got to it.
local function stalled(open: Opening, main: Force, stand: Point): boolean
   local now = world.seconds
   local health = wall_health(open)
   if health < open.health then
      open.health, open.moved = health, now
   end
   if not open.reached then
      local far = world.distance(main.center, open)
      if world.distance(main.center, stand) <= AT_STAND or front_at(main, open) then
         open.reached, open.moved = true, now
      elseif far <= open.nearest - NEARER then
         open.nearest, open.moved = far, now
      end
   end
   -- A fight about the army is no stall of the breach.
   if main.state == "engage" or main.state == "retreat" then
      open.moved = math.max(open.moved, now - STALL_SECONDS / 2)
   end
   if open.reached then
      return now - open.moved >= STALL_SECONDS
   end
   return now - open.moved >= REACH_SECONDS
end

-- The army's units that hurt the piece.
local function breachers(main: Force, wall: string): { number }
   local ids: { number } = {}
   for _, unit in main.units do
      if hurts(unit.definition, wall) then
         ids[#ids + 1] = unit.id
      end
   end
   return ids
end

-- Whether the army opens a wall of the definition: a unit of it hurts the
-- wall, or the wall is taken.
local hopeless = 0
local function opens(main: Force, wall: string): boolean
   local found = c3.data.definitions[wall]
   if found and found.object.capture.capturable then
      return true
   end
   for _, unit in main.units do
      if hurts(unit.definition, wall) then
         return true
      end
   end
   return false
end

-- Soldiers nearest the piece walk onto it, and those in reach take it.
local function capture(main: Force, at: Point, piece: number)
   -- Any land unit takes a wall piece, not only those that take buildings.
   local captors: { Entity } = {}
   for _, unit in main.units do
      local fact = world.fact(unit)
      if fact and not fact.building and fact.medium == Enums.ObjectMedium.Land then
         captors[#captors + 1] = unit
      end
   end
   table.sort(captors, function(a: Entity, b: Entity): boolean
      return world.distance(a, at) < world.distance(b, at)
   end)
   local reach = c3.data.rules.capture_radius
   local close = short_of(at, main.center, math.min(1.5, reach * 0.5))
   local walking: { number } = {}
   for index = 1, math.min(CAPTORS, #captors) do
      local unit = captors[index]
      if world.distance(unit, at) < reach then
         force.ordered(
            main,
            unit.id,
            c3.command.combat {
               unit_ids = { unit.id },
               target_id = piece,
               kind = Enums.CombatEntityCommandKind.Capture,
            }
         )
      else
         walking[#walking + 1] = unit.id
      end
   end
   if #walking > 0 then
      force.ordered(
         main,
         walking[1],
         c3.command.move { unit_ids = walking, to = vec.xz(close.x, close.z) }
      )
   end
end

-- The goal that opens the piece, and the orders that open it.
local function assault(main: Force, open: Opening, why: string?): Goal
   local now = world.seconds
   local at = { x = open.x, z = open.z }
   local stand = short_of(at, main.center, STANDOFF)
   local row = hostile_row(open.piece)
   if now - shelled >= SHELL_SECONDS and row and row:visible(1) then
      shelled = now
      local ids = breachers(main, world.name(row:definition(1)))
      if #ids > 0 then
         force.ordered(main, ids[1], c3.command.attack { unit_ids = ids, target_id = open.piece })
      elseif main.state ~= "engage" and main.state ~= "retreat" then
         capture(main, at, open.piece)
      end
      if reported ~= open.piece then
         reported = open.piece
         c3.report("breach-wall", {
            piece = open.piece,
            x = math.round(open.x),
            z = math.round(open.z),
            breachers = #ids,
            gate = open.gate,
            target = why or "",
            after = math.round(now - open.since),
         })
      end
   end
   return {
      kind = "attack",
      key = "breach:" .. open.piece,
      x = stand.x,
      z = stand.z,
      why = "breaching the wall",
   }
end

-- The opening as it stands now: gone once its piece fell, the army left
-- it or it was given up.
-- How the last look at the breach ended it: "open", "stalled" or "left".
local ended: string? = nil
local function check(main: Force, why: string?): Opening?
   local open = opening
   ended = nil
   if open == nil then
      return nil
   end
   local row = hostile_row(open.piece)
   if row == nil then
      c3.report("breach-open", {
         piece = open.piece,
         x = math.round(open.x),
         z = math.round(open.z),
         after = math.round(world.seconds - open.since),
         target = why or "",
      })
      gaps[#gaps + 1] = { x = open.x, z = open.z, at = world.seconds }
      opening, ended = nil, "open"
      table.clear(known)
      return nil
   end
   if
      world.distance(main.center, open) > math.max(REACH * 1.5, open.far + ASTRAY)
      or main.strength < open.strength * BEATEN
   then
      -- The army was drawn away or beaten: the breach is chosen again where
      -- it is. One still on its long way there is neither.
      opening, ended = nil, "left"
      return nil
   end
   if world.seconds - open.asked >= ROUTE_SECONDS then
      -- A piece beside it may have fallen instead: the way is open.
      open.asked = world.seconds
      if not look(vec.xz(main.center.x, main.center.z), vec.xz(open.to.x, open.to.z)) then
         c3.report("breach-open", {
            piece = open.piece,
            x = math.round(open.x),
            z = math.round(open.z),
            after = math.round(world.seconds - open.since),
            target = why or "",
            beside = true,
         })
         gaps[#gaps + 1] = { x = open.x, z = open.z, at = world.seconds }
         opening, ended = nil, "open"
         table.clear(known)
         return nil
      end
   end
   if stalled(open, main, short_of({ x = open.x, z = open.z }, main.center, STANDOFF)) then
      given_up[open.piece] = world.seconds + GIVE_UP_SECONDS
      resumed = open.since
      c3.report("breach-stalled", {
         piece = open.piece,
         x = math.round(open.x),
         z = math.round(open.z),
         health = math.round(row:health(1)),
         reached = open.reached,
         after = math.round(world.seconds - open.chosen),
      })
      opening, ended = nil, "stalled"
      table.clear(known)
      return nil
   end
   return open
end

-- The goal for the main army: its own, or the wall in the way of it.
function breach.through(main: Force, goal: Goal): Goal
   if goal.kind ~= "attack" or main.count == 0 then
      return goal
   end
   local now = world.seconds
   local open = check(main, goal.why)
   if open then
      return assault(main, open, goal.why)
   end
   local entry = known[goal.key]
   if entry == nil or now - entry.at >= ROUTE_SECONDS then
      local blocked, piece, at, is_gate =
         look(vec.xz(main.center.x, main.center.z), vec.xz(goal.x, goal.z))
      entry = { at = now, blocked = blocked, piece = piece, gate = is_gate, x = at.x, z = at.z }
      known[goal.key] = entry
   end
   local piece = entry.piece
   local row = if entry.blocked and piece then hostile_row(piece) else nil
   if row == nil or piece == nil then
      return goal
   end
   if not opens(main, world.name(row:definition(1))) then
      -- Nothing the army has breaks or takes the wall: it goes on as if
      -- there were none, and a target it reaches some other way is still
      -- its target.
      if hopeless ~= piece then
         hopeless = piece
         c3.report("breach-hopeless", {
            piece = piece,
            x = math.round(entry.x),
            z = math.round(entry.z),
            target = goal.why or "",
         })
      end
      return goal
   end
   begin(
      main,
      piece,
      { x = entry.x, z = entry.z },
      entry.gate,
      { x = goal.x, z = goal.z },
      resumed or now
   )
   resumed = nil
   return assault(main, opening :: Opening, goal.why)
end

-- The same for a second army on its own way (the soldiers a player sent),
-- which keeps its own opening beside the main army's.
local other = { opening = nil :: Opening?, known = {} :: typeof(known), resumed = nil :: number? }
local function trade()
   opening, other.opening = other.opening, opening
   known, other.known = other.known, known
   resumed, other.resumed = other.resumed, resumed
end
-- `order` names what it was sent for: a wall chosen on the way to one place
-- is none of the next one's, or the force went on to it after a new mark.
local served = ""
local function serve(order: string)
   if served ~= order then
      served = order
      other.opening, other.resumed = nil, nil
      table.clear(other.known)
   end
end
function breach.apart(f: Force, goal: Goal, order: string): Goal
   serve(order)
   trade()
   local found = breach.through(f, goal)
   trade()
   return found
end

-- Whether a wall stands between the force and the goal. One that holds a
-- place does not leave it to break walls.
function breach.walled(f: Force, goal: Goal, order: string): boolean
   serve(order)
   local now = world.seconds
   local entry = other.known[goal.key]
   if entry == nil or now - entry.at >= ROUTE_SECONDS then
      local blocked, piece, at, is_gate = look(vec.xz(f.center.x, f.center.z), vec.xz(goal.x, goal.z))
      entry = { at = now, blocked = blocked, piece = piece, gate = is_gate, x = at.x, z = at.z }
      other.known[goal.key] = entry
   end
   return entry.blocked
end

-- The breach under way, kept while the army has no target: it is not left
-- half made. A piece that would not fall is passed over for another on the
-- same way, and through a gap the army goes on in to where it was going.
-- An army told to stand on the defence (`home`) keeps only a breach it is at.
local tries = 0
local entering: { x: number, z: number, till: number, strength: number }? = nil
function breach.keep(main: Force, home: boolean): Goal?
   if main.count == 0 then
      return nil
   end
   local before = opening
   if before and home and not before.reached then
      opening, entering = nil, nil
      return nil
   end
   local open = check(main, nil)
   if open then
      return assault(main, open, nil)
   end
   if before and ended == "open" then
      tries = 0
      entering = {
         x = before.to.x,
         z = before.to.z,
         till = world.seconds + ENTER_SECONDS + world.distance(main.center, before.to),
         strength = main.strength,
      }
   elseif before and ended == "stalled" and tries < TRIES then
      tries += 1
      local to = before.to
      local blocked, piece, at, is_gate =
         look(vec.xz(main.center.x, main.center.z), vec.xz(to.x, to.z))
      local row = if blocked and piece then hostile_row(piece) else nil
      if row and piece and opens(main, world.name(row:definition(1))) then
         begin(main, piece, at, is_gate, to, before.since)
         return assault(main, opening :: Opening, nil)
      end
   elseif before then
      tries = 0
   end
   local on = entering
   if on == nil then
      return nil
   end
   if
      home
      or world.seconds >= on.till
      or main.strength < on.strength * BEATEN
      or world.distance(main.center, on) <= ENTERED
   then
      entering = nil
      return nil
   end
   return {
      kind = "attack",
      key = "breach-in",
      x = on.x,
      z = on.z,
      why = "in through the breach",
   }
end

function breach.prune()
   local now = world.seconds
   for key, entry in known do
      if now - entry.at > ROUTE_SECONDS * 10 then
         known[key] = nil
      end
   end
   for piece, until_time in given_up do
      if now >= until_time then
         given_up[piece] = nil
      end
   end
   for index = #gaps, 1, -1 do
      if now - gaps[index].at >= GAP_SECONDS then
         table.remove(gaps, index)
      end
   end
end

return breach
