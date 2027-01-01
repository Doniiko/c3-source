// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // What allies tell each other of their stocks: each player's own team's,
    // and a request for some of a resource. A request moves nothing: who
    // agrees sends the resource as any other (C3ResourceTransferCommand).
    public enum C3AllyActionKind : byte { Ask = 1, Give, Refuse, Withdraw }

    public enum C3AllyNoticeKind : byte
    {
        // To the one asked, and to the one that asked.
        Asked = 1, Refused,
        // To the player that asks again too soon: the seconds left.
        TooSoon
    }

    public static class C3Allies
    {
        public static readonly IReadOnlyList<int> Amounts = new[] { 500, 1000, 5000 };
        public const int MaximumAmount = 1_000_000;
        public const int RequestSeconds = 60;
        public const int AskEverySeconds = 5;
        public const int Resources = 6;
        internal const int MaximumRows = 64;

        public static uint Bit(uint slot) => slot is >= 1 and <= 32 ? 1u << (int)(slot - 1) : 0;
    }

    public readonly struct C3AllyCommand
    {
        private C3AllyCommand(C3AllyActionKind kind, uint subject, C3ResourceKind resource, int amount)
        {
            Kind = kind;
            Subject = subject;
            Resource = resource;
            Amount = amount;
        }

        public static C3AllyCommand Ask(uint ally, C3ResourceKind resource, int amount) =>
            new(C3AllyActionKind.Ask, ally, resource, amount);

        public static C3AllyCommand Answer(C3AllyActionKind kind, uint request) => new(kind, request, C3ResourceKind.Food, 0);

        public C3AllyActionKind Kind { get; }
        // The country asked; any other's request.
        public uint Subject { get; }
        public C3ResourceKind Resource { get; }
        public int Amount { get; }

        public static byte[] Packet(in C3AllyCommand command) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchAllySend, command, Marshal, 16);

        private static void Marshal(in C3AllyCommand command, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)command.Kind);
            writer.WriteVarUInt32(command.Subject);
            if (command.Kind != C3AllyActionKind.Ask) return;
            writer.WriteByte((byte)command.Resource);
            writer.WriteInt32(command.Amount);
        }

        internal static C3AllyCommand Unmarshal(ref C3WireReader reader)
        {
            var kind = (C3AllyActionKind)reader.ReadByte();
            uint subject = reader.ReadVarUInt32();
            if (kind is < C3AllyActionKind.Ask or > C3AllyActionKind.Withdraw)
                throw new C3WireFormatException("The ally request is unknown.");
            if (kind != C3AllyActionKind.Ask)
            {
                reader.EnsureComplete();
                return Answer(kind, subject);
            }
            var resource = (C3ResourceKind)reader.ReadByte();
            int amount = reader.ReadInt32();
            reader.EnsureComplete();
            if (resource > C3ResourceKind.Coal || amount is < 1 or > C3Allies.MaximumAmount)
                throw new C3WireFormatException("The ally request is invalid.");
            return Ask(subject, resource, amount);
        }
    }

    public sealed class C3AllyStock
    {
        public uint Slot;
        // No human plays it: it gives what it can spare, or says why not.
        public bool Bot;
        // By C3ResourceKind.
        public int[] Amounts = new int[C3Allies.Resources];
    }

    public sealed class C3AllyRequest
    {
        public uint Id, From, To;
        public C3ResourceKind Resource;
        public int Amount;
        public int SecondsLeft;
    }

    public readonly struct C3AllyNotice
    {
        public C3AllyNotice(C3AllyNoticeKind kind, uint slot, C3ResourceKind resource, int value)
        {
            Kind = kind;
            Slot = slot;
            Resource = resource;
            Value = value;
        }

        public C3AllyNoticeKind Kind { get; }
        // The other player.
        public uint Slot { get; }
        public C3ResourceKind Resource { get; }
        // The amount, or the seconds.
        public int Value { get; }
    }

    // All one player is told of its allies.
    public sealed class C3AllyState
    {
        // False for a player with no ally left.
        public bool Enabled;
        // The match lets allies send resources.
        public bool MayGive;
        public List<C3AllyStock> Stocks = new();
        public List<C3AllyRequest> Requests = new();
        public List<C3AllyNotice> Notices = new();

        internal static byte[] Packet(C3AllyState state) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchAllyState, state, Marshal, 256);

        private static void Marshal(in C3AllyState state, ref C3WireWriter writer)
        {
            writer.WriteBoolean(state.Enabled);
            writer.WriteBoolean(state.MayGive);
            writer.WriteByte((byte)state.Stocks.Count);
            foreach (C3AllyStock stock in state.Stocks)
            {
                writer.WriteVarUInt32(stock.Slot);
                writer.WriteBoolean(stock.Bot);
                foreach (int amount in stock.Amounts) writer.WriteVarInt32(amount);
            }
            writer.WriteByte((byte)state.Requests.Count);
            foreach (C3AllyRequest request in state.Requests)
            {
                writer.WriteVarUInt32(request.Id);
                writer.WriteVarUInt32(request.From);
                writer.WriteVarUInt32(request.To);
                writer.WriteByte((byte)request.Resource);
                writer.WriteVarInt32(request.Amount);
                writer.WriteVarInt32(request.SecondsLeft);
            }
            writer.WriteByte((byte)state.Notices.Count);
            foreach (C3AllyNotice notice in state.Notices)
            {
                writer.WriteByte((byte)notice.Kind);
                writer.WriteVarUInt32(notice.Slot);
                writer.WriteByte((byte)notice.Resource);
                writer.WriteVarInt32(notice.Value);
            }
        }

        private static int Rows(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            return count <= C3Allies.MaximumRows ? count : throw new C3WireFormatException("The allies hold too many rows.");
        }

        private static C3ResourceKind Kind(ref C3WireReader reader)
        {
            var kind = (C3ResourceKind)reader.ReadByte();
            return kind <= C3ResourceKind.Coal ? kind : throw new C3WireFormatException("The ally's resource is unknown.");
        }

        internal static C3AllyState Unmarshal(ref C3WireReader reader)
        {
            var state = new C3AllyState { Enabled = reader.ReadBoolean(), MayGive = reader.ReadBoolean() };
            for (int count = Rows(ref reader); count > 0; count--)
            {
                var stock = new C3AllyStock { Slot = reader.ReadVarUInt32(), Bot = reader.ReadBoolean() };
                for (int kind = 0; kind < C3Allies.Resources; kind++) stock.Amounts[kind] = reader.ReadVarInt32();
                state.Stocks.Add(stock);
            }
            for (int count = Rows(ref reader); count > 0; count--)
                state.Requests.Add(new C3AllyRequest
                {
                    Id = reader.ReadVarUInt32(), From = reader.ReadVarUInt32(), To = reader.ReadVarUInt32(),
                    Resource = Kind(ref reader), Amount = reader.ReadVarInt32(), SecondsLeft = reader.ReadVarInt32()
                });
            for (int count = Rows(ref reader); count > 0; count--)
                state.Notices.Add(new C3AllyNotice((C3AllyNoticeKind)reader.ReadByte(), reader.ReadVarUInt32(),
                    Kind(ref reader), reader.ReadVarInt32()));
            reader.EnsureComplete();
            return state;
        }
    }
}
