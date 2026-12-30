// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Presentation
{
    // Tells a player whose way to the match's host is long or loses packets
    // why the match jerks: a line in the notices, never more than one in a
    // while. The numbers are the transport's own.
    internal sealed class C3ConnectionWatch
    {
        internal const int LongPing = 180;
        // The share of packets that arrive, under which play jerks.
        internal const float PoorQuality = 0.93f;
        // Seconds out of the last window that must be bad.
        internal const int WindowSeconds = 20, BadSeconds = 12;
        internal const double QuietSeconds = 600;

        private readonly bool[] bad = new bool[WindowSeconds];
        private int at, seconds;
        private double next = double.NegativeInfinity, quietUntil = double.NegativeInfinity;

        // Once a frame; quality is negative while nothing was measured. True
        // when the player should be told now.
        internal bool Sample(double now, int ping, float quality)
        {
            if (now < next) return false;
            next = now + 1;
            // A match file or this computer's own server has no ping.
            bad[at] = ping >= LongPing || quality is >= 0f and < PoorQuality;
            at = (at + 1) % WindowSeconds;
            seconds = Math.Min(seconds + 1, WindowSeconds);
            if (seconds < WindowSeconds || now < quietUntil) return false;
            int count = 0;
            foreach (bool each in bad) if (each) count++;
            if (count < BadSeconds) return false;
            quietUntil = now + QuietSeconds;
            return true;
        }
    }
}
