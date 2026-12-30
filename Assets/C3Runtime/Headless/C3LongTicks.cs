// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3Runtime
{
    // The ticks of a report window that came late enough to be felt, far
    // under a hitch (C3HitchGate): how many, and what the longest spent
    // their time on. An ordinary tick costs it one comparison, and a long
    // one is only described when it is among the longest so far.
    internal sealed class C3LongTicks
    {
        private const int Kept = 5;
        private readonly List<(ulong Tick, double Milliseconds, string What)> longest = new();
        private int count;
        private double limit;

        // The limit ticks are long from, at this budget of real time a tick.
        internal double Over(double budget) => limit = budget * 1.5;

        internal void Add(ulong tick, double milliseconds, C3SystemTimings? systems, string what)
        {
            count++;
            if (longest.Count == Kept)
            {
                int shortest = 0;
                for (int index = 1; index < longest.Count; index++)
                    if (longest[index].Milliseconds < longest[shortest].Milliseconds) shortest = index;
                if (milliseconds <= longest[shortest].Milliseconds) return;
                longest.RemoveAt(shortest);
            }
            longest.Add((tick, milliseconds, what + systems?.LastExcess(4)));
        }

        // Once a report window, of `ticks` ticks; a window without any is silent.
        internal void Write(int ticks)
        {
            if (count == 0) return;
            C3PlainLog.Write("{0}", FormattableString.Invariant($"C3 long ticks: {count} of {ticks} over {limit:F0} ms: ") +
                string.Join("; ", longest.OrderByDescending(tick => tick.Milliseconds).Select(tick =>
                    FormattableString.Invariant($"tick={tick.Tick} {tick.Milliseconds:F0}ms [{tick.What}]"))));
            count = 0;
            longest.Clear();
        }
    }
}
