// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;

namespace C3Presentation
{
    // Tells ahead when a stock runs out at the rate the army has used it up
    // of late, less what came in. What the player spends on buildings, units
    // and upgrades is not counted: that is their own choice.
    internal sealed class C3SupplyWatch
    {
        internal static readonly C3ResourceKind[] Kinds =
            { C3ResourceKind.Food, C3ResourceKind.Gold, C3ResourceKind.Iron, C3ResourceKind.Coal };
        // Game seconds the rate is taken over: loads come in bursts.
        private const double WindowSeconds = 60;
        private const double LeastSeconds = 30;
        // Real seconds left: the first warning, the last one, and when the
        // stock counts as safe again.
        private const double WarnSeconds = 120;
        private const double UrgentSeconds = 40;
        private const double SafeSeconds = 180;
        // Real seconds between two first warnings of one stock.
        private const double RepeatSeconds = 60;

        private readonly Queue<(double At, long[] Used)> samples = new();
        private (double At, long[] Used) last;
        private readonly int[] warned = new int[Kinds.Length];
        private readonly double[] warnedAt = new double[Kinds.Length];
        private readonly bool[] runningOut = new bool[Kinds.Length];

        public C3SupplyWatch() => Clear();

        // Whether the stock is about to run out.
        public bool RunningOut(int kind) => runningOut[kind];

        public void Clear()
        {
            samples.Clear();
            last = (double.NegativeInfinity, Array.Empty<long>());
            Array.Clear(warned, 0, warned.Length);
            Array.Clear(runningOut, 0, runningOut.Length);
            for (int kind = 0; kind < warnedAt.Length; kind++) warnedAt[kind] = double.NegativeInfinity;
        }

        // Upkeep and shots less what was brought in, since the match began;
        // taken once a game second.
        public bool Sample(double now, C3PlayerStatistics statistics)
        {
            if (now < last.At) Clear();
            if (now - last.At < 1) return false;
            var used = new long[Kinds.Length];
            for (int kind = 0; kind < used.Length; kind++)
                used[kind] = statistics.Resource(C3ResourceStatistic.Upkeep, Kinds[kind]) - statistics.Gathered(Kinds[kind]);
            last = (now, used);
            samples.Enqueue(last);
            while (now - samples.Peek().At > WindowSeconds) samples.Dequeue();
            return true;
        }

        // The real seconds left to warn of now, or null.
        public int? Warning(int kind, long stock, double speed, double realNow)
        {
            double? left = Left(kind, stock, speed);
            runningOut[kind] = left <= WarnSeconds;
            if (left is not { } seconds || seconds > SafeSeconds)
            {
                warned[kind] = 0;
                return null;
            }
            int level = seconds <= UrgentSeconds ? 2 : seconds <= WarnSeconds ? 1 : 0;
            // Nothing left: the game's own hunger and mutiny notices tell it.
            if (stock <= 0 || level <= warned[kind]) return null;
            if (warned[kind] == 0 && realNow - warnedAt[kind] < RepeatSeconds) return null;
            warned[kind] = level;
            warnedAt[kind] = realNow;
            return (int)Math.Max(1, Math.Ceiling(seconds));
        }

        private double? Left(int kind, long stock, double speed)
        {
            if (samples.Count == 0) return null;
            (double from, long[] used) = samples.Peek();
            double seconds = last.At - from;
            long lost = last.Used[kind] - used[kind];
            return seconds < LeastSeconds || lost <= 0 ? null : Math.Max(0, stock) * seconds / lost / Math.Max(.1, speed);
        }
    }
}
