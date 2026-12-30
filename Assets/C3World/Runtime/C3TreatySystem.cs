// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The match's treaties, on the server. A truce takes both sides out of
    // each other's enemy masks and puts them back when it ends. Each side
    // pays a stake at first and a share of all it gathers while the truce
    // holds. A truce kept to its end tosses one coin for all: either the
    // stakes come back or the shares do, and the rest is gone. A betrayal
    // gives the betrayed side both back, and the traitor's side both or
    // nothing. An offer no truce came of returns its stakes.
    // A side has one truce at a time, and never one that leaves a single
    // rival against the two.
    // Times are match time: they stand still while the match is paused.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3MatchResultSystem))]
    public partial class C3TreatySystem : SystemBase, IC3SnapshotSection
    {
        private const int MaximumWaiting = 64;

        private sealed class Treaty
        {
            public uint Id, From, To;
            public C3TreatyPhase Phase;
            public ulong FromSide, ToSide, Agreed, Expires;
            public int Minutes, Percent, Amount;
            public C3TributeSide Payer;
            public C3ResourceKind Resource;
            // The payer has handed the tribute over and no one has it yet.
            public bool TributeHeld;
            public bool Warned, LastWarned;
            public readonly List<C3TreatyStake> Stakes = new();
            // All each country gathered since the truce was signed; the pot
            // holds the share of it.
            public readonly List<(uint Slot, int[] Gathered)> Pots = new();
            // The enemies each country had and the truce took away.
            public readonly List<(uint Slot, ulong Mask)> Suspended = new();

            public uint PayerSlot => Payer == C3TributeSide.Offerer ? From : To;
            public uint ReceiverSlot => Payer == C3TributeSide.Offerer ? To : From;
            public ulong Sides => FromSide | ToSide;
            public bool InForce => Phase != C3TreatyPhase.Offer;
        }

        private readonly List<Treaty> treaties = new();
        private readonly Dictionary<uint, ulong> traitors = new();
        private readonly Dictionary<uint, ulong> nextOffer = new();
        private readonly Queue<(uint Slot, C3TreatyCommand Command)> waiting = new();
        private readonly List<(ulong To, C3TreatyNotice Notice)> notices = new();
        private uint lastId;
        private bool changed;
        private ulong lastSent, lastSurvey, surveyed;
        // The sides still in the match, a mask each.
        private readonly List<ulong> living = new();
        private EntityQuery players;

        // The countries human players play and still fight for; the match's
        // players set it.
        internal Func<ulong>? Humans { get; set; }

        // What the players may see changed, or a second of a countdown passed.
        internal event Action? Updated;

        protected override void OnCreate()
        {
            players = GetEntityQuery(ComponentType.ReadWrite<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3PlayerMatchState>(), ComponentType.ReadOnly<C3ResourceTransferTeam>());
            RequireForUpdate(players);
            RequireForUpdate<C3SimulationClock>();
            World.GetOrCreateSystemManaged<C3PlayerResourceSystem>().Levy = Levy;
        }

        // The pot's part of a delivery: of all the deliveries together, so
        // that small ones pay their share too.
        private int Levy(uint slot, C3ResourceKind kind, int amount)
        {
            if (amount <= 0) return 0;
            foreach (Treaty treaty in treaties)
            {
                if (!treaty.InForce || (treaty.Sides & C3Treaties.Bit(slot)) == 0) continue;
                foreach ((uint each, int[] gathered) in treaty.Pots)
                {
                    if (each != slot) continue;
                    int before = gathered[(int)kind];
                    gathered[(int)kind] = (int)Math.Min(int.MaxValue, (long)before + amount);
                    return C3Treaties.Share(gathered[(int)kind], C3Treaties.PotPercent) - C3Treaties.Share(before, C3Treaties.PotPercent);
                }
            }
            return 0;
        }

        // Who is still in the match, looked at once a second; the players
        // hear of it as it changes whom they may offer peace to.
        private void Survey(ulong humans, in C3SimulationClock clock)
        {
            if (living.Count > 0 && clock.Tick < lastSurvey + clock.TicksPerSecond) return;
            lastSurvey = clock.Tick;
            living.Clear();
            var teams = new Dictionary<byte, ulong>();
            using NativeArray<Entity> all = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                if (EntityManager.GetComponentData<C3PlayerMatchState>(entity).Out) continue;
                ulong own = C3Treaties.Bit(EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot);
                byte team = EntityManager.GetComponentData<C3ResourceTransferTeam>(entity).Team;
                if (team == 0) living.Add(own);
                else teams[team] = teams.TryGetValue(team, out ulong side) ? side | own : own;
            }
            living.AddRange(teams.Values);
            ulong sum = humans;
            foreach (ulong side in living) sum = sum * 31 + side;
            changed |= sum != surveyed;
            surveyed = sum;
        }

        // A truce of these sides would leave one side alone against them.
        private bool LeavesOne(ulong sides)
        {
            int rivals = 0;
            foreach (ulong side in living)
                if ((side & sides) == 0) rivals++;
            return rivals == 1;
        }

        private bool MayTreat(ulong side, ulong other) =>
            side != 0 && other != 0 && (side & other) == 0 && !LeavesOne(side | other) &&
            !treaties.Exists(each => each.InForce ? (each.Sides & (side | other)) != 0 :
                (each.Sides & side) != 0 && (each.Sides & other) != 0);

        // One toss, by what no player knows beforehand: everyone's stock.
        private bool Coin(uint id, ulong tick)
        {
            ulong seed = tick ^ (ulong)id << 40;
            using NativeArray<Entity> all = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                C3PlayerResourceLedger stock = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity);
                for (int kind = 0; kind < C3Treaties.Resources; kind++)
                    seed = seed * 1099511628211UL + (ulong)stock.Available((C3ResourceKind)kind);
            }
            return (C3CombatMath.Seed(seed) & 1) != 0;
        }

        private bool Allowed => SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) && rules.Rules.Treaties;

        // A player's request, applied in the next tick.
        internal void Request(uint slot, in C3TreatyCommand command)
        {
            if (slot != 0 && waiting.Count < MaximumWaiting) waiting.Enqueue((slot, command));
        }

        protected override void OnUpdate()
        {
            if (Humans == null) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            if (!Allowed)
            {
                waiting.Clear();
                for (int index = treaties.Count - 1; index >= 0; index--) Close(treaties[index], clock.Tick, C3TreatyNoticeKind.Dropped);
            }
            ulong humans = Humans();
            if (Allowed) Survey(humans, clock);
            while (waiting.Count > 0)
            {
                (uint slot, C3TreatyCommand command) = waiting.Dequeue();
                if ((humans & C3Treaties.Bit(slot)) != 0) Apply(slot, command, humans, clock);
            }

            foreach (Treaty treaty in treaties.ToArray())
            {
                // Another's signing drops the offers it leaves impossible.
                if (!treaties.Contains(treaty)) continue;
                bool alone = LeavesOne(treaty.Sides);
                // A side whose last human fell has no one to keep its word.
                if ((treaty.FromSide & humans) == 0 || (treaty.ToSide & humans) == 0 || alone && !treaty.InForce)
                    Close(treaty, clock.Tick, C3TreatyNoticeKind.Dropped);
                else if (treaty.Phase == C3TreatyPhase.Offer)
                {
                    if ((treaty.Sides & humans & ~treaty.Agreed) == 0) Sign(treaty, clock);
                    else if (clock.Tick >= treaty.Expires) Close(treaty, clock.Tick, C3TreatyNoticeKind.Expired);
                }
                else if (clock.Tick >= treaty.Expires) Close(treaty, clock.Tick, C3TreatyNoticeKind.EndedStake);
                else if (alone && treaty.Phase == C3TreatyPhase.Active)
                {
                    WindDown(treaty, clock);
                    Tell(treaty.Sides, C3TreatyNoticeKind.LoneRival, treaty.From, treaty.To, Left(treaty.Expires, clock));
                }
                else Warn(treaty, Left(treaty.Expires, clock));
            }

            foreach (uint slot in new List<uint>(traitors.Keys))
                if (clock.Tick >= traitors[slot])
                {
                    traitors.Remove(slot);
                    changed = true;
                }

            bool counting = treaties.Count > 0 || traitors.Count > 0;
            foreach (ulong until in nextOffer.Values) counting |= until + clock.TicksPerSecond > clock.Tick;
            if (!changed && notices.Count == 0 && !(counting && clock.Tick >= lastSent + clock.TicksPerSecond)) return;
            changed = false;
            lastSent = clock.Tick;
            Updated?.Invoke();
            notices.Clear();
        }

        private void WindDown(Treaty treaty, in C3SimulationClock clock)
        {
            treaty.Phase = C3TreatyPhase.Ending;
            treaty.Warned = true;
            treaty.Expires = Math.Min(treaty.Expires, clock.Tick + C3Treaties.NoticeSeconds * (ulong)clock.TicksPerSecond);
            changed = true;
        }

        private void Warn(Treaty treaty, int left)
        {
            if (left <= C3Treaties.LastWarningSeconds && !treaty.LastWarned)
            {
                treaty.Warned = treaty.LastWarned = true;
                Tell(treaty.Sides, C3TreatyNoticeKind.EndsSoon, treaty.From, treaty.To, C3Treaties.LastWarningSeconds);
            }
            else if (left <= C3Treaties.NoticeSeconds && !treaty.Warned)
            {
                treaty.Warned = true;
                Tell(treaty.Sides, C3TreatyNoticeKind.EndsSoon, treaty.From, treaty.To, C3Treaties.NoticeSeconds);
            }
        }

        private static int Left(ulong until, in C3SimulationClock clock) =>
            until <= clock.Tick ? 0 : (int)((until - clock.Tick + clock.TicksPerSecond - 1) / clock.TicksPerSecond);

        private void Tell(ulong to, C3TreatyNoticeKind kind, uint slot, uint other, int value = 0) =>
            notices.Add((to, new C3TreatyNotice(kind, slot, other, value)));

        private void Apply(uint slot, in C3TreatyCommand command, ulong humans, in C3SimulationClock clock)
        {
            ulong own = C3Treaties.Bit(slot);
            if (command.Kind == C3TreatyActionKind.Offer)
            {
                Offer(slot, command, humans, clock);
                return;
            }

            uint id = command.Subject;
            Treaty? treaty = treaties.Find(each => each.Id == id);
            if (treaty == null || (treaty.Sides & own) == 0) return;
            uint other = (treaty.FromSide & own) != 0 ? treaty.To : treaty.From;
            bool offer = treaty.Phase == C3TreatyPhase.Offer;
            switch (command.Kind)
            {
                case C3TreatyActionKind.Accept when offer && (treaty.Agreed & own) == 0:
                    if (Pay(treaty, slot, clock.Tick)) treaty.Agreed |= own;
                    else Tell(own, C3TreatyNoticeKind.NotEnough, slot, other);
                    changed = true;
                    break;
                case C3TreatyActionKind.Refuse when offer && slot != treaty.From:
                    Close(treaty, clock.Tick, C3TreatyNoticeKind.Refused, slot);
                    break;
                case C3TreatyActionKind.Withdraw when offer && slot == treaty.From:
                    Close(treaty, clock.Tick, C3TreatyNoticeKind.Withdrawn, slot);
                    break;
                case C3TreatyActionKind.End when treaty.Phase == C3TreatyPhase.Active:
                    WindDown(treaty, clock);
                    Tell(treaty.Sides, C3TreatyNoticeKind.BreakDeclared, slot, other, Left(treaty.Expires, clock));
                    break;
                case C3TreatyActionKind.Betray when !offer:
                    Betray(treaty, slot, other, clock);
                    break;
            }
        }

        private void Offer(uint slot, in C3TreatyCommand command, ulong humans, in C3SimulationClock clock)
        {
            ulong own = C3Treaties.Bit(slot);
            uint to = command.Subject;
            ulong fromSide = SideOf(slot), toSide = SideOf(to);
            if (!Allowed || (humans & C3Treaties.Bit(to)) == 0 || !MayTreat(fromSide, toSide) ||
                !Contains(C3Treaties.Minutes, command.Minutes) || !Contains(C3Treaties.Percents, command.Percent) ||
                treaties.Exists(each => !each.InForce && each.From == slot))
            {
                Tell(own, C3TreatyNoticeKind.NotPossible, slot, to);
                return;
            }
            if (nextOffer.TryGetValue(slot, out ulong next) && clock.Tick < next)
            {
                Tell(own, C3TreatyNoticeKind.TooSoon, slot, to, Left(next, clock));
                return;
            }

            var treaty = new Treaty
            {
                Id = ++lastId, From = slot, To = to, FromSide = fromSide, ToSide = toSide,
                Minutes = command.Minutes, Percent = command.Percent, Payer = command.Payer, Resource = command.Resource,
                Amount = command.Amount, Expires = clock.Tick + C3Treaties.OfferSeconds * (ulong)clock.TicksPerSecond
            };
            // Every stake is set now, so no one spends its stock to risk less.
            foreach (uint human in Slots(treaty.Sides & humans))
            {
                if (Ledger(human) is not { } ledger) continue;
                C3PlayerResourceLedger stock = EntityManager.GetComponentData<C3PlayerResourceLedger>(ledger);
                var stake = new C3TreatyStake { Slot = human };
                for (int kind = 0; kind < C3Treaties.Resources; kind++)
                    stake.Amounts[kind] = C3Treaties.Share(stock.Available((C3ResourceKind)kind), command.Percent);
                treaty.Stakes.Add(stake);
            }
            if (!Pay(treaty, slot, clock.Tick))
            {
                Tell(own, C3TreatyNoticeKind.NotEnough, slot, to);
                return;
            }
            treaty.Agreed = own;
            treaties.Add(treaty);
            nextOffer[slot] = clock.Tick + C3Treaties.CooldownSeconds * (ulong)clock.TicksPerSecond;
            Tell(treaty.Sides & ~own, C3TreatyNoticeKind.Offered, slot, to, treaty.Minutes);
            changed = true;
        }

        // The player's stake, and the tribute if it is the one to pay it; all
        // of it or nothing.
        private bool Pay(Treaty treaty, uint slot, ulong tick)
        {
            C3TreatyStake? stake = treaty.Stakes.Find(each => each.Slot == slot);
            if (stake == null || stake.Paid || Ledger(slot) is not { } entity) return false;
            bool tribute = treaty.Payer != C3TributeSide.None && treaty.PayerSlot == slot;
            C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity);
            for (int kind = 0; kind < C3Treaties.Resources; kind++)
            {
                long due = stake.Amounts[kind] + (tribute && kind == (int)treaty.Resource ? (long)treaty.Amount : 0);
                if (due > ledger.Available((C3ResourceKind)kind)) return false;
            }
            for (int kind = 0; kind < C3Treaties.Resources; kind++)
            {
                int due = stake.Amounts[kind] + (tribute && kind == (int)treaty.Resource ? treaty.Amount : 0);
                if (due > 0) ledger.DebitUpTo((C3ResourceKind)kind, due);
            }
            EntityManager.SetComponentData(entity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, entity, tick);
            stake.Paid = true;
            treaty.TributeHeld |= tribute;
            return true;
        }

        private void Credit(uint slot, C3ResourceKind kind, long amount, ulong tick)
        {
            if (amount <= 0 || Ledger(slot) is not { } entity) return;
            C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity);
            ledger.Credit(kind, (int)Math.Min(amount, int.MaxValue - ledger.Available(kind)));
            EntityManager.SetComponentData(entity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, entity, tick);
        }

        // What the countries of these sides put into the pot, each its own.
        private void GiveBackPots(Treaty treaty, ulong sides, ulong tick)
        {
            foreach ((uint slot, int[] gathered) in treaty.Pots)
            {
                if ((sides & C3Treaties.Bit(slot)) == 0) continue;
                for (int kind = 0; kind < C3Treaties.Resources; kind++)
                    Credit(slot, (C3ResourceKind)kind, C3Treaties.Share(gathered[kind], C3Treaties.PotPercent), tick);
            }
        }

        private void GiveBack(C3TreatyStake stake, ulong tick)
        {
            if (!stake.Paid) return;
            stake.Paid = false;
            for (int kind = 0; kind < C3Treaties.Resources; kind++)
                Credit(stake.Slot, (C3ResourceKind)kind, stake.Amounts[kind], tick);
        }

        private void Sign(Treaty treaty, in C3SimulationClock clock)
        {
            if (treaty.TributeHeld)
            {
                treaty.TributeHeld = false;
                Credit(treaty.ReceiverSlot, treaty.Resource, treaty.Amount, clock.Tick);
            }
            Suspend(treaty, treaty.FromSide, treaty.ToSide);
            Suspend(treaty, treaty.ToSide, treaty.FromSide);
            treaty.Phase = C3TreatyPhase.Active;
            treaty.Expires = clock.Tick + (ulong)treaty.Minutes * 60 * clock.TicksPerSecond;
            foreach (uint slot in Slots(treaty.Sides)) treaty.Pots.Add((slot, new int[C3Treaties.Resources]));
            Tell(treaty.Sides, C3TreatyNoticeKind.Signed, treaty.From, treaty.To, treaty.Minutes);
            foreach (Treaty other in treaties.FindAll(each => !each.InForce && (each.Sides & treaty.Sides) != 0))
                Close(other, clock.Tick, C3TreatyNoticeKind.Dropped);
            changed = true;
        }

        private void Suspend(Treaty treaty, ulong side, ulong other)
        {
            foreach (uint slot in Slots(side))
            {
                ulong enemies = Enemies(slot);
                if ((enemies & other) == 0) continue;
                treaty.Suspended.Add((slot, enemies & other));
                C3Diplomacy.SetEnemyMask(EntityManager, slot, enemies & ~other);
            }
        }

        private void Resume(Treaty treaty)
        {
            foreach ((uint slot, ulong mask) in treaty.Suspended)
                C3Diplomacy.SetEnemyMask(EntityManager, slot, Enemies(slot) | mask);
            treaty.Suspended.Clear();
        }

        private ulong Enemies(uint slot)
        {
            ulong mask = 0;
            for (uint other = 1; other <= 64; other++)
                if (other != slot && C3Diplomacy.IsHostile(EntityManager, slot, other)) mask |= C3Treaties.Bit(other);
            return mask;
        }

        // An offer no truce came of gives everything back; for a truce that
        // ended the coin says whether the stakes or the pot do.
        private void Close(Treaty treaty, ulong tick, C3TreatyNoticeKind why, uint by = 0)
        {
            treaties.Remove(treaty);
            if (!treaty.InForce)
            {
                foreach (C3TreatyStake stake in treaty.Stakes) GiveBack(stake, tick);
                if (treaty.TributeHeld) Credit(treaty.PayerSlot, treaty.Resource, treaty.Amount, tick);
            }
            else
            {
                bool stakes = Coin(treaty.Id, tick);
                why = stakes ? C3TreatyNoticeKind.EndedStake : C3TreatyNoticeKind.EndedPot;
                if (stakes)
                    foreach (C3TreatyStake stake in treaty.Stakes) GiveBack(stake, tick);
                else GiveBackPots(treaty, treaty.Sides, tick);
                Resume(treaty);
            }
            uint slot = by == 0 ? treaty.From : by;
            Tell(treaty.Sides, why, slot, (treaty.FromSide & C3Treaties.Bit(slot)) != 0 ? treaty.To : treaty.From);
            changed = true;
        }

        // War at once: the betrayed side takes back all it put in, the
        // traitor's side all or nothing by the coin, and the tribute the
        // betrayed paid returns as far as the receiver still has it.
        private void Betray(Treaty treaty, uint traitor, uint victim, in C3SimulationClock clock)
        {
            treaties.Remove(treaty);
            ulong side = (treaty.FromSide & C3Treaties.Bit(traitor)) != 0 ? treaty.FromSide : treaty.ToSide;
            ulong wronged = treaty.Sides & ~side;
            bool lucky = Coin(treaty.Id, clock.Tick);
            ulong back = lucky ? treaty.Sides : wronged;
            foreach (C3TreatyStake stake in treaty.Stakes)
                if ((back & C3Treaties.Bit(stake.Slot)) != 0) GiveBack(stake, clock.Tick);
            GiveBackPots(treaty, back, clock.Tick);
            if (treaty.Payer != C3TributeSide.None && (side & C3Treaties.Bit(treaty.ReceiverSlot)) != 0 &&
                Ledger(treaty.ReceiverSlot) is { } receiver)
            {
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(receiver);
                int tribute = Math.Min(treaty.Amount, ledger.Available(treaty.Resource));
                if (tribute > 0)
                {
                    ledger.DebitUpTo(treaty.Resource, tribute);
                    EntityManager.SetComponentData(receiver, ledger);
                    C3EconomyAuthority.MarkResourcesDirty(EntityManager, receiver, clock.Tick);
                    Credit(treaty.PayerSlot, treaty.Resource, tribute, clock.Tick);
                }
            }
            Resume(treaty);
            traitors[traitor] = clock.Tick + C3Treaties.TraitorSeconds * (ulong)clock.TicksPerSecond;
            Tell(ulong.MaxValue, lucky ? C3TreatyNoticeKind.BetrayedLucky : C3TreatyNoticeKind.BetrayedUnlucky, traitor, victim);
            changed = true;
        }

        // The country's team, or itself alone: whom its word binds.
        private ulong SideOf(uint slot)
        {
            ulong side = 0;
            byte team = 0;
            using NativeArray<Entity> all = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
                if (EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot == slot)
                {
                    side = C3Treaties.Bit(slot);
                    team = EntityManager.GetComponentData<C3ResourceTransferTeam>(entity).Team;
                }
            if (team == 0) return side;
            foreach (Entity entity in all)
                if (EntityManager.GetComponentData<C3ResourceTransferTeam>(entity).Team == team)
                    side |= C3Treaties.Bit(EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot);
            return side;
        }

        private Entity? Ledger(uint slot)
        {
            using NativeArray<Entity> all = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
                if (EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot == slot) return entity;
            return null;
        }

        private static IEnumerable<uint> Slots(ulong mask)
        {
            for (uint slot = 1; slot <= 64; slot++)
                if ((mask & C3Treaties.Bit(slot)) != 0) yield return slot;
        }

        private static bool Contains(IReadOnlyList<int> values, int value)
        {
            foreach (int each in values)
                if (each == value) return true;
            return false;
        }

        // What the player of these countries is told; notices only as an
        // update is sent.
        internal C3TreatyState StateFor(ulong slots, uint primary)
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong humans = Humans?.Invoke() ?? 0;
            var state = new C3TreatyState { Enabled = Allowed };
            if (nextOffer.TryGetValue(primary, out ulong next)) state.Cooldown = Left(next, clock);
            if (state.Enabled && SideOf(primary) is var own and not 0)
                foreach (uint slot in Slots(humans & ~own))
                    if (MayTreat(own, SideOf(slot))) state.Partners |= C3Treaties.Bit(slot);
            foreach (Treaty treaty in treaties)
            {
                if ((treaty.Sides & slots) == 0) continue;
                state.Treaties.Add(new C3TreatyView
                {
                    Id = treaty.Id, Phase = treaty.Phase, From = treaty.From, To = treaty.To,
                    FromSide = treaty.FromSide, ToSide = treaty.ToSide, Needed = treaty.Sides & humans,
                    Agreed = treaty.Agreed, Minutes = treaty.Minutes, Percent = treaty.Percent, Payer = treaty.Payer,
                    Resource = treaty.Resource, Amount = treaty.Amount, SecondsLeft = Left(treaty.Expires, clock),
                    Stakes = treaty.Stakes,
                    Pots = treaty.Pots.ConvertAll(pot => new C3TreatyStake
                    {
                        Slot = pot.Slot, Paid = true,
                        Amounts = Array.ConvertAll(pot.Gathered, amount => C3Treaties.Share(amount, C3Treaties.PotPercent))
                    })
                });
            }
            foreach ((uint slot, ulong until) in traitors) state.Traitors.Add((slot, Left(until, clock)));
            foreach ((ulong to, C3TreatyNotice notice) in notices)
                if (to == ulong.MaxValue || (to & slots) != 0) state.Notices.Add(notice);
            return state;
        }

        public string SnapshotSection => "treaties";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            // A match without treaties keeps the file it always had.
            if (lastId == 0) return;
            writer.Row("state", new SavedState { LastId = lastId });
            var saved = new List<SavedTreaty>();
            var stakes = new List<SavedStake>();
            var pots = new List<SavedPot>();
            var enemies = new List<SavedEnemies>();
            foreach (Treaty treaty in treaties)
            {
                saved.Add(new SavedTreaty
                {
                    FromSide = treaty.FromSide, ToSide = treaty.ToSide, Agreed = treaty.Agreed, Expires = treaty.Expires,
                    Id = treaty.Id, From = treaty.From, To = treaty.To, Minutes = treaty.Minutes, Percent = treaty.Percent,
                    Amount = treaty.Amount, Phase = (byte)treaty.Phase, Payer = (byte)treaty.Payer,
                    Resource = (byte)treaty.Resource, TributeHeld = treaty.TributeHeld ? (byte)1 : (byte)0,
                    Warned = (byte)((treaty.Warned ? 1 : 0) | (treaty.LastWarned ? 2 : 0))
                });
                foreach (C3TreatyStake stake in treaty.Stakes)
                    stakes.Add(new SavedStake
                    {
                        Treaty = treaty.Id, Slot = stake.Slot, Food = stake.Amounts[0], Wood = stake.Amounts[1],
                        Stone = stake.Amounts[2], Gold = stake.Amounts[3], Iron = stake.Amounts[4], Coal = stake.Amounts[5],
                        Paid = stake.Paid ? (byte)1 : (byte)0
                    });
                foreach ((uint slot, int[] gathered) in treaty.Pots)
                    pots.Add(new SavedPot
                    {
                        Treaty = treaty.Id, Slot = slot, Food = gathered[0], Wood = gathered[1], Stone = gathered[2],
                        Gold = gathered[3], Iron = gathered[4], Coal = gathered[5]
                    });
                foreach ((uint slot, ulong mask) in treaty.Suspended)
                    enemies.Add(new SavedEnemies { Mask = mask, Treaty = treaty.Id, Slot = slot });
            }
            writer.Rows("treaties", saved.ToArray());
            writer.Rows("stakes", stakes.ToArray());
            writer.Rows("pots", pots.ToArray());
            writer.Rows("enemies", enemies.ToArray());
            var marks = new List<SavedMark>();
            foreach ((uint slot, ulong until) in traitors) marks.Add(new SavedMark { Until = until, Slot = slot, Traitor = 1 });
            foreach ((uint slot, ulong until) in nextOffer) marks.Add(new SavedMark { Until = until, Slot = slot });
            writer.SortedRows("marks", marks.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            treaties.Clear();
            traitors.Clear();
            nextOffer.Clear();
            waiting.Clear();
            notices.Clear();
            living.Clear();
            lastId = reader.Row<SavedState>("state").LastId;
            foreach (SavedTreaty row in reader.Rows<SavedTreaty>("treaties"))
            {
                if (row.Phase > (byte)C3TreatyPhase.Ending || row.Payer > (byte)C3TributeSide.Asked ||
                    row.Resource >= C3Treaties.Resources || row.Amount < 0)
                    throw new System.IO.InvalidDataException("A saved treaty is invalid.");
                treaties.Add(new Treaty
                {
                    Id = row.Id, From = row.From, To = row.To, FromSide = row.FromSide, ToSide = row.ToSide,
                    Agreed = row.Agreed, Expires = row.Expires, Minutes = row.Minutes, Percent = row.Percent,
                    Amount = row.Amount, Phase = (C3TreatyPhase)row.Phase, Payer = (C3TributeSide)row.Payer,
                    Resource = (C3ResourceKind)row.Resource, TributeHeld = row.TributeHeld != 0,
                    Warned = (row.Warned & 1) != 0, LastWarned = (row.Warned & 2) != 0
                });
            }
            foreach (SavedStake row in reader.Rows<SavedStake>("stakes"))
            {
                int[] amounts = { row.Food, row.Wood, row.Stone, row.Gold, row.Iron, row.Coal };
                if (Array.Exists(amounts, amount => amount < 0))
                    throw new System.IO.InvalidDataException("A saved treaty's stake is negative.");
                Of(row.Treaty).Stakes.Add(new C3TreatyStake { Slot = row.Slot, Paid = row.Paid != 0, Amounts = amounts });
            }
            foreach (SavedPot row in reader.Rows<SavedPot>("pots"))
            {
                int[] gathered = { row.Food, row.Wood, row.Stone, row.Gold, row.Iron, row.Coal };
                if (Array.Exists(gathered, amount => amount < 0))
                    throw new System.IO.InvalidDataException("A saved treaty's pot is negative.");
                Of(row.Treaty).Pots.Add((row.Slot, gathered));
            }
            foreach (SavedEnemies row in reader.Rows<SavedEnemies>("enemies"))
            {
                if (row.Slot is < 1 or > 64) throw new System.IO.InvalidDataException("A saved treaty names no country.");
                Of(row.Treaty).Suspended.Add((row.Slot, row.Mask));
            }
            foreach (SavedMark row in reader.Rows<SavedMark>("marks"))
                (row.Traitor != 0 ? traitors : nextOffer)[row.Slot] = row.Until;
            changed = true;
        }

        private Treaty Of(uint id) => treaties.Find(each => each.Id == id) ??
            throw new System.IO.InvalidDataException("A saved stake belongs to no treaty.");

        // Their layouts are in C3SnapshotLayouts.
        [C3SnapshotRow("treaty-state")]
        private struct SavedState
        {
            public uint LastId;
        }

        [C3SnapshotRow("treaty")]
        private struct SavedTreaty
        {
            public ulong FromSide;
            public ulong ToSide;
            public ulong Agreed;
            public ulong Expires;
            public uint Id;
            public uint From;
            public uint To;
            public int Minutes;
            public int Percent;
            public int Amount;
            public byte Phase;
            public byte Payer;
            public byte Resource;
            public byte TributeHeld;
            public byte Warned;
        }

        [C3SnapshotRow("treaty-stake")]
        private struct SavedStake
        {
            public uint Treaty;
            public uint Slot;
            public int Food;
            public int Wood;
            public int Stone;
            public int Gold;
            public int Iron;
            public int Coal;
            public byte Paid;
        }

        [C3SnapshotRow("treaty-pot")]
        private struct SavedPot
        {
            public uint Treaty;
            public uint Slot;
            public int Food;
            public int Wood;
            public int Stone;
            public int Gold;
            public int Iron;
            public int Coal;
        }

        [C3SnapshotRow("treaty-enemies")]
        private struct SavedEnemies
        {
            public ulong Mask;
            public uint Treaty;
            public uint Slot;
        }

        [C3SnapshotRow("treaty-mark")]
        private struct SavedMark
        {
            public ulong Until;
            public uint Slot;
            public byte Traitor;
        }
    }
}
