--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The market. The starting plan's trades come first, once: the starting
-- stock nobody spends early pays for the town. After them food is the
-- currency: what a production line, a building or a research could not pay
-- this think is bought with the plentiful one of food, wood and stone, an
-- empty larder is filled from the gold, and gold is kept for the
-- mercenaries, who leave when they are not paid. The lines train before
-- the market trades, and it sells only what they left over a stock kept
-- for their next round. What is over that again goes to what the stock is
-- shortest of, which is the gold the diplomatic centre hires with: food
-- that lies in the larder is an army that is not there. The table is one
-- for every player, so a rate others have sold down is waited out.
local Enums = require "@lib/enums"
local Resource = Enums.ResourceKind
local levels = require "@pkg/levels"
local world = require "@pkg/world"
local treasury = require "@pkg/economy/treasury"
local plan = require "@pkg/plan"
local opening = require "@pkg/opening"
local intel = require "@pkg/war/intel"

local market = {}

-- What may be sold and the stock each keeps, the most one trade sells, and
-- the seconds between trades: every trade worsens the price. Wood and stone
-- are what the town is built of: only a stock no town needs is sold.
local SOLD: { C3ResourceKind } = { Resource.Food, Resource.Wood, Resource.Stone }
local FLOOR: { [C3ResourceKind]: number } = {
   [Resource.Food] = 2500,
   [Resource.Wood] = 8000,
   [Resource.Stone] = 8000,
   [Resource.Iron] = 200000,
   [Resource.Coal] = 200000,
}
-- Where resources are millions the food runs out first while the iron and
-- coal lie in heaps no army spends: what is over their floors is sold too.
local SOLD_RICH: { C3ResourceKind } =
   { Resource.Food, Resource.Wood, Resource.Stone, Resource.Iron, Resource.Coal }
-- The food kept is no more than this share of the food the seat started
-- with: a low start never has the high one's spare, and a floor over its
-- whole stock sells nothing.
local FLOOR_SHARE = 0.5
-- A low start keeps a smaller gold reserve until its diplomatic centre opens.
local LOW_START = 3000
local GOLD_FLOOR = 800
-- The share of the rate first seen under which nothing is sold but for
-- hunger and pay: the rates come back by themselves in under a minute.
local PRICE_FLOOR = 0.8
local LOT = 4000
-- The needs one market think buys, and how much over the market's rate a
-- purchase sells for: the rate worsens while it trades.
local TRADES = 3
local MARGIN = 1.2
-- Upkeep and new production can spend gold before the next think can use
-- a trade's proceeds. Keep this much of the full price above the target.
local PROJECT_HEADROOM = 0.15
-- Food under which gold buys food (over the stock under which an endless
-- order waits, economy/lines.luau), the gold that keeps and the most gold
-- one such trade sells; and the food over which food buys the gold the
-- starting plan keeps for the mercenaries.
local HUNGER = 800
local GOLD_KEPT = 1200
local GOLD_LOT = 1000
local FOOD_KEPT = 2500
-- Food is not banked: over this much, after what is lacking was bought, a
-- share of the rest is sold for what the stock has least of against what
-- it wants of each.
local BANK = 4500
local BANK_SHARE = 0.5
local WANTED: { [C3ResourceKind]: number } = { [Resource.Gold] = 6000, [Resource.Iron] = 3000 }
-- What the town keeps of its building materials while they pay for the
-- century's advance.
local ADVANCE_KEPT: { [C3ResourceKind]: number } =
   { [Resource.Wood] = 2500, [Resource.Stone] = 1500 }
-- A trade is paid in full at the rate it finds, and only then the rate
-- falls: what lies over is sold rarely, all at once, and only at a rate
-- this near the first. The materials keep this much in stock, and the
-- gold and iron wanted grow by this share of what the bank is worth.
local BULK_FLOOR = 0.92
local BULK_MINUTE = 7
local BULK_KEPT: { [C3ResourceKind]: number } =
   { [Resource.Food] = 6000, [Resource.Wood] = 7000, [Resource.Stone] = 5000 }
local BULK_LOT = 3000
local MUSTER_GOLD = 30000
local MUSTER_KEPT = {
   [Resource.Food] = 3500,
   [Resource.Wood] = 3500,
   [Resource.Stone] = 1500,
}
local MUSTER_LOT = 1000
local MUSTER_FLOOR = 0.8
local MUSTER_SECONDS = 420
local BULK_WANTED: { [C3ResourceKind]: number } =
   { [Resource.Gold] = 9000, [Resource.Iron] = 3500, [Resource.Coal] = 2500 }
-- The kinds by name, for the report of a trade.
local NAME = {
   [Resource.Food] = "food",
   [Resource.Wood] = "wood",
   [Resource.Stone] = "stone",
   [Resource.Gold] = "gold",
   [Resource.Iron] = "iron",
   [Resource.Coal] = "coal",
}

-- Over this much food in stock there is more than the town ever eats: the
-- more of it, the lower the rate it is sold at and the more gold is kept
-- for the army's upgrades; to this share of a rate and this much gold.
local GLUT = 12000
local GLUT_FLOOR = 0.35
local GLUT_GOLD = 40000
local function glut(): number
   return math.max(1, (world.stock[Resource.Food] or 0) / GLUT)
end

local personality = require "@pkg/strategy/personality"
local traded, supplied = -math.huge, -math.huge
local function reviewing(): boolean
   return world.seconds - traded >= personality.interval("market", levels.trade_seconds, traded)
end
local opened = false
local investment: { sales: { Cost }, buy: C3ResourceKind, goal: string }?
-- The rates as first seen: what one of a resource sells for and costs.
local par_sell: { number }, par_buy: { number } = {}, {}
export type Saved = {
   opened: boolean,
   sell: { number },
   buy: { number },
   traded: number?,
   supplied: number?,
}

function market.skip_opening()
   opened = world.standing(world.ROLE.market)[1] ~= nil
end

function market.save(): Saved
   return {
      opened = opened,
      sell = par_sell,
      buy = par_buy,
      traded = if traded > -math.huge then traded else nil,
      supplied = if supplied > -math.huge then supplied else nil,
   }
end

function market.load(state: Saved)
   opened, par_sell, par_buy = state.opened, state.sell, state.buy
   traded = state.traded or -math.huge
   supplied = state.supplied or -math.huge
end

-- Whether selling one resource for another still gives the floor's share
-- of what it gave at first.
local function fair(sold: C3ResourceKind, bought: C3ResourceKind, floor: number?): boolean
   local s, b = (sold :: any) + 1, (bought :: any) + 1
   local was = (par_sell[s] or 0) / math.max(1e-9, par_buy[b] or 0)
   local now = (world.economy.sell[s] or 0) / math.max(1e-9, world.economy.buy[b] or 0)
   local least = floor or PRICE_FLOOR
   if sold == Resource.Food then
      least *= math.max(GLUT_FLOOR, 1 / glut())
   end
   return now >= was * least
end

local sold: { [C3ResourceKind]: number } = {}
local function trade(
   host: number,
   sell: C3ResourceKind,
   buy: C3ResourceKind,
   amount: number,
   goal: string,
   reserved: number?
): number
   local available =
      math.min(treasury.available(sell), math.max(0, (plan.budget[sell] or 0) + (reserved or 0)))
   amount = math.floor(math.min(amount, available - (sold[sell] or 0)))
   if amount < 1 then
      return 0
   end
   sold[sell] = (sold[sell] or 0) + amount
   c3.command.market_trade { market_id = host, sell = sell, buy = buy, amount = amount }
   -- Emergency supply can run between reviews. It must not move the
   -- next opportunity to pay the mercenaries.
   if goal == "ammunition" then
      supplied = world.seconds
   else
      traded = world.seconds
   end
   c3.report("trade", { sell = NAME[sell], buy = NAME[buy], amount = amount, goal = goal })
   return amount
end

-- Quote the whole purchase before reserving sales. Other inputs to the
-- same project and the town's working stocks must survive the exchange.
local function fund(
   costs: { Cost },
   times: number,
   floor: number,
   wanted: C3ResourceKind,
   goal: string?
): boolean
   if
      levels.market == "emergency"
      or not opened
      or investment
      or world.built(world.ROLE.market) == 0
   then
      return false
   end
   if goal and (not reviewing() or (world.stock[Resource.Gold] or 0) < floor) then
      return false
   end
   local prices: { [C3ResourceKind]: number } = {}
   for _, item in costs do
      prices[item.kind] = item.amount * times
      if item.kind ~= wanted and prices[item.kind] > (plan.budget[item.kind] or 0) then
         return false
      end
   end
   local price = prices[wanted] or 0
   local missing = price
      + (if wanted == Resource.Gold then floor else 0)
      - (plan.budget[wanted] or 0)
   if missing <= 0 then
      return false
   end
   local buy = world.economy.buy[(wanted :: any) + 1] or 0
   if buy <= 0 then
      return false
   end
   local required = math.ceil(missing + price * PROJECT_HEADROOM)
   local quotes: { { material: C3ResourceKind, spare: number, rate: number, proceeds: number } } =
      {}
   for _, material in { Resource.Wood, Resource.Stone } do
      if material == wanted then
         continue
      end
      local rate = (world.economy.sell[(material :: any) + 1] or 0) / buy
      local spare =
         math.floor((plan.budget[material] or 0) - (prices[material] or 0) - FLOOR[material])
      local proceeds = math.floor(spare * rate)
      if
         rate > 0
         and proceeds > 0
         and fair(material, wanted)
         and (opening.apart or proceeds >= required)
      then
         quotes[#quotes + 1] =
            { material = material, spare = spare, rate = rate, proceeds = proceeds }
      end
   end
   -- Prefer a single sale. An island producing both materials can cover a
   -- deep mine from their combined surplus when neither pays for it alone.
   table.sort(quotes, function(a, b): boolean
      if (a.proceeds >= required) ~= (b.proceeds >= required) then
         return a.proceeds >= required
      end
      return a.rate > b.rate
   end)
   local remaining = required
   local sales: { Cost } = {}
   for _, quote in quotes do
      local amount = math.min(quote.spare, math.ceil(remaining / quote.rate))
      sales[#sales + 1] = { kind = quote.material, amount = amount }
      remaining -= math.floor(amount * quote.rate)
      if remaining <= 0 then
         break
      end
   end
   if remaining > 0 then
      return false
   end
   if goal then
      investment = { sales = sales, buy = wanted, goal = goal }
      plan.take(sales)
   end
   return true
end

function market.fund_gold(costs: { Cost }, times: number, floor: number, goal: string?): boolean
   return fund(costs, times, floor, Resource.Gold, goal)
end

-- The gold the food the town has too much of would sell for, with a part
-- left off, as the rate falls while it is sold. What it still needs for
-- soldiers and buildings is no surplus: a bot that sold it for upgrades
-- met the first war with fewer barracks and lost it.
local SURPLUS_SHARE = 0.5
local SURPLUS_FLOOR = 0.6
local SURPLUS_FOOD = 20000
function market.surplus_gold(): number
   local price = world.economy.buy[(Resource.Gold :: any) + 1] or 0
   if levels.market ~= "full" or not opened or price <= 0 or world.built(world.ROLE.market) == 0 then
      return 0
   end
   local over = (plan.budget[Resource.Food] or 0) - SURPLUS_FOOD
   if over <= 0 or not fair(Resource.Food, Resource.Gold, SURPLUS_FLOOR) then
      return 0
   end
   return over * (world.economy.sell[(Resource.Food :: any) + 1] or 0) / price * SURPLUS_SHARE
end

-- A century advance can be short of both metals. Cover one gap per
-- review without selling the gold needed for the advance or for wages.
function market.fund_advance(costs: { Cost })
   if
      levels.market ~= "full"
      or not opened
      or investment
      or not reviewing()
      or world.built(world.ROLE.market) == 0
   then
      return
   end
   -- What each stock has over the price and what the town keeps of it.
   local spare: { [C3ResourceKind]: number } = {}
   for kind, kept in ADVANCE_KEPT do
      spare[kind] = (plan.budget[kind] or 0) - kept
   end
   spare[Resource.Gold] = (plan.budget[Resource.Gold] or 0)
      - math.max(GOLD_KEPT, opening.plan.mercenary_gold)
   local gaps: { [C3ResourceKind]: number } = {}
   for _, cost in costs do
      if spare[cost.kind] then
         spare[cost.kind] -= cost.amount
      end
      local gap = cost.amount
         - (plan.budget[cost.kind] or 0)
         - treasury.forecast(cost.kind, levels.trade_seconds)
      if gap > 0 then
         gaps[cost.kind] = gap
      end
   end
   -- The gap worth the most is bought with the stock that raises the
   -- most: food the advance still lacks is worth its wood and stone.
   local wanted: C3ResourceKind?, source: C3ResourceKind?, value, raised = nil, nil, 0, 0
   for kind, gap in gaps do
      local price = gap * (world.economy.buy[(kind :: any) + 1] or 0)
      if price <= value then
         continue
      end
      for from, over in spare do
         local worth = over * (world.economy.sell[(from :: any) + 1] or 0)
         if from ~= kind and over >= 1 and worth > raised and fair(from, kind) then
            wanted, source, value, raised = kind, from, price, worth
         end
      end
   end
   local rate = source and world.economy.sell[(source :: any) + 1] or 0
   if not wanted or not source or rate <= 0 then
      return
   end
   local sales = {
      {
         kind = source,
         amount = math.min(math.floor(spare[source]), math.ceil(value / rate * MARGIN)),
      },
   }
   investment = { sales = sales, buy = wanted, goal = "century" }
   plan.take(sales)
end

-- What the town keeps of each while it swaps the rest for an upgrade of
-- the army, and the share of the first rate under which it sells nothing.
local ARMS_KEPT: { [C3ResourceKind]: number } = {
   [Resource.Food] = 4000,
   [Resource.Wood] = 3000,
   [Resource.Stone] = 2000,
   [Resource.Gold] = 1200,
   [Resource.Iron] = 1000,
   [Resource.Coal] = 800,
}
local ARMS_FLOOR = 0.6
local ARMS_MARGIN = 1.06
type Swap = { from: C3ResourceKind, to: C3ResourceKind, amount: number }
local swaps: { Swap } = {}
local swap_goal = ""

local function rate(list: { number }, kind: C3ResourceKind): number
   return list[(kind :: any) + 1] or 0
end

-- What the upgrade costs the town: what lies over at what it would sell
-- for, the rest at what it must be bought for.
function market.effort(costs: { Cost }): number
   local sum = 0
   for _, cost in costs do
      local over = math.max(0, (plan.budget[cost.kind] or 0) - (ARMS_KEPT[cost.kind] or 0))
      local own = math.min(over, cost.amount)
      sum += own * rate(world.economy.sell, cost.kind)
         + (cost.amount - own) * rate(world.economy.buy, cost.kind)
   end
   return sum
end

-- Swaps all that lies over for what an upgrade lacks, of every kind at
-- once. Returns the share of the lack that what lies over can pay.
function market.fund_arms(costs: { Cost }, goal: string): number
   if
      levels.market == "emergency"
      or not opened
      or investment
      or #swaps > 0
      or world.built(world.ROLE.market) == 0
   then
      return 0
   end
   local need: { [C3ResourceKind]: number } = {}
   for _, cost in costs do
      need[cost.kind] = cost.amount
   end
   local gaps: { { kind: C3ResourceKind, amount: number } } = {}
   local owed = 0
   for _, cost in costs do
      local gap = cost.amount + (if cost.kind == Resource.Gold then ARMS_KEPT[cost.kind] else 0)
         - math.max(0, plan.budget[cost.kind] or 0)
      if gap > 0 then
         gaps[#gaps + 1] = { kind = cost.kind, amount = gap }
         owed += gap * rate(world.economy.buy, cost.kind)
      end
   end
   if owed <= 0 then
      return 1
   end
   local spare: { { kind: C3ResourceKind, amount: number, worth: number } } = {}
   local wealth = 0
   for kind, kept in ARMS_KEPT do
      local over = math.min(plan.budget[kind] or 0, -treasury.shortfall(kind, 30)) - kept - (need[kind] or 0)
      if kind ~= Resource.Gold and over >= 100 and fair(kind, gaps[1].kind, ARMS_FLOOR) then
         local worth = over * rate(world.economy.sell, kind)
         spare[#spare + 1] = { kind = kind, amount = over, worth = worth }
         wealth += worth
      end
   end
   local share = wealth / (owed * ARMS_MARGIN)
   if share < 1 or not reviewing() then
      return math.min(share, 0.99)
   end
   table.sort(spare, function(a, b): boolean
      return a.worth > b.worth
   end)
   swap_goal = goal
   local at = 1
   for _, gap in gaps do
      local left = gap.amount * rate(world.economy.buy, gap.kind) * ARMS_MARGIN
      while left > 0 and spare[at] do
         local one = spare[at]
         local sell = rate(world.economy.sell, one.kind)
         local amount = math.min(math.ceil(left / sell), math.floor(one.amount))
         if amount >= 1 then
            swaps[#swaps + 1] = { from = one.kind, to = gap.kind, amount = amount }
            plan.take { { kind = one.kind, amount = amount } }
            one.amount -= amount
            left -= amount * sell
         end
         if one.amount < 1 then
            at += 1
         end
      end
   end
   return 1
end

function market.fund_building(costs: { Cost }, times: number, floor: number, goal: string?): boolean
   for _, item in costs do
      if
         (item.kind == Resource.Wood or item.kind == Resource.Stone)
         and item.amount * times > (plan.budget[item.kind] or 0)
      then
         return fund(costs, times, floor, item.kind, goal)
      end
   end
   return market.fund_gold(costs, times, floor, goal)
end

-- A town without a centre buys what its next one lacks with whatever the
-- stock holds: no floor, price or review holds a trade back, for nothing
-- else it could spend on can be built or trained before the centre stands.
local REFOUND_SECONDS = 4
local REFOUND_FOOD = 500
local refounded = -math.huge
function market.refound(costs: { Cost })
   local host = world.standing(world.ROLE.market)[1]
   if host == nil or world.seconds - refounded < REFOUND_SECONDS then
      return
   end
   local need: { [C3ResourceKind]: number } = { [Resource.Food] = REFOUND_FOOD }
   for _, cost in costs do
      need[cost.kind] = (need[cost.kind] or 0) + cost.amount
   end
   for _, cost in costs do
      local missing = cost.amount - (world.stock[cost.kind] or 0)
      local buy = world.economy.buy[(cost.kind :: any) + 1] or 0
      if missing <= 0 or buy <= 0 then
         continue
      end
      local best: C3ResourceKind?, worth, spare = nil, 0, 0
      for kind, amount in world.stock do
         local over = amount - (need[kind] or 0)
         local value = over * (world.economy.sell[(kind :: any) + 1] or 0)
         if kind ~= cost.kind and over >= 1 and value > worth then
            best, worth, spare = kind, value, over
         end
      end
      if best then
         local rate = world.economy.sell[(best :: any) + 1] or 0
         local amount = math.floor(math.min(spare, math.ceil(missing * buy / rate * MARGIN)))
         refounded = world.seconds
         c3.command.market_trade {
            market_id = host.id,
            sell = best,
            buy = cost.kind,
            amount = amount,
         }
         c3.report("trade", {
            sell = NAME[best],
            buy = NAME[cost.kind],
            amount = amount,
            goal = "refound",
         })
         return
      end
   end
end

local function supply_front(host: number, food: number): boolean
   if world.economy.peace or food <= FOOD_KEPT then
      return false
   end
   if
      world.seconds - supplied < personality.interval("ammunition", levels.trade_seconds, supplied)
   then
      return false
   end
   local rate = world.economy.sell[(Resource.Food :: any) + 1] or 0
   if rate <= 0 then
      return false
   end
   local coal, iron = intel.front_ammunition()
   -- Buy the missing part of one volley. When both metals are short they share the food.
   local function price(kind: C3ResourceKind, needed: number): number
      local missing = math.max(0, needed - (world.stock[kind] or 0))
      return missing * (world.economy.buy[(kind :: any) + 1] or 0) / rate * MARGIN
   end
   local coal_food, iron_food = price(Resource.Coal, coal), price(Resource.Iron, iron)
   local total = coal_food + iron_food
   if total <= 0 then
      return false
   end
   local share = math.min(1, (food - FOOD_KEPT) / total, LOT / total)
   local for_coal, for_iron = math.floor(coal_food * share), math.floor(iron_food * share)
   local paid = trade(host, Resource.Food, Resource.Coal, for_coal, "ammunition")
   paid += trade(host, Resource.Food, Resource.Iron, for_iron, "ammunition")
   return paid > 0
end

-- The opening names the stock needed for its next production lines.
-- Keep that stock and some purchasing power in each material. If a planned
-- purchase comes up short, other cash above the town's operating floor can help.
local function open_market(host: number)
   local prices = world.economy.sell
   local free: { [C3ResourceKind]: number } = {}
   local planned: { number } = {}
   local value, purchases = 0, 0
   for index, offer in opening.plan.trades do
      local kind = offer.sell
      local rate = prices[(kind :: any) + 1] or 0
      local stock = world.stock[kind] or 0
      if free[kind] == nil then
         free[kind] = math.max(0, math.min(treasury.available(kind), plan.budget[kind] or 0))
         value += free[kind] * rate
      end
      planned[index] = math.min(free[kind], math.max(0, stock - offer.keep))
      purchases += planned[index] * rate
   end
   if purchases <= 0 then
      return
   end
   -- Keep at least the purchasing power of one replacement worker.
   local worker = world.fact_of(world.of_role[world.ROLE.peasant])
   local replacement = 0
   if worker then
      for _, cost in worker.base_costs do
         replacement += cost.amount * (world.economy.buy[(cost.kind :: any) + 1] or 0)
      end
   end
   local fraction = math.clamp(math.min(purchases, value - replacement) / value, 0, 1)
   for kind, amount in free do
      free[kind] = math.floor(amount * fraction)
   end
   local missing: { number } = {}
   local cash = {
      [Resource.Food] = math.max(
         0,
         math.min(
            treasury.available(Resource.Food),
            plan.budget[Resource.Food] or 0,
            (world.stock[Resource.Food] or 0) - FOOD_KEPT
         )
      ),
      [Resource.Gold] = math.max(
         0,
         math.min(
            treasury.available(Resource.Gold),
            plan.budget[Resource.Gold] or 0,
            (world.stock[Resource.Gold] or 0) - math.max(GOLD_KEPT, opening.plan.mercenary_gold)
         )
      ),
   }
   for index, offer in opening.plan.trades do
      local kind = offer.sell
      local amount = math.min(planned[index], free[kind])
      local used = trade(host, kind, offer.buy, amount, "opening")
      free[kind] -= used
      missing[index] = (planned[index] - used) * (prices[(kind :: any) + 1] or 0)
   end
   for index, offer in opening.plan.trades do
      local balance = missing[index]
      if balance <= 0 then
         continue
      end
      for _, kind in { Resource.Food, Resource.Gold } do
         local rate = prices[(kind :: any) + 1] or 0
         if kind == offer.buy or rate <= 0 or cash[kind] <= 0 then
            continue
         end
         local amount = math.min(cash[kind], math.ceil(balance / rate))
         local used = trade(host, kind, offer.buy, amount, "opening")
         cash[kind] -= used
         balance -= used * rate
         if balance <= 0 then
            break
         end
      end
   end
end

-- The last minutes of a peace that ends in a muster, when every coin is a
-- soldier at once.
local function mustering(): boolean
   local calm = opening.peace_minutes * 60 - world.seconds
   return opening.muster and calm > 0 and calm <= MUSTER_SECONDS
end

local function bulk_wanted(kind: C3ResourceKind): number
   if kind ~= Resource.Gold then
      return BULK_WANTED[kind]
   end
   return if mustering() then MUSTER_GOLD else math.min(GLUT_GOLD, BULK_WANTED[kind] * glut())
end

-- The stock whose surplus raises the most is sold whole for the metal the
-- town has least of against what it wants.
local function sell_bulk(host: number, spent: { [C3ResourceKind]: number }): boolean
   local wanted: C3ResourceKind?, least = nil, 1
   for kind in BULK_WANTED do
      local level = bulk_wanted(kind)
      local have = (world.stock[kind] or 0) / level
      if not spent[kind] and have < least then
         wanted, least = kind, have
      end
   end
   if not wanted then
      return false
   end
   local best: C3ResourceKind?, most, amount = nil, 0, 0
   local hurry = mustering()
   for kind, usual in BULK_KEPT do
      local kept = if hurry then MUSTER_KEPT[kind] or usual else usual
      if
         spent[kind]
         or plan.lacking[kind]
         or not fair(kind, wanted, if hurry then MUSTER_FLOOR else BULK_FLOOR)
      then
         continue
      end
      local over = math.min(plan.budget[kind] or 0, -treasury.shortfall(kind, 30)) - kept
      local worth = over * (world.economy.sell[(kind :: any) + 1] or 0)
      if over >= (if hurry then MUSTER_LOT else BULK_LOT) and worth > most then
         best, most, amount = kind, worth, over
      end
   end
   if not best then
      return false
   end
   -- No more than fills the want one and a half times over.
   local short = (bulk_wanted(wanted) * 1.5 - (world.stock[wanted] or 0))
      * (world.economy.buy[(wanted :: any) + 1] or 0)
   local rate = world.economy.sell[(best :: any) + 1] or 0
   return trade(host, best, wanted, math.min(amount, short / math.max(1e-9, rate)), "bulk") > 0
end

function market.think()
   table.clear(sold)
   local project = investment
   investment = nil
   local host = world.standing(world.ROLE.market)[1]
   if host == nil then
      return
   end
   if #par_sell == 0 then
      par_sell, par_buy = table.clone(world.economy.sell), table.clone(world.economy.buy)
   end
   if not opened then
      opened = true
      if levels.market == "full" then
         open_market(host.id)
      end
      return
   end
   local arms = swaps
   swaps = {}
   local food, gold = world.stock[Resource.Food] or 0, world.stock[Resource.Gold] or 0
   if food < HUNGER and gold > GOLD_KEPT then
      trade(host.id, Resource.Gold, Resource.Food, math.min(GOLD_LOT, gold - GOLD_KEPT), "hunger")
      return
   end
   if #arms > 0 then
      for _, swap in arms do
         trade(host.id, swap.from, swap.to, swap.amount, swap_goal, swap.amount)
      end
      return
   end
   if not reviewing() then
      if levels.market == "full" then
         supply_front(host.id, food)
      end
      return
   end
   if levels.market == "full" and gold < opening.plan.mercenary_gold then
      -- The quoted value of a fixed lot of food falls after repeated sales.
      -- Fund the gold reserve from the surplus that can actually cover it.
      local price = world.economy.buy[(Resource.Gold :: any) + 1] or 0
      local goal = (WANTED[Resource.Gold] - gold) * MARGIN
      local best: C3ResourceKind?, budget, proceeds = nil, 0, 0
      local _, volley_iron = intel.front_ammunition()
      for _, material in { Resource.Food, Resource.Wood, Resource.Stone, Resource.Iron } do
         local keep = if material == Resource.Iron
            then math.max(volley_iron, WANTED[Resource.Iron])
            else FLOOR[material]
         local spare = math.min(world.stock[material] or 0, plan.budget[material] or 0) - keep
         -- Compare what one trade can raise. The food left for recruitment
         -- cannot pay the army before the market trades again.
         if material == Resource.Food then
            spare = math.min(spare, LOT)
         end
         local rate = world.economy.sell[(material :: any) + 1] or 0
         if spare > 0 and price > 0 and rate > 0 then
            local worth = spare * rate / price
            if worth > proceeds then
               best, budget, proceeds =
                  material, math.min(spare, math.ceil(goal * price / rate)), worth
            end
         end
      end
      if best and best ~= Resource.Food then
         trade(host.id, best, Resource.Gold, budget, "pay")
         return
      elseif food > FOOD_KEPT then
         -- A town still paying in food keeps its normal lot for the lines.
         trade(host.id, Resource.Food, Resource.Gold, math.min(LOT, food - FOOD_KEPT), "pay")
         return
      end
   end
   if supply_front(host.id, food) then
      return
   end
   if levels.market == "emergency" then
      return
   end
   if project then
      for _, sale in project.sales do
         trade(host.id, sale.kind, project.buy, sale.amount, project.goal, sale.amount)
      end
      return
   end
   -- Rank shortages by the value still missing after local deliveries;
   -- sell the stock with the most buying power at today's exchange rates.
   local sell: { number }, buy: { number } = world.economy.sell, world.economy.buy
   local needs: { { kind: C3ResourceKind, missing: number, value: number } } = {}
   for kind, missing in plan.lacking do
      local gap = math.max(missing - treasury.forecast(kind, 30), treasury.shortfall(kind, 30))
      if gap > 0 then
         table.insert(needs, {
            kind = kind,
            missing = math.min(gap, missing),
            value = gap * (buy[(kind :: any) + 1] or 0),
         })
      end
   end
   table.sort(needs, function(a, b): boolean
      return a.value > b.value
   end)
   local spent: { [C3ResourceKind]: number } = {}
   local before_hiring = world.built(world.ROLE.diplomacy) == 0
   local gold_reserve = if opening.food < LOW_START then GOLD_FLOOR else GOLD_KEPT
   local sellable: { C3ResourceKind } = if levels.market == "full"
         and opening.name == "millions"
      then SOLD_RICH
      else SOLD
   for index = 1, math.min(TRADES, #needs) do
      local need = needs[index]
      local sold: C3ResourceKind?, surplus = nil, 0
      for _, kind in sellable do
         local kept = if kind == Resource.Food
            then math.min(FLOOR[kind], opening.food * FLOOR_SHARE)
            else FLOOR[kind]
         local over = (plan.budget[kind] or 0) - kept - (spent[kind] or 0)
         -- What a goal lacks is not sold for another: a building that
         -- waits for its wood out of what is spare takes nothing from the
         -- budget, and its wood went for gold as fast as it was cut.
         local rate = sell[(kind :: any) + 1] or 0
         over = math.min(over, -treasury.shortfall(kind, 30))
         if
            kind ~= need.kind
            and not plan.lacking[kind]
            and over > 0
            and fair(kind, need.kind)
            and over * rate > surplus * (sold and sell[(sold :: any) + 1] or 0)
         then
            sold, surplus = kind, over
         end
      end
      -- New mines can pay for the timber and stone that open production.
      if
         before_hiring
         and not plan.lacking[Resource.Gold]
         and (need.kind == Resource.Wood or need.kind == Resource.Stone)
         and fair(Resource.Gold, need.kind)
      then
         local over = (plan.budget[Resource.Gold] or 0) - gold_reserve - (spent[Resource.Gold] or 0)
         if
            over > 0
            and over * (sell[(Resource.Gold :: any) + 1] or 0)
               > surplus * (sold and sell[(sold :: any) + 1] or 0)
         then
            sold, surplus = Resource.Gold, over
         end
      end
      local rate = sold and sell[(sold :: any) + 1] or 0
      if sold and rate > 0 and fair(sold, need.kind) then
         local amount =
            math.min(surplus, need.missing * (buy[(need.kind :: any) + 1] or 0) / rate * MARGIN)
         local paid = trade(host.id, sold, need.kind, amount, plan.lacker[need.kind] or "")
         spent[sold] = (spent[sold] or 0) + paid
      end
   end
   if levels.market ~= "full" then
      return
   end
   if world.minutes >= BULK_MINUTE and sell_bulk(host.id, spent) then
      return
   end
   local over = (plan.budget[Resource.Food] or 0) - (spent[Resource.Food] or 0) - BANK
   local wanted: C3ResourceKind?, least = nil, 1
   for kind, level in WANTED do
      local have = (world.stock[kind] or 0) / level
      if not spent[kind] and have < least then
         wanted, least = kind, have
      end
   end
   if wanted and over > 0 and fair(Resource.Food, wanted) then
      trade(host.id, Resource.Food, wanted, over * BANK_SHARE, "bank")
   end
end

return market
