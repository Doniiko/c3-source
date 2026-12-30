// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // What a ping of a HUD fact or of a tree, stone or deposit names: its
    // topic, which each reader words in its own language.
    public static class C3PingTopics
    {
        public const string Population = "population";
        public const string IdlePeasants = "idle:peasants";
        public const string IdleMines = "idle:mines";
        private const string ResourcePrefix = "resource:";
        private const string StatPrefix = "stat:";

        // A resource of the panel: values its gatherers and its upkeep in
        // gatherers' worth, label the amount shown.
        public static string Resource(C3ResourceKind kind) => ResourcePrefix + kind.ToString().ToLowerInvariant();

        // A unit's stat by its icon: label the value shown.
        public static string Stat(string icon) => StatPrefix + icon;

        public static string Deposit(string kind) => "deposit:" + kind.ToLowerInvariant();
        public static string Surface(C3ResourceKind kind) => "surface:" + kind.ToString().ToLowerInvariant();

        public static bool TryResource(string topic, out C3ResourceKind kind)
        {
            kind = default;
            return topic.StartsWith(ResourcePrefix, StringComparison.Ordinal) &&
                Enum.TryParse(topic[ResourcePrefix.Length..], ignoreCase: true, out kind) &&
                Enum.IsDefined(typeof(C3ResourceKind), kind);
        }

        public static bool TryStat(string topic, out string icon)
        {
            icon = topic.StartsWith(StatPrefix, StringComparison.Ordinal) ? topic[StatPrefix.Length..] : string.Empty;
            return icon.Length > 0;
        }

        // An allied bot's answer to a player's ping: the bot's slot and what
        // it says. Only the server sends one: Known leaves it out.
        private const string BotPrefix = "bot:";

        public static string BotAnswer(uint slot, string answer) =>
            BotPrefix + slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + answer;

        public static bool TryBotAnswer(string topic, out uint slot, out string answer)
        {
            slot = 0;
            answer = string.Empty;
            if (!topic.StartsWith(BotPrefix, StringComparison.Ordinal)) return false;
            int end = topic.IndexOf(':', BotPrefix.Length);
            if (end < 0 || !uint.TryParse(topic[BotPrefix.Length..end], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out slot)) return false;
            answer = topic[(end + 1)..];
            return answer.Length > 0;
        }

        public static bool Known(string topic) =>
            topic is Population or IdlePeasants or IdleMines || TryResource(topic, out _) || TryStat(topic, out _);
    }
}
