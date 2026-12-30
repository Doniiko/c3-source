// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // Treaties between human players (C3TreatySystem): a truce for some
    // minutes, bought with a stake of every stocked resource and, if asked, a
    // tribute. While it holds, a share of all both sides gather goes to its
    // pot. One player offers it to another and it holds for both teams.
    public enum C3TreatyActionKind : byte { Offer = 1, Accept, Refuse, Withdraw, End, Betray }

    public enum C3TreatyPhase : byte { Offer, Active, Ending }

    // Who pays the tribute: no one, the player that offered or the one asked.
    public enum C3TributeSide : byte { None, Offerer, Asked }

    public enum C3TreatyNoticeKind : byte
    {
        Offered = 1, Refused, Withdrawn, Expired, Signed, EndsSoon,
        // Over: the coin gave back the stakes, or what the pot held.
        EndedStake, EndedPot,
        BreakDeclared,
        // The coin gave the traitor's side all it had put in, or nothing.
        BetrayedLucky, BetrayedUnlucky,
        // The offer cannot be signed any more, and the stakes are returned.
        Dropped,
        // One rival is left against the two at peace, which ends.
        LoneRival,
        // To the player whose request went nowhere.
        NotEnough, TooSoon, NotPossible
    }

    public static class C3Treaties
    {
        public static readonly IReadOnlyList<int> Minutes = new[] { 3, 5, 10 };
        public static readonly IReadOnlyList<int> Percents = new[] { 10, 25, 50 };
        public const int OfferSeconds = 30;
        public const int CooldownSeconds = 60;
        public const int NoticeSeconds = 60;
        public const int LastWarningSeconds = 10;
        public const int TraitorSeconds = 600;
        public const int Resources = 6;
        // Of what the sides at peace gather, for the pot.
        public const int PotPercent = 10;

        public static ulong Bit(uint slot) => slot is >= 1 and <= 64 ? 1UL << (int)(slot - 1) : 0;

        public static int Share(int stock, int percent) => (int)Math.Max(0, (long)stock * percent / 100);
    }

    public readonly struct C3TreatyCommand
    {
        private C3TreatyCommand(C3TreatyActionKind kind, uint subject, int minutes, int percent, C3TributeSide payer,
            C3ResourceKind resource, int amount)
        {
            Kind = kind;
            Subject = subject;
            Minutes = minutes;
            Percent = percent;
            Payer = payer;
            Resource = resource;
            Amount = amount;
        }

        public static C3TreatyCommand Offer(PlayerSlotId to, int minutes, int percent, C3TributeSide payer,
            C3ResourceKind resource, int amount) =>
            new(C3TreatyActionKind.Offer, to.Value, minutes, percent, amount > 0 ? payer : C3TributeSide.None, resource,
                payer == C3TributeSide.None ? 0 : amount);

        public static C3TreatyCommand Answer(C3TreatyActionKind kind, uint treaty) =>
            new(kind, treaty, 0, 0, C3TributeSide.None, C3ResourceKind.Food, 0);

        public C3TreatyActionKind Kind { get; }
        // An offer's asked player; any other's treaty.
        public uint Subject { get; }
        public int Minutes { get; }
        public int Percent { get; }
        public C3TributeSide Payer { get; }
        public C3ResourceKind Resource { get; }
        public int Amount { get; }

        public static byte[] Packet(in C3TreatyCommand command) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchTreatySend, command, Marshal, 24);

        private static void Marshal(in C3TreatyCommand command, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)command.Kind);
            writer.WriteVarUInt32(command.Subject);
            if (command.Kind != C3TreatyActionKind.Offer) return;
            writer.WriteByte((byte)command.Minutes);
            writer.WriteByte((byte)command.Percent);
            writer.WriteByte((byte)command.Payer);
            writer.WriteByte((byte)command.Resource);
            writer.WriteInt32(command.Amount);
        }

        internal static C3TreatyCommand Unmarshal(ref C3WireReader reader)
        {
            var kind = (C3TreatyActionKind)reader.ReadByte();
            uint subject = reader.ReadVarUInt32();
            if (kind is < C3TreatyActionKind.Offer or > C3TreatyActionKind.Betray)
                throw new C3WireFormatException("The treaty request is unknown.");
            if (kind != C3TreatyActionKind.Offer)
            {
                reader.EnsureComplete();
                return Answer(kind, subject);
            }
            int minutes = reader.ReadByte(), percent = reader.ReadByte();
            var payer = (C3TributeSide)reader.ReadByte();
            var resource = (C3ResourceKind)reader.ReadByte();
            int amount = reader.ReadInt32();
            reader.EnsureComplete();
            if (payer > C3TributeSide.Asked || resource > C3ResourceKind.Coal || amount < 0)
                throw new C3WireFormatException("The treaty's tribute is invalid.");
            return new C3TreatyCommand(kind, subject, minutes, percent, payer, resource, amount);
        }
    }

    // What one country put into a treaty, by C3ResourceKind.
    public sealed class C3TreatyStake
    {
        public uint Slot;
        public bool Paid;
        public int[] Amounts = new int[C3Treaties.Resources];
    }

    public sealed class C3TreatyView
    {
        public uint Id;
        public C3TreatyPhase Phase;
        public uint From, To;
        // Every country of either side, bots included.
        public ulong FromSide, ToSide;
        // The human countries whose word is needed, and which have given it.
        public ulong Needed, Agreed;
        public int Minutes, Percent;
        public C3TributeSide Payer;
        public C3ResourceKind Resource;
        public int Amount;
        // Until the offer lapses, or the truce ends.
        public int SecondsLeft;
        public List<C3TreatyStake> Stakes = new();
        // What each country of the sides has put into the pot so far.
        public List<C3TreatyStake> Pots = new();

        public bool Involves(ulong slots) => ((FromSide | ToSide) & slots) != 0;
        public ulong SideOf(ulong slots) => (FromSide & slots) != 0 ? FromSide : ToSide;
        public ulong OtherSide(ulong slots) => (FromSide & slots) != 0 ? ToSide : FromSide;
        public bool InForce => Phase != C3TreatyPhase.Offer;
    }

    public readonly struct C3TreatyNotice
    {
        public C3TreatyNotice(C3TreatyNoticeKind kind, uint slot, uint other, int value)
        {
            Kind = kind;
            Slot = slot;
            Other = other;
            Value = value;
        }

        public C3TreatyNoticeKind Kind { get; }
        // Who did it, and to whom.
        public uint Slot { get; }
        public uint Other { get; }
        // Minutes or seconds, as the notice counts them.
        public int Value { get; }
    }

    // All of the treaties one player may know of: its own team's, and who is
    // marked a traitor.
    public sealed class C3TreatyState
    {
        public bool Enabled;
        // Until this player may offer again.
        public int Cooldown;
        // The countries this player's offer may go to now.
        public ulong Partners;
        public List<C3TreatyView> Treaties = new();
        public List<(uint Slot, int Seconds)> Traitors = new();
        public List<C3TreatyNotice> Notices = new();

        public bool IsTraitor(uint slot)
        {
            foreach ((uint marked, _) in Traitors)
                if (marked == slot) return true;
            return false;
        }

        private const int MaximumRows = 64;

        internal static byte[] Packet(C3TreatyState state) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchTreatyState, state, Marshal, 128);

        private static void Marshal(in C3TreatyState state, ref C3WireWriter writer)
        {
            writer.WriteBoolean(state.Enabled);
            writer.WriteVarInt32(state.Cooldown);
            writer.WriteVarUInt64(state.Partners);
            writer.WriteByte((byte)state.Treaties.Count);
            foreach (C3TreatyView treaty in state.Treaties)
            {
                writer.WriteVarUInt32(treaty.Id);
                writer.WriteByte((byte)treaty.Phase);
                writer.WriteVarUInt32(treaty.From);
                writer.WriteVarUInt32(treaty.To);
                writer.WriteVarUInt64(treaty.FromSide);
                writer.WriteVarUInt64(treaty.ToSide);
                writer.WriteVarUInt64(treaty.Needed);
                writer.WriteVarUInt64(treaty.Agreed);
                writer.WriteByte((byte)treaty.Minutes);
                writer.WriteByte((byte)treaty.Percent);
                writer.WriteByte((byte)treaty.Payer);
                writer.WriteByte((byte)treaty.Resource);
                writer.WriteVarInt32(treaty.Amount);
                writer.WriteVarInt32(treaty.SecondsLeft);
                Marshal(treaty.Stakes, ref writer);
                Marshal(treaty.Pots, ref writer);
            }
            writer.WriteByte((byte)state.Traitors.Count);
            foreach ((uint slot, int seconds) in state.Traitors)
            {
                writer.WriteVarUInt32(slot);
                writer.WriteVarInt32(seconds);
            }
            writer.WriteByte((byte)state.Notices.Count);
            foreach (C3TreatyNotice notice in state.Notices)
            {
                writer.WriteByte((byte)notice.Kind);
                writer.WriteVarUInt32(notice.Slot);
                writer.WriteVarUInt32(notice.Other);
                writer.WriteVarInt32(notice.Value);
            }
        }

        private static void Marshal(List<C3TreatyStake> stakes, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)stakes.Count);
            foreach (C3TreatyStake stake in stakes)
            {
                writer.WriteVarUInt32(stake.Slot);
                writer.WriteBoolean(stake.Paid);
                foreach (int amount in stake.Amounts) writer.WriteVarInt32(amount);
            }
        }

        private static void Unmarshal(List<C3TreatyStake> stakes, ref C3WireReader reader)
        {
            for (int count = Rows(ref reader); count > 0; count--)
            {
                var stake = new C3TreatyStake { Slot = reader.ReadVarUInt32(), Paid = reader.ReadBoolean() };
                for (int kind = 0; kind < C3Treaties.Resources; kind++) stake.Amounts[kind] = reader.ReadVarInt32();
                stakes.Add(stake);
            }
        }

        private static int Rows(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            return count <= MaximumRows ? count : throw new C3WireFormatException("The treaties hold too many rows.");
        }

        internal static C3TreatyState Unmarshal(ref C3WireReader reader)
        {
            var state = new C3TreatyState
            {
                Enabled = reader.ReadBoolean(), Cooldown = reader.ReadVarInt32(), Partners = reader.ReadVarUInt64()
            };
            for (int count = Rows(ref reader); count > 0; count--)
            {
                var treaty = new C3TreatyView
                {
                    Id = reader.ReadVarUInt32(), Phase = (C3TreatyPhase)reader.ReadByte(),
                    From = reader.ReadVarUInt32(), To = reader.ReadVarUInt32(),
                    FromSide = reader.ReadVarUInt64(), ToSide = reader.ReadVarUInt64(),
                    Needed = reader.ReadVarUInt64(), Agreed = reader.ReadVarUInt64(),
                    Minutes = reader.ReadByte(), Percent = reader.ReadByte(),
                    Payer = (C3TributeSide)reader.ReadByte(), Resource = (C3ResourceKind)reader.ReadByte(),
                    Amount = reader.ReadVarInt32(), SecondsLeft = reader.ReadVarInt32()
                };
                if (treaty.Phase > C3TreatyPhase.Ending || treaty.Payer > C3TributeSide.Asked ||
                    treaty.Resource > C3ResourceKind.Coal) throw new C3WireFormatException("The treaty is invalid.");
                Unmarshal(treaty.Stakes, ref reader);
                Unmarshal(treaty.Pots, ref reader);
                state.Treaties.Add(treaty);
            }
            for (int count = Rows(ref reader); count > 0; count--)
                state.Traitors.Add((reader.ReadVarUInt32(), reader.ReadVarInt32()));
            for (int count = Rows(ref reader); count > 0; count--)
                state.Notices.Add(new C3TreatyNotice((C3TreatyNoticeKind)reader.ReadByte(), reader.ReadVarUInt32(),
                    reader.ReadVarUInt32(), reader.ReadVarInt32()));
            reader.EnsureComplete();
            return state;
        }
    }
}
