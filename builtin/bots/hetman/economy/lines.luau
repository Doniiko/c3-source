--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Production lines: what the centres and barracks train. An army grows as
-- fast as its lines run, so every line is kept busy before anything else
-- is paid for. A town centre, a barracks and a stable train on an endless
-- order: the engine pays for each unit as it starts and waits when the
-- stock is short, so a line never stands idle between two thinks and
-- nothing is paid ahead. What is hired, guns and what is wanted by the
-- piece (a raid's horse, an officer and his drummer) stay counted orders:
-- an endless order steps behind a counted one after each unit, so the pair
-- is trained between two soldiers and the line goes on.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
local sea = require "@pkg/naval/sea"
local ships = require "@pkg/naval/ships"
local research = require "@pkg/economy/research"
local build = require "@pkg/economy/build"
local strategy = require "@pkg/war/strategy"
local squads = require "@pkg/war/squads"
local siege = require "@pkg/war/siege"
local intel = require "@pkg/war/intel"
local counters = require "@pkg/economy/counters"
local switch = require "@pkg/switch"

local lines = {}

-- The workforce the bot aims at by the minute, how many peasants short of
-- it the centres go back to training, and what a host keeps queued of a
-- counted order.
local WORKFORCE_START = 20
local WORKFORCE_A_MINUTE = 19
local PEASANTS_SHORT = 3
-- The iron in stock under which the barracks trains musketeers, and over
-- which it goes back to pikemen.
local IRON_SHORT = 100
local IRON_AGAIN = 400
local shot = false
-- The food in stock under which the lines train on counted orders, and
-- over which they go back to the endless ones: an endless order waits
-- under the engine's reserve, which a low start is under from its first
-- minute, and a counted one trains to the last hundred.
local COUNTED_FOOD = 1500
local ENDLESS_AGAIN = 2500
local counted = false
local QUEUED = 4
-- The centres train peasants, and stop, for at least so long each.
local GROWING: switch.Timing = { least_on = 20, least_off = 20 }
local growing = switch.new(true)
-- The room under the housing and the match's limit that is the peasants':
-- with no more than this left, nothing but a peasant is trained. Soldiers
-- that fill the last room leave none for a peasant lost, and a town
-- without peasants starves its army. And under a limit the rules set, the
-- share of it that is the peasants' whatever the room: the soldiers stop
-- at the rest.
local PEASANT_ROOM = 15
local PEASANT_SHARE = 0.3
local crowded = false
-- Seconds a gun may take to appear after it is built, before the next is
-- ordered.
local GUN_SECONDS = 10

local gun_ordered = -math.huge
-- What the diplomatic centre hires, read once from its menu, and how many
-- of a mercenary the spare gold must pay before it is the one hired.
type Hired = { definition: string, worth: number, gold: number, horse: boolean }
local hired: { Hired }?
-- The horse the stables train, looked up again every so many seconds: a
-- research opens a better one.
local horse: string?
local horse_looked = -math.huge
local HORSE_SECONDS = 30
local HIRED_AHEAD = 10
-- The gold the town and the research left over at the last think: a
-- dearer mercenary is hired from that at once. From what they still wait
-- for it is hired only once the stock pays this many: an upgrade of the
-- harvest that waits behind dragoons costs the food of half a game, and
-- gold that lies for an upgrade minutes away is an army that is not
-- there.
local HIRED_BANKED = 30
local left = 0
-- How many times the cheap foot's force a second a dearer mercenary brings
-- before it is hired in its place.
local HIRED_WORTH = 1.5
-- Seconds between orders for an officer and a drummer.
local OFFICER_SECONDS = 30
local officer_ordered = -math.huge

-- When each host was last told its endless order, by its id, and the
-- seconds its queue is given to show the order before it is told again.
local asked: { [number]: number } = {}
local ASKED_SECONDS = 5
-- What the budget keeps for the endless orders before the town and the
-- research spend: the food under which the engine makes such an order
-- wait, and a unit a host. A counted order was paid ahead; an endless one
-- is paid a unit at a time, and a town that spends the stock to nothing
-- between two units stops every line at once.
local ENDLESS_FOOD = c3.engine.endless_food_reserve

local function recruit_cycles(fact: world.Fact?): number
   return if fact
      then 1 + math.ceil(world.turn_seconds * levels.stride / math.max(1, fact.build_seconds))
      else 0
end

-- Keeps every host of a role on an endless order of the product, a role
-- or a definition, and takes it off one when there is none or another:
-- the product changes with the plan. A unit a host starts this think is
-- taken from the budget, and one the stock cannot pay is lacked, so the
-- market buys toward it.
local function run(role: number, product: (number | string)?, only: world.Entity?)
   local definition = if type(product) == "string"
      then product
      elseif product then world.of_role[product]
      else nil
   local fact = world.fact_of(definition)
   if fact == nil then
      definition = nil
   end
   local hosts: { world.Entity } = if only then { only } else world.standing(role)
   for _, host in hosts do
      local had = world.endless[host.id]
      -- An endless queue draws from the real stock between thinks. Allow
      -- enough time for the fastest product to finish before the next
      -- decision, and cancel an existing queue as soon as it loses cover.
      local cycles = recruit_cycles(fact)
      -- A running line goes on while the budget pays one more item; a new
      -- one starts only once it pays the cycles to the next decision, so a
      -- budget near the line does not cancel and enqueue it think by think.
      local running = had ~= nil and had == definition
      local next_product = if fact
            and plan.affords(fact.base_costs, if running then 1 else cycles)
         then definition
         else nil
      if
         had ~= next_product
         and (not next_product or world.seconds - (asked[host.id] or -math.huge) >= ASKED_SECONDS)
      then
         if had then
            c3.command.production {
               host_id = host.id,
               kind = Enums.ProductionCommandKind.Cancel,
               product = had,
               amount = -1,
            }
         end
         if next_product then
            c3.command.production {
               host_id = host.id,
               kind = Enums.ProductionCommandKind.Enqueue,
               product = next_product,
               amount = -1,
            }
         end
         asked[host.id] = world.seconds
      end
      if fact then
         if not plan.affords(fact.base_costs, 1) then
            plan.lack(fact.base_costs, 1, definition :: string)
         end
         if next_product then
            plan.take(fact.base_costs, cycles)
         end
      end
   end
end

-- Keeps the product, a role or a definition, queued at every host of a role,
-- as far as the budget goes; returns what it queued.
local function train(
   role: number,
   product: number | string,
   wanted: number,
   only: world.Entity?,
   ahead: number?
): number
   local most = math.max(QUEUED, ahead or 0)
   local definition = if type(product) == "string" then product else world.of_role[product]
   local fact = world.fact_of(definition)
   if not fact then
      return 0
   end
   local trained = 0
   local hosts: { world.Entity } = if only then { only } else world.standing(role)
   for _, host in hosts do
      local items = world.ordered[host.id]
      local queued = items and items[definition] or 0
      local amount = math.min(most - queued, wanted - trained)
      while amount > 0 and not plan.affords(fact.base_costs, amount) do
         amount -= 1
      end
      if amount <= 0 and queued < most and trained < wanted then
         plan.lack(fact.base_costs, 1, definition)
      end
      if amount > 0 then
         c3.command.production {
            host_id = host.id,
            kind = Enums.ProductionCommandKind.Enqueue,
            product = definition,
            amount = amount,
         }
         plan.take(fact.base_costs, amount)
         trained += amount
      end
   end
   return trained
end

-- Peasants at the centres while the workforce is under its goal: the
-- order comes off at the goal and goes back on once so many are short, so
-- a level that grows slower than its centres train does not stop a
-- peasant half made every think.
-- A line trains on an endless order, or on counted ones while food is
-- short.
local function line(role: number, product: (number | string)?, only: world.Entity?)
   if crowded and role ~= world.ROLE.center then
      product = nil
   end
   if counted and product ~= nil then
      run(role, nil, only)
      train(role, product, if only then 1 else #world.standing(role), only)
   else
      run(role, product, only)
   end
end

-- Plan a short run of each host in turn. Projecting the previous hosts'
-- output into the field count avoids switching every barracks to the same
-- missing arm. A change of iron supply can interrupt the run.
type Run = { product: string, until_at: number, scarce: boolean }
local runs: { [number]: Run } = {}
local RUN_SECONDS = 45


-- The foot of the new century: once its hall stands the town trains the
-- century's own pikemen and musketeers, and with them the foot only its
-- nation has, where there is one.
local PLAIN = { "pikeman", "musketeer", "grenadier", "officer", "drummer", "bagpiper", "priest", "pope" }
local OWN_SHARE = 0.25
local own_foot: { [number]: string | false } = {}
local own_looked: { [number]: number } = {}

local function open_entry(entry: ObjectOption): boolean
   return entry.access == Enums.EconomyBlockReason.None
      or entry.access == Enums.EconomyBlockReason.InsufficientResources
end

-- The foot of the nation's own among what a building of the role trains.
local function own_kind(role: number): string?
   local hosts = world.standing(role)
   if #hosts == 0 then
      return nil
   end
   if world.seconds - (own_looked[role] or -math.huge) < HORSE_SECONDS then
      return own_foot[role] or nil
   end
   own_looked[role] = world.seconds
   local options: { ObjectOption } = {}
   local seen: { [string]: boolean } = {}
   for _, host in hosts do
      local menu = c3.own.menu(host.id)
      for _, entry in (if menu then menu.options else {}) :: { ObjectOption } do
         if entry.definition and not seen[entry.definition] and open_entry(entry) then
            seen[entry.definition] = true
            options[#options + 1] = entry
         end
      end
   end
   local best: string?, most = nil, 0
   local told: { string } = {}
   for _, entry in options do
      local name = entry.definition
      if not name then
         continue
      end
      world.learn(name)
      local fact = world.fact_of(name)
      if not fact then
         continue
      end
      told[#told + 1] = string.format(
         "%s:%d:%.1f",
         name,
         fact.ai_role or 0,
         fact.build_seconds
      )
      local short = string.match(name, "([^/]+)$") or name
      local plain = false
      for _, word in PLAIN do
         plain = plain or string.sub(short, 1, #word) == word
      end
      if plain or not open_entry(entry) or not fact.armed or fact.mounted or fact.artillery or fact.mercenary then
         continue
      end
      local paid = false
      for _, cost in fact.upkeep do
         paid = paid or cost.kind == Enums.ResourceKind.Gold
      end
      local worth = intel.force_of(fact) / math.max(1, fact.build_seconds)
      if not paid and worth > most then
         best, most = name, worth
      end
   end
   if (own_foot[role] or nil) ~= best or own_foot[role] == nil then
      c3.report("own-foot", { role = role, kind = best or "", menu = table.concat(told, " ") })
   end
   own_foot[role] = best or false
   return best
end

local function strength_of(name: string): number
   local own = c3.own.count(name)
   return own.completed + own.queued
end

-- What each barracks can train itself: one taken from a neighbour knows only
-- what its nation has learned, and its list is not the town's.
type Shelf = { at: number, open: { [string]: boolean }, pike: string?, shot: string? }
local SHELF_SECONDS = 5
local shelves: { [number]: Shelf } = {}
local function shelf_of(host: world.Entity, pike_role: number, shot_role: number, own: string?): Shelf
   local known = shelves[host.id]
   if known and world.seconds - known.at < SHELF_SECONDS then
      return known
   end
   local shelf: Shelf = { at = world.seconds, open = {}, pike = nil, shot = nil }
   local menu = c3.own.menu(host.id)
   for _, entry in (if menu then menu.options else {}) :: { ObjectOption } do
      local name = entry.definition
      if name and open_entry(entry) then
         world.learn(name)
         shelf.open[name] = true
         local kind = world.role_of(name)
         if kind == pike_role then
            shelf.pike = shelf.pike or name
         elseif kind == shot_role and name ~= own then
            shelf.shot = shelf.shot or name
         end
      end
   end
   shelves[host.id] = shelf
   return shelf
end

-- Each hall trains for a while what the foot is furthest short of.
local function halls(scarce: boolean)
   local ROLE = world.ROLE
   local hosts = world.standing(ROLE.barracks18)
   if #hosts == 0 then
      return
   end
   local own = own_kind(ROLE.barracks18)
   local target = counters.mix().pike
   local have: { [string]: number } = {}
   for _, host in hosts do
      local shelf = shelf_of(host, ROLE.pikeman18, ROLE.musketeer18, own)
      local pike, shot = shelf.pike, shelf.shot
      local mine = if own and shelf.open[own] then own else nil
      local share: { [string]: number } = {}
      local rest = if mine then 1 - OWN_SHARE else 1
      if pike and (shot or mine or not counters.late()) then
         share[pike] = rest * target
      end
      -- The new pikemen take no iron: where it is short they are the line.
      if shot and not (scarce and pike) then
         share[shot] = rest * (1 - target)
      end
      if mine then
         share[mine] = OWN_SHARE
      end
      local total = 0
      for name in share do
         have[name] = have[name] or strength_of(name)
         total += have[name]
      end
      local one = runs[host.id]
      if
         not one
         or one.until_at <= world.seconds
         or one.scarce ~= scarce
         or share[one.product] == nil
      then
         local best: string?, short = nil, -math.huge
         for name, part in share do
            local lacks = part * (total + 40) - have[name]
            if lacks > short then
               best, short = name, lacks
            end
         end
         if best == nil then
            runs[host.id] = nil
            line(ROLE.barracks18, nil, host)
            continue
         end
         one = { product = best, until_at = world.seconds + RUN_SECONDS + host.id % 11, scarce = scarce }
         runs[host.id] = one
      end
      local fact = world.fact_of(one.product)
      if fact then
         local made = RUN_SECONDS / math.max(1, fact.build_seconds)
         have[one.product] += made
      end
      line(ROLE.barracks18, one.product, host)
   end
end

-- The barracks of the first century: pikemen until the tenth minute, then
-- musketeers, and of the pikemen only the few that guard the mines and the
-- town. A nation's own foot takes its share of the last barracks.
local SHOT_MINUTE = 10
local GUARD_PIKES = 72
local GUARD_SHARE = 0.1

local function old_barracks(scarce: boolean)
   local ROLE = world.ROLE
   local hosts = world.standing(ROLE.barracks)
   if #hosts == 0 then
      return
   end
   local late = world.minutes >= SHOT_MINUTE
   local own = if late then own_kind(ROLE.barracks) else nil
   local soldiers = #world.soldiers
   for index, host in hosts do
      local shelf = shelf_of(host, ROLE.pikeman, ROLE.musketeer, nil)
      local pike, musket = shelf.pike, shelf.shot
      local one = runs[host.id]
      if
         not one
         or one.until_at <= world.seconds
         or one.scarce ~= scarce
         or not shelf.open[one.product]
         or counters.late() and one.product == pike
      then
         local product: string?
         if not late then
            product = if scarce then musket or pike else pike or musket
         elseif
            index == 1
            and pike
            and not scarce
            and not counters.late()
            and strength_of(pike) < math.max(GUARD_PIKES, soldiers * GUARD_SHARE)
         then
            product = pike
         elseif own and shelf.open[own] and index > 1 and index == #hosts and strength_of(own) < soldiers * OWN_SHARE then
            product = own
         else
            product = musket or if counters.late() then nil else pike
         end
         if product == nil then
            runs[host.id] = nil
            line(ROLE.barracks, nil, host)
            continue
         end
         one = { product = product, until_at = world.seconds + RUN_SECONDS + host.id % 11, scarce = scarce }
         runs[host.id] = one
      end
      line(ROLE.barracks, one.product, host)
   end
end

-- Whether the town trains peasants it is short of.
function lines.short(): boolean
   return growing.on
end

function lines.peasants()
   local food = world.stock[Enums.ResourceKind.Food] or 0
   if food < COUNTED_FOOD then
      counted = true
   elseif food >= ENDLESS_AGAIN then
      counted = false
   end
   if not counted then
      plan.take { { kind = Enums.ResourceKind.Food, amount = ENDLESS_FOOD } }
   end
   local housed = world.built(world.ROLE.center) > 0 and world.economy.housing > 0
   local room = math.min(if housed then world.economy.housing else math.huge, opening.limit)
      - world.economy.population
   local working = #world.peasants + world.miners
   local workforce = levels.peasants
   if levels.late_share > 0 and room > PEASANT_ROOM and build.mature_economy() then
      local own, threat = intel.forces(world.home, 60)
      if own >= threat then
         -- A secure town can keep opening fields and deposits even when
         -- its army just took losses. Leave the army its share of the limit.
         workforce = math.max(workforce, opening.limit * levels.late_share)
      end
   end
   local goal =
      math.min(workforce, WORKFORCE_START + WORKFORCE_A_MINUTE * levels.workforce * world.minutes)
   local short = math.ceil(goal) - working
   switch.step(growing, short >= PEASANTS_SHORT, short <= 0, GROWING)
   local most = opening.limit - math.min(levels.peasants, opening.limit * PEASANT_SHARE)
   crowded = room <= PEASANT_ROOM or world.economy.population - working >= most
   if room > PEASANT_ROOM then
      world.full_since = nil
   elseif world.full_since == nil then
      world.full_since = world.seconds
   end
   local center, peasant = world.ROLE.center, world.ROLE.peasant
   local definition = world.of_role[peasant]
   local fact = world.fact_of(definition)
   local centers = world.standing(center)
   local queued = 0
   if definition then
      for _, host in centers do
         local orders = world.ordered[host.id]
         if orders then
            queued += orders[definition] or 0
         end
      end
   end
   local cycles = recruit_cycles(fact)
   local missing = short - queued
   -- Close to the target, order only the workers still missing after the
   -- paid queue. Several endless queues could finish before the next think.
   if not growing.on or counted or missing <= #centers * cycles then
      run(center, nil)
      if growing.on and missing > 0 then
         train(center, peasant, math.min(missing, #centers))
      end
   else
      run(center, peasant)
   end
end

-- Keep the early screen together before filling the counter mix. On a
-- low start musketeers can keep a line running while the smith and town
-- have left too little iron for pikemen.
function lines.troops()
   local ROLE = world.ROLE
   local iron = world.stock[Enums.ResourceKind.Iron] or 0
   if iron < IRON_SHORT then
      shot = true
   elseif iron >= IRON_AGAIN then
      shot = false
   end
   halls(shot)
   old_barracks(opening.low and shot)
end

-- Mercenaries at the diplomatic centre: hired while more gold is left than
-- the starting plan's reserve, the cheap foot by default: nothing else
-- brings as much force for its gold and its pay. The centre hires one at a
-- time, so once the gold piles up its seconds are what is scarce: then it
-- hires the mercenary that brings clearly more force a second, when the
-- spare gold pays for a while of it. Gold left lying for a barracks that
-- costs twenty-five times the first is an army that is not there.
local function offered(): { Hired }
   local known = hired
   if known then
      return known
   end
   local host = world.standing(world.ROLE.diplomacy)[1]
   local menu = host and c3.own.menu(host.id)
   if menu == nil then
      return {}
   end
   local found: { Hired } = {}
   hired = found
   for _, entry in menu.options do
      world.learn(entry and entry.definition)
   end
   for _, entry in menu.options do
      local fact = entry and world.fact_of(entry.definition)
      local cost = fact and fact.base_costs[1]
      if
         entry
         and entry.definition
         and fact
         and fact.mercenary
         and fact.armed
         and cost
         and fact.build_seconds > 0
      then
         table.insert(found, {
            definition = entry.definition,
            worth = math.max(1, fact.ai_force) / fact.build_seconds,
            gold = cost.amount,
            horse = fact.usage == Enums.ObjectUsage.FastHorse,
         })
      end
   end
   return found
end

function lines.settle()
   left = plan.budget[Enums.ResourceKind.Gold] or 0
   for id in runs do
      if not world.by_id[id] then
         runs[id] = nil
      end
   end
   for id in shelves do
      if not world.by_id[id] then
         shelves[id] = nil
      end
   end
   for id in asked do
      if not world.by_id[id] then
         asked[id] = nil
      end
   end
end

-- What a mercenary is worth beside a barracks' foot of one: measured in
-- duels of sixty against sixty with the foot, the shot and the dragoons
-- of both schools. The cheapest foot loses to all of them; the swordsman
-- beats the shot for twelve gold, and the hired rider beats everything
-- on foot.
local HIRED_VALUE: { [string]: number } = {
   lightinfantrydip = 0.45,
   roundshierdip = 1.05,
   archerdip = 0.2,
   grenadierdip = 0.5,
   cossacksichdip = 2.4,
   dragoon18dip = 1.7,
   dragoondip = 1.5,
}
-- The centre hires the strongest a second it can go on paying for so many
-- seconds. While the gold is short that is the cheapest foot, which
-- brings as much for its gold and takes next to no pay.
local HIRED_HORIZON = 90
-- A centre trains one at a time: it is kept this many seconds of work
-- past the next think.
local HIRED_SPARE = 1.5

local function short_name(definition: string): string
   return string.match(definition, "([^/]+)$") or definition
end

-- Hires at every centre the mercenary that brings the most a second among
-- those the spare gold pays a run of.
local function hire(spare: number)
   local hosts = world.standing(world.ROLE.diplomacy)
   if #hosts == 0 then
      return
   end
   local best: Hired?, most = nil, 0
   for _, one in offered() do
      local short = short_name(one.definition)
      local value = HIRED_VALUE[short]
      local fact = world.fact_of(one.definition)
      if not value or not fact then
         continue
      end
      local taken = one.gold * #hosts * HIRED_HORIZON / math.max(0.1, fact.build_seconds)
      if spare < taken then
         continue
      end
      local worth = value / math.max(0.1, fact.build_seconds)
      if worth > most then
         best, most = one, worth
      end
   end
   if not best then
      train(world.ROLE.diplomacy, world.ROLE.mercenary, levels.mercenaries)
      return
   end
   local fact = world.fact_of(best.definition) :: world.Fact
   local ahead =
      math.ceil((world.turn_seconds * levels.stride + HIRED_SPARE) / math.max(0.1, fact.build_seconds))
   train(world.ROLE.diplomacy, best.definition, #hosts * math.max(QUEUED, ahead), nil, ahead)
end

-- Light infantry and roundshiers are hired together: one for one while
-- there is gold, and while it is short a roundshier to every four, for he
-- costs three times as much. One for one on a poor stock the town had 160
-- soldiers against 240, and lost to them.
local PAIR_GOLD = 3000
local PAIR_SHORT = 4
local PAIR = { "lightinfantrydip", "roundshierdip" }

local function found_light(found: { Hired }): string
   for _, one in found do
      if short_name(one.definition) == PAIR[1] then
         return one.definition
      end
   end
   return found[1].definition
end

local function hire_pair(spare: number): boolean
   local hosts = world.standing(world.ROLE.diplomacy)
   local found: { Hired } = {}
   local seconds, gold = 0, 0
   for _, one in offered() do
      if table.find(PAIR, short_name(one.definition)) then
         local fact = world.fact_of(one.definition)
         found[#found + 1] = one
         seconds += if fact then fact.build_seconds else 1
         gold += one.gold
      end
   end
   if #hosts == 0 or #found == 0 then
      return false
   end
   local ahead = math.ceil((world.turn_seconds * levels.stride + HIRED_SPARE) / math.max(0.1, seconds))
   local each = math.max(2, ahead)
   while each > 1 and gold * each * #hosts > spare do
      each -= 1
   end
   local short = #found > 1 and spare < PAIR_GOLD
   for _, one in found do
      local want = each
      if short then
         -- One roundshier, once the light foot is so many ahead of him.
         want = if short_name(one.definition) == PAIR[1]
            then math.max(PAIR_SHORT, ahead * 2)
            elseif strength_of(one.definition) * PAIR_SHORT
               < strength_of(found_light(found)) then 1
            else 0
      end
      for _, host in hosts do
         local items = world.ordered[host.id]
         local queued = items and items[one.definition] or 0
         if queued < want then
            train(world.ROLE.diplomacy, one.definition, want - queued, host, want)
         end
      end
   end
   return true
end

function lines.mercenaries()
   if crowded then
      return
   end
   local spare = (plan.budget[Enums.ResourceKind.Gold] or 0) - opening.plan.mercenary_gold
   if levels.mercenaries == 0 or spare <= 0 then
      return
   end
   -- The cheap foot is hired before anything: the centre hires one at a
   -- time, so it takes a trickle of gold, and for that gold nothing brings
   -- as much. A dearer mercenary leaves the research that waits its gold
   -- (economy/research.luau): it is what emptied the stock.
   if not opening.muster or world.seconds >= strategy.peace_end then
      spare -= research.gold
   end
   if hire_pair(spare) then
      return
   end
   if levels.late_share > 0 then
      hire(spare)
      return
   end
   local free = math.min(spare, left - opening.plan.mercenary_gold)
   local cheap = world.fact_of(world.of_role[world.ROLE.mercenary])
   local best: string?, most =
      nil,
      HIRED_WORTH * (if cheap and cheap.build_seconds > 0
         then math.max(1, cheap.ai_force) / cheap.build_seconds
         else 0)
   for _, one in offered() do
      if
         not one.horse
         and (one.gold * HIRED_AHEAD <= free or one.gold * HIRED_BANKED <= spare)
         and one.worth > most
      then
         best, most = one.definition, one.worth
      end
   end
   train(world.ROLE.diplomacy, best or world.ROLE.mercenary, levels.mercenaries)
end

-- The fast horse the riders are short of (war/strategy.luau), hired before the
-- foot: a troop that rides in the first minutes finds peasants unguarded.
function lines.raiders()
   if crowded then
      return
   end
   -- One hired rider costs fifteen light foot: on a short stock the raid
   -- waits, and the town keeps the army it can pay.
   if strategy.short <= 0 or (plan.budget[Enums.ResourceKind.Gold] or 0) < PAIR_GOLD then
      return
   end
   for _, one in offered() do
      if one.horse then
         train(world.ROLE.diplomacy, one.definition, math.min(strategy.short, QUEUED))
         return
      end
   end
end

-- Horse at the stables: of what a stable trains now, the horse that brings
-- the most strength a second, as the fights measure it (war/intel.luau),
-- for no pay in gold: where a stable trains dragoons, they are worth
-- several reiters each and are paid in food. A horse reaches the army in
-- half a foot soldier's time.
function lines.cavalry()
   local stables = world.standing(world.ROLE.stable)
   if #stables == 0 then
      return
   end
   if world.seconds - horse_looked >= HORSE_SECONDS then
      horse_looked = world.seconds
      local menu = c3.own.menu(stables[1].id)
      local best: string?, most = nil, 0
      -- A stable trains shooters on horse wherever it has any.
      local shooter: string?, sharpest = nil, 0
      if menu then
         for _, entry in menu.options do
            world.learn(entry and entry.definition)
         end
         for _, entry in menu.options do
            local fact = entry and world.fact_of(entry.definition)
            local open = entry
               and (
                  entry.access == Enums.EconomyBlockReason.None
                  or entry.access == Enums.EconomyBlockReason.InsufficientResources
               )
            local paid = false
            local upkeep: { Cost } = if fact then fact.upkeep else {}
            for _, cost in upkeep do
               paid = paid or cost.kind == Enums.ResourceKind.Gold
            end
            if
               entry
               and entry.definition
               and fact
               and open
               and fact.armed
               and not paid
               and fact.build_seconds > 0
            then
               local worth = intel.force_of(fact) / fact.build_seconds
               if fact.attack_range < 8 then
                  worth *= 1 + counters.mix().cavalry
               elseif worth > sharpest then
                  shooter, sharpest = entry.definition, worth
               end
               if worth > most then
                  best, most = entry.definition, worth
               end
            end
         end
      end
      best = shooter or best
      -- The dragoons of the new century are the horse once it has come.
      if menu then
         for _, entry in menu.options do
            if
               entry
               and entry.definition
               and open_entry(entry)
               and world.role_of(entry.definition) == world.ROLE.dragoon18
            then
               best = entry.definition
            end
         end
      end
      if best ~= horse then
         c3.report("horse", { kind = best or "" })
      end
      horse = best
   end
   line(world.ROLE.stable, horse)
end

-- A new squad needs one of each required role. A surviving drummer or
-- an officer already training can serve the next squad.
function lines.officers()
   if crowded or world.seconds - officer_ordered < OFFICER_SECONDS then
      return
   end
   if not squads.needs_officer and not squads.needs_drummer then
      return
   end
   local officer = world.of_role[world.ROLE.officer]
   local recruitment = world.recruitment(officer)
   if not officer or not recruitment then
      return
   end
   if squads.needs_officer and c3.own.count(officer).queued == 0 then
      if train(world.ROLE.barracks, officer, 1) == 0 then
         return
      end
      officer_ordered = world.seconds
   end
   local drummer = recruitment.drummer
   if squads.needs_drummer and drummer and c3.own.count(drummer).queued == 0 then
      if train(world.ROLE.barracks, drummer, 1) > 0 then
         officer_ordered = world.seconds
      end
   end
end

-- A gun fighting on the receiving island cannot serve the home army.
local function deployed_guns(): number
   local across = 0
   if sea.cut then
      for _, gun in world.guns do
         local land = world.landmass(gun)
         if land > 0 and land ~= sea.landmass then
            across += 1
         end
      end
   end
   return math.min(across, levels.guns)
end

-- Where resources are millions, the army keeps so many times the level's guns.
local RICH_GUNS = 3

-- Returns whether the expedition needs another depot to field its guns.
function lines.guns(): boolean
   if crowded then
      return false
   end
   local cannon = world.of_role[world.ROLE.cannon]
   local fact = world.fact_of(cannon)
   local depot = world.standing(world.ROLE.depot)[1]
   if not fact or not depot or world.seconds - gun_ordered < fact.build_seconds + GUN_SECONDS then
      return false
   end
   local rich = opening.name == "millions"
   -- Where resources are millions a town falls to guns (war/siege): half
   -- of them mortars, which outrange its fire further still.
   local most = if rich then levels.guns * RICH_GUNS else levels.guns
   local battery = if siege.needs_guns then 0.5 else counters.mix().guns
   most += math.round(levels.guns * battery)
   local deployed = deployed_guns()
   if deployed > 0 then
      -- Count guns aboard the relief ferries as well as those on land.
      local guns = c3.own.objects { class = Enums.BotObjectClass.Artillery }
      if guns.count >= most + deployed then
         return false
      end
      local menu = c3.own.menu(depot.id)
      if menu then
         for _, entry in menu.options do
            if
               entry.definition == cannon
               and entry.access == Enums.EconomyBlockReason.ArtilleryLimit
            then
               return #world.unfinished(world.ROLE.depot) == 0
                  and world.built(world.ROLE.port) >= ships.port_target()
            end
         end
      end
   elseif #world.guns >= most then
      return false
   end
   local piece = world.ROLE.cannon
   local mortar = world.of_role[world.ROLE.mortar]
   if (rich or battery >= 0.25) and mortar and c3.own.count(mortar).completed * 2 < #world.guns then
      piece = world.ROLE.mortar
   end
   if train(world.ROLE.depot, piece, 1) > 0 then
      gun_ordered = world.seconds
   end
   return false
end

return lines
