// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The allies' stocks and requests, on the server (C3MatchPlayersServer).
    // It only reads the match and changes nothing in it, so a recording and a
    // save need not hold it. Its times are the wall clock's.
    internal sealed class C3AllyDesk
    {
        private sealed class Country
        {
            public uint Slot;
            public byte Team;
            public int[] Amounts = Array.Empty<int>();
        }

        private sealed class Request
        {
            public uint Id, From, To;
            public C3ResourceKind Resource;
            public int Amount;
            public double Until;
        }

        private readonly C3ServerSession session;
        private readonly List<Country> countries = new();
        private readonly List<Request> requests = new();
        private readonly List<(uint To, C3AllyNotice Notice)> notices = new();
        private readonly Dictionary<uint, double> nextAsk = new();
        private readonly Dictionary<int, byte[]> sent = new();
        private uint lastId;

        public C3AllyDesk(C3ServerSession session) => this.session = session;

        private bool MayGive => session.Rules.ResourceTransfers != C3ResourceTransferRule.Disabled;

        // The countries still in the match and what each holds.
        public void Survey(double now)
        {
            countries.Clear();
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3PlayerMatchState>(), ComponentType.ReadOnly<C3ResourceTransferTeam>());
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                if (entities.GetComponentData<C3PlayerMatchState>(entity).Out) continue;
                var ledger = entities.GetComponentData<C3PlayerResourceLedger>(entity);
                var amounts = new int[C3Allies.Resources];
                for (int kind = 0; kind < amounts.Length; kind++)
                    amounts[kind] = Math.Max(0, ledger.Available((C3ResourceKind)kind));
                countries.Add(new Country
                {
                    Slot = ledger.PlayerSlot, Team = entities.GetComponentData<C3ResourceTransferTeam>(entity).Team,
                    Amounts = amounts
                });
            }
            countries.Sort((one, other) => one.Slot.CompareTo(other.Slot));
            requests.RemoveAll(request => request.Until <= now || Find(request.From) == null || Find(request.To) == null);
        }

        private Country? Find(uint slot) => countries.Find(country => country.Slot == slot);

        // A player's word; what it asks of a bot goes to the bot.
        public void Take(uint own, ulong humans, in C3AllyCommand command, double now, Action<uint, C3ResourceKind> askBot)
        {
            uint subject = command.Subject;
            if (command.Kind == C3AllyActionKind.Ask)
            {
                if (!MayGive || Find(own) is not { Team: not 0 } asker || Find(subject) is not { } asked ||
                    asked.Slot == own || asked.Team != asker.Team) return;
                if (nextAsk.TryGetValue(own, out double next) && now < next)
                {
                    notices.Add((own, new C3AllyNotice(C3AllyNoticeKind.TooSoon, subject, command.Resource,
                        (int)Math.Ceiling(next - now))));
                    return;
                }
                nextAsk[own] = now + C3Allies.AskEverySeconds;
                if ((humans & C3Treaties.Bit(subject)) == 0)
                {
                    askBot(subject, command.Resource);
                    return;
                }
                requests.RemoveAll(request => request.From == own && request.To == subject);
                requests.Add(new Request
                {
                    Id = ++lastId, From = own, To = subject, Resource = command.Resource, Amount = command.Amount,
                    Until = now + C3Allies.RequestSeconds
                });
                notices.Add((subject, new C3AllyNotice(C3AllyNoticeKind.Asked, own, command.Resource, command.Amount)));
                return;
            }
            int at = requests.FindIndex(request => request.Id == subject);
            if (at < 0 || (command.Kind == C3AllyActionKind.Withdraw ? requests[at].From : requests[at].To) != own) return;
            if (command.Kind == C3AllyActionKind.Refuse)
                notices.Add((requests[at].From, new C3AllyNotice(C3AllyNoticeKind.Refused, own, requests[at].Resource,
                    requests[at].Amount)));
            requests.RemoveAt(at);
        }

        // A joined player is told all anew.
        public void Forget(int player) => sent.Remove(player);

        // What the player is to be told, or null while nothing changed.
        public byte[]? News(int player, C3ControlSet controls, bool playing, ulong humans, double now)
        {
            C3AllyState state = playing && session.Rules.Helpers ? StateFor(controls, humans, now) : new C3AllyState();
            byte[] packet = C3AllyState.Packet(state);
            if (state.Notices.Count == 0 && (sent.TryGetValue(player, out byte[] before)
                    ? packet.AsSpan().SequenceEqual(before) : !state.Enabled)) return null;
            sent[player] = packet;
            return packet;
        }

        // Every player was told.
        public void Told() => notices.Clear();

        private C3AllyState StateFor(C3ControlSet controls, ulong humans, double now)
        {
            var state = new C3AllyState { MayGive = MayGive };
            foreach (Country country in countries)
                if (!controls.Contains(country.Slot) && country.Team != 0 &&
                    countries.Exists(own => controls.Contains(own.Slot) && own.Team == country.Team))
                    state.Stocks.Add(new C3AllyStock
                    {
                        Slot = country.Slot, Bot = (humans & C3Treaties.Bit(country.Slot)) == 0, Amounts = country.Amounts
                    });
            state.Enabled = state.Stocks.Count > 0;
            uint primary = controls.Primary.Value;
            foreach (Request request in requests)
                if (request.From == primary || request.To == primary)
                    state.Requests.Add(new C3AllyRequest
                    {
                        Id = request.Id, From = request.From, To = request.To, Resource = request.Resource,
                        Amount = request.Amount, SecondsLeft = (int)Math.Max(0, Math.Ceiling(request.Until - now))
                    });
            foreach ((uint to, C3AllyNotice notice) in notices)
                if (to == primary) state.Notices.Add(notice);
            return state;
        }
    }
}
